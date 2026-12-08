// <copyright file="TieredCompilationCodeCacheTest.cs" company="Datadog">
// Unless explicitly stated otherwise all files in this repository are licensed under the Apache 2 License.
// This product includes software developed at Datadog (https://www.datadoghq.com/). Copyright 2022 Datadog, Inc.
// </copyright>

using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Linq;
using Datadog.Profiler.IntegrationTests.Helpers;
using Datadog.Profiler.IntegrationTests.Helpers.Logs;
using Datadog.Profiler.IntegrationTests.Helpers.Profiles;
using Datadog.Trace.TestHelpers;
using FluentAssertions;
using MessagePack;
using Xunit.Abstractions;

namespace Datadog.Profiler.IntegrationTests.Bugs
{
    public class TieredCompilationCodeCacheTest
    {
        private const string ScenarioTieredCompilation = "--scenario 32 --iterations 1";
        private const string StrictTieredCompilation = "SAMPLES_COMPUTER01_TEST_TIERED_COMPILATION";
        private const string SamplingCompleted = "TieredCompilation post-promotion sampling completed";

        private static readonly StackTrace ExpectedTieredStack = new(
            StackFrame.Build()
                .Module("Samples.Computer01")
                .Namespace("Samples.Computer01")
                .Type("TieredCompilation")
                .Function("HotTier1Worker")
                .Signature("()"),
            StackFrame.Build()
                .Module("Samples.Computer01")
                .Namespace("Samples.Computer01")
                .Type("TieredCompilation")
                .Function("MiddleTieredCaller")
                .Signature("()"),
            StackFrame.Build()
                .Module("Samples.Computer01")
                .Namespace("Samples.Computer01")
                .Type("TieredCompilation")
                .Function("OuterTieredCaller")
                .Signature("()"),
            StackFrame.Build()
                .Module("Samples.Computer01")
                .Namespace("Samples.Computer01")
                .Type("TieredCompilation")
                .Function("RunAfterTier1Promotion")
                .Signature("()"));

        private readonly ITestOutputHelper _output;

        public TieredCompilationCodeCacheTest(ITestOutputHelper output)
        {
            _output = output;
        }

        [TestAppFact(TestApplication.Computer01, MinimumFramework = TestFramework.NetCoreApp31)]
        public void ShouldResolveTier1FramesWithManagedCodeCache(TestAppContext app)
        {
            var runner = app.CreateRunner(_output, commandLine: ScenarioTieredCompilation);
            ConfigureTieredCpuCodeCacheRun(runner);

            using var run = runner.Run();

            AssertTier1StackResolved(run);
        }

        [TestAppFact(TestApplication.Computer01, MinimumFramework = TestFramework.NetCoreApp31)]
        public void ShouldResolveReJittedTier1FramesWithManagedCodeCache(TestAppContext app)
        {
            var runner = app.CreateRunner(_output, commandLine: ScenarioTieredCompilation, enableTracer: true);
            ConfigureTieredCpuCodeCacheRun(runner);

            // Avoid synchronous per-span debug logging during warmup to reduce work competing with tiered JIT.
            // CallTarget ReJIT and span emission remain verified via MockDatadogAgent.
            runner.Environment.SetVariable("DD_TRACE_DEBUG", "0");

            using var agent = MockDatadogAgent.CreateHttpAgent(runner.XUnitLogger);
            var spanResources = new ConcurrentBag<string>();
            agent.TracerRequestReceived += (_, ctx) =>
            {
                var traces = MessagePackSerializer.Deserialize<List<List<MockSpan>>>(ctx.Value.Request.InputStream);
                foreach (var trace in traces)
                {
                    foreach (var span in trace)
                    {
                        if (!string.IsNullOrEmpty(span.Resource))
                        {
                            spanResources.Add(span.Resource);
                        }
                    }
                }
            };

            runner.Run(agent);
            using var run = ProfilerTestRun.From(runner, agent);

            AssertTier1StackResolved(run);
            spanResources.Should().Contain(
                ["OuterTieredCaller", "MiddleTieredCaller", "HotTier1Worker"],
                "CallTarget must ReJIT all three [Trace]-annotated methods in the tiered call chain");
        }

        [TestAppFact(TestApplication.Computer01, TestFramework.Net11)]
        public void ShouldFailStrictWarmupWithoutTier1Promotion(TestAppContext app)
        {
            var runner = app.CreateRunner(_output, commandLine: ScenarioTieredCompilation, enableProfiler: false);
            runner.TestDurationInSeconds = null;
            runner.ExpectedExitCode = 1;
            runner.Environment.SetVariable(StrictTieredCompilation, "1");
            DisableTieredCompilation(runner);

            using var agent = MockDatadogAgent.CreateHttpAgent(runner.XUnitLogger);
            runner.Run(agent);

            runner.ProcessOutput.Should().ContainAll(
                "TieredCompilation timed out waiting for Tier 1",
                "OuterTieredCaller=",
                "MiddleTieredCaller=",
                "HotTier1Worker=",
                "AllPromoted=False");
            runner.ProcessOutput.Should().NotContain(SamplingCompleted);
        }

        [TestAppFact(TestApplication.Computer01, TestFramework.Net11)]
        public void ShouldFinishOrdinaryOneShotWithoutTier1Promotion(TestAppContext app)
        {
            var runner = app.CreateRunner(_output, commandLine: ScenarioTieredCompilation, enableProfiler: false);
            runner.TestDurationInSeconds = null;
            runner.Environment.SetVariable(StrictTieredCompilation, "0");
            DisableTieredCompilation(runner);

            using var agent = MockDatadogAgent.CreateHttpAgent(runner.XUnitLogger);
            runner.Run(agent);

            runner.ProcessOutput.Should().ContainAll("AllPromoted=False", "End of 1 iterations of TieredCompilation");
            runner.ProcessOutput.Should().NotContain(SamplingCompleted);
        }

        private static void DisableTieredCompilation(TestApplicationRunner runner)
        {
            runner.Environment.SetVariable("COMPlus_TieredCompilation", "0");
            runner.Environment.SetVariable("DOTNET_TieredCompilation", "0");
        }

        private static void ConfigureTieredCpuCodeCacheRun(TestApplicationRunner runner)
        {
            // The one-shot owns its warmup and sampling windows. Only the runner's outer watchdog applies.
            runner.TestDurationInSeconds = null;
            runner.Environment.SetVariable(StrictTieredCompilation, "1");
            runner.Environment.EnableOnly(ProfilerFeature.Cpu, ProfilerFeature.ManagedCodeCache);
            runner.Environment.SetVariable("COMPlus_TieredCompilation", "1");
            runner.Environment.SetVariable("DOTNET_TieredCompilation", "1");
            runner.Environment.SetVariable("COMPlus_TC_CallCountThreshold", "30");
            runner.Environment.SetVariable("DOTNET_TC_CallCountThreshold", "30");
            runner.Environment.SetVariable("COMPlus_TC_QuickJitForLoops", "1");
            runner.Environment.SetVariable("DOTNET_TC_QuickJitForLoops", "1");

            // By default, call counting starts only after 100ms without new tier-0 JIT activity.
            // Background code (for example the tracer) can keep resetting this delay, so the methods
            // never reach Tier 1 during the warmup. Disable the delay so the promotion does not depend on that activity.
            runner.Environment.SetVariable("COMPlus_TC_CallCountingDelayMs", "0");
            runner.Environment.SetVariable("DOTNET_TC_CallCountingDelayMs", "0");
        }

        private static void AssertTier1StackResolved(ProfilerTestRun run)
        {
            run.ProcessOutput.Should().Contain(
                "AllPromoted=True",
                "the worker call chain must be promoted to Tier 1 before CPU profiling assertions");
            run.ProcessOutput.Should().Contain(
                SamplingCompleted,
                "the sample must complete its CPU sampling window before shutting down");
            run.Logs.NativeProfiler.Should().ContainLine("ManagedCodeCache initialized successfully");
            run.Profiles.Should().HaveSampleTypes(ProfileValue.CpuTime, ProfileValue.CpuSampleCount);
            run.Profiles.Samples.Should().NotBeEmpty();

            var matchingStacks = run.Profiles.CallStacks
                .Where(stack => stack.ContainsSequence(ExpectedTieredStack))
                .ToList();

            matchingStacks.Should().NotBeEmpty(
                "the full call chain must be resolved in a CPU sample taken after Tier 1 promotion");
        }
    }
}
