// <copyright file="CollectibleAssemblyUnloadTest.cs" company="Datadog">
// Unless explicitly stated otherwise all files in this repository are licensed under the Apache 2 License.
// This product includes software developed at Datadog (https://www.datadoghq.com/). Copyright 2022 Datadog, Inc.
// </copyright>

using System.Linq;
using System.Text.RegularExpressions;
using Datadog.Profiler.IntegrationTests.Helpers;
using Datadog.Profiler.IntegrationTests.Helpers.Logs;
using Datadog.Profiler.IntegrationTests.Helpers.Profiles;
using FluentAssertions;
using Xunit;
using Xunit.Abstractions;

namespace Datadog.Profiler.IntegrationTests.LinuxOnly
{
    [Trait("Category", "LinuxOnly")]
    public class CollectibleAssemblyUnloadTest
    {
        // CollectibleAssemblyUnload: load, run and unload an assembly in a collectible AssemblyLoadContext, in a loop
        private const string Scenario = "--scenario 35 --threads 4";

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

        [TestAppFact(TestApplication.Computer01, TestFramework.Net8, TestFramework.Net10)]
        public void CheckThatUnloadsDoNotCrashWithManagedCodeCache(TestAppContext app)
        {
            var runner = app.CreateRunner(_output, commandLine: Scenario);
            runner.TestDurationInSeconds = 30;
            runner.Environment.EnableOnly(ProfilerFeature.WallTime, ProfilerFeature.Cpu, ProfilerFeature.ManagedCodeCache);

            using var run = runner.Run();

            run.Logs.NativeProfiler.Should().ContainLine("FrameStore will rely on ManagedCodeCache to resolve function IDs.");
            Regex.Matches(run.ProcessOutput, @"Collectible context #\d+ collected").Count.Should().BePositive();
            run.ProcessOutput.Should().Contain("after List<RegexOptions>.Add");
            foreach (var value in new[] { ProfileValue.WallTime, ProfileValue.CpuTime })
            {
                var stacks = run.Profiles.WithNonZeroValue(value).CallStacks;
                stacks.Should().Contain(stack => stack.Any(frame => frame.Module == "System.Text.RegularExpressions" && frame.Function.Length > 0));
                stacks.Should().Contain(stack => stack.ContainsSequence(UnloadedFrame)
                                           && stack.Any(frame => frame.Type == "CollectibleAssemblyUnload" && frame.Function == "LoadRunAndUnload"));
            }
        }
    }
}
