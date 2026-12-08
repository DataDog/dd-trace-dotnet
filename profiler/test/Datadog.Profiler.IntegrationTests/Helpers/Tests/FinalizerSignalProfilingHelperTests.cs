// <copyright file="FinalizerSignalProfilingHelperTests.cs" company="Datadog">
// Unless explicitly stated otherwise all files in this repository are licensed under the Apache 2 License.
// This product includes software developed at Datadog (https://www.datadoghq.com/). Copyright 2022 Datadog, Inc.
// </copyright>

using System;
using System.IO;
using Datadog.Profiler.IntegrationTests.Helpers.Logs;
using Datadog.Profiler.IntegrationTests.Helpers.Profiles;
using Datadog.Profiler.IntegrationTests.Helpers.Profiles.Tests;
using FluentAssertions;
using Xunit;
using Xunit.Sdk;

namespace Datadog.Profiler.IntegrationTests.Helpers.Tests
{
    [Trait("Category", "TestInfrastructure")]
    public class FinalizerSignalProfilingHelperTests : IDisposable
    {
        private const string DisabledLineForTid4242 =
            "[2026-12-04 | info | PId: 100 | TId: 4242] Disabling signal-based profiling for .NET Finalizer thread (osThreadId=4242) on .NET 8 Linux ARM64.";

        private readonly string _directory;

        public FinalizerSignalProfilingHelperTests()
        {
            _directory = Path.Combine(Path.GetTempPath(), "dd-finalizer-helper-tests-" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(_directory);
        }

        public void Dispose()
        {
            try
            {
                if (Directory.Exists(_directory))
                {
                    Directory.Delete(_directory, true);
                }
            }
            catch (IOException)
            {
            }
        }

        [Fact]
        public void AssertSignalProfilerBehavior_LinuxArm64Net8_PassesWhenFinalizerDisabledAndNotSampled()
        {
            var nativeLogs = CreateNativeLogs(
                DisabledLineForTid4242,
                "[2026-12-04 | debug | PId: 100 | TId: 1001] Creating timer for thread 1001");
            var samples = CreateSamplesWithThreadIds("1001", "1002");

            var act = () => FinalizerSignalProfilingHelper.AssertSignalProfilerBehavior(
                isLinuxArm64Net8: true,
                nativeLogs,
                samples,
                checkTimerNotCreated: true);

            act.Should().NotThrow();
        }

        [Fact]
        public void AssertSignalProfilerBehavior_LinuxArm64Net8_FailsWhenFinalizerThreadHasSample()
        {
            var nativeLogs = CreateNativeLogs(DisabledLineForTid4242);
            var samples = CreateSamplesWithThreadIds("1001", "4242");

            var act = () => FinalizerSignalProfilingHelper.AssertSignalProfilerBehavior(
                isLinuxArm64Net8: true,
                nativeLogs,
                samples,
                checkTimerNotCreated: false);

            act.Should().ThrowExactly<XunitException>()
                .Which.Message.Should().Contain("osThreadId=4242");
        }

        [Fact]
        public void AssertSignalProfilerBehavior_LinuxArm64Net8_FailsWhenTimerCreatedForFinalizer()
        {
            var nativeLogs = CreateNativeLogs(
                DisabledLineForTid4242,
                "[2026-12-04 | debug | PId: 100 | TId: 4242] Creating timer for thread 4242");
            var samples = CreateSamplesWithThreadIds("1001");

            var act = () => FinalizerSignalProfilingHelper.AssertSignalProfilerBehavior(
                isLinuxArm64Net8: true,
                nativeLogs,
                samples,
                checkTimerNotCreated: true);

            act.Should().ThrowExactly<XunitException>()
                .Which.Message.Should().Contain("Creating timer for thread 4242");
        }

        [Fact]
        public void AssertSignalProfilerBehavior_LinuxArm64Net8_AllowsPrefixCollidingTimerTidAndRejectsExactTid()
        {
            const string disabledLineForTid42 =
                "[2026-12-04 | info | PId: 10 | TId: 42] Disabling signal-based profiling for .NET Finalizer thread (osThreadId=42) on .NET 8 Linux ARM64.";

            var prefixLogs = CreateNativeLogs(
                disabledLineForTid42,
                "[2026-12-04 | debug | PId: 10 | TId: 420] Creating timer for thread 420");
            var samples = CreateSamplesWithThreadIds("420");

            var passAct = () => FinalizerSignalProfilingHelper.AssertSignalProfilerBehavior(
                isLinuxArm64Net8: true,
                prefixLogs,
                samples,
                checkTimerNotCreated: true);
            passAct.Should().NotThrow();

            var exactLogs = CreateNativeLogs(
                disabledLineForTid42,
                "[2026-12-04 | debug | PId: 10 | TId: 42] Creating timer for thread 42");
            var failAct = () => FinalizerSignalProfilingHelper.AssertSignalProfilerBehavior(
                isLinuxArm64Net8: true,
                exactLogs,
                samples,
                checkTimerNotCreated: true);
            failAct.Should().ThrowExactly<XunitException>()
                .Which.Message.Should().Contain("Creating timer for thread 42");
        }

        [Fact]
        public void AssertSignalProfilerBehavior_OtherPlatformOrRuntime_PassesWhenAbsentAndFailsWhenPresent()
        {
            var logsWithoutDisable = CreateNativeLogs("[2026-12-04 | info | PId: 100 | TId: 1001] timer_create Cpu profiler is enabled");
            var samples = CreateSamplesWithThreadIds("1001");

            var passAct = () => FinalizerSignalProfilingHelper.AssertSignalProfilerBehavior(
                isLinuxArm64Net8: false,
                logsWithoutDisable,
                samples,
                checkTimerNotCreated: true);
            passAct.Should().NotThrow();

            var logsWithDisable = CreateNativeLogs(DisabledLineForTid4242);
            var failAct = () => FinalizerSignalProfilingHelper.AssertSignalProfilerBehavior(
                isLinuxArm64Net8: false,
                logsWithDisable,
                samples,
                checkTimerNotCreated: false);
            failAct.Should().ThrowExactly<XunitException>()
                .Which.Message.Should().Contain(FinalizerSignalProfilingHelper.DisabledFinalizerLogSubstring);
        }

        [Fact]
        public void AssertNotDisabledForNonSignalProfiler_PassesWhenAbsentAndFailsWhenPresent()
        {
            var logsWithoutDisable = CreateNativeLogs("[2026-12-04 | info | PId: 100 | TId: 1001] Exceptions profiler is enabled");
            var passAct = () => FinalizerSignalProfilingHelper.AssertNotDisabledForNonSignalProfiler(logsWithoutDisable);
            passAct.Should().NotThrow();

            var logsWithDisable = CreateNativeLogs(DisabledLineForTid4242);
            var failAct = () => FinalizerSignalProfilingHelper.AssertNotDisabledForNonSignalProfiler(logsWithDisable);
            failAct.Should().ThrowExactly<XunitException>()
                .Which.Message.Should().Contain(FinalizerSignalProfilingHelper.DisabledFinalizerLogSubstring);
        }

        private ProfilerLogGroup CreateNativeLogs(params string[] lines)
        {
            var logSubdirectory = Path.Combine(_directory, "logs-" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(logSubdirectory);
            File.WriteAllLines(Path.Combine(logSubdirectory, "DD-DotNet-Profiler-Native-app-100.log"), lines);
            return ProfilerLogSet.Read(logSubdirectory).NativeProfiler;
        }

        private ProfileSampleSet CreateSamplesWithThreadIds(params string[] threadIds)
        {
            var pprofSubdirectory = Path.Combine(_directory, "pprof-" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(pprofSubdirectory);

            var profile = new SyntheticProfile().SampleType("cpu", "nanoseconds");
            var location = profile.Location(profile.Function("Main", "Main.cs"), 1);
            foreach (var threadId in threadIds)
            {
                profile.AddSample(
                    new long[] { 10 },
                    new[] { location },
                    SyntheticProfile.SampleLabel.String(ProfileLabelNames.ThreadId, threadId));
            }

            profile.WriteRaw(pprofSubdirectory, "profile.pprof");
            return ProfileReader.Read(pprofSubdirectory).Samples;
        }
    }
}
