// <copyright file="ActivityBackedSpanTests.cs" company="Datadog">
// Unless explicitly stated otherwise all files in this repository are licensed under the Apache 2 License.
// This product includes software developed at Datadog (https://www.datadoghq.com/). Copyright 2017 Datadog, Inc.
// </copyright>

#if NET6_0_OR_GREATER

using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Threading.Tasks;
using Datadog.Trace.Activity;
using Datadog.Trace.Agent;
using Datadog.Trace.Agent.MessagePack;
using Datadog.Trace.Configuration;
using Datadog.Trace.Configuration.Schema;
using Datadog.Trace.ExtensionMethods;
using Datadog.Trace.Sampling;
using Datadog.Trace.Telemetry;
using Datadog.Trace.TestHelpers;
using Datadog.Trace.TestHelpers.TestTracer;
using Datadog.Trace.Tests.Agent;
using Datadog.Trace.Vendors.MessagePack;
using Datadog.Trace.Vendors.Newtonsoft.Json.Linq;
using FluentAssertions;
using Moq;
using Xunit;
using SD = System.Diagnostics;

namespace Datadog.Trace.Tests.Activity;

[Collection(nameof(ActivityTestsCollection))]
public class ActivityBackedSpanTests
{
    [Fact]
    public async Task ManualSpanSharesStorageAndExportsOnce()
    {
        var writer = new Mock<IAgentWriter>();
        await using var tracer = TracerHelper.Create(CreateSettings(), writer.Object);
        var started = new List<SD.Activity>();
        var stopped = new List<SD.Activity>();
        SD.Activity stoppedCurrent = null;
        using var listener = Listen(started: started.Add, stopped: stoppedActivity =>
        {
            stopped.Add(stoppedActivity);
            stoppedCurrent = SD.Activity.Current;
        });
        var scope = (Scope)tracer.StartActive("manual.operation");
        var activity = SD.Activity.Current;
        activity.Should().NotBeNull();
        started.Should().ContainSingle().Which.Should().BeSameAs(activity);
        activity.SpanId.ToHexString().Should().Be(scope.Span.Context.RawSpanId);
        activity.TraceId.ToHexString().Should().Be(scope.Span.Context.RawTraceId);

        ((IScope)scope).Span.SetTag("shared", "datadog").Should().BeSameAs(scope.Span);
        activity.GetTagItem("shared").Should().Be("datadog");
        activity.SetTag("shared", "activity");
        scope.Span.GetTag("shared").Should().Be("activity");
        scope.Span.SetTag("shared", null);
        activity.GetTagItem("shared").Should().BeNull();
        activity.SetTag("exported", "from-activity");
        activity.SetTag("integer", -42);
        scope.Span.SetMetric("dd.metric", 1.5);
        byte[] structuredData = [0x80];
        scope.Span.SetMetaStruct("custom", structuredData);
        scope.Span.OperationName = "updated.operation";
        scope.Span.Type = "custom-type";
        scope.Span.Error = true;
        scope.Span.SetService("custom-service", ServiceNameMetadata.Manual);

        scope.Span.ResourceName = "datadog resource";
        activity.DisplayName.Should().Be("datadog resource");
        activity.DisplayName = "activity resource";
        scope.Span.ResourceName.Should().Be("activity resource");
        var start = DateTimeOffset.UtcNow.AddSeconds(-1);
        scope.Span.SetStartTime(start.AddSeconds(-1));
        activity.StartTimeUtc.Should().Be(start.AddSeconds(-1).UtcDateTime);
        activity.SetStartTime(start.UtcDateTime);
        scope.Span.StartTime.Should().Be(start);
        scope.Span.SetDuration(TimeSpan.FromMilliseconds(500));
        activity.Duration.Should().Be(TimeSpan.FromMilliseconds(500));
        scope.Span.Duration.Should().Be(activity.Duration);

        scope.Close();
        scope.Close();
        stopped.Should().ContainSingle().Which.Should().BeSameAs(activity);
        stoppedCurrent.Should().BeSameAs(activity);
        scope.Span.Duration.Should().Be(activity.Duration);
        writer.Verify(w => w.WriteTrace(in It.Ref<SpanCollection>.IsAny), Times.Once);
        var trace = (SpanCollection)writer.Invocations.Single(i => i.Method.Name == nameof(IAgentWriter.WriteTrace)).Arguments[0];

        var bytes = MessagePackSerializer.Serialize(new TraceChunkModel(trace), SpanFormatterResolver.Instance);
        var exported = global::MessagePack.MessagePackSerializer.Deserialize<MockSpan[]>(bytes).Should().ContainSingle().Which;
        exported.TraceId.Should().Be(scope.Span.TraceId);
        exported.SpanId.Should().Be(scope.Span.SpanId);
        exported.Name.Should().Be("updated.operation");
        exported.Service.Should().Be("custom-service");
        exported.Type.Should().Be("custom-type");
        exported.Error.Should().Be(1);
        exported.Resource.Should().Be("activity resource");
        exported.GetTag("exported").Should().Be("from-activity");
        exported.GetTag("integer").Should().Be("-42");
        exported.Metrics["dd.metric"].Should().Be(1.5);
        exported.MetaStruct["custom"].Should().Equal(structuredData);
    }

    [Fact]
    public async Task EventsAreSharedImmediatelyInBothDirections()
    {
        await using var tracer = TracerHelper.Create(CreateSettings());
        using var scope = (Scope)tracer.StartActive("events");
        scope.Span.ActivityBackingStore.Should().NotBeNull();
        var activity = SD.Activity.Current;
        var timestamp = new DateTimeOffset(2024, 1, 1, 0, 0, 0, TimeSpan.Zero);
        var attributes = new List<KeyValuePair<string, object>> { new("key", "value"), new("count", 42), new("empty", null) };

        scope.Span.AddEvent(new SpanEvent("datadog", timestamp, attributes));

        var activityEvent = activity.Events.Should().ContainSingle().Which;
        activityEvent.Name.Should().Be("datadog");
        activityEvent.Timestamp.Should().Be(timestamp);
        activityEvent.Tags.Should().Equal(attributes.Where(a => a.Value is not null));
        var events = scope.Span.SpanEvents;
        events.Should().ContainSingle();

        // Activity copies the tags collection, while array-valued attributes remain shared.
        int[] values = [1, 2];
        var activityTags = new SD.ActivityTagsCollection { { "values", values } };
        activity.AddEvent(new SD.ActivityEvent("activity", timestamp.AddSeconds(1), activityTags));
        events.Count.Should().Be(2);
        events.Select(e => e.Name).Should().Equal("datadog", "activity");
        events.Last().Timestamp.Should().Be(timestamp.AddSeconds(1));
        events.Last().Attributes.Should().ContainSingle().Which.Value.Should().BeSameAs(values);

        values[0] = 3;
        ((int[])events.Last().Attributes.Single().Value).Should().Equal(3, 2);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task EventsFromBothApisAndStopCallbacksAreExported(bool nativeSpanEventsEnabled)
    {
        var writer = new Mock<IAgentWriter>();
        var discoveryService = new DiscoveryServiceMock();
        await using var tracer = TracerHelper.Create(CreateSettings(), writer.Object, sampler: null, scopeManager: null, statsd: null, NullTelemetryController.Instance, discoveryService: discoveryService);
        tracer.TracerManager.Start();
        discoveryService.TriggerChange(spanEvents: nativeSpanEventsEnabled);
        var timestamp = new DateTimeOffset(2024, 1, 1, 0, 0, 0, TimeSpan.Zero);
        int[] values = [1, 2];
        var activityTags = new SD.ActivityTagsCollection { { "state", "initial" }, { "count", 42 }, { "enabled", true }, { "values", values } };
        using var listener = Listen(stopped: activity =>
        {
            values[0] = 3;
            activity.AddEvent(new SD.ActivityEvent("stopped", timestamp.AddSeconds(2)));
        });
        var scope = (Scope)tracer.StartActive("events");
        scope.Span.ActivityBackingStore.Should().NotBeNull();
        scope.Span.AddEvent(new SpanEvent("datadog", timestamp));
        SD.Activity.Current.AddEvent(new SD.ActivityEvent("activity", timestamp.AddSeconds(1), activityTags));
        var events = scope.Span.SpanEvents;
        events.Last().Attributes.Should().Contain(new KeyValuePair<string, object>("state", "initial"));

        scope.Close();

        events.Count.Should().Be(3);
        var trace = (SpanCollection)writer.Invocations.Single(i => i.Method.Name == nameof(IAgentWriter.WriteTrace)).Arguments[0];
        var bytes = MessagePackSerializer.Serialize(new TraceChunkModel(trace), SpanFormatterResolver.Instance);
        var exported = global::MessagePack.MessagePackSerializer.Deserialize<MockSpan[]>(bytes).Should().ContainSingle().Which;
        if (nativeSpanEventsEnabled)
        {
            exported.SpanEvents.Select(e => e.Name).Should().Equal("datadog", "activity", "stopped");
            exported.SpanEvents[0].Timestamp.Should().Be(timestamp.ToUnixTimeNanoseconds());
            exported.SpanEvents[1].Timestamp.Should().Be(timestamp.AddSeconds(1).ToUnixTimeNanoseconds());
            exported.SpanEvents[1].Attributes["state"].StringValue.Should().Be("initial");
            exported.SpanEvents[1].Attributes["count"].IntValue.Should().Be(42);
            exported.SpanEvents[1].Attributes["enabled"].BoolValue.Should().BeTrue();
            exported.SpanEvents[1].Attributes["values"].ArrayValue.Values.Select(v => v.IntValue).Should().Equal(3, 2);
        }
        else
        {
            var exportedEvents = JArray.Parse(exported.GetTag("events"));
            exportedEvents.Select(e => (string)e["name"]).Should().Equal("datadog", "activity", "stopped");
            ((long)exportedEvents[0]["time_unix_nano"]).Should().Be(timestamp.ToUnixTimeNanoseconds());
            ((long)exportedEvents[1]["time_unix_nano"]).Should().Be(timestamp.AddSeconds(1).ToUnixTimeNanoseconds());
            ((string)exportedEvents[1]["attributes"]["state"]).Should().Be("initial");
            ((int)exportedEvents[1]["attributes"]["count"]).Should().Be(42);
            ((bool)exportedEvents[1]["attributes"]["enabled"]).Should().BeTrue();
            exportedEvents[1]["attributes"]["values"].Select(v => (int)v).Should().Equal(3, 2);
        }
    }

    [Fact]
    public async Task StartedListenerChangesRemainVisibleThroughSpan()
    {
        await using var tracer = TracerHelper.Create(CreateSettings());
        var start = DateTimeOffset.UtcNow.AddMinutes(-1);
        using var listener = Listen(started: activity =>
        {
            activity.SetStartTime(start.UtcDateTime);
            activity.DisplayName = "from-listener";
            activity.SetTag("listener.tag", "visible");
            activity.AddEvent(new SD.ActivityEvent("listener-event"));
        });
        using var scope = (Scope)tracer.StartActive("manual");
        scope.Span.StartTime.Should().Be(start);
        scope.Span.ResourceName.Should().Be("from-listener");
        scope.Span.GetTag("listener.tag").Should().Be("visible");
        scope.Span.SpanEvents.Should().ContainSingle().Which.Name.Should().Be("listener-event");
    }

    [Fact]
    public async Task NestedScopesFlowAcrossAwaitAndRestoreExternalActivity()
    {
        await using var tracer = TracerHelper.Create(CreateSettings());
        var samples = new List<(SD.ActivityContext Parent, SD.ActivityTraceId TraceId)>();
        using var listener = Listen(samples);
        using var external = new SD.Activity("external")
                            {
                                ActivityTraceFlags = SD.ActivityTraceFlags.Recorded,
                                TraceStateString = "vendor=value",
                            }.SetIdFormat(SD.ActivityIdFormat.W3C).Start();
        using (var parent = (Scope)tracer.StartActive("parent"))
        {
            var parentActivity = SD.Activity.Current;
            parent.Span.ActivityBackingStore.Should().NotBeNull();
            parentActivity.Parent.Should().BeSameAs(external);
            parent.Span.Context.RawTraceId.Should().Be(external.TraceId.ToHexString());
            parent.Span.Context.ParentId.Should().Be(ulong.Parse(external.SpanId.ToHexString(), NumberStyles.HexNumber));
            samples.Should().ContainSingle().Which.Should().Be((external.Context, external.TraceId));
            using (var child = (Scope)tracer.StartActive("child"))
            {
                var childActivity = SD.Activity.Current;
                await Task.Yield();
                SD.Activity.Current.Should().BeSameAs(childActivity);
                tracer.ActiveScope.Should().BeSameAs(child);
                childActivity.ParentSpanId.ToHexString().Should().Be(parent.Span.Context.RawSpanId);
                child.Span.Context.RawTraceId.Should().Be(external.TraceId.ToHexString());
                samples[1].Should().Be((parentActivity.Context, childActivity.TraceId));
                childActivity.TraceStateString.Should().Be(external.TraceStateString);
            }

            SD.Activity.Current.Should().BeSameAs(parentActivity);
        }

        SD.Activity.Current.Should().BeSameAs(external);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task RootSamplingUsesActivityGeneratedTraceId(bool hasActiveParent)
    {
        await using var tracer = TracerHelper.Create(CreateSettings());
        var previous = SD.Activity.Current;
        SD.Activity.Current = null;
        try
        {
            using var parent = hasActiveParent ? (Scope)tracer.StartActive("parent") : null;
            var parentActivity = SD.Activity.Current;
            var samples = new List<(SD.ActivityContext Parent, SD.ActivityTraceId TraceId)>();
            using var listener = Listen(samples);
            var settings = hasActiveParent ? new SpanCreationSettings { Parent = SpanContext.None } : default;
            using (var root = (Scope)tracer.StartActive("root", settings))
            {
                root.Span.ActivityBackingStore.Should().NotBeNull();
                var activity = SD.Activity.Current;
                samples.Should().ContainSingle().Which.Should().Be((default(SD.ActivityContext), activity.TraceId), "root samplers must see no parent");
                root.Span.Context.Parent.Should().BeSameAs(SpanContext.None);
                root.Span.Context.RawTraceId.Should().Be(activity.TraceId.ToHexString());
                root.Span.Context.RawSpanId.Should().Be(activity.SpanId.ToHexString());
                activity.TraceId.Should().NotBe(default(SD.ActivityTraceId));
                activity.ParentSpanId.Should().Be(default(SD.ActivitySpanId));
                activity.Recorded.Should().BeTrue();
                if (parentActivity is not null)
                {
                    activity.TraceId.Should().NotBe(parentActivity.TraceId);
                }
            }

            SD.Activity.Current.Should().BeSameAs(parentActivity);
        }
        finally
        {
            SD.Activity.Current = previous;
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task DatadogParentTakesPrecedenceOverUnrelatedAmbientActivity(bool explicitRemoteParent)
    {
        await using var tracer = TracerHelper.Create(CreateSettings());
        using var active = tracer.StartActiveInternal("legacy-parent");
        active.Span.Context.TraceContext.SetSamplingPriority(SamplingPriorityValues.AutoKeep);
        var remote = new SpanContext(new TraceId(0x1122334455667788, 0x99aabbccddeeff00), spanId: 123, samplingPriority: SamplingPriorityValues.AutoKeep, serviceName: null, origin: null, isRemote: true)
        {
            AdditionalW3CTraceState = "vendor=remote",
        };
        var expectedParent = explicitRemoteParent ? remote : active.Span.Context;
        using var external = new SD.Activity("unrelated").SetIdFormat(SD.ActivityIdFormat.W3C).Start();
        var samples = new List<(SD.ActivityContext Parent, SD.ActivityTraceId TraceId)>();
        using var listener = Listen(samples);
        using (var child = (Scope)tracer.StartActive("child", new SpanCreationSettings { Parent = explicitRemoteParent ? remote : null }))
        {
            child.Span.ActivityBackingStore.Should().NotBeNull();
            var activity = SD.Activity.Current;
            child.Span.Context.Parent.Should().BeSameAs(expectedParent);
            child.Span.Context.TraceContext.SamplingPriority.Should().Be(SamplingPriorityValues.AutoKeep);
            child.Span.Context.RawTraceId.Should().Be(expectedParent.RawTraceId);
            var sample = samples.Should().ContainSingle().Which;
            sample.TraceId.ToHexString().Should().Be(expectedParent.RawTraceId);
            sample.Parent.SpanId.ToHexString().Should().Be(expectedParent.RawSpanId);
            sample.Parent.IsRemote.Should().Be(explicitRemoteParent);
            sample.Parent.TraceFlags.Should().Be(SD.ActivityTraceFlags.Recorded);
            activity.TraceId.ToHexString().Should().Be(expectedParent.RawTraceId);
            activity.ParentSpanId.ToHexString().Should().Be(expectedParent.RawSpanId);
            if (explicitRemoteParent)
            {
                sample.Parent.TraceState.Should().Contain("vendor=remote");
                child.Span.Context.TraceContext.AdditionalW3CTraceState.Should().Be("vendor=remote");
            }
        }

        SD.Activity.Current.Should().BeSameAs(external);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task IgnoredOrHierarchicalActivityIsNotInherited(bool ignoredSource)
    {
        await using var tracer = TracerHelper.Create(CreateSettings());
        using var externalListener = new SD.ActivityListener
        {
            ShouldListenTo = source => source.Name == "HttpHandlerDiagnosticListener",
            Sample = (ref SD.ActivityCreationOptions<SD.ActivityContext> options) => SD.ActivitySamplingResult.AllData,
        };
        SD.ActivitySource.AddActivityListener(externalListener);
        using var source = new SD.ActivitySource("HttpHandlerDiagnosticListener");
        using var external = ignoredSource
                                 ? source.StartActivity("ignored")
                                 : new SD.Activity("hierarchical").SetIdFormat(SD.ActivityIdFormat.Hierarchical).Start();
        external.Should().NotBeNull();
        var samples = new List<(SD.ActivityContext Parent, SD.ActivityTraceId TraceId)>();
        using var listener = Listen(samples);
        using (var scope = (Scope)tracer.StartActive("root"))
        {
            scope.Span.ActivityBackingStore.Should().NotBeNull();
            samples.Should().ContainSingle().Which.Parent.Should().Be(default(SD.ActivityContext));
            SD.Activity.Current.ParentSpanId.Should().Be(default(SD.ActivitySpanId));
            SD.Activity.Current.TraceId.Should().NotBe(external.TraceId);
            scope.Span.Context.RawTraceId.Should().Be(SD.Activity.Current.TraceId.ToHexString());
        }

        SD.Activity.Current.Should().BeSameAs(external);
    }

    [Fact]
    public async Task ClosingScopeWithoutFinishingDoesNotStopActivityOrChangeLaterAmbientContext()
    {
        await using var tracer = TracerHelper.Create(CreateSettings());
        var stopped = new List<SD.Activity>();
        using var listener = Listen(stopped: stopped.Add);
        var previous = SD.Activity.Current;
        var scope = (Scope)tracer.StartActive("unfinished", new SpanCreationSettings { FinishOnClose = false });
        var activity = SD.Activity.Current;

        scope.Close();
        SD.Activity.Current.Should().BeSameAs(previous);
        stopped.Should().BeEmpty();
        scope.Span.IsFinished.Should().BeFalse();

        using var other = new SD.Activity("other").Start();
        ((IScope)scope).Span.Finish();
        SD.Activity.Current.Should().BeSameAs(other);
        stopped.Should().ContainSingle().Which.Should().BeSameAs(activity);
    }

    [Fact]
    public async Task ClosingScopeAfterSpanFinishedRestoresParentActivity()
    {
        await using var tracer = TracerHelper.Create(CreateSettings());
        using var parent = (Scope)tracer.StartActive("parent");
        var parentActivity = SD.Activity.Current;
        using var child = (Scope)tracer.StartActive("child");

        child.Span.Finish();
        child.Close();

        SD.Activity.Current.Should().BeSameAs(parentActivity);
        tracer.ActiveScope.Should().BeSameAs(parent);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ScopeManagerActivationRestoresBackingActivityAndPreservesLifetime(bool finishOnClose)
    {
        await using var tracer = TracerHelper.Create(CreateSettings());
        var stopped = new List<SD.Activity>();
        using var listener = Listen(stopped: stopped.Add);
        using var external = new SD.Activity("external").SetIdFormat(SD.ActivityIdFormat.W3C).Start();
        using var originalScope = (Scope)tracer.StartActive("detached", new SpanCreationSettings { FinishOnClose = false });
        var activity = SD.Activity.Current;

        originalScope.Close();
        SD.Activity.Current.Should().BeSameAs(external);

        using (var scope = tracer.TracerManager.ScopeManager.Activate(originalScope.Span, finishOnClose))
        {
            SD.Activity.Current.Should().BeSameAs(activity);
            tracer.ActiveScope.Should().BeSameAs(scope);
        }

        SD.Activity.Current.Should().BeSameAs(external);
        originalScope.Span.IsFinished.Should().Be(finishOnClose);
        stopped.Count.Should().Be(finishOnClose ? 1 : 0);

        originalScope.Span.Finish();
        stopped.Should().ContainSingle().Which.Should().BeSameAs(activity);
        SD.Activity.Current.Should().BeSameAs(external);
    }

    [Theory]
    [InlineData(null)]
    [InlineData(SD.ActivitySamplingResult.AllData)]
    [InlineData(SD.ActivitySamplingResult.AllDataAndRecorded)]
    public async Task InternalSpanCreationStartsActivityAndRestoresAmbientContext(SD.ActivitySamplingResult? externalSampling)
    {
        await using var tracer = TracerHelper.Create(CreateSettings());
        using var previous = new SD.Activity("ambient").SetIdFormat(SD.ActivityIdFormat.W3C).Start();
        var previousScope = tracer.InternalActiveScope;
        var started = new List<SD.Activity>();
        var stopped = new List<SD.Activity>();
        Action<SD.Activity> onStarted = startedActivity =>
        {
            SD.Activity.Current.Should().BeSameAs(startedActivity);
            startedActivity.SetTag("on-start", "observed");
            started.Add(startedActivity);
        };
        using var listener = externalSampling is { } sampling
                                 ? Listen(started: onStarted, stopped: stopped.Add, samplingResult: sampling)
                                 : null;
        using var span = tracer.StartSpan("internal", parent: SpanContext.None);
        span.Should().BeOfType<ActivityBackedSpan>();
        span.ActivityBackingStore.Should().NotBeNull();
        var activity = (SD.Activity)span.ActivityBackingStore.Activity.Instance;
        activity.Source.Name.Should().Be(ActivityBackingStore.SourceName);
        activity.Id.Should().NotBeNull();
        activity.StartTimeUtc.Should().NotBe(default(DateTime));
        activity.IsAllDataRequested.Should().BeTrue();
        activity.Recorded.Should().Be(externalSampling == SD.ActivitySamplingResult.AllDataAndRecorded);
        SD.Activity.Current.Should().BeSameAs(previous);
        tracer.InternalActiveScope.Should().BeSameAs(previousScope);
        if (externalSampling is not null)
        {
            started.Should().ContainSingle().Which.Should().BeSameAs(activity);
            span.GetTag("on-start").Should().Be("observed");
        }

        span.Finish();
        if (externalSampling is not null)
        {
            stopped.Should().ContainSingle().Which.Should().BeSameAs(activity);
        }

        SD.Activity.Current.Should().BeSameAs(previous);
    }

    [Fact]
    public async Task PipelineReadsLiveActivityValuesAfterStopCallbacks()
    {
        var writer = new Mock<IAgentWriter>();
        var sampler = new Mock<ITraceSampler>();
        TraceSpan sampled = null;
        sampler.Setup(s => s.MakeSamplingDecision(It.IsAny<TraceSpan>()))
               .Callback<TraceSpan>(span => sampled = span)
               .Returns(new SamplingDecision(SamplingPriorityValues.AutoKeep, SamplingMechanism.Default, rate: null, limiterRate: null));
        await using var tracer = TracerHelper.Create(CreateSettings(), writer.Object, sampler.Object);
        var start = DateTimeOffset.UtcNow.AddMinutes(-1);
        using var listener = Listen(stopped: activity =>
        {
            activity.DisplayName = "stop-resource";
            activity.SetStartTime(start.UtcDateTime);
            activity.SetEndTime(start.UtcDateTime.AddSeconds(2));
            activity.SetTag("stop-tag", "shared");
        });
        var scope = (Scope)tracer.StartActive("live-pipeline");
        var activity = SD.Activity.Current;
        var span = scope.Span;
        span.Context.TraceContext.RootSpan.Should().BeSameAs(span);
        tracer.InternalActiveScope.Span.Should().BeSameAs(span);

        scope.Close();

        sampled.Should().BeSameAs(span);
        sampled.ResourceName.Should().Be("stop-resource");
        sampled.StartTime.Should().Be(start);
        sampled.Duration.Should().Be(activity.Duration).And.Be(TimeSpan.FromSeconds(2));
        var trace = (SpanCollection)writer.Invocations.Single(i => i.Method.Name == nameof(IAgentWriter.WriteTrace)).Arguments[0];
        trace[0].Should().BeSameAs(span);
        var model = new TraceChunkModel(trace).GetSpanModel(0);
        model.Span.Should().BeSameAs(span);
        model.Span.ResourceName.Should().Be(activity.DisplayName);
        model.Span.StartTime.Should().Be(start);
        model.Span.GetTag("stop-tag").Should().Be("shared");
        var bytes = MessagePackSerializer.Serialize(new TraceChunkModel(trace), SpanFormatterResolver.Instance);
        var exported = global::MessagePack.MessagePackSerializer.Deserialize<MockSpan[]>(bytes).Should().ContainSingle().Which;
        exported.Resource.Should().Be("stop-resource");
        exported.Duration.Should().Be(TimeSpan.FromSeconds(2).Ticks * 100);
        exported.GetTag("stop-tag").Should().Be("shared");
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task TraceCanMixInternalAndManualActivityBackedSpans(bool activityRoot)
    {
        var writer = new Mock<IAgentWriter>();
        await using var tracer = TracerHelper.Create(CreateSettings(), writer.Object);
        var root = activityRoot ? (Scope)tracer.StartActive("root") : tracer.StartActiveInternal("root");
        var child = activityRoot ? tracer.StartActiveInternal("child") : (Scope)tracer.StartActive("child");
        var backingActivity = (activityRoot ? root : child).Span.ActivityBackingStore.Activity.Instance.Should().BeOfType<SD.Activity>().Subject;
        root.Span.IsRootSpan.Should().BeTrue();
        child.Span.IsRootSpan.Should().BeFalse();
        child.Span.RootSpanId.Should().Be(root.Span.SpanId);
        child.Span.Context.TraceContext.Should().BeSameAs(root.Span.Context.TraceContext);
        var activitySpan = activityRoot ? root.Span : child.Span;
        activitySpan.ResourceName = "mixed-resource";
        backingActivity.DisplayName.Should().Be("mixed-resource");
        child.Close();
        writer.Verify(w => w.WriteTrace(in It.Ref<SpanCollection>.IsAny), Times.Never);
        root.Close();

        var trace = (SpanCollection)writer.Invocations.Single(i => i.Method.Name == nameof(IAgentWriter.WriteTrace)).Arguments[0];
        trace.Count.Should().Be(2);
        trace[0].Should().BeSameAs(child.Span);
        trace[1].Should().BeSameAs(root.Span);
        trace.Single(span => span.SpanId == activitySpan.SpanId).ResourceName.Should().Be("mixed-resource");
    }

    private static TracerSettings CreateSettings()
    {
        var settings = new TracerSettings();
        settings.ExperimentalFeaturesEnabled.Add(ActivityBackingStore.FeatureName);
        return settings;
    }

    private static SD.ActivityListener Listen(List<(SD.ActivityContext Parent, SD.ActivityTraceId TraceId)> samples = null, Action<SD.Activity> started = null, Action<SD.Activity> stopped = null, SD.ActivitySamplingResult samplingResult = SD.ActivitySamplingResult.AllDataAndRecorded)
    {
        var listener = new SD.ActivityListener
        {
            ShouldListenTo = source => source.Name == ActivityBackingStore.SourceName,
            Sample = (ref SD.ActivityCreationOptions<SD.ActivityContext> options) =>
            {
                samples?.Add((options.Parent, options.TraceId));
                return samplingResult;
            },
            ActivityStarted = started,
            ActivityStopped = stopped,
        };
        SD.ActivitySource.AddActivityListener(listener);
        return listener;
    }
}

#endif
