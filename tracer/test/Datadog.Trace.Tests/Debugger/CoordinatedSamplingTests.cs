// <copyright file="CoordinatedSamplingTests.cs" company="Datadog">
// Unless explicitly stated otherwise all files in this repository are licensed under the Apache 2 License.
// This product includes software developed at Datadog (https://www.datadoghq.com/). Copyright 2017 Datadog, Inc.
// </copyright>

using System;
using System.Linq;
using System.Reflection;
using System.Threading;
using System.Threading.Tasks;
using Datadog.Trace.Debugger;
using Datadog.Trace.Debugger.Configurations.Models;
using Datadog.Trace.Debugger.ExceptionAutoInstrumentation;
using Datadog.Trace.Debugger.Expressions;
using Datadog.Trace.Debugger.Instrumentation.Collections;
using Datadog.Trace.Debugger.RateLimiting;
using Datadog.Trace.Debugger.Snapshots;
using Datadog.Trace.Logging;
using Datadog.Trace.TestHelpers;
using Datadog.Trace.TestHelpers.TestTracer;
using FluentAssertions;
using Newtonsoft.Json.Linq;
using Xunit;
using Stopwatch = System.Diagnostics.Stopwatch;

namespace Datadog.Trace.Tests.Debugger;

[Collection(nameof(TracerInstanceTestCollection))]
[TracerRestorer]
public class CoordinatedSamplingTests
{
    private const int TestMaxEvaluationTimeInMilliseconds = 30_000;
    private const string TrueConditionJson = @"{ ""eq"": [1, 1] }";
    private const string FalseConditionJson = @"{ ""eq"": [1, 0] }";
    private const string NonNumericMetricJson = @"{ ""ref"": ""argument"" }";

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task SnapshotAndCaptureExpressionProbesShareFirstDecisionAndCapEachProbe(bool firstDecision)
    {
        await using var tracer = TracerHelper.CreateWithFakeAgent();
        Tracer.UnsafeSetTracerInstance(tracer);
        using var scope = (Scope)tracer.StartActive("root");

        var firstSampler = new CountingSampler(firstDecision);
        var secondSampler = new CountingSampler(!firstDecision);
        var thirdSampler = new CountingSampler(!firstDecision);
        var firstGlobalLimiter = new GlobalRateLimiterMock(true);
        var secondGlobalLimiter = new GlobalRateLimiterMock(!firstDecision);
        var thirdGlobalLimiter = new GlobalRateLimiterMock(!firstDecision);
        var first = CreateProcessor(CreateLogProbe("probe-1", captureSnapshot: true), firstGlobalLimiter);
        var second = CreateProcessor(CreateLogProbe("probe-2", captureSnapshot: true), secondGlobalLimiter);
        var third = CreateProcessor(CreateCaptureExpressionProbe("probe-3"), thirdGlobalLimiter);

        Assert.Equal(firstDecision, TryBeginAndDispose(first, firstSampler));
        using (tracer.StartActive("child"))
        {
            Assert.Equal(firstDecision, TryBeginAndDispose(second, secondSampler));
        }

        using (tracer.StartActive("sibling"))
        {
            Assert.Equal(firstDecision, TryBeginAndDispose(third, thirdSampler));
        }

        Assert.False(TryBeginAndDispose(first, firstSampler));

        Assert.Equal(1, firstSampler.SampleCalls);
        Assert.Equal(0, secondSampler.SampleCalls);
        Assert.Equal(0, thirdSampler.SampleCalls);
        firstGlobalLimiter.ShouldSampleCallCount.Should().Be(firstDecision ? 1 : 0);
        Assert.Equal(0, secondGlobalLimiter.ShouldSampleCallCount);
        Assert.Equal(0, thirdGlobalLimiter.ShouldSampleCallCount);

        // The repeated hit of the first probe is dropped, so it isn't counted either.
        firstGlobalLimiter.CountSnapshotCallCount.Should().Be(0);
        secondGlobalLimiter.CountSnapshotCallCount.Should().Be(firstDecision ? 1 : 0);
        thirdGlobalLimiter.CountSnapshotCallCount.Should().Be(firstDecision ? 1 : 0);
    }

    [Fact]
    public async Task CaptureExpressionWithoutValuesKeepsProbeSlot()
    {
        await using var tracer = TracerHelper.CreateWithFakeAgent();
        Tracer.UnsafeSetTracerInstance(tracer);

        var sampler = new CountingSampler(true);
        var globalLimiter = new GlobalRateLimiterMock(true);
        var processor = CreateProcessor(CreateUndefinedCaptureExpressionProbe("probe"), globalLimiter);

        using (tracer.StartActive("first-root"))
        {
            Assert.False(EvaluateConditionalAtEntry(processor, sampler));
            Assert.False(TryBeginAndDispose(processor, sampler));

            // Updating a probe mid-trace is not supported: the new version doesn't emit until the next trace.
            processor.UpdateProbeProcessor(CreateCaptureExpressionProbe("probe"), TestMaxEvaluationTimeInMilliseconds);
            Assert.False(TryBeginAndDispose(processor, sampler));
        }

        using (tracer.StartActive("second-root"))
        {
            Assert.True(EvaluateConditionalAtEntry(processor, sampler));
        }

        Assert.Equal(2, sampler.SampleCalls);
        Assert.Equal(2, globalLimiter.ShouldSampleCallCount);
    }

    [Theory]
    [InlineData(true, 1, 3)]
    [InlineData(false, 0, 4)]
    public async Task CoordinatedDropRecordsTheRefusingLimitThenTheProbeLimit(bool probeAdmits, int expectedGlobalSkips, int expectedProbeSkips)
    {
        await using var tracer = TracerHelper.CreateWithFakeAgent();
        Tracer.UnsafeSetTracerInstance(tracer);
        using var metricsScope = DebuggerGuardrailMetricTestHelpers.OverrideMetrics(out var collector);
        using var scope = (Scope)tracer.StartActive("root");

        var firstSampler = new CountingSampler(probeAdmits);
        var secondSampler = new CountingSampler(true);
        var firstGlobalLimiter = new GlobalRateLimiterMock(false);
        var secondGlobalLimiter = new GlobalRateLimiterMock(true);
        var first = CreateProcessor(CreateLogProbe("snapshot-probe-1", captureSnapshot: true), firstGlobalLimiter);
        var second = CreateProcessor(CreateLogProbe("snapshot-probe-2", captureSnapshot: true), secondGlobalLimiter);
        var conditional = CreateProcessor(CreateConditionalLogProbe("conditional-probe", TrueConditionJson), secondGlobalLimiter);

        TryBeginAndDispose(first, firstSampler).Should().BeFalse();
        TryBeginAndDispose(second, secondSampler).Should().BeFalse();
        TryBeginAndDispose(first, firstSampler).Should().BeFalse();
        TryBeginAndDispose(conditional, secondSampler).Should().BeFalse();

        firstSampler.SampleCalls.Should().Be(1);
        secondSampler.SampleCalls.Should().Be(0);
        firstGlobalLimiter.ShouldSampleCallCount.Should().Be(probeAdmits ? 1 : 0);
        secondGlobalLimiter.ShouldSampleCallCount.Should().Be(0);
        collector.AssertCountsByReason("events.skipped", "event_type:snapshot", new() { ["reason:rateLimitGlobal"] = expectedGlobalSkips, ["reason:rateLimitProbe"] = expectedProbeSkips });
    }

    [Theory]
    [InlineData(false, false, false, true, 0, 0)]
    [InlineData(false, true, true, true, 2, 1)]
    [InlineData(true, true, true, false, 0, 1)]
    public async Task ConditionalSnapshotsCoordinateAfterFirstTrueCondition(bool firstCondition, bool secondCondition, bool thirdCondition, bool firstDecision, int expectedSnapshots, int expectedSampleCalls)
    {
        await using var tracer = TracerHelper.CreateWithFakeAgent();
        Tracer.UnsafeSetTracerInstance(tracer);
        using var scope = (Scope)tracer.StartActive("root");

        var sampler = new CountingSampler(firstDecision);
        var globalLimiter = new GlobalRateLimiterMock(true);
        var conditions = new[] { firstCondition, secondCondition, thirdCondition };
        var snapshots = 0;

        for (var i = 0; i < conditions.Length; i++)
        {
            var probeId = $"probe-{i}";
            var probe = CreateConditionalLogProbe(probeId, conditions[i] ? TrueConditionJson : FalseConditionJson);
            var processor = CreateProcessor(probe, globalLimiter);
            if (EvaluateConditionalAtEntry(processor, sampler))
            {
                snapshots++;
            }
        }

        Assert.Equal(expectedSnapshots, snapshots);
        Assert.Equal(expectedSampleCalls, sampler.SampleCalls);
        globalLimiter.ShouldSampleCallCount.Should().Be(firstDecision ? expectedSampleCalls : 0);
        globalLimiter.CountSnapshotCallCount.Should().Be(Math.Max(expectedSnapshots - 1, 0));
    }

    [Theory]
    [CombinatorialData]
    public async Task ProbeRateIsCheckedBeforeGlobalLimitSoABusyProbeDoesNotStarveOthers(bool inTrace)
    {
        const int globalRate = 100;
        const int busyHitsPerSecond = 10 * globalRate;
        const int quietHitsPerSecond = 10;
        const int seconds = 3;

        await using var tracer = TracerHelper.CreateWithFakeAgent();
        Tracer.UnsafeSetTracerInstance(tracer);

        long now = 0;
        using var globalLimiter = new DebuggerGlobalRateLimiter(
            rate => new ClockedBucket(BorrowingTokenBucket.Create(rate), () => now),
            new NullLogRateLimiter());
        globalLimiter.SetRate(globalRate);
        var busySampler = new QuotaSampler(1);
        var quietSampler = new QuotaSampler(1);
        var busy = CreateProcessor(CreateLogProbe("busy", captureSnapshot: true), globalLimiter);
        var quiet = CreateProcessor(CreateLogProbe("quiet", captureSnapshot: true), globalLimiter);

        var busySnapshots = 0;
        var quietSnapshots = 0;
        for (var second = 0; second < seconds; second++)
        {
            busySampler.StartSecond();
            quietSampler.StartSecond();
            for (var hit = 0; hit < busyHitsPerSecond; hit++)
            {
                now = (second * Stopwatch.Frequency) + (hit * Stopwatch.Frequency / busyHitsPerSecond);
                busySnapshots += Fire(busy, busySampler) ? 1 : 0;

                // The busy probe fires first at each instant, so it gets first pick of any token.
                if (hit % (busyHitsPerSecond / quietHitsPerSecond) == busyHitsPerSecond / quietHitsPerSecond / 2)
                {
                    quietSnapshots += Fire(quiet, quietSampler) ? 1 : 0;
                }
            }
        }

        // Checking the global limit first would let the busy probe's refused hits drain the bucket, leaving the quiet
        // probe a snapshot only while the first second's full bucket lasts.
        busySnapshots.Should().Be(seconds);
        quietSnapshots.Should().Be(seconds);

        bool Fire(ProbeProcessor processor, IAdaptiveSampler sampler)
        {
            if (!inTrace)
            {
                return TryBeginAndDispose(processor, sampler);
            }

            using (tracer.StartActive("request"))
            {
                return TryBeginAndDispose(processor, sampler);
            }
        }
    }

    [Fact]
    public async Task ProbeDoesNotBurstWhenTheGlobalLimitRecovers()
    {
        const int hitsPerWindow = 100;
        const int outageStart = 10;
        const int outageEnd = 20;
        const int runs = 20;

        await using var tracer = TracerHelper.CreateWithFakeAgent();
        Tracer.UnsafeSetTracerInstance(tracer);

        var firstWindowAfterOutage = 0;
        for (var run = 0; run < runs; run++)
        {
            long now = 0;
            using var globalLimiter = new DebuggerGlobalRateLimiter(
                rate => new ClockedBucket(BorrowingTokenBucket.Create(rate), () => now),
                new NullLogRateLimiter());
            using var sampler = new AdaptiveSampler(Timeout.InfiniteTimeSpan, samplesPerWindow: 1, averageLookback: 180, budgetLookback: 16, rollWindowCallback: null);
            var processor = CreateProcessor(CreateLogProbe("probe", captureSnapshot: true), globalLimiter);
            for (var window = 0; window <= outageEnd; window++)
            {
                // Outside the outage the global limit admits every hit, whichever limit is checked first.
                globalLimiter.SetRate(window is >= outageStart and < outageEnd ? 0 : hitsPerWindow);
                var snapshots = 0;
                for (var hit = 0; hit < hitsPerWindow; hit++)
                {
                    now = (window * Stopwatch.Frequency) + (hit * Stopwatch.Frequency / hitsPerWindow);
                    snapshots += TryBeginAndDispose(processor, sampler) ? 1 : 0;
                }

                firstWindowAfterOutage += window == outageEnd ? snapshots : 0;
                sampler.RollWindow();
            }
        }

        // The sampler is random, so this sums several runs. Had the outage not charged the probe, the sampler would make
        // up the missed samples in one burst.
        firstWindowAfterOutage.Should().BeLessThan(4 * runs);
    }

    [Fact]
    public async Task ConditionalProbeSkipsBeforeCaptureInDroppedTrace()
    {
        await using var tracer = TracerHelper.CreateWithFakeAgent();
        Tracer.UnsafeSetTracerInstance(tracer);
        using var metricsScope = DebuggerGuardrailMetricTestHelpers.OverrideMetrics(out var collector);
        using var scope = (Scope)tracer.StartActive("root");

        var globalLimiter = new GlobalRateLimiterMock(true);
        var deciding = CreateProcessor(CreateLogProbe("deciding", captureSnapshot: true), globalLimiter);
        TryBeginAndDispose(deciding, new CountingSampler(false)).Should().BeFalse();

        // The condition is false, but it is never evaluated, so the hit is still skipped and counted.
        var conditionalSampler = new CountingSampler(true);
        var conditional = CreateProcessor(CreateConditionalLogProbe("conditional", FalseConditionJson), globalLimiter);
        TryBeginAndDispose(conditional, conditionalSampler).Should().BeFalse();

        // A conditional template log isn't coordinated, so the trace's drop doesn't apply to it.
        var templateLog = CreateLogProbe("template-log", captureSnapshot: false);
        templateLog.When = new SnapshotSegment(dsl: string.Empty, json: TrueConditionJson, str: null);
        TryBeginAndDispose(CreateProcessor(templateLog, globalLimiter), conditionalSampler).Should().BeTrue();

        conditionalSampler.SampleCalls.Should().Be(0);
        collector.AssertCountsByReason("events.skipped", "event_type:snapshot", new() { ["reason:rateLimitProbe"] = 2 });
    }

    [Fact]
    public async Task ConditionalProbeSkipsBeforeCaptureOnceItCapturedInKeptTrace()
    {
        await using var tracer = TracerHelper.CreateWithFakeAgent();
        Tracer.UnsafeSetTracerInstance(tracer);
        using var metricsScope = DebuggerGuardrailMetricTestHelpers.OverrideMetrics(out var collector);
        using var scope = (Scope)tracer.StartActive("root");

        var sampler = new CountingSampler(true);
        var globalLimiter = new GlobalRateLimiterMock(true);
        var first = CreateProcessor(CreateConditionalLogProbe("first", TrueConditionJson), globalLimiter);
        var second = CreateProcessor(CreateConditionalLogProbe("second", TrueConditionJson), globalLimiter);

        EvaluateConditionalAtEntry(first, sampler).Should().BeTrue();
        TryBeginAndDispose(first, sampler).Should().BeFalse();
        EvaluateConditionalAtEntry(second, sampler).Should().BeTrue();

        sampler.SampleCalls.Should().Be(1);
        globalLimiter.CountSnapshotCallCount.Should().Be(1);
        collector.AssertCountsByReason("events.skipped", "event_type:snapshot", new() { ["reason:rateLimitProbe"] = 1 });
    }

    [Fact]
    public async Task FalseConditionLeavesTraceUndecided()
    {
        await using var tracer = TracerHelper.CreateWithFakeAgent();
        Tracer.UnsafeSetTracerInstance(tracer);
        using var scope = (Scope)tracer.StartActive("root");

        var sampler = new CountingSampler(true);
        var globalLimiter = new GlobalRateLimiterMock(true);
        var conditional = CreateProcessor(CreateConditionalLogProbe("conditional", FalseConditionJson), globalLimiter);

        EvaluateConditionalAtEntry(conditional, sampler).Should().BeFalse();
        scope.Span.Context.TraceContext.DebuggerSamplingCoordinator.Should().BeNull();

        TryBeginAndDispose(CreateProcessor(CreateLogProbe("deciding", captureSnapshot: true), globalLimiter), sampler).Should().BeTrue();
        sampler.SampleCalls.Should().Be(1);
    }

    [Fact]
    public async Task ExitConditionFollowsDropMadeDuringTheMethod()
    {
        await using var tracer = TracerHelper.CreateWithFakeAgent();
        Tracer.UnsafeSetTracerInstance(tracer);
        using var metricsScope = DebuggerGuardrailMetricTestHelpers.OverrideMetrics(out var collector);
        using var scope = (Scope)tracer.StartActive("root");

        var globalLimiter = new GlobalRateLimiterMock(true);
        var exitSampler = new CountingSampler(true);
        var exitProbe = CreateConditionalLogProbe("exit", TrueConditionJson);
        exitProbe.EvaluateAt = EvaluateAt.Exit;
        var processor = CreateProcessor(exitProbe, globalLimiter);
        var probeData = new ProbeData("unused", exitSampler, processor);

        // The trace is undecided at entry, so the probe begins. Another probe drops the trace before the exit.
        processor.TryBeginProcess(in probeData, out var creator).Should().BeTrue();
        using var snapshotCreator = (DebuggerSnapshotCreator)creator;
        TryBeginAndDispose(CreateProcessor(CreateLogProbe("deciding", captureSnapshot: true), globalLimiter), new CountingSampler(false)).Should().BeFalse();

        var exitStart = CreateExitCaptureInfo(MethodState.ExitStart);
        processor.Process(ref exitStart, snapshotCreator, in probeData).Should().BeTrue();
        var exitEnd = CreateExitCaptureInfo(MethodState.ExitEnd);
        processor.Process(ref exitEnd, snapshotCreator, in probeData).Should().BeFalse();

        exitSampler.SampleCalls.Should().Be(0);
        collector.AssertCountsByReason("events.skipped", "event_type:snapshot", new() { ["reason:rateLimitProbe"] = 2 });
    }

    [Fact]
    public void IsDropKnownReportsOnlyOutcomesAConditionCannotChange()
    {
        var kept = new DebuggerSamplingCoordinator();
        kept.IsDropKnown("first").Should().BeFalse();
        kept.TrySample("first", new DelegateProvider(() => true)).Should().Be(DebuggerSamplingDecision.Keep);

        kept.IsDropKnown("first").Should().BeTrue();
        kept.IsDropKnown("second").Should().BeFalse();

        // Checking doesn't claim the probe's slot.
        kept.TrySample("second", new DelegateProvider(() => throw new InvalidOperationException())).Should().Be(DebuggerSamplingDecision.Keep);

        var dropped = new DebuggerSamplingCoordinator();
        dropped.TrySample("first", new DelegateProvider(() => false)).Should().Be(DebuggerSamplingDecision.DropProbe);
        dropped.IsDropKnown("first").Should().BeTrue();
        dropped.IsDropKnown("second").Should().BeTrue();
    }

    [Fact]
    public async Task IsDropKnownDoesNotWaitForTheDecidingSample()
    {
        var coordinator = new DebuggerSamplingCoordinator();
        var entered = new ManualResetEventSlim();
        var release = new ManualResetEventSlim();
        var deciding = Task.Run(
            () => coordinator.TrySample(
                "first",
                new DelegateProvider(
                    () =>
                    {
                        entered.Set();
                        release.Wait();
                        return true;
                    })));

        try
        {
            entered.Wait(TimeSpan.FromSeconds(10)).Should().BeTrue();
            // Blocking is the failure here, and nothing signals it, so only a timed wait can catch it.
            var check = Task.Run(() => coordinator.IsDropKnown("second"));
            (await Task.WhenAny(check, Task.Delay(TimeSpan.FromSeconds(10)))).Should().BeSameAs(check);
            (await check).Should().BeFalse();
        }
        finally
        {
            release.Set();
        }

        (await deciding).Should().Be(DebuggerSamplingDecision.Keep);
    }

    [Fact]
    public async Task TemplateLogsSampleIndependently()
    {
        await using var tracer = TracerHelper.CreateWithFakeAgent();
        Tracer.UnsafeSetTracerInstance(tracer);
        using var scope = (Scope)tracer.StartActive("root");

        var firstSampler = new CountingSampler(true);
        var secondSampler = new CountingSampler(false);
        var globalLimiter = new GlobalRateLimiterMock(false);
        var first = CreateProcessor(CreateLogProbe("probe-1", captureSnapshot: false), globalLimiter);
        var second = CreateProcessor(CreateLogProbe("probe-2", captureSnapshot: false), globalLimiter);

        Assert.True(TryBeginAndDispose(first, firstSampler));
        Assert.False(TryBeginAndDispose(second, secondSampler));
        Assert.Equal(1, firstSampler.SampleCalls);
        Assert.Equal(1, secondSampler.SampleCalls);
        Assert.Equal(0, globalLimiter.ShouldSampleCallCount);
        globalLimiter.CountSnapshotCallCount.Should().Be(0);
    }

    [Fact]
    public async Task CoordinatedDecisionIsLocalToEachTrace()
    {
        await using var tracer = TracerHelper.CreateWithFakeAgent();
        Tracer.UnsafeSetTracerInstance(tracer);

        var sampler = new CountingSampler(true);
        var globalLimiter = new GlobalRateLimiterMock(true);
        var processor = CreateProcessor(CreateLogProbe("probe-1", captureSnapshot: true), globalLimiter);

        Assert.True(TryBeginAndDispose(processor, sampler));
        Assert.True(TryBeginAndDispose(processor, sampler));
        Assert.Equal(2, sampler.SampleCalls);
        Assert.Equal(2, globalLimiter.ShouldSampleCallCount);

        using (tracer.StartActive("first-root"))
        {
            Assert.True(TryBeginAndDispose(processor, sampler));
            Assert.False(TryBeginAndDispose(processor, sampler));
        }

        using (tracer.StartActive("second-root"))
        {
            Assert.True(TryBeginAndDispose(processor, sampler));
        }

        Assert.Equal(4, sampler.SampleCalls);
        Assert.Equal(4, globalLimiter.ShouldSampleCallCount);
        globalLimiter.CountSnapshotCallCount.Should().Be(0);
    }

    [Fact]
    public async Task EachEntryPointIsItsOwnParentAndSharedChildFollowsEveryParent()
    {
        await using var tracer = TracerHelper.CreateWithFakeAgent();
        Tracer.UnsafeSetTracerInstance(tracer);

        var globalLimiter = new GlobalRateLimiterMock(true);
        var childSampler = new CountingSampler(false);
        var child = CreateProcessor(CreateLogProbe("probe-b", captureSnapshot: true), globalLimiter);
        CountingSampler[] parentSamplers = [new(true), new(true), new(true)];
        string[] parentIds = ["probe-a", "probe-c", "probe-d"];
        var parents = parentIds
                     .Select(id => CreateProcessor(CreateLogProbe(id, captureSnapshot: true), globalLimiter))
                     .ToArray();

        var snapshots = 0;
        for (var i = 0; i < parents.Length; i++)
        {
            // Entry point i calls B, in its own trace.
            using (tracer.StartActive($"entry-{i}"))
            {
                snapshots += TryBeginAndDispose(parents[i], parentSamplers[i]) ? 1 : 0;
                snapshots += TryBeginAndDispose(child, childSampler) ? 1 : 0;
            }
        }

        // One snapshot per parent plus one from B in each trace, and all of them count toward the global limit.
        snapshots.Should().Be(6);
        parentSamplers.Select(static sampler => sampler.SampleCalls).Should().AllBeEquivalentTo(1);
        childSampler.SampleCalls.Should().Be(0);
        globalLimiter.ShouldSampleCallCount.Should().Be(3);
        globalLimiter.CountSnapshotCallCount.Should().Be(3);
    }

    [Fact]
    public async Task LaterSnapshotsCountTowardGlobalLimitWithoutBeingRefused()
    {
        await using var tracer = TracerHelper.CreateWithFakeAgent();
        Tracer.UnsafeSetTracerInstance(tracer);
        using var metricsScope = DebuggerGuardrailMetricTestHelpers.OverrideMetrics(out var collector);

        long now = 0;
        using var globalLimiter = new DebuggerGlobalRateLimiter(
            rate => new ClockedBucket(BorrowingTokenBucket.Create(rate), () => now),
            new NullLogRateLimiter());
        globalLimiter.SetRate(2);
        var sampler = new CountingSampler(true);
        var parent = CreateProcessor(CreateLogProbe("parent", captureSnapshot: true), globalLimiter);
        string[] childIds = ["child-1", "child-2"];
        var children = childIds
                      .Select(id => CreateProcessor(CreateLogProbe(id, captureSnapshot: true), globalLimiter))
                      .ToArray();

        long[] traceStarts = [0, Stopwatch.Frequency * 3 / 4, 2 * Stopwatch.Frequency];
        var snapshotsPerTrace = new int[traceStarts.Length];
        for (var i = 0; i < traceStarts.Length; i++)
        {
            now = traceStarts[i];
            using (tracer.StartActive($"request-{i}"))
            {
                snapshotsPerTrace[i] += TryBeginAndDispose(parent, sampler) ? 1 : 0;
                foreach (var child in children)
                {
                    snapshotsPerTrace[i] += TryBeginAndDispose(child, sampler) ? 1 : 0;
                }
            }
        }

        // The first trace's children overdraw the bucket without being refused, so the debt refuses the second trace
        // even after a token's refill. Once the debt is paid back, the third trace is admitted and completes too.
        snapshotsPerTrace.Should().Equal(3, 0, 3);

        // The parent's own rate is checked first, so it samples in the refused trace too.
        sampler.SampleCalls.Should().Be(3);

        // Only the refused trace records skips: a global skip for its parent, then probe skips for the children.
        collector.AssertCountsByReason("events.skipped", "event_type:snapshot", new() { ["reason:rateLimitGlobal"] = 1, ["reason:rateLimitProbe"] = 2 });
    }

    [Fact]
    public async Task GlobalLimitHoldsOverTimeWhenLaterSnapshotsWouldExceedIt()
    {
        const int globalRate = 10;
        const int entryPoints = 5;
        const int entryPointRate = 2;
        const int requestsPerSecond = 100;
        const int laterProbes = 3;
        const int seconds = 60;

        await using var tracer = TracerHelper.CreateWithFakeAgent();
        Tracer.UnsafeSetTracerInstance(tracer);

        long now = 0;
        using var globalLimiter = new DebuggerGlobalRateLimiter(
            rate => new ClockedBucket(BorrowingTokenBucket.Create(rate), () => now),
            new NullLogRateLimiter());
        globalLimiter.SetRate(globalRate);

        var entrySamplers = Enumerable.Range(0, entryPoints).Select(static _ => new QuotaSampler(entryPointRate)).ToArray();
        var entryProbes = Enumerable.Range(0, entryPoints)
                                    .Select(i => CreateProcessor(CreateLogProbe($"entry-{i}", captureSnapshot: true), globalLimiter))
                                    .ToArray();
        var laterSampler = new CountingSampler(false);
        var later = Enumerable.Range(0, laterProbes)
                              .Select(i => CreateProcessor(CreateLogProbe($"later-{i}", captureSnapshot: true), globalLimiter))
                              .ToArray();

        // A seeded order, so token refills don't line up with one entry point.
        var random = new Random(42);
        var total = 0;
        for (var second = 0; second < seconds; second++)
        {
            foreach (var entrySampler in entrySamplers)
            {
                entrySampler.StartSecond();
            }

            for (var request = 0; request < requestsPerSecond; request++)
            {
                now = (second * Stopwatch.Frequency) + (request * Stopwatch.Frequency / requestsPerSecond);
                var entryPoint = random.Next(entryPoints);
                using (tracer.StartActive("request"))
                {
                    var snapshots = TryBeginAndDispose(entryProbes[entryPoint], entrySamplers[entryPoint]) ? 1 : 0;
                    foreach (var probe in later)
                    {
                        snapshots += TryBeginAndDispose(probe, laterSampler) ? 1 : 0;
                    }

                    snapshots.Should().BeOneOf(0, 1 + laterProbes);
                    total += snapshots;
                }
            }
        }

        // A full bucket, then the rate, and the later snapshots of the last admitted trace.
        total.Should().BeInRange(globalRate * seconds * 95 / 100, globalRate + (globalRate * seconds) + laterProbes);
        laterSampler.SampleCalls.Should().Be(0);
    }

    [Theory]
    [InlineData(false, true, true, 8, 0, 0)]
    [InlineData(true, true, true, 1, 0, 7)]
    [InlineData(false, false, true, 0, 0, 8)]
    [InlineData(false, true, false, 0, 1, 7)]
    public async Task ConcurrentFirstHitsShareTraceDecisionAndCapEachProbe(bool sameProbeId, bool samplerResult, bool globalResult, int expectedEmissions, int expectedGlobalSkips, int expectedProbeSkips)
    {
        await using var tracer = TracerHelper.CreateWithFakeAgent();
        Tracer.UnsafeSetTracerInstance(tracer);
        using var metricsScope = DebuggerGuardrailMetricTestHelpers.OverrideMetrics(out var collector);
        using var scope = (Scope)tracer.StartActive("root");

        const int probeCount = 8;
        var enteredSample = new ManualResetEventSlim();
        var releaseSample = new ManualResetEventSlim();
        var sampler = new BlockingSampler(samplerResult, enteredSample, releaseSample);
        var globalLimiter = new GlobalRateLimiterMock(globalResult);
        var start = new Barrier(probeCount + 1);
        var results = new bool[probeCount];
        var threads = new Thread[probeCount];

        for (var i = 0; i < probeCount; i++)
        {
            var index = i;
            var probeId = sameProbeId ? "probe" : $"probe-{index}";
            var processor = CreateProcessor(CreateLogProbe(probeId, captureSnapshot: true), globalLimiter);
            threads[i] = new Thread(
                () =>
                {
                    start.SignalAndWait();
                    results[index] = TryBeginAndDispose(processor, sampler);
                })
            {
                IsBackground = true
            };
            threads[i].Start();
        }

        start.SignalAndWait(TimeSpan.FromSeconds(10)).Should().BeTrue();
        enteredSample.Wait(TimeSpan.FromSeconds(10)).Should().BeTrue();
        SpinWait.SpinUntil(
                    () => threads.All(static thread => (thread.ThreadState & ThreadState.WaitSleepJoin) != 0),
                    TimeSpan.FromSeconds(10))
                .Should()
                .BeTrue("every first hit should wait for the in-flight Sample()");

        releaseSample.Set();
        foreach (var thread in threads)
        {
            thread.Join(TimeSpan.FromSeconds(10)).Should().BeTrue();
        }

        results.Count(static result => result).Should().Be(expectedEmissions);
        sampler.SampleCalls.Should().Be(1);
        globalLimiter.ShouldSampleCallCount.Should().Be(samplerResult ? 1 : 0);
        globalLimiter.CountSnapshotCallCount.Should().Be(Math.Max(expectedEmissions - 1, 0));

        // Only the deciding hit can report the global limit; every other skipped hit reports the probe limit.
        collector.AssertCountsByReason("events.skipped", "event_type:snapshot", new() { ["reason:rateLimitGlobal"] = expectedGlobalSkips, ["reason:rateLimitProbe"] = expectedProbeSkips });
    }

    [Fact]
    public void NestedSampleOnDecidingThreadIsDroppedWithoutConsultingSampler()
    {
        var coordinator = new DebuggerSamplingCoordinator();
        var calls = 0;
        var counted = 0;

        bool Sample()
        {
            Interlocked.Increment(ref calls);
            coordinator.TrySample("nested", new DelegateProvider(Sample, Count)).Should().Be(DebuggerSamplingDecision.DropProbe);
            return true;
        }

        void Count() => counted++;

        coordinator.TrySample("outer", new DelegateProvider(Sample, Count)).Should().Be(DebuggerSamplingDecision.Keep);
        calls.Should().Be(1);

        // Neither the first probe nor the dropped nested hit is a later snapshot.
        counted.Should().Be(0);
        coordinator.TrySample("nested", new DelegateProvider(Sample, Count)).Should().Be(DebuggerSamplingDecision.Keep);
        calls.Should().Be(1);
        counted.Should().Be(1);
    }

    [Fact]
    public void ThrownSampleLeavesTraceUndecidedSoALaterCallerCanRetry()
    {
        var coordinator = new DebuggerSamplingCoordinator();
        var calls = 0;

        bool Sample()
        {
            var call = Interlocked.Increment(ref calls);
            if (call == 1)
            {
                throw new InvalidOperationException("first-hit sample failed");
            }

            return true;
        }

        var provider = new DelegateProvider(Sample);
        Assert.Throws<InvalidOperationException>(() => coordinator.TrySample("first", provider));
        Assert.Equal(1, calls);
        Assert.Equal(DebuggerSamplingDecision.Keep, coordinator.TrySample("retry", provider));
        Assert.Equal(2, calls);
    }

    [Fact]
    public void WaitingCallerRetriesAfterFirstSamplerThrows()
    {
        var coordinator = new DebuggerSamplingCoordinator();
        var enteredFirstSample = new ManualResetEventSlim();
        var releaseFirstSample = new ManualResetEventSlim();
        Exception firstException = null;
        var secondSampleCalls = 0;
        var secondResult = DebuggerSamplingDecision.DropProbe;

        var first = new Thread(
            () =>
            {
                try
                {
                    coordinator.TrySample(
                        "first",
                        new DelegateProvider(
                            () =>
                            {
                                enteredFirstSample.Set();
                                releaseFirstSample.Wait();
                                throw new InvalidOperationException("first-hit sample failed");
                            }));
                }
                catch (Exception exception)
                {
                    firstException = exception;
                }
            })
        {
            IsBackground = true
        };
        var second = new Thread(
            () =>
            {
                secondResult = coordinator.TrySample(
                    "second",
                    new DelegateProvider(
                        () =>
                        {
                            Interlocked.Increment(ref secondSampleCalls);
                            return true;
                        }));
            })
        {
            IsBackground = true
        };

        first.Start();
        try
        {
            Assert.True(enteredFirstSample.Wait(TimeSpan.FromSeconds(10)));
            second.Start();
            Assert.True(
                SpinWait.SpinUntil(
                    () => (second.ThreadState & ThreadState.WaitSleepJoin) != 0,
                    TimeSpan.FromSeconds(10)),
                "Expected the second caller to wait for the in-flight Sample()");
        }
        finally
        {
            releaseFirstSample.Set();
        }

        Assert.True(first.Join(TimeSpan.FromSeconds(10)));
        Assert.True(second.Join(TimeSpan.FromSeconds(10)));
        Assert.IsType<InvalidOperationException>(firstException);
        Assert.Equal(DebuggerSamplingDecision.Keep, secondResult);
        Assert.Equal(1, secondSampleCalls);
        var unexpectedProvider = new DelegateProvider(() => throw new InvalidOperationException());
        Assert.Equal(DebuggerSamplingDecision.DropProbe, coordinator.TrySample("second", unexpectedProvider));
        Assert.Equal(DebuggerSamplingDecision.Keep, coordinator.TrySample("first", unexpectedProvider));
    }

    [Fact]
    public async Task FirstHitSamplingDoesNotBlockSpanClose()
    {
        await using var tracer = TracerHelper.CreateWithFakeAgent();
        Tracer.UnsafeSetTracerInstance(tracer);
        using (tracer.StartActive("root"))
        {
            var child = (Scope)tracer.StartActive("child");
            var entered = new ManualResetEventSlim();
            var release = new ManualResetEventSlim();
            var sampler = new BlockingSampler(result: true, entered, release);
            var processor = CreateProcessor(CreateLogProbe("probe-1", captureSnapshot: true), new GlobalRateLimiterMock(true));
            var emitted = false;
            var sampling = new Thread(() => emitted = TryBeginAndDispose(processor, sampler))
            {
                IsBackground = true
            };

            sampling.Start();
            try
            {
                Assert.True(entered.Wait(TimeSpan.FromSeconds(10)));
                var closing = Task.Run(() => child.Span.Finish());
                var completed = await Task.WhenAny(closing, Task.Delay(TimeSpan.FromSeconds(10)));
                Assert.True(completed == closing, "CloseSpan waited on debugger first-hit sampling");
                await closing;
            }
            finally
            {
                release.Set();
            }

            Assert.True(sampling.Join(TimeSpan.FromSeconds(10)));
            Assert.True(emitted);
            Assert.Equal(1, sampler.SampleCalls);
        }
    }

    [Fact]
    public async Task SnapshotsUseSpanContextCapturedAtBegin()
    {
        await using var tracer = TracerHelper.CreateWithFakeAgent();
        Tracer.UnsafeSetTracerInstance(tracer);

        DebuggerSnapshotCreator snapshotCreator;
        string expectedTraceId;
        string expectedSpanId;
        using (tracer.StartActive("first-root"))
        {
            using (var childScope = (Scope)tracer.StartActive("child"))
            {
                var processor = CreateProcessor(CreateLogProbe("probe-1", captureSnapshot: true), new GlobalRateLimiterMock(true));
                var probeData = new ProbeData("probe-1", new CountingSampler(true), processor);
                Assert.True(processor.TryBeginProcess(in probeData, out var creator));
                snapshotCreator = (DebuggerSnapshotCreator)creator;
                expectedTraceId = childScope.Span.TraceId128.Lower.ToString();
                expectedSpanId = childScope.Span.SpanId.ToString();
            }
        }

        JObject snapshot;
        using (var secondRootScope = (Scope)tracer.StartActive("second-root"))
        {
            Assert.NotEqual(expectedTraceId, secondRootScope.Span.TraceId128.Lower.ToString());
            snapshot = FinalizeSnapshot(snapshotCreator);
        }

        Assert.Equal(expectedTraceId, snapshot["dd.trace_id"]?.Value<string>());
        Assert.Equal(expectedSpanId, snapshot["dd.span_id"]?.Value<string>());

        ExceptionReplaySnapshotCreator exceptionReplayCreator;
        using (var scope = (Scope)tracer.StartActive("exception-replay"))
        {
            exceptionReplayCreator = new ExceptionReplaySnapshotCreator(
                isFullSnapshot: true,
                ProbeLocation.Method,
                hasCondition: false,
                tags: [],
                CreateCaptureLimitInfo(),
                processTagsProvider: static () => null,
                serviceNameProvider: static () => "test-service");
            expectedTraceId = scope.Span.TraceId128.Lower.ToString();
            expectedSpanId = scope.Span.SpanId.ToString();
        }

        snapshot = FinalizeSnapshot(exceptionReplayCreator);
        Assert.Equal(expectedTraceId, snapshot["dd.trace_id"]?.Value<string>());
        Assert.Equal(expectedSpanId, snapshot["dd.span_id"]?.Value<string>());
    }

    [Theory]
    [InlineData((int)ProbeType.Metric)]
    [InlineData((int)ProbeType.SpanDecoration)]
    public async Task NonPayloadProbesDoNotCaptureSpanContextAtBegin(int probeTypeValue)
    {
        await using var tracer = TracerHelper.CreateWithFakeAgent();
        Tracer.UnsafeSetTracerInstance(tracer);
        using var scope = (Scope)tracer.StartActive("root");

        var probe = CreateNonPayloadProbe((ProbeType)probeTypeValue);
        var processor = CreateProcessor(probe, new GlobalRateLimiterMock(true));
        var probeData = new ProbeData(probe.Id, new CountingSampler(true), processor);
        Assert.True(processor.TryBeginProcess(in probeData, out var creator));
        using var snapshotCreator = (DebuggerSnapshotCreator)creator;

        Assert.Null(snapshotCreator.TraceContext);
    }

    [Fact]
    public async Task MetricErrorSnapshotCapturesSpanContextAtEvaluation()
    {
        await using var tracer = TracerHelper.CreateWithFakeAgent();
        Tracer.UnsafeSetTracerInstance(tracer);
        using var scope = (Scope)tracer.StartActive("root");

        var probe = CreateMetricErrorProbe();
        var processor = CreateProcessor(probe, new GlobalRateLimiterMock(true));
        var probeData = new ProbeData(probe.Id, new CountingSampler(true), processor);
        Assert.True(processor.TryBeginProcess(in probeData, out var creator));
        var snapshotCreator = (DebuggerSnapshotCreator)creator;

        Assert.Null(snapshotCreator.TraceContext);
        var captureInfo = CreateAsyncEvaluateCaptureInfo("qwerty");
        Assert.True(processor.Process(ref captureInfo, snapshotCreator, in probeData));
        Assert.Same(scope.Span.Context.TraceContext, snapshotCreator.TraceContext);
    }

    private static ProbeProcessor CreateProcessor(ProbeDefinition probe, IDebuggerGlobalRateLimiter globalRateLimiter)
        => new(probe, TestMaxEvaluationTimeInMilliseconds, globalRateLimiter);

    private static LogProbe CreateLogProbe(string probeId, bool captureSnapshot)
        => new()
        {
            Id = probeId,
            CaptureSnapshot = captureSnapshot,
            EvaluateAt = EvaluateAt.Entry,
            Where = new Where
            {
                TypeName = typeof(CoordinatedSamplingTests).FullName!,
                MethodName = nameof(DummyMethod)
            },
            Tags = [],
        };

    private static LogProbe CreateConditionalLogProbe(string probeId, string conditionJson)
    {
        var probe = CreateLogProbe(probeId, captureSnapshot: true);
        probe.When = new SnapshotSegment(dsl: string.Empty, json: conditionJson, str: null);
        return probe;
    }

    private static LogProbe CreateCaptureExpressionProbe(string probeId)
    {
        var probe = CreateLogProbe(probeId, captureSnapshot: false);
        probe.CaptureExpressions =
        [
            new CaptureExpression
            {
                Name = "value",
                Expr = new SnapshotSegment(string.Empty, @"{ ""ref"": ""argument"" }", null)
            }
        ];
        return probe;
    }

    private static LogProbe CreateUndefinedCaptureExpressionProbe(string probeId)
    {
        var probe = CreateLogProbe(probeId, captureSnapshot: false);
        probe.CaptureExpressions = [new CaptureExpression { Name = "missingValue" }];
        return probe;
    }

    private static ProbeDefinition CreateNonPayloadProbe(ProbeType probeType)
    {
        var where = new Where
        {
            TypeName = typeof(CoordinatedSamplingTests).FullName!,
            MethodName = nameof(DummyMethod)
        };

        return probeType switch
        {
            ProbeType.Metric => new MetricProbe
            {
                Id = "metric-probe",
                Kind = MetricKind.COUNT,
                MetricName = "metric",
                EvaluateAt = EvaluateAt.Entry,
                Where = where,
                Tags = [],
            },
            ProbeType.SpanDecoration => new SpanDecorationProbe
            {
                Id = "span-decoration-probe",
                TargetSpan = TargetSpan.Active,
                Decorations = [],
                EvaluateAt = EvaluateAt.Entry,
                Where = where,
                Tags = [],
            },
            _ => throw new ArgumentOutOfRangeException(nameof(probeType), probeType, null)
        };
    }

    private static MetricProbe CreateMetricErrorProbe()
    {
        return new MetricProbe
        {
            Id = "metric-error-probe",
            Kind = MetricKind.COUNT,
            MetricName = "metric",
            Value = new SnapshotSegment(string.Empty, NonNumericMetricJson, null),
            EvaluateAt = EvaluateAt.Entry,
            Where = new Where
            {
                TypeName = typeof(CoordinatedSamplingTests).FullName!,
                MethodName = nameof(DummyMethod)
            },
            Tags = [],
        };
    }

    private static bool TryBeginAndDispose(ProbeProcessor processor, IAdaptiveSampler sampler)
    {
        var probeData = new ProbeData("unused", sampler, processor);
        var result = processor.TryBeginProcess(in probeData, out var snapshotCreator);
        (snapshotCreator as IDisposable)?.Dispose();
        return result;
    }

    private static bool EvaluateConditionalAtEntry(ProbeProcessor processor, IAdaptiveSampler sampler)
    {
        var probeData = new ProbeData("unused", sampler, processor);
        if (!processor.TryBeginProcess(in probeData, out var creator))
        {
            return false;
        }

        using var snapshotCreator = (DebuggerSnapshotCreator)creator;
        var captureInfo = CreateAsyncEvaluateCaptureInfo(new object());

        return processor.Process(ref captureInfo, snapshotCreator, in probeData);
    }

    private static CaptureInfo<T> CreateAsyncEvaluateCaptureInfo<T>(T value)
    {
        return new CaptureInfo<T>(
            methodMetadataIndex: 0,
            methodState: MethodState.EntryAsync,
            value: value,
            method: typeof(CoordinatedSamplingTests).GetMethod(nameof(DummyMethod), BindingFlags.Static | BindingFlags.NonPublic)!,
            invocationTargetType: typeof(object),
            memberKind: ScopeMemberKind.Argument,
            type: value?.GetType() ?? typeof(T),
            name: "argument",
            localsCount: 0,
            argumentsCount: 0,
            asyncCaptureInfo: new AsyncCaptureInfo(
                moveNextInvocationTarget: new object(),
                kickoffInvocationTarget: new object(),
                kickoffInvocationTargetType: typeof(CoordinatedSamplingTests),
                hoistedArgs: [],
                hoistedLocals: []));
    }

    private static CaptureInfo<object> CreateExitCaptureInfo(MethodState methodState)
    {
        var isStart = methodState == MethodState.ExitStart;
        return new CaptureInfo<object>(
            methodMetadataIndex: 0,
            methodState: methodState,
            value: isStart ? "result" : new object(),
            method: typeof(CoordinatedSamplingTests).GetMethod(nameof(DummyMethod), BindingFlags.Static | BindingFlags.NonPublic)!,
            type: isStart ? typeof(string) : typeof(object),
            invocationTargetType: typeof(CoordinatedSamplingTests),
            memberKind: isStart ? ScopeMemberKind.Return : ScopeMemberKind.This,
            name: isStart ? "@return" : null,
            localsCount: 0,
            argumentsCount: 0);
    }

    private static JObject FinalizeSnapshot(DebuggerSnapshotCreator snapshotCreator)
    {
        var method = typeof(CoordinatedSamplingTests).GetMethod(nameof(DummyMethod), BindingFlags.Static | BindingFlags.NonPublic)!;
        var captureInfo = new CaptureInfo<object>(
            methodMetadataIndex: 0,
            methodState: MethodState.ExitEnd,
            value: new object(),
            method: method,
            type: typeof(object),
            invocationTargetType: typeof(CoordinatedSamplingTests),
            memberKind: ScopeMemberKind.This);

        return JObject.Parse(snapshotCreator.FinalizeMethodSnapshot("probe-id", 1, ref captureInfo));
    }

    private static CaptureLimitInfo CreateCaptureLimitInfo()
        => new(
            MaxReferenceDepth: DebuggerSettings.DefaultMaxDepthToSerialize,
            MaxCollectionSize: DebuggerSettings.DefaultMaxNumberOfItemsInCollectionToCopy,
            MaxLength: DebuggerSettings.DefaultMaxStringLength,
            MaxFieldCount: DebuggerSettings.DefaultMaxNumberOfFieldsToCopy);

    private static void DummyMethod()
    {
    }

    private readonly struct DelegateProvider(Func<bool> sample, Action countLaterSnapshot = null) : IDebuggerSamplingDecisionProvider
    {
        public DebuggerSamplingDecision Sample()
            => sample() ? DebuggerSamplingDecision.Keep : DebuggerSamplingDecision.DropProbe;

        public void CountLaterSnapshot() => countLaterSnapshot?.Invoke();
    }

    private sealed class BlockingSampler(bool result, ManualResetEventSlim entered, ManualResetEventSlim release) : IAdaptiveSampler
    {
        private int _sampleCalls;

        public int SampleCalls => Volatile.Read(ref _sampleCalls);

        public bool Sample()
        {
            Interlocked.Increment(ref _sampleCalls);
            entered.Set();
            release.Wait();
            return result;
        }

        public bool Keep() => Sample();

        public bool Drop() => !Sample();

        public double NextDouble() => 0;

        public void Dispose()
        {
        }
    }

    private sealed class CountingSampler(bool result) : IAdaptiveSampler
    {
        private int _sampleCalls;

        public int SampleCalls => Volatile.Read(ref _sampleCalls);

        public bool Sample()
        {
            Interlocked.Increment(ref _sampleCalls);
            return result;
        }

        public bool Keep() => Sample();

        public bool Drop() => !Sample();

        public double NextDouble() => 0;

        public void Dispose()
        {
        }
    }

    private sealed class ClockedBucket(BorrowingTokenBucket bucket, Func<long> clock) : IAdaptiveSampler
    {
        public bool Sample() => bucket.TryTake(clock());

        public bool Keep()
        {
            bucket.Take(clock());
            return true;
        }

        public bool Drop() => false;

        public double NextDouble() => 0;

        public void Dispose()
        {
        }
    }

    // Admits up to perSecond samples between calls to StartSecond.
    private sealed class QuotaSampler(int perSecond) : IAdaptiveSampler
    {
        private int _sampled;

        public void StartSecond() => _sampled = 0;

        public bool Sample()
        {
            if (_sampled == perSecond)
            {
                return false;
            }

            _sampled++;
            return true;
        }

        public bool Keep() => Sample();

        public bool Drop() => false;

        public double NextDouble() => 0;

        public void Dispose()
        {
        }
    }

    private sealed class GlobalRateLimiterMock(bool result) : IDebuggerGlobalRateLimiter
    {
        private int _shouldSampleCallCount;
        private int _countSnapshotCallCount;

        public int ShouldSampleCallCount => Volatile.Read(ref _shouldSampleCallCount);

        public int CountSnapshotCallCount => Volatile.Read(ref _countSnapshotCallCount);

        public bool ShouldSampleSnapshot(string probeId)
        {
            Interlocked.Increment(ref _shouldSampleCallCount);
            return result;
        }

        public void CountSnapshot() => Interlocked.Increment(ref _countSnapshotCallCount);

        public void Initialize()
        {
        }

        public void SetRate(double? samplesPerSecond)
        {
        }

        public void ResetRate()
        {
        }

        public void Dispose()
        {
        }
    }
}
