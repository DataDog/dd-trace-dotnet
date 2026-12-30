// <copyright file="ContextPropagationTests.cs" company="Datadog">
// Unless explicitly stated otherwise all files in this repository are licensed under the Apache 2 License.
// This product includes software developed at Datadog (https://www.datadoghq.com/). Copyright 2017 Datadog, Inc.
// </copyright>

using System;
using System.Collections.Generic;
using System.IO;
using System.Text;
using System.Threading.Tasks;
using Amazon.Kinesis.Model;
using Datadog.Trace.Agent;
using Datadog.Trace.ClrProfiler.AutoInstrumentation.AWS.Kinesis;
using Datadog.Trace.Configuration;
using Datadog.Trace.DataStreamsMonitoring;
using Datadog.Trace.DuckTyping;
using Datadog.Trace.Sampling;
using Datadog.Trace.TestHelpers.TestTracer;
using FluentAssertions;
using Moq;
using Newtonsoft.Json;
using Xunit;

namespace Datadog.Trace.ClrProfiler.Managed.Tests.AutoInstrumentation.AWS.Kinesis;

public class ContextPropagationTests
{
    private const string DatadogKey = "_datadog";
    private const string StreamName = "MyStreamName";

    private static readonly Dictionary<string, object> PersonDictionary = new() { { "name", "Jordan" }, { "lastname", "Gonzalez" }, { "city", "NYC" }, { "age", 24 } };
    private static readonly Dictionary<string, object> PokemonDictionary = new() { { "id", 393 }, { "name", "Piplup" }, { "type", "water" } };
    private static readonly byte[] PersonJsonStringBytes = Encoding.UTF8.GetBytes(JsonConvert.SerializeObject(PersonDictionary));
    private static readonly byte[] StreamNameBytes = Encoding.UTF8.GetBytes(StreamName);

    private readonly SpanContext _spanContext;

    public ContextPropagationTests()
    {
        const long upper = 1234567890123456789;
        const ulong lower = 9876543210987654321;

        var traceId = new TraceId(upper, lower);
        ulong spanId = 6766950223540265769;
        _spanContext = new SpanContext(traceId, spanId, 1, "test-kinesis", "serverless");
    }

    public static IEnumerable<object[]> MemoryStreamToDictionaryExpectedData
        => new List<object[]>
        {
            new object[] { PersonJsonStringBytes, PersonDictionary },
            new object[] { StreamNameBytes, null },
        };

    public PutRecordsRequest GeneratePutRecordsRequest(List<MemoryStream> records)
    {
        var request = new PutRecordsRequest
        {
            StreamName = StreamName,
            Records = new List<PutRecordsRequestEntry>()
        };

        foreach (var record in records)
        {
            var entry = new PutRecordsRequestEntry { Data = record, PartitionKey = Guid.NewGuid().ToString() };
            request.Records.Add(entry);
        }

        return request;
    }

    [Fact]
    public async Task InjectTraceIntoData_WithAwsSdkDisabled_SkipsAddingTraceContext()
    {
        var request = GeneratePutRecordsRequest(
            new List<MemoryStream>
            {
                ContextPropagation.DictionaryToMemoryStream(PersonDictionary),
                ContextPropagation.DictionaryToMemoryStream(PokemonDictionary)
            });

        var proxy = request.DuckCast<IPutRecordsRequest>();

        await using var tracer = GetAwsSdkDisabledTracer();
        var scope = AwsKinesisCommon.CreateScope(tracer, "PutRecords", SpanKinds.Producer, null, out var tags);
        ContextPropagation.InjectTraceIntoRecords(tracer, proxy, scope, "streamname");

        var firstRecord = proxy.Records[0].DuckCast<IContainsData>();

        // Naively deserialize in order to not use tracer extraction logic
        var jsonString = Encoding.UTF8.GetString(firstRecord.Data.ToArray());
        var dataDictionary = JsonConvert.DeserializeObject<Dictionary<string, object>>(jsonString);
        var extracted = dataDictionary.TryGetValue(DatadogKey, out var datadogDictionary);
        extracted.Should().BeFalse();
    }

    [Fact]
    public async Task InjectTraceIntoData_WithAwsKinesisDisabled_SkipsAddingTraceContext()
    {
        var request = GeneratePutRecordsRequest(
            new List<MemoryStream>
            {
                ContextPropagation.DictionaryToMemoryStream(PersonDictionary),
                ContextPropagation.DictionaryToMemoryStream(PokemonDictionary)
            });

        var proxy = request.DuckCast<IPutRecordsRequest>();

        await using var tracer = GetAwsKinesisDisabledTracer();
        var scope = AwsKinesisCommon.CreateScope(tracer, "PutRecords", SpanKinds.Producer, null, out var tags);
        ContextPropagation.InjectTraceIntoRecords(tracer, proxy, scope, "streamname");

        var firstRecord = proxy.Records[0].DuckCast<IContainsData>();

        // Naively deserialize in order to not use tracer extraction logic
        var jsonString = Encoding.UTF8.GetString(firstRecord.Data.ToArray());
        var dataDictionary = JsonConvert.DeserializeObject<Dictionary<string, object>>(jsonString);
        var extracted = dataDictionary.TryGetValue(DatadogKey, out var datadogDictionary);
        extracted.Should().BeFalse();
    }

    [Fact]
    public async Task InjectTraceIntoRecords_WithJsonString_AddsTraceContext()
    {
        var request = GeneratePutRecordsRequest(
            new List<MemoryStream>
            {
                ContextPropagation.DictionaryToMemoryStream(PersonDictionary),
                ContextPropagation.DictionaryToMemoryStream(PokemonDictionary)
            });

        var proxy = request.DuckCast<IPutRecordsRequest>();

        await using var tracer = GetTracer();
        var scope = AwsKinesisCommon.CreateScope(tracer, "PutRecords", SpanKinds.Producer, null, out var tags);
        ContextPropagation.InjectTraceIntoRecords(tracer, proxy, scope, "streamname");

        var firstRecord = proxy.Records[0].DuckCast<IContainsData>();

        // Naively deserialize in order to not use tracer extraction logic
        var jsonString = Encoding.UTF8.GetString(firstRecord.Data.ToArray());
        var dataDictionary = JsonConvert.DeserializeObject<Dictionary<string, object>>(jsonString);
        var extracted = dataDictionary.TryGetValue(DatadogKey, out var datadogDictionary);
        extracted.Should().BeTrue();

        // Cast into a Dictionary<string, object> so we can read it properly
        var extractedTraceContext = JsonConvert.DeserializeObject<Dictionary<string, object>>(datadogDictionary?.ToString() ?? string.Empty);

        extractedTraceContext["x-datadog-parent-id"].Should().Be(scope?.Span.SpanId.ToString());
        extractedTraceContext["x-datadog-trace-id"].Should().Be(scope?.Span.TraceId.ToString());
        extractedTraceContext["dd-pathway-ctx-base64"].Should().BeOfType<string>();
    }

    [Fact]
    public async Task InjectTraceIntoRecords_WithString_SkipsAddingTraceContext()
    {
        const string person = "Jordan Gonzalez";
        const string pokemon = "Piplup";
        var request = GeneratePutRecordsRequest(
            new List<MemoryStream>
            {
                new(Encoding.UTF8.GetBytes(person)),
                new(Encoding.UTF8.GetBytes(pokemon))
            });

        var proxy = request.DuckCast<IPutRecordsRequest>();

        await using var tracer = GetTracer();
        var scope = AwsKinesisCommon.CreateScope(tracer, "PutRecords", SpanKinds.Producer, null, out var tags);
        ContextPropagation.InjectTraceIntoRecords(tracer, proxy, scope, "streamname");

        var firstRecord = proxy.Records[0].DuckCast<IContainsData>();

        var data = Encoding.UTF8.GetString(firstRecord.Data.ToArray());
        data.Should().Be("Jordan Gonzalez");
    }

    [Fact]
    public async Task InjectTraceIntoData_WithJsonString_AddsTraceContext()
    {
        var request = new PutRecordRequest
        {
            StreamName = StreamName,
            Data = ContextPropagation.DictionaryToMemoryStream(PersonDictionary)
        };

        var proxy = request.DuckCast<IPutRecordRequest>();

        await using var tracer = GetTracer();
        var scope = AwsKinesisCommon.CreateScope(tracer, "PutRecord", SpanKinds.Producer, null, out var tags);
        ContextPropagation.InjectTraceIntoData(tracer, proxy, scope, "streamname");

        // Naively deserialize in order to not use tracer extraction logic
        var jsonString = Encoding.UTF8.GetString(proxy.Data.ToArray());
        var dataDictionary = JsonConvert.DeserializeObject<Dictionary<string, object>>(jsonString);
        var extracted = dataDictionary.TryGetValue(DatadogKey, out var datadogDictionary);
        extracted.Should().BeTrue();

        // Cast into a Dictionary<string, object> so we can read it properly
        datadogDictionary.Should().NotBeNull();
        var extractedTraceContext = JsonConvert.DeserializeObject<Dictionary<string, object>>(datadogDictionary?.ToString() ?? string.Empty);

        extractedTraceContext["x-datadog-parent-id"].Should().Be(scope?.Span.SpanId.ToString());
        extractedTraceContext["x-datadog-trace-id"].Should().Be(scope?.Span.TraceId.ToString());
        var pathway = extractedTraceContext["dd-pathway-ctx-base64"].Should().BeOfType<string>().Subject;
        var decoded = PathwayContextEncoder.Decode(Convert.FromBase64String(pathway));
        decoded.Should().NotBeNull();
        decoded!.Value.Hash.Should().Be(scope!.Span.Context.PathwayContext!.Value.Hash);
    }

    [Fact]
    public async Task InjectTraceIntoData_WithLegacyHeadersEnabled_DoesNotAddLegacyPathwayHeader()
    {
        var request = new PutRecordRequest
        {
            StreamName = StreamName,
            Data = ContextPropagation.DictionaryToMemoryStream(PersonDictionary)
        };

        var proxy = request.DuckCast<IPutRecordRequest>();

        await using var tracer = GetLegacyHeadersEnabledTracer();
        var scope = AwsKinesisCommon.CreateScope(tracer, "PutRecord", SpanKinds.Producer, null, out var tags);
        ContextPropagation.InjectTraceIntoData(tracer, proxy, scope, "streamname");

        var jsonString = Encoding.UTF8.GetString(proxy.Data.ToArray());
        var dataDictionary = JsonConvert.DeserializeObject<Dictionary<string, object>>(jsonString);
        var extractedTraceContext = JsonConvert.DeserializeObject<Dictionary<string, object>>(dataDictionary[DatadogKey].ToString());

        extractedTraceContext.Should().ContainKey("dd-pathway-ctx-base64");
        extractedTraceContext.Should().NotContainKey("dd-pathway-ctx");
    }

    [Fact]
    public async Task InjectTraceIntoData_WithLargeJsonString_SkipsAddingTraceContext()
    {
        var largeDictionary = new Dictionary<string, object>
        {
            { "person", PersonDictionary },
            { "blob", new string('x', 1024 * 1024) }
        };
        var request = new PutRecordRequest
        {
            StreamName = StreamName,
            Data = ContextPropagation.DictionaryToMemoryStream(largeDictionary)
        };

        var proxy = request.DuckCast<IPutRecordRequest>();

        await using var tracer = GetTracer();
        var scope = AwsKinesisCommon.CreateScope(tracer, "PutRecord", SpanKinds.Producer, null, out var tags);
        ContextPropagation.InjectTraceIntoData(tracer, proxy, scope, "streamname");

        var data = proxy.Data;

        // Length has not changed, therefore, no trace was injected.
        data.Length.Should().Be(request.Data.Length);
        data.Should().BeSameAs(request.Data);
    }

    [Theory]
    [MemberData(nameof(MemoryStreamToDictionaryExpectedData))]
    public void ParseDataObject_ReturnsExpectedValue(byte[] bytes, Dictionary<string, object> expected)
    {
        var memoryStream = new MemoryStream(bytes);
        var result = ContextPropagation.ParseDataObject(memoryStream);
        result.Should().BeEquivalentTo(expected);
    }

    [Fact]
    public void MemoryStreamToDictionary_WithJsonString_ReturnsDictionary()
    {
        // JSON string
        var personMemoryStream = new MemoryStream(PersonJsonStringBytes);
        var personDictionary = ContextPropagation.MemoryStreamToDictionary(personMemoryStream);
        personDictionary.Should().BeEquivalentTo(PersonDictionary);
    }

    [Fact]
    public void MemoryStreamToDictionary_WithNonJsonString_ThrowsException()
    {
        // Anything that is not a JSON string, will throw an error
        var streamNameMemoryStream = new MemoryStream(StreamNameBytes);
        Assert.ThrowsAny<Exception>(() => ContextPropagation.MemoryStreamToDictionary(streamNameMemoryStream));
    }

    [Fact]
    public void DictionaryToMemoryStream_ReturnsMemoryStream()
    {
        var personMemoryStream = ContextPropagation.DictionaryToMemoryStream(PersonDictionary);
        personMemoryStream.Should().NotBeNull();

        personMemoryStream.ToArray().Should().BeEquivalentTo(PersonJsonStringBytes);
    }

    private static ScopedTracer GetTracer(string schemaVersion = "v1")
    {
        var settings = TracerSettings.Create(new() { { ConfigurationKeys.MetadataSchemaVersion, schemaVersion } });
        var writerMock = new Mock<IAgentWriter>();
        var samplerMock = new Mock<ITraceSampler>();
        return TracerHelper.Create(settings, writerMock.Object, samplerMock.Object);
    }

    private static ScopedTracer GetLegacyHeadersEnabledTracer()
    {
        var settings = TracerSettings.Create(new()
        {
            { ConfigurationKeys.DataStreamsMonitoring.Enabled, true },
            { ConfigurationKeys.DataStreamsMonitoring.LegacyHeadersEnabled, true },
        });
        var writerMock = new Mock<IAgentWriter>();
        var samplerMock = new Mock<ITraceSampler>();
        return TracerHelper.Create(settings, writerMock.Object, samplerMock.Object);
    }

    private static ScopedTracer GetAwsSdkDisabledTracer(string schemaVersion = "v1")
    {
        var settings = TracerSettings.Create(new() { { "DD_TRACE_AwsSdk_ENABLED", "false" } });
        var writerMock = new Mock<IAgentWriter>();
        var samplerMock = new Mock<ITraceSampler>();
        return TracerHelper.Create(settings, writerMock.Object, samplerMock.Object);
    }

    private static ScopedTracer GetAwsKinesisDisabledTracer(string schemaVersion = "v1")
    {
        var settings = TracerSettings.Create(new() { { "DD_TRACE_AwsKinesis_ENABLED", "false" } });
        var writerMock = new Mock<IAgentWriter>();
        var samplerMock = new Mock<ITraceSampler>();
        return TracerHelper.Create(settings, writerMock.Object, samplerMock.Object);
    }
}
