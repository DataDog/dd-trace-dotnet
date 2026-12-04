// <copyright file="CollectibleAssemblyUnloadTest.cs" company="Datadog">
// Unless explicitly stated otherwise all files in this repository are licensed under the Apache 2 License.
// This product includes software developed at Datadog (https://www.datadoghq.com/). Copyright 2022 Datadog, Inc.
// </copyright>

using System.Runtime.InteropServices;
using System.Text.RegularExpressions;
using Datadog.Profiler.IntegrationTests.Helpers;
using Datadog.Profiler.IntegrationTests.Helpers.Logs;
using Datadog.Profiler.IntegrationTests.Xunit;
using FluentAssertions;
using Xunit;
using Xunit.Abstractions;

namespace Datadog.Profiler.IntegrationTests.LinuxOnly
{
    [Trait("Category", "LinuxOnly")]
    public class CollectibleAssemblyUnloadTest
    {
        // CollectibleAssemblyUnload: load, run and unload an assembly in a collectible AssemblyLoadContext, in a loop
        private const string Scenario = "--scenario 34 --threads 4";

        // With the managed code cache, the frame of the code that was unloaded before its samples were resolved
        private static readonly StackTrace UnloadedFrame = new(
            StackFrame.Build()
                .Module("Unknown-Assembly")
                .Type("Unknown-Type")
                .Function("UnloadedFrame")
                .Signature("(?)"));

        private readonly ITestOutputHelper _output;

        public CollectibleAssemblyUnloadTest(ITestOutputHelper output)
        {
            _output = output;
        }

        // The profiler resolves the sampled instruction pointers with ICorProfilerInfo::GetFunctionFromIP
        [TestAppFact(TestApplication.Computer01, TestFramework.Net8, TestFramework.Net10)]
        public void CheckThatUnloadsDoNotCrashWithoutManagedCodeCache(TestAppContext app)
        {
            if (RuntimeInformation.ProcessArchitecture == Architecture.Arm64)
            {
                throw new SkipTestException("On ARM64, the profiler does not run without the managed code cache.");
            }

            RunScenario(app, useManagedCodeCache: false);
        }

        // The profiler resolves the sampled instruction pointers with ManagedCodeCache
        [TestAppFact(TestApplication.Computer01, TestFramework.Net8, TestFramework.Net10)]
        public void CheckThatUnloadsDoNotCrashWithManagedCodeCache(TestAppContext app)
        {
            RunScenario(app, useManagedCodeCache: true);
        }

        private void RunScenario(TestAppContext app, bool useManagedCodeCache)
        {
            var runner = app.CreateRunner(_output, commandLine: Scenario);
            runner.TestDurationInSeconds = 30;
            runner.Environment.EnableOnly(ProfilerFeature.WallTime);
            runner.Environment.SetVariable(EnvironmentVariables.UseManagedCodeCache, useManagedCodeCache ? "1" : "0");

            // fails if the process crashes (exit code different from 0)
            using var run = runner.Run();

            run.Logs.NativeProfiler.Should().ContainLine(
                useManagedCodeCache
                    ? "FrameStore will rely on ManagedCodeCache to resolve function IDs."
                    : "FrameStore will not rely on ManagedCodeCache to resolve function IDs.");

            var unloadCount = Regex.Matches(run.ProcessOutput, @"Collectible context #\d+ unloaded").Count;
            _output.WriteLine($"Collectible contexts unloaded: {unloadCount}");
            unloadCount.Should().BePositive();

            run.Profiles.Samples.Should().NotBeEmpty();

            if (useManagedCodeCache)
            {
                run.Profiles.CallStacks.Should().Contain(stack => stack.ContainsSequence(UnloadedFrame));
            }
        }
    }
}
