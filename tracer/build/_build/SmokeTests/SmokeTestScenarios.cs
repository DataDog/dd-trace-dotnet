#nullable enable
using System;
using System.Collections.Generic;
using System.Linq;

namespace SmokeTests;

public static class SmokeTestScenarios
{
    public static SmokeTestScenario GetScenario(SmokeTestCategory category, string scenario)
        => GetScenariosForCategory(category).First(x => x.JobName == scenario);

    public static Dictionary<SmokeTestCategory, Dictionary<string, SmokeTestScenario>> GetAllScenarios()
        => Enum.GetValues<SmokeTestCategory>()
            .ToDictionary(
                cat => cat,
                cat => GetScenariosForCategory(cat)
                    .ToDictionary(x => x.JobName, x => x));

    private static IEnumerable<SmokeTestScenario> GetScenariosForCategory(SmokeTestCategory category)
    {
        var scenarios = category switch
        {
            SmokeTestCategory.LinuxX64Installer => LinuxX64InstallerScenarios(),
            SmokeTestCategory.LinuxArm64Installer => LinuxArm64InstallerScenarios(),
            SmokeTestCategory.LinuxChiseledInstaller => LinuxChiseledInstallerScenarios(),
            SmokeTestCategory.LinuxChiseledArm64Installer => LinuxChiseledArm64InstallerScenarios(),
            SmokeTestCategory.LinuxNuGet => LinuxNuGetScenarios(),
            SmokeTestCategory.LinuxAzureFunctionsNuGet => LinuxAzureFunctionsNuGetScenarios(),
            SmokeTestCategory.LinuxNuGetArm64 => LinuxNuGetArm64Scenarios(),
            SmokeTestCategory.LinuxDotnetTool => LinuxDotnetToolScenarios(),
            SmokeTestCategory.LinuxDotnetToolArm64 => LinuxDotnetToolArm64Scenarios(),
            SmokeTestCategory.LinuxDotnetToolNuget => LinuxDotnetToolNugetScenarios(),
            SmokeTestCategory.LinuxTrimming => LinuxTrimmingScenarios(),
            SmokeTestCategory.LinuxMuslInstaller => LinuxMuslInstallerScenarios(),
            SmokeTestCategory.LinuxMuslDotnetTool => LinuxMuslDotnetToolScenarios(),
            SmokeTestCategory.LinuxMuslDotnetToolArm64 => LinuxMuslDotnetToolArm64Scenarios(),
            SmokeTestCategory.LinuxMuslTrimming => LinuxMuslTrimmingScenarios(),
            SmokeTestCategory.LinuxSelfInstrument => LinuxSelfInstrumentScenarios(),
            SmokeTestCategory.WindowsMsi => WindowsMsiScenarios(),
            SmokeTestCategory.WindowsNuGet => WindowsNuGetScenarios(),
            SmokeTestCategory.WindowsAzureFunctionsNuGet => WindowsAzureFunctionsNuGetScenarios(),
            SmokeTestCategory.WindowsDotnetTool => WindowsDotnetToolScenarios(),
            SmokeTestCategory.WindowsTracerHome => WindowsTracerHomeScenarios(),
            SmokeTestCategory.WindowsFleetInstallerIis => WindowsFleetInstallerIisScenarios(),
            _ => throw new InvalidOperationException($"Unknown smoke test scenario: {category}"),
        };

        return scenarios.SelectMany(x => x);

        // ─────────────────────────────────────────────────────────
        // Installer categories (x64 + arm64)
        // ─────────────────────────────────────────────────────────

        static IEnumerable<IEnumerable<SmokeTestScenario>> LinuxX64InstallerScenarios()
        {
            // The dotnet/aspnet image is a mix of ubuntu and debian, but they're all in the same MS repository
            // So we split them here
            yield return GetInstaller(
                shortName: "ubuntu",
                os: "ubuntu",
                installType: InstallType.DebX64,

                scenarios: new (string PublishFramework, string Image, string Tag, string OsVersion, bool RunCrashTest)[]
                {
                    // MCR does not publish an 11.0-noble tag; resolute (Ubuntu 26.04) is the only Ubuntu-based 11.0 tag
                    (TargetFramework.NET11_0, "mcr.microsoft.com/dotnet/aspnet", "11.0-resolute", "resolute", true),
                    (TargetFramework.NET10_0, "mcr.microsoft.com/dotnet/aspnet", "10.0-noble", "noble", true),
                    (TargetFramework.NET10_0, "mcr.microsoft.com/dotnet/aspnet", "10.0-resolute", "resolute", true),
                    (TargetFramework.NET8_0, "mcr.microsoft.com/dotnet/aspnet", "8.0-jammy", "jammy", true),
                    (TargetFramework.NET5_0, "mcr.microsoft.com/dotnet/aspnet", "5.0-focal", "focal", true),
                    (TargetFramework.NETCOREAPP3_1, "mcr.microsoft.com/dotnet/aspnet", "3.1-bionic", "bionic", true),
                });

            yield return GetInstaller(
                shortName: "debian",
                os: "debian",
                installType: InstallType.DebX64,

                scenarios: new (string PublishFramework, string Image, string Tag, string OsVersion, bool RunCrashTest)[]
                {
                    (TargetFramework.NET9_0, "mcr.microsoft.com/dotnet/aspnet", "9.0-bookworm-slim", "bookworm", true),
                    (TargetFramework.NET6_0, "mcr.microsoft.com/dotnet/aspnet", "6.0-bullseye-slim", "bullseye", true),
                    (TargetFramework.NET5_0, "mcr.microsoft.com/dotnet/aspnet", "5.0-buster-slim", "buster", true),
                    (TargetFramework.NETCOREAPP2_1, "mcr.microsoft.com/dotnet/aspnet", "2.1-stretch-slim", "stretch", true),
                });

            // Non-lts versions of ubuntu (official Microsoft versions only provide LTS-based images)
            yield return GetInstaller(
                shortName: "ubuntu_interim",
                os: "ubuntu",
                installType: InstallType.DebX64,

                scenarios: new (string PublishFramework, string Image, string Tag, string OsVersion, bool RunCrashTest)[]
                {
                    (TargetFramework.NET11_0, "andrewlock/dotnet-ubuntu", "26.10-11.0", "stonking", true),
                    // Image currently contains .NET 10.0.0-rc.2 instead of GA, so disabled until it's rebuilt
                    // (TargetFramework.NET10_0, "andrewlock/dotnet-ubuntu", "25.10-10.0", "questing", true),
                    (TargetFramework.NET9_0, "andrewlock/dotnet-ubuntu", "25.04-9.0", "plucky", true),
                });

            // Microsoft stopped pushing debian tags in .NET 10, so using separate repo
            yield return GetInstaller(
                shortName: "debian",
                os: "debian",
                installType: InstallType.DebX64,

                scenarios: new (string PublishFramework, string Image, string Tag, string OsVersion, bool RunCrashTest)[]
                {
                    // Image currently contains .NET 10.0.0 instead of .NET 11, so disabled until it's rebuilt
                    // (TargetFramework.NET11_0, "andrewlock/dotnet-debian", "trixie-11.0", "trixie", true),
                    (TargetFramework.NET10_0, "andrewlock/dotnet-debian", "trixie-10.0", "trixie", true),
                    (TargetFramework.NET8_0, "andrewlock/dotnet-debian", "trixie-8.0", "trixie", true),
                });

            // https://github.com/andrewlock/dotnet-docker-images (fedora)
            yield return GetInstaller(
                shortName: "fedora",
                os: "fedora",
                installType: InstallType.RpmX64,

                scenarios: new (string PublishFramework, string Image, string Tag, string OsVersion, bool RunCrashTest)[]
                {
                    // Fedora 45 ships RPM 6, which rejects unsigned packages by default, so installing our RPM fails with "does not verify: no signature".
                    // Re-enable once we either add --nosignature to the rpm install command, or start signing the RPMs
                    // (TargetFramework.NET11_0, "andrewlock/dotnet-fedora", "45-11.0", "45", true),
                    // Image currently contains .NET 10.0.0-rc.1 instead of GA, so disabled until it's rebuilt
                    // (TargetFramework.NET10_0, "andrewlock/dotnet-fedora", "42-10.0", "42", true),
                    (TargetFramework.NET9_0, "andrewlock/dotnet-fedora", "40-9.0", "40", true),
                    (TargetFramework.NET7_0, "andrewlock/dotnet-fedora", "35-7.0", "35", true),
                    (TargetFramework.NET6_0, "andrewlock/dotnet-fedora", "34-6.0", "34", true),
                    (TargetFramework.NET5_0, "andrewlock/dotnet-fedora", "35-5.0", "35", true),
                    (TargetFramework.NET5_0, "andrewlock/dotnet-fedora", "34-5.0", "34", true),
                    (TargetFramework.NET5_0, "andrewlock/dotnet-fedora", "33-5.0", "33", true),
                    (TargetFramework.NETCOREAPP3_1, "andrewlock/dotnet-fedora", "35-3.1", "35", true),
                    (TargetFramework.NETCOREAPP3_1, "andrewlock/dotnet-fedora", "34-3.1", "34", true),
                    (TargetFramework.NETCOREAPP3_1, "andrewlock/dotnet-fedora", "33-3.1", "33", true),
                    (TargetFramework.NETCOREAPP3_1, "andrewlock/dotnet-fedora", "29-3.1", "29", true),
                    (TargetFramework.NETCOREAPP2_1, "andrewlock/dotnet-fedora", "29-2.1", "29", true),
                });

            // Alpine tests with the default package
            yield return GetInstaller(
                shortName: "alpine",
                os: "alpine",
                installType: InstallType.TarX64,

                scenarios: new (string PublishFramework, string Image, string Tag, string OsVersion, bool RunCrashTest)[]
                {
                    // TODO: Crash test is flaky in .NET 11, investigate ASAP
                    (TargetFramework.NET11_0, "mcr.microsoft.com/dotnet/aspnet", "11.0-alpine3.24", "3.24", false),
                    (TargetFramework.NET11_0, "mcr.microsoft.com/dotnet/aspnet", "11.0-alpine3.24-composite", "3.24", false),
                    (TargetFramework.NET10_0, "mcr.microsoft.com/dotnet/aspnet", "10.0-alpine3.22", "3.22", true),
                    (TargetFramework.NET10_0, "mcr.microsoft.com/dotnet/aspnet", "10.0-alpine3.22-composite", "3.22", true),
                    // Keep .NET 9 on alpine 3.24 so the crash test still runs there, until the .NET 11 crash test is re-enabled
                    (TargetFramework.NET9_0, "mcr.microsoft.com/dotnet/aspnet", "9.0-alpine3.24", "3.24", true),
                    (TargetFramework.NET9_0, "mcr.microsoft.com/dotnet/aspnet", "9.0-alpine3.24-composite", "3.24", true),
                    (TargetFramework.NET8_0, "mcr.microsoft.com/dotnet/aspnet", "8.0-alpine3.18", "3.18", true),
                    (TargetFramework.NET8_0, "mcr.microsoft.com/dotnet/aspnet", "8.0-alpine3.18-composite", "3.18", true),
                    (TargetFramework.NET7_0, "mcr.microsoft.com/dotnet/aspnet", "7.0-alpine3.16", "3.16", true),
                    (TargetFramework.NET6_0, "mcr.microsoft.com/dotnet/aspnet", "6.0-alpine3.14", "3.14", true),
                    (TargetFramework.NET5_0, "mcr.microsoft.com/dotnet/aspnet", "5.0-alpine3.13", "3.13", true),
                    (TargetFramework.NETCOREAPP3_1, "mcr.microsoft.com/dotnet/aspnet", "3.1-alpine3.14", "3.14", true),
                    (TargetFramework.NETCOREAPP2_1, "mcr.microsoft.com/dotnet/aspnet", "2.1-alpine3.12", "3.12", true),
                });

            // centos
            yield return GetInstaller(
                shortName: "centos",
                os: "centos",
                installType: InstallType.RpmX64,

                scenarios: new (string PublishFramework, string Image, string Tag, string OsVersion, bool RunCrashTest)[]
                {
                    (TargetFramework.NET7_0, "andrewlock/dotnet-centos", "7-7.0", "7", true),
                    (TargetFramework.NET6_0, "andrewlock/dotnet-centos", "7-6.0", "7", true),
                    (TargetFramework.NET5_0, "andrewlock/dotnet-centos", "7-5.0", "7", true),
                    (TargetFramework.NETCOREAPP3_1, "andrewlock/dotnet-centos", "7-3.1", "7", true),
                    (TargetFramework.NETCOREAPP2_1, "andrewlock/dotnet-centos", "7-2.1", "7", true),
                });

            // rhel
            yield return GetInstaller(
                shortName: "rhel",
                os: "rhel",
                installType: InstallType.RpmX64,

                scenarios: new (string PublishFramework, string Image, string Tag, string OsVersion, bool RunCrashTest)[]
                {
                    // Image currently contains .NET 11.0.0-rc.3 instead of GA, so disabled until it's rebuilt
                    // (TargetFramework.NET11_0, "andrewlock/dotnet-rhel", "10-11.0", "10", true),
                    (TargetFramework.NET10_0, "andrewlock/dotnet-rhel", "10-10.0", "10", true),
                    // andrewlock/dotnet-rhel:9-9.0 currently has the same digest as 8-9.0, so add it back once it's republished
                    // (TargetFramework.NET9_0, "andrewlock/dotnet-rhel", "9-9.0", "9", true),
                    (TargetFramework.NET9_0, "andrewlock/dotnet-rhel", "8-9.0", "8", true),
                    (TargetFramework.NET7_0, "andrewlock/dotnet-rhel", "8-7.0", "8", true),
                    (TargetFramework.NET6_0, "andrewlock/dotnet-rhel", "8-6.0", "8", true),
                    (TargetFramework.NET5_0, "andrewlock/dotnet-rhel", "8-5.0", "8", true),
                    (TargetFramework.NETCOREAPP3_1, "andrewlock/dotnet-rhel", "8-3.1", "8", true),
                });

            // centos-stream
            yield return GetInstaller(
                shortName: "centos-stream",
                os: "centos-stream",
                installType: InstallType.RpmX64,

                scenarios: new (string PublishFramework, string Image, string Tag, string OsVersion, bool RunCrashTest)[]
                {
                    // Image currently contains .NET 11.0.0-rc.2 instead of GA, so disabled until it's rebuilt
                    // (TargetFramework.NET11_0, "andrewlock/dotnet-centos-stream", "10-11.0", "10", true),
                    // Image currently contains .NET 10.0.0-rc.1 instead of GA, so disabled until it's rebuilt
                    // (TargetFramework.NET10_0, "andrewlock/dotnet-centos-stream", "10-10.0", "10", true),
                    (TargetFramework.NET9_0, "andrewlock/dotnet-centos-stream", "9-9.0", "9", true),
                    (TargetFramework.NET6_0, "andrewlock/dotnet-centos-stream", "9-6.0", "9", true),
                    (TargetFramework.NET6_0, "andrewlock/dotnet-centos-stream", "8-6.0", "8", true),
                    (TargetFramework.NET5_0, "andrewlock/dotnet-centos-stream", "8-5.0", "8", true),
                    (TargetFramework.NETCOREAPP3_1, "andrewlock/dotnet-centos-stream", "8-3.1", "8", true),
                });

            // opensuse
            yield return GetInstaller(
                shortName: "opensuse",
                os: "opensuse",
                installType: InstallType.RpmX64,

                scenarios: new (string PublishFramework, string Image, string Tag, string OsVersion, bool RunCrashTest)[]
                {
                    (TargetFramework.NET11_0, "andrewlock/dotnet-opensuse", "16.1-11.0", "16.1", true),
                    (TargetFramework.NET10_0, "andrewlock/dotnet-opensuse", "16.0-10.0", "16.0", true),
                    (TargetFramework.NET10_0, "andrewlock/dotnet-opensuse", "15-10.0", "15", true),
                    (TargetFramework.NET9_0, "andrewlock/dotnet-opensuse", "15-9.0", "15", true),
                    (TargetFramework.NET7_0, "andrewlock/dotnet-opensuse", "15-7.0", "15", true),
                    (TargetFramework.NET6_0, "andrewlock/dotnet-opensuse", "15-6.0", "15", true),
                    (TargetFramework.NET5_0, "andrewlock/dotnet-opensuse", "15-5.0", "15", true),
                    (TargetFramework.NETCOREAPP3_1, "andrewlock/dotnet-opensuse", "15-3.1", "15", true),
                    (TargetFramework.NETCOREAPP2_1, "andrewlock/dotnet-opensuse", "15-2.1", "15", true),
                });
        }

        static IEnumerable<IEnumerable<SmokeTestScenario>> LinuxMuslInstallerScenarios()
        {
            yield return GetInstaller(
                shortName: "alpine_musl",
                os: "alpine",
                installType: InstallType.TarMuslX64,
                scenarios: new (string PublishFramework, string Image, string Tag, string OsVersion, bool RunCrashTest)[]
                {
                    // TODO: Crash test is flaky in .NET 11, investigate ASAP
                    (TargetFramework.NET11_0, "mcr.microsoft.com/dotnet/aspnet", "11.0-alpine3.24", "3.24", false),
                    (TargetFramework.NET11_0, "mcr.microsoft.com/dotnet/aspnet", "11.0-alpine3.24-composite", "3.24", false),
                    (TargetFramework.NET10_0, "mcr.microsoft.com/dotnet/aspnet", "10.0-alpine3.22", "3.22", true),
                    (TargetFramework.NET10_0, "mcr.microsoft.com/dotnet/aspnet", "10.0-alpine3.22-composite", "3.22", true),
                    // Keep .NET 9 on alpine 3.24 so the crash test still runs there, until the .NET 11 crash test is re-enabled
                    (TargetFramework.NET9_0, "mcr.microsoft.com/dotnet/aspnet", "9.0-alpine3.24", "3.24", true),
                    (TargetFramework.NET9_0, "mcr.microsoft.com/dotnet/aspnet", "9.0-alpine3.24-composite", "3.24", true),
                    (TargetFramework.NET8_0, "mcr.microsoft.com/dotnet/aspnet", "8.0-alpine3.18", "3.18", true),
                    (TargetFramework.NET8_0, "mcr.microsoft.com/dotnet/aspnet", "8.0-alpine3.18-composite", "3.18", true),
                    (TargetFramework.NET7_0, "mcr.microsoft.com/dotnet/aspnet", "7.0-alpine3.16", "3.16", true),
                    (TargetFramework.NET6_0, "mcr.microsoft.com/dotnet/aspnet", "6.0-alpine3.14", "3.14", true),
                    (TargetFramework.NET5_0, "mcr.microsoft.com/dotnet/aspnet", "5.0-alpine3.13", "3.13", true),
                    (TargetFramework.NETCOREAPP3_1, "mcr.microsoft.com/dotnet/aspnet", "3.1-alpine3.14", "3.14", true),
                    (TargetFramework.NETCOREAPP2_1, "mcr.microsoft.com/dotnet/aspnet", "2.1-alpine3.12", "3.12", true),
                });
        }

        static IEnumerable<IEnumerable<SmokeTestScenario>> LinuxArm64InstallerScenarios()
        {
            // The published dotnet-centos images are x64-only. Use the pinned ASP.NET
            // runtime as the source of /usr/share/dotnet for the CentOS 7 fixture.
            yield return GetInstaller(
                shortName: "centos7",
                os: "centos",
                installType: InstallType.TarArm64,
                scenarios: new (string PublishFramework, string Image, string Tag, string OsVersion, bool RunCrashTest)[]
                {
                    (TargetFramework.NET8_0, "mcr.microsoft.com/dotnet/aspnet", "8.0-bookworm-slim", "7", true),
                });

            // This is actually a mix of ubuntu and debian, but they're all in the same MS repository
            yield return GetInstaller(
                shortName: "ubuntu",
                os: "ubuntu",
                installType: InstallType.DebArm64,

                scenarios: new (string PublishFramework, string Image, string Tag, string OsVersion, bool RunCrashTest)[]
                {
                    // MCR does not publish an 11.0-noble tag; resolute (Ubuntu 26.04) is the only Ubuntu-based 11.0 tag
                    (TargetFramework.NET11_0, "mcr.microsoft.com/dotnet/aspnet", "11.0-resolute", "resolute", true),
                    (TargetFramework.NET10_0, "mcr.microsoft.com/dotnet/aspnet", "10.0-noble", "noble", true),
                    (TargetFramework.NET10_0, "mcr.microsoft.com/dotnet/aspnet", "10.0-resolute", "resolute", true),
                    (TargetFramework.NET8_0, "mcr.microsoft.com/dotnet/aspnet", "8.0-bookworm-slim", "bookworm", true),
                    (TargetFramework.NET6_0, "mcr.microsoft.com/dotnet/aspnet", "6.0-bullseye-slim", "bullseye", true),
                    // https://github.com/dotnet/runtime/issues/66707
                    // Arm64 .NET 5 buster-slim images are currently flaky
                    // (TargetFramework.NET5_0, "mcr.microsoft.com/dotnet/aspnet", "5.0-buster-slim", "buster", false),
                    (TargetFramework.NET5_0, "mcr.microsoft.com/dotnet/aspnet", "5.0-focal", "focal", false),
                });

            // Non-lts versions of ubuntu (official Microsoft versions only provide LTS-based images)
            yield return GetInstaller(
                shortName: "ubuntu_interim",
                os: "ubuntu",
                installType: InstallType.DebArm64,

                scenarios: new (string PublishFramework, string Image, string Tag, string OsVersion, bool RunCrashTest)[]
                {
                    (TargetFramework.NET11_0, "andrewlock/dotnet-ubuntu", "26.10-11.0", "stonking", true),
                    // Image currently contains .NET 10.0.0-rc.2 instead of GA, so disabled until it's rebuilt
                    // (TargetFramework.NET10_0, "andrewlock/dotnet-ubuntu", "25.10-10.0", "questing", true),
                    (TargetFramework.NET9_0, "andrewlock/dotnet-ubuntu", "25.04-9.0", "plucky", true),
                });

            // Microsoft stopped pushing debian tags in .NET 10, so using separate repo
            yield return GetInstaller(
                shortName: "debian",
                os: "debian",
                installType: InstallType.DebArm64,

                scenarios: new (string PublishFramework, string Image, string Tag, string OsVersion, bool RunCrashTest)[]
                {
                    // arm64 trixie images currently contain .NET 10.0.0-preview.7 instead of GA, so disabled until they're rebuilt
                    // (TargetFramework.NET11_0, "andrewlock/dotnet-debian", "trixie-11.0", "trixie", true),
                    // (TargetFramework.NET10_0, "andrewlock/dotnet-debian", "trixie-10.0", "trixie", true),
                    (TargetFramework.NET9_0, "andrewlock/dotnet-debian", "trixie-9.0", "trixie", true),
                    (TargetFramework.NET8_0, "andrewlock/dotnet-debian", "trixie-8.0", "trixie", true),
                });

            yield return GetInstaller(
                shortName: "fedora",
                os: "fedora",
                installType: InstallType.RpmArm64,

                scenarios: new (string PublishFramework, string Image, string Tag, string OsVersion, bool RunCrashTest)[]
                {
                    // Fedora 45 ships RPM 6, which rejects unsigned packages by default, so installing our RPM fails with "does not verify: no signature".
                    // Re-enable once we either add --nosignature to the rpm install command, or start signing the RPMs
                    // (TargetFramework.NET11_0, "andrewlock/dotnet-fedora-arm64", "45-11.0", "45", true),
                    (TargetFramework.NET10_0, "andrewlock/dotnet-fedora-arm64", "42-10.0", "42", true),
                    (TargetFramework.NET9_0, "andrewlock/dotnet-fedora-arm64", "40-9.0", "40", true),
                    (TargetFramework.NET7_0, "andrewlock/dotnet-fedora-arm64", "35-7.0", "35", true),
                    (TargetFramework.NET6_0, "andrewlock/dotnet-fedora-arm64", "34-6.0", "34", true),
                    // https://github.com/dotnet/runtime/issues/66707
                    (TargetFramework.NET5_0, "andrewlock/dotnet-fedora-arm64", "35-5.0", "35", false),
                });

            // Alpine tests with the default package
            yield return GetInstaller(
                shortName: "alpine",
                os: "alpine",
                installType: InstallType.TarArm64,

                scenarios: new (string PublishFramework, string Image, string Tag, string OsVersion, bool RunCrashTest)[]
                {
                    (TargetFramework.NET11_0, "mcr.microsoft.com/dotnet/aspnet", "11.0-alpine3.24", "3.24", true),
                    (TargetFramework.NET11_0, "mcr.microsoft.com/dotnet/aspnet", "11.0-alpine3.24-composite", "3.24", true),
                    (TargetFramework.NET10_0, "mcr.microsoft.com/dotnet/aspnet", "10.0-alpine3.22", "3.22", true),
                    (TargetFramework.NET10_0, "mcr.microsoft.com/dotnet/aspnet", "10.0-alpine3.22-composite", "3.22", true),
                    (TargetFramework.NET8_0, "mcr.microsoft.com/dotnet/aspnet", "8.0-alpine3.20", "3.20", true),
                    (TargetFramework.NET8_0, "mcr.microsoft.com/dotnet/aspnet", "8.0-alpine3.19-composite", "3.19", true),
                    (TargetFramework.NET6_0, "mcr.microsoft.com/dotnet/aspnet", "6.0-alpine3.18", "3.18", true),
                });
        }

        // ─────────────────────────────────────────────────────────
        // Chiseled categories
        // ─────────────────────────────────────────────────────────

        static IEnumerable<IEnumerable<SmokeTestScenario>> LinuxChiseledInstallerScenarios()
        {
            yield return GetChiseled(
                isArm64: false,
                shortName: "debian",
                os: "ubuntu",

                scenarios: new (string PublishFramework, string Image, string Tag, string OsVersion)[]
                {
                    (TargetFramework.NET11_0, "mcr.microsoft.com/dotnet/aspnet", "11.0-resolute-chiseled", "resolute"),
                    (TargetFramework.NET11_0, "mcr.microsoft.com/dotnet/aspnet", "11.0-resolute-chiseled-composite", "resolute"),
                    (TargetFramework.NET10_0, "mcr.microsoft.com/dotnet/aspnet", "10.0-resolute-chiseled", "resolute"),
                    (TargetFramework.NET10_0, "mcr.microsoft.com/dotnet/aspnet", "10.0-resolute-chiseled-composite", "resolute"),
                    (TargetFramework.NET9_0, "mcr.microsoft.com/dotnet/aspnet", "9.0-noble-chiseled", "noble"),
                    (TargetFramework.NET9_0, "mcr.microsoft.com/dotnet/aspnet", "9.0-noble-chiseled-composite", "noble"),
                    (TargetFramework.NET8_0, "mcr.microsoft.com/dotnet/aspnet", "8.0-jammy-chiseled", "jammy"),
                    (TargetFramework.NET8_0, "mcr.microsoft.com/dotnet/aspnet", "8.0-jammy-chiseled-composite", "jammy"),
                });
        }

        static IEnumerable<IEnumerable<SmokeTestScenario>> LinuxChiseledArm64InstallerScenarios()
        {
            yield return GetChiseled(
                isArm64: true,
                shortName: "debian",
                os: "ubuntu",

                scenarios: new (string PublishFramework, string Image, string Tag, string OsVersion)[]
                {
                    (TargetFramework.NET11_0, "mcr.microsoft.com/dotnet/aspnet", "11.0-resolute-chiseled", "resolute"),
                    (TargetFramework.NET11_0, "mcr.microsoft.com/dotnet/aspnet", "11.0-resolute-chiseled-composite", "resolute"),
                    (TargetFramework.NET10_0, "mcr.microsoft.com/dotnet/aspnet", "10.0-resolute-chiseled", "resolute"),
                    (TargetFramework.NET10_0, "mcr.microsoft.com/dotnet/aspnet", "10.0-resolute-chiseled-composite", "resolute"),
                    (TargetFramework.NET9_0, "mcr.microsoft.com/dotnet/aspnet", "9.0-noble-chiseled", "noble"),
                    (TargetFramework.NET9_0, "mcr.microsoft.com/dotnet/aspnet", "9.0-noble-chiseled-composite", "noble"),
                    (TargetFramework.NET8_0, "mcr.microsoft.com/dotnet/aspnet", "8.0-jammy-chiseled", "jammy"),
                    (TargetFramework.NET8_0, "mcr.microsoft.com/dotnet/aspnet", "8.0-jammy-chiseled-composite", "jammy"),
                });
        }

        // ─────────────────────────────────────────────────────────
        // NuGet categories
        // ─────────────────────────────────────────────────────────

        static IEnumerable<IEnumerable<SmokeTestScenario>> LinuxNuGetScenarios()
        {
            yield return GetNuGet(
                shortName: "debian",
                os: "debian",
                runtimeId: "linux-x64",
                scenarios: new (string PublishFramework, string Image, string Tag, string OsVersion, bool RunCrashTest)[]
                {
                    (TargetFramework.NET11_0, "mcr.microsoft.com/dotnet/aspnet", "11.0-resolute", "resolute", true),
                    (TargetFramework.NET10_0, "mcr.microsoft.com/dotnet/aspnet", "10.0-resolute", "resolute", true),
                    (TargetFramework.NET9_0, "mcr.microsoft.com/dotnet/aspnet", "9.0-bookworm-slim", "bookworm", true),
                    (TargetFramework.NET9_0, "mcr.microsoft.com/dotnet/aspnet", "9.0-noble", "noble", true),
                    (TargetFramework.NET8_0, "mcr.microsoft.com/dotnet/aspnet", "8.0-jammy", "jammy", true),
                    (TargetFramework.NET6_0, "mcr.microsoft.com/dotnet/aspnet", "6.0-bullseye-slim", "bullseye", true),
                    (TargetFramework.NET5_0, "mcr.microsoft.com/dotnet/aspnet", "5.0-focal", "focal", true),
                    (TargetFramework.NETCOREAPP3_1, "mcr.microsoft.com/dotnet/aspnet", "3.1-bullseye-slim", "bullseye", true),
                    (TargetFramework.NETCOREAPP2_1, "mcr.microsoft.com/dotnet/aspnet", "2.1-stretch-slim", "stretch", true),
                });

            yield return GetNuGet(
                shortName: "fedora",
                os: "fedora",
                runtimeId: "linux-x64",
                scenarios: new (string PublishFramework, string Image, string Tag, string OsVersion, bool RunCrashTest)[]
                {
                    (TargetFramework.NET11_0, "andrewlock/dotnet-fedora", "45-11.0", "45", true),
                    (TargetFramework.NET9_0, "andrewlock/dotnet-fedora", "40-9.0", "40", true),
                    (TargetFramework.NET7_0, "andrewlock/dotnet-fedora", "35-7.0", "35", true),
                    (TargetFramework.NET6_0, "andrewlock/dotnet-fedora", "34-6.0", "34", true),
                    (TargetFramework.NET5_0, "andrewlock/dotnet-fedora", "33-5.0", "33", true),
                    (TargetFramework.NETCOREAPP3_1, "andrewlock/dotnet-fedora", "35-3.1", "35", true),
                    (TargetFramework.NETCOREAPP2_1, "andrewlock/dotnet-fedora", "29-2.1", "29", true),
                });

            yield return GetNuGet(
                shortName: "alpine",
                os: "alpine",
                runtimeId: "linux-musl-x64",
                scenarios: new (string PublishFramework, string Image, string Tag, string OsVersion, bool RunCrashTest)[]
                {
                    // TODO: Crash test is flaky in .NET 11, investigate ASAP
                    (TargetFramework.NET11_0, "mcr.microsoft.com/dotnet/aspnet", "11.0-alpine3.24", "3.24", false),
                    (TargetFramework.NET11_0, "mcr.microsoft.com/dotnet/aspnet", "11.0-alpine3.24-composite", "3.24", false),
                    (TargetFramework.NET10_0, "mcr.microsoft.com/dotnet/aspnet", "10.0-alpine3.22", "3.22", true),
                    (TargetFramework.NET10_0, "mcr.microsoft.com/dotnet/aspnet", "10.0-alpine3.22-composite", "3.22", true),
                    // Keep .NET 9 on alpine 3.24 so the crash test still runs there, until the .NET 11 crash test is re-enabled
                    (TargetFramework.NET9_0, "mcr.microsoft.com/dotnet/aspnet", "9.0-alpine3.24", "3.24", true),
                    (TargetFramework.NET9_0, "mcr.microsoft.com/dotnet/aspnet", "9.0-alpine3.24-composite", "3.24", true),
                    (TargetFramework.NET8_0, "mcr.microsoft.com/dotnet/aspnet", "8.0-alpine3.18", "3.18", true),
                    (TargetFramework.NET8_0, "mcr.microsoft.com/dotnet/aspnet", "8.0-alpine3.18-composite", "3.18", true),
                    (TargetFramework.NET7_0, "mcr.microsoft.com/dotnet/aspnet", "7.0-alpine3.16", "3.16", true),
                    (TargetFramework.NET6_0, "mcr.microsoft.com/dotnet/aspnet", "6.0-alpine3.14", "3.14", true),
                    (TargetFramework.NET5_0, "mcr.microsoft.com/dotnet/aspnet", "5.0-alpine3.14", "3.14", true),
                    (TargetFramework.NETCOREAPP3_1, "mcr.microsoft.com/dotnet/aspnet", "3.1-alpine3.14", "3.14", true),
                    (TargetFramework.NETCOREAPP2_1, "mcr.microsoft.com/dotnet/aspnet", "2.1-alpine3.12", "3.12", true),
                });

            yield return GetNuGet(
                shortName: "centos",
                os: "centos",
                runtimeId: "linux-x64",
                scenarios: new (string PublishFramework, string Image, string Tag, string OsVersion, bool RunCrashTest)[]
                {
                    (TargetFramework.NET7_0, "andrewlock/dotnet-centos", "7-7.0", "7", true),
                    (TargetFramework.NET6_0, "andrewlock/dotnet-centos", "7-6.0", "7", true),
                    (TargetFramework.NET5_0, "andrewlock/dotnet-centos", "7-5.0", "7", true),
                    (TargetFramework.NETCOREAPP3_1, "andrewlock/dotnet-centos", "7-3.1", "7", true),
                    (TargetFramework.NETCOREAPP2_1, "andrewlock/dotnet-centos", "7-2.1", "7", true),
                });

            yield return GetNuGet(
                shortName: "opensuse",
                os: "opensuse",
                runtimeId: "linux-x64",
                scenarios: new (string PublishFramework, string Image, string Tag, string OsVersion, bool RunCrashTest)[]
                {
                    (TargetFramework.NET11_0, "andrewlock/dotnet-opensuse", "16.1-11.0", "16.1", true),
                    (TargetFramework.NET10_0, "andrewlock/dotnet-opensuse", "15-10.0", "15", true),
                    (TargetFramework.NET9_0, "andrewlock/dotnet-opensuse", "15-9.0", "15", true),
                    (TargetFramework.NET7_0, "andrewlock/dotnet-opensuse", "15-7.0", "15", true),
                    (TargetFramework.NET6_0, "andrewlock/dotnet-opensuse", "15-6.0", "15", true),
                    (TargetFramework.NET5_0, "andrewlock/dotnet-opensuse", "15-5.0", "15", true),
                    (TargetFramework.NETCOREAPP3_1, "andrewlock/dotnet-opensuse", "15-3.1", "15", true),
                    (TargetFramework.NETCOREAPP2_1, "andrewlock/dotnet-opensuse", "15-2.1", "15", true),
                });
        }

        static IEnumerable<IEnumerable<SmokeTestScenario>> LinuxNuGetArm64Scenarios()
        {
            // This is actually a mix of ubuntu and debian, but they're all in the same MS repository
            yield return GetNuGet(
                shortName: "ubuntu",
                os: "ubuntu",
                runtimeId: "linux-arm64",
                scenarios: new (string PublishFramework, string Image, string Tag, string OsVersion, bool RunCrashTest)[]
                {
                    (TargetFramework.NET11_0, "mcr.microsoft.com/dotnet/aspnet", "11.0-resolute", "resolute", true),
                    (TargetFramework.NET10_0, "mcr.microsoft.com/dotnet/aspnet", "10.0-resolute", "resolute", true),
                    (TargetFramework.NET9_0, "mcr.microsoft.com/dotnet/aspnet", "9.0-noble", "noble", true),
                    (TargetFramework.NET8_0, "mcr.microsoft.com/dotnet/aspnet", "8.0-bookworm-slim", "bookworm", true),
                    (TargetFramework.NET8_0, "mcr.microsoft.com/dotnet/aspnet", "8.0-jammy", "jammy", true),
                    (TargetFramework.NET6_0, "mcr.microsoft.com/dotnet/aspnet", "6.0-bullseye-slim", "bullseye", true),
                    // Arm64 .NET 5 buster-slim images are currently flaky
                    // (TargetFramework.NET5_0, "mcr.microsoft.com/dotnet/aspnet", "5.0-buster-slim", "buster", false),
                    (TargetFramework.NET5_0, "mcr.microsoft.com/dotnet/aspnet", "5.0-focal", "focal", false),
                });

            // Microsoft stopped pushing debian tags in .NET 10, so using separate repo
            yield return GetNuGet(
                shortName: "debian",
                os: "debian",
                runtimeId: "linux-arm64",
                scenarios: new (string PublishFramework, string Image, string Tag, string OsVersion, bool RunCrashTest)[]
                {
                    // arm64 trixie images currently contain .NET 10.0.0-preview.7 instead of GA, so disabled until they're rebuilt
                    // (TargetFramework.NET11_0, "andrewlock/dotnet-debian", "trixie-11.0", "trixie", true),
                    // (TargetFramework.NET10_0, "andrewlock/dotnet-debian", "trixie-10.0", "trixie", true),
                });

            yield return GetNuGet(
                shortName: "alpine",
                os: "alpine",
                runtimeId: "linux-musl-arm64",
                scenarios: new (string PublishFramework, string Image, string Tag, string OsVersion, bool RunCrashTest)[]
                {
                    (TargetFramework.NET11_0, "mcr.microsoft.com/dotnet/aspnet", "11.0-alpine3.24", "3.24", true),
                    (TargetFramework.NET11_0, "mcr.microsoft.com/dotnet/aspnet", "11.0-alpine3.24-composite", "3.24", true),
                    (TargetFramework.NET10_0, "mcr.microsoft.com/dotnet/aspnet", "10.0-alpine3.22", "3.22", true),
                    (TargetFramework.NET10_0, "mcr.microsoft.com/dotnet/aspnet", "10.0-alpine3.22-composite", "3.22", true),
                    (TargetFramework.NET8_0, "mcr.microsoft.com/dotnet/aspnet", "8.0-alpine3.20", "3.20", true),
                    (TargetFramework.NET8_0, "mcr.microsoft.com/dotnet/aspnet", "8.0-alpine3.19-composite", "3.19", true),
                    (TargetFramework.NET6_0, "mcr.microsoft.com/dotnet/aspnet", "6.0-alpine3.18", "3.18", true),
                });
        }

        static IEnumerable<IEnumerable<SmokeTestScenario>> LinuxAzureFunctionsNuGetScenarios()
        {
            yield return GetAzureFunctionsNuGet(
                shortName: "debian",
                os: "debian",
                runtimeId: "linux-x64",
                scenarios: new (string PublishFramework, string Image, string Tag, string OsVersion)[]
                {
                    // MCR does not publish an 11.0-noble tag; resolute (Ubuntu 26.04) is the only Ubuntu-based 11.0 tag
                    (TargetFramework.NET11_0, "mcr.microsoft.com/dotnet/aspnet", "11.0-resolute", "resolute"),
                    (TargetFramework.NET10_0, "mcr.microsoft.com/dotnet/aspnet", "10.0-noble", "noble"),
                    (TargetFramework.NET10_0, "mcr.microsoft.com/dotnet/aspnet", "10.0-resolute", "resolute"),
                    (TargetFramework.NET6_0, "mcr.microsoft.com/dotnet/aspnet", "6.0-bullseye-slim", "bullseye"),
                });

            yield return GetAzureFunctionsNuGet(
                shortName: "centos",
                os: "centos",
                runtimeId: "linux-x64",
                scenarios: new (string PublishFramework, string Image, string Tag, string OsVersion)[]
                {
                    (TargetFramework.NET6_0, "andrewlock/dotnet-centos", "7-6.0", "7"),
                });

            yield return GetAzureFunctionsNuGet(
                shortName: "opensuse",
                os: "opensuse",
                runtimeId: "linux-x64",
                scenarios: new (string PublishFramework, string Image, string Tag, string OsVersion)[]
                {
                    (TargetFramework.NET10_0, "andrewlock/dotnet-opensuse", "15-10.0", "15"),
                });
        }

        // ─────────────────────────────────────────────────────────
        // DotnetTool categories
        // ─────────────────────────────────────────────────────────

        static IEnumerable<IEnumerable<SmokeTestScenario>> LinuxDotnetToolScenarios()
        {
            // This is actually a mix of ubuntu and debian, but they're all in the same MS repository
            yield return GetDotnetTool(
                shortName: "ubuntu",
                os: "ubuntu",
                runtimeId: "linux-x64",
                scenarios: new (string PublishFramework, string Image, string Tag, string OsVersion, bool RunCrashTest)[]
                {
                    (TargetFramework.NET11_0, "mcr.microsoft.com/dotnet/aspnet", "11.0-resolute", "resolute", true),
                    (TargetFramework.NET10_0, "mcr.microsoft.com/dotnet/aspnet", "10.0-resolute", "resolute", true),
                    (TargetFramework.NET9_0, "mcr.microsoft.com/dotnet/aspnet", "9.0-bookworm-slim", "bookworm", true),
                    (TargetFramework.NET9_0, "mcr.microsoft.com/dotnet/aspnet", "9.0-noble", "noble", true),
                    (TargetFramework.NET8_0, "mcr.microsoft.com/dotnet/aspnet", "8.0-jammy", "jammy", true),
                    (TargetFramework.NET6_0, "mcr.microsoft.com/dotnet/aspnet", "6.0-bullseye-slim", "bullseye", true),
                    (TargetFramework.NET5_0, "mcr.microsoft.com/dotnet/aspnet", "5.0-focal", "focal", true),
                    (TargetFramework.NETCOREAPP3_1, "mcr.microsoft.com/dotnet/aspnet", "3.1-bullseye-slim", "bullseye", true),
                    (TargetFramework.NETCOREAPP2_1, "mcr.microsoft.com/dotnet/aspnet", "2.1-stretch-slim", "stretch", true),
                });

            // Microsoft stopped pushing debian tags in .NET 10, so using separate repo
            yield return GetDotnetTool(
                shortName: "debian",
                os: "debian",
                runtimeId: "linux-x64",
                scenarios: new (string PublishFramework, string Image, string Tag, string OsVersion, bool RunCrashTest)[]
                {
                    (TargetFramework.NET10_0, "andrewlock/dotnet-debian", "trixie-10.0", "trixie", true),
                });

            yield return GetDotnetTool(
                shortName: "fedora",
                os: "fedora",
                runtimeId: "linux-x64",
                scenarios: new (string PublishFramework, string Image, string Tag, string OsVersion, bool RunCrashTest)[]
                {
                    (TargetFramework.NET11_0, "andrewlock/dotnet-fedora", "45-11.0", "45", true),
                    (TargetFramework.NET9_0, "andrewlock/dotnet-fedora", "40-9.0", "40", true),
                    (TargetFramework.NET7_0, "andrewlock/dotnet-fedora", "35-7.0", "35", true),
                    (TargetFramework.NET6_0, "andrewlock/dotnet-fedora", "34-6.0", "34", true),
                    (TargetFramework.NET5_0, "andrewlock/dotnet-fedora", "33-5.0", "33", true),
                    (TargetFramework.NETCOREAPP3_1, "andrewlock/dotnet-fedora", "35-3.1", "35", true),
                    (TargetFramework.NETCOREAPP2_1, "andrewlock/dotnet-fedora", "29-2.1", "29", true),
                });

            yield return GetDotnetTool(
                shortName: "centos",
                os: "centos",
                runtimeId: "linux-x64",
                scenarios: new (string PublishFramework, string Image, string Tag, string OsVersion, bool RunCrashTest)[]
                {
                    (TargetFramework.NET7_0, "andrewlock/dotnet-centos", "7-7.0", "7", true),
                    (TargetFramework.NET6_0, "andrewlock/dotnet-centos", "7-6.0", "7", true),
                    (TargetFramework.NET5_0, "andrewlock/dotnet-centos", "7-5.0", "7", true),
                    (TargetFramework.NETCOREAPP3_1, "andrewlock/dotnet-centos", "7-3.1", "7", true),
                    (TargetFramework.NETCOREAPP2_1, "andrewlock/dotnet-centos", "7-2.1", "7", true),
                });

            yield return GetDotnetTool(
                shortName: "opensuse",
                os: "opensuse",
                runtimeId: "linux-x64",
                scenarios: new (string PublishFramework, string Image, string Tag, string OsVersion, bool RunCrashTest)[]
                {
                    (TargetFramework.NET11_0, "andrewlock/dotnet-opensuse", "16.1-11.0", "16.1", true),
                    (TargetFramework.NET10_0, "andrewlock/dotnet-opensuse", "15-10.0", "15", true),
                    (TargetFramework.NET9_0, "andrewlock/dotnet-opensuse", "15-9.0", "15", true),
                    (TargetFramework.NET7_0, "andrewlock/dotnet-opensuse", "15-7.0", "15", true),
                    (TargetFramework.NET6_0, "andrewlock/dotnet-opensuse", "15-6.0", "15", true),
                    (TargetFramework.NET5_0, "andrewlock/dotnet-opensuse", "15-5.0", "15", true),
                    (TargetFramework.NETCOREAPP3_1, "andrewlock/dotnet-opensuse", "15-3.1", "15", true),
                    (TargetFramework.NETCOREAPP2_1, "andrewlock/dotnet-opensuse", "15-2.1", "15", true),
                });
        }

        static IEnumerable<IEnumerable<SmokeTestScenario>> LinuxDotnetToolArm64Scenarios()
        {
            // This is actually a mix of ubuntu and debian, but they're all in the same MS repository
            yield return GetDotnetTool(
                shortName: "ubuntu",
                os: "ubuntu",
                runtimeId: "linux-arm64",
                scenarios: new (string PublishFramework, string Image, string Tag, string OsVersion, bool RunCrashTest)[]
                {
                    (TargetFramework.NET11_0, "mcr.microsoft.com/dotnet/aspnet", "11.0-resolute", "resolute", true),
                    (TargetFramework.NET10_0, "mcr.microsoft.com/dotnet/aspnet", "10.0-resolute", "resolute", true),
                    (TargetFramework.NET9_0, "mcr.microsoft.com/dotnet/aspnet", "9.0-bookworm-slim", "bookworm", true),
                    (TargetFramework.NET9_0, "mcr.microsoft.com/dotnet/aspnet", "9.0-noble", "noble", true),
                    (TargetFramework.NET8_0, "mcr.microsoft.com/dotnet/aspnet", "8.0-jammy", "jammy", true),
                    (TargetFramework.NET6_0, "mcr.microsoft.com/dotnet/aspnet", "6.0-bullseye-slim", "bullseye", true),
                    // Arm64 .NET 5 buster-slim images are currently flaky
                    // (TargetFramework.NET5_0, "mcr.microsoft.com/dotnet/aspnet", "5.0-buster-slim", "buster", false),
                    (TargetFramework.NET5_0, "mcr.microsoft.com/dotnet/aspnet", "5.0-focal", "focal", false),
                });

            // Microsoft stopped pushing debian tags in .NET 10, so using separate repo
            yield return GetDotnetTool(
                shortName: "debian",
                os: "debian",
                runtimeId: "linux-arm64",
                scenarios: new (string PublishFramework, string Image, string Tag, string OsVersion, bool RunCrashTest)[]
                {
                    // arm64 trixie images currently contain .NET 10.0.0-preview.7 instead of GA, so disabled until they're rebuilt
                    // (TargetFramework.NET11_0, "andrewlock/dotnet-debian", "trixie-11.0", "trixie", true),
                    // (TargetFramework.NET10_0, "andrewlock/dotnet-debian", "trixie-10.0", "trixie", true),
                });

        }

        // ─────────────────────────────────────────────────────────
        // Musl DotnetTool categories (Alpine)
        // ─────────────────────────────────────────────────────────

        static IEnumerable<IEnumerable<SmokeTestScenario>> LinuxMuslDotnetToolScenarios()
        {
            yield return GetDotnetTool(
                shortName: "alpine",
                os: "alpine",
                runtimeId: "linux-musl-x64",
                scenarios: new (string PublishFramework, string Image, string Tag, string OsVersion, bool RunCrashTest)[]
                {
                    // TODO: Crash test is flaky in .NET 11, investigate ASAP
                    (TargetFramework.NET11_0, "mcr.microsoft.com/dotnet/aspnet", "11.0-alpine3.24", "3.24", false),
                    (TargetFramework.NET11_0, "mcr.microsoft.com/dotnet/aspnet", "11.0-alpine3.24-composite", "3.24", false),
                    (TargetFramework.NET10_0, "mcr.microsoft.com/dotnet/aspnet", "10.0-alpine3.22", "3.22", true),
                    (TargetFramework.NET10_0, "mcr.microsoft.com/dotnet/aspnet", "10.0-alpine3.22-composite", "3.22", true),
                    // Keep .NET 9 on alpine 3.24 so the crash test still runs there, until the .NET 11 crash test is re-enabled
                    (TargetFramework.NET9_0, "mcr.microsoft.com/dotnet/aspnet", "9.0-alpine3.24", "3.24", true),
                    (TargetFramework.NET9_0, "mcr.microsoft.com/dotnet/aspnet", "9.0-alpine3.24-composite", "3.24", true),
                    (TargetFramework.NET8_0, "mcr.microsoft.com/dotnet/aspnet", "8.0-alpine3.18", "3.18", true),
                    (TargetFramework.NET8_0, "mcr.microsoft.com/dotnet/aspnet", "8.0-alpine3.18-composite", "3.18", true),
                    (TargetFramework.NET7_0, "mcr.microsoft.com/dotnet/aspnet", "7.0-alpine3.16", "3.16", true),
                    (TargetFramework.NET6_0, "mcr.microsoft.com/dotnet/aspnet", "6.0-alpine3.14", "3.14", true),
                    (TargetFramework.NET5_0, "mcr.microsoft.com/dotnet/aspnet", "5.0-alpine3.14", "3.14", true),
                    (TargetFramework.NETCOREAPP3_1, "mcr.microsoft.com/dotnet/aspnet", "3.1-alpine3.14", "3.14", true),
                    (TargetFramework.NETCOREAPP2_1, "mcr.microsoft.com/dotnet/aspnet", "2.1-alpine3.12", "3.12", true),
                });
        }

        static IEnumerable<IEnumerable<SmokeTestScenario>> LinuxMuslDotnetToolArm64Scenarios()
        {
            yield return GetDotnetTool(
                shortName: "alpine",
                os: "alpine",
                runtimeId: "linux-musl-arm64",
                scenarios: new (string PublishFramework, string Image, string Tag, string OsVersion, bool RunCrashTest)[]
                {
                    (TargetFramework.NET11_0, "mcr.microsoft.com/dotnet/aspnet", "11.0-alpine3.24", "3.24", true),
                    (TargetFramework.NET11_0, "mcr.microsoft.com/dotnet/aspnet", "11.0-alpine3.24-composite", "3.24", true),
                    (TargetFramework.NET10_0, "mcr.microsoft.com/dotnet/aspnet", "10.0-alpine3.22", "3.22", true),
                    (TargetFramework.NET10_0, "mcr.microsoft.com/dotnet/aspnet", "10.0-alpine3.22-composite", "3.22", true),
                    (TargetFramework.NET8_0, "mcr.microsoft.com/dotnet/aspnet", "8.0-alpine3.19", "3.19", true),
                    (TargetFramework.NET8_0, "mcr.microsoft.com/dotnet/aspnet", "8.0-alpine3.19-composite", "3.19", true),
                    (TargetFramework.NET6_0, "mcr.microsoft.com/dotnet/aspnet", "6.0-alpine3.18", "3.18", true),
                });
        }

        // ─────────────────────────────────────────────────────────
        // DotnetToolNuget category
        // ─────────────────────────────────────────────────────────

        static IEnumerable<IEnumerable<SmokeTestScenario>> LinuxDotnetToolNugetScenarios()
        {
            // This is actually a mix of ubuntu and debian, but they're all in the same MS repository
            // Uses mcr.microsoft.com/dotnet/sdk (not aspnet!) as base image
            yield return GetDotnetToolNuget(
                shortName: "ubuntu",
                os: "ubuntu",
                runtimeId: "linux-x64",
                scenarios: new (string PublishFramework, string Image, string Tag, string OsVersion, bool RunCrashTest)[]
                {
                    (TargetFramework.NET11_0, "mcr.microsoft.com/dotnet/sdk", "11.0-resolute", "resolute", true),
                    (TargetFramework.NET10_0, "mcr.microsoft.com/dotnet/sdk", "10.0-resolute", "resolute", true),
                    (TargetFramework.NET9_0, "mcr.microsoft.com/dotnet/sdk", "9.0-bookworm-slim", "bookworm", true),
                    (TargetFramework.NET9_0, "mcr.microsoft.com/dotnet/sdk", "9.0-noble", "noble", true),
                    (TargetFramework.NET8_0, "mcr.microsoft.com/dotnet/sdk", "8.0-jammy", "jammy", true),
                    (TargetFramework.NET6_0, "mcr.microsoft.com/dotnet/sdk", "6.0-bullseye-slim", "bullseye", true),
                    (TargetFramework.NETCOREAPP3_1, "mcr.microsoft.com/dotnet/sdk", "3.1-bullseye", "bullseye", true),
                });

            yield return GetDotnetToolNuget(
                shortName: "alpine",
                os: "alpine",
                runtimeId: "linux-musl-x64",
                scenarios: new (string PublishFramework, string Image, string Tag, string OsVersion, bool RunCrashTest)[]
                {
                    // TODO: Crash test is flaky in .NET 11, investigate ASAP
                    (TargetFramework.NET11_0, "mcr.microsoft.com/dotnet/sdk", "11.0-alpine3.24", "3.24", false),
                    (TargetFramework.NET10_0, "mcr.microsoft.com/dotnet/sdk", "10.0-alpine3.22", "3.22", true),
                    // Keep .NET 9 on alpine 3.24 so the crash test still runs there, until the .NET 11 crash test is re-enabled
                    (TargetFramework.NET9_0, "mcr.microsoft.com/dotnet/sdk", "9.0-alpine3.24", "3.24", true),
                    (TargetFramework.NET8_0, "mcr.microsoft.com/dotnet/sdk", "8.0-alpine3.18", "3.18", true),
                    (TargetFramework.NET6_0, "mcr.microsoft.com/dotnet/sdk", "6.0-alpine3.16", "3.16", true),
                    (TargetFramework.NETCOREAPP3_1, "mcr.microsoft.com/dotnet/sdk", "3.1-alpine3.15", "3.15", true),
                });
        }

        // ─────────────────────────────────────────────────────────
        // Trimming category
        // ─────────────────────────────────────────────────────────

        static IEnumerable<IEnumerable<SmokeTestScenario>> LinuxTrimmingScenarios()
        {
            // This is actually a mix of ubuntu and debian, but they're all in the same MS repository
            yield return GetTrimming(
                shortName: "ubuntu",
                os: "ubuntu",
                installType: InstallType.DebX64,

                runtimeId: "linux-x64",
                scenarios: new (string PublishFramework, string Image, string Tag, string OsVersion)[]
                {
                    (TargetFramework.NET11_0, "mcr.microsoft.com/dotnet/aspnet", "11.0-resolute", "resolute"),
                    (TargetFramework.NET10_0, "mcr.microsoft.com/dotnet/aspnet", "10.0-resolute", "resolute"),
                    (TargetFramework.NET9_0, "mcr.microsoft.com/dotnet/aspnet", "9.0-noble", "noble"),
                    (TargetFramework.NET9_0, "mcr.microsoft.com/dotnet/aspnet", "9.0-bookworm-slim", "bookworm"),
                    (TargetFramework.NET8_0, "mcr.microsoft.com/dotnet/aspnet", "8.0-jammy", "jammy"),
                });

            // Microsoft stopped pushing debian tags in .NET 10, so using separate repo
            yield return GetTrimming(
                shortName: "debian",
                os: "debian",
                installType: InstallType.DebX64,

                runtimeId: "linux-x64",
                scenarios: new (string PublishFramework, string Image, string Tag, string OsVersion)[]
                {
                    (TargetFramework.NET10_0, "andrewlock/dotnet-debian", "trixie-10.0", "trixie"),
                });

            yield return GetTrimming(
                shortName: "rhel",
                os: "rhel",
                installType: InstallType.RpmX64,

                runtimeId: "linux-x64",
                scenarios: new (string PublishFramework, string Image, string Tag, string OsVersion)[]
                {
                    // Image currently contains .NET 11.0.0-rc.3 instead of GA, so disabled until it's rebuilt
                    // (TargetFramework.NET11_0, "andrewlock/dotnet-rhel", "10-11.0", "10"),
                    (TargetFramework.NET10_0, "andrewlock/dotnet-rhel", "10-10.0", "10"),
                    // andrewlock/dotnet-rhel:9-9.0 currently has the same digest as 8-9.0, so add it back once it's republished
                    // (TargetFramework.NET9_0, "andrewlock/dotnet-rhel", "9-9.0", "9"),
                    (TargetFramework.NET9_0, "andrewlock/dotnet-rhel", "8-9.0", "8"),
                });

            yield return GetTrimming(
                shortName: "opensuse",
                os: "opensuse",
                installType: InstallType.RpmX64,

                runtimeId: "linux-x64",
                scenarios: new (string PublishFramework, string Image, string Tag, string OsVersion)[]
                {
                    (TargetFramework.NET11_0, "andrewlock/dotnet-opensuse", "16.1-11.0", "16.1"),
                    (TargetFramework.NET10_0, "andrewlock/dotnet-opensuse", "15-10.0", "15"),
                    (TargetFramework.NET9_0, "andrewlock/dotnet-opensuse", "15-9.0", "15"),
                });
        }

        static IEnumerable<IEnumerable<SmokeTestScenario>> LinuxMuslTrimmingScenarios()
        {
            yield return GetTrimming(
                shortName: "alpine_musl",
                os: "alpine",
                installType: InstallType.TarMuslX64,
                runtimeId: "linux-musl-x64",
                scenarios: new (string PublishFramework, string Image, string Tag, string OsVersion)[]
                {
                    (TargetFramework.NET11_0, "mcr.microsoft.com/dotnet/aspnet", "11.0-alpine3.24", "3.24"),
                    (TargetFramework.NET11_0, "mcr.microsoft.com/dotnet/aspnet", "11.0-alpine3.24-composite", "3.24"),
                    (TargetFramework.NET10_0, "mcr.microsoft.com/dotnet/aspnet", "10.0-alpine3.22", "3.22"),
                    (TargetFramework.NET10_0, "mcr.microsoft.com/dotnet/aspnet", "10.0-alpine3.22-composite", "3.22"),
                    (TargetFramework.NET8_0, "mcr.microsoft.com/dotnet/aspnet", "8.0-alpine3.18", "3.18"),
                    (TargetFramework.NET8_0, "mcr.microsoft.com/dotnet/aspnet", "8.0-alpine3.18-composite", "3.18"),
                });
        }

        static IEnumerable<IEnumerable<SmokeTestScenario>> LinuxSelfInstrumentScenarios()
        {
            yield return new SmokeTestScenario[]
            {
                new SelfInstrumentScenario
                {
                    ShortName = "debian",
                    PublishFramework = TargetFramework.NET6_0,
                    RuntimeTag = "6.0-bullseye-slim",
                    DockerImageRepo = "mcr.microsoft.com/dotnet/aspnet",
                    Os = "debian",
                    OsVersion = "bullseye",
                    InstallType = InstallType.DebX64,
                    RunCrashTest = true,
                },
            };
        }

        // ─────────────────────────────────────────────────────────
        // Helper methods for creating scenarios
        // ─────────────────────────────────────────────────────────

        static IEnumerable<InstallerScenario> GetInstaller(
            string shortName,
            string os,
            InstallType installType,
            params (string PublishFramework, string Image, string Tag, string OsVersion, bool RunCrashTest)[] scenarios)
            => scenarios.Select(scenario => new InstallerScenario
            {
                ShortName = shortName,
                PublishFramework = scenario.PublishFramework,
                RuntimeTag = scenario.Tag,
                DockerImageRepo = scenario.Image,
                InstallType = installType,
                Os = os,
                OsVersion = scenario.OsVersion,
                RunCrashTest = scenario.RunCrashTest,
            });

        static IEnumerable<ChiseledScenario> GetChiseled(
            bool isArm64,
            string shortName,
            string os,
            params (string PublishFramework, string Image, string Tag, string OsVersion)[] scenarios)
            => scenarios.Select(scenario => new ChiseledScenario
            {
                IsArm64 = isArm64,
                ShortName = shortName,
                PublishFramework = scenario.PublishFramework,
                RuntimeTag = scenario.Tag,
                DockerImageRepo = scenario.Image,
                Os = os,
                OsVersion = scenario.OsVersion,
            });

        static IEnumerable<NuGetScenario> GetNuGet(
            string shortName,
            string os,
            string runtimeId,
            params (string PublishFramework, string Image, string Tag, string OsVersion, bool RunCrashTest)[] scenarios)
            => scenarios.Select(scenario => new NuGetScenario
            {
                ShortName = shortName,
                PublishFramework = scenario.PublishFramework,
                RuntimeTag = scenario.Tag,
                DockerImageRepo = scenario.Image,
                RuntimeId = runtimeId,
                Os = os,
                OsVersion = scenario.OsVersion,
                RunCrashTest = scenario.RunCrashTest,
                NuGetPackageName = Projects.DatadogTraceBundle,
                IncludeDdDotnetScenario = true,
            });

        static IEnumerable<NuGetScenario> GetAzureFunctionsNuGet(
            string shortName,
            string os,
            string runtimeId,
            params (string PublishFramework, string Image, string Tag, string OsVersion)[] scenarios)
            => scenarios.Select(scenario => new NuGetScenario
            {
                ShortName = shortName,
                PublishFramework = scenario.PublishFramework,
                RuntimeTag = scenario.Tag,
                DockerImageRepo = scenario.Image,
                RuntimeId = runtimeId,
                Os = os,
                OsVersion = scenario.OsVersion,
                RunCrashTest = false, // there's no profiler, so we have no crash tracking
                NuGetPackageName = Projects.DatadogAzureFunctions,
            });

        static IEnumerable<DotnetToolScenario> GetDotnetTool(
            string shortName,
            string os,
            string runtimeId,
            (string PublishFramework, string Image, string Tag, string OsVersion, bool RunCrashTest)[] scenarios)
            => scenarios.Select(scenario => new DotnetToolScenario
            {
                ShortName = shortName,
                PublishFramework = scenario.PublishFramework,
                RuntimeTag = scenario.Tag,
                DockerImageRepo = scenario.Image,
                RuntimeId = runtimeId,
                Os = os,
                OsVersion = scenario.OsVersion,
                RunCrashTest = scenario.RunCrashTest,
            });

        static IEnumerable<DotnetToolNugetScenario> GetDotnetToolNuget(
            string shortName,
            string os,
            string runtimeId,
            (string PublishFramework, string Image, string Tag, string OsVersion, bool RunCrashTest)[] scenarios)
            => scenarios.Select(scenario => new DotnetToolNugetScenario
            {
                ShortName = shortName,
                PublishFramework = scenario.PublishFramework,
                RuntimeTag = scenario.Tag,
                DockerImageRepo = scenario.Image,
                RuntimeId = runtimeId,
                Os = os,
                OsVersion = scenario.OsVersion,
                RunCrashTest = scenario.RunCrashTest,
            });

        static IEnumerable<TrimmingScenario> GetTrimming(
            string shortName,
            string os,
            InstallType installType,
            string runtimeId,
            params (string PublishFramework, string Image, string Tag, string OsVersion)[] scenarios)
        {
            var packages = new[]
            {
                (name: "Datadog.Trace", suffix: "", packageShortName: "ddtrace"),
                (name: "Datadog.Trace.Trimming", suffix: "-prerelease", packageShortName: "ddtrace_trimming"),
            };

            return from scenario in scenarios
                   from package in packages
                   select new TrimmingScenario
                   {
                       ShortName = $"{package.packageShortName}_{shortName}",
                       PublishFramework = scenario.PublishFramework,
                       RuntimeTag = scenario.Tag,
                       DockerImageRepo = scenario.Image,
                       InstallType = installType,
                       RuntimeId = runtimeId,
                       PackageName = package.name,
                       PackageVersionSuffix = package.suffix,
                       Os = os,
                       OsVersion = scenario.OsVersion,
                       RunCrashTest = false,
                   };
        }

        // ─────────────────────────────────────────────────────────
        // Windows categories
        // ─────────────────────────────────────────────────────────

        static string GetInstallerChannel(string publishFramework) =>
            publishFramework.Replace("netcoreapp", string.Empty)
                            .Replace("net", string.Empty);

        static (TargetFramework PublishFramework, string Tag, string OsVersion)[] GetWindowsRuntimeImages() =>
            new []
            {
                // .NET 11 dropped the windowsservercore-ltsc2022 tag; only ltsc2025 are published
                // So everything switches to 2025
                (TargetFramework.NET11_0, "11.0-windowsservercore-ltsc2025", "servercore-2025"),
                (TargetFramework.NET10_0, "10.0-windowsservercore-ltsc2025", "servercore-2025"),
                (TargetFramework.NET9_0, "9.0-windowsservercore-ltsc2025", "servercore-2025"),
                (TargetFramework.NET8_0, "8.0-windowsservercore-ltsc2025", "servercore-2025"),
            };

        static IEnumerable<IEnumerable<SmokeTestScenario>> WindowsMsiScenarios()
        {
            // MSI: x64 with and without 32-bit runtime
            var platforms = new (string platform, bool enable32Bit)[]
            {
                ("x64", false),
                ("x64", true),
            };

            yield return from platform in platforms
                         from image in GetWindowsRuntimeImages()
                         let channel32Bit = platform.enable32Bit
                             ? GetInstallerChannel(image.PublishFramework)
                             : ""
                         select new WindowsMsiScenario
                         {
                             ShortName = $"{platform.platform}_{(platform.enable32Bit ? "32bit" : "64bit")}",
                             PublishFramework = image.PublishFramework,
                             RuntimeTag = image.Tag,
                             DockerImageRepo = "mcr.microsoft.com/dotnet/aspnet",
                             Os = "windows",
                             OsVersion = image.OsVersion,
                             RunCrashTest = false,
                             Channel32Bit = channel32Bit,
                         };
        }

        static IEnumerable<IEnumerable<SmokeTestScenario>> WindowsNuGetScenarios()
        {
            // NuGet: x64 and x86
            var platforms = new[] { "x64", "x86" };

            yield return from platform in platforms
                         from image in GetWindowsRuntimeImages()
                         let channel32Bit = platform == "x86"
                             ? GetInstallerChannel(image.PublishFramework)
                             : ""
                         select new WindowsNuGetScenario
                         {
                             ShortName = $"{platform}",
                             PublishFramework = image.PublishFramework,
                             RuntimeTag = image.Tag,
                             DockerImageRepo = "mcr.microsoft.com/dotnet/aspnet",
                             Os = "windows",
                             OsVersion = image.OsVersion,
                             RunCrashTest = false,
                             Channel32Bit = channel32Bit,
                             RelativeProfilerPath = $"datadog/win-{platform}/Datadog.Trace.ClrProfiler.Native.dll",
                             NuGetPackageName = Projects.DatadogTraceBundle,
                             IncludeDdDotnetScenario = true,
                         };
        }

        static IEnumerable<IEnumerable<SmokeTestScenario>> WindowsAzureFunctionsNuGetScenarios()
        {
            // NuGet: x64 and x86
            var platforms = new[] { "x64", "x86" };

            yield return from platform in platforms
                         from image in GetWindowsRuntimeImages()
                        // just test the latest version and the highest and lowest LTS versions for brevity
                         where image.PublishFramework == TargetFramework.NET11_0 || image.PublishFramework == TargetFramework.NET10_0 || image.PublishFramework == TargetFramework.NET8_0
                         let channel32Bit = platform == "x86"
                             ? GetInstallerChannel(image.PublishFramework)
                             : ""
                         select new WindowsNuGetScenario
                         {
                             ShortName = $"{platform}",
                             PublishFramework = image.PublishFramework,
                             RuntimeTag = image.Tag,
                             DockerImageRepo = "mcr.microsoft.com/dotnet/aspnet",
                             Os = "windows",
                             OsVersion = image.OsVersion,
                             RunCrashTest = false,
                             Channel32Bit = channel32Bit,
                             RelativeProfilerPath = $"datadog/win-{platform}/Datadog.Trace.ClrProfiler.Native.dll",
                             NuGetPackageName = Projects.DatadogAzureFunctions,
                             IncludeDdDotnetScenario = false,
                         };
        }

        static IEnumerable<IEnumerable<SmokeTestScenario>> WindowsDotnetToolScenarios()
        {
            // DotnetTool: x64 and x86
            var platforms = new[] { "x64", "x86" };

            yield return from platform in platforms
                         from image in GetWindowsRuntimeImages()
                         let channel32Bit = platform == "x86"
                             ? GetInstallerChannel(image.PublishFramework)
                             : ""
                         select new WindowsDotnetToolScenario
                         {
                             ShortName = $"{platform}",
                             PublishFramework = image.PublishFramework,
                             RuntimeTag = image.Tag,
                             DockerImageRepo = "mcr.microsoft.com/dotnet/aspnet",
                             Os = "windows",
                             OsVersion = image.OsVersion,
                             RunCrashTest = false,
                             Channel32Bit = channel32Bit,
                         };
        }

        static IEnumerable<IEnumerable<SmokeTestScenario>> WindowsTracerHomeScenarios()
        {
            // TracerHome: x64 and x86
            var platforms = new[] { "x64", "x86" };

            yield return from platform in platforms
                         from image in GetWindowsRuntimeImages()
                         let channel32Bit = platform == "x86"
                             ? GetInstallerChannel(image.PublishFramework)
                             : ""
                         select new WindowsTracerHomeScenario
                         {
                             ShortName = $"{platform}",
                             PublishFramework = image.PublishFramework,
                             RuntimeTag = image.Tag,
                             DockerImageRepo = "mcr.microsoft.com/dotnet/aspnet",
                             Os = "windows",
                             OsVersion = image.OsVersion,
                             RunCrashTest = false,
                             Channel32Bit = channel32Bit,
                             RelativeProfilerPath = $"win-{platform}/Datadog.Trace.ClrProfiler.Native.dll",
                         };
        }

        static IEnumerable<IEnumerable<SmokeTestScenario>> WindowsFleetInstallerIisScenarios()
        {
            // Fleet Installer IIS: x64 and x86 on .NET Framework 4.8 (aspnet image)
            var platforms = new[] { "x64", "x86" };
            var runtimeImages = new[]
            {
                (PublishFramework: TargetFramework.NET9_0, Tag: "4.8.1-windowsservercore-ltsc2025", OsVersion: "servercore-2025"),
                (PublishFramework: TargetFramework.NET8_0, Tag: "4.8.1-windowsservercore-ltsc2025", OsVersion: "servercore-2025"),
            };

            yield return from platform in platforms
                         from image in runtimeImages
                         select new WindowsFleetInstallerIisScenario
                         {
                             ShortName = $"{platform}_{image.PublishFramework.ToString().Replace(".", "")}",
                             PublishFramework = image.PublishFramework,
                             RuntimeTag = image.Tag,
                             DockerImageRepo = "mcr.microsoft.com/dotnet/framework/aspnet",
                             Os = "windows",
                             OsVersion = image.OsVersion,
                             RunCrashTest = false,
                             TargetPlatform = platform,
                             FleetInstallerCommand = "enable-iis-instrumentation",
                         };
        }

    }
}
