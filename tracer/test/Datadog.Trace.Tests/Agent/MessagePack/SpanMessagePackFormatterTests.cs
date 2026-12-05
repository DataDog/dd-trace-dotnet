// <copyright file="SpanMessagePackFormatterTests.cs" company="Datadog">
// Unless explicitly stated otherwise all files in this repository are licensed under the Apache 2 License.
// This product includes software developed at Datadog (https://www.datadoghq.com/). Copyright 2017 Datadog, Inc.
// </copyright>

using System;
using System.Collections.Generic;
using System.Collections.Specialized;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Datadog.Trace.Agent;
using Datadog.Trace.Agent.DiscoveryService;
using Datadog.Trace.Agent.MessagePack;
using Datadog.Trace.Configuration;
using Datadog.Trace.ExtensionMethods;
using Datadog.Trace.OpenTelemetry.Traces;
using Datadog.Trace.Processors;
using Datadog.Trace.Propagators;
using Datadog.Trace.Tagging;
using Datadog.Trace.Telemetry;
using Datadog.Trace.TestHelpers;
using Datadog.Trace.TestHelpers.Stats;
using Datadog.Trace.TestHelpers.TestTracer;
using Datadog.Trace.Tests.Util;
using Datadog.Trace.Util;
using FluentAssertions;
using Moq;
using Xunit;

namespace Datadog.Trace.Tests.Agent.MessagePack;

public class SpanMessagePackFormatterTests
{
    private readonly StubDatadogTracer _stubTracer = new();

    [Fact]
    public void SerializeSpans()
    {
        var formatter = SpanFormatterResolver.Instance.GetFormatter<TraceChunkModel>();
        var traceContext = new TraceContext(_stubTracer);
        var parentContext = new SpanContext(new TraceId(0, 1), 2, (int)SamplingPriority.UserKeep, "ServiceName1", "origin1");

        var spans = new[]
        {
            new Span(parentContext, DateTimeOffset.UtcNow),
            new Span(new SpanContext(parentContext, traceContext, "ServiceName1"), DateTimeOffset.UtcNow),
            new Span(new SpanContext(new TraceId(0, 5), 6, (int)SamplingPriority.UserKeep, "ServiceName3", "origin3"), DateTimeOffset.UtcNow),
        };

        spans[1].Tags.SetTag("Tag1", "Value1");
        spans[1].Tags.SetTag("Tag2", "Value1");
        spans[1].Tags.SetMetric("Metric1", 1.1);
        spans[1].Tags.SetMetric("Metric2", 2.1);
        spans[1].Tags.SetMetric("Metric3", 3.1);
        spans[1].Context.LastParentId = "0123456789abcdef";

        spans[2].SetStatus(Status.Error);

        foreach (var span in spans)
        {
            span.SetDuration(TimeSpan.FromSeconds(1));
        }

        var traceChunk = new TraceChunkModel(new(spans));

        byte[] bytes = [];

        var length = formatter.Serialize(ref bytes, 0, traceChunk, SpanFormatterResolver.Instance);

        var result = global::MessagePack.MessagePackSerializer.Deserialize<MockSpan[]>(new ArraySegment<byte>(bytes, 0, length));

        result.Should().HaveCount(spans.Length);

        for (int i = 0; i < result.Length; i++)
        {
            var expected = spans[i];
            var actual = result[i];

            actual.TraceId.Should().Be(expected.TraceId);
            actual.SpanId.Should().Be(expected.SpanId);
            actual.Name.Should().Be(expected.OperationName);
            actual.Resource.Should().Be(expected.ResourceName);
            actual.Service.Should().Be(expected.ServiceName);
            actual.Type.Should().Be(expected.Type);
            actual.Start.Should().Be(expected.StartTime.ToUnixTimeNanoseconds());
            actual.Duration.Should().Be(expected.Duration.ToNanoseconds());
            actual.ParentId.Should().Be(expected.Context.ParentId);
            actual.Error.Should().Be(expected.Error ? (byte)0x1 : (byte)0x0);
            actual.ParentId.Should().Be(expected.Context.ParentId);

            var tagsProcessor = new TagsProcessor(actual.Tags);
            expected.Tags.EnumerateTags(ref tagsProcessor, expected.OpenTelemetrySemanticsEnabled);

            // runtime-id and language are added during serialization
            if (actual.ParentId == null)
            {
                tagsProcessor.Remaining.Should()
                    .HaveCount(2).And.Contain(new KeyValuePair<string, string>("runtime-id", RuntimeId.Get()), new KeyValuePair<string, string>("language", "dotnet"));
            }
            else
            {
                if (!string.IsNullOrEmpty(expected.Context.LastParentId))
                {
                    tagsProcessor.Remaining.Should()
                                 .HaveCount(2).And.Contain(new KeyValuePair<string, string>("language", "dotnet"), new KeyValuePair<string, string>("_dd.parent_id", "0123456789abcdef"));
                }
                else
                {
                    tagsProcessor.Remaining.Should()
                                 .HaveCount(1).And.Contain(new KeyValuePair<string, string>("language", "dotnet"));
                }
            }

            var metricsProcessor = new MetricsProcessor(actual.Metrics);
            expected.Tags.EnumerateMetrics(ref metricsProcessor);

            // process-id and _dd.top_level are added during serialization

            if (actual.ParentId == null)
            {
                metricsProcessor.Remaining.Should()
                .HaveCount(2).And.Contain(new KeyValuePair<string, double>("process_id", Process.GetCurrentProcess().Id), new KeyValuePair<string, double>("_dd.top_level", 1.0));
            }
            else
            {
                metricsProcessor.Remaining.Should().BeEmpty();
            }
        }
    }

    [Fact]
    public void SpanLink_Tag_Serialization()
    {
        var formatter = SpanFormatterResolver.Instance.GetFormatter<TraceChunkModel>();

        var parentContext = new SpanContext(new TraceId(0, 1), 2, (int)SamplingPriority.UserKeep, "ServiceName1", "origin1");

        var spans = new[]
        {
            new Span(parentContext, DateTimeOffset.UtcNow),
            new Span(new SpanContext(parentContext, new TraceContext(_stubTracer), "ServiceName1"), DateTimeOffset.UtcNow),
            new Span(new SpanContext(new TraceId(0, 5), 6, (int)SamplingPriority.UserKeep, "ServiceName3", "origin3"), DateTimeOffset.UtcNow),
        };
        var attributesToAdd = new List<KeyValuePair<string, string>>
        {
            new("link.name", "manually_linking"),
            new("pair", "false"),
            new("arbitrary", "56709")
        };
        spans[0].AddLink(new SpanLink(spans[1].Context, attributesToAdd));

        var tmpSpanLinkAttributesToAdd = new List<KeyValuePair<string, string>>
        {
            new("attribute1", "value1"),
            new("attribute2", "value2"),
        };
        var tmpSpanLink = new SpanLink(spans[2].Context, tmpSpanLinkAttributesToAdd);
        spans[1].AddLink(tmpSpanLink);

        spans[1].AddLink(new SpanLink(spans[0].Context));

        foreach (var span in spans)
        {
            span.SetDuration(TimeSpan.FromSeconds(1));
        }

        var traceChunk = new TraceChunkModel(new(spans));

        byte[] bytes = [];

        var length = formatter.Serialize(ref bytes, 0, traceChunk, SpanFormatterResolver.Instance);
        var result = global::MessagePack.MessagePackSerializer.Deserialize<MockSpan[]>(new ArraySegment<byte>(bytes, 0, length));

        for (int i = 0; i < result.Length; i++)
        {
            var expected = spans[i];
            var actual = result[i];

            if (expected.SpanLinks is not null)
            {
                for (int j = 0; j < expected.SpanLinks.Count; j++)
                {
                    var expectedSpanlink = expected.SpanLinks[j];
                    var actualSpanLink = actual.SpanLinks[j];
                    actualSpanLink.TraceIdHigh.Should().Be(expectedSpanlink.Context.TraceId128.Upper);
                    actualSpanLink.TraceIdLow.Should().Be(expectedSpanlink.Context.TraceId128.Lower);
                    actualSpanLink.SpanId.Should().Be(expectedSpanlink.Context.SpanId);
                    var expectedTraceState = W3CTraceContextPropagator.CreateTraceStateHeader(expectedSpanlink.Context);
                    // tracestate is only added when trace is from distributed tracing
                    if (expectedSpanlink.Context.IsRemote)
                    {
                        actualSpanLink.TraceState.Should().Be(expectedTraceState);
                    }

                    // 3 possible values, 1, 0 or null
                    var samplingPriority = expectedSpanlink.Context.TraceContext?.SamplingPriority ?? expectedSpanlink.Context.SamplingPriority;
                    var expectedTraceFlags = samplingPriority switch
                    {
                        null => 0u,             // not set
                        > 0 => 1u + (1u << 31), // keep
                        <= 0 => 1u << 31,       // drop
                    };
                    if (expectedTraceFlags > 0)
                    {
                        actualSpanLink.TraceFlags.Should().Be(expectedTraceFlags);
                    }

                    if (expectedSpanlink.Attributes is { Count: > 0 })
                    {
                        actualSpanLink.Attributes.Should().BeEquivalentTo(expectedSpanlink.Attributes);
                    }
                }
            }
        }
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    [InlineData(null)]
    public async Task SpanEvent_Tag_Serialization(bool? nativeSpanEventsEnabled)
    {
        var discoveryService = new DiscoveryServiceMock();
        var mockApi = new MockApi();
        var settings = TracerSettings.Create(new());
        var agentWriter = AgentWriterHelper.CreateWithManualFlush(mockApi);
        await using var tracer = TracerHelper.Create(settings, agentWriter, sampler: null, scopeManager: null, statsd: null,  NullTelemetryController.Instance, discoveryService: discoveryService);

        tracer.TracerManager.Start();

        if (nativeSpanEventsEnabled is not null)
        {
            discoveryService.TriggerChange(spanEvents: (bool)nativeSpanEventsEnabled);
        }

        var formatter = SpanFormatterResolver.Instance.GetFormatter<TraceChunkModel>();

        var parentContext = new SpanContext(new TraceId(0, 1), 2, (int)SamplingPriority.UserKeep, "ServiceName1", "origin1");
        var traceContext = new TraceContext(tracer);
        var spanContext = new SpanContext(parentContext, traceContext, "ServiceName1");
        var span = new Span(spanContext, DateTimeOffset.UtcNow);

        var eventName = "test_event";
        var eventTimestamp = new DateTimeOffset(2024, 1, 1, 0, 0, 0, TimeSpan.Zero);
        var eventAttributes = new List<KeyValuePair<string, object>>
        {
            new("string_key", "hello"),
            new("char_key", 'c'),
            new("bool_key", true),
            new("int_key", 42),
            new("uint_key", 420U),
            new("byte_key", (byte)7),
            new("sbyte_key", (sbyte)-7),
            new("short_key", (short)30000),
            new("ushort_key", (ushort)60000),
            new("float_key", 1.23f),
            new("double_key", 3.14),
            new("decimal_key", 1.23m),
            new("ulong_key", 12345678901234567890),
            new("empty_value", null),
            new("string_array", new[] { "item1", "item2", "item3" }),
        };

        var eventAttributes2 = new List<KeyValuePair<string, object>>
        {
            new("object_array", new object[] { "string", 42, true }),
            new("bool_array", new[] { true, false, true }),
            new("int_array", new[] { 123, 1234, 12345 }),
            new("double_array", new[] { 1.2, 1.3210, 200000.1 }),
            new(null, "empty_key"),
            new("string_key", "hello"),
        };

        span.AddEvent(new SpanEvent(eventName, eventTimestamp, eventAttributes));
        span.AddEvent(new SpanEvent("another_event", eventTimestamp.AddSeconds(1), eventAttributes2));
        span.SetDuration(TimeSpan.FromSeconds(1));

        var traceChunk = new TraceChunkModel(new([span]));
        byte[] bytes = [];
        var length = formatter.Serialize(ref bytes, 0, traceChunk, SpanFormatterResolver.Instance);
        var result = global::MessagePack.MessagePackSerializer.Deserialize<MockSpan[]>(new ArraySegment<byte>(bytes, 0, length));

        result.Should().HaveCount(1);
        var deserializedSpan = result[0];

        if (nativeSpanEventsEnabled is true)
        {
            deserializedSpan.SpanEvents.Should().HaveCount(2);

            var firstEvent = deserializedSpan.SpanEvents[0];
            firstEvent.Name.Should().Be(eventName);
            firstEvent.Timestamp.Should().Be(eventTimestamp.ToUnixTimeNanoseconds());

            var attributes = firstEvent.Attributes;

            attributes.Should().NotContainKey("decimal_key");
            attributes.Should().NotContainKey("ulong_key");
            attributes.Should().NotContainKey("empty_value");

            attributes["string_key"].Type.Should().Be(0);
            attributes["string_key"].StringValue.Should().Be("hello");
            attributes["string_key"].BoolValue.Should().BeNull();
            attributes["string_key"].IntValue.Should().BeNull();
            attributes["string_key"].DoubleValue.Should().BeNull();

            attributes["bool_key"].Type.Should().Be(1);
            attributes["bool_key"].BoolValue.Should().Be(true);
            attributes["bool_key"].StringValue.Should().BeNull();
            attributes["bool_key"].IntValue.Should().BeNull();
            attributes["bool_key"].DoubleValue.Should().BeNull();

            attributes["int_key"].Type.Should().Be(2);
            attributes["int_key"].IntValue.Should().Be(42);
            attributes["int_key"].StringValue.Should().BeNull();
            attributes["int_key"].BoolValue.Should().BeNull();
            attributes["int_key"].DoubleValue.Should().BeNull();

            attributes["double_key"].Type.Should().Be(3);
            attributes["double_key"].DoubleValue.Should().Be(3.14);
            attributes["double_key"].StringValue.Should().BeNull();
            attributes["double_key"].BoolValue.Should().BeNull();
            attributes["double_key"].IntValue.Should().BeNull();

            attributes["char_key"].Type.Should().Be(0);
            attributes["char_key"].StringValue.Should().Be("c");

            attributes["uint_key"].Type.Should().Be(2);
            attributes["uint_key"].IntValue.Should().Be(420);

            attributes["byte_key"].Type.Should().Be(2);
            attributes["byte_key"].IntValue.Should().Be(7);

            attributes["sbyte_key"].Type.Should().Be(2);
            attributes["sbyte_key"].IntValue.Should().Be(-7);

            attributes["short_key"].Type.Should().Be(2);
            attributes["short_key"].IntValue.Should().Be(30000);

            attributes["ushort_key"].Type.Should().Be(2);
            attributes["ushort_key"].IntValue.Should().Be(60000);

            attributes["float_key"].Type.Should().Be(3);
            attributes["float_key"].DoubleValue.Should().BeApproximately(1.23, 0.001);

            var arrayAttr = attributes["string_array"];
            arrayAttr.Type.Should().Be(4);
            arrayAttr.ArrayValue.Values.Should().AllSatisfy(item => item.Type.Should().Be(0)); // string type
            arrayAttr.ArrayValue.Values[0].StringValue.Should().Be("item1");
            arrayAttr.ArrayValue.Values[1].StringValue.Should().Be("item2");
            arrayAttr.ArrayValue.Values[2].StringValue.Should().Be("item3");
            arrayAttr.StringValue.Should().BeNull();
            arrayAttr.BoolValue.Should().BeNull();
            arrayAttr.IntValue.Should().BeNull();
            arrayAttr.DoubleValue.Should().BeNull();

            var secondEvent = deserializedSpan.SpanEvents[1];
            secondEvent.Name.Should().Be("another_event");
            secondEvent.Timestamp.Should().Be(eventTimestamp.AddSeconds(1).ToUnixTimeNanoseconds());

            var attributes2 = secondEvent.Attributes;
            attributes2.Should().HaveCount(4);

            attributes2.Should().NotContainNulls();
            attributes2.Should().NotContainKey("object_array");

            attributes2["string_key"].Type.Should().Be(0);
            attributes2["string_key"].StringValue.Should().Be("hello");
            attributes2["string_key"].BoolValue.Should().BeNull();
            attributes2["string_key"].IntValue.Should().BeNull();
            attributes2["string_key"].DoubleValue.Should().BeNull();

            var boolArray = attributes2["bool_array"];
            boolArray.Type.Should().Be(4);
            boolArray.ArrayValue.Values.Should().HaveCount(3);
            boolArray.ArrayValue.Values.Should().AllSatisfy(item => item.Type.Should().Be(1)); // bool type
            boolArray.ArrayValue.Values[0].BoolValue.Should().Be(true);
            boolArray.ArrayValue.Values[1].BoolValue.Should().Be(false);
            boolArray.ArrayValue.Values[2].BoolValue.Should().Be(true);
            boolArray.StringValue.Should().BeNull();
            boolArray.BoolValue.Should().BeNull();
            boolArray.IntValue.Should().BeNull();
            boolArray.DoubleValue.Should().BeNull();

            var intArray = attributes2["int_array"];
            intArray.Type.Should().Be(4);
            intArray.ArrayValue.Values.Should().HaveCount(3);
            intArray.ArrayValue.Values.Should().AllSatisfy(item => item.Type.Should().Be(2)); // int type
            intArray.ArrayValue.Values[0].IntValue.Should().Be(123);
            intArray.ArrayValue.Values[1].IntValue.Should().Be(1234);
            intArray.ArrayValue.Values[2].IntValue.Should().Be(12345);
            intArray.StringValue.Should().BeNull();
            intArray.BoolValue.Should().BeNull();
            intArray.IntValue.Should().BeNull();
            intArray.DoubleValue.Should().BeNull();

            var doubleArray = attributes2["double_array"];
            doubleArray.Type.Should().Be(4);
            doubleArray.ArrayValue.Values.Should().HaveCount(3);
            doubleArray.ArrayValue.Values.Should().AllSatisfy(item => item.Type.Should().Be(3)); // double type
            doubleArray.ArrayValue.Values[0].DoubleValue.Should().Be(1.2);
            doubleArray.ArrayValue.Values[1].DoubleValue.Should().Be(1.321);
            doubleArray.ArrayValue.Values[2].DoubleValue.Should().Be(200000.1);
            doubleArray.StringValue.Should().BeNull();
            doubleArray.BoolValue.Should().BeNull();
            doubleArray.IntValue.Should().BeNull();
            doubleArray.DoubleValue.Should().BeNull();
        }
        else
        {
            deserializedSpan.SpanEvents.Should().BeNullOrEmpty();
            deserializedSpan.Tags.Should().ContainKey("events");
            var eventsJson = deserializedSpan.Tags["events"];

            eventsJson.Should().Contain($"\"name\":\"{eventName}\"");
            eventsJson.Should().Contain($"\"time_unix_nano\":{eventTimestamp.ToUnixTimeNanoseconds()}");

            var firstEventExpectedAttributes = new[]
            {
                "\"string_key\":\"hello\"",
                "\"bool_key\":true",
                "\"int_key\":42",
                "\"double_key\":3.14",
                "\"char_key\":\"c\"",
                "\"uint_key\":420",
                "\"byte_key\":7",
                "\"sbyte_key\":-7",
                "\"short_key\":30000",
                "\"ushort_key\":60000",
                "\"float_key\":1.23",
                "\"string_array\":[\"item1\",\"item2\",\"item3\"]"
            };
            firstEventExpectedAttributes.Should().AllSatisfy(attr => eventsJson.Should().Contain(attr));

            eventsJson.Should().Contain("\"name\":\"another_event\"");
            eventsJson.Should().Contain($"\"time_unix_nano\":{eventTimestamp.AddSeconds(1).ToUnixTimeNanoseconds()}");

            var secondEventExpectedAttributes = new[]
            {
                "\"bool_array\":[true,false,true]",
                "\"int_array\":[123,1234,12345]",
                "\"double_array\":[1.2,1.321,200000.1]",
                "\"string_key\":\"hello\""
            };
            secondEventExpectedAttributes.Should().AllSatisfy(attr => eventsJson.Should().Contain(attr));
        }
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task TraceId128_PropagatedTag(bool generate128BitTraceId)
    {
        var mockApi = new MockApi();
        var settings = TracerSettings.Create(new() { { ConfigurationKeys.FeatureFlags.TraceId128BitGenerationEnabled, generate128BitTraceId } });
        var agentWriter = AgentWriterHelper.CreateWithManualFlush(mockApi);
        await using var tracer = TracerHelper.Create(settings, agentWriter, sampler: null, scopeManager: null, statsd: null, NullTelemetryController.Instance, NullDiscoveryService.Instance);

        using (_ = tracer.StartActive("root"))
        {
            using (_ = tracer.StartActive("child"))
            {
            }
        }

        await tracer.FlushAsync();
        var traceChunks = mockApi.Wait(TimeSpan.FromSeconds(1));

        var span0 = traceChunks[0][0];
        var tagValue0 = span0.GetTag("_dd.p.tid");

        var span1 = traceChunks[0][1];
        var tagValue1 = span1.GetTag("_dd.p.tid");

        if (generate128BitTraceId)
        {
            // tag is added to first span of every chunk
            HexString.TryParseUInt64(tagValue0, out var traceIdUpperValue).Should().BeTrue();
            traceIdUpperValue.Should().BeGreaterThan(0);

            // not the second span
            tagValue1.Should().BeNull();
        }
        else
        {
            // tag is not added anywhere
            tagValue0.Should().BeNull();
            tagValue1.Should().BeNull();
        }
    }

    [Fact]
    public async Task LastParentId_Tag()
    {
        var mockApi = new MockApi();
        var settings = TracerSettings.Create(new() { { ConfigurationKeys.FeatureFlags.TraceId128BitGenerationEnabled, false } });
        var agentWriter = AgentWriterHelper.CreateWithManualFlush(mockApi);
        await using var tracer = TracerHelper.Create(settings, agentWriter, sampler: null, scopeManager: null, statsd: null, NullTelemetryController.Instance, NullDiscoveryService.Instance);

        using (var scope = tracer.StartActiveInternal("root"))
        {
            scope.Span.Context.LastParentId = "0123456789abcdef";
        }

        await tracer.FlushAsync();
        var traceChunks = mockApi.Wait(TimeSpan.FromSeconds(1));

        var span0 = traceChunks[0][0];
        var tagValue0 = span0.GetTag("_dd.parent_id");

        tagValue0.Should().Be("0123456789abcdef");
    }

    [Fact]
    public async Task Serialize_InferredProxySpan_InAzureAppServices_DoesNotIncludeAasTags()
    {
        // Arrange
        var collection = new NameValueCollection
        {
            { ConfigurationKeys.ApiKey, "1" },
            { ConfigurationKeys.AzureAppService.AzureAppServicesContextKey, "1" },
            { "WEBSITE_OWNER_NAME", "SubscriptionId+ResourceGroup-EastUSwebspace" },
            { "WEBSITE_RESOURCE_GROUP", "SiteResourceGroup" },
            { "WEBSITE_SITE_NAME", "SiteName" },
            { "WEBSITE_OS", "windows" },
            { "WEBSITE_INSTANCE_ID", "InstanceId" },
            { "COMPUTERNAME", "InstanceName" },
        };

        var source = new NameValueConfigurationSource(collection);
        var settings = new TracerSettings(source);
        await using var tracer = TracerHelper.Create(settings);

        // Create an inferred proxy span with a trace context that references the tracer
        var traceContext = new TraceContext(tracer);
        var proxyTags = new InferredProxyTags
        {
            HttpMethod = "GET",
            InstrumentationName = "azure-apim",
            HttpUrl = "https://api.example.com/test",
            HttpRoute = "/test",
            InferredSpan = 1, // This marks it as an inferred span
        };

        var spanContext = new SpanContext(null, traceContext, "api.example.com");
        var proxySpan = new Span(spanContext, DateTimeOffset.UtcNow, proxyTags);
        proxySpan.OperationName = "azure.apim";
        proxySpan.Type = SpanTypes.Web;
        proxySpan.SetDuration(TimeSpan.FromMilliseconds(100));

        var traceChunk = new TraceChunkModel(new SpanCollection(new[] { proxySpan }));
        var formatter = SpanFormatterResolver.Instance.GetFormatter<TraceChunkModel>();
        byte[] bytes = Array.Empty<byte>();

        // Act
        var length = formatter.Serialize(ref bytes, 0, traceChunk, SpanFormatterResolver.Instance);
        var result = global::MessagePack.MessagePackSerializer.Deserialize<MockSpan[]>(new ArraySegment<byte>(bytes, 0, length));

        // Assert
        result.Should().HaveCount(1);
        var serializedSpan = result[0];

        // Verify the proxy span does NOT have AAS tags
        serializedSpan.Tags.Should().NotContainKey("aas.site.name");
        serializedSpan.Tags.Should().NotContainKey("aas.site.type");
        serializedSpan.Tags.Should().NotContainKey("aas.site.kind");
        serializedSpan.Tags.Should().NotContainKey("aas.resource.group");
        serializedSpan.Tags.Should().NotContainKey("aas.subscription.id");
        serializedSpan.Tags.Should().NotContainKey("aas.resource.id");
        serializedSpan.Tags.Should().NotContainKey("aas.environment.instance_id");
        serializedSpan.Tags.Should().NotContainKey("aas.environment.instance_name");
        serializedSpan.Tags.Should().NotContainKey("aas.environment.os");
        serializedSpan.Tags.Should().NotContainKey("aas.environment.runtime");
        serializedSpan.Tags.Should().NotContainKey("aas.environment.extension_version");

        // Verify it DOES have the inferred span metric
        serializedSpan.Metrics.Should().ContainKey("_dd.inferred_span");
        serializedSpan.Metrics["_dd.inferred_span"].Should().Be(1.0);
    }

    [Fact]
    public async Task Serialize_NonProxySpan_InAzureAppServices_IncludesAasTags()
    {
        // Arrange
        var collection = new NameValueCollection
        {
            { ConfigurationKeys.ApiKey, "1" },
            { ConfigurationKeys.AzureAppService.AzureAppServicesContextKey, "1" },
            { "WEBSITE_OWNER_NAME", "SubscriptionId+ResourceGroup-EastUSwebspace" },
            { "WEBSITE_RESOURCE_GROUP", "SiteResourceGroup" },
            { "WEBSITE_SITE_NAME", "SiteName" },
            { "WEBSITE_OS", "windows" },
            { "WEBSITE_INSTANCE_ID", "InstanceId" },
            { "COMPUTERNAME", "InstanceName" },
        };

        var source = new NameValueConfigurationSource(collection);
        var settings = new TracerSettings(source);
        await using var tracer = TracerHelper.Create(settings);

        // Create a regular (non-proxy) span with a trace context that references the tracer
        var traceContext = new TraceContext(tracer);
        var spanContext = new SpanContext(null, traceContext, "my-service");
        var normalSpan = new Span(spanContext, DateTimeOffset.UtcNow);
        normalSpan.OperationName = "http.request";
        normalSpan.Type = SpanTypes.Http;
        normalSpan.SetDuration(TimeSpan.FromMilliseconds(100));

        var traceChunk = new TraceChunkModel(new SpanCollection(new[] { normalSpan }));
        var formatter = SpanFormatterResolver.Instance.GetFormatter<TraceChunkModel>();
        byte[] bytes = Array.Empty<byte>();

        // Act
        var length = formatter.Serialize(ref bytes, 0, traceChunk, SpanFormatterResolver.Instance);
        var result = global::MessagePack.MessagePackSerializer.Deserialize<MockSpan[]>(new ArraySegment<byte>(bytes, 0, length));

        // Assert
        result.Should().HaveCount(1);
        var serializedSpan = result[0];

        // Verify the regular span DOES have AAS tags
        serializedSpan.Tags.Should().ContainKey("aas.site.name");
        serializedSpan.Tags["aas.site.name"].Should().Be("SiteName");
        serializedSpan.Tags.Should().ContainKey("aas.site.type");
        serializedSpan.Tags["aas.site.type"].Should().Be("app");
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task ProcessTags_Serialization(bool propagateProcessTags)
    {
        var mockApi = new MockApi();
        var settings = TracerSettings.Create(new()
        {
            { ConfigurationKeys.PropagateProcessTags, propagateProcessTags.ToString() },
            { ConfigurationKeys.ServiceName, "test-service" }
        });
        var agentWriter = AgentWriterHelper.CreateWithManualFlush(mockApi);
        await using var tracer = TracerHelper.Create(settings, agentWriter, sampler: null, scopeManager: null, statsd: null, NullTelemetryController.Instance, NullDiscoveryService.Instance);

        using (_ = tracer.StartActive("root"))
        {
            using (_ = tracer.StartActive("child1"))
            {
            }

            using (_ = tracer.StartActive("child2"))
            {
            }
        }

        await tracer.FlushAsync();
        var traceChunks = mockApi.Wait(TimeSpan.FromSeconds(1));

        traceChunks.Should().HaveCount(1);
        var spans = traceChunks[0];
        spans.Should().HaveCount(3);

        var firstSpan = spans[0];
        var secondSpan = spans[1];
        var thirdSpan = spans[2];

        if (propagateProcessTags)
        {
            // Process tags should be present only in the first span
            var processTagsValue = firstSpan.GetTag(Tags.ProcessTags);
            processTagsValue.Should().NotBeNullOrEmpty("process tags should be in the first span when enabled");
            processTagsValue.Should().Contain(ProcessTags.EntrypointBasedir);
            processTagsValue.Should().Contain(ProcessTags.EntrypointWorkdir);
            processTagsValue.Should().Contain("svc.user:true");

            // Should not be in subsequent spans
            secondSpan.GetTag(Tags.ProcessTags).Should().BeNull("process tags should only be in the first span");
            thirdSpan.GetTag(Tags.ProcessTags).Should().BeNull("process tags should only be in the first span");
        }
        else
        {
            // When disabled, process tags should not be present in any span
            firstSpan.GetTag(Tags.ProcessTags).Should().BeNull("process tags should not be present when disabled");
            secondSpan.GetTag(Tags.ProcessTags).Should().BeNull("process tags should not be present when disabled");
            thirdSpan.GetTag(Tags.ProcessTags).Should().BeNull("process tags should not be present when disabled");
        }
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task SdkOtlpExport_IsWrittenOncePerPayload(bool propagateProcessTags)
    {
        var mockApi = new MockApi();
        var settings = TracerSettings.Create(new()
        {
            { ConfigurationKeys.ServiceName, "test-service" },
            { ConfigurationKeys.PropagateProcessTags, propagateProcessTags.ToString() },
        });
        var agentWriter = AgentWriterHelper.CreateWithManualFlush(mockApi);
        await using var tracer = TracerHelper.Create(settings, agentWriter, sampler: null, scopeManager: null, statsd: null, NullTelemetryController.Instance, NullDiscoveryService.Instance);

        // two separate traces (= two trace chunks). The writer was created with manual flush, so
        // nothing is sent until FlushAsync(): both chunks end up in the same buffer, i.e. one payload.
        using (_ = tracer.StartActive("trace1-root"))
        {
            using (_ = tracer.StartActive("trace1-child1"))
            {
            }

            using (_ = tracer.StartActive("trace1-child2"))
            {
            }
        }

        using (_ = tracer.StartActive("trace2-root"))
        {
            using (_ = tracer.StartActive("trace2-child1"))
            {
            }
        }

        await tracer.FlushAsync();
        var traceChunks = mockApi.Traces;

        traceChunks.Should().HaveCount(2, "both traces should be batched into a single payload as two chunks");
        traceChunks[0].Should().HaveCount(3);
        traceChunks[1].Should().HaveCount(2);

        var allSpans = traceChunks.SelectMany(chunk => chunk).ToList();

        // reaching the MessagePack formatter means the payload uses the native Datadog encoding
        allSpans.Where(span => span.GetTag(Tags.SdkOtlpExport) is not null)
                .Should().HaveCount(1, "the OTLP export marker is payload-scoped: exactly one span in the whole payload carries it");

        // the marker belongs on the very first span of the very first chunk...
        traceChunks[0][0].GetTag(Tags.SdkOtlpExport).Should().Be("false", "the OTLP export marker belongs on the first span of the first chunk in the payload");

        // ...and on nothing else, neither the rest of the first chunk (IsFirstSpanInChunk)
        // nor any span of the following chunks (IsFirstChunkInPayload)
        traceChunks[0][1].GetTag(Tags.SdkOtlpExport).Should().BeNull("the OTLP export marker is payload-scoped, not per-span");
        traceChunks[0][2].GetTag(Tags.SdkOtlpExport).Should().BeNull("the OTLP export marker is payload-scoped, not per-span");

        foreach (var span in traceChunks[1])
        {
            span.GetTag(Tags.SdkOtlpExport).Should().BeNull("the OTLP export marker is payload-scoped, not per-chunk");
        }

        // A later flush starts a new payload and must write its own marker.
        using (_ = tracer.StartActive("trace3-root"))
        {
            using (_ = tracer.StartActive("trace3-child"))
            {
            }
        }

        await tracer.FlushAsync();
        traceChunks = mockApi.Traces;
        traceChunks.Should().HaveCount(3);
        traceChunks[2].Should().HaveCount(2);
        traceChunks[2][0].GetTag(Tags.SdkOtlpExport).Should().Be("false");
        traceChunks[2][1].GetTag(Tags.SdkOtlpExport).Should().BeNull();
        traceChunks.SelectMany(chunk => chunk).Count(span => span.GetTag(Tags.SdkOtlpExport) is not null)
                   .Should().Be(2, "each payload should carry exactly one marker");
    }

    [Fact]
    public async Task ApmDisabled_WritesApmEnabledZero_OnAllSpans()
    {
        // When APM tracing is disabled, "_dd.apm.enabled":0 must be written to EVERY span
        // (not just service-entry spans), so the backend flags every span in the trace correctly.
        var settings = TracerSettings.Create(new() { { ConfigurationKeys.ApmTracingEnabled, false } });
        await using var tracer = TracerHelper.Create(settings);
        var traceContext = new TraceContext(tracer);

        // local root, service A -> service-entry span
        var rootContext = new SpanContext(null, traceContext, "service-A");
        var root = new Span(rootContext, DateTimeOffset.UtcNow);
        root.OperationName = "root";

        // child in the SAME service A -> not a service-entry span
        var sameServiceContext = new SpanContext(rootContext, traceContext, "service-A");
        var sameService = new Span(sameServiceContext, DateTimeOffset.UtcNow);
        sameService.OperationName = "same-service-child";

        // child in a DIFFERENT service B -> service-entry span
        var otherServiceContext = new SpanContext(rootContext, traceContext, "service-B");
        var otherService = new Span(otherServiceContext, DateTimeOffset.UtcNow);
        otherService.OperationName = "other-service-child";

        foreach (var span in new[] { root, sameService, otherService })
        {
            span.SetDuration(TimeSpan.FromSeconds(1));
        }

        var traceChunk = new TraceChunkModel(new SpanCollection(new[] { root, sameService, otherService }));
        var formatter = SpanFormatterResolver.Instance.GetFormatter<TraceChunkModel>();
        byte[] bytes = [];

        var length = formatter.Serialize(ref bytes, 0, traceChunk, SpanFormatterResolver.Instance);
        var result = global::MessagePack.MessagePackSerializer.Deserialize<MockSpan[]>(new ArraySegment<byte>(bytes, 0, length));

        result.Should().HaveCount(3);

        // every span gets the tag, regardless of whether it is a service-entry span
        foreach (var span in result)
        {
            span.GetMetric("_dd.apm.enabled").Should().Be(0d);
        }
    }

    [Fact]
    public void SerializeSpans_StatusErrorAndDescription_WritesErrorFlagAndTruncatedErrorMsg()
    {
        var tracer = CreateTracerWithTruncator();
        var traceContext = new TraceContext(tracer);

        var longDescription = new string('x', TruncatorTagsProcessor.MaxMetaValLen + 100);

        var errorWithMsg = new Span(new SpanContext(null, traceContext, "svc"), DateTimeOffset.UtcNow);
        errorWithMsg.SetTag(Tags.ErrorMsg, "prior");
        ((ISpan)errorWithMsg).Error = true;
        errorWithMsg.SetStatus(Status.Error, "failure reason");

        var errorWithLongMsg = new Span(new SpanContext(null, traceContext, "svc"), DateTimeOffset.UtcNow);
        errorWithLongMsg.SetStatus(Status.Error, longDescription);

        var okSpan = new Span(new SpanContext(null, traceContext, "svc"), DateTimeOffset.UtcNow);
        okSpan.SetStatus(Status.Ok);

        var unsetSpan = new Span(new SpanContext(null, traceContext, "svc"), DateTimeOffset.UtcNow);

        var spans = new[] { errorWithMsg, errorWithLongMsg, okSpan, unsetSpan };
        var traceChunk = new TraceChunkModel(new(spans));
        var formatter = SpanFormatterResolver.Instance.GetFormatter<TraceChunkModel>();

        byte[] bytes = [];
        var length = formatter.Serialize(ref bytes, 0, traceChunk, SpanFormatterResolver.Instance);
        var result = global::MessagePack.MessagePackSerializer.Deserialize<MockSpan[]>(new ArraySegment<byte>(bytes, 0, length));

        result.Should().HaveCount(4);

        result[0].Error.Should().Be(1);
        result[0].Tags.Should().ContainKey(Tags.ErrorMsg).WhoseValue.Should().Be("failure reason");

        result[1].Error.Should().Be(1);
        result[1].Tags.Should().ContainKey(Tags.ErrorMsg).WhoseValue.Should().Be(new string('x', TruncatorTagsProcessor.MaxMetaValLen) + "...");

        result[2].Error.Should().Be(0);
        result[2].Tags.Should().NotContainKey(Tags.ErrorMsg);

        result[3].Error.Should().Be(0);
        result[3].Tags.Should().NotContainKey(Tags.ErrorMsg);
    }

    [Fact]
    public void CiSpanMessagePackFormatter_StatusErrorAndDescription_WritesErrorFlagAndTruncatedErrorMsg()
    {
        var tracer = CreateTracerWithTruncator();
        var traceContext = new TraceContext(tracer);
        var formatter = Datadog.Trace.Ci.Agent.MessagePack.SpanMessagePackFormatter.Instance;

        var longDescription = new string('y', TruncatorTagsProcessor.MaxMetaValLen + 100);

        var errorSpan = new Span(new SpanContext(null, traceContext, "ci-svc"), DateTimeOffset.UtcNow);
        errorSpan.SetStatus(Status.Error, longDescription);

        var okSpan = new Span(new SpanContext(null, traceContext, "ci-svc"), DateTimeOffset.UtcNow);
        okSpan.SetStatus(Status.Ok);

        byte[] errorBytes = [];
        var errorLen = formatter.Serialize(ref errorBytes, 0, errorSpan, SpanFormatterResolver.Instance);
        var actualError = global::MessagePack.MessagePackSerializer.Deserialize<MockSpan>(new ArraySegment<byte>(errorBytes, 0, errorLen));

        actualError.Error.Should().Be(1);
        actualError.Tags.Should().ContainKey(Tags.ErrorMsg).WhoseValue.Should().Be(new string('y', TruncatorTagsProcessor.MaxMetaValLen) + "...");

        byte[] okBytes = [];
        var okLen = formatter.Serialize(ref okBytes, 0, okSpan, SpanFormatterResolver.Instance);
        var actualOk = global::MessagePack.MessagePackSerializer.Deserialize<MockSpan>(new ArraySegment<byte>(okBytes, 0, okLen));

        actualOk.Error.Should().Be(0);
        actualOk.Tags.Should().NotContainKey(Tags.ErrorMsg);
    }

    [Fact]
    public void SerializeSpans_ErrorMsgViaTagWriter_PassesErrorMsgKeyToTagProcessors()
    {
        var apmKeyCapture = new RecordingTagProcessor();
        var apmTracer = CreateTracerWithProcessors([new TruncatorTraceProcessor(), new RecordingTraceProcessor(apmKeyCapture)]);
        var apmTraceContext = new TraceContext(apmTracer);

        var apmSpan = new Span(new SpanContext(null, apmTraceContext, "svc"), DateTimeOffset.UtcNow);
        apmSpan.SetStatus(Status.Error, "apm failure");

        byte[] apmBytes = [];
        var apmFormatter = SpanFormatterResolver.Instance.GetFormatter<TraceChunkModel>();
        var apmLength = apmFormatter.Serialize(ref apmBytes, 0, new TraceChunkModel(new([apmSpan])), SpanFormatterResolver.Instance);
        var apmResult = global::MessagePack.MessagePackSerializer.Deserialize<MockSpan[]>(new ArraySegment<byte>(apmBytes, 0, apmLength));

        apmResult.Should().ContainSingle();
        apmResult[0].Tags.Should().ContainKey(Tags.ErrorMsg).WhoseValue.Should().Be("apm failure");
        apmKeyCapture.ObservedKeys.Should().Contain(Tags.ErrorMsg);

        var ciKeyCapture = new RecordingTagProcessor();
        var ciTracer = CreateTracerWithProcessors([new TruncatorTraceProcessor(), new RecordingTraceProcessor(ciKeyCapture)]);
        var ciTraceContext = new TraceContext(ciTracer);

        var ciSpan = new Span(new SpanContext(null, ciTraceContext, "ci-svc"), DateTimeOffset.UtcNow);
        ciSpan.SetStatus(Status.Error, "ci failure");

        byte[] ciBytes = [];
        var ciLength = Datadog.Trace.Ci.Agent.MessagePack.SpanMessagePackFormatter.Instance.Serialize(ref ciBytes, 0, ciSpan, SpanFormatterResolver.Instance);
        var ciResult = global::MessagePack.MessagePackSerializer.Deserialize<MockSpan>(new ArraySegment<byte>(ciBytes, 0, ciLength));

        ciResult.Tags.Should().ContainKey(Tags.ErrorMsg).WhoseValue.Should().Be("ci failure");
        ciKeyCapture.ObservedKeys.Should().Contain(Tags.ErrorMsg);
    }

    [Fact]
    public async Task SerializeSpans_ConcurrentSetTagErrorMsgAndSetStatus_NeverEmitsDuplicateErrorMsg()
    {
        var traceContext = new TraceContext(_stubTracer);
        var formatter = SpanFormatterResolver.Instance.GetFormatter<TraceChunkModel>();

        const int iterations = 150;
        for (var i = 0; i < iterations; i++)
        {
            var span = new Span(new SpanContext(null, traceContext, "svc"), DateTimeOffset.UtcNow);
            using var barrier = new Barrier(3);

            var t1 = Task.Run(() =>
            {
                barrier.SignalAndWait();
                for (var j = 0; j < 20; j++)
                {
                    span.SetTag(Tags.ErrorMsg, "from-tag");
                }
            });

            var t2 = Task.Run(() =>
            {
                barrier.SignalAndWait();
                for (var j = 0; j < 20; j++)
                {
                    span.SetStatus(Status.Error, "from-status");
                    if ((j & 1) == 0)
                    {
                        span.SetStatus(Status.Unset);
                    }
                }
            });

            var reader = Task.Run(() =>
            {
                barrier.SignalAndWait();
                for (var j = 0; j < 20; j++)
                {
                    byte[] liveBytes = [];
                    var liveLength = formatter.Serialize(ref liveBytes, 0, new TraceChunkModel(new([span])), SpanFormatterResolver.Instance);
                    CountMetaKeyOccurrences(liveBytes, liveLength, Tags.ErrorMsg).Should().BeLessThanOrEqualTo(1);

                    var liveSpan = global::MessagePack.MessagePackSerializer.Deserialize<MockSpan[]>(new ArraySegment<byte>(liveBytes, 0, liveLength)).Should().ContainSingle().Subject;
                    if (liveSpan.Error == 1)
                    {
                        // Every error state set by writers in this loop carries a non-null description,
                        // so a coherent snapshot must never serialize Error == 1 without error.msg.
                        liveSpan.Tags.Should().ContainKey(Tags.ErrorMsg);
                    }
                }
            });

            await Task.WhenAll(t1, t2, reader);

            // Invariant: error.msg is never stored in Span.Tags
            span.Tags.GetTag(Tags.ErrorMsg).Should().BeNull();

            byte[] bytes = [];
            var length = formatter.Serialize(ref bytes, 0, new TraceChunkModel(new([span])), SpanFormatterResolver.Instance);

            // Explicitly count "error.msg" keys in the raw MessagePack "meta" map
            CountMetaKeyOccurrences(bytes, length, Tags.ErrorMsg).Should().BeLessThanOrEqualTo(1);

            var deserialized = global::MessagePack.MessagePackSerializer.Deserialize<MockSpan[]>(new ArraySegment<byte>(bytes, 0, length));
            deserialized.Should().ContainSingle();
        }
    }

    private static int CountMetaKeyOccurrences(byte[] bytes, int length, string targetKey)
    {
        var offset = 0;
        var spanCount = Datadog.Trace.Vendors.MessagePack.MessagePackBinary.ReadArrayHeader(bytes, offset, out var readSize);
        offset += readSize;
        var occurrences = 0;

        for (var s = 0; s < spanCount; s++)
        {
            var fieldCount = Datadog.Trace.Vendors.MessagePack.MessagePackBinary.ReadMapHeader(bytes, offset, out readSize);
            offset += readSize;
            for (var f = 0; f < fieldCount; f++)
            {
                var fieldName = Datadog.Trace.Vendors.MessagePack.MessagePackBinary.ReadString(bytes, offset, out readSize);
                offset += readSize;
                if (fieldName == "meta")
                {
                    var metaCount = Datadog.Trace.Vendors.MessagePack.MessagePackBinary.ReadMapHeader(bytes, offset, out readSize);
                    offset += readSize;
                    for (var m = 0; m < metaCount; m++)
                    {
                        var metaKey = Datadog.Trace.Vendors.MessagePack.MessagePackBinary.ReadString(bytes, offset, out readSize);
                        offset += readSize;
                        if (metaKey == targetKey)
                        {
                            occurrences++;
                        }

                        offset += Datadog.Trace.Vendors.MessagePack.MessagePackBinary.ReadNextBlock(bytes, offset);
                    }
                }
                else
                {
                    offset += Datadog.Trace.Vendors.MessagePack.MessagePackBinary.ReadNextBlock(bytes, offset);
                }
            }
        }

        offset.Should().Be(length);
        return occurrences;
    }

    private static TracerWithCustomManager CreateTracerWithTruncator()
        => CreateTracerWithProcessors([new TruncatorTraceProcessor()]);

    private static TracerWithCustomManager CreateTracerWithProcessors(ITraceProcessor[] traceProcessors)
    {
        var settings = TracerSettings.Create(new());
        var manager = new TracerManager(
            settings,
            agentWriter: Mock.Of<IAgentWriter>(),
            scopeManager: new AsyncLocalScopeManager(),
            statsd: null,
            runtimeMetricsWriter: null,
            directLogSubmission: null,
            telemetry: NullTelemetryController.Instance,
            discoveryService: NullDiscoveryService.Instance,
            dataStreamsManager: null,
            gitMetadataTagsProvider: null,
            traceSampler: null,
            spanSampler: null,
            remoteConfigurationManager: null,
            dynamicConfigurationManager: null,
            tracerFlareManager: null,
            spanEventsManager: null,
            featureFlagsModule: null,
            serviceRemappingHash: null,
            traceProcessors: traceProcessors);
        return new TracerWithCustomManager(manager);
    }

    private readonly struct TagsProcessor : IItemProcessor<string>, IItemProcessor<int>
    {
        private readonly Dictionary<string, string> _expectedTags;

        public TagsProcessor(IEnumerable<KeyValuePair<string, string>> expectedTags)
        {
            _expectedTags = expectedTags.ToDictionary(kvp => kvp.Key, kvp => kvp.Value);
        }

        public IEnumerable<KeyValuePair<string, string>> Remaining => _expectedTags;

        public void Process(TagItem<string> item)
            => Assert(item.Key, item.Value);

        // int-backed tags are serialized as strings, so compare against the string representation
        public void Process(TagItem<int> item)
            => Assert(item.Key, item.Value.ToString(CultureInfo.InvariantCulture));

        private void Assert(string key, string value)
        {
            _expectedTags.Should().Contain(new KeyValuePair<string, string>(key, value));
            _expectedTags.Remove(key);
        }
    }

    private readonly struct MetricsProcessor : IItemProcessor<double>
    {
        private readonly Dictionary<string, double> _expectedMetrics;

        public MetricsProcessor(IEnumerable<KeyValuePair<string, double>> expectedMetrics)
        {
            _expectedMetrics = expectedMetrics.ToDictionary(kvp => kvp.Key, kvp => kvp.Value);
        }

        public IEnumerable<KeyValuePair<string, double>> Remaining => _expectedMetrics;

        public void Process(TagItem<double> item)
        {
            _expectedMetrics.Should().Contain(new KeyValuePair<string, double>(item.Key, item.Value));
            _expectedMetrics.Remove(item.Key);
        }
    }

    private sealed class TracerWithCustomManager : Tracer
    {
        public TracerWithCustomManager(TracerManager tracerManager)
            : base(tracerManager)
        {
        }
    }

    private sealed class RecordingTraceProcessor(ITagProcessor tagProcessor) : ITraceProcessor
    {
        public SpanCollection Process(in SpanCollection trace) => trace;

        public Span Process(Span span) => span;

        public ITagProcessor GetTagProcessor() => tagProcessor;
    }

    private sealed class RecordingTagProcessor : ITagProcessor
    {
        public List<string> ObservedKeys { get; } = [];

        public void ProcessMeta(ref string key, ref string value)
        {
            if (key is not null)
            {
                ObservedKeys.Add(key);
            }
        }

        public void ProcessMeta(ref string key, ref int value)
        {
        }

        public void ProcessMetric(ref string key, ref double value)
        {
        }
    }
}
