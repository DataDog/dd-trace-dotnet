// <copyright file="ActivityBackedIntegrationSpanTests.cs" company="Datadog">
// Unless explicitly stated otherwise all files in this repository are licensed under the Apache 2 License.
// This product includes software developed at Datadog (https://www.datadoghq.com/). Copyright 2017 Datadog, Inc.
// </copyright>

#nullable enable

using System;
using System.Collections.Generic;
using System.Collections.Specialized;
using System.Linq;
using System.Reflection;
using System.Threading;
using System.Threading.Tasks;
using Datadog.Trace.Activity;
using Datadog.Trace.Activity.DuckTypes;
using Datadog.Trace.Agent;
using Datadog.Trace.Agent.MessagePack;
using Datadog.Trace.ClrProfiler;
using Datadog.Trace.Configuration;
using Datadog.Trace.DuckTyping;
using Datadog.Trace.OpenTelemetry.Traces;
using Datadog.Trace.Tagging;
using Datadog.Trace.TestHelpers;
using Datadog.Trace.TestHelpers.TestTracer;
using Datadog.Trace.Vendors.MessagePack;
using FluentAssertions;
using Moq;
using OpenTelemetry.Proto.Collector.Trace.V1;
using OpenTelemetry.Proto.Common.V1;
using Xunit;
using SD = System.Diagnostics;

namespace Datadog.Trace.Tests.Activity
{
    [Collection(nameof(ActivityTestsCollection))]
    public class ActivityBackedIntegrationSpanTests
    {
#if !NET6_0_OR_GREATER
        [Fact]
        public async Task FlagOn_WithoutDiagnosticSource6_IntegrationSpanAndReservedSpanIdFallBackCleanly()
        {
            await using var tracer = CreateActivityBackedTracer();
            var explicitTraceId = new TraceId(0x0102030405060708UL, 0x1112131415161718UL);
            const ulong reservedSpanId = 0x123456789ABCDEF0UL;
            var httpTags = new HttpTags { HttpMethod = "GET" };

            var span = tracer.StartSpan("http.request", tags: httpTags, traceId: explicitTraceId, spanId: reservedSpanId);
            try
            {
                span.ActivityBackingStore.Should().BeNull();
                span.Tags.Should().BeSameAs(httpTags);
                span.TagStorage.Should().BeSameAs(httpTags);
                span.TraceId128.Should().Be(explicitTraceId);
                span.SpanId.Should().Be(reservedSpanId);
            }
            finally
            {
                span.Finish();
            }
        }
#endif

#if NET6_0_OR_GREATER
        [Theory]
        [CombinatorialData]
        public async Task TypedIntegrationSpansPublishActivitiesAndRetainTheirTags(bool enabled, bool server)
        {
            var settings = CreateSettings(enabled);
            var writer = new Mock<IAgentWriter>();
            await using var tracer = TracerHelper.Create(settings, writer.Object);

            var activities = new List<SD.Activity>();
            using var listener = Listen(activities);

            ITags tags = server ? new WebTags { HttpMethod = "GET" } : new HttpTags { HttpMethod = "GET" };
            var previous = SD.Activity.Current;
            try
            {
                using var scope = tracer.StartActiveInternal("integration", tags: tags);
                var span = scope.Span;
                span.Tags.Should().BeSameAs(tags);

                if (enabled)
                {
                    span.ActivityBackingStore.Should().NotBeNull();
                    span.TagStorage.Should().BeSameAs(span.ActivityBackingStore);
                    activities.Should().ContainSingle();
                    activities[0].Should().BeSameAs(SD.Activity.Current);
                    activities[0].Kind.Should().Be(server ? SD.ActivityKind.Server : SD.ActivityKind.Client);
                    span.GetTag("lab.processor.start").Should().Be("started");
                    span.Context.RawSpanId.Should().Be(activities[0].SpanId.ToHexString());
                }
                else
                {
                    activities.Should().BeEmpty();
                    span.ActivityBackingStore.Should().BeNull();
                    span.TagStorage.Should().BeSameAs(tags);
                }

                // Updating a generated typed property via span.SetTag keeps the concrete property authoritative
                // so subsequent direct property writes remain visible.
                span.SetTag("http.status_code", "201");
                ((IHasStatusCode)tags).HttpStatusCode.Should().Be(201);
                ((IHasStatusCode)tags).HttpStatusCode = 202;
                span.GetTag("http.status_code").Should().Be("202");

                // Additional tags mirror to the Activity and support removal.
                span.SetTag("custom.extra", "v1");
                span.SetTag("custom.removed", "temp");
                span.SetTag("custom.removed", null);

                if (enabled)
                {
                    activities[0].GetTagItem("http.status_code").Should().BeNull();
                    activities[0].GetTagItem("custom.extra").Should().Be("v1");
                    activities[0].GetTagItem("custom.removed").Should().BeNull();
                }

                span.SetMetric("metric", 1.5);
                span.GetMetric("metric").Should().Be(1.5);
                span.SetMetaStruct("structured", [0x80]);
                span.TagStorage.HasMetaStruct().Should().BeTrue();

                var spanString = span.ToString();
                spanString.Should().Contain("http.method (tag):GET");
                spanString.Should().Contain("http.status_code (tag):202");
                spanString.Should().Contain("metric (metric):1.5");
            }
            finally
            {
                SD.Activity.Current.Should().BeSameAs(previous);
            }

            var trace = (SpanCollection)writer.Invocations.Single(i => i.Method.Name == nameof(IAgentWriter.WriteTrace)).Arguments[0];
            var bytes = MessagePackSerializer.Serialize(new TraceChunkModel(trace), SpanFormatterResolver.Instance);
            var exported = global::MessagePack.MessagePackSerializer.Deserialize<MockSpan[]>(bytes).Should().ContainSingle().Which;

            exported.GetTag("http.method").Should().Be("GET");
            exported.GetTag("http.status_code").Should().Be("202");
            exported.GetTag("custom.extra").Should().Be("v1");
            exported.GetTag("custom.removed").Should().BeNull();
            exported.GetTag("lab.processor.start").Should().Be(enabled ? "started" : null);
            exported.GetTag("lab.processor.end").Should().Be(enabled ? "ended" : null);
            exported.Metrics["metric"].Should().Be(1.5);
            exported.MetaStruct["structured"].Should().Equal(0x80);
        }

        [Fact]
        public async Task ActivityAttributesTakePrecedenceOverIntegrationTagsWithoutDuplicates()
        {
            await using var tracer = CreateActivityBackedTracer();
            var httpTags = new HttpTags
            {
                HttpMethod = "GET",
                HttpUrl = "https://example.test/items",
                HttpStatusCode = 200,
            };

            var span = tracer.StartSpan("http.request", tags: httpTags);
            try
            {
                span.ActivityBackingStore.Should().NotBeNull();
                span.Tags.Should().BeSameAs(httpTags);
                var activity = (SD.Activity)span.ActivityBackingStore!.ActivityObject!;

                // Activity attributes (both string and integer values) take precedence over typed integration tags.
                activity.SetTag("http.method", "POST");
                activity.SetTag("http.status_code", 204);
                activity.SetTag("http.response.status_code", 204);
                activity.SetTag("activity.only", "from-activity");

                span.GetTag("http.method").Should().Be("POST");
                span.GetTag("http.status_code").Should().Be("204");
                span.GetTag("http.response.status_code").Should().Be("204");
                span.GetTag("http.url").Should().Be("https://example.test/items");
                span.GetTag("activity.only").Should().Be("from-activity");

                // Underlying concrete HttpTags remains intact for integration code.
                httpTags.HttpMethod.Should().Be("GET");
                httpTags.HttpStatusCode.Should().Be(200);

                // Integer Activity overrides must flow through IItemProcessor<int> (e.g. OTLP int attributes),
                // not be stringified into IItemProcessor<string>.
                var collector = new TagCollector([], []);
                span.TagStorage.EnumerateTags(ref collector, openTelemetrySemanticsEnabled: false);
                collector.StringTags.Where(kv => kv.Key == "http.method").Should().ContainSingle().Which.Value.Should().Be("POST");
                collector.StringTags.Where(kv => kv.Key == "http.url").Should().ContainSingle().Which.Value.Should().Be("https://example.test/items");
                collector.StringTags.Where(kv => kv.Key == "activity.only").Should().ContainSingle().Which.Value.Should().Be("from-activity");
                collector.StringTags.Should().NotContain(kv => kv.Key == "http.status_code");
                collector.StringTags.Should().NotContain(kv => kv.Key == "http.response.status_code");
                collector.IntTags.Where(kv => kv.Key == "http.status_code").Should().ContainSingle().Which.Value.Should().Be(204);
                collector.IntTags.Where(kv => kv.Key == "http.response.status_code").Should().ContainSingle().Which.Value.Should().Be(204);

                // A Datadog SetTag on a typed property clears the stale Activity override so direct property updates win again.
                span.SetTag("http.status_code", "201");
                activity.GetTagItem("http.status_code").Should().BeNull();
                httpTags.HttpStatusCode.Should().Be(201);
                httpTags.HttpStatusCode = 202;
                span.GetTag("http.status_code").Should().Be("202");
            }
            finally
            {
                span.Finish(TimeSpan.FromMilliseconds(10));
            }

            var exported = SerializeSingleSpan(span);
            exported.Tags["http.method"].Should().Be("POST");
            exported.Tags["http.status_code"].Should().Be("202");
            exported.Tags["http.url"].Should().Be("https://example.test/items");
            exported.Tags["activity.only"].Should().Be("from-activity");
        }

        [Fact]
        public async Task OtlpSerialization_ActivityIntOverride_EmitsSingleIntValueAttribute()
        {
            await using var tracer = CreateActivityBackedTracer(
                new NameValueCollection
                {
                    { ConfigurationKeys.OpenTelemetry.OtelSemanticsEnabled, "1" },
                });

            var previous = SD.Activity.Current;
            try
            {
                var httpTags = new HttpTags
                {
                    HttpMethod = "GET",
                    HttpUrl = "https://example.test/otlp-int",
                    HttpStatusCode = 200,
                };

                var span = tracer.StartSpan("http.request", tags: httpTags);
                try
                {
                    span.OpenTelemetrySemanticsEnabled.Should().BeTrue();
                    span.ActivityBackingStore.Should().NotBeNull();
                    var activity = (SD.Activity)span.ActivityBackingStore!.ActivityObject!;

                    // Override the typed int HttpStatusCode (200) via the Activity using the OTel attribute key.
                    activity.SetTag(Tags.HttpResponseStatusCode, 204);
                }
                finally
                {
                    span.Finish();
                }

                var chunk = new TraceChunkModel(new SpanCollection([span]));
                var serializer = new OtlpTracesProtobufSerializer();
                var buffer = new byte[64 * 1024];
                var written = serializer.SerializeSpans(ref buffer, 0, chunk, spanBufferOffset: 0, maxSize: buffer.Length);
                written.Should().BeGreaterThan(0);
                serializer.FinishBody(ref buffer, written, maxSize: buffer.Length);

                var request = ExportTraceServiceRequest.Parser.ParseFrom(buffer, 0, written);
                var otlpSpan = request.ResourceSpans.Should().ContainSingle().Subject
                    .ScopeSpans.Should().ContainSingle().Subject
                    .Spans.Should().ContainSingle().Subject;

                var statusAttribute = otlpSpan.Attributes
                    .Where(a => a.Key == Tags.HttpResponseStatusCode)
                    .Should().ContainSingle().Subject;
                statusAttribute.Value.ValueCase.Should().Be(AnyValue.ValueOneofCase.IntValue);
                statusAttribute.Value.IntValue.Should().Be(204);
            }
            finally
            {
                SD.Activity.Current = previous;
            }
        }

        [Fact]
        public async Task ExplicitIdentityServiceAndLinksArePreservedAndVisibleInCallbacks()
        {
            await using var tracer = CreateActivityBackedTracer();
            var activities = new List<SD.Activity>();
            var sampledTraceIds = new List<string>();
            var startedSpanIds = new List<string>();
            var startedIds = new List<string>();
            var startedCurrentMatches = new List<bool>();
            var startedStartTimes = new List<DateTime>();
            var startedKinds = new List<SD.ActivityKind>();

            using var listener = new SD.ActivityListener
            {
                ShouldListenTo = source => source.Name == ActivityBackingStore.SourceName,
                Sample = (ref SD.ActivityCreationOptions<SD.ActivityContext> options) =>
                {
                    sampledTraceIds.Add(options.TraceId.ToHexString());
                    return SD.ActivitySamplingResult.AllDataAndRecorded;
                },
                ActivityStarted = activity =>
                {
                    activities.Add(activity);
                    startedSpanIds.Add(activity.SpanId.ToHexString());
                    startedIds.Add(activity.Id ?? string.Empty);
                    startedCurrentMatches.Add(ReferenceEquals(SD.Activity.Current, activity));
                    startedStartTimes.Add(activity.StartTimeUtc);
                    startedKinds.Add(activity.Kind);
                    activity.SetTag("lab.processor.start", "started");
                },
                ActivityStopped = activity => activity.SetTag("lab.processor.end", "ended"),
            };
            SD.ActivitySource.AddActivityListener(listener);

            var traceId = new TraceId(0x1234UL, 0x5678UL);
            const ulong spanId = 0x123456789ABCDEF0UL;
            var explicitStartTime = new DateTimeOffset(2025, 2, 3, 4, 5, 6, TimeSpan.Zero);
            var link = new SpanLink(new SpanContext(1, 2));
            var httpTags = new HttpTags { HttpMethod = "GET" };

            var previous = SD.Activity.Current;
            using var unrelatedAmbient = new SD.Activity("unrelated.ambient").Start();
            try
            {
                using var span = tracer.StartSpan(
                    "explicit",
                    tags: httpTags,
                    serviceName: "explicit-service",
                    serviceNameSource: "explicit-source",
                    startTime: explicitStartTime,
                    traceId: traceId,
                    spanId: spanId,
                    links: [link]);

                // Unrelated ambient Activity must not clobber explicit root trace ID and must remain current.
                SD.Activity.Current.Should().BeSameAs(unrelatedAmbient);

                activities.Should().ContainSingle();
                activities[0].TraceId.ToHexString().Should().Be(span.Context.RawTraceId);
                activities[0].SpanId.ToHexString().Should().Be(span.Context.RawSpanId);
                activities[0].ParentSpanId.Should().Be(default(SD.ActivitySpanId));
                sampledTraceIds.Should().ContainSingle().Which.Should().Be(activities[0].TraceId.ToHexString());

                startedSpanIds.Should().ContainSingle().Which.Should().Be(span.Context.RawSpanId);
                startedIds.Should().ContainSingle().Which.Should().Contain($"-{span.Context.RawSpanId}-");
                startedCurrentMatches.Should().ContainSingle().Which.Should().BeTrue();
                startedStartTimes.Should().ContainSingle().Which.Should().Be(explicitStartTime.UtcDateTime);
                startedKinds.Should().ContainSingle().Which.Should().Be(SD.ActivityKind.Client);

                span.TraceId128.Should().Be(traceId);
                span.SpanId.Should().Be(spanId);
                span.ServiceName.Should().Be("explicit-service");
                span.Context.ServiceNameSource.Should().Be("explicit-source");
                span.SpanLinks.Should().ContainSingle().Which.Should().BeSameAs(link);
            }
            finally
            {
                unrelatedAmbient.Stop();
                SD.Activity.Current = previous;
            }
        }

        [Theory]
        [CombinatorialData]
        public async Task ReservingHttpContextDoesNotStartAnUnfinishedActivity(bool hasParent)
        {
            await using var tracer = CreateActivityBackedTracer();
            var previous = SD.Activity.Current;
            try
            {
                SD.Activity.Current = null;
                using var parent = hasParent ? tracer.StartActiveInternal("parent") : null;
                var expectedRestore = SD.Activity.Current;

                var activities = new List<SD.Activity>();
                var startedIds = new List<string>();
                using var listener = Listen(activities, startedSpanIds: startedIds);

                var uri = new Uri("http://localhost/downstream/1");

                // Azure Functions tests in this assembly mutate the process-wide static
                // PlatformStrategy.ShouldSkipClientSpan callback to skip parentless outbound HTTP spans.
                // Exercise ScopeFactory when a parent scope is active, and exercise root (parentless)
                // reservation directly through Tracer.CreateReservedSpanContext.
                var reserved = hasParent
                    ? ScopeFactory.CreateOutboundHttpContext(tracer, uri, IntegrationId.HttpMessageHandler)
                    : tracer.CreateReservedSpanContext(serviceName: "downstream-http-client");
                reserved.Should().NotBeNull();
                activities.Should().BeEmpty();

                HttpTags? httpTags;
                Scope? scope;
                if (hasParent)
                {
                    scope = ScopeFactory.CreateOutboundHttpScope(tracer, "GET", uri, IntegrationId.HttpMessageHandler, out httpTags, reserved!.TraceId128, reserved.SpanId);
                }
                else
                {
                    httpTags = new HttpTags();
                    var span = tracer.StartSpan("http.request", tags: httpTags, traceId: reserved!.TraceId128, spanId: reserved.SpanId);
                    scope = tracer.ActivateSpan(span);
                }

                using (scope)
                {
                    scope.Should().NotBeNull();
                    scope!.Span.Tags.Should().BeSameAs(httpTags);
                    scope.Span.ActivityBackingStore.Should().NotBeNull();

                    activities.Should().ContainSingle();
                    activities[0].Kind.Should().Be(SD.ActivityKind.Client);
                    activities[0].Id.Should().Contain($"-{reserved.RawSpanId}-");
                    startedIds.Should().ContainSingle().Which.Should().Be(reserved.RawSpanId);
                    scope.Span.TraceId128.Should().Be(reserved.TraceId128);
                    scope.Span.SpanId.Should().Be(reserved.SpanId);
                    scope.Span.Context.ParentId.Should().Be(parent?.Span.SpanId);
                }

                activities[0].GetTagItem("lab.processor.end").Should().Be("ended");
                SD.Activity.Current.Should().BeSameAs(expectedRestore);
            }
            finally
            {
                SD.Activity.Current = previous;
            }
        }

        [Fact]
        public async Task MetricsAndMetaStructDelegation_DeduplicatesShadowedBaseMetrics()
        {
            await using var tracer = CreateActivityBackedTracer();
            var span = tracer.StartSpan("metrics.delegation");
            try
            {
                span.ActivityBackingStore.Should().NotBeNull();

                // Write metrics onto ActivityBackingStore base storage before attaching integration tags.
                span.SetMetric("shared.metric", 1.0);
                span.SetMetric("base.only", 2.0);

                var integrationTags = new HttpTags();
                span.Tags = integrationTags;
                span.ActivityBackingStore!.IntegrationTags.Should().BeSameAs(integrationTags);

                // Override shared.metric and add integration-only metric + metaStruct.
                span.SetMetric("shared.metric", 9.5);
                span.SetMetric("integration.only", 3.25);
                span.SetMetaStruct("ms.key", [1, 2, 3]);

                span.GetMetric("shared.metric").Should().Be(9.5);
                span.GetMetric("base.only").Should().Be(2.0);
                span.GetMetric("integration.only").Should().Be(3.25);
                span.TagStorage.HasMetaStruct().Should().BeTrue();

                var metrics = new MetricCollector([]);
                span.TagStorage.EnumerateMetrics(ref metrics);
                metrics.Metrics.Where(kv => kv.Key == "shared.metric").Should().ContainSingle().Which.Value.Should().Be(9.5);
                metrics.Metrics.Where(kv => kv.Key == "base.only").Should().ContainSingle().Which.Value.Should().Be(2.0);
                metrics.Metrics.Where(kv => kv.Key == "integration.only").Should().ContainSingle().Which.Value.Should().Be(3.25);

                // Clearing a shadowed metric removes it from both IntegrationTags and base.
                span.SetMetric("shared.metric", null);
                span.GetMetric("shared.metric").Should().BeNull();
            }
            finally
            {
                span.Finish();
            }
        }

        [Fact]
        public void ReservedSpanIdStarter_TryCreate_FallsBackCleanlyWhenMembersAreMissingOrIncompatible()
        {
            using var realSource = new SD.ActivitySource("Datadog.Trace.Test.ReservedProbe");
            var realProbe = new SD.Activity("probe");
            var activitySourceType = typeof(SD.ActivitySource);
            var activityKindType = typeof(SD.ActivityKind);
            var activityContextType = typeof(SD.ActivityContext);
            var activityLinkType = typeof(SD.ActivityLink);
            var activityIdFormatType = typeof(SD.ActivityIdFormat);

            // Baseline succeeds with real DiagnosticSource types.
            ActivityBackedReservedSpanIdStarter.TryCreate(
                realSource,
                realProbe,
                activitySourceType,
                activityKindType,
                activityContextType,
                activityLinkType,
                activityIdFormatType).Should().NotBeNull();

            // Missing ActivityIdFormat type.
            ActivityBackedReservedSpanIdStarter.TryCreate(
                realSource,
                realProbe,
                activitySourceType,
                activityKindType,
                activityContextType,
                activityLinkType,
                activityIdFormatType: null).Should().BeNull();

            // Missing probe Activity instance.
            ActivityBackedReservedSpanIdStarter.TryCreate(
                realSource,
                probeActivity: null,
                activitySourceType,
                activityKindType,
                activityContextType,
                activityLinkType,
                activityIdFormatType).Should().BeNull();

            // Missing CreateActivity method on source type.
            ActivityBackedReservedSpanIdStarter.TryCreate(
                realSource,
                realProbe,
                activitySourceType: typeof(object),
                activityKindType,
                activityContextType,
                activityLinkType,
                activityIdFormatType).Should().BeNull();

            // Incompatible ActivitySource instance missing NotifyActivityStart.
            ActivityBackedReservedSpanIdStarter.TryCreate(
                source: new object(),
                realProbe,
                activitySourceType,
                activityKindType,
                activityContextType,
                activityLinkType,
                activityIdFormatType).Should().BeNull();

            // Incompatible Activity probe missing _previousActiveActivity / GenerateW3CId.
            ActivityBackedReservedSpanIdStarter.TryCreate(
                realSource,
                probeActivity: new object(),
                activitySourceType,
                activityKindType,
                activityContextType,
                activityLinkType,
                activityIdFormatType).Should().BeNull();
        }

        [Fact]
        public void ActivityBackedFactory_WhenReservedStarterUnavailable_FallsBackOnlyForReservedSpanId()
        {
            var previous = SD.Activity.Current;
            var startedActivities = new List<SD.Activity>();
            using var listener = Listen(startedActivities);
            try
            {
                SD.Activity.Current = null;

                var reservedStarted = ActivityBackedFactory.TryStartWithReservedStarter(
                    reservedSpanIdStarter: null,
                    operationName: "reserved.fallback",
                    tags: new HttpTags { HttpMethod = "GET" },
                    parent: null,
                    activeParent: null,
                    startTime: null,
                    explicitTraceId: default,
                    explicitSpanId: 0x123456789ABCDEF0UL,
                    traceId128BitGenerationEnabled: true,
                    out var fallbackStore,
                    out _,
                    out var fallbackTraceId,
                    out var fallbackSpanId,
                    out var fallbackRawTraceId,
                    out var fallbackRawSpanId);

                reservedStarted.Should().BeFalse();
                fallbackStore.Should().BeNull();
                fallbackTraceId.Should().Be(default(TraceId));
                fallbackSpanId.Should().Be(0UL);
                fallbackRawTraceId.Should().BeNull();
                fallbackRawSpanId.Should().BeNull();
                startedActivities.Should().BeEmpty();
                SD.Activity.Current.Should().BeNull();

                // Non-reserved spanId == 0 still succeeds even when the reserved-ID starter is unavailable.
                var normalStarted = ActivityBackedFactory.TryStartWithReservedStarter(
                    reservedSpanIdStarter: null,
                    operationName: "normal.still.works",
                    tags: new HttpTags { HttpMethod = "GET" },
                    parent: null,
                    activeParent: null,
                    startTime: null,
                    explicitTraceId: default,
                    explicitSpanId: 0UL,
                    traceId128BitGenerationEnabled: true,
                    out var normalStore,
                    out _,
                    out var normalTraceId,
                    out var normalSpanId,
                    out _,
                    out _);

                try
                {
                    normalStarted.Should().BeTrue();
                    normalStore.Should().NotBeNull();
                    normalTraceId.Should().NotBe(TraceId.Zero);
                    normalSpanId.Should().NotBe(0UL);
                    startedActivities.Should().ContainSingle();
                }
                finally
                {
                    normalStore?.Finish(TimeSpan.FromMilliseconds(1));
                }
            }
            finally
            {
                SD.Activity.Current = previous;
            }
        }

        [Fact]
        public async Task ReservedStartFailureBeforeNotifyActivityStart_RestoresCurrentWithoutNotificationsAndFallsBack()
        {
            await using var tracer = CreateActivityBackedTracer();
            var startedCount = 0;
            var stoppedCount = 0;
            using var listener = new SD.ActivityListener
            {
                ShouldListenTo = source => source.Name == ActivityBackingStore.SourceName,
                Sample = (ref SD.ActivityCreationOptions<SD.ActivityContext> _) => throw new InvalidOperationException("Simulated sampler failure before NotifyActivityStart"),
                ActivityStarted = _ => Interlocked.Increment(ref startedCount),
                ActivityStopped = _ => Interlocked.Increment(ref stoppedCount),
            };
            SD.ActivitySource.AddActivityListener(listener);

            var previous = SD.Activity.Current;
            using var original = new SD.Activity("original.current").Start();
            try
            {
                const ulong reservedSpanId = 0x1122334455667788UL;
                var httpTags = new HttpTags { HttpMethod = "GET" };

                var span = tracer.StartSpan("reserved.pre_start_fail", tags: httpTags, spanId: reservedSpanId);
                try
                {
                    span.ActivityBackingStore.Should().BeNull();
                    span.SpanId.Should().Be(reservedSpanId);
                    span.Tags.Should().BeSameAs(httpTags);
                    span.TagStorage.Should().BeSameAs(httpTags);
                    SD.Activity.Current.Should().BeSameAs(original);
                    startedCount.Should().Be(0);
                    stoppedCount.Should().Be(0);
                }
                finally
                {
                    span.Finish();
                }
            }
            finally
            {
                original.Stop();
                SD.Activity.Current = previous;
            }
        }

#if NET7_0_OR_GREATER
        [Fact]
        public async Task ReservedStartFailure_WhenCurrentChangedThrowsDuringRestore_StillReturnsFallbackSpan()
        {
            await using var tracer = CreateActivityBackedTracer();
            var startedCount = 0;
            var stoppedCount = 0;
            using var listener = new SD.ActivityListener
            {
                ShouldListenTo = source => source.Name == ActivityBackingStore.SourceName,
                Sample = (ref SD.ActivityCreationOptions<SD.ActivityContext> _) => throw new InvalidOperationException("Simulated sampler failure"),
                ActivityStarted = _ => Interlocked.Increment(ref startedCount),
                ActivityStopped = _ => Interlocked.Increment(ref stoppedCount),
            };
            SD.ActivitySource.AddActivityListener(listener);

            var previous = SD.Activity.Current;
            using var original = new SD.Activity("original.current.throwing").Start();
            var throwOnRestore = false;
            var restoreCallbackCount = 0;

            void OnCurrentChanged(object? sender, SD.ActivityChangedEventArgs args)
            {
                if (throwOnRestore && ReferenceEquals(args.Current, original))
                {
                    Interlocked.Increment(ref restoreCallbackCount);
                    throw new InvalidOperationException("Simulated CurrentChanged failure during restore");
                }
            }

            SD.Activity.CurrentChanged += OnCurrentChanged;
            try
            {
                throwOnRestore = true;
                const ulong reservedSpanId = 0x2233445566778899UL;
                var httpTags = new HttpTags { HttpMethod = "POST" };

                var span = tracer.StartSpan("reserved.restore_throws", tags: httpTags, spanId: reservedSpanId);
                try
                {
                    span.ActivityBackingStore.Should().BeNull();
                    span.SpanId.Should().Be(reservedSpanId);
                    span.Tags.Should().BeSameAs(httpTags);
                    span.TagStorage.Should().BeSameAs(httpTags);
                    restoreCallbackCount.Should().Be(1);
                    SD.Activity.Current.Should().BeSameAs(original);
                    startedCount.Should().Be(0);
                    stoppedCount.Should().Be(0);
                }
                finally
                {
                    span.Finish();
                }
            }
            finally
            {
                throwOnRestore = false;
                SD.Activity.CurrentChanged -= OnCurrentChanged;
                original.Stop();
                SD.Activity.Current = previous;
            }
        }
#endif

        [Fact]
        public void ReservedStart_MismatchedTraceId_FailsBeforeNotifyingListenersAndRestoresCurrent()
        {
            const string sourceName = "Datadog.Trace.Test.MismatchedIdentity";
            using var testSource = new SD.ActivitySource(sourceName);
            var startedCount = 0;
            var stoppedCount = 0;
            using var listener = new SD.ActivityListener
            {
                ShouldListenTo = source => source.Name == sourceName,
                Sample = (ref SD.ActivityCreationOptions<SD.ActivityContext> _) => SD.ActivitySamplingResult.AllDataAndRecorded,
                ActivityStarted = _ => Interlocked.Increment(ref startedCount),
                ActivityStopped = _ => Interlocked.Increment(ref stoppedCount),
            };
            SD.ActivitySource.AddActivityListener(listener);

            var sourceStart = testSource.DuckCast<IActivitySourceStart>();
            var starter = new ActivityBackedReservedSpanIdStarter(
                createActivity: (_, operationName, activityKind, _, _, _, _) => testSource.CreateActivity(operationName, (SD.ActivityKind)activityKind),
                sourceStart: sourceStart);

            var previous = SD.Activity.Current;
            using var original = new SD.Activity("original.before.mismatch").Start();
            try
            {
                var requestedTraceId = new TraceId(0x0102030405060708UL, 0x1112131415161718UL);
                const ulong reservedSpanId = 0x33445566778899AAUL;

                var started = ActivityBackedFactory.TryStartWithReservedStarter(
                    starter,
                    operationName: "mismatched.trace",
                    tags: new HttpTags { HttpMethod = "GET" },
                    parent: null,
                    activeParent: null,
                    startTime: null,
                    explicitTraceId: requestedTraceId,
                    explicitSpanId: reservedSpanId,
                    traceId128BitGenerationEnabled: true,
                    out var backingStore,
                    out _,
                    out var traceId,
                    out var spanId,
                    out var rawTraceId,
                    out var rawSpanId);

                started.Should().BeFalse();
                backingStore.Should().BeNull();
                traceId.Should().Be(default(TraceId));
                spanId.Should().Be(0UL);
                rawTraceId.Should().BeNull();
                rawSpanId.Should().BeNull();
                SD.Activity.Current.Should().BeSameAs(original);
                startedCount.Should().Be(0);
                stoppedCount.Should().Be(0);
            }
            finally
            {
                original.Stop();
                SD.Activity.Current = previous;
            }
        }

        [Fact]
        public void ReservedStart_Short16CharTraceId_FailsBeforeNotifyingListenersAndRestoresCurrent()
        {
            const string sourceName = "Datadog.Trace.Test.ShortTraceId";
            using var testSource = new SD.ActivitySource(sourceName);
            var startedCount = 0;
            var stoppedCount = 0;
            using var listener = new SD.ActivityListener
            {
                ShouldListenTo = source => source.Name == sourceName,
                Sample = (ref SD.ActivityCreationOptions<SD.ActivityContext> _) => SD.ActivitySamplingResult.AllDataAndRecorded,
                ActivityStarted = _ => Interlocked.Increment(ref startedCount),
                ActivityStopped = _ => Interlocked.Increment(ref stoppedCount),
            };
            SD.ActivitySource.AddActivityListener(listener);

            var traceIdField = typeof(SD.Activity).GetField("_traceId", BindingFlags.Instance | BindingFlags.NonPublic);
            traceIdField.Should().NotBeNull();

            const string shortTraceId = "0123456789abcdef";
            var requestedTraceId = new TraceId(0, 0x0123456789abcdefUL);
            const ulong reservedSpanId = 0x445566778899AABBUL;

            var sourceStart = testSource.DuckCast<IActivitySourceStart>();
            var starter = new ActivityBackedReservedSpanIdStarter(
                createActivity: (_, operationName, activityKind, _, _, _, _) =>
                {
                    var activity = testSource.CreateActivity(operationName, (SD.ActivityKind)activityKind);
                    activity.Should().NotBeNull();
                    traceIdField!.SetValue(activity, shortTraceId);
                    return activity;
                },
                sourceStart: sourceStart);

            var previous = SD.Activity.Current;
            using var original = new SD.Activity("original.before.short_trace").Start();
            try
            {
                var started = ActivityBackedFactory.TryStartWithReservedStarter(
                    starter,
                    operationName: "short.trace",
                    tags: new HttpTags { HttpMethod = "GET" },
                    parent: null,
                    activeParent: null,
                    startTime: null,
                    explicitTraceId: requestedTraceId,
                    explicitSpanId: reservedSpanId,
                    traceId128BitGenerationEnabled: true,
                    out var backingStore,
                    out _,
                    out var traceId,
                    out var spanId,
                    out var rawTraceId,
                    out var rawSpanId);

                started.Should().BeFalse();
                backingStore.Should().BeNull();
                traceId.Should().Be(default(TraceId));
                spanId.Should().Be(0UL);
                rawTraceId.Should().BeNull();
                rawSpanId.Should().BeNull();
                SD.Activity.Current.Should().BeSameAs(original);
                startedCount.Should().Be(0);
                stoppedCount.Should().Be(0);
            }
            finally
            {
                original.Stop();
                SD.Activity.Current = previous;
            }
        }

        [Fact]
        public async Task ConcurrentAdditionalTagWrites_KeepIntegrationTagsAndActivityConsistent()
        {
            await using var tracer = CreateActivityBackedTracer();
            using var writer1Entered = new ManualResetEventSlim(initialState: false);
            using var releaseWriter1 = new ManualResetEventSlim(initialState: false);
            using var writer2Started = new ManualResetEventSlim(initialState: false);

            var tags = new BlockingAdditionalTagsList(
                blockOnValue: "A",
                onBlocked: writer1Entered,
                releaseGate: releaseWriter1);

            var span = tracer.StartSpan("concurrent.tags", tags: tags);
            Exception? thread1Error = null;
            Exception? thread2Error = null;
            try
            {
                span.ActivityBackingStore.Should().NotBeNull();
                var activity = (SD.Activity)span.ActivityBackingStore!.ActivityObject!;

                var thread1 = new Thread(() =>
                {
                    try
                    {
                        span.SetTag("concurrent.key", "A");
                    }
                    catch (Exception ex)
                    {
                        thread1Error = ex;
                    }
                });

                var thread2 = new Thread(() =>
                {
                    try
                    {
                        writer2Started.Set();
                        span.SetTag("concurrent.key", "B");
                    }
                    catch (Exception ex)
                    {
                        thread2Error = ex;
                    }
                });

                thread1.Start();
                writer1Entered.Wait(TimeSpan.FromSeconds(30)).Should().BeTrue();

                thread2.Start();
                writer2Started.Wait(TimeSpan.FromSeconds(30)).Should().BeTrue();

                // Wait until thread2 either blocks on the synchronization lock or completes (which would indicate a race).
                SpinWait.SpinUntil(
                    () => (thread2.ThreadState & (ThreadState.WaitSleepJoin | ThreadState.Stopped)) != 0,
                    TimeSpan.FromSeconds(5)).Should().BeTrue();

                releaseWriter1.Set();

                thread1.Join(TimeSpan.FromSeconds(30)).Should().BeTrue();
                thread2.Join(TimeSpan.FromSeconds(30)).Should().BeTrue();

                thread1Error.Should().BeNull();
                thread2Error.Should().BeNull();

                // Both Span.Tags and the underlying Activity must converge to the later write ("B").
                span.Tags.GetTag("concurrent.key").Should().Be("B");
                span.GetTag("concurrent.key").Should().Be("B");
                activity.GetTagItem("concurrent.key").Should().Be("B");
            }
            finally
            {
                releaseWriter1.Set();
                span.Finish();
            }

            var exported = SerializeSingleSpan(span);
            exported.Tags["concurrent.key"].Should().Be("B");
        }

        private static SD.ActivityListener Listen(
            List<SD.Activity> activities,
            List<string>? sampledTraceIds = null,
            List<string>? startedSpanIds = null)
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

        private static MockSpan SerializeSingleSpan(Span span)
        {
            var formatter = SpanFormatterResolver.Instance.GetFormatter<TraceChunkModel>();
            var traceChunk = new TraceChunkModel(new SpanCollection([span]));
            byte[] bytes = [];
            var length = formatter.Serialize(ref bytes, 0, traceChunk, SpanFormatterResolver.Instance);
            var deserialized = global::MessagePack.MessagePackSerializer.Deserialize<MockSpan[]>(new ArraySegment<byte>(bytes, 0, length));
            return deserialized.Should().ContainSingle().Which;
        }

#endif

        private static TracerSettings CreateSettings(bool enabled, NameValueCollection? extraSettings = null)
        {
            if (!enabled && extraSettings is null)
            {
                return new TracerSettings();
            }

            var collection = new NameValueCollection();
            if (enabled)
            {
                collection.Add(ConfigurationKeys.ExperimentalFeaturesEnabled, ActivityBackingStore.FeatureName);
            }

            if (extraSettings is not null)
            {
                collection.Add(extraSettings);
            }

            return new TracerSettings(new NameValueConfigurationSource(collection));
        }

        private static ScopedTracer CreateActivityBackedTracer(NameValueCollection? extraSettings = null)
            => TracerHelper.CreateWithFakeAgent(CreateSettings(enabled: true, extraSettings));

#if NET6_0_OR_GREATER
        private readonly struct TagCollector : IItemProcessor<string>, IItemProcessor<int>
        {
            internal TagCollector(
                List<KeyValuePair<string, string>> stringTags,
                List<KeyValuePair<string, int>> intTags)
            {
                StringTags = stringTags;
                IntTags = intTags;
            }

            internal List<KeyValuePair<string, string>> StringTags { get; }

            internal List<KeyValuePair<string, int>> IntTags { get; }

            public void Process(TagItem<string> item) => StringTags.Add(new(item.Key, item.Value));

            public void Process(TagItem<int> item) => IntTags.Add(new(item.Key, item.Value));
        }

        private readonly struct MetricCollector : IItemProcessor<double>
        {
            internal MetricCollector(List<KeyValuePair<string, double>> metrics)
            {
                Metrics = metrics;
            }

            internal List<KeyValuePair<string, double>> Metrics { get; }

            public void Process(TagItem<double> item) => Metrics.Add(new(item.Key, item.Value));
        }

        private sealed class BlockingAdditionalTagsList : TagsList
        {
            private readonly string _blockOnValue;
            private readonly ManualResetEventSlim _onBlocked;
            private readonly ManualResetEventSlim _releaseGate;

            internal BlockingAdditionalTagsList(
                string blockOnValue,
                ManualResetEventSlim onBlocked,
                ManualResetEventSlim releaseGate)
            {
                _blockOnValue = blockOnValue;
                _onBlocked = onBlocked;
                _releaseGate = releaseGate;
            }

            public override void SetTag(string key, string? value)
            {
                base.SetTag(key, value);
                if (string.Equals(value, _blockOnValue, StringComparison.Ordinal))
                {
                    _onBlocked.Set();
                    _releaseGate.Wait(TimeSpan.FromSeconds(30));
                }
            }
        }
#endif
    }
}
