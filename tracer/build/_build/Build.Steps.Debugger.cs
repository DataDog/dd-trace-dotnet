using System.Collections.Generic;
using System.Linq;
using Nuke.Common;
using Nuke.Common.ProjectModel;
using Nuke.Common.Tooling;
using Nuke.Common.Tools.DotNet;
using static Nuke.Common.EnvironmentInfo;
using static Nuke.Common.IO.FileSystemTasks;
using static Nuke.Common.Tools.DotNet.DotNetTasks;
using Logger = Serilog.Log;
// #pragma warning disable SA1306
// #pragma warning disable SA1134
// #pragma warning disable SA1111
// #pragma warning disable SA1400
// #pragma warning disable SA1401

partial class Build
{
    [Parameter("Specifies the type of debugging information that should be included in the compiled assembly. Used for debugger integrations tests", List = false)]
    readonly string DebugType;

    [Parameter("Optimize generated code. Used for debugger integrations tests", List = false)]
    readonly bool? Optimize;

    Project DebuggerIntegrationTests => Solution.GetProject(Projects.DebuggerIntegrationTests);

    Project DebuggerSamples => SamplesSolution.GetProject(Projects.DebuggerSamples);

    Project ExceptionReplaySamples => SamplesSolution.GetProject(Projects.ExceptionReplaySamples);

    Project DebuggerSamplesTestRuns => SamplesSolution.GetProject(Projects.DebuggerSamplesTestRuns);

    Project DebuggerUnreferencedExternal => SamplesSolution.GetProject(Projects.DebuggerUnreferencedExternal);

    Target BuildAndRunDebuggerIntegrationTests => _ => _
        .Description("Builds and runs the debugger integration tests")
        .DependsOn(BuildDebuggerIntegrationTests)
        .DependsOn(RunDebuggerIntegrationTests);

    Target BuildDebuggerIntegrationTests => _ => _
        .Unlisted()
        .Description("Builds the debugger integration tests")
        .DependsOn(CompileDebuggerIntegrationTests);

    Target CompileDebuggerIntegrationTests => _ => _
        .Unlisted()
        .After(CompileManagedSrc)
        .DependsOn(CompileManagedTestHelpers)
        .DependsOn(CompileDebuggerIntegrationTestsDependencies)
        .DependsOn(CompileDebuggerIntegrationTestsSamples)
        .Requires(() => Framework)
        .Requires(() => MonitoringHomeDirectory != null)
        .Executes(() =>
        {
            DotnetBuild(DebuggerIntegrationTests, framework: Framework);
        });

    Target CompileDebuggerIntegrationTestsDependencies => _ => _
        .Unlisted()
        .Requires(() => Framework)
        .Requires(() => MonitoringHomeDirectory != null)
        .Requires(() => Optimize != null)
        .Requires(() => DebugType != null)
        .Executes(() =>
        {
            // Samples are not in the build-stage Restore (which is scoped to Build.g.sln); restore on demand.
            DotnetBuild(DebuggerUnreferencedExternal, framework: Framework, noRestore: false, noDependencies: false);
            DotnetBuild(DebuggerSamplesTestRuns, framework: Framework, noRestore: false, noDependencies: false);
        });

    Target CompileDebuggerIntegrationTestsSamples => _ => _
        .Unlisted()
        .DependsOn(HackForMissingMsBuildLocation)
        .DependsOn(CompileDebuggerIntegrationTestsDependencies)
        .Requires(() => Framework)
        .Requires(() => MonitoringHomeDirectory != null)
        .Requires(() => Optimize != null)
        .Requires(() => DebugType != null)
        .Executes(() =>
        {
            // Samples are not in the build-stage Restore (which is scoped to Build.g.sln); restore on demand.
            DotnetBuild(DebuggerSamples, framework: Framework, noRestore: false);

            // On .NET 11+, build the samples again with the async test methods compiled as runtime-async.
            // DD_RuntimeAsync gives this build its own artifacts pivot (see Samples.Probes.TestRuns.csproj)
            var buildRuntimeAsyncSamples = Framework.IsGreaterThanOrEqualTo(TargetFramework.NET11_0);
            var runtimeAsyncProperties = new Dictionary<string, object> { ["DD_RuntimeAsync"] = "true" };
            if (buildRuntimeAsyncSamples)
            {
                DotnetBuild(DebuggerSamplesTestRuns, framework: Framework, noRestore: false, properties: runtimeAsyncProperties);
                DotnetBuild(DebuggerSamples, framework: Framework, noRestore: false, properties: runtimeAsyncProperties);
            }

            if (ExceptionReplaySamples.TryGetTargetFrameworks().Contains(Framework))
            {
                DotnetBuild(ExceptionReplaySamples, framework: Framework, noRestore: false);
                if (buildRuntimeAsyncSamples)
                {
                    DotnetBuild(ExceptionReplaySamples, framework: Framework, noRestore: false, properties: runtimeAsyncProperties);
                }
            }

            if (!IsWin)
            {
                // The sample helper in the test library assumes that the sample has
                // been published when running on Linux
                DotNetPublish(x => x
                    .SetFramework(Framework)
                    .SetConfiguration(BuildConfiguration)
                    .SetNoWarnDotNetCore3()
                    .SetProject(DebuggerSamples));

                if (buildRuntimeAsyncSamples)
                {
                    DotNetPublish(x => x
                                      .SetFramework(Framework)
                                      .SetConfiguration(BuildConfiguration)
                                      .SetNoWarnDotNetCore3()
                                      .SetProperty("DD_RuntimeAsync", "true")
                                      .SetProject(DebuggerSamples));
                }

                if (ExceptionReplaySamples.TryGetTargetFrameworks().Contains(Framework))
                {
                    DotNetPublish(x => x
                                      .SetFramework(Framework)
                                      .SetConfiguration(BuildConfiguration)
                                      .SetNoWarnDotNetCore3()
                                      .SetProject(ExceptionReplaySamples));
                }
            }
        });

    Target RunDebuggerIntegrationTests => _ => _
        .Unlisted()
        .After(BuildTracerHome)
        .After(BuildDebuggerIntegrationTests)
        .Requires(() => Framework)
        .Triggers(PrintSnapshotsDiff)
        .Executes(() =>
        {
            var isDebugRun = IsDebugRun();
            EnsureCleanDirectory(TestLogsDirectory);
            EnsureResultsDirectory(DebuggerIntegrationTests);

            try
            {
                DotNetTest(config => config
                    .SetDotnetPath(TargetPlatform)
                    .SetConfiguration(BuildConfiguration)
                    .SetTargetPlatformAnyCPU()
                    .SetFramework(Framework)
                    .EnableCrashDumps()
                    .EnableNoRestore()
                    .EnableNoBuild()
                    .SetFilter(GetTestFilter())
                    .SetTestTargetPlatform(TargetPlatform)
                    .SetIsDebugRun(isDebugRun)
                    .SetProcessEnvironmentVariable("MonitoringHomeDirectory", MonitoringHomeDirectory)
                    .SetLogsDirectory(TestLogsDirectory)
                    .When(CodeCoverageEnabled, ConfigureCodeCoverage)
                    .EnableTrxLogOutput(GetResultsDirectory(DebuggerIntegrationTests))
                    .WithDatadogLogger()
                    .SetProjectFile(DebuggerIntegrationTests));

                string GetTestFilter()
                {
                    var filter = (IsWin, IsArm64) switch
                    {
                        (true, _) => "(RunOnWindows=True)&(SkipInCI!=True)",
                        (_, true) => "(Category!=ArmUnsupported)&(SkipInCI!=True)",
                        _ => "(Category!=LinuxUnsupported)&(SkipInCI!=True)",
                    };

                    return string.IsNullOrEmpty(Filter) ? filter : $"{Filter}&{filter}";
                }
            }
            finally
            {
                CopyDumpsToBuildData();
            }
        });
}
