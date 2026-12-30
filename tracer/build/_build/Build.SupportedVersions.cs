// <copyright file="Build.SupportedVersions.cs" company="Datadog">
// Unless explicitly stated otherwise all files in this repository are licensed under the Apache 2 License.
// This product includes software developed at Datadog (https://www.datadoghq.com/). Copyright 2017 Datadog, Inc.
// </copyright>

using System;
using System.Collections.Generic;
using System.Linq;
using Nuke.Common;
using SupportedVersions;
using Logger = Serilog.Log;

partial class Build
{
    [Parameter("Use LatestSpecific from before package version regeneration for the support inventory")]
    readonly bool UseCheckedInSupportMatrix;

    private IReadOnlyDictionary<string, List<(TargetFramework Framework, IEnumerable<Version> Versions)>> _checkedInSupportMatrix;

    Target GenerateSupportedVersions => _ => _
       .Description("Regenerate the portal integration support inventory")
       .Executes(async () =>
       {
           // Linux Test and DockerTest use LatestSpecific in regular CI. Windows and
           // Serverless jobs use each sample's default package versions.
           var linux = GetTestingFrameworks(PlatformFamily.Linux, isArm64: false, includeAllFrameworks: true);
           var jobs = new List<CiTestJob>
           {
               new("integration_tests_linux", $"{LinuxIntegrationTestsFilter}&(RequiresDockerDependency!=true)", linux, IsWindows: false, AllPackageVersions: true),
               // The Serverless job runs the default filter from docker-compose.yml, on the
               // frameworks in its ultimate-pipeline.yml matrix.
               new("integration_tests_serverless", "(Category=Lambda)&(SkipInCI!=True)",
                   [TargetFramework.NET6_0, TargetFramework.NET7_0, TargetFramework.NET8_0, TargetFramework.NET9_0, TargetFramework.NET10_0],
                   IsWindows: false, AllPackageVersions: false),
               new("integration_tests_windows", WindowsIntegrationTestsFilter, GetTestingFrameworks(PlatformFamily.Windows, isArm64: false, includeAllFrameworks: true),
                   IsWindows: true, AllPackageVersions: false),
               new("integration_tests_windows_iis", WindowsIisIntegrationTestsFilter, [TargetFramework.NET48], IsWindows: true, AllPackageVersions: false),
               new("msi_integration_tests_windows", WindowsMsiIntegrationTestsFilter, [TargetFramework.NET48], IsWindows: true, AllPackageVersions: false),
               new("integration_tests_azure_functions", WindowsAzureFunctionsTestsFilter,
                   [TargetFramework.NET6_0, TargetFramework.NET7_0, TargetFramework.NET8_0, TargetFramework.NET9_0, TargetFramework.NET10_0],
                   IsWindows: true, AllPackageVersions: false),
           };

           // The DockerTest jobs pass their DockerGroup as the filter, which replaces the default filter.
           jobs.AddRange(new[] { 1, 2 }.Select(group => new CiTestJob(
               $"integration_tests_linux_docker_group{group}", $"(DockerGroup={group})&(SkipInCI!=True)&(RequiresDockerDependency=true)", linux, IsWindows: false, AllPackageVersions: true)));

           var outputPath = string.IsNullOrEmpty(OutputPath) ? (RootDirectory / "supported_versions.json").ToString() : OutputPath;
           var count = await SupportedVersionsGenerator.Generate(
               BuildDirectory, TestsDirectory / Projects.ClrProfilerIntegrationTests, TestsDirectory / "test-applications", jobs, outputPath, _checkedInSupportMatrix);
           Logger.Information("Generated {OutputPath} with {Count} library/integration pairs", outputPath, count);
       });
}
