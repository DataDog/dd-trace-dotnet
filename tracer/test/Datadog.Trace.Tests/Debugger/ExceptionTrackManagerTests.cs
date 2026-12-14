// <copyright file="ExceptionTrackManagerTests.cs" company="Datadog">
// Unless explicitly stated otherwise all files in this repository are licensed under the Apache 2 License.
// This product includes software developed at Datadog (https://www.datadoghq.com/). Copyright 2017 Datadog, Inc.
// </copyright>

#nullable enable

using System;
using System.Collections.Generic;
using System.Collections.Specialized;
using System.Reflection;
using System.Runtime.ExceptionServices;
using Datadog.Trace.Configuration;
using Datadog.Trace.Configuration.Telemetry;
using Datadog.Trace.Debugger.ExceptionAutoInstrumentation;
using Datadog.Trace.Debugger.Sink.Models;
using FluentAssertions;
using Xunit;

namespace Datadog.Trace.Tests.Debugger
{
    public class ExceptionTrackManagerTests
    {
        [Fact]
        public void IsSupportedExceptionType_RejectsStackOverflowException()
        {
            var settings = new ExceptionReplaySettings(
                new NameValueConfigurationSource(new NameValueCollection()),
                NullConfigurationTelemetry.Instance);

            using var manager = ExceptionTrackManager.Create(settings);

            manager.IsSupportedExceptionType(typeof(StackOverflowException)).Should().BeFalse();
            manager.IsSupportedExceptionType(typeof(InvalidOperationException)).Should().BeTrue();
        }

        [Fact]
        public void AssignFramesToProbes_SingleCapturedFrame_IsUploadedWithoutNoCaptureReason()
        {
            var thrower = GetMethod(nameof(Thrower));
            ExceptionReplayProbe[] probes = [CreateProbe(thrower)];
            List<string> allFrames = [FrameOf(nameof(Thrower)), "Microsoft.AspNetCore.Mvc.Infrastructure.ActionMethodExecutor.Execute"];

            var assignments = ExceptionTrackManager.AssignFramesToProbes(probes, [thrower], allFrames, maxFramesToCapture: 4, new Exception());

            assignments.Should().Equal(Upload(frameIndex: 0, capturedFrameIndex: 0, probes[0]));
        }

        [Fact]
        public void AssignFramesToProbes_AllFramesCaptured_AreUploadedWithoutNoCaptureReason()
        {
            var outer = GetMethod(nameof(Outer));
            var thrower = GetMethod(nameof(Thrower));
            ExceptionReplayProbe[] probes = [CreateProbe(outer), CreateProbe(thrower)];
            List<string> allFrames = [FrameOf(nameof(Thrower)), FrameOf(nameof(Outer))];

            var assignments = ExceptionTrackManager.AssignFramesToProbes(probes, [outer, thrower], allFrames, maxFramesToCapture: 4, new Exception());

            assignments.Should().Equal(
                Upload(frameIndex: 1, capturedFrameIndex: 0, probes[0]),
                Upload(frameIndex: 0, capturedFrameIndex: 1, probes[1]));
        }

        [Fact]
        public void AssignFramesToProbes_HeadFrameNotCaptured_IsTaggedOnceWithNoCaptureReason()
        {
            var outer = GetMethod(nameof(Outer));
            var thrower = GetMethod(nameof(Thrower));
            ExceptionReplayProbe[] probes = [CreateProbe(outer, Status.ERROR, "error"), CreateProbe(thrower)];
            List<string> allFrames = [FrameOf(nameof(Thrower)), FrameOf(nameof(Outer))];

            var assignments = ExceptionTrackManager.AssignFramesToProbes(probes, [thrower], allFrames, maxFramesToCapture: 4, new Exception());

            assignments.Should().Equal(
                Missing(frameIndex: 1, probes[0], "The method Outer has failed in instrumentation. Failure reason: error"),
                Upload(frameIndex: 0, capturedFrameIndex: 0, probes[1]));
        }

        [Fact]
        public void AssignFramesToProbes_MiddleFrameNotCaptured_IsTaggedWithNoCaptureReason()
        {
            var outer = GetMethod(nameof(Outer));
            var middle = GetMethod(nameof(Middle));
            var thrower = GetMethod(nameof(Thrower));
            ExceptionReplayProbe[] probes = [CreateProbe(outer), CreateProbe(middle, Status.ERROR, "error"), CreateProbe(thrower)];
            List<string> allFrames = [FrameOf(nameof(Thrower)), FrameOf(nameof(Middle)), FrameOf(nameof(Outer))];

            var assignments = ExceptionTrackManager.AssignFramesToProbes(probes, [outer, thrower], allFrames, maxFramesToCapture: 4, new Exception());

            assignments.Should().Equal(
                Upload(frameIndex: 2, capturedFrameIndex: 0, probes[0]),
                Upload(frameIndex: 0, capturedFrameIndex: 1, probes[2]),
                Missing(frameIndex: 1, probes[1], "The method Middle has failed in instrumentation. Failure reason: error"));
        }

        [Fact]
        public void AssignFramesToProbes_MisleadingFrameBelowHead_IsUploadedForBothOccurrences()
        {
            // A recursive call to Rethrower, which also rethrows with ExceptionDispatchInfo.Throw(), while the case has a single probe for it
            var outer = GetMethod(nameof(Outer));
            var rethrower = GetMethod(nameof(Rethrower));
            var thrower = GetMethod(nameof(Thrower));
            ExceptionReplayProbe[] probes = [CreateProbe(outer), CreateProbe(rethrower), CreateProbe(thrower)];
            List<string> allFrames = [FrameOf(nameof(Thrower)), FrameOf(nameof(Rethrower)), FrameOf(nameof(Rethrower)), FrameOf(nameof(Outer))];

            var assignments = ExceptionTrackManager.AssignFramesToProbes(probes, [outer, rethrower, rethrower, thrower], allFrames, maxFramesToCapture: 4, new Exception());

            assignments.Should().Equal(
                Upload(frameIndex: 3, capturedFrameIndex: 0, probes[0]),
                Upload(frameIndex: 0, capturedFrameIndex: 3, probes[2]),
                Upload(frameIndex: 1, capturedFrameIndex: 2, probes[1]),
                Upload(frameIndex: 2, capturedFrameIndex: 1, probes[1]));
        }

        [Fact]
        public void AssignFramesToProbes_HeadFrameDuplicatedByExceptionDispatchInfo_TagsTheOtherOccurrence()
        {
            var rethrower = GetMethod(nameof(Rethrower));
            var thrower = GetMethod(nameof(Thrower));
            ExceptionReplayProbe[] probes = [CreateProbe(rethrower, Status.INSTRUMENTED), CreateProbe(thrower, Status.INSTRUMENTED)];
            List<string> allFrames = [FrameOf(nameof(Thrower)), FrameOf(nameof(Rethrower)), FrameOf(nameof(Rethrower))];

            var assignments = ExceptionTrackManager.AssignFramesToProbes(probes, [rethrower, thrower], allFrames, maxFramesToCapture: 4, new Exception());

            assignments.Should().Equal(
                Upload(frameIndex: 2, capturedFrameIndex: 0, probes[0]),
                Upload(frameIndex: 0, capturedFrameIndex: 1, probes[1]),
                Missing(frameIndex: 1, probes[0], "This frame of Rethrower is a duplication, due to `ExceptionDispatchInfo.Throw()`."));
        }

        [Fact]
        public void AssignFramesToProbes_MaxFramesToCapture_DoesNotCountTheHeadFrame()
        {
            var outer = GetMethod(nameof(Outer));
            var middle = GetMethod(nameof(Middle));
            var thrower = GetMethod(nameof(Thrower));
            ExceptionReplayProbe[] probes = [CreateProbe(outer), CreateProbe(middle), CreateProbe(thrower)];
            List<string> allFrames = [FrameOf(nameof(Thrower)), FrameOf(nameof(Middle)), FrameOf(nameof(Outer))];

            var assignments = ExceptionTrackManager.AssignFramesToProbes(probes, [outer, middle, thrower], allFrames, maxFramesToCapture: 1, new Exception());

            assignments.Should().Equal(
                Upload(frameIndex: 2, capturedFrameIndex: 0, probes[0]),
                Upload(frameIndex: 0, capturedFrameIndex: 2, probes[2]));
        }

        private static ExceptionTrackManager.FrameAssignment Upload(int frameIndex, int capturedFrameIndex, ExceptionReplayProbe probe)
            => ExceptionTrackManager.FrameAssignment.Upload(frameIndex, capturedFrameIndex, probe);

        private static ExceptionTrackManager.FrameAssignment Missing(int frameIndex, ExceptionReplayProbe probe, string reason)
            => ExceptionTrackManager.FrameAssignment.Missing(frameIndex, probe, reason);

        private static ExceptionReplayProbe CreateProbe(MethodInfo method, Status status = Status.RECEIVED, string? errorMessage = null)
            => new(new MethodUniqueIdentifier(method.Module.ModuleVersionId, method.MetadataToken, method), maxFramesToCapture: 4) { ProbeStatus = status, ErrorMessage = errorMessage };

        private static MethodInfo GetMethod(string name)
            => typeof(ExceptionTrackManagerTests).GetMethod(name, BindingFlags.NonPublic | BindingFlags.Static)!;

        private static string FrameOf(string methodName) => $"{typeof(ExceptionTrackManagerTests).FullName}.{methodName}";

        private static void Outer() => Middle();

        private static void Middle() => Thrower();

        private static void Thrower() => throw new InvalidOperationException();

        private static void Rethrower()
        {
            try
            {
                Thrower();
            }
            catch (InvalidOperationException ex)
            {
                ExceptionDispatchInfo.Capture(ex).Throw();
            }
        }
    }
}
