// <copyright file="FinalizerSignalProfilingHelper.cs" company="Datadog">
// Unless explicitly stated otherwise all files in this repository are licensed under the Apache 2 License.
// This product includes software developed at Datadog (https://www.datadoghq.com/). Copyright 2022 Datadog, Inc.
// </copyright>

using System;
using System.Runtime.InteropServices;
using System.Text.RegularExpressions;
using Datadog.Profiler.IntegrationTests.Helpers.Logs;
using Datadog.Profiler.IntegrationTests.Helpers.Profiles;
using FluentAssertions;

namespace Datadog.Profiler.IntegrationTests.Helpers
{
    internal static class FinalizerSignalProfilingHelper
    {
        public const string DisabledFinalizerLogSubstring = "Disabling signal-based profiling for .NET Finalizer thread";

        public static readonly Regex DisabledFinalizerLogPattern = new(
            @"Disabling signal-based profiling for \.NET Finalizer thread \(osThreadId=(?<tid>\d+)\) on \.NET 8 Linux ARM64\.",
            RegexOptions.Compiled | RegexOptions.CultureInvariant);

        public static void AssertSignalProfilerBehavior(TestAppContext app, ProfilerTestRun run, bool checkTimerNotCreated = false)
        {
            if (app is null)
            {
                throw new ArgumentNullException(nameof(app));
            }

            if (run is null)
            {
                throw new ArgumentNullException(nameof(run));
            }

            var isLinuxArm64Net8 = RuntimeInformation.IsOSPlatform(OSPlatform.Linux)
                && RuntimeInformation.ProcessArchitecture == Architecture.Arm64
                && app.Framework == TestFramework.Net8;

            AssertSignalProfilerBehavior(isLinuxArm64Net8, run.Logs.NativeProfiler, run.Profiles.Samples, checkTimerNotCreated);
        }

        public static void AssertSignalProfilerBehavior(
            bool isLinuxArm64Net8,
            ProfilerLogGroup nativeLogs,
            ProfileSampleSet samples,
            bool checkTimerNotCreated = false)
        {
            if (nativeLogs is null)
            {
                throw new ArgumentNullException(nameof(nativeLogs));
            }

            if (samples is null)
            {
                throw new ArgumentNullException(nameof(samples));
            }

            if (isLinuxArm64Net8)
            {
                nativeLogs.Should().ContainLine(DisabledFinalizerLogSubstring);

                var matches = nativeLogs.LinesMatching(DisabledFinalizerLogPattern);
                matches.Should().NotBeEmpty("expected the native log line to include osThreadId on .NET 8 Linux ARM64");

                foreach (var match in matches)
                {
                    var tid = DisabledFinalizerLogPattern.Match(match.Line).Groups["tid"].Value;
                    tid.Should().NotBeNullOrEmpty();

                    samples.WithLabel(ProfileLabelNames.ThreadId, tid)
                        .Should()
                        .BeEmpty($"no signal-based sample should be attributed to .NET Finalizer thread (osThreadId={tid})");

                    if (checkTimerNotCreated)
                    {
                        var timerMatches = nativeLogs.LinesMatching(
                            new Regex($@"Creating timer for thread {Regex.Escape(tid)}(?!\d)", RegexOptions.CultureInvariant));
                        timerMatches.Should().BeEmpty(
                            $"no timer should be created for the finalizer: Creating timer for thread {tid}{ProfilerLogGroup.FormatMatches(timerMatches)}");
                    }
                }
            }
            else
            {
                nativeLogs.Should().NotContainLine(DisabledFinalizerLogSubstring);
            }
        }

        public static void AssertNotDisabledForNonSignalProfiler(ProfilerTestRun run)
        {
            if (run is null)
            {
                throw new ArgumentNullException(nameof(run));
            }

            AssertNotDisabledForNonSignalProfiler(run.Logs.NativeProfiler);
        }

        public static void AssertNotDisabledForNonSignalProfiler(ProfilerLogGroup nativeLogs)
        {
            if (nativeLogs is null)
            {
                throw new ArgumentNullException(nameof(nativeLogs));
            }

            nativeLogs.Should().NotContainLine(DisabledFinalizerLogSubstring);
        }
    }
}
