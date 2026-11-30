// <copyright file="TieredCompilationCodeCacheTest.cs" company="Datadog">
// Unless explicitly stated otherwise all files in this repository are licensed under the Apache 2 License.
// This product includes software developed at Datadog (https://www.datadoghq.com/). Copyright 2022 Datadog, Inc.
// </copyright>

using System.Linq;
using Datadog.Profiler.IntegrationTests.Helpers;
using Datadog.Profiler.IntegrationTests.Helpers.Logs;
using Datadog.Profiler.IntegrationTests.Helpers.Profiles;
using FluentAssertions;
using Xunit.Abstractions;

namespace Datadog.Profiler.IntegrationTests.Bugs
{
    public class TieredCompilationCodeCacheTest
    {
        private const string ScenarioTieredCompilation = "--scenario 32";
        private const string ScenarioCollectibleAssemblyLoad = "--scenario 33";

        private readonly ITestOutputHelper _output;

        public TieredCompilationCodeCacheTest(ITestOutputHelper output)
        {
            _output = output;
        }

        [TestAppFact(TestApplication.Computer01, MinimumFramework = TestFramework.NetCoreApp31)]
        public void ShouldResolveTier1FramesWithManagedCodeCache(TestAppContext app)
        {
            var runner = app.CreateRunner(_output, commandLine: ScenarioTieredCompilation);
            runner.Environment.EnableOnly(ProfilerFeature.Cpu);
            runner.Environment.SetVariable(EnvironmentVariables.UseManagedCodeCache, "1");
            runner.Environment.SetVariable("COMPlus_TieredCompilation", "1");
            runner.Environment.SetVariable("DOTNET_TieredCompilation", "1");
            runner.Environment.SetVariable("COMPlus_TC_CallCountThreshold", "30");
            runner.Environment.SetVariable("DOTNET_TC_CallCountThreshold", "30");
            runner.Environment.SetVariable("COMPlus_TC_QuickJitForLoops", "1");
            runner.Environment.SetVariable("DOTNET_TC_QuickJitForLoops", "1");

            using var run = runner.Run();

            run.Logs.NativeProfiler.Should().ContainLine("ManagedCodeCache initialized successfully");
            run.ProcessOutput.Should().Contain(
                "AllPromoted=True",
                "the worker call chain must be promoted to Tier 1 before CPU profiling assertions");
            run.Profiles.Should().HaveSampleTypes(ProfileValue.CpuTime, ProfileValue.CpuSampleCount);
            run.Profiles.Samples.Should().NotBeEmpty();

            var expectedStack = new StackTrace(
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

            var matchingStacks = run.Profiles.CallStacks
                .Where(stack => stack.ContainsSequence(expectedStack))
                .ToList();

            matchingStacks.Should().NotBeEmpty(
                "Tier 1 promoted managed frames must be resolved when ManagedCodeCache is enabled");
        }

        [TestAppFact(TestApplication.Computer01, MinimumFramework = TestFramework.NetCoreApp31)]
        public void ShouldHandleCollectibleAssemblyLoadUnloadCyclesWithManagedCodeCache(TestAppContext app)
        {
            var runner = app.CreateRunner(_output, commandLine: ScenarioCollectibleAssemblyLoad);
            runner.Environment.EnableOnly(ProfilerFeature.Cpu);
            runner.Environment.SetVariable(EnvironmentVariables.UseManagedCodeCache, "1");
            runner.Environment.SetVariable("COMPlus_TieredCompilation", "1");
            runner.Environment.SetVariable("DOTNET_TieredCompilation", "1");

            using var run = runner.Run();

            run.Logs.NativeProfiler.Should().ContainLine("ManagedCodeCache initialized successfully");
            run.Logs.NativeProfiler.Should().NotContainErrors();
            run.Profiles.Should().HaveSampleTypes(ProfileValue.CpuTime, ProfileValue.CpuSampleCount);
            run.Profiles.Samples.Should().NotBeEmpty();

            var collectibleFrames = run.Profiles.CallStacks
                .SelectMany(stack => stack)
                .Where(frame => frame.Type == "CollectibleWorkloadType" && frame.Function == "RunCollectibleCpuWork")
                .ToList();

            collectibleFrames.Should().NotBeEmpty(
                "CPU profiles should capture managed frames from collectible assemblies across load/unload cycles");
        }
    }
}
