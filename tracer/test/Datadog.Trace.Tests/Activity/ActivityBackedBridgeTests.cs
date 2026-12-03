// <copyright file="ActivityBackedBridgeTests.cs" company="Datadog">
// Unless explicitly stated otherwise all files in this repository are licensed under the Apache 2 License.
// This product includes software developed at Datadog (https://www.datadoghq.com/). Copyright 2017 Datadog, Inc.
// </copyright>

#if NET6_0_OR_GREATER

using System;
using System.Collections.Generic;
using System.Linq;
using System.Runtime.CompilerServices;
using System.Threading.Tasks;
using Datadog.Trace.Activity;
using Datadog.Trace.Activity.DuckTypes;
using Datadog.Trace.Activity.Handlers;
using Datadog.Trace.Agent;
using Datadog.Trace.Agent.MessagePack;
using Datadog.Trace.Configuration;
using Datadog.Trace.DuckTyping;
using Datadog.Trace.Tagging;
using Datadog.Trace.TestHelpers;
using Datadog.Trace.TestHelpers.TestTracer;
using Datadog.Trace.Tests.Agent;
using Datadog.Trace.Vendors.MessagePack;
using FluentAssertions;
using Moq;
using Xunit;
using SD = System.Diagnostics;

namespace Datadog.Trace.Tests.Activity;

[Collection(nameof(TracerInstanceTestCollection))]
[TracerRestorer]
public class ActivityBackedBridgeTests
{
    private const string SourceName = "ActivityBackedBridgeTests";

    [Theory]
    [InlineData(false, false)]
    [InlineData(false, true)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    public async Task BridgeSharesOriginalActivityStorageWhenEnabled(bool enabled, bool otelSemantics)
    {
        var settings = new TracerSettings(new DictionaryConfigurationSource(new Dictionary<string, string>
        {
            { ConfigurationKeys.OpenTelemetry.OtelSemanticsEnabled, otelSemantics ? "true" : "false" },
        }));
        if (enabled)
        {
            settings.ExperimentalFeaturesEnabled.Add(ActivityBackingStore.FeatureName);
        }

        var writer = new Mock<IAgentWriter>();
        await using var tracer = TracerHelper.Create(settings, writer.Object);
        Tracer.UnsafeSetTracerInstance(tracer);
        using var bridge = Listen();
        var stopped = 0;
        using var processor = new SD.ActivityListener
        {
            ShouldListenTo = source => source.Name == SourceName,
            Sample = (ref SD.ActivityCreationOptions<SD.ActivityContext> _) => SD.ActivitySamplingResult.AllDataAndRecorded,
            ActivityStopped = activity =>
            {
                SD.Activity.Current.Should().BeSameAs(activity);
                stopped++;
                activity.SetTag("processor.end", "late");
                activity.AddEvent(new SD.ActivityEvent("processor.end"));
            },
        };
        SD.ActivitySource.AddActivityListener(processor);
        using var source = new SD.ActivitySource(SourceName);
        var root = tracer.StartActiveInternal("root");
        var ambient = SD.Activity.Current;
        var activity = source.StartActivity("work.compute");
        activity.Should().NotBeNull();
        var scope = tracer.InternalActiveScope;
        var span = scope.Span;
        span.Context.RawTraceId.Should().Be(activity.TraceId.ToHexString());
        span.Context.RawSpanId.Should().Be(activity.SpanId.ToHexString());
        span.Context.ParentId.Should().Be(root.Span.SpanId);
        SD.Activity.Current.Should().BeSameAs(activity);
        span.SetMetric("item", 1);
        activity.SetTag("shared", "from-activity");
        activity.SetTag("item", 42);
        activity.AddEvent(new SD.ActivityEvent("work.started"));

        if (enabled)
        {
            span.Should().BeOfType<ActivityBackedSpan>();
            span.ActivityBackingStore.Activity.Instance.Should().BeSameAs(activity);
            span.ActivityBackingStore.OwnsActivity.Should().BeFalse();
            span.GetTag("shared").Should().Be("from-activity");
            span.SetTag("shared", "from-datadog");
            activity.GetTagItem("shared").Should().Be("from-datadog");
            span.ResourceName = "renamed";
            activity.DisplayName.Should().Be("renamed");
        }
        else
        {
            span.ActivityBackingStore.Should().BeNull();
            span.GetTag("shared").Should().BeNull();
        }

        activity.Stop();

        stopped.Should().Be(1);
        SD.Activity.Current.Should().BeSameAs(ambient);
        tracer.InternalActiveScope.Should().BeSameAs(root);
        span.IsFinished.Should().BeTrue();
        span.Duration.Should().Be(activity.Duration);
        span.GetMetric("item").Should().Be(42);
        span.SpanEvents.Select(e => e.Name).Should().Equal(enabled ? ["work.started", "processor.end"] : ["work.started"]);
        span.GetTag("processor.end").Should().Be(enabled ? "late" : null);
        root.Close();

        writer.Verify(w => w.WriteTrace(in It.Ref<SpanCollection>.IsAny), Times.Once);
        var trace = (SpanCollection)writer.Invocations.Single(i => i.Method.Name == nameof(IAgentWriter.WriteTrace)).Arguments[0];
        var bytes = MessagePackSerializer.Serialize(new TraceChunkModel(trace), SpanFormatterResolver.Instance);
        var exported = global::MessagePack.MessagePackSerializer.Deserialize<MockSpan[]>(bytes).Single(s => s.SpanId == span.SpanId);
        exported.GetTag("processor.end").Should().Be(enabled ? "late" : null);
        exported.Metrics["item"].Should().Be(42);
    }

    [Fact]
    public async Task AdoptedActivityPreservesReservedMetadataAndLiveArrayConversion()
    {
        var settings = new TracerSettings();
        settings.ExperimentalFeaturesEnabled.Add(ActivityBackingStore.FeatureName);
        var writer = new Mock<IAgentWriter>();
        await using var tracer = TracerHelper.Create(settings, writer.Object);
        Tracer.UnsafeSetTracerInstance(tracer);
        using var bridge = Listen();
        using var root = tracer.StartActiveInternal("root");
        using var source = new SD.ActivitySource(SourceName);
        using var activity = source.StartActivity("original", SD.ActivityKind.Server);
        var span = tracer.InternalActiveScope.Span;
        activity.SetTag("operation.name", "Custom.Operation");
        activity.SetTag("resource.name", "custom resource");
        activity.SetTag("service.name", "custom-service");
        activity.SetTag("span.type", "custom-type");
        activity.SetTag("numbers", new[] { 1, 2 });
        activity.SetTag("booleans", new[] { false, true });
        activity.SetTag("empty", Array.Empty<string>());
        span.ActivityBackingStore.SetResourceAttribute("service.name", "resource-service");
        span.SetMetric("numbers.0", 99);
        activity.Stop();

        span.OperationName.Should().Be("custom.operation");
        span.ResourceName.Should().Be("custom resource");
        span.ServiceName.Should().Be("custom-service");
        span.Type.Should().Be("custom-type");
        activity.GetTagItem("service.name").Should().Be("custom-service");
        activity.SetTag("numbers", new[] { 3, 4 });
        span.GetMetric("numbers.0").Should().Be(3);
        root.Close();

        var trace = (SpanCollection)writer.Invocations.Single(i => i.Method.Name == nameof(IAgentWriter.WriteTrace)).Arguments[0];
        var bytes = MessagePackSerializer.Serialize(new TraceChunkModel(trace), SpanFormatterResolver.Instance);
        var exported = global::MessagePack.MessagePackSerializer.Deserialize<MockSpan[]>(bytes).Single(s => s.SpanId == span.SpanId);
        exported.Metrics["numbers.0"].Should().Be(3);
        exported.Metrics["numbers.1"].Should().Be(4);
        exported.GetTag("booleans.0").Should().Be("false");
        exported.GetTag("booleans.1").Should().Be("true");
        exported.GetTag("empty").Should().Be("[]");
        exported.Tags.Should().NotContainKey("operation.name");
        exported.GetTag("service.name").Should().Be("resource-service");
    }

    [Fact]
    public async Task SpecializedBridgeReadsLiveActivityTagsForOperationMetadata()
    {
        var settings = new TracerSettings();
        settings.ExperimentalFeaturesEnabled.Add(ActivityBackingStore.FeatureName);
        await using var tracer = TracerHelper.CreateWithFakeAgent(settings);
        Tracer.UnsafeSetTracerInstance(tracer);
        using var bridge = Listen(new OpenTelemetryTags(), IntegrationId.Quartz);
        using var source = new SD.ActivitySource(SourceName);
        var activity = source.StartActivity("request", SD.ActivityKind.Server);
        var span = tracer.InternalActiveScope.Span;
        span.Should().BeOfType<ActivityBackedSpan>();
        activity.SetTag("http.request.method", "GET");

        activity.Stop();

        span.OperationName.Should().Be("http.server.request");
        span.GetTag("http.request.method").Should().Be("GET");
    }

    [Fact]
    public async Task AbandonedAdoptedActivityCanBeCollectedAndReconciled()
    {
        var settings = new TracerSettings();
        settings.ExperimentalFeaturesEnabled.Add(ActivityBackingStore.FeatureName);
        await using var tracer = TracerHelper.CreateWithFakeAgent(settings);
        Tracer.UnsafeSetTracerInstance(tracer);
        using var bridge = Listen();
        using var source = new SD.ActivitySource(SourceName);
        var mapping = AbandonActivity(source, tracer);
        for (var i = 0; i < 3; i++)
        {
            GC.Collect();
            GC.WaitForPendingFinalizers();
        }

        mapping.Activity.TryGetTarget(out _).Should().BeFalse();
        var result = ActivityHandlerCommon.ReconcileSweepCore(ActivityHandlerCommon.ActivityMappingById, DateTime.MaxValue);
        result.GcCollected.Should().BeGreaterThan(0);
        mapping.Scope.Span.IsFinished.Should().BeTrue();
        mapping.Scope.Span.GetTag("closed_reason").Should().Be("garbage_collected");
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static ActivityMapping AbandonActivity(SD.ActivitySource source, Tracer tracer)
    {
        var activity = source.StartActivity("abandoned");
        var scope = tracer.InternalActiveScope;
        scope.Span.Should().BeOfType<ActivityBackedSpan>();
        activity.AddEvent(new SD.ActivityEvent("event"));
        scope.Span.SpanEvents.Should().ContainSingle();
        var mapping = ActivityHandlerCommon.ActivityMappingById[new ActivityKey(activity.TraceId.ToHexString(), activity.SpanId.ToHexString())];
        SD.Activity.Current = null;
        scope.Close();
        return mapping;
    }

    private static SD.ActivityListener Listen(OpenTelemetryTags tags = null, IntegrationId integrationId = IntegrationId.OpenTelemetry)
    {
        var listener = new SD.ActivityListener
        {
            ShouldListenTo = source => source.Name == SourceName,
            Sample = (ref SD.ActivityCreationOptions<SD.ActivityContext> _) => SD.ActivitySamplingResult.AllDataAndRecorded,
            ActivityStarted = activity => ActivityHandlerCommon.ActivityStarted(integrationId, SourceName, activity.DuckCast<IActivity6>(), tags, out _),
            ActivityStopped = activity => ActivityHandlerCommon.ActivityStopped(SourceName, activity.DuckCast<IActivity6>()),
        };
        SD.ActivitySource.AddActivityListener(listener);
        return listener;
    }
}

#endif
