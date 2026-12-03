// <copyright file="ActivityLeakDetectorTests.cs" company="Datadog">
// Unless explicitly stated otherwise all files in this repository are licensed under the Apache 2 License.
// This product includes software developed at Datadog (https://www.datadoghq.com/). Copyright 2017 Datadog, Inc.
// </copyright>

using System;
using System.Collections.Specialized;
using System.Threading;
using System.Threading.Tasks;
using Datadog.Trace.Activity;
using Datadog.Trace.Activity.Handlers;
using Datadog.Trace.Agent;
using Datadog.Trace.Configuration;
using Datadog.Trace.Tagging;
using Datadog.Trace.TestHelpers;
using Datadog.Trace.TestHelpers.TestTracer;
using FluentAssertions;
using Moq;
using Xunit;
using SD = System.Diagnostics;

namespace Datadog.Trace.Tests.Activity;

[Collection(nameof(TracerInstanceTestCollection))]
[TracerRestorer]
public class ActivityLeakDetectorTests
{
    private const string SourceName = "ActivityLeakDetectorTests";

    [Fact]
    public async Task GcdActivity_IsClosed()
    {
        await using var tracer = TracerHelper.CreateWithFakeAgent(new TracerSettings());
        using var detector = CreateDetector();
        var (scope, span) = RegisterAbandoned(detector, tracer, "gcd-activity");

        var result = detector.Sweep(missedStopCutoff: DateTime.MaxValue);

        result.GarbageCollected.Should().Be(1);
        result.MissedStop.Should().Be(0);
        detector.Count.Should().Be(0);
        span.IsFinished.Should().BeTrue();
        span.GetTag("closed_reason").Should().Be("garbage_collected");
        detector.TryUnregister(scope).Should().BeFalse("the sweep claimed the scope, so a late Stop must not close it again");
    }

    [Fact]
    public async Task GcdActivity_SetsFallbackValuesOnSpan()
    {
        // The Activity is gone, so we can't run the normal conversion. The sweep applies sensible
        // defaults so the resulting span isn't malformed when it reaches the agent.
        await using var tracer = TracerHelper.CreateWithFakeAgent(new TracerSettings());
        using var detector = CreateDetector();
        var (_, span) = RegisterAbandoned(detector, tracer, "gcd-activity");

        detector.Sweep(missedStopCutoff: DateTime.MaxValue);

        span.OperationName.Should().Be(SpanKinds.Internal); // GetOperationName falls back to the lowercased SpanKind
        span.ServiceName.Should().Be("OTLPResourceNoServiceName");
        span.ResourceName.Should().Be("ONGOING_ACTIVITY");
        span.Type.Should().Be(SpanTypes.Custom);

        var otelTags = (OpenTelemetryTags)span.Tags;
        otelTags.SpanKind.Should().Be(SpanKinds.Internal);
        otelTags.OtelStatusCode.Should().Be("STATUS_CODE_UNSET");
    }

    [Fact]
    public async Task GcdActivity_UsesPeerServiceAsServiceNameWhenAvailable()
    {
        await using var tracer = TracerHelper.CreateWithFakeAgent(new TracerSettings());
        using var detector = CreateDetector();
        var (_, span) = RegisterAbandoned(detector, tracer, "gcd-with-peer-service", s => s.SetTag("peer.service", "downstream-api"));

        detector.Sweep(missedStopCutoff: DateTime.MaxValue);

        span.IsFinished.Should().BeTrue();
        span.ServiceName.Should().Be("downstream-api");
    }

    [Fact]
    public async Task MissedStopActivity_IsClosed()
    {
        await using var tracer = TracerHelper.CreateWithFakeAgent(new TracerSettings());
        using var detector = CreateDetector();
        var activity = new SD.Activity("missed-stop").Start();
        var (_, span) = Register(detector, tracer, activity);

        // Stop sets Duration, but we never run the Stop callback, as if the listener callback was missed
        activity.Stop();

        var result = detector.Sweep(missedStopCutoff: DateTime.MaxValue);

        result.GarbageCollected.Should().Be(0);
        result.MissedStop.Should().Be(1);
        detector.Count.Should().Be(0);
        span.IsFinished.Should().BeTrue();
        span.GetTag("closed_reason").Should().Be("missed_stop");
        GC.KeepAlive(activity);
    }

    [Theory]
    [CombinatorialData]
    public async Task MissedStopActivity_UsesOtelSemanticsOfTheSpansTracer(bool otelSemanticsEnabled)
    {
        // On DiagnosticSource < 5.0 (net4x, netcoreapp2.x/3.x) this exercises the legacy rung of the sweep;
        // newer runtimes are handled by the IActivity5/6 rungs.
        // OTel semantics are off by default, so the "true" case only passes if the conversion reads the
        // setting from the span's own tracer rather than from global or default settings.
        new TracerSettings().OtelSemanticsEnabled.Should().BeFalse("the default must differ from the span's tracer for this test to be meaningful");

        var settings = new TracerSettings(new NameValueConfigurationSource(new NameValueCollection
        {
            { ConfigurationKeys.OpenTelemetry.OtelSemanticsEnabled, otelSemanticsEnabled ? "true" : "false" },
        }));
        await using var tracer = TracerHelper.CreateWithFakeAgent(settings);
        using var detector = CreateDetector();

        // Without OTel semantics, a "resource.name" tag is consumed as the span's resource name;
        // with them, it's kept as a plain tag and the resource name falls back to the operation name
        var activity = new SD.Activity("missed-stop");
        activity.SetIdFormat(SD.ActivityIdFormat.W3C);
        activity.AddTag("resource.name", "custom-resource");
        activity.Start();
        var (_, span) = Register(detector, tracer, activity);
        activity.Stop();

        detector.Sweep(missedStopCutoff: DateTime.MaxValue);

        span.IsFinished.Should().BeTrue();
        span.GetTag("closed_reason").Should().Be("missed_stop");
        var tags = (OpenTelemetryTags)span.Tags;
        if (otelSemanticsEnabled)
        {
            span.ResourceName.Should().Be("missed-stop");
            span.GetTag("resource.name").Should().Be("custom-resource");
            tags.OtelTraceId.Should().BeNull();
        }
        else
        {
            span.ResourceName.Should().Be("custom-resource");
            span.GetTag("resource.name").Should().BeNull();
            tags.OtelTraceId.Should().Be(activity.TraceId.ToHexString());
        }

        GC.KeepAlive(activity);
    }

    [Fact]
    public async Task RecentlyStoppedActivity_IsSkippedDuringGracePeriod()
    {
        // Stop() sets Duration before our callback runs, so a just-stopped Activity looks "missed"
        // while its callback is still in flight. A cutoff before its end time must leave it alone.
        await using var tracer = TracerHelper.CreateWithFakeAgent(new TracerSettings());
        using var detector = CreateDetector();
        var activity = new SD.Activity("recently-stopped").Start();
        var (scope, span) = Register(detector, tracer, activity);
        activity.Stop();

        var result = detector.Sweep(missedStopCutoff: DateTime.MinValue);

        result.MissedStop.Should().Be(0);
        detector.Count.Should().Be(1);
        span.IsFinished.Should().BeFalse();

        detector.TryUnregister(scope).Should().BeTrue("the Stop callback still owns the scope");
        span.Finish();
        GC.KeepAlive(activity);
    }

    [Fact]
    public async Task LiveActivity_IsLeftAlone()
    {
        await using var tracer = TracerHelper.CreateWithFakeAgent(new TracerSettings());
        using var detector = CreateDetector();
        var activity = new SD.Activity("live-activity").Start();
        var (scope, span) = Register(detector, tracer, activity);

        // Even with the most permissive cutoff, an Activity that hasn't stopped is left alone
        var result = detector.Sweep(missedStopCutoff: DateTime.MaxValue);

        result.GarbageCollected.Should().Be(0);
        result.MissedStop.Should().Be(0);
        detector.Count.Should().Be(1);
        span.IsFinished.Should().BeFalse();

        detector.TryUnregister(scope).Should().BeTrue();
        span.Finish();
        activity.Stop();
    }

    [Fact]
    public async Task Sweep_HandlesEveryCategoryInOnePass()
    {
        await using var tracer = TracerHelper.CreateWithFakeAgent(new TracerSettings());
        using var detector = CreateDetector();
        var (_, gcSpan) = RegisterAbandoned(detector, tracer, "gcd-activity");

        var stoppedActivity = new SD.Activity("missed-stop").Start();
        var (_, stoppedSpan) = Register(detector, tracer, stoppedActivity);
        stoppedActivity.Stop();

        var liveActivity = new SD.Activity("live-activity").Start();
        var (liveScope, liveSpan) = Register(detector, tracer, liveActivity);

        var result = detector.Sweep(missedStopCutoff: DateTime.MaxValue);

        result.GarbageCollected.Should().Be(1);
        result.MissedStop.Should().Be(1);
        detector.Count.Should().Be(1);
        gcSpan.IsFinished.Should().BeTrue();
        stoppedSpan.IsFinished.Should().BeTrue();
        stoppedSpan.GetTag("closed_reason").Should().Be("missed_stop");
        gcSpan.GetTag("closed_reason").Should().Be("garbage_collected");
        liveSpan.IsFinished.Should().BeFalse();
        liveSpan.GetTag("closed_reason").Should().BeNull();

        detector.TryUnregister(liveScope).Should().BeTrue();
        liveSpan.Finish();
        GC.KeepAlive(stoppedActivity);
        liveActivity.Stop();
    }

    [Fact]
    public async Task Handler_RegistersOnStart_AndUnregistersOnStop()
    {
        await using var tracer = CreateTracerWithLeakDetection(out var detector);
        var handler = new DefaultActivityHandler();
        var activity = StartActivity(handler);

        detector.Count.Should().Be(1);
        activity.TryGetStoredScope(out var scope).Should().BeTrue();

        activity.Stop();
        handler.StopActivity(SourceName, activity);

        detector.Count.Should().Be(0);
        scope!.Span.IsFinished.Should().BeTrue();
    }

    [Fact]
    public async Task Handler_DoesNotCloseAScopeTheSweepClaimed()
    {
        await using var tracer = CreateTracerWithLeakDetection(out var detector);
        var handler = new DefaultActivityHandler();
        var activity = StartActivity(handler);
        activity.TryGetStoredScope(out var scope).Should().BeTrue();

        // The sweep claims a scope before it closes it, so claim it here to deterministically reproduce
        // the Stop callback running after the sweep has claimed the scope, but before it has closed it
        detector.TryUnregister(scope!).Should().BeTrue();

        activity.Stop();
        handler.StopActivity(SourceName, activity);

        scope!.Span.IsFinished.Should().BeFalse("the sweep owns the scope, so the Stop callback must not close it too");
        activity.TryGetStoredScope(out _).Should().BeFalse("the Stop callback still releases the stored scope");
        scope.Span.Finish();
    }

    [Fact]
    public async Task IsNotCreated_ByDefault()
    {
        await using var tracer = TracerHelper.CreateWithFakeAgent(new TracerSettings());

        tracer.TracerManager.ActivityLeakDetector.Should().BeNull();
    }

    private static ScopedTracer CreateTracerWithLeakDetection(out ActivityLeakDetector detector)
    {
        var settings = TracerSettings.Create(new()
        {
            { ConfigurationKeys.FeatureFlags.OpenTelemetryEnabled, true },
            { ConfigurationKeys.ActivityLeakDetectionEnabled, true },
        });
        var tracer = TracerHelper.Create(settings, agentWriter: Mock.Of<IAgentWriter>());
        TracerRestorerAttribute.SetTracer(tracer);
        detector = tracer.TracerManager.ActivityLeakDetector!;
        detector.Should().NotBeNull();
        return tracer;
    }

    private static SD.Activity StartActivity(DefaultActivityHandler handler)
    {
        var activity = new SD.Activity("activity");
        activity.SetIdFormat(SD.ActivityIdFormat.W3C);
        activity.Start();
        handler.StartActivity(SourceName, activity);
        return activity;
    }

    // No timer, so tests control when the sweep runs
    private static ActivityLeakDetector CreateDetector()
        => new(Timeout.InfiniteTimeSpan, ActivityLeakDetector.DefaultMissedStopGracePeriod);

    // Registers a span whose Activity has already been garbage collected. Uses a dead WeakReference
    // rather than relying on real GC timing, which is flaky in Debug builds.
    private static (Scope Scope, Span Span) RegisterAbandoned(ActivityLeakDetector detector, Tracer tracer, string operationName, Action<Span> presetTags = null)
    {
        var scope = CreateActivityScope(tracer, operationName, presetTags);
        detector.Register(scope, new WeakReference<object>(null!));
        return (scope, scope.Span);
    }

    private static (Scope Scope, Span Span) Register(ActivityLeakDetector detector, Tracer tracer, SD.Activity activity)
    {
        var scope = CreateActivityScope(tracer, activity.OperationName, presetTags: null);
        detector.Register(scope, activity);
        return (scope, scope.Span);
    }

    private static Scope CreateActivityScope(Tracer tracer, string operationName, Action<Span> presetTags)
    {
        var span = tracer.StartSpan(operationName);

        // Spans created from Activities use OpenTelemetryTags, which the sweep's fallbacks depend on
        span.Tags = new OpenTelemetryTags();

        // Clear the fields StartSpan populates with tracer defaults, so the sweep's fallbacks apply
        span.OperationName = null;
        span.ResourceName = null;
        span.Type = null;
#pragma warning disable CS0618
        span.ServiceName = null;
#pragma warning restore CS0618

        presetTags?.Invoke(span);
        return tracer.ActivateSpan(span, finishOnClose: false);
    }
}
