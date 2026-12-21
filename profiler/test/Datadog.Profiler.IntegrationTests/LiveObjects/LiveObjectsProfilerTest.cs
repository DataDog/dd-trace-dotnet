// <copyright file="LiveObjectsProfilerTest.cs" company="Datadog">
// Unless explicitly stated otherwise all files in this repository are licensed under the Apache 2 License.
// This product includes software developed at Datadog (https://www.datadoghq.com/). Copyright 2022 Datadog, Inc.
// </copyright>

using Datadog.Profiler.IntegrationTests.Helpers;
using Datadog.Profiler.IntegrationTests.Helpers.Profiles;
using FluentAssertions;
using Xunit;
using Xunit.Abstractions;

namespace Datadog.Profiler.IntegrationTests.LiveObjects
{
    public class LiveObjectsProfilerTest
    {
        private const string ScenarioGenerics = "--scenario 13";
        private const string ScenarioFailedAllocations = "--scenario 33";

        private static readonly StackTrace FailedAllocationStack = new(
            StackFrame.Build()
                .Module("Samples.Computer01")
                .Namespace("Samples.Computer01")
                .Type("FailedAllocations")
                .Function("OnProcess")
                .Signature("()"));

        private readonly ITestOutputHelper _output;

        public LiveObjectsProfilerTest(ITestOutputHelper output)
        {
            _output = output;
        }

        [TestAppFact(TestApplication.Computer01, TestFramework.Net7)]
        public void ShouldGetGarbageCollectionSamples(TestAppContext app)
        {
            var runner = app.CreateRunner(_output, commandLine: ScenarioGenerics);
            runner.Environment.EnableOnly(ProfilerFeature.LiveHeap);

            using var run = runner.Run();

            run.UploadCount.Should().BePositive();
            run.Profiles.Profiles.Should().NotBeEmpty().And.OnlyContain(profile => profile.Samples.Count > 0);
            run.Profiles.Samples.Should().OnlyContain(sample => sample.Labels.Has(ProfileLabelNames.ObjectLifetime));
        }

        // AllocationSampled events exist only on .NET 10+
        // Linux only: not validated on Windows
        [Trait("Category", "LinuxOnly")]
        [TestAppFact(TestApplication.Computer01, MinimumFramework = TestFramework.Net10)]
        public void ShouldNotTrackFailedAllocations(TestAppContext app)
        {
            var runner = app.CreateRunner(_output, commandLine: ScenarioFailedAllocations);
            runner.Environment.EnableOnly(ProfilerFeature.LiveHeap, ProfilerFeature.Allocations);

            // 64 MB: smaller than the scenario's buffer, so each allocation fails with an OutOfMemoryException
            runner.Environment.SetVariable("DOTNET_GCHeapHardLimit", "0x4000000");

            // the run fails if the process does not exit with 0
            using var run = runner.Run();

            // the samples of the real allocations of OnProcess show that the scenario ran and that its frames are symbolized
            var allocationSamples = run.Profiles.WithNonZeroValue(ProfileValue.AllocationCount);
            allocationSamples.Should()
                .Contain(sample => sample.CallStack.ContainsSequence(FailedAllocationStack))
                .And.NotContain(sample => IsFailedAllocation(sample));
            run.Profiles.WithNonZeroValue(ProfileValue.LiveObjectCount).Should().NotContain(sample => IsFailedAllocation(sample));
        }

        // OnProcess also allocates real objects after each failed allocation: the runtime when it throws the OutOfMemoryException
        // (the exception, for example), and the scenario (an int[]). Only the failed allocations are System.Byte[]
        private static bool IsFailedAllocation(ProfileSample sample)
        {
            return sample.AllocationClass() == "System.Byte[]" && sample.CallStack.ContainsSequence(FailedAllocationStack);
        }
    }
}
