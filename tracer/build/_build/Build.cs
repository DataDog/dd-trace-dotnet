using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using CodeGenerators;
using Colorful;
using Nuke.Common;
using Nuke.Common.CI;
using Nuke.Common.Execution;
using Nuke.Common.IO;
using Nuke.Common.Tooling;
using Nuke.Common.Tools.DotNet;
using Nuke.Common.Tools.MSBuild;
using Nuke.Common.Utilities.Collections;
using static Nuke.Common.EnvironmentInfo;
using static Nuke.Common.IO.CompressionTasks;
using static Nuke.Common.IO.FileSystemTasks;
using static Nuke.Common.Tools.DotNet.DotNetTasks;
using Logger = Serilog.Log;

// #pragma warning disable SA1306
// #pragma warning disable SA1134
// #pragma warning disable SA1111
// #pragma warning disable SA1400
// #pragma warning disable SA1401

[ShutdownDotNetAfterServerBuild, BuildFinishedNotification]
partial class Build : NukeBuild
{
    /// Support plugins are available for:
    ///   - JetBrains ReSharper        https://nuke.build/resharper
    ///   - JetBrains Rider            https://nuke.build/rider
    ///   - Microsoft VisualStudio     https://nuke.build/visualstudio
    ///   - Microsoft VSCode           https://nuke.build/vscode

    [Parameter("Configuration to build - Default is 'Release'")]
    readonly Configuration BuildConfiguration = Configuration.Release;

    [Parameter("Platform to build - x86, x64, ARM64. Defaults to the current platform.")]
    readonly MSBuildTargetPlatform TargetPlatform = GetDefaultTargetPlatform();

    [Parameter("The TargetFramework to execute when running or building a sample app, or linux integration tests")]
    readonly TargetFramework Framework;

    [Parameter("Run prebuilt managed unit-test assemblies for --framework without rebuilding or restoring packages. Defaults to false.")]
    readonly bool RunManagedUnitTestsFromArtifacts;

    [Parameter("Should all versions of integration NuGet packages be tested")]
    readonly bool TestAllPackageVersions;

    [Parameter("Should minor versions of integration NuGet packages be included")]
    readonly bool IncludeMinorPackageVersions;

    [Parameter("The location to create the monitoring home directory. Default is ./artifacts/monitoring-home ")]
    readonly AbsolutePath MonitoringHome;
    [Parameter("The location to place NuGet packages and other packages. Default is ./bin/artifacts ")]
    readonly AbsolutePath Artifacts;

    [Parameter("The location to restore Nuget packages (optional) ")]
    readonly AbsolutePath NugetPackageDirectory;

    [Parameter("Is the build running on Alpine linux? Default is 'false'")]
    readonly bool IsAlpine = false;

    [Parameter("The current latest tracer version")]
    const int LatestMajorVersion = 3;

    /// <summary>Gets the version being built, read from version.props. Three parts, numeric only.</summary>
    string Version => ProjectInfo.Version;

    /// <summary>Gets the semver prerelease suffix of the version being built, including its leading '-', or empty for a release.</summary>
    string VersionSuffix => ProjectInfo.VersionSuffix;

    /// <summary>Gets a value indicating whether this version is a prerelease, which per semver means it has any suffix.</summary>
    bool IsPrerelease => VersionSuffix.Length > 0;

    /// <summary>Gets the semantic version being built: <see cref="Version"/> plus <see cref="VersionSuffix"/>.</summary>
    string FullVersion => ProjectInfo.SemanticVersion;

    [Parameter("The new build version to set")]
    readonly string NewVersion;

    [Parameter("The new version suffix to set, with or without its leading '-'. For UpdateVersion, 'prerelease' or empty (the default). For SetDevVersionSuffix, any identifier, which is prefixed with 'dev.'")]
    readonly string NewVersionSuffix;

    [Parameter("Prints the available drive space before executing each target. Defaults to false")]
    readonly bool PrintDriveSpace = false;

    [Parameter("Override the default test filters for integration tests. (Optional)")]
    readonly string Filter;

    [Parameter("Run tests from a especific area (tracer, ASM, debugger, profiler...)")]
    readonly string Area;

    [Parameter("Override the default category filter for running benchmarks. (Optional)")]
    readonly string BenchmarkCategory;

    [Parameter("The directory to store benchmark artifacts/results. Defaults to <projectDir>/BenchmarkDotNet.Artifacts")]
    readonly AbsolutePath BenchmarkArtifactsDirectory;

    [Parameter("Enables code coverage")]
    readonly bool CodeCoverageEnabled;

    [Parameter("Enable or Disable fast developer loop")]
    readonly bool FastDevLoop;

    [Parameter("The directory containing the tool .nupkg file")]
    readonly AbsolutePath ToolSource;

    [Parameter("The directory to install the tool to")]
    readonly AbsolutePath ToolDestination;

    [Parameter("Should we build and run tests that require docker. true = only docker integration tests, false = no docker integration tests, null = all", List = false)]
    readonly bool? IncludeTestsRequiringDocker;

    [Parameter("Should we build and run tests against _all_ target frameworks, or just the reduced set. Defaults to true locally, false in PRs, and true in CI on main branch only", List = false)]
    readonly bool IncludeAllTestFrameworks = true;

    [Parameter("Should we build native binaries as Universal. Default to false, so we can still build native libs outside of docker.")]
    readonly bool AsUniversal = false;

    [Parameter("Link against the harvested sysroot: musl on Alpine, glibc 2.17 elsewhere. Set by the ENV var of alpine.dockerfile and ubuntu.dockerfile.")]
    readonly bool UseHarvestedSysroot = false;

    // Mirrors how CompileNativeWrapper threads -DCMAKE_TOOLCHAIN_FILE= for AsUniversal.
    // Uses an absolute path (CMake resolves relative paths against its own cwd, not RootDirectory).
    // No -DUSE_GLIBC217_SYSROOT / -DUSE_MUSL_SYSROOT needed — the toolchain file defines it itself.
    // Alpine uses Musl.cmake.<arch>, others Glibc217.cmake.<arch> (aarch64: devtoolset-10, x86_64: devtoolset-11).
    // universal.dockerfile sets IsAlpine but not UseHarvestedSysroot, so the Universal build gets no toolchain here.
    string SysrootCMakeArgs =>
        UseHarvestedSysroot
            ? $" -DCMAKE_TOOLCHAIN_FILE={RootDirectory / "build" / "cmake" / $"{(IsAlpine ? "Musl" : "Glibc217")}.cmake.{(IsArm64 ? "aarch64" : "x86_64")}"}"
            : "";

    AbsolutePath GetUncompressedDdDotnetPath(string rid) => ArtifactsDirectory / "dd-dotnet-uncompressed" / rid / "dd-dotnet";

    string DdDotnetRuntimeIdentifier =>
        RuntimeInformation.IsOSPlatform(OSPlatform.Windows)
            ? "win-x64"
            : (IsLinux, IsArm64) switch
            {
                (true, false) => IsAlpine ? "linux-musl-x64" : "linux-x64",
                (true, true) => IsAlpine ? "linux-musl-arm64" : "linux-arm64",
                (false, false) => "osx-x64",
                (false, true) => "osx-arm64",
            };

    [Parameter("RuntimeIdentifier sets the target platform for ReadyToRun assemblies in 'PublishManagedTracerR2R'." +
               "See https://learn.microsoft.com/en-us/dotnet/core/rid-catalog")]
    string RuntimeIdentifier { get; }

    string CppCheckVersionDefines
    {
        get
        {
            var version = new System.Version(Version);
            return $"-DDD_VERSION_MAJOR={version.Major} -DDD_VERSION_MINOR={version.Minor} -DDD_VERSION_PATCH={version.Build} -DDD_VERSION_SUFFIX={VersionSuffix}";
        }
    }

    public Build()
    {
        RuntimeIdentifier = GetDefaultRuntimeIdentifier(IsAlpine);
    }

    Target Info => _ => _
                       .Description("Describes the current configuration")
                       .Before(Clean, Restore, BuildTracerHome)
                       .Executes(() =>
                        {
                            Logger.Information($"Configuration: {BuildConfiguration}");
                            Logger.Information($"TargetPlatform: {TargetPlatform}");
                            Logger.Information($"Framework: {Framework}");
                            Logger.Information($"TestAllPackageVersions: {TestAllPackageVersions}");
                            Logger.Information($"MonitoringHomeDirectory: {MonitoringHomeDirectory}");
                            Logger.Information($"ArtifactsDirectory: {ArtifactsDirectory}");
                            Logger.Information($"NugetPackageDirectory: {NugetPackageDirectory}");
                            Logger.Information($"IncludeAllTestFrameworks: {IncludeAllTestFrameworks}");
                            Logger.Information($"IsAlpine: {IsAlpine}");
                            Logger.Information($"Version: {Version}");
                            Logger.Information($"FullVersion: {FullVersion}");
                            Logger.Information($"Area: {Area}");
                            Logger.Information($"RuntimeIdentifier: {RuntimeIdentifier}");
                            Logger.Information($"TestFrameworks: {string.Join(",", TestingFrameworks.Select(x => x.ToString()))}");
                        });

    Target Clean => _ => _
        .Description("Cleans all build output")
        .Executes(() =>
        {
            if (FastDevLoop)
            {
                return;
            }

            if (IsWin)
            {
                // These are created as part of the CreatePlatformlessSymlinks target and cause havok
                // when deleting directories otherwise
                DeleteReparsePoints(SourceDirectory);
                DeleteReparsePoints(TestsDirectory);
            }

            RootDirectory.GlobDirectories("obj*").ForEach(x => DeleteDirectory(x));
            SourceDirectory.GlobDirectories("**/bin", "**/obj").ForEach(x => DeleteDirectory(x));
            TestsDirectory.GlobDirectories("**/bin", "**/obj").ForEach(x => DeleteDirectory(x));
            BundleHomeDirectory.GlobFiles("**").ForEach(x => DeleteFile(x));
            BenchmarkHomeDirectory.GlobFiles("**").ForEach(x => DeleteFile(x));
            EnsureCleanDirectory(BuildArtifactsDirectory);
            EnsureCleanDirectory(MonitoringHomeDirectory);
            EnsureCleanDirectory(ArtifactsDirectory);
            EnsureCleanDirectory(NativeArtifactsDirectory);
            EnsureCleanDirectory(BuildDataDirectory);
            EnsureCleanDirectory(ExplorationTestsDirectory);
            DeleteFile(WindowsTracerHomeZip);

            EnsureCleanDirectory(ProfilerOutputDirectory);

            void DeleteReparsePoints(string path)
            {
                new DirectoryInfo(path)
                   .GetDirectories("*", SearchOption.AllDirectories)
                   .Where(x => x.Attributes.HasFlag(FileAttributes.ReparsePoint))
                   .ForEach(dir => Cmd.Value(arguments: $"cmd /c rmdir \"{dir}\""));
            }
        });

    Target CleanTestLogs => _ => _
        .Unlisted()
        .Description("Cleans all test logs")
        .Executes(() =>
        {
            EnsureCleanDirectory(TestLogsDirectory);
            ParallelIntegrationTests.ForEach(EnsureResultsDirectory);
            ClrProfilerIntegrationTests.ForEach(EnsureResultsDirectory);
        });

    Target CleanObjFiles => _ => _
         .Unlisted()
         .Description("Deletes all build output files, but preserves folders to work around AzDo issues")
         .Executes(() =>
          {
              TestsDirectory.GlobFiles("**/bin/*", "**/obj/*").ForEach(DeleteFile);
          });

    Target BuildNativeTracerHome => _ => _
        .Unlisted()
        .Description("Builds the native src ")
        .After(Clean, CompileManagedLoader)
        .DependsOn(CreateRequiredDirectories)
        .DependsOn(CompileTracerNativeSrc)
        .DependsOn(PublishNativeTracer);


    Target BuildManagedTracerHome => _ => _
        .Unlisted()
        .Description("Builds the native and managed src, and publishes the tracer home directory")
        .After(Clean, BuildNativeTracerHome)
        .DependsOn(CreateRequiredDirectories)
        .DependsOn(Restore)
        .DependsOn(CompileManagedSrc)
        .DependsOn(PublishManagedTracer)
        .DependsOn(DownloadLibDdwaf)
        .DependsOn(CopyLibDdwaf)
        .DependsOn(DownloadLibDatadog)
        .DependsOn(CopyLibDatadog)
        .DependsOn(CreateMissingNullabilityFile)
        .DependsOn(CreateTrimmingFile)
        .DependsOn(RegenerateSolutions);

    Target BuildManagedTracerHomeR2R => _ => _
        .Unlisted()
        .Description("Builds the native and managed src, and publishes the tracer home directory")
        .After(Clean, BuildNativeTracerHome)
        .DependsOn(CreateRequiredDirectories)
        .DependsOn(Restore)
        .DependsOn(CompileManagedSrc)
        .DependsOn(PublishManagedTracerR2R)
        .DependsOn(DownloadLibDdwaf)
        .DependsOn(CopyLibDdwaf)
        .DependsOn(DownloadLibDatadog)
        .DependsOn(CopyLibDatadog)
        .DependsOn(CreateMissingNullabilityFile)
        .DependsOn(CreateTrimmingFile);

    Target BuildTracerHome => _ => _
        .Description("Builds the native and managed src, and publishes the tracer home directory")
        .After(Clean)
        .DependsOn(CompileManagedLoader, BuildNativeTracerHome, BuildManagedTracerHome, BuildNativeLoader);

    Target BuildProfilerHome => _ => _
        .Description("Builds the Profiler native and managed src, and publishes the profiler home directory")
        .After(Clean)
        .DependsOn(CompileProfilerNativeSrc)
        .DependsOn(PublishProfiler);

    Target BuildNativeLoader => _ => _
        .Description("Builds the Native Loader, and publishes to the monitoring home directory")
        .After(Clean)
        .DependsOn(CompileNativeLoader)
        .DependsOn(PublishNativeLoader);

    Target BuildNativeWrapper => _ => _
        .Description("")
        .After(Clean)
        .DependsOn(CompileNativeWrapper)
        .DependsOn(TestNativeWrapper)
        .DependsOn(PublishNativeWrapper);

    Target PackageTracerHome => _ => _
        .Description("Builds NuGet packages, MSIs, and zip files, from already built source")
        .After(Clean, BuildTracerHome, BuildProfilerHome, BuildNativeLoader)
        .DependsOn(CreateRequiredDirectories)
        .DependsOn(ZipMonitoringHome)
        .DependsOn(BuildMsi)
        .DependsOn(PackNuGet);

    Target BuildManagedUnitTests => _ => _
        .Description("Builds the managed unit tests")
        .After(Clean, BuildTracerHome, BuildProfilerHome)
        .DependsOn(CreateRequiredDirectories)
        .DependsOn(RestoreManagedUnitTestPackages)
        .DependsOn(BuildRunnerTool)
        .DependsOn(CompileManagedUnitTests);

    Target BuildAndRunManagedUnitTests => _ => _
        .Description("Builds the managed unit tests and runs them")
        .After(Clean, BuildTracerHome, BuildProfilerHome)
        .DependsOn(BuildManagedUnitTests)
        .DependsOn(RunManagedUnitTests);

    Target RunNativeUnitTests => _ => _
        .Description("Builds the native unit tests and runs them")
        .After(Clean, BuildTracerHome, BuildProfilerHome)
        .DependsOn(CreateRequiredDirectories)
        .DependsOn(RunNativeTests);

    Target BuildIntegrationTests => _ => _
        .Unlisted()
        .Description("Builds the integration tests")
        .DependsOn(CompileManagedTestHelpers)
        .DependsOn(CompileIntegrationTests)
        .DependsOn(CompileLinuxDdDotnetIntegrationTests)
        .DependsOn(CopyNativeFilesForTests)
        .DependsOn(BuildRunnerTool)
        .DependsOn(CopyServerlessArtifacts);

    Target BuildAspNetIntegrationTests => _ => _
        .Unlisted()
        .Requires(() => IsWin)
        .Description("Builds the ASP.NET integration tests for Windows")
        .DependsOn(CompileManagedTestHelpers)
        .DependsOn(PublishIisSamples)
        .DependsOn(CompileIntegrationTests)
        .DependsOn(CopyNativeFilesForTests);

    Target BuildWindowsRegressionTests => _ => _
        .Unlisted()
        .Requires(() => IsWin)
        .Description("Builds the regression tests for Windows")
        .DependsOn(CompileManagedTestHelpers)
        .DependsOn(CompileIntegrationTests);

    Target BuildAndRunIntegrationTests => _ => _
        .Description("Builds and runs the integration tests")
        .DependsOn(BuildIntegrationTests)
        .DependsOn(CompileSamples)
        .DependsOn(CompileTrimmingSamples)
        .DependsOn(RunIntegrationTests)
        .DependsOn(RunLinuxDdDotnetIntegrationTests);

    Target BuildAndRunWindowsRegressionTests => _ => _
        .Requires(() => IsWin)
        .Description("Builds and runs the Windows regression tests")
        .DependsOn(BuildWindowsRegressionTests)
        .DependsOn(CompileSamples)
        .DependsOn(RunWindowsRegressionTests);

    Target BuildAndRunWindowsAzureFunctionsTests => _ => _
        .Requires(() => IsWin)
        .Description("Builds and runs the Windows Azure Functions tests")
        .DependsOn(CompileManagedTestHelpers)
        .DependsOn(CompileAzureFunctionsSamplesWindows)
        .DependsOn(BuildRunnerTool)
        .DependsOn(CompileIntegrationTests)
        .DependsOn(RunWindowsAzureFunctionsTests);

    Target BuildAndRunToolArtifactTests => _ => _
       .Description("Builds and runs the tool artifacts tests")
       .DependsOn(CompileManagedTestHelpers)
       .DependsOn(InstallDdTraceTool)
       .DependsOn(BuildToolArtifactTests)
       .DependsOn(RunToolArtifactTests);

    Target BuildAndRunDdDotnetArtifactTests => _ => _
        .Description("Builds and runs the tool artifacts tests")
        .DependsOn(CompileManagedTestHelpers)
        .DependsOn(BuildDdDotnetArtifactTests)
        .DependsOn(CopyDdDotnet)
        .DependsOn(RunDdDotnetArtifactTests);

    Target BuildAndRunBundleArtifactTests => _ => _
        .Description("Builds and runs the Datadog.Trace.Bundle artifacts tests")
        .DependsOn(CompileManagedTestHelpers)
        .DependsOn(BuildBundleArtifactTests)
        .DependsOn(RunBundleArtifactTests);

    Target PackNuGet => _ => _
        .Description("Creates the NuGet packages from the compiled src directory")
        .After(Clean, CompileManagedSrc)
        .DependsOn(CreateRequiredDirectories, CreateTrimmingFile)
        .Executes(() =>
        {
            DotNetPack(s => s
                    .EnableNoRestore()
                    .EnableNoBuild()
                    .SetConfiguration(BuildConfiguration)
                    .SetProperty("Platform", "AnyCPU")
                    .SetOutputDirectory(ArtifactsDirectory / "nuget")
                    .CombineWith(ProjectsToPack, (x, project) => x
                        .SetProject(project)),
                degreeOfParallelism: 2);
        });

    Target BuildBundleNuget => _ => _
        .Unlisted()
        .After(CreateBundleHome, ExtractDebugInfoLinux)
        .Executes(() =>
        {
            DotNetBuild(x => x
                .SetProjectFile(Solution.GetProject(Projects.DatadogTraceBundle))
                .EnableNoRestore()
                .EnableNoDependencies()
                .SetConfiguration(BuildConfiguration)
                .SetNoWarnDotNetCore3()
                .SetProperty("PackageOutputPath", ArtifactsDirectory / "nuget" / "bundle")
                .SetDDEnvironmentVariables("dd-trace-dotnet-runner-tool"));
        });

    Target BuildAzureFunctionsNuget => _ => _
        .Unlisted()
        .After(CreateBundleHome, ExtractDebugInfoLinux)
        .Executes(() =>
        {
            DotNetPack(x => x
                .SetProject(Solution.GetProject(Projects.DatadogAzureFunctions))
                .EnableNoRestore()
                .EnableNoDependencies()
                .SetConfiguration(BuildConfiguration)
                .SetNoWarnDotNetCore3()
                .SetProperty("PackageOutputPath", ArtifactsDirectory / "nuget" / "azure-functions"));
        });

    Target BuildBenchmarkNuget => _ => _
        .Unlisted()
        .DependsOn(CreateBenchmarkIntegrationHome)
        .After(ExtractDebugInfoLinux)
        .Executes(() =>
        {
            DotNetBuild(x => x
                .SetProjectFile(Solution.GetProject(Projects.DatadogTraceBenchmarkDotNet))
                .EnableNoRestore()
                .EnableNoDependencies()
                .SetConfiguration(BuildConfiguration)
                .SetNoWarnDotNetCore3()
                .SetProperty("PackageOutputPath", ArtifactsDirectory / "nuget" / "benchmark")
                .SetDDEnvironmentVariables("dd-trace-dotnet-runner-tool"));
        });

    Target BuildDdDotnet => _ => _
        .Unlisted()
        .Executes(() =>
        {
            var framework = Framework ?? TargetFramework.NET10_0;
            var rid = DdDotnetRuntimeIdentifier;

            // We don't want the symbols in MonitoringHome,
            // So we publish to a different folder than copy only the executable
            var publishFolder = ArtifactsDirectory / "dd-dotnet" / rid;

            var useGlibc217Sysroot = UseHarvestedSysroot && IsLinux && !IsAlpine;
            var useMuslSysroot = UseHarvestedSysroot && IsAlpine;
            var useSysroot = useGlibc217Sysroot || useMuslSysroot;

            // Must match the defaults in build/cmake/Glibc217.cmake.* and Musl.cmake.*, which NativeAOT publishing doesn't read.
            var arch = IsArm64 ? "aarch64" : "x86_64";
            AbsolutePath sysrootDirectory = useMuslSysroot
                                                ? (AbsolutePath)$"/sysroot/{arch}-musl"
                                                : (AbsolutePath)$"/sysroot/{arch}-glibc217";
            // glibc only: the Developer Toolset folder is outside clang's GCC search path. The musl sysroot keeps Alpine's layout.
            AbsolutePath glibc217ToolchainLibDirectory = sysrootDirectory / (IsArm64 ? "devtoolset10" : "devtoolset11") / "lib";
            if (useGlibc217Sysroot)
            {
                Assert.DirectoryExists(glibc217ToolchainLibDirectory, "The harvested glibc 2.17 sysroot is missing. It is provided by ubuntu.dockerfile.");
            }

            // alpine.dockerfile creates the folder even with SkipMuslSysrootFetch=true: check a link input.
            if (useMuslSysroot)
            {
                Assert.FileExists(
                    sysrootDirectory / "usr" / "lib" / "libc.so",
                    $"The harvested musl sysroot is missing. alpine.dockerfile provides it, or bind-mount it at {sysrootDirectory} when the image was built with SkipMuslSysrootFetch=true.");
            }

            DotNetPublish(x => x
                .SetProject(Solution.GetProject(Projects.DdDotnet))
                .SetFramework(framework)
                .SetNoWarnDotNetCore3()
                .SetRuntime(rid)
                .SetConfiguration(BuildConfiguration)
                .SetOutput(publishFolder)
                .When(useSysroot, o => o
                    .SetProperty("SysRoot", sysrootDirectory)
                    // Only the sysroot validations need the decompressed copy; ordinary publishes must not run upx -d.
                    .SetProperty("UncompressedNativeBinaryPath", GetUncompressedDdDotnetPath(rid)))
                .When(useGlibc217Sysroot, o => o
                    .SetProperty("Glibc217ToolchainLibPath", glibc217ToolchainLibDirectory)));

            var file = IsWin ? "dd-dotnet.exe" : "dd-dotnet";
            CopyFileToDirectory(publishFolder / file, MonitoringHomeDirectory / rid, FileExistsPolicy.Overwrite);
        });

    Target BuildRunnerTool => _ => _
        .Unlisted()
        .DependsOn(CompileInstrumentationVerificationLibrary)
        .After(CreateBundleHome, ExtractDebugInfoLinux)
        .Executes(() =>
        {
            DotNetBuild(x => x
                .SetProjectFile(Solution.GetProject(Projects.DdTrace))
                .When(!IsGitlab, settings => settings.EnableNoRestore())
                // GitLab builds the artifact referenced by the current integration-test TFM.
                // The runner does not target .NET Framework, so net48 uses net8.0.
                .When(IsGitlab && Framework is not null, settings => settings.SetFramework(Framework == TargetFramework.NET48 ? TargetFramework.NET8_0 : Framework))
                // The runner is managed and must be loadable by both x86 and x64 test hosts.
                // Set both properties because the Windows producer can provide an inherited
                // x64 PlatformTarget independently of the MSBuild Platform configuration.
                .SetTargetPlatformAnyCPU()
                .SetProperty("PlatformTarget", "AnyCPU")
                .EnableNoDependencies()
                .SetConfiguration(BuildConfiguration)
                .SetNoWarnDotNetCore3()
                .SetDDEnvironmentVariables("dd-trace-dotnet-runner-tool")
                .SetProperty("PackageOutputPath", ArtifactsDirectory / "nuget" / "dd-trace")
                .SetProperty("BuildStandalone", "false")
                .SetProcessEnvironmentVariable("MSBUILDDISABLENODEREUSE", "1"));

            if (IsGitlab && Framework is not null && Framework != TargetFramework.NET8_0 && Framework != TargetFramework.NET48)
            {
                // GlobalCoverageMemoryTests exercises the production runner layout, which is
                // intentionally published for net8.0 independently of the test TFM.
                DotNetBuild(x => x
                    .SetProjectFile(Solution.GetProject(Projects.DdTrace))
                    .SetFramework(TargetFramework.NET8_0)
                    .SetTargetPlatformAnyCPU()
                    .SetProperty("PlatformTarget", "AnyCPU")
                    .EnableNoDependencies()
                    .SetConfiguration(BuildConfiguration)
                    .SetNoWarnDotNetCore3()
                    .SetDDEnvironmentVariables("dd-trace-dotnet-runner-tool")
                    .SetProperty("PackageOutputPath", ArtifactsDirectory / "nuget" / "dd-trace")
                    .SetProperty("BuildStandalone", "false")
                    .SetProcessEnvironmentVariable("MSBUILDDISABLENODEREUSE", "1"));
            }
        });

    Target PackRunnerToolNuget => _ => _
        .Unlisted()
        .After(CreateBundleHome, ExtractDebugInfoLinux, BuildRunnerTool)
        .Executes(() =>
        {
            DotNetPack(x => x
                .SetProject(Solution.GetProject(Projects.DdTrace))
                .SetConfiguration(BuildConfiguration)
                .EnableNoDependencies()
                .EnableNoBuild()
                .SetNoWarnDotNetCore3()
                .SetDDEnvironmentVariables("dd-trace-dotnet-runner-tool")
                .SetProperty("PackageOutputPath", ArtifactsDirectory / "nuget" / "dd-trace")
                .SetProperty("BuildStandalone", "false")
                .SetProperty("DebugSymbols", "False")
                .SetProperty("DebugType", "None")
                .SetProperty("GenerateDocumentationFile", "False")
                .SetProcessEnvironmentVariable("MSBUILDDISABLENODEREUSE", "1"));
        });

    Target BuildStandaloneTool => _ => _
        .Unlisted()
        .After(CreateBundleHome, ExtractDebugInfoLinux, PackRunnerToolNuget)
        .Executes(() =>
        {
            var runtimes = new[]
            {
                (rid: "win-x86", archiveFormat: ".zip"),
                (rid: "win-x64", archiveFormat: ".zip"),
                (rid: "linux-x64", archiveFormat: ".tar.gz"),
                (rid: "linux-musl-x64", archiveFormat: ".tar.gz"),
                (rid: "osx-x64", archiveFormat: ".tar.gz"),
                (rid: "linux-arm64", archiveFormat: ".tar.gz"),
                (rid: "linux-musl-arm64", archiveFormat: ".tar.gz"),
            }.Select(x => (x.rid, archive: ArtifactsDirectory / $"dd-trace-{x.rid}{x.archiveFormat}", output: ArtifactsDirectory / "tool" / x.rid))
             .ToArray();

            runtimes.ForEach(runtime => EnsureCleanDirectory(runtime.output));
            runtimes.ForEach(runtime => DeleteFile(runtime.archive));

            DotNetPublish(x => x
                .SetProject(Solution.GetProject(Projects.DdTrace))
                // Have to do a restore currently as we're specifying specific runtime
                // .EnableNoRestore()
                .EnableNoDependencies()
                .SetFramework(TargetFramework.NET7_0)
                .SetConfiguration(BuildConfiguration)
                .SetNoWarnDotNetCore3()
                .SetDDEnvironmentVariables("dd-trace-dotnet-runner-tool")
                .SetProperty("BuildStandalone", "true")
                .SetProperty("DebugSymbols", "False")
                .SetProperty("DebugType", "None")
                .SetProperty("GenerateDocumentationFile", "False")
                .SetProcessEnvironmentVariable("MSBUILDDISABLENODEREUSE", "1")
                .CombineWith(runtimes, (c, runtime) => c
                                .SetProperty("PublishDir", runtime.output)
                                .SetRuntime(runtime.rid)));

            runtimes.ForEach(
                x => Compress(x.output, x.archive));
        });

    // Gets the list of benchmark projects with their run settings.
    // On PRs, excludes BenchmarksOpenTelemetryApi since nothing we do should change them.
    // On master, includes BenchmarksOpenTelemetryApi for up-to-date comparison data.
    List<(string Project, Func<DotNetRunSettings, DotNetRunSettings> Configure)> GetBenchmarkProjectsWithSettings()
    {
        var benchmarkProjectsWithSettings = new List<(string Project, Func<DotNetRunSettings, DotNetRunSettings> Configure)>
        {
            (Projects.BenchmarksTrace, s => s),
            (Projects.BenchmarksOpenTelemetryInstrumentedApi,
                s => s.SetProcessEnvironmentVariable("DD_TRACE_OTEL_ENABLED", "true")
                      .SetProcessEnvironmentVariable("DD_INTERNAL_AGENT_STANDALONE_MODE_ENABLED", "true")
                      .SetProcessEnvironmentVariable("DD_CIVISIBILITY_FORCE_AGENT_EVP_PROXY", "V4")),
        };

        var isPr = int.TryParse(Environment.GetEnvironmentVariable("PR_NUMBER"), out var _);
        // We don't run the base Otel benchmarks on PRs as nothing we do should change them.
        // We _do_ run them on master, so we have up-to-date comparison data.
        // We can't easily use the benchmark "category" approach that we use below, because the BenchmarksOpenTelemetryApi
        // project shares the same tests as BenchmarksOpenTelemetryInstrumentedApi.
        if (!isPr)
        {
            benchmarkProjectsWithSettings.Add((Projects.BenchmarksOpenTelemetryApi, s => s));
        }

        return benchmarkProjectsWithSettings;
    }

    Target BuildBenchmarks => _ => _
        .After(BuildTracerHome)
        .After(BuildProfilerHome)
        .Description("Builds the Benchmark projects without running them")
        .Executes(() =>
        {
            var benchmarkProjectsWithSettings = GetBenchmarkProjectsWithSettings();

            foreach (var tuple in benchmarkProjectsWithSettings)
            {
                var benchmarksProject = Solution.GetProject(tuple.Project);

                // Clean results directory before building so each run starts fresh
                var artifactsDirectory = BenchmarkArtifactsDirectory ?? benchmarksProject.Directory / "BenchmarkDotNet.Artifacts";
                var resultsDirectory = artifactsDirectory / "results";
                EnsureCleanDirectory(resultsDirectory);

                DotNetBuild(s => s
                    .SetProjectFile(benchmarksProject)
                    .SetConfiguration(BuildConfiguration)
                    .EnableNoDependencies()
                    .When(!string.IsNullOrEmpty(NugetPackageDirectory), o => o.SetPackageDirectory(NugetPackageDirectory))
                );
            }
        });

    Target RunBenchmarks => _ => _
        .DependsOn(BuildBenchmarks)
        .Description("Runs the Benchmarks project")
        .Executes(() =>
        {
            var benchmarkProjectsWithSettings = GetBenchmarkProjectsWithSettings();
            var isPr = int.TryParse(Environment.GetEnvironmentVariable("PR_NUMBER"), out var _);

            foreach (var tuple in benchmarkProjectsWithSettings)
            {
                var benchmarkProjectName = tuple.Project;
                var configureDotNetRunSettings = tuple.Configure;

                var benchmarksProject = Solution.GetProject(benchmarkProjectName);
                // Use configurable artifacts directory, or project's default if not specified
                var artifactsDirectory = BenchmarkArtifactsDirectory ?? benchmarksProject.Directory / "BenchmarkDotNet.Artifacts";
                var resultsDirectory = artifactsDirectory / "results";

                try
                {
                    var (framework, runtimes) = IsOsx switch
                    {
                        true => (TargetFramework.NETCOREAPP3_1, "net6.0"),
                        false => (TargetFramework.NET6_0, "net472 netcoreapp3.1 net6.0"),
                    };

                    // We could choose to not run asm on non-ASM PRs (for example) but for now we just run all categories
                    var categories = (BenchmarkCategory, isPr) switch
                    {
                        ({ Length: > 0 }, _) => BenchmarkCategory,
                        (_, true) => "prs",
                        (_, false) => "master",
                    };

                    // Build the arguments string, including --artifacts if a custom directory is specified
                    var arguments = $"-r {runtimes} -m -f {Filter ?? "*"} --allCategories {categories} --iterationTime 200";
                    if (BenchmarkArtifactsDirectory is not null)
                    {
                        arguments += $" --artifacts \"{artifactsDirectory}\"";
                    }

                    DotNetRun(s => s
                        .SetProjectFile(benchmarksProject)
                        .SetConfiguration(BuildConfiguration)
                        .SetFramework(framework)
                        .EnableNoRestore()
                        .EnableNoBuild()
                        .SetApplicationArguments(arguments)
                        .SetProcessEnvironmentVariable("DD_SERVICE", "dd-trace-dotnet")
                        .SetProcessEnvironmentVariable("DD_ENV", "CI")
                        .SetProcessEnvironmentVariable("DD_DOTNET_TRACER_HOME", MonitoringHome)
                        .SetProcessEnvironmentVariable("DD_TRACER_HOME", MonitoringHome)
                        .SetProcessEnvironmentVariable("DD_INSTRUMENTATION_TELEMETRY_ENABLED", "false")
                        .ConfigureDotNetRunSettings(configureDotNetRunSettings)

                        .When(!string.IsNullOrEmpty(NugetPackageDirectory), o => o.SetPackageDirectory(NugetPackageDirectory))
                    );
                }
                finally
                {
                    if (Directory.Exists(resultsDirectory))
                    {
                        CopyDirectoryRecursively(resultsDirectory, BuildDataDirectory / "benchmarks",
                                                 DirectoryExistsPolicy.Merge, FileExistsPolicy.Overwrite);
                    }

                    CopyDumpsToBuildData();
                }
            }
        });

    /// <summary>
    /// Run the default build
    /// </summary>
    public static int Main() => Execute<Build>(x => x.BuildTracerHome);

    // For nuke step debugging, comment previous line and uncomment the following lines
    /*
        public static int Main() => Execute<Build>(x => x.Debug);

        Target Debug => _ => _
            .Unlisted()
            .Executes(() =>
            {
                Logger.Information("Debugging...");
                // Execute whatever you want to debug here
                var nativeGeneratedFilesOutputPath = NativeTracerProject.Directory / "Generated";
                CallTargetsGenerator.GenerateCallTargets(TargetFrameworks, tfm => GetProjectBinDirectory(Projects.DatadogTrace, tfm) / Projects.DatadogTrace + ".dll", nativeGeneratedFilesOutputPath, Version);
            });
    //*/
}
