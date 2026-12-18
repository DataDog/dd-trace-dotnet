// <copyright file="SupportedVersionsGeneratorTests.cs" company="Datadog">
// Unless explicitly stated otherwise all files in this repository are licensed under the Apache 2 License.
// This product includes software developed at Datadog (https://www.datadoghq.com/). Copyright 2017 Datadog, Inc.
// </copyright>

using System;
using System.Collections.Generic;
using System.IO;
using System.Text.Json;
using System.Threading.Tasks;
using FluentAssertions;
using GeneratePackageVersions;
using Xunit;

namespace SupportedVersions.Tests;

public class SupportedVersionsGeneratorTests : IDisposable
{
    private readonly DirectoryInfo _directory = Directory.CreateTempSubdirectory();

    [Fact]
    public async Task GroupsRuntimesByTestedPackageVersions()
    {
        var build = _directory.CreateSubdirectory("build").FullName;
        var tests = _directory.CreateSubdirectory("tests").FullName;
        var samples = _directory.CreateSubdirectory("samples").FullName;
        var output = Path.Combine(_directory.FullName, "supported_versions.json");

        // Quartz's support range is declared by the activity listener, so this fixture can run
        // the complete generator without inspecting external packages.
        var matrix = new PackageVersionEntry
        {
            IntegrationName = "Quartz",
            TestedIntegrationName = "Quartz",
            NugetPackageSearchName = "Quartz",
            SampleProjectName = "Samples.Quartz",
        };
        File.WriteAllText(Path.Combine(build, FileNames.DefinitionsJson), "[]");
        File.WriteAllText(Path.Combine(build, "PackageVersionsGeneratorDefinitions.json"), JsonSerializer.Serialize<PackageVersionEntry[]>([matrix]));
        const string testSource = """
            [Trait("Category", "Quartz")]
            class QuartzTests
            {
                [Theory]
                [MemberData(nameof(PackageVersions.Quartz))]
                public void Test(string version) { }
            }
            """;
        File.WriteAllText(Path.Combine(tests, "QuartzTests.cs"), testSource);

        const string sampleProject = """
            <Project>
              <PropertyGroup Condition="'$(TargetFramework)' == 'net48' And '$(OS)' == 'Windows_NT'">
                <ApiVersion>3.4.0</ApiVersion>
              </PropertyGroup>
              <PropertyGroup Condition="'$(TargetFramework)' == 'net10.0' And '$(OS)' == 'Windows_NT'">
                <ApiVersion>3.6.0</ApiVersion>
              </PropertyGroup>
            </Project>
            """;
        File.WriteAllText(Path.Combine(samples, "Samples.Quartz.csproj"), sampleProject);
        WriteMatrix(
            tests,
            "LatestMinors",
            matrix,
            (TargetFramework.NET8_0, [new Version(3, 0, 0), new Version(3, 2, 0)]),
            (TargetFramework.NET9_0, [new Version(3, 2, 0)]),
            (TargetFramework.NET10_0, [new Version(3, 2, 0)]),
            (TargetFramework.NET48, [new Version(3, 5, 0)]));
        WriteMatrix(
            tests,
            "LatestSpecific",
            matrix,
            (TargetFramework.NET8_0, [new Version(3, 0, 0), new Version(3, 2, 0)]),
            (TargetFramework.NET9_0, [new Version(3, 2, 0)]),
            (TargetFramework.NET10_0, [new Version(3, 3, 0)]));

        CiTestJob[] jobs =
        [
            new("linux", "(Category=Quartz)", [TargetFramework.NET8_0, TargetFramework.NET9_0, TargetFramework.NET10_0], IsWindows: false, AllPackageVersions: true),
            new("windows", "(Category=Quartz)", [TargetFramework.NET48, TargetFramework.NET10_0], IsWindows: true, AllPackageVersions: false),
        ];
        (await SupportedVersionsGenerator.Generate(build, tests, samples, jobs, output)).Should().Be(1);

        var libraries = JsonSerializer.Deserialize<SupportedVersionsGenerator.SupportedLibrary[]>(
            await File.ReadAllTextAsync(output),
            new JsonSerializerOptions { PropertyNamingPolicy = JsonNamingPolicy.CamelCase });
        var library = libraries.Should().ContainSingle().Which;
        library.LibraryName.Should().Be("Quartz");
        library.IntegrationName.Should().Be("Quartz");
        library.Versions.Should().SatisfyRespectively(
            group => AssertGroup(group, "[3.1.0,)", ["3.2.0"], ".NET", ["8.0", "9.0"]),
            group => AssertGroup(group, "[3.1.0,)", ["3.3.0", "3.6.0"], ".NET", ["10.0"]),
            group => AssertGroup(group, "[3.1.0,)", ["3.4.0"], ".NET Framework", ["4.8"]));
    }

    [Fact]
    public void MergesRangesPerRuntimeWithMatchingEvidence()
    {
        var recorded = new Dictionary<string, SortedSet<Version>>
        {
            ["net7.0"] = [new(23, 0, 0)],
            ["net8.0"] = [new(22, 0, 0), new(23, 0, 0), new(24, 1, 0)],
            ["net9.0"] = [new(23, 0, 0), new(24, 1, 0)],
            ["net10.0"] = [new(23, 0, 0), new(25, 0, 0)],
        };

        var groups = SupportedVersionsGenerator.GetVersionGroups(
            "Ocelot", "HttpMessageHandler", runtimes: null, ["[23.0.0,24.1.0)", "[24.1.0,26.0.0)"], recorded);
        groups.Should().SatisfyRespectively(
            group => AssertGroup(group, "[23.0.0,24.1.0)", ["23.0.0"], ".NET", ["7.0"]),
            group => AssertGroup(group, "[23.0.0,26.0.0)", ["23.0.0", "24.1.0"], ".NET", ["8.0", "9.0"]),
            group => AssertGroup(group, "[23.0.0,26.0.0)", ["23.0.0", "25.0.0"], ".NET", ["10.0"]));
    }

    [Theory]
    [InlineData("[1.0.0,3.0.0)", "[2.0.0,)", "[1.0.0,)")]
    [InlineData("[1.0.0,2.0.0)", "[3.0.0,4.0.0)", "[1.0.0,2.0.0) || [3.0.0,4.0.0)")]
    [InlineData("[1.0.0,2.0.0)", "(2.0.0,4.0.0]", "[1.0.0,2.0.0) || (2.0.0,4.0.0]")]
    [InlineData("[1.0.0,2.0.0]", "(2.0.0,4.0.0]", "[1.0.0,4.0.0]")]
    public void RespectsGapsAndBoundaryInclusion(string firstRange, string secondRange, string expectedRange)
    {
        var recorded = new Dictionary<string, SortedSet<Version>>
        {
            ["net8.0"] = [new(1, 0, 0), new(3, 0, 0)],
        };

        var group = SupportedVersionsGenerator.GetVersionGroups("Package", "Integration", runtimes: null, [firstRange, secondRange], recorded)
                                              .Should().ContainSingle().Which;
        AssertGroup(group, expectedRange, ["1.0.0", "3.0.0"], ".NET", ["8.0"]);
    }

    public void Dispose() => _directory.Delete(recursive: true);

    private static void WriteMatrix(string directory, string strategy, PackageVersionEntry matrix, params (TargetFramework Framework, IEnumerable<Version> Versions)[] rows)
    {
        var className = $"PackageVersions{strategy}";
        var generator = new XUnitFileGenerator(Path.Combine(directory, $"{className}.g.cs"), className);
        generator.Start();
        generator.Write(matrix, rows, requiresDockerDependency: "false");
        generator.Finish();
    }

    private static void AssertGroup(SupportedVersionsGenerator.SupportedVersion group, string range, string[] packages, string runtime, string[] versions)
    {
        group.SupportedRange.Should().Be(range);
        group.Tested.Should().Equal(packages);
        var testedRuntime = group.TestedRuntimes.Should().ContainSingle().Which;
        testedRuntime.Key.Should().Be(runtime);
        testedRuntime.Value.Should().Equal(versions);
    }
}
