// <copyright file="AssemblyUtilsTests.cs" company="Datadog">
// Unless explicitly stated otherwise all files in this repository are licensed under the Apache 2 License.
// This product includes software developed at Datadog (https://www.datadoghq.com/). Copyright 2017 Datadog, Inc.
// </copyright>

using System;
using Datadog.InstrumentedAssemblyVerification;
using FluentAssertions;
using Xunit;

namespace Datadog.Trace.ClrProfiler.IntegrationTests.TestInfrastructure.InstrumentationVerification;

[Trait("RunOnWindows", "True")]
public class AssemblyUtilsTests
{
    [Theory]
    [InlineData(new[] { "net462", "net48", "netstandard2.0", "net6.0", "net8.0" }, false, null, "net48")]
    [InlineData(new[] { "net462", "net48", "netstandard2.0", "net6.0", "net8.0" }, true, "8.0.11", "net8.0")]
    [InlineData(new[] { "net462", "netstandard2.0", "net6.0", "net8.0" }, true, "6.0.36", "net6.0")]
    [InlineData(new[] { "net462", "netstandard1.3", "netstandard2.0" }, true, "8.0.11", "netstandard2.0")]
    [InlineData(new[] { "netstandard2.0", "net8.0-windows" }, false, null, "netstandard2.0")]
    [InlineData(new[] { "net8.0-windows" }, true, "8.0.11", "net8.0-windows")]
    [InlineData(new[] { "net9.0", "net10.0" }, true, "10.0.1", "net10.0")]
    [InlineData(new[] { "netcoreapp3.0", "netcoreapp3.1" }, true, "3.0.3", "netcoreapp3.0")]
    [InlineData(new[] { "netstandard2.0", "netstandard2.1" }, false, null, "netstandard2.0")]
    [InlineData(new[] { "netstandard2.0", "netstandard2.1" }, true, "3.0.3", "netstandard2.1")]
    [InlineData(new[] { "net8.0-windows", "net8.0" }, true, "8.0.11", "net8.0")]
    [InlineData(new[] { "net8.0-android", "netstandard2.0" }, true, "8.0.11", "netstandard2.0")]
    [InlineData(new[] { "net35-full", "net40-full" }, false, null, "net40-full")]
    [InlineData(new[] { "monoandroid", "portable-net45+win8" }, false, null, null)]
    public void SelectNugetLibFolder_PrefersTheSameKindOfFramework(string[] folders, bool isNetCore, string runtimeVersion, string expected)
    {
        AssemblyUtils.SelectNugetLibFolder(folders, isNetCore, runtimeVersion is null ? null : new Version(runtimeVersion))
                     .Should().Be(expected);
    }

    [Theory]
    [InlineData("13.0.0.0", "13.0.3")]
    [InlineData("12.0.0.0", "12.0.10")]
    [InlineData("12.5.0.0", "12.0.10")]
    [InlineData("1.0.0.0", "13.1.0-beta1")]
    public void SelectNugetVersionFolder_PrefersTheSameMajorAndMinor(string assemblyVersion, string expected)
    {
        string[] folders = ["12.0.2", "12.0.10", "13.0.1", "13.0.3-beta1", "13.0.3", "13.1.0-beta1", "not-a-version"];

        AssemblyUtils.SelectNugetVersionFolder(folders, new Version(assemblyVersion)).Should().Be(expected);
    }
}
