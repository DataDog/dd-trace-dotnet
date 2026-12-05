// <copyright file="OtlpTracesJsonSerializerTests.cs" company="Datadog">
// Unless explicitly stated otherwise all files in this repository are licensed under the Apache 2 License.
// This product includes software developed at Datadog (https://www.datadoghq.com/). Copyright 2017 Datadog, Inc.
// </copyright>

using System;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Threading;
using Datadog.Trace.Agent;
using Datadog.Trace.Agent.DiscoveryService;
using Datadog.Trace.Agent.MessagePack;
using Datadog.Trace.Configuration;
using Datadog.Trace.ExtensionMethods;
using Datadog.Trace.OpenTelemetry.Traces;
using Datadog.Trace.Processors;
using Datadog.Trace.Sampling;
using Datadog.Trace.Telemetry;
using Datadog.Trace.Tests.Util;
using FluentAssertions;
using Moq;
using Newtonsoft.Json.Linq;
using Xunit;
using VendorJsonTextWriter = Datadog.Trace.Vendors.Newtonsoft.Json.JsonTextWriter;

#nullable enable

namespace Datadog.Trace.Tests.OpenTelemetry.Traces;

// Targeted regression tests for the OTLP JSON AnyValue array path. Flat-array and
// primitive AnyValue behavior is already exercised by OpenTelemetrySdkTests.SubmitsOtlpTraces
// and by the protobuf serializer's unit tests (which mirror this logic), so we only
// cover the cases the fix specifically changes: nested arrays must stringify, not recurse.
public class OtlpTracesJsonSerializerTests
{
    [Fact]
    public void WriteAnyValue_SelfReferentialObjectArray_IsBoundedAtOneLevel()
    {
        var cycle = new object[1];
        cycle[0] = cycle;

        var json = WriteAnyValue(cycle);

        var values = json["arrayValue"]!["values"]!;
        values.Should().HaveCount(1);
        values[0]!["stringValue"]!.Value<string>().Should().Be(cycle.ToString());
    }

    [Fact]
    public void WriteAnyValue_DeeplyNestedArray_IsBoundedAtOneLevel()
    {
        object[] current = new object[] { "leaf" };
        for (int i = 0; i < 5_000; i++)
        {
            current = new object[] { current };
        }

        var json = WriteAnyValue(current);

        var values = json["arrayValue"]!["values"]!;
        values.Should().HaveCount(1);
        values[0]!["stringValue"]!.Value<string>().Should().Be(typeof(object[]).ToString());
    }

    [Fact]
    public void WriteAnyValue_NestedObjectArray_StringifiesInsteadOfArrayValue()
    {
        var inner = new object[] { "a", 1 };
        var outer = new object[] { inner };

        var json = WriteAnyValue(outer);

        var values = json["arrayValue"]!["values"]!;
        values.Should().HaveCount(1);
        values[0]!["stringValue"]!.Value<string>().Should().Be(inner.ToString());
    }

    [Fact]
    public void WriteAnyValue_Ulong_EmitsStringValue()
    {
        // ulong overflows OTLP intValue (int64), so it must stringify — matches the protobuf
        // serializer and OTel .NET SDK's TagWriter behavior.
        var json = WriteAnyValue(ulong.MaxValue);

        json["stringValue"]!.Value<string>().Should().Be(ulong.MaxValue.ToString(System.Globalization.CultureInfo.InvariantCulture));
    }

    [Fact]
    public void WriteAnyValue_NestedByteArray_StringifiesInsteadOfBytesValue()
    {
        // Top-level byte[] still emits bytesValue (verified via the integration test).
        // Nested byte[] stringifies — matches OTel .NET SDK's TagWriter.
        var nestedBytes = new byte[] { 0x01, 0x02 };
        var outer = new object[] { nestedBytes };

        var json = WriteAnyValue(outer);

        var values = json["arrayValue"]!["values"]!;
        values.Should().HaveCount(1);
        values[0]!["stringValue"]!.Value<string>().Should().Be(nestedBytes.ToString());
    }

    [Theory]
    [InlineData("rv:ef284ace7a91e1;th:e6666666666666")]
    [InlineData("rv:ef284ace7a91e1")]
    [InlineData("rv:ef284ace7a91e1;th:e6666666666666;future:value")]
    public void WriteSpan_WithOtelTraceState_EmitsTraceState(string otelTraceState)
    {
        var ddSpan = CreateSpan();
        ddSpan.Context.OtelTraceState = OtelTraceState.Parse(otelTraceState);

        var json = WriteSpan(ddSpan);

        json["traceState"]!.Value<string>().Should().Be($"ot={otelTraceState}");
    }

    [Fact]
    public void WriteSpan_WithDerivedOtelTraceState_EmitsTraceState()
    {
        var ddSpan = CreateSpan();
        ddSpan.Context.OtelTraceState = new OtelTraceState(headerString: null)
        {
            IsModified = true,
            RandomValue = 0xef284ace7a91e1UL,
            Threshold = 0xe6666666666666UL,
        };

        var json = WriteSpan(ddSpan);

        json["traceState"]!.Value<string>().Should().Be("ot=rv:ef284ace7a91e1;th:e6666666666666");
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    public void WriteSpan_WithoutOtelTraceState_OmitsTraceState(string? otelTraceState)
    {
        var ddSpan = CreateSpan();
        ddSpan.Context.OtelTraceState = OtelTraceState.Parse(otelTraceState);

        var json = WriteSpan(ddSpan);

        json["traceState"].Should().BeNull();
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void WriteSpan_ErrorStatus_EmitsErrorStatusWithoutMessage(bool openTelemetrySemanticsEnabled)
    {
        var ddSpan = CreateSpan(openTelemetrySemanticsEnabled: openTelemetrySemanticsEnabled);
        ddSpan.SetStatus(Status.Error);

        var json = WriteSpan(ddSpan);

        json["status"]!["code"]!.Value<int>().Should().Be((int)StatusCode.Error);
        json["status"]!["message"].Should().BeNull();
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void WriteSpan_UnsetStatus_OmitsStatus(bool openTelemetrySemanticsEnabled)
    {
        var ddSpan = CreateSpan(openTelemetrySemanticsEnabled: openTelemetrySemanticsEnabled);
        ddSpan.Status.Should().Be(Status.Unset);

        var json = WriteSpan(ddSpan);

        json["status"].Should().BeNull();
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void WriteSpan_OkStatus_EmitsOkStatusWithoutMessage(bool openTelemetrySemanticsEnabled)
    {
        var ddSpan = CreateSpan(openTelemetrySemanticsEnabled: openTelemetrySemanticsEnabled);
        ddSpan.SetStatus(Status.Ok, "ignored");

        var json = WriteSpan(ddSpan);

        json["status"]!["code"]!.Value<int>().Should().Be((int)StatusCode.Ok);
        json["status"]!["message"].Should().BeNull();
    }

    [Fact]
    public void WriteSpan_ErrorStatusWithDescription_EmitsStatusCodeAndMessage()
    {
        var ddSpan = CreateSpan();
        ddSpan.SetStatus(Status.Error.WithDescription("oops"));

        var json = WriteSpan(ddSpan);

        json["status"]!["code"]!.Value<int>().Should().Be((int)StatusCode.Error);
        json["status"]!["message"]!.Value<string>().Should().Be("oops");
    }

    [Fact]
    public void WriteSpan_ReassignedStatus_EmitsLatestStatus()
    {
        var ddSpan = CreateSpan(openTelemetrySemanticsEnabled: true);
        ddSpan.SetStatus(Status.Error, "transient failure");
        ddSpan.SetStatus(Status.Ok);

        var json = WriteSpan(ddSpan);

        json["status"]!["code"]!.Value<int>().Should().Be((int)StatusCode.Ok);
        json["status"]!["message"].Should().BeNull();
    }

    [Fact]
    public void WriteSpan_StatusMutatedDuringAttributeEmission_UsesSingleSnapshot()
    {
        Span? targetSpan = null;
        var mutated = false;
        var tracer = CreateTracerWithTagProcessor(new CallbackTagProcessor((key, value) =>
        {
            if (key == Tags.ErrorMsg && !mutated)
            {
                mutated = true;
                targetSpan!.SetStatus(Status.Error, "second");
            }

            return value;
        }));

        targetSpan = CreateSpan(openTelemetrySemanticsEnabled: false, tracer: tracer);
        targetSpan.SetStatus(Status.Error, "first");

        var json = WriteSpan(targetSpan);

        mutated.Should().BeTrue();
        targetSpan.Status.Should().Be(Status.Error.WithDescription("second"));

        var errorMsgAttr = json["attributes"]!
            .Children<JObject>()
            .FirstOrDefault(a => a["key"]?.Value<string>() == Tags.ErrorMsg)?["value"]?["stringValue"]?.Value<string>();
        errorMsgAttr.Should().Be("first");
        json["status"]!["code"]!.Value<int>().Should().Be((int)StatusCode.Error);
        json["status"]!["message"]!.Value<string>().Should().Be("first");
    }

    // Under OTel semantics SetHttpStatusCode sets error.type instead of error.msg, and per the
    // HTTP semantic conventions the status description is left unset, so no message is written.
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void WriteSpan_HttpSpanWithErrorStatusCode_EmitsErrorStatus(bool openTelemetrySemanticsEnabled)
    {
        string? expectedMessage = openTelemetrySemanticsEnabled ? null : "The HTTP response has status code 500.";

        // Regression test for HTTP spans marked as errors by SetHttpStatusCode, which sets
        // span.Error but no "otel.status_code" tag.
        var ddSpan = CreateSpan(openTelemetrySemanticsEnabled: openTelemetrySemanticsEnabled);
        ddSpan.SetHttpStatusCode(500, isServer: true, new TracerSettings().Manager.InitialMutableSettings);
        ddSpan.Error.Should().BeTrue();
        ddSpan.GetTag("otel.status_code").Should().BeNull();

        var json = WriteSpan(ddSpan);

        json["status"]!["code"]!.Value<int>().Should().Be((int)StatusCode.Error);

        // Assign first: "json["status"]!["message"]?.Value<string>().Should()" would short-circuit
        // to a no-op when the message is omitted, making the assertion vacuous.
        var actualMessage = json["status"]!["message"]?.Value<string>();
        actualMessage.Should().Be(expectedMessage);
    }

    [Theory]
    [InlineData(2, 1)]   // user-keep
    [InlineData(1, 1)]   // auto-keep
    [InlineData(0, 0)]   // auto-reject
    [InlineData(-1, 0)]  // user-reject
    public void WriteSpan_LocalSpanSamplingPriority_EmitsFlagsFromTraceChunk(int samplingPriority, int expectedFlags)
    {
        var ddSpan = CreateSpan();
        ddSpan.Context.TraceContext.SetSamplingPriority(samplingPriority, SamplingMechanism.Manual);

        var json = WriteSpan(ddSpan);

        json["flags"]!.Value<int>().Should().Be(expectedFlags);
    }

    [Fact]
    public void WriteSpan_NegativeSamplingPriority_UsesInvariantCulture()
    {
        var originalCulture = Thread.CurrentThread.CurrentCulture;
        try
        {
            var culture = (CultureInfo)CultureInfo.InvariantCulture.Clone();
            culture.NumberFormat.NegativeSign = "NEG";
            Thread.CurrentThread.CurrentCulture = culture;

            // If a culture-sensitive formatting was used, it would produce "NEG1"

            var ddSpan = CreateSpan();
            ddSpan.Context.TraceContext.SetSamplingPriority(SamplingPriorityValues.UserReject, SamplingMechanism.Manual);

            var json = WriteSpan(ddSpan);

            json["attributes"]!.Should().Contain(a => a["key"]!.Value<string>() == "_sampling_priority_v1" && a["value"]!["intValue"]!.Value<string>() == "-1");
        }
        finally
        {
            Thread.CurrentThread.CurrentCulture = originalCulture;
        }
    }

    [Fact]
    public void WriteSpan_WithoutSamplingPriority_OmitsFlags()
    {
        var json = WriteSpan(CreateSpan());

        json["flags"].Should().BeNull();
    }

    private static Span CreateSpan(bool openTelemetrySemanticsEnabled = false, IDatadogTracer? tracer = null)
    {
        var context = new SpanContext(parent: null, new TraceContext(tracer ?? new StubDatadogTracer()), serviceName: "service_name");
        var span = new Span(context, DateTimeOffset.UtcNow, tags: null, links: null, openTelemetrySemanticsEnabled)
        {
            OperationName = "operation_name",
            ResourceName = "resource_name",
        };
        span.SetDuration(TimeSpan.FromMilliseconds(1));
        return span;
    }

    private static JObject WriteSpan(Span span)
    {
        var serializer = new OtlpTracesJsonSerializer();
        var traceChunk = new TraceChunkModel(new SpanCollection(new[] { span }));

        using var stringWriter = new StringWriter();
        using (var writer = new VendorJsonTextWriter(stringWriter))
        {
            writer.WriteStartArray();
            serializer.WriteSpans(writer, traceChunk, emitStartingComma: false);
            writer.WriteEndArray();
        }

        var spans = JArray.Parse(stringWriter.ToString());
        return (JObject)spans[0]!;
    }

    private static JObject WriteAnyValue(object? value)
    {
        using var stringWriter = new StringWriter();
        using (var writer = new VendorJsonTextWriter(stringWriter))
        {
            OtlpTracesJsonSerializer.WriteAnyValue(writer, value);
        }

        return JObject.Parse(stringWriter.ToString());
    }

    private static Tracer CreateTracerWithTagProcessor(ITagProcessor tagProcessor)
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
            traceProcessors: [new TagProcessorTraceProcessor(tagProcessor)]);
        return new TracerWithCustomManager(manager);
    }

    private sealed class TracerWithCustomManager : Tracer
    {
        public TracerWithCustomManager(TracerManager tracerManager)
            : base(tracerManager)
        {
        }
    }

    private sealed class TagProcessorTraceProcessor(ITagProcessor tagProcessor) : ITraceProcessor
    {
        public SpanCollection Process(in SpanCollection trace) => trace;

        public Span Process(Span span) => span;

        public ITagProcessor GetTagProcessor() => tagProcessor;
    }

    private sealed class CallbackTagProcessor(Func<string, string, string> onProcessMeta) : ITagProcessor
    {
        public void ProcessMeta(ref string key, ref string value)
            => value = onProcessMeta(key, value);

        public void ProcessMeta(ref string key, ref int value)
        {
        }

        public void ProcessMetric(ref string key, ref double value)
        {
        }
    }
}
