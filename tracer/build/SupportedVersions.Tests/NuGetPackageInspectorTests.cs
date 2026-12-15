// <copyright file="NuGetPackageInspectorTests.cs" company="Datadog">
// Unless explicitly stated otherwise all files in this repository are licensed under the Apache 2 License.
// This product includes software developed at Datadog (https://www.datadoghq.com/). Copyright 2017 Datadog, Inc.
// </copyright>

using System;
using System.Linq;
using System.Threading.Tasks;
using FluentAssertions;
using NuGet.Versioning;
using Xunit;

namespace SupportedVersions.Tests;

public class NuGetPackageInspectorTests
{
    [Theory]
    [InlineData("65535.65535.65535", "[2.0.0,)")]
    [InlineData("2.65535.65535", "[2.0.0,3.0.0)")]
    [InlineData("2.1.65535", "[2.0.0,2.2.0)")]
    [InlineData("2.1.3", "[2.0.0,2.1.3]")]
    public async Task MapsAttributeCapWhenPublishedAssembliesAreStillCompatible(string maximum, string expectedRange)
    {
        var range = await ReadRange(
            maximum,
            ("1.0.0", "1.0.0"),
            ("2.0.0", "2.0.0"),
            ("2.1.3", "2.1.0"));

        range.Should().Be(expectedRange);
    }

    [Fact]
    public async Task UsesFirstIncompatiblePackageAsExclusiveUpperBound()
    {
        var range = await ReadRange(
            "2.65535.65535",
            ("4.0.0", "1.0.0"),
            ("4.1.0", "2.0.0"),
            ("4.2.0", "2.1.0"),
            ("4.3.0", "3.0.0"));

        range.Should().Be("[4.1.0,4.3.0)");
    }

    private static Task<string?> ReadRange(string maximum, params (string Package, string Assembly)[] releases)
    {
        var definition = new InstrumentationSupport.AssemblyRange("Sample", "Sample", new Version(2, 0, 0), Version.Parse(maximum));
        var assemblies = releases.ToDictionary(release => NuGetVersion.Parse(release.Package), release => Version.Parse(release.Assembly));
        return NuGetPackageInspector.GetSupportRange(
            "Sample",
            definition,
            assemblies.Keys.OrderBy(version => version).ToArray(),
            version => Task.FromResult<Version[]>([assemblies[version]]));
    }
}
