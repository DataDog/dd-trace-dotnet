// <copyright file="FrameworkDescriptionTests.cs" company="Datadog">
// Unless explicitly stated otherwise all files in this repository are licensed under the Apache 2 License.
// This product includes software developed at Datadog (https://www.datadoghq.com/). Copyright 2017 Datadog, Inc.
// </copyright>

using System;
using System.IO;
using System.Reflection;
using System.Reflection.Emit;
using System.Runtime.InteropServices;
using Datadog.Trace.TestHelpers;
using FluentAssertions;
using Xunit;
using static Datadog.Trace.TestHelpers.SkipOn.PlatformValue;

namespace Datadog.Trace.Tests;

public class FrameworkDescriptionTests
{
#if NETFRAMEWORK || NET5_0_OR_GREATER
    [Fact]
    public void RuntimeFileVersion_IsCoreLibraryFileVersion()
    {
        var fileVersion = typeof(object).Assembly.GetCustomAttribute<AssemblyFileVersionAttribute>().Version;

        FrameworkDescription.Create().RuntimeFileVersion.Should().NotBeNullOrEmpty().And.Be(fileVersion);
    }
#else
    [Fact]
    public void RuntimeFileVersion_FallsBackToProductVersion_OnNetCore2And3()
    {
        var description = FrameworkDescription.Create();

        description.RuntimeFileVersion.Should().Be(description.ProductVersion);
    }
#endif

    [Theory]
#if NETFRAMEWORK
    [InlineData("4.8.9366.0", 4, "4.8.9366.0")]
    [InlineData("4.8.9366.0", 99, "fallback")]
#else
    [InlineData("8.0.1124.51707", 8, "8.0.1124.51707")]
    [InlineData("8.0.1124.51707", 99, "fallback")]
    [InlineData("4.700.20.56602", 3, "fallback")]
    [InlineData("4.6.27817.01", 4, "fallback")]
#endif
    [InlineData(null, 4, "fallback")]
    [InlineData(null, 8, "fallback")]
    public void GetRuntimeFileVersion_ReturnsFileVersionOnlyWhenItIdentifiesTheRuntime(string fileVersion, int runtimeMajor, string expected)
    {
        var assembly = AssemblyBuilder.DefineDynamicAssembly(new AssemblyName("CoreLibStub"), AssemblyBuilderAccess.Run);
        if (fileVersion is not null)
        {
            var ctor = typeof(AssemblyFileVersionAttribute).GetConstructor([typeof(string)]);
            assembly.SetCustomAttribute(new CustomAttributeBuilder(ctor, [fileVersion]));
        }

        FrameworkDescription.GetRuntimeFileVersion(assembly, new Version(runtimeMajor, 0), "fallback").Should().Be(expected);
    }

#if NETFRAMEWORK
    [SkippableFact]
    public void Windows_GivesExpectedValues()
    {
        // We don't support Mono
        SkipOn.Platform(MacOs);
        SkipOn.Platform(Linux);

        var description = FrameworkDescription.Create();
        description.OSPlatform.Should().Be("Windows");
        description.OSArchitecture.Should().Be("x64"); // We only test on 64 bit OS atm
        description.OSDescription.Should().StartWith("Microsoft Windows NT 10.0."); // Windows 10/11
    }
#else
    [SkippableFact]
    public void Windows_GivesExpectedValues()
    {
        SkipOn.Platform(MacOs);
        SkipOn.Platform(Linux);

        var description = FrameworkDescription.Create();
        description.OSPlatform.Should().Be("Windows");
        description.OSArchitecture.Should().Be("x64"); // We only test on 64 bit OS atm
        description.OSDescription.Should().StartWith("Microsoft Windows 10.0."); // Windows 10/11, note that this is _slightly_ different to the .NET FX version annoyingly
    }

    [SkippableFact]
    public void Linux_GivesExpectedValues()
    {
        SkipOn.Platform(Windows);
        SkipOn.Platform(MacOs);

        // The glibc images are not all the same distro, so expect the OS this test runs on
        var expectedOs = (EnvironmentHelper.IsAlpine(), RuntimeInformation.OSArchitecture) switch
        {
            (true, Architecture.Arm64) => "Alpine Linux v3.18",
            (true, Architecture.X64) => "Alpine Linux v3.17",
            _ => GetPrettyOsName(),
        };

        var description = FrameworkDescription.Create();
        var arch = RuntimeInformation.OSArchitecture == Architecture.Arm64 ? "arm64" : "x64";

        description.OSPlatform.Should().Be("Linux");
        description.OSArchitecture.Should().Be(arch);
        description.OSDescription.Should().StartWith(expectedOs);
    }

    // Same source as FrameworkDescription on .NET < 8: PRETTY_NAME in /etc/os-release
    private static string GetPrettyOsName()
    {
        foreach (var line in File.ReadAllLines("/etc/os-release"))
        {
            const string prefix = "PRETTY_NAME=";
            if (line.StartsWith(prefix, StringComparison.Ordinal))
            {
                return line.Substring(prefix.Length).Trim('"');
            }
        }

        return RuntimeInformation.OSDescription;
    }
#endif
}
