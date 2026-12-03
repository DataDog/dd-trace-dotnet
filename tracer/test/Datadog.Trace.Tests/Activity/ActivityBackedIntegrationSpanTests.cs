// <copyright file="ActivityBackedIntegrationSpanTests.cs" company="Datadog">
// Unless explicitly stated otherwise all files in this repository are licensed under the Apache 2 License.
// This product includes software developed at Datadog (https://www.datadoghq.com/). Copyright 2017 Datadog, Inc.
// </copyright>

#if NET6_0_OR_GREATER

using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using Datadog.Trace.Activity;
using Datadog.Trace.Agent;
using Datadog.Trace.Agent.MessagePack;
using Datadog.Trace.ClrProfiler;
using Datadog.Trace.Configuration;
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

[Collection(nameof(ActivityTestsCollection))]
public class ActivityBackedIntegrationSpanTests
{
    [Theory]
    [CombinatorialData]
    public async Task TypedIntegrationSpansPublishActivitiesAndRetainTheirTags(bool enabled, bool server)
    {
        var settings = new TracerSettings();
        if (enabled)
        {
            settings.ExperimentalFeaturesEnabled.Add(ActivityBackingStore.FeatureName);
        }

        var writer = new Mock<IAgentWriter>();
        await using var tracer = TracerHelper.Create(settings, writer.Object);
        var activities = new List<SD.Activity>();
        using var listener = Listen(activities);
        ITags tags = server ? new WebTags { HttpMethod = "GET" } : new HttpTags { HttpMethod = "GET" };
        var previous = SD.Activity.Current;
        var scope = tracer.StartActiveInternal("integration", tags: tags);
        scope.Span.Tags.Should().BeSameAs(tags);
        if (enabled)
        {
            scope.Span.Should().BeOfType<ActivityBackedSpan>();
            activities.Should().ContainSingle();
            activities[0].Should().BeSameAs(SD.Activity.Current);
            activities[0].Kind.Should().Be(server ? SD.ActivityKind.Server : SD.ActivityKind.Client);
            scope.Span.GetTag("lab.processor.start").Should().Be("started");
            scope.Span.Context.RawSpanId.Should().Be(activities[0].SpanId.ToHexString());
        }
        else
        {
            activities.Should().BeEmpty();
            scope.Span.ActivityBackingStore.Should().BeNull();
        }

        scope.Span.SetTag("http.status_code", "201");
        ((IHasStatusCode)tags).HttpStatusCode.Should().Be(201);
        ((IHasStatusCode)tags).HttpStatusCode = 202;
        scope.Span.SetMetric("metric", 1.5);
        scope.Span.SetMetaStruct("structured", [0x80]);
        scope.Close();
        SD.Activity.Current.Should().BeSameAs(previous);
        var trace = (SpanCollection)writer.Invocations.Single(i => i.Method.Name == nameof(IAgentWriter.WriteTrace)).Arguments[0];
        var bytes = MessagePackSerializer.Serialize(new TraceChunkModel(trace), SpanFormatterResolver.Instance);
        var exported = global::MessagePack.MessagePackSerializer.Deserialize<MockSpan[]>(bytes).Should().ContainSingle().Which;
        exported.GetTag("http.method").Should().Be("GET");
        exported.GetTag("http.status_code").Should().Be("202");
        exported.GetTag("lab.processor.start").Should().Be(enabled ? "started" : null);
        exported.GetTag("lab.processor.end").Should().Be(enabled ? "ended" : null);
        exported.Metrics["metric"].Should().Be(1.5);
        exported.MetaStruct["structured"].Should().Equal(0x80);
    }

    [Fact]
    public async Task ExplicitIdentityServiceAndLinksArePreserved()
    {
        var settings = new TracerSettings();
        settings.ExperimentalFeaturesEnabled.Add(ActivityBackingStore.FeatureName);
        await using var tracer = TracerHelper.Create(settings);
        var activities = new List<SD.Activity>();
        var sampledTraceIds = new List<string>();
        var startedSpanIds = new List<string>();
        using var listener = Listen(activities, sampledTraceIds, startedSpanIds);
        var traceId = new TraceId(0x1234, 0x5678);
        const ulong spanId = 0x123456789abcdef0;
        var link = new SpanLink(new SpanContext(1, 2));
        using var span = tracer.StartSpan("explicit", serviceName: "explicit-service", serviceNameSource: "explicit-source", traceId: traceId, spanId: spanId, links: [link]);

        activities.Should().ContainSingle();
        activities[0].TraceId.ToHexString().Should().Be(span.Context.RawTraceId);
        activities[0].SpanId.ToHexString().Should().Be(span.Context.RawSpanId);
        activities[0].ParentSpanId.Should().Be(default(SD.ActivitySpanId));
        sampledTraceIds.Should().ContainSingle().Which.Should().Be(activities[0].TraceId.ToHexString());
        span.TraceId128.Should().Be(traceId);
        span.SpanId.Should().Be(spanId);
        startedSpanIds.Should().ContainSingle().Which.Should().Be(span.Context.RawSpanId);
        span.ServiceName.Should().Be("explicit-service");
        span.Context.ServiceNameSource.Should().Be("explicit-source");
        span.SpanLinks.Should().ContainSingle().Which.Should().BeSameAs(link);
    }

    [Theory]
    [CombinatorialData]
    public async Task ReservingHttpContextDoesNotStartAnUnfinishedActivity(bool hasParent)
    {
        var settings = new TracerSettings();
        settings.ExperimentalFeaturesEnabled.Add(ActivityBackingStore.FeatureName);
        await using var tracer = TracerHelper.Create(settings);
        using var parent = hasParent ? tracer.StartActiveInternal("parent") : null;
        var previous = SD.Activity.Current;
        var activities = new List<SD.Activity>();
        var startedIds = new List<string>();
        using var listener = Listen(activities, startedSpanIds: startedIds);
        var uri = new Uri("http://localhost/downstream/1");
        var reserved = ScopeFactory.CreateOutboundHttpContext(tracer, uri, IntegrationId.HttpMessageHandler);
        activities.Should().BeEmpty();

        using var scope = ScopeFactory.CreateOutboundHttpScope(tracer, "GET", uri, IntegrationId.HttpMessageHandler, out _, reserved.TraceId128, reserved.SpanId);
        activities.Should().ContainSingle();
        startedIds.Should().ContainSingle().Which.Should().Be(reserved.RawSpanId);
        scope.Span.TraceId128.Should().Be(reserved.TraceId128);
        scope.Span.Context.ParentId.Should().Be(parent?.Span.SpanId ?? 0);
        scope.Close();
        activities[0].GetTagItem("lab.processor.end").Should().Be("ended");
        SD.Activity.Current.Should().BeSameAs(previous);
    }

    private static SD.ActivityListener Listen(List<SD.Activity> activities, List<string> sampledTraceIds = null, List<string> startedSpanIds = null)
    {
        var listener = new SD.ActivityListener
        {
            ShouldListenTo = source => source.Name == ActivityBackingStore.SourceName,
            Sample = (ref SD.ActivityCreationOptions<SD.ActivityContext> options) =>
            {
                sampledTraceIds?.Add(options.TraceId.ToHexString());
                return SD.ActivitySamplingResult.AllDataAndRecorded;
            },
            ActivityStarted = activity =>
            {
                activities.Add(activity);
                startedSpanIds?.Add(activity.SpanId.ToHexString());
                activity.SetTag("lab.processor.start", "started");
            },
            ActivityStopped = activity => activity.SetTag("lab.processor.end", "ended"),
        };
        SD.ActivitySource.AddActivityListener(listener);
        return listener;
    }
}

#endif
