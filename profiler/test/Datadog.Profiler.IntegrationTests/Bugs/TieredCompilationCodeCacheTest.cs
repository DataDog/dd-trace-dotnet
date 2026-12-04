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
        private const string ScenarioTieredCompilation = "--scenario 32";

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

            // EnvironmentHelper enables DD_TRACE_DEBUG=1 by default. Because all three tiered methods are
            // [Trace]-annotated and called repeatedly during WarmUpToTier1, synchronous debug logging on every
            // span pushes hundreds of Serilog/formatting/IO methods past TC_CallCountThreshold=30 into CoreCLR's
            // single FIFO background Tiered JIT queue, starving Tier-1 promotion of the target call chain on
            // slower runners (e.g. Windows x86). CallTarget ReJIT and span emission remain verified via MockDatadogAgent.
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

            spanResources.Should().Contain(
                ["OuterTieredCaller", "MiddleTieredCaller", "HotTier1Worker"],
                "CallTarget must ReJIT all three [Trace]-annotated methods in the tiered call chain");
            AssertTier1StackResolved(run);
        }

        private static void ConfigureTieredCpuCodeCacheRun(TestApplicationRunner runner)
        {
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
            run.Logs.NativeProfiler.Should().ContainLine("ManagedCodeCache initialized successfully");
            run.ProcessOutput.Should().Contain(
                "AllPromoted=True",
                "the worker call chain must be promoted to Tier 1 before CPU profiling assertions");
            run.Profiles.Should().HaveSampleTypes(ProfileValue.CpuTime, ProfileValue.CpuSampleCount);
            run.Profiles.Samples.Should().NotBeEmpty();

            var matchingStacks = run.Profiles.CallStacks
                .Where(stack => stack.ContainsSequence(ExpectedTieredStack))
                .ToList();

            matchingStacks.Should().NotBeEmpty(
                "Tier 1 promoted managed frames must be resolved when ManagedCodeCache is enabled");
        }
    }
}
