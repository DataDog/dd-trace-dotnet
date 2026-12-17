// <copyright file="EventBridgeV2ContextPropagationTests.cs" company="Datadog">
// Unless explicitly stated otherwise all files in this repository are licensed under the Apache 2 License.
// This product includes software developed at Datadog (https://www.datadoghq.com/). Copyright 2017 Datadog, Inc.
// </copyright>

using System;
using System.Collections.Generic;
using System.Collections.Specialized;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text;
using System.Threading.Tasks;
using Datadog.Trace.Agent;
using Datadog.Trace.ClrProfiler.AutoInstrumentation.AWS.EventBridgeV2;
using Datadog.Trace.Configuration;
using Datadog.Trace.DataStreamsMonitoring;
using Datadog.Trace.DuckTyping;
using Datadog.Trace.Propagators;
using Datadog.Trace.Sampling;
using Datadog.Trace.TestHelpers.TestTracer;
using Datadog.Trace.Vendors.Newtonsoft.Json.Linq;
using FluentAssertions;
using Moq;
using Xunit;

namespace Datadog.Trace.ClrProfiler.Managed.Tests.AutoInstrumentation.AWS.EventBridgeV2;

public class EventBridgeV2ContextPropagationTests
{
    private const string EventBusArn = "arn:aws:events:us-east-1:123456789012:event-busv2/my-bus/abc123";
    private const string Carrier = "{\"x-datadog-trace-id\":\"1\"}";
    private const string EscapedCarrier = "\"{\\\"x-datadog-trace-id\\\":\\\"1\\\"}\"";

    [Theory]
    [InlineData("{\"order\":1}", "{\"order\":1,\"datadog\":" + EscapedCarrier + "}")]
    [InlineData("{}", "{\"datadog\":" + EscapedCarrier + "}")]
    [InlineData("{\"datadog\":\"old\",\"a\":1}", "{\"datadog\":" + EscapedCarrier + ",\"a\":1}")]
    [InlineData("{\"big\":12345678901234567890,\"price\":1.10,\"time\":\"2024-01-01T00:00:00Z\"}", "{\"big\":12345678901234567890,\"price\":1.10,\"time\":\"2024-01-01T00:00:00Z\",\"datadog\":" + EscapedCarrier + "}")]
    public void TryInjectIntoJsonObject_WritesCarrierAsString(string json, string expected)
    {
        ContextPropagation.TryInjectIntoJsonObject(json, Carrier, out var updated).Should().BeTrue();
        updated.Should().Be(expected);
    }

    [Theory]
    [InlineData("")]
    [InlineData("[1,2]")]
    [InlineData("\"text\"")]
    [InlineData("not json")]
    [InlineData("{\"a\":1")]
    [InlineData("{} {}")]
    [InlineData("{\"a\":1,\"a\":2}")]
    [InlineData("{\"datadog\":{\"a\":1}}")]
    [InlineData("{\"datadog\":1}")]
    public void TryInjectIntoJsonObject_SkipsUnsupportedPayloads(string json)
    {
        ContextPropagation.TryInjectIntoJsonObject(json, Carrier, out var updated).Should().BeFalse();
        updated.Should().BeNull();
    }

    [Fact]
    public async Task PutEvents_InjectsIntoEveryEntry()
    {
        await using var tracer = GetTracer();
        using var scope = tracer.StartActiveInternal("test");
        var request = new FakePutEventsRequest
        {
            EventBusArn = EventBusArn,
            Entries = [new FakePutEventsRequestEntry { Detail = "{\"order\":1}" }, new FakePutEventsRequestEntry { Detail = null }],
        };

        ContextPropagation.InjectIntoPutEvents(tracer, request.DuckCast<IAmazonEventBridgeV2PutRequest>(), scope.Span, GetContext(scope));

        foreach (var entry in request.Entries)
        {
            AssertCarrier(GetCarrier(entry.Detail), scope);
        }

        JObject.Parse(request.Entries[0].Detail)["order"]!.Value<int>().Should().Be(1);
    }

    [Fact]
    public async Task PutEvents_Injects_WhenContentBasedDeduplication()
    {
        await using var tracer = GetTracer();
        using var scope = tracer.StartActiveInternal("test");
        var request = new FakePutEventsRequest
        {
            EventBusArn = EventBusArn,
            DeduplicationConfiguration = new FakeDeduplicationConfiguration { DeduplicationType = new FakeConstant("CONTENT_BASED") },
            Entries = [new FakePutEventsRequestEntry { Detail = "{\"order\":1}" }],
        };

        ContextPropagation.InjectIntoPutEvents(tracer, request.DuckCast<IAmazonEventBridgeV2PutRequest>(), scope.Span, GetContext(scope));

        AssertCarrier(GetCarrier(request.Entries[0].Detail), scope);
    }

    [Fact]
    public async Task PutEvents_DoesNotInject_WhenDisabled()
    {
        await using var tracer = GetTracer(new NameValueCollection { { ConfigurationKeys.Aws.EventBridgeV2InjectDatadogAttributeEnabled, "false" } });
        using var scope = tracer.StartActiveInternal("test");
        var request = new FakePutEventsRequest
        {
            EventBusArn = EventBusArn,
            Entries = [new FakePutEventsRequestEntry { Detail = "{\"order\":1}" }],
        };

        ContextPropagation.InjectIntoPutEvents(tracer, request.DuckCast<IAmazonEventBridgeV2PutRequest>(), scope.Span, GetContext(scope));

        request.Entries[0].Detail.Should().Be("{\"order\":1}");
    }

    [Fact]
    public async Task PutRawEvents_DoesNotInject_WhenDisabled()
    {
        await using var tracer = GetTracer(new NameValueCollection { { ConfigurationKeys.Aws.EventBridgeV2InjectDatadogAttributeEnabled, "false" } });
        using var scope = tracer.StartActiveInternal("test");
        var originalData = new MemoryStream(Encoding.UTF8.GetBytes("{\"order\":1}"));
        var entry = new FakePutRawEventsRequestEntry { Data = originalData, SystemMetadata = new FakeSystemMetadata { ContentType = "application/json" } };
        var request = new FakePutRawEventsRequest { EventBusArn = EventBusArn, Entries = [entry] };

        ContextPropagation.InjectIntoPutRawEvents(tracer, request.DuckCast<IAmazonEventBridgeV2PutRequest>(), scope.Span, GetContext(scope));

        entry.Data.Should().BeSameAs(originalData);
        entry.Metadata.Should().BeNull();
    }

    [Fact]
    public async Task PutEvents_SkipsWholeRequest_WhenSizeLimitIsReached()
    {
        await using var tracer = GetTracer();
        using var scope = tracer.StartActiveInternal("test");
        var largeDetail = "{\"a\":\"" + new string('x', 1_048_300) + "\"}";
        var request = new FakePutEventsRequest
        {
            EventBusArn = EventBusArn,
            Entries = [new FakePutEventsRequestEntry { Detail = largeDetail }, new FakePutEventsRequestEntry { Detail = "{}" }],
        };

        ContextPropagation.InjectIntoPutEvents(tracer, request.DuckCast<IAmazonEventBridgeV2PutRequest>(), scope.Span, GetContext(scope));

        request.Entries[0].Detail.Should().BeSameAs(largeDetail);
        request.Entries[1].Detail.Should().Be("{}");
    }

    [Fact]
    public async Task PutRawEvents_JsonData_InjectsIntoDataOnly()
    {
        await using var tracer = GetTracer();
        using var scope = tracer.StartActiveInternal("test");
        var originalData = new MemoryStream(Encoding.UTF8.GetBytes("{\"order\":1}"));
        var entry = new FakePutRawEventsRequestEntry { Data = originalData, SystemMetadata = new FakeSystemMetadata { ContentType = "application/json" } };
        var request = new FakePutRawEventsRequest { EventBusArn = EventBusArn, Entries = [entry] };

        ContextPropagation.InjectIntoPutRawEvents(tracer, request.DuckCast<IAmazonEventBridgeV2PutRequest>(), scope.Span, GetContext(scope));

        entry.Data.Should().NotBeSameAs(originalData);
        AssertCarrier(GetCarrier(Encoding.UTF8.GetString(entry.Data.ToArray())), scope);
        entry.Metadata.Should().BeNull();
    }

    [Theory]
    [InlineData("application/json", "[1,2]")]
    [InlineData("application/json", "{\"datadog\":{\"a\":1}}")]
    [InlineData("application/avro", "binary")]
    public Task PutRawEvents_WhenDataIsSkipped_WritesMetadata(string contentType, string data)
        => PutRawEventsWithMetadata(contentType, data);

    [Fact]
    public async Task PutRawEvents_KeepsOtherMetadataKeys_AndOverwritesDatadog()
    {
        await using var tracer = GetTracer();
        using var scope = tracer.StartActiveInternal("test");
        var entry = new FakePutRawEventsRequestEntry
        {
            Data = new MemoryStream(Encoding.UTF8.GetBytes("binary")),
            Metadata = new Dictionary<string, string> { ["a"] = "1", ["datadog"] = "old" },
            SystemMetadata = new FakeSystemMetadata { ContentType = "application/avro" },
        };
        var request = new FakePutRawEventsRequest { EventBusArn = EventBusArn, Entries = [entry] };

        ContextPropagation.InjectIntoPutRawEvents(tracer, request.DuckCast<IAmazonEventBridgeV2PutRequest>(), scope.Span, GetContext(scope));

        entry.Metadata["a"].Should().Be("1");
        AssertCarrier(JObject.Parse(entry.Metadata["datadog"]), scope);
    }

    [Fact]
    public async Task PutRawEvents_SkipsWholeRequest_WhenMetadataPushesSizeOverLimit()
    {
        await using var tracer = GetTracer();
        using var scope = tracer.StartActiveInternal("test");
        var entry = new FakePutRawEventsRequestEntry
        {
            Data = new MemoryStream(new byte[1_048_400]),
            SystemMetadata = new FakeSystemMetadata { ContentType = "application/avro" },
        };
        var request = new FakePutRawEventsRequest { EventBusArn = EventBusArn, Entries = [entry] };

        ContextPropagation.InjectIntoPutRawEvents(tracer, request.DuckCast<IAmazonEventBridgeV2PutRequest>(), scope.Span, GetContext(scope));

        entry.Metadata.Should().BeNull();
    }

    [Fact]
    public async Task PutEvents_WithDsm_AddsPathwayToEveryCarrier()
    {
        await using var tracer = GetDsmTracer();
        using var scope = tracer.StartActiveInternal("test");
        var request = new FakePutEventsRequest
        {
            EventBusArn = EventBusArn,
            Entries = [new FakePutEventsRequestEntry { DetailType = "order.created", Detail = "{\"order\":1}" }, new FakePutEventsRequestEntry { DetailType = "order.updated", Detail = "{}" }],
        };

        ContextPropagation.InjectIntoPutEvents(tracer, request.DuckCast<IAmazonEventBridgeV2PutRequest>(), scope.Span, GetContext(scope));

        foreach (var entry in request.Entries)
        {
            AssertPathway(GetCarrier(entry.Detail));
        }

        scope.Span.GetTag("pathway.hash").Should().NotBeNull();
    }

    [Fact]
    public async Task PutEvents_WhenDsmIsDisabled_DoesNotAddPathway()
    {
        await using var tracer = GetTracer(new NameValueCollection { { ConfigurationKeys.DataStreamsMonitoring.Enabled, "false" } });
        using var scope = tracer.StartActiveInternal("test");
        var request = new FakePutEventsRequest
        {
            EventBusArn = EventBusArn,
            Entries = [new FakePutEventsRequestEntry { DetailType = "order.created", Detail = "{}" }],
        };

        ContextPropagation.InjectIntoPutEvents(tracer, request.DuckCast<IAmazonEventBridgeV2PutRequest>(), scope.Span, GetContext(scope));

        GetCarrier(request.Entries[0].Detail).ContainsKey(DataStreamsPropagationHeaders.PropagationKeyBase64).Should().BeFalse();
        scope.Span.GetTag("pathway.hash").Should().BeNull();
    }

    [Fact]
    public async Task PutEvents_WithDsm_SetsCheckpoint_WhenInjectionIsDisabled()
    {
        await using var tracer = GetDsmTracer(injectionEnabled: false);
        using var scope = tracer.StartActiveInternal("test");
        var request = new FakePutEventsRequest
        {
            EventBusArn = EventBusArn,
            Entries = [new FakePutEventsRequestEntry { DetailType = "order.created", Detail = "{\"order\":1}" }],
        };

        ContextPropagation.InjectIntoPutEvents(tracer, request.DuckCast<IAmazonEventBridgeV2PutRequest>(), scope.Span, GetContext(scope));

        request.Entries[0].Detail.Should().Be("{\"order\":1}");
        scope.Span.GetTag("pathway.hash").Should().NotBeNull();
    }

    [Fact]
    public async Task PutEvents_WithDsm_SetsCheckpoint_WhenSizeLimitIsReached()
    {
        await using var tracer = GetDsmTracer();
        using var scope = tracer.StartActiveInternal("test");
        var largeDetail = "{\"a\":\"" + new string('x', 1_048_300) + "\"}";
        var request = new FakePutEventsRequest
        {
            EventBusArn = EventBusArn,
            Entries = [new FakePutEventsRequestEntry { DetailType = "order.created", Detail = largeDetail }],
        };

        ContextPropagation.InjectIntoPutEvents(tracer, request.DuckCast<IAmazonEventBridgeV2PutRequest>(), scope.Span, GetContext(scope));

        request.Entries[0].Detail.Should().BeSameAs(largeDetail);
        scope.Span.GetTag("pathway.hash").Should().NotBeNull();
    }

    [Fact]
    public async Task PutRawEvents_WithDsm_WritesPathwayToMetadata_ForNonJsonData()
    {
        await using var tracer = GetDsmTracer();
        using var scope = tracer.StartActiveInternal("test");
        var entry = new FakePutRawEventsRequestEntry
        {
            Data = new MemoryStream(Encoding.UTF8.GetBytes("binary")),
            SystemMetadata = new FakeSystemMetadata { ContentType = "application/avro" },
        };
        var request = new FakePutRawEventsRequest { EventBusArn = EventBusArn, Entries = [entry] };

        ContextPropagation.InjectIntoPutRawEvents(tracer, request.DuckCast<IAmazonEventBridgeV2PutRequest>(), scope.Span, GetContext(scope));

        AssertPathway(JObject.Parse(entry.Metadata["datadog"]));
        scope.Span.GetTag("pathway.hash").Should().NotBeNull();
    }

    [Theory]
    [InlineData("{\"type\":\"order.created\",\"data\":{}}", "order.created")]
    [InlineData("{\"data\":{}}", "unknown")]
    [InlineData("{\"type\":1}", "unknown")]
    [InlineData("{\"type\":\"\"}", "unknown")]
    public void GetCloudEventType_ReadsTypeOrReturnsUnknown(string json, string expected)
    {
        ContextPropagation.GetCloudEventType(JObject.Parse(json)).Should().Be(expected);
    }

    [Fact]
    public void GetCloudEventType_ReturnsUnknown_WhenDataIsNotJson()
    {
        ContextPropagation.GetCloudEventType(null).Should().Be("unknown");
    }

    [Fact]
    public async Task GetEdgeTags_IncludesBusNameFromArn()
    {
        await using var tracer = GetDsmTracer();

        ContextPropagation.GetEdgeTags(tracer.TracerManager.DataStreamsManager, EventBusArn, "order.created").Tags
            .Should().Equal("direction:out", "exchange:my-bus", "topic:order.created", "type:eventbridge");
    }

    [Theory]
    [InlineData(null)]
    [InlineData("not-an-arn")]
    public async Task GetEdgeTags_OmitsExchange_WhenBusNameIsUnknown(string eventBusArn)
    {
        await using var tracer = GetDsmTracer();

        ContextPropagation.GetEdgeTags(tracer.TracerManager.DataStreamsManager, eventBusArn, "order.created").Tags
            .Should().Equal("direction:out", "topic:order.created", "type:eventbridge");
    }

    private static async Task PutRawEventsWithMetadata(string contentType, string data)
    {
        await using var tracer = GetTracer();
        using var scope = tracer.StartActiveInternal("test");
        var originalData = new MemoryStream(Encoding.UTF8.GetBytes(data));
        var entry = new FakePutRawEventsRequestEntry { Data = originalData, SystemMetadata = new FakeSystemMetadata { ContentType = contentType } };
        var request = new FakePutRawEventsRequest { EventBusArn = EventBusArn, Entries = [entry] };

        ContextPropagation.InjectIntoPutRawEvents(tracer, request.DuckCast<IAmazonEventBridgeV2PutRequest>(), scope.Span, GetContext(scope));

        entry.Data.Should().BeSameAs(originalData);
        AssertCarrier(JObject.Parse(entry.Metadata["datadog"]), scope);
    }

    private static JObject GetCarrier(string json) => JObject.Parse(JObject.Parse(json).Value<string>("datadog")!);

    private static void AssertCarrier(JObject carrier, Scope scope)
    {
        carrier.Value<string>("x-datadog-parent-id").Should().Be(scope.Span.SpanId.ToString(CultureInfo.InvariantCulture));
        carrier.Value<string>("x-datadog-eventbus-arn").Should().Be(EventBusArn);
        carrier.ContainsKey("x-datadog-start-time").Should().BeTrue();
        carrier.ContainsKey("x-datadog-resource-name").Should().BeFalse();
    }

    private static PropagationContext GetContext(Scope scope) => new(scope.Span.Context, baggage: null);

    private static ScopedTracer GetTracer(NameValueCollection config = null)
    {
        var settings = new TracerSettings(new NameValueConfigurationSource(config ?? new NameValueCollection()));
        return TracerHelper.Create(settings, new Mock<IAgentWriter>().Object, new Mock<ITraceSampler>().Object);
    }

    private static ScopedTracer GetDsmTracer(bool injectionEnabled = true)
        => GetTracer(new NameValueCollection
        {
            { ConfigurationKeys.DataStreamsMonitoring.Enabled, "true" },
            { ConfigurationKeys.Aws.EventBridgeV2InjectDatadogAttributeEnabled, injectionEnabled ? "true" : "false" },
        });

    private static void AssertPathway(JObject carrier)
    {
        var encoded = carrier.Value<string>(DataStreamsPropagationHeaders.PropagationKeyBase64);
        encoded.Should().NotBeNullOrEmpty();
        PathwayContextEncoder.Decode(Convert.FromBase64String(encoded!)).Should().NotBeNull();
    }

    public class FakePutEventsRequest
    {
        public string EventBusArn { get; set; }

        public FakeDeduplicationConfiguration DeduplicationConfiguration { get; set; }

        public List<FakePutEventsRequestEntry> Entries { get; set; }
    }

    public class FakePutEventsRequestEntry
    {
        public string Source { get; set; }

        public string DetailType { get; set; }

        public string Detail { get; set; }

        public List<string> Resources { get; set; }
    }

    public class FakePutRawEventsRequest
    {
        public string EventBusArn { get; set; }

        public FakeDeduplicationConfiguration DeduplicationConfiguration { get; set; }

        public List<FakePutRawEventsRequestEntry> Entries { get; set; }
    }

    public class FakePutRawEventsRequestEntry
    {
        public MemoryStream Data { get; set; }

        public Dictionary<string, string> Metadata { get; set; }

        public FakeSystemMetadata SystemMetadata { get; set; }
    }

    public class FakeSystemMetadata
    {
        public string ContentType { get; set; }
    }

    public class FakeDeduplicationConfiguration
    {
        public FakeConstant DeduplicationType { get; set; }
    }

    public class FakeConstant(string value)
    {
        public override string ToString() => value;
    }
}
