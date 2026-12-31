// <copyright file="ProbesTests.cs" company="Datadog">
// Unless explicitly stated otherwise all files in this repository are licensed under the Apache 2 License.
// This product includes software developed at Datadog (https://www.datadoghq.com/). Copyright 2017 Datadog, Inc.
// </copyright>

using System;
using System.Collections.Generic;
using System.Collections.Immutable;
using System.IO;
using System.Linq;
using System.Runtime.CompilerServices;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading.Tasks;
using Datadog.Trace.Configuration;
using Datadog.Trace.Debugger.Configurations.Models;
using Datadog.Trace.Debugger.Helpers;
using Datadog.Trace.Debugger.IntegrationTests.Helpers;
using Datadog.Trace.RemoteConfigurationManagement;
using Datadog.Trace.TestHelpers;
using Datadog.Trace.Vendors.Newtonsoft.Json.Linq;
using FluentAssertions;
using Samples.Probes.TestRuns;
using Samples.Probes.TestRuns.ExpressionTests;
using Samples.Probes.TestRuns.SmokeTests;
using VerifyTests;
using VerifyXunit;
using Xunit;
using Xunit.Abstractions;
using ProbeSampling = Datadog.Trace.Debugger.Configurations.Models.Sampling;

namespace Datadog.Trace.Debugger.IntegrationTests;

[CollectionDefinition(nameof(ProbesTests), DisableParallelization = true)]
[Collection(nameof(ProbesTests))]
[UsesVerify]
public class ProbesTests : TestHelper
{
    private const string TestMaxEvaluationTimeInMilliseconds = "1000";
    private const string AddedProbesInstrumentedLogEntry = "Dynamic Instrumentation.InstrumentProbes: Request to instrument added probes definitions completed.";
    private const string RemovedProbesInstrumentedLogEntry = "Dynamic Instrumentation.InstrumentProbes: Request to de-instrument probes definitions completed.";
    private const string DynamicInstrumentationDisabledRemotelyLogEntry = "Dynamic Instrumentation is disabled by remote enablement.";
    private const string SpanProbeOperationName = "dd.dynamic.span";

    private static readonly Type[] _unoptimizedNotSupportedTypes = new[]
    {
            typeof(AsyncCallChain),
            typeof(AsyncGenericClass),
            typeof(AsyncGenericMethodWithLineProbeTest),
            typeof(AsyncGenericStruct),
            typeof(AsyncInstanceMethod),
            typeof(AsyncInterfaceProperties),
            typeof(AsyncLineProbeWithFieldsArgsAndLocalsTest),
            typeof(AsyncMethodInsideTaskRun),
            typeof(AsyncRecursiveCall),
            typeof(AsyncStaticMethod),
            typeof(AsyncThrowException),
            typeof(AsyncTemplateLocalExitFullSnapshot),
            typeof(AsyncTaskReturnTest),
            typeof(AsyncTaskReturnWithExceptionTest),
            typeof(AsyncTemplateArgExitFullSnapshot),
            typeof(AsyncVoid),
            typeof(AsyncWithGenericArgumentAndLocal),
            typeof(HasLocalsAndReturnValue),
            typeof(MultipleLineProbes),
            typeof(MultipleLineProbesOnSameLine),
            typeof(AsyncMultipleLineProbesOnSameLine),
            typeof(MultiScopesWithSameLocalNameTest),
            typeof(NotSupportedFailureTest),
            typeof(AsyncTryFinallyTest),
            typeof(ConditionAndTemplateChangeTest),
            typeof(AsyncNoHoistedLocal),
            typeof(AsyncMethodWithNotHoistedLocals),
            typeof(BaseLocalWithConcreteTypeInAsyncMethod),
            typeof(ManyLocals),
            typeof(AsyncTryCatchTest),
            typeof(UnboundProbeBecomesBoundTest),
#if NETFRAMEWORK
            typeof(ModuleUnloadTest)
#endif
    };

    public ProbesTests(ITestOutputHelper output)
        : base("Probes", Path.Combine("test", "test-applications", "debugger"), output)
    {
        SetServiceVersion("1.0.0");
        SetEnvironmentVariable(ConfigurationKeys.Debugger.EvaluationTimeoutMs, TestMaxEvaluationTimeInMilliseconds);
    }

    public static IEnumerable<object[]> UdsMemberData =>
        new List<object[]>
        {
            new object[] { typeof(MetricCountInt) },
            new object[] { typeof(AsyncGenericMethod) }
        };

    public static IEnumerable<object[]> SpanDecorationMemberData =>
        new List<object[]>
        {
            new object[] { typeof(SpanDecorationArgsAndLocals) },
            new object[] { typeof(SpanDecorationTwoTags) },
            new object[] { typeof(SpanDecorationSameTags) },
            new object[] { typeof(SpanDecorationSameTagsFirstError) },
            new object[] { typeof(SpanDecorationSameTagsSecondError) },
            new object[] { typeof(SpanDecorationError) }
        };

    public static IEnumerable<object[]> ProbeTests()
    {
        return DebuggerTestHelper.AllTestDescriptions();
    }

    [SkippableFact]
    [Trait("Category", "EndToEnd")]
    [Trait("RunOnWindows", "True")]
    public async Task RedactionFromConfigurationTest()
    {
        var framework = EnvironmentHelper.GetTargetFramework();
        if (framework != "net9.0")
        {
            throw new SkipException("This test should run on net9.0 only.");
        }

        var testDescription = DebuggerTestHelper.SpecificTestDescription(typeof(RedactionTest));
        const int expectedNumberOfSnapshots = 1;
        SkipOverTestIfNeeded(testDescription);
        var guidGenerator = new DeterministicGuidGenerator();
        var probeId = guidGenerator.New().ToString();

        var probes = new[]
        {
            DebuggerTestHelper.CreateDefaultLogProbe("RedactionTest", "Run", guidGenerator: null, probeTestData: new LogMethodProbeTestDataAttribute(probeId: probeId, captureSnapshot: true))
        };

        SetEnvironmentVariable(ConfigurationKeys.Debugger.RedactedIdentifiers, "RedactMe,b");
        SetEnvironmentVariable(ConfigurationKeys.Debugger.RedactedTypes, "Samples.Probes.TestRuns.SmokeTests.RedactMeType*,Samples.Probes.TestRuns.SmokeTests.AnotherRedactMeTypeB");

        await RunSingleTestWithApprovals(testDescription, expectedNumberOfSnapshots, probes);
    }

    [SkippableFact]
    [Trait("Category", "EndToEnd")]
    [Trait("RunOnWindows", "True")]
    public async Task AsyncMethodInGenericClassTest()
    {
        Skip.If(true, "Not supported yet. Internal Jira Ticket: #DEBUG-1092.");

        var testDescription = DebuggerTestHelper.SpecificTestDescription(typeof(AsyncMethodInGenericClassTest));
        const int expectedNumberOfSnapshots = 1;

        var guidGenerator = new DeterministicGuidGenerator();

        var probes = new[]
        {
            DebuggerTestHelper.CreateDefaultLogProbe("GenericClass`1", "Run", guidGenerator)
        };

        await RunSingleTestWithApprovals(testDescription, expectedNumberOfSnapshots, probes);
    }

    [SkippableFact]
    [Trait("Category", "EndToEnd")]
    [Trait("RunOnWindows", "True")]
    public async Task ServiceNameChangedInCode_IsReflectedInSnapshots()
    {
        // We intentionally do NOT set DD_SERVICE via env var here
        // to validate that a runtime update via Tracer.Configure(...) is reflected in debugger snapshots.

        var testDescription = DebuggerTestHelper.SpecificTestDescription(typeof(ChangeServiceNameInCodeTest));

        using var agent = EnvironmentHelper.GetMockAgent();

        // Minimal debugger environment setup without setting ConfigurationKeys.ServiceName
        SetEnvironmentVariable(ConfigurationKeys.Rcm.PollInterval, "100");
        SetEnvironmentVariable(ConfigurationKeys.Debugger.DynamicInstrumentationEnabled, "1");
        SetEnvironmentVariable(ConfigurationKeys.Debugger.MaxDepthToSerialize, "3");
        SetEnvironmentVariable(ConfigurationKeys.Debugger.DiagnosticsInterval, "1");
        SetEnvironmentVariable(ConfigurationKeys.Debugger.MaxTimeToSerialize, "1000");
        SetProbeConfiguration(agent, Array.Empty<LogProbe>());

        using var logEntryWatcher = CreateLogEntryWatcher();
        using var sample = await DebuggerTestHelper.StartSample(this, agent, testDescription.TestType.FullName);

        try
        {
            var guidGenerator = new DeterministicGuidGenerator();
            var probes = new[]
            {
                DebuggerTestHelper.CreateDefaultLogProbe(nameof(ChangeServiceNameInCodeTest), nameof(ChangeServiceNameInCodeTest.BeforeServiceNameChange), guidGenerator: guidGenerator),
                DebuggerTestHelper.CreateDefaultLogProbe(nameof(ChangeServiceNameInCodeTest), nameof(ChangeServiceNameInCodeTest.AfterServiceNameChange), guidGenerator: guidGenerator),
            };
            var beforeProbeId = probes[0].Id;
            var afterProbeId = probes[1].Id;

            SetProbeConfiguration(agent, probes);
            await logEntryWatcher.WaitForLogEntry(AddedProbesInstrumentedLogEntry);

            agent.ClearSnapshots();

            await sample.RunCodeSample();

            var snapshots = await agent.WaitForSnapshots(snapshotCount: 2, timeout: TimeSpan.FromSeconds(15));

            string beforeService = null;
            string afterService = null;

            foreach (var raw in snapshots)
            {
                var token = JToken.Parse(raw);
                var id = token.SelectToken("debugger.snapshot.probe.id")?.Value<string>();
                if (string.Equals(id, beforeProbeId, StringComparison.Ordinal))
                {
                    beforeService = token["service"]?.Value<string>();
                }
                else if (string.Equals(id, afterProbeId, StringComparison.Ordinal))
                {
                    afterService = token["service"]?.Value<string>();
                }
            }

            if (beforeService is null || afterService is null)
            {
                var details = snapshots.Select(s =>
                {
                    var t = JToken.Parse(s);
                    var pid = t.SelectToken("debugger.snapshot.probe.id")?.Value<string>();
                    var service = t["service"]?.Value<string>();
                    var loggerName = t.SelectToken("logger.name")?.Value<string>();
                    var loggerMethod = t.SelectToken("logger.method")?.Value<string>();
                    return $"probe.id={pid}, service={service}, logger.name={loggerName}, logger.method={loggerMethod}";
                });

                throw new InvalidOperationException(
                    $"Did not find expected probe ids in snapshots. Expected beforeProbeId={beforeProbeId}, afterProbeId={afterProbeId}. " +
                    $"Snapshots: {string.Join(" | ", details)}");
            }

            // baseline should be the app name (Samples.Probes)
            beforeService.Should().Be("samples.probes");
            afterService.Should().Be(ChangeServiceNameInCodeTest.UpdatedServiceName);
        }
        finally
        {
            await sample.StopSample();
        }
    }

    // A span probe creates spans whenever its instrumentation runs, even while Dynamic Instrumentation is off,
    // so it shows whether the probe was really removed when DI was disabled remotely.
    [SkippableTheory]
    [CombinatorialData]
    [Trait("Category", "EndToEnd")]
    [Trait("RunOnWindows", "True")]
    public async Task SpanProbeIsRemovedWhenDynamicInstrumentationIsDisabledRemotely(bool enabledByEnvironment)
    {
        var testDescription = DebuggerTestHelper.SpecificTestDescription(typeof(SpanOnMethodWithArgsTest));
        var spanProbe = DebuggerTestHelper.GetAllMethodProbes(testDescription.TestType, EnvironmentHelper.GetTargetFramework(), unlisted: false, new DeterministicGuidGenerator())
                                          .Single(p => DebuggerTestHelper.IsSpanProbe(p.ProbeTestData))
                                          .Probe;

        using var agent = EnvironmentHelper.GetMockAgent();
        SetEnvironmentVariable(ConfigurationKeys.ServiceName, EnvironmentHelper.SampleName);
        SetEnvironmentVariable(ConfigurationKeys.Rcm.PollInterval, "100");
        SetEnvironmentVariable(ConfigurationKeys.Rcm.RemoteConfigurationEnabled, "true");
        if (enabledByEnvironment)
        {
            SetEnvironmentVariable(ConfigurationKeys.Debugger.DynamicInstrumentationEnabled, "1");
        }

        // Without the environment variable, DI is enabled remotely
        SetDynamicInstrumentationRemoteConfiguration(agent, spanProbe, dynamicInstrumentationEnabled: enabledByEnvironment ? null : true);

        using var logEntryWatcher = CreateLogEntryWatcher($"_env_{enabledByEnvironment}");
        using var sample = await DebuggerTestHelper.StartSample(this, agent, testDescription.TestType.FullName);
        try
        {
            await logEntryWatcher.WaitForLogEntry(AddedProbesInstrumentedLogEntry);
            await sample.RunCodeSample();
            await agent.WaitForSpansAsync(1, operationName: SpanProbeOperationName);

            // The probe configuration stays: only DI is turned off
            SetDynamicInstrumentationRemoteConfiguration(agent, spanProbe, dynamicInstrumentationEnabled: false);
            await logEntryWatcher.WaitForLogEntry(DynamicInstrumentationDisabledRemotelyLogEntry);
            await sample.RunCodeSample();

            SetDynamicInstrumentationRemoteConfiguration(agent, spanProbe, dynamicInstrumentationEnabled: true);
            await logEntryWatcher.WaitForLogEntry(AddedProbesInstrumentedLogEntry);
            await sample.RunCodeSample();

            // Each run calls the probed method once, so only the first and the last runs should create a span.
            // Once two spans arrived, wait a few seconds for a third one, which would come from the run while DI was disabled.
            await agent.WaitForSpansAsync(2, operationName: SpanProbeOperationName);
            var spans = await agent.WaitForSpansAsync(3, timeoutInMilliseconds: 5_000, operationName: SpanProbeOperationName, failOnTimeout: false);
            spans.Count(s => s.Name == SpanProbeOperationName).Should().Be(2);
        }
        finally
        {
            await sample.StopSample();
        }
    }

    [SkippableFact]
    [Trait("Category", "EndToEnd")]
    [Trait("RunOnWindows", "True")]
    public async Task AsyncSpanProbeSkipsCallAlreadyRunningWhenInstalled()
    {
        var testDescription = DebuggerTestHelper.SpecificTestDescription(typeof(AsyncSpanProbeInstalledMidCallTest));
        var spanProbe = GetProbeConfiguration(testDescription.TestType, unlisted: true, new DeterministicGuidGenerator()).Single().Probe;

        using var agent = EnvironmentHelper.GetMockAgent();
        SetDebuggerEnvironment(agent);
        using var logEntryWatcher = CreateLogEntryWatcher();
        using var sample = await DebuggerTestHelper.StartSample(this, agent, testDescription.TestType.FullName);
        try
        {
            // Start a call and leave it suspended at its await, then install the probe
            await sample.RunCodeSample();
            SetProbeConfiguration(agent, [spanProbe]);
            await logEntryWatcher.WaitForLogEntry(AddedProbesInstrumentedLogEntry);

            // Release the suspended call, then make a new call
            await sample.RunCodeSample();

            // Only the new call gets a span. No event reports a missing span, so wait briefly for one from the released call.
            await agent.WaitForSpansAsync(1, operationName: SpanProbeOperationName);
            var spans = await agent.WaitForSpansAsync(2, timeoutInMilliseconds: 5_000, operationName: SpanProbeOperationName, failOnTimeout: false);
            spans.Select(s => s.Tags["debugger.probeid"]).Should().Equal(spanProbe.Id);
        }
        finally
        {
            await sample.StopSample();
        }
    }

    [SkippableFact]
    [Trait("Category", "EndToEnd")]
    [Trait("RunOnWindows", "True")]
    public async Task SecondSpanProbeOnSameMethodReportsError()
    {
        var testDescription = DebuggerTestHelper.SpecificTestDescription(typeof(TwoSpanProbesOnSameMethodTest));
        var probes = GetProbeConfiguration(testDescription.TestType, unlisted: true, new DeterministicGuidGenerator()).Select(p => p.Probe).ToArray();

        using var agent = EnvironmentHelper.GetMockAgent();
        SetDebuggerEnvironment(agent);
        using var logEntryWatcher = CreateLogEntryWatcher();
        using var sample = await DebuggerTestHelper.StartSample(this, agent, testDescription.TestType.FullName);
        try
        {
            SetProbeConfiguration(agent, probes);
            await logEntryWatcher.WaitForLogEntry(AddedProbesInstrumentedLogEntry);

            var statuses = await WaitForProbeDiagnostics(agent, probes.Length, expectedFailedStatuses: 1);
            var rejectedProbe = probes.Single(p => statuses[p.Id]["status"].Value<string>() == "ERROR");
            statuses[rejectedProbe.Id]["exception"]["message"].Value<string>().Should().Be("Only one span probe per method is supported; another span probe is already applied to this method.");

            // Removing the applied probe lifts the other one's error
            SetProbeConfiguration(agent, [rejectedProbe]);
            await logEntryWatcher.WaitForLogEntry(RemovedProbesInstrumentedLogEntry);
            statuses = await WaitForProbeDiagnostics(agent, statusCount: 1, expectedFailedStatuses: 0);
            statuses[rejectedProbe.Id]["status"].Value<string>().Should().Be("INSTALLED");
        }
        finally
        {
            await sample.StopSample();
        }
    }

    [SkippableFact(Skip = "Too flakey")]
    [Trait("Category", "EndToEnd")]
    [Trait("RunOnWindows", "True")]
    public async Task TransparentCodeCtorInstrumentationTest()
    {
        var testDescription = DebuggerTestHelper.SpecificTestDescription(typeof(CtorTransparentCodeTest));
        const int expectedNumberOfSnapshots = 1;

        var guidGenerator = new DeterministicGuidGenerator();

        var probes = new[]
        {
            DebuggerTestHelper.CreateDefaultLogProbe("SecurityTransparentTest", ".ctor", guidGenerator),
            DebuggerTestHelper.CreateDefaultLogProbe("CtorTransparentCodeTest", "Run", guidGenerator)
        };

        await RunSingleTestWithApprovals(testDescription, expectedNumberOfSnapshots, probes);
    }

    [Fact(Skip = "FIXME: .NET 9 SDK causes different snapshots in .NET 7+")]
    [Trait("Category", "EndToEnd")]
    [Trait("RunOnWindows", "True")]
    public async Task InstallAndUninstallMethodProbeWithOverloadsTest()
    {
        var testDescription = DebuggerTestHelper.SpecificTestDescription(typeof(OverloadAndSimpleNameTest));
        const int expectedNumberOfSnapshots = 9;

        var probes = GetProbeConfiguration(testDescription.TestType, true, new DeterministicGuidGenerator());

        if (probes.Length != 1)
        {
            throw new InvalidOperationException($"{nameof(InstallAndUninstallMethodProbeWithOverloadsTest)} expected one probe request to exist, but found {probes.Length} probes.");
        }

        await RunSingleTestWithApprovals(testDescription, expectedNumberOfSnapshots, probes.Select(p => p.Probe).ToArray());
    }

    [SkippableFact]
    [Trait("Category", "EndToEnd")]
    [Trait("RunOnWindows", "True")]
    public async Task LineProbeEmit100SnapshotsTest()
    {
        var testDescription = DebuggerTestHelper.SpecificTestDescription(typeof(Emit100LineProbeSnapshotsTest));
        const int expectedNumberOfSnapshots = 100;
        SkipOverTestIfNeeded(testDescription);
        var probes = GetProbeConfiguration(testDescription.TestType, true, new DeterministicGuidGenerator());

        using var agent = EnvironmentHelper.GetMockAgent();
        SetDebuggerEnvironment(agent);
        using var logEntryWatcher = CreateLogEntryWatcher();
        using var sample = await DebuggerTestHelper.StartSample(this, agent, testDescription.TestType.FullName);
        try
        {
            SetProbeConfiguration(agent, probes.Select(p => p.Probe).ToArray());
            await logEntryWatcher.WaitForLogEntry(AddedProbesInstrumentedLogEntry);

            await sample.RunCodeSample();

            var statuses = await agent.WaitForProbesStatuses(probes.Length);
            Assert.Equal(probes.Length, statuses?.Length);

            var snapshots = await agent.WaitForSnapshots(expectedNumberOfSnapshots);
            Assert.Equal(expectedNumberOfSnapshots, snapshots?.Length);
            Assert.True(snapshots.All(IsSaneSnapshot), "Not all snapshots are sane.");
            Assert.True(snapshots.Distinct().Count() == snapshots.Length, "All snapshots should be unique.");
        }
        finally
        {
            await sample.StopSample();
        }

        bool IsSaneSnapshot(string snapshot)
        {
            var shouldBeInSnapshot = new[] { "message", "logger", "stack", "probe", "snapshot", "debugger" };

            return snapshot.Length > 250 &&
                   shouldBeInSnapshot.All(snapshot.Contains);
        }
    }

    [SkippableFact(Skip = "Too flaky, 'Log file was not found for path' error")]
    [Trait("Category", "EndToEnd")]
    [Trait("RunOnWindows", "True")]
    public async Task MoveFromSimpleLogToSnapshotLogTest()
    {
        var testDescription = DebuggerTestHelper.SpecificTestDescription(typeof(SimpleMethodWithLocalsAndArgsTest));
        SkipOverTestIfNeeded(testDescription);
        var probeId = new DeterministicGuidGenerator().New().ToString();
        var expectedNumberOfSnapshots = 1;

        using var agent = EnvironmentHelper.GetMockAgent();
        SetDebuggerEnvironment(agent);
        using var logEntryWatcher = CreateLogEntryWatcher();
        using var sample = await DebuggerTestHelper.StartSample(this, agent, testDescription.TestType.FullName);
        try
        {
            await RunSingle(phaseNumber: 1, captureSnapshot: false);
            await RunSingle(phaseNumber: 2, captureSnapshot: true);
            await RunSingle(phaseNumber: 3, captureSnapshot: false);
            await RunSingle(phaseNumber: 4, captureSnapshot: true);

            async Task RunSingle(int phaseNumber, bool captureSnapshot)
            {
                var probes = new[]
                {
                    DebuggerTestHelper.CreateDefaultLogProbe(nameof(SimpleMethodWithLocalsAndArgsTest), "Method", guidGenerator: null, probeTestData: new LogMethodProbeTestDataAttribute(probeId: probeId, captureSnapshot: captureSnapshot))
                };

                SetProbeConfiguration(agent, probes);
                await logEntryWatcher.WaitForLogEntry(AddedProbesInstrumentedLogEntry);

                await sample.RunCodeSample();

                var statuses = await agent.WaitForProbesStatuses(probes.Length);
                Assert.Equal(probes.Length, statuses?.Length);
                await ApproveStatuses(statuses, testDescription, isMultiPhase: true, phaseNumber: phaseNumber);
                agent.ClearProbeStatuses();

                var snapshots = await agent.WaitForSnapshots(expectedNumberOfSnapshots);
                Assert.Equal(expectedNumberOfSnapshots, snapshots?.Length);
                await ApproveSnapshots(snapshots, testDescription, isMultiPhase: true, phaseNumber: phaseNumber);
                agent.ClearSnapshots();
            }
        }
        finally
        {
            await sample.StopSample();
        }
    }

    [SkippableFact(Skip = "Too flaky, 'Log file was not found for path' error")]
    [Trait("Category", "EndToEnd")]
    [Trait("RunOnWindows", "True")]
    public async Task LineProbeUnboundProbeBecomesBoundTest()
    {
        var testDescription = DebuggerTestHelper.SpecificTestDescription(typeof(UnboundProbeBecomesBoundTest));
        SkipOverTestIfNeeded(testDescription);

        var guidGenerator = new DeterministicGuidGenerator();

        var probes = new[]
        {
            DebuggerTestHelper.CreateLogLineProbe(typeof(Samples.Probes.Unreferenced.External.ExternalTest), new LogLineProbeTestDataAttribute(lineNumber: 11), guidGenerator),
            DebuggerTestHelper.CreateLogLineProbe(typeof(Samples.Probes.Unreferenced.External.ExternalTest), new LogLineProbeTestDataAttribute(lineNumber: 12), guidGenerator),
        };

        var expectedNumberOfSnapshots = probes.Length;

        using var agent = EnvironmentHelper.GetMockAgent();
        SetDebuggerEnvironment(agent);
        using var logEntryWatcher = CreateLogEntryWatcher();
        using var sample = await DebuggerTestHelper.StartSample(this, agent, testDescription.TestType.FullName);
        try
        {
            SetProbeConfiguration(agent, probes);
            await logEntryWatcher.WaitForLogEntry($"ProbeID {probes.First().Id} is unbound.");
            await logEntryWatcher.WaitForLogEntry(AddedProbesInstrumentedLogEntry);

            await sample.RunCodeSample();

            await logEntryWatcher.WaitForLogEntry($"Dynamic Instrumentation.CheckUnboundProbes: {expectedNumberOfSnapshots} unbound probes became bound.");

            Assert.True(await agent.WaitForNoSnapshots(), $"Expected 0 snapshots. Actual: {agent.Snapshots.Count}.");

            await sample.RunCodeSample();

            var statuses = await agent.WaitForProbesStatuses(probes.Length);
            Assert.Equal(probes.Length, statuses?.Length);

            await ApproveStatuses(statuses, testDescription, isMultiPhase: false, phaseNumber: 1);

            var snapshots = await agent.WaitForSnapshots(expectedNumberOfSnapshots);
            Assert.Equal(expectedNumberOfSnapshots, snapshots?.Length);
            await ApproveSnapshots(snapshots, testDescription, isMultiPhase: false, phaseNumber: 1);
        }
        finally
        {
            await sample.StopSample();
        }
    }

#if NETFRAMEWORK
    [SkippableFact]
    [Trait("Category", "EndToEnd")]
    [Trait("RunOnWindows", "True")]
    public async Task ModuleUnloadInNetFramework462Test()
    {
        var testDescription = DebuggerTestHelper.SpecificTestDescription(typeof(ModuleUnloadTest));
        SkipOverTestIfNeeded(testDescription);
        var guidGenerator = new DeterministicGuidGenerator();

        var probes = new[]
        {
            DebuggerTestHelper.CreateLogLineProbe(typeof(Samples.Probes.Unreferenced.External.ExternalTest), new LogLineProbeTestDataAttribute(lineNumber: 11), guidGenerator),
            DebuggerTestHelper.CreateLogLineProbe(typeof(Samples.Probes.Unreferenced.External.ExternalTest), new LogLineProbeTestDataAttribute(lineNumber: 12), guidGenerator),
        };

        var expectedNumberOfSnapshots = probes.Length;

        using var agent = EnvironmentHelper.GetMockAgent();
        SetDebuggerEnvironment(agent);
        using var logEntryWatcher = CreateLogEntryWatcher();
        using var sample = await DebuggerTestHelper.StartSample(this, agent, testDescription.TestType.FullName);
        try
        {
            await sample.RunCodeSample();

            Assert.True(await agent.WaitForNoSnapshots(), $"Expected 0 snapshots. Actual: {agent.Snapshots.Count}.");

            SetProbeConfiguration(agent, probes);

            await logEntryWatcher.WaitForLogEntry(AddedProbesInstrumentedLogEntry);

            await sample.RunCodeSample();

            var statuses = await agent.WaitForProbesStatuses(probes.Length);
            Assert.Equal(probes.Length, statuses?.Length);

            await ApproveStatuses(statuses, testDescription, isMultiPhase: false, phaseNumber: 1);

            var snapshots = await agent.WaitForSnapshots(expectedNumberOfSnapshots);
            Assert.Equal(expectedNumberOfSnapshots, snapshots?.Length);
            await ApproveSnapshots(snapshots, testDescription, isMultiPhase: false, phaseNumber: 1);
        }
        finally
        {
            await sample.StopSample();
        }
    }

    [SkippableFact]
    [Trait("Category", "EndToEnd")]
    [Trait("RunOnWindows", "True")]
    public async Task NGenInlinerOnFirstCallAfterModuleLoadInNetFrameworkTest()
    {
        var testDescription = DebuggerTestHelper.SpecificTestDescription(typeof(NGenInlinerAfterModuleLoadTest));
        if (!testDescription.IsOptimized)
        {
            throw new SkipException("NGen only inlines optimized code.");
        }

        SetEnvironmentVariable(ConfigurationKeys.TraceMethods, "Samples.Probes.Unreferenced.External.NGenInlinedTarget[Target]");
        var externalAssemblyPath = Path.Combine(Path.GetDirectoryName(EnvironmentHelper.GetSampleApplicationPath()), "Samples.Probes.Unreferenced.External.dll");
        NgenHelper.InstallToNativeImageCache(Output, externalAssemblyPath);
        try
        {
            using var agent = EnvironmentHelper.GetMockAgent();
            using var sample = await DebuggerTestHelper.StartSample(this, agent, testDescription.TestType.FullName);
            try
            {
                // The module load instruments Target, then Caller runs once.
                await sample.RunCodeSample();

                var spans = await agent.WaitForSpansAsync(1, operationName: "trace.annotation");
                spans.Should().ContainSingle(span => span.Resource == "NGenInlinedTarget.Target");
            }
            finally
            {
                await sample.StopSample();
            }
        }
        finally
        {
            NgenHelper.UninstallFromNativeImageCache(Output, externalAssemblyPath);
        }
    }
#endif

    [SkippableTheory]
    [Trait("Category", "EndToEnd")]
    [Trait("RunOnWindows", "True")]
    [MemberData(nameof(ProbeTests))]
    [Flaky("This test fails for various different reasons and needs investigating")]
    public async Task MethodProbeTest(ProbeTestDescription testDescription)
    {
        SkipOverTestIfNeeded(testDescription);
        await RunMethodProbeTests(testDescription, true);
    }

    [SkippableTheory]
    [Trait("Category", "EndToEnd")]
    [Trait("RunOnWindows", "True")]
    [InlineData(typeof(CaptureExpressionsMethod))]
    [InlineData(typeof(CaptureExpressionsLine))]
    [InlineData(typeof(CaptureExpressionsComplex))]
    [InlineData(typeof(CaptureExpressionsMultipleProbes))]
    public async Task CaptureExpressionProbeTest(Type testType)
    {
        var testDescription = DebuggerTestHelper.SpecificTestDescription(testType);
        await RunCaptureExpressionProbeTest(testDescription);
    }

    [SkippableFact]
    [Trait("Category", "EndToEnd")]
    [Trait("RunOnWindows", "True")]
    public async Task CoordinatedSnapshotProbesEmitCompleteChains()
    {
        const int ExpectedProbeCount = 3;
        const int TraceCount = 30;
        var testDescription = DebuggerTestHelper.SpecificTestDescription(typeof(CoordinatedSamplingTest));
        var probes = GetProbeConfiguration(testDescription.TestType, unlisted: true, new DeterministicGuidGenerator())
                    .Where(probe => probe.Probe.Where.MethodName is not null)
                    .Select(probe => (LogProbe)probe.Probe)
                    .ToArray();
        probes.Should().HaveCount(ExpectedProbeCount);

        foreach (var probe in probes)
        {
            probe.Sampling = new ProbeSampling { SnapshotsPerSecond = 1 };
        }

        using var agent = EnvironmentHelper.GetMockAgent();
        SetDebuggerEnvironment(agent);
        using var logEntryWatcher = CreateLogEntryWatcher();
        using var sample = await DebuggerTestHelper.StartSample(this, agent, testDescription.TestType.FullName);
        try
        {
            SetProbeConfiguration(agent, probes);
            await logEntryWatcher.WaitForLogEntry(AddedProbesInstrumentedLogEntry);
            agent.ClearSnapshots();

            // Keep each trace alive long enough for the requests to span multiple one-second sampler
            // windows. A tight loop would pass before coordination because every sampler starts with
            // the same full budget.
            for (var i = 0; i < TraceCount; i++)
            {
                await sample.RunCodeSample();
            }

            await Task.Delay(TimeSpan.FromSeconds(3));

            var expectedProbeIds = probes.Select(probe => probe.Id).ToArray();
            var snapshotsByTrace = agent.Snapshots
                                        .Select(JToken.Parse)
                                        .GroupBy(snapshot => snapshot["dd.trace_id"]?.Value<string>())
                                        .ToArray();

            snapshotsByTrace.Should().NotBeEmpty();
            snapshotsByTrace.Length.Should().BeLessThan(TraceCount);
            foreach (var traceSnapshots in snapshotsByTrace)
            {
                traceSnapshots.Key.Should().NotBeNullOrEmpty();
                traceSnapshots.Select(snapshot => snapshot.SelectToken("debugger.snapshot.probe.id")?.Value<string>())
                              .Should()
                              .BeEquivalentTo(expectedProbeIds);
            }
        }
        finally
        {
            await sample.StopSample();
        }
    }

    [SkippableFact]
    [Trait("Category", "EndToEnd")]
    [Trait("RunOnWindows", "True")]
    public async Task CoordinatedLineProbesEmitOncePerTrace()
    {
        var testDescription = DebuggerTestHelper.SpecificTestDescription(typeof(CoordinatedSamplingTest));
        var probes = GetProbeConfiguration(testDescription.TestType, unlisted: true, new DeterministicGuidGenerator())
                    .Where(probe => probe.Probe.Where.MethodName is null)
                    .Select(probe => (LogProbe)probe.Probe)
                    .ToArray();
        probes.Should().HaveCount(2);

        using var agent = EnvironmentHelper.GetMockAgent();
        SetDebuggerEnvironment(agent);
        using var logEntryWatcher = CreateLogEntryWatcher();
        using var sample = await DebuggerTestHelper.StartSample(this, agent, testDescription.TestType.FullName);
        try
        {
            SetProbeConfiguration(agent, probes);
            await logEntryWatcher.WaitForLogEntry(AddedProbesInstrumentedLogEntry);
            agent.ClearSnapshots();

            await sample.RunCodeSample();

            await agent.WaitForSnapshots(probes.Length, TimeSpan.FromSeconds(15));
            await Task.Delay(TimeSpan.FromSeconds(3));

            var snapshots = agent.Snapshots.ToArray();
            snapshots.Should().HaveCount(probes.Length);
            snapshots.Select(JToken.Parse)
                     .Select(snapshot => snapshot.SelectToken("debugger.snapshot.probe.id")?.Value<string>())
                     .Should()
                     .BeEquivalentTo(probes.Select(probe => probe.Id));
        }
        finally
        {
            await sample.StopSample();
        }
    }

    [SkippableFact]
    [Trait("Category", "EndToEnd")]
    [Trait("RunOnWindows", "True")]
    public async Task ConditionErrorFullSnapshotOmitsCaptureData()
    {
        var testDescription = DebuggerTestHelper.SpecificTestDescription(typeof(FullSnapshotWithConditionError));
        var probes = GetProbeConfiguration(testDescription.TestType, unlisted: true, new DeterministicGuidGenerator());
        var snapshotProbes = probes.Select(p => p.Probe).ToArray();

        using var agent = EnvironmentHelper.GetMockAgent();
        SetDebuggerEnvironment(agent);
        using var logEntryWatcher = CreateLogEntryWatcher(nameof(ConditionErrorFullSnapshotOmitsCaptureData));
        using var sample = await DebuggerTestHelper.StartSample(this, agent, testDescription.TestType.FullName);
        try
        {
            SetProbeConfiguration(agent, snapshotProbes);
            await logEntryWatcher.WaitForLogEntry(AddedProbesInstrumentedLogEntry);

            await sample.RunCodeSample();

            var snapshots = await agent.WaitForSnapshots(snapshotProbes.Length);
            Assert.Equal(snapshotProbes.Length, snapshots?.Length);

            var snapshot = JToken.Parse(snapshots[0]);
            var evaluationErrors = snapshot.SelectToken("debugger.snapshot.evaluationErrors") as JArray;
            evaluationErrors.Should().NotBeNull();
            evaluationErrors.Should().ContainSingle();
            evaluationErrors![0]["expr"]?.Value<string>().Should().Be("this.undefined");
            evaluationErrors[0]["message"]?.Value<string>().Should().NotBeNullOrEmpty();
            snapshot.SelectToken("debugger.snapshot.captures.entry").Should().BeNull();
            snapshot.SelectToken("debugger.snapshot.captures.return").Should().BeNull();
            snapshot.SelectToken("debugger.snapshot.captures.lines").Should().BeNull();

            await ApproveSnapshots(snapshots, testDescription, isMultiPhase: false, phaseNumber: 1);
        }
        finally
        {
            await sample.StopSample();
        }
    }

    [SkippableTheory]
    [Trait("Category", "EndToEnd")]
    [Trait("RunOnWindows", "True")]
    [MemberData(nameof(SpanDecorationMemberData))]
    [Flaky("Identified as flaky in error tracking. Marked as flaky until solved.")]
    public async Task SpanDecorationTest(Type testType)
    {
        var method = testType.FullName + "[Annotate]";
        SetEnvironmentVariable("DD_TRACE_METHODS", method);
        var testDescription = DebuggerTestHelper.SpecificTestDescription(testType);
        await RunMethodProbeTests(testDescription, false);
    }

    [SkippableFact]
    [Trait("Category", "EndToEnd")]
    [Trait("Category", "ArmUnsupported")]
    [Trait("Category", "LinuxUnsupported")]
    [Trait("RunOnWindows", "True")]
    [Flaky("Named pipes is flaky", maxRetries: 3)]
    public async Task MethodProbeTest_NamedPipes()
    {
        if (!EnvironmentTools.IsWindows())
        {
            throw new SkipException("WindowsNamedPipe transport is only supported on Windows");
        }

        var testType = DebuggerTestHelper.FirstSupportedProbeTestType(EnvironmentHelper.GetTargetFramework());
        var testDescription = DebuggerTestHelper.SpecificTestDescription(typeof(AsyncGenericMethod));
        EnvironmentHelper.EnableWindowsNamedPipes();

        await RunMethodProbeTests(testDescription, false);
    }

#if NETCOREAPP3_1_OR_GREATER
    [SkippableTheory]
    [Trait("Category", "EndToEnd")]
    [Trait("RunOnWindows", "False")]
    [MemberData(nameof(UdsMemberData))]
    public async Task MethodProbeTest_UDS(Type type)
    {
        if (EnvironmentTools.IsWindows())
        {
            throw new SkipException("Can't use UDS on Windows");
        }

        var testType = DebuggerTestHelper.SpecificTestDescription(type);
        EnvironmentHelper.EnableUnixDomainSockets();
        await RunMethodProbeTests(testType, true);
    }

#endif

    private LogEntryWatcher CreateLogEntryWatcher(string suffix = "", [CallerMemberName] string testName = null)
    {
        // Create a subdirectory for the logs based on the test name and suffix
        // And write logs there instead
        var logDir = Path.Combine(LogDirectory, $"{testName}{suffix}");
        Directory.CreateDirectory(logDir);
        SetEnvironmentVariable(ConfigurationKeys.LogDirectory, logDir);

        string processName = EnvironmentHelper.IsCoreClr() ? "dotnet" : "Samples.Probes";
        return new LogEntryWatcher($"dotnet-tracer-managed-{processName}*", logDir, Output);
    }

    private async Task RunMethodProbeTests(ProbeTestDescription testDescription, bool useStatsD)
    {
        var probes = GetProbeConfiguration(testDescription.TestType, false, new DeterministicGuidGenerator());

        using var agent = EnvironmentHelper.GetMockAgent(useStatsD: useStatsD);
        SetDebuggerEnvironment(agent);
        using var logEntryWatcher = CreateLogEntryWatcher($"optimized_{testDescription.IsOptimized}_type_{testDescription.TestType.Name}");
        using var sample = await DebuggerTestHelper.StartSample(this, agent, testDescription.TestType.FullName);
        try
        {
            var isSinglePhase = probes.Select(p => p.ProbeTestData.Phase).Distinct().Count() == 1;
            if (isSinglePhase)
            {
                await PerformSinglePhaseProbeTest();
            }
            else
            {
                await PerformMultiPhasesProbeTest();
            }

            async Task PerformSinglePhaseProbeTest()
            {
                var snapshotProbes = probes.Select(p => p.Probe).ToArray();
                var probeData = probes.Select(p => p.ProbeTestData).ToArray();

                await RunPhase(snapshotProbes, probeData);
            }

            async Task PerformMultiPhasesProbeTest()
            {
                var phaseNumber = 0;
                var groupedPhases =
                    probes
                       .GroupBy(p => p.ProbeTestData.Phase)
                       .OrderBy(group => group.Key);

                foreach (var groupedPhase in groupedPhases)
                {
                    phaseNumber++;

                    var snapshotProbes = groupedPhase.Select(p => p.Probe).ToArray();
                    var probeData = groupedPhase.Select(p => p.ProbeTestData).ToArray();
                    await RunPhase(snapshotProbes, probeData, isMultiPhase: true, phaseNumber);
                }
            }

            async Task RunPhase(ProbeDefinition[] snapshotProbes, ProbeAttributeBase[] probeData, bool isMultiPhase = false, int phaseNumber = 1)
            {
                SetProbeConfiguration(agent, snapshotProbes);

                try
                {
                    if (phaseNumber == 1)
                    {
                        await logEntryWatcher.WaitForLogEntry(AddedProbesInstrumentedLogEntry);
                    }
                    else
                    {
                        await logEntryWatcher.WaitForLogEntries(new[] { AddedProbesInstrumentedLogEntry, RemovedProbesInstrumentedLogEntry });
                    }
                }
                catch (InvalidOperationException e) when (e.Message.StartsWith("Log file was not found for path:"))
                {
                    if (testDescription.TestType == typeof(UndefinedValue) || testDescription.TestType == typeof(MultidimensionalArrayTest))
                    {
                        return;
                    }
                }

                await sample.RunCodeSample();

                await VerifyMetricProbeResults(testDescription, probeData, agent, isMultiPhase, phaseNumber);

                await VerifyLogProbeResults(testDescription, probeData, agent, isMultiPhase, phaseNumber);

                if (probeData.Count(DebuggerTestHelper.IsSpanDecorationProbe) > 0)
                {
                    await VerifySpanDecorationResults(sample, testDescription, probeData, agent, isMultiPhase, phaseNumber);
                }
                else
                {
                    await VerifySpanProbeResults(snapshotProbes, testDescription, probeData, agent, isMultiPhase, phaseNumber);
                }

                // The Datadog-Agent is continuously receiving probe statuses.
                // We may have outdated probe statuses that were sent before the instrumentation took place.
                // To ensure consistency, we are clearing the probe statuses and requesting a fresh batch.
                // This will ensure that the next set of probe statuses received will be up-to-date and accurate.
                agent.ClearProbeStatuses();

                // If there are log probes that expect 0 snapshots it means it's a test that checks failure installation.
                // For a reference, look at: ByRefLikeTest.
                var expectedFailedStatuses = probeData.Count(probeData => probeData.ExpectProbeStatusFailure);

                var statuses = await agent.WaitForProbesStatuses(probeData.Length, expectedFailedStatuses: expectedFailedStatuses);

                Assert.Equal(probeData.Length, statuses?.Length);
                await ApproveStatuses(statuses, testDescription, isMultiPhase, phaseNumber);
                agent.ClearProbeStatuses();
            }
        }
        finally
        {
            await sample.StopSample();
        }
    }

    private async Task VerifySpanDecorationResults(DebuggerSampleProcessHelper sample, ProbeTestDescription testDescription, ProbeAttributeBase[] probeData, MockTracerAgent agent, bool isMultiPhase, int phaseNumber)
    {
        int expectedSpanCount;
        string testNameSuffix;
        if (sample.Process.StartInfo.EnvironmentVariables.ContainsKey("DD_TRACE_METHODS"))
        {
            testNameSuffix = "with.trace.annotation";
            expectedSpanCount = 2;
        }
        else
        {
            testNameSuffix = "with.dynamic.span";
            expectedSpanCount = 1;
        }

        var settings = VerifyHelper.GetSpanVerifierSettings();
        settings.AddSimpleScrubber("out.host: localhost", "out.host: debugger");
        settings.AddSimpleScrubber("out.host: mysql_arm64", "out.host: debugger");
        var testName = isMultiPhase ? $"{testDescription.TestType.Name}_#{phaseNumber}." : testDescription.TestType.Name;
        settings.UseFileName($"{nameof(ProbeTests)}.{testName}.{testNameSuffix}");

        var spans = await agent.WaitForSpansAsync(expectedSpanCount);

        Assert.Equal(expectedSpanCount, spans.Count);

        VerifierSettings.DerivePathInfo(
            (_, projectDirectory, _, _) => new(directory: Path.Combine(projectDirectory, "Approvals", "snapshots")));

        SanitizeSpanTags(spans);

        await VerifyHelper.VerifySpans(spans, settings).DisableRequireUniquePrefix();
    }

    private void SanitizeSpanTags(IImmutableList<MockSpan> spans)
    {
        const string errorTagStartWith = "_dd.di.";
        const string errorTagEndWith = ".evaluation_error";

        foreach (var span in spans)
        {
            // Remove process tags that can be injected on the first span in a payload
            span.Tags.Remove(global::Datadog.Trace.Tags.ProcessTags);

            var toSanitize = span.Tags.Where(tag => tag.Key.StartsWith(errorTagStartWith) && tag.Key.EndsWith(errorTagEndWith)).ToList();
            foreach (var keyValuePair in toSanitize)
            {
                span.Tags[keyValuePair.Key] = keyValuePair.Value.Substring(0, keyValuePair.Value.IndexOf(',')) + " }";
            }
        }

        SanitizeCodeOriginExitFrames(spans);
    }

    private void SanitizeCodeOriginExitFrames(IImmutableList<MockSpan> spans)
    {
        const string codeOriginFrame = "_dd.code_origin.frames";
        foreach (var span in spans)
        {
            var toSanitize = span.Tags.Where(tag => tag.Key.StartsWith(codeOriginFrame)).ToList();
            foreach (var keyValuePair in toSanitize)
            {
                span.Tags.Remove(keyValuePair.Key);
            }
        }
    }

    private async Task VerifySpanProbeResults(ProbeDefinition[] snapshotProbes, ProbeTestDescription testDescription, ProbeAttributeBase[] probeData, MockTracerAgent agent, bool isMultiPhase, int phaseNumber)
    {
        var spanProbes = probeData.Where(DebuggerTestHelper.IsSpanProbe).ToArray();

        if (spanProbes.Any())
        {
            var settings = VerifyHelper.GetSpanVerifierSettings();
            settings.AddSimpleScrubber("out.host: localhost", "out.host: debugger");
            settings.AddSimpleScrubber("out.host: mysql_arm64", "out.host: debugger");
            var testName = isMultiPhase ? $"{testDescription.TestType.Name}_#{phaseNumber}." : testDescription.TestType.Name;
            settings.UseFileName($"{nameof(ProbeTests)}.{testName}.Spans");

            var spans = await agent.WaitForSpansAsync(spanProbes.Length, operationName: SpanProbeOperationName);
            SanitizeCodeOriginExitFrames(spans);

            // Assert.Equal(spanProbes.Length, spans.Count);
            foreach (var span in spans)
            {
                var result = Result.FromSpan(span)
                                   .Properties(s => s
                                                  .Matches(_ => (nameof(span.Name), span.Name), SpanProbeOperationName))
                                   .Tags(s => s
                                             .Matches("component", "trace")
                                             .MatchesOneOf("debugger.probeid", Enumerable.Select<ProbeDefinition, string>(snapshotProbes, p => p.Id).ToArray()));

                // Assert.True(result.Success, result.ToString());
            }

            VerifierSettings.DerivePathInfo((_, projectDirectory, _, _) => new(directory: Path.Combine(projectDirectory, "Approvals", "snapshots")));

            await VerifyHelper.VerifySpans(spans, settings).DisableRequireUniquePrefix();
        }
    }

    private async Task VerifyLogProbeResults(ProbeTestDescription testDescription, ProbeAttributeBase[] probeData, MockTracerAgent agent, bool isMultiPhase, int phaseNumber)
    {
        var logProbes = probeData.Where(DebuggerTestHelper.IsLogProbe).ToArray();

        if (!logProbes.Any())
        {
            return;
        }

        var expectedNumberOfSnapshots = DebuggerTestHelper.CalculateExpectedNumberOfSnapshots(logProbes);
        string[] snapshots;
        if (expectedNumberOfSnapshots == 0)
        {
            Assert.True(await agent.WaitForNoSnapshots(), $"Expected 0 snapshots. Actual: {agent.Snapshots.Count}.");
        }
        else
        {
            snapshots = await agent.WaitForSnapshots(expectedNumberOfSnapshots);
            Assert.Equal(expectedNumberOfSnapshots, snapshots?.Length);
            await ApproveSnapshots(snapshots, testDescription, isMultiPhase, phaseNumber);
            agent.ClearSnapshots();
        }
    }

    private async Task VerifyMetricProbeResults(ProbeTestDescription testDescription, ProbeAttributeBase[] probeData, MockTracerAgent agent, bool isMultiPhase, int phaseNumber)
    {
        var metricProbes = probeData.Where(DebuggerTestHelper.IsMetricProbe).ToArray();

        if (!metricProbes.Any())
        {
            return;
        }

        var expectedNumberOfSnapshots = DebuggerTestHelper.CalculateExpectedNumberOfSnapshots(metricProbes);

        if (expectedNumberOfSnapshots > 0)
        {
            // meaning there is an error so we don't receive metrics but an evaluation error (as a snapshot)
            var snapshots = await agent.WaitForSnapshots(expectedNumberOfSnapshots);
            Assert.Equal(expectedNumberOfSnapshots, snapshots?.Length);
            await ApproveSnapshots(snapshots, testDescription, isMultiPhase, phaseNumber);
            agent.ClearSnapshots();
        }
        else
        {
            var normalizedServiceName = EnvironmentHelper.SampleName.ToLowerInvariant();
            var requests = await agent.WaitForStatsdRequests(metricProbes.Length);
            requests.Should().OnlyContain(s => s.Contains($"service:{normalizedServiceName}"));

            var retried = false;

            foreach (var probeAttributeBase in metricProbes)
            {
                var metricName = (probeAttributeBase as MetricMethodProbeTestDataAttribute)?.MetricName ?? (probeAttributeBase as MetricLineProbeTestDataAttribute)?.MetricName;
                Assert.NotNull(metricName);
                var req = requests.SingleOrDefault(r => r.Contains(metricName));

                if (!retried && req == null)
                {
                    retried = true;
                    await Task.Delay(2000);
                    requests = await agent.WaitForStatsdRequests(metricProbes.Length);
                    req = requests.SingleOrDefault(r => r.Contains(metricName)); // retry
                }

                Assert.NotNull(req);
                req.Should().Contain($"service:{normalizedServiceName}");
                req.Should().Contain($"probe-id:{probeAttributeBase.ProbeId}");
                req.Should().Contain($"debugger.probeid:{probeAttributeBase.ProbeId}");
            }
        }
    }

    /// <summary>
    /// Internal Jira Ticket: DEBUG-1092.
    /// </summary>
    private void SkipOverTestIfNeeded(ProbeTestDescription testDescription)
    {
        if (testDescription.TestType == typeof(LargeSnapshotTest)
          || testDescription.TestType == typeof(NotSupportedFailureTest)
          || testDescription.TestType == typeof(AsyncLineProbeWithFieldsArgsAndLocalsTest)
          || testDescription.TestType == typeof(AsyncCallChain))
        {
            throw new SkipException("Inconsistent approvals.");
        }

        if (testDescription.TestType == typeof(AsyncWithGenericArgumentAndLocal)
         || testDescription.TestType == typeof(EmptyCtorTest)
         || testDescription.TestType == typeof(AsyncGenericClass)
         || testDescription.TestType == typeof(AsyncGenericMethodWithLineProbeTest)
         || testDescription.TestType == typeof(AsyncGenericStruct)
         || testDescription.TestType == typeof(NonSupportedInstrumentationTest)
         || testDescription.TestType == typeof(Emit100LineProbeSnapshotsTest)
         || testDescription.TestType == typeof(NonEmptyCtorTest)
         || testDescription.TestType == typeof(RedactionTest))
        {
            throw new SkipException("Probe status not found or log entry not found.");
        }

        if (testDescription.TestType == typeof(AsyncInstanceMethod) && !EnvironmentTools.IsWindows())
        {
            throw new SkipException("Should run only on Windows. Different approvals between Windows/Linux.");
        }

        if (testDescription.TestType == typeof(AsyncVoid) && !EnvironmentTools.IsWindows())
        {
            throw new SkipException("Should run only on Windows. Different approvals between Windows/Linux.");
        }

        if (!testDescription.IsOptimized && _unoptimizedNotSupportedTypes.Contains(testDescription.TestType))
        {
            throw new SkipException("Current test is not supported with unoptimized code.");
        }

#if NETFRAMEWORK
        if (testDescription.TestType == typeof(ModuleUnloadTest) && testDescription.IsOptimized)
        {
            throw new SkipException("Current test is not supported with optimized code.");
        }
#else
        if (testDescription.TestType == typeof(NullByRefArgAndLocal))
        {
            throw new SkipException("DEBUG-4875, DEBUG-4876");
        }
#endif
    }

    private async Task RunSingleTestWithApprovals(ProbeTestDescription testDescription, int expectedNumberOfSnapshots, params ProbeDefinition[] probes)
    {
        using var agent = EnvironmentHelper.GetMockAgent();

        SetDebuggerEnvironment(agent);

        using var logEntryWatcher = CreateLogEntryWatcher();
        using var sample = await DebuggerTestHelper.StartSample(this, agent, testDescription.TestType.FullName);
        try
        {
            SetProbeConfiguration(agent, probes);

            await logEntryWatcher.WaitForLogEntry(AddedProbesInstrumentedLogEntry);

            await sample.RunCodeSample();

            var snapshots = await agent.WaitForSnapshots(expectedNumberOfSnapshots);
            Assert.Equal(expectedNumberOfSnapshots, snapshots?.Length);
            await ApproveSnapshots(snapshots, testDescription, isMultiPhase: true, phaseNumber: 1);
            agent.ClearSnapshots();

            var statuses = await agent.WaitForProbesStatuses(probes.Length);
            Assert.Equal(probes.Length, statuses?.Length);
            await ApproveStatuses(statuses, testDescription, isMultiPhase: true, phaseNumber: 1);
            agent.ClearProbeStatuses();

            SetProbeConfiguration(agent, Array.Empty<LogProbe>());

            await logEntryWatcher.WaitForLogEntry(RemovedProbesInstrumentedLogEntry);
            Assert.True(await agent.WaitForNoSnapshots(6000), $"Expected 0 snapshots. Actual: {agent.Snapshots.Count}.");
        }
        finally
        {
            await sample.StopSample();
        }
    }

    private async Task RunCaptureExpressionProbeTest(ProbeTestDescription testDescription)
    {
        var probes = GetProbeConfiguration(testDescription.TestType, false, new DeterministicGuidGenerator());
        var snapshotProbes = probes.Select(p => p.Probe).ToArray();

        using var agent = EnvironmentHelper.GetMockAgent();
        SetDebuggerEnvironment(agent);
        using var logEntryWatcher = CreateLogEntryWatcher($"capture_expressions_{testDescription.TestType.Name}");
        using var sample = await DebuggerTestHelper.StartSample(this, agent, testDescription.TestType.FullName);
        try
        {
            SetProbeConfiguration(agent, snapshotProbes);
            await logEntryWatcher.WaitForLogEntry(AddedProbesInstrumentedLogEntry);

            await sample.RunCodeSample();

            var snapshots = await agent.WaitForSnapshots(snapshotProbes.Length);
            Assert.Equal(snapshotProbes.Length, snapshots?.Length);
            var captureExpressionNamesBySnapshot = new List<string[]>();
            foreach (var snapshot in snapshots)
            {
                var token = JToken.Parse(snapshot);
                var captureExpressionNames = GetCaptureExpressionNames(token);
                captureExpressionNames.Should().NotBeEmpty();
                captureExpressionNamesBySnapshot.Add(captureExpressionNames);
                token.SelectToken("debugger.snapshot.captures.return.locals").Should().BeNull();
                token.SelectToken("debugger.snapshot.captures.return.arguments").Should().BeNull();
            }

            if (snapshotProbes.Length > 1)
            {
                captureExpressionNamesBySnapshot
                   .Select(names => string.Join(",", names))
                   .Should()
                   .OnlyHaveUniqueItems();
            }

            await ApproveSnapshots(snapshots, testDescription, isMultiPhase: false, phaseNumber: 1);
        }
        finally
        {
            await sample.StopSample();
        }

        static string[] GetCaptureExpressionNames(JToken token)
        {
            return token
                  .SelectTokens("$..captureExpressions")
                  .SelectMany(captureExpressions => captureExpressions.Children<JProperty>())
                  .Select(property => property.Name)
                  .OrderBy(name => name)
                  .ToArray();
        }
    }

    private async Task<Dictionary<string, JToken>> WaitForProbeDiagnostics(MockTracerAgent agent, int statusCount, int expectedFailedStatuses)
    {
        // Native statuses are polled on a timer (about 1 and 11 seconds after a probe change), so allow more than the default wait
        agent.ClearProbeStatuses();
        var statuses = await agent.WaitForProbesStatuses(statusCount, TimeSpan.FromSeconds(15), expectedFailedStatuses);
        return statuses.Select(s => JObject.Parse(s)["debugger"]["diagnostics"])
                       .ToDictionary(d => d["probeId"].Value<string>());
    }

    private Task ApproveSnapshots(string[] snapshots, ProbeTestDescription testDescription, bool isMultiPhase, int phaseNumber)
    {
        return Approver.ApproveSnapshots(snapshots, GetTestName(testDescription, isMultiPhase, phaseNumber), Output);
    }

    private Task ApproveStatuses(string[] statuses, ProbeTestDescription testDescription, bool isMultiPhase, int phaseNumber)
    {
        return Approver.ApproveStatuses(statuses, GetTestName(testDescription, isMultiPhase, phaseNumber), Output);
    }

    private string GetTestName(ProbeTestDescription testDescription, bool isMultiPhase, int phaseNumber)
    {
        var testName = isMultiPhase ? $"{testDescription.TestType.Name}_#{phaseNumber}." : testDescription.TestType.Name;
        return $"{nameof(ProbeTests)}.{testName}";
    }

    private (ProbeAttributeBase ProbeTestData, ProbeDefinition Probe)[] GetProbeConfiguration(Type testType, bool unlisted, DeterministicGuidGenerator guidGenerator)
    {
        var probes = DebuggerTestHelper.GetAllProbes(testType, EnvironmentHelper.GetTargetFramework(), unlisted, guidGenerator);
        if (!probes.Any())
        {
            throw new SkipException($"No probes for {testType.Name}, skipping.");
        }

        return probes;
    }

    private void SetDebuggerEnvironment(MockTracerAgent agent)
    {
        SetEnvironmentVariable(ConfigurationKeys.ServiceName, EnvironmentHelper.SampleName);
        SetEnvironmentVariable(ConfigurationKeys.Rcm.PollInterval, "100");
        SetEnvironmentVariable(ConfigurationKeys.Debugger.DynamicInstrumentationEnabled, "1");
        SetEnvironmentVariable(ConfigurationKeys.Debugger.MaxDepthToSerialize, "3");
        SetEnvironmentVariable(ConfigurationKeys.Debugger.DiagnosticsInterval, "1");
        SetEnvironmentVariable(ConfigurationKeys.Debugger.MaxTimeToSerialize, "1000");
        SetProbeConfiguration(agent, Array.Empty<LogProbe>());
    }

    private void SetProbeConfiguration(MockTracerAgent agent, ProbeDefinition[] snapshotProbes)
    {
        var configurations = snapshotProbes
            .Select(snapshotProbe =>
                             {
                                 var path = snapshotProbe switch
                                 {
                                     LogProbe log => DefinitionPaths.LogProbe,
                                     MetricProbe metric => DefinitionPaths.MetricProbe,
                                     SpanProbe span => DefinitionPaths.SpanProbe,
                                     SpanDecorationProbe span => DefinitionPaths.SpanDecorationProbe,
                                     _ => throw new ArgumentOutOfRangeException(snapshotProbe.GetType().FullName, "Add a new probe kind"),
                                 };
                                 return (snapshotProbe, RcmProducts.LiveDebugging, $"{path}{snapshotProbe.Id}");
                             })
            .Select(dummy => ((object Config, string ProductName, string Id))dummy);

        agent.SetupRcm(Output, configurations);
    }

    private void SetDynamicInstrumentationRemoteConfiguration(MockTracerAgent agent, ProbeDefinition spanProbe, bool? dynamicInstrumentationEnabled)
    {
        var configurations = new List<(object Config, string ProductName, string Id)>
        {
            (spanProbe, RcmProducts.LiveDebugging, $"{DefinitionPaths.SpanProbe}{spanProbe.Id}")
        };

        if (dynamicInstrumentationEnabled is { } enabled)
        {
            configurations.Add((new { lib_config = new { dynamic_instrumentation_enabled = enabled } }, "APM_TRACING", "apm-tracing-config"));
        }

        agent.SetupRcm(Output, configurations);
    }
}
