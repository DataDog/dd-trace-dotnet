// <copyright file="ContextPropagationTests.cs" company="Datadog">
// Unless explicitly stated otherwise all files in this repository are licensed under the Apache 2 License.
// This product includes software developed at Datadog (https://www.datadoghq.com/). Copyright 2017 Datadog, Inc.
// </copyright>

using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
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
    public async Task InjectTraceIntoRecords_WithJsonRecords_AddsTraceContextToEveryRecord()
    {
        var request = GeneratePutRecordsRequest(
            new List<MemoryStream>
            {
                ContextPropagation.DictionaryToMemoryStream(PersonDictionary),
                ContextPropagation.DictionaryToMemoryStream(PokemonDictionary),
                ContextPropagation.DictionaryToMemoryStream(PersonDictionary)
            });

        var proxy = request.DuckCast<IPutRecordsRequest>();

        await using var tracer = GetTracer();
        var scope = AwsKinesisCommon.CreateScope(tracer, "PutRecords", SpanKinds.Producer, null, out _);
        ContextPropagation.InjectTraceIntoRecords(tracer, proxy, scope, "streamname");

        var pathwayHashes = new List<ulong>();
        foreach (var entry in proxy.Records)
        {
            var context = ReadInjectedContext(entry.DuckCast<IContainsData>());
            context.Should().NotBeNull();
            context!["x-datadog-trace-id"].Should().Be(scope?.Span.TraceId.ToString());
            var pathway = context["dd-pathway-ctx-base64"].Should().BeOfType<string>().Subject;
            pathwayHashes.Add(PathwayContextEncoder.Decode(Convert.FromBase64String(pathway))!.Value.Hash.Value);
        }

        pathwayHashes.Should().HaveCount(3);
        pathwayHashes.Should().AllBeEquivalentTo(pathwayHashes[0]);
    }

    [Fact]
    public async Task InjectTraceIntoData_WithDateStrings_LeavesThemUnchanged()
    {
        const string timestamp = "2026-12-07T10:15:30.1234567+02:00";
        var proxy = new PutRecordRequest
        {
            StreamName = StreamName,
            Data = new MemoryStream(Encoding.UTF8.GetBytes($"{{\"ts\":\"{timestamp}\",\"name\":\"Jordan Gonzalez\"}}"))
        }.DuckCast<IPutRecordRequest>();

        await using var tracer = GetTracer();
        var scope = AwsKinesisCommon.CreateScope(tracer, "PutRecord", SpanKinds.Producer, null, out _);
        ContextPropagation.InjectTraceIntoData(tracer, proxy, scope, "streamname");

        var json = Encoding.UTF8.GetString(proxy.Data!.ToArray());
        json.Should().Contain($"\"ts\":\"{timestamp}\"");
        json.Should().Contain($"\"{DatadogKey}\"");
    }

#if NET6_0_OR_GREATER
    [Theory]
    [InlineData("{ \"price\" : 1.10, \"exp\": 1e3, \"ts\": \"2026-12-07T10:15:30+02:00\", \"a\": 1, \"a\": 2 }")]
    [InlineData("{\"nested\":{\"_datadog\":\"not top level\"},\"msg\":\"€ — 日本\"}")]
    public async Task InjectTraceIntoData_WithJsonObject_LeavesExistingBytesUnchanged(string json)
    {
        var proxy = new PutRecordRequest { StreamName = StreamName, Data = new MemoryStream(Encoding.UTF8.GetBytes(json)) }.DuckCast<IPutRecordRequest>();

        await using var tracer = GetTracer();
        var scope = AwsKinesisCommon.CreateScope(tracer, "PutRecord", SpanKinds.Producer, null, out _);
        ContextPropagation.InjectTraceIntoData(tracer, proxy, scope, "streamname");

        var output = Encoding.UTF8.GetString(proxy.Data!.ToArray());
        output.Should().StartWith($"{{\"{DatadogKey}\":{{");
        output.Should().EndWith("," + json.Substring(1));
        ReadInjectedContext(proxy)!["x-datadog-trace-id"].Should().Be(scope?.Span.TraceId.ToString());
    }

    [Fact]
    public async Task InjectTraceIntoData_WithUtf8Bom_KeepsBomAndInjects()
    {
        var bom = new byte[] { 0xEF, 0xBB, 0xBF };
        var json = Encoding.UTF8.GetBytes("{\"a\":1}");
        var proxy = new PutRecordRequest { StreamName = StreamName, Data = new MemoryStream([.. bom, .. json]) }.DuckCast<IPutRecordRequest>();

        await using var tracer = GetTracer();
        var scope = AwsKinesisCommon.CreateScope(tracer, "PutRecord", SpanKinds.Producer, null, out _);
        ContextPropagation.InjectTraceIntoData(tracer, proxy, scope, "streamname");

        var output = proxy.Data!.ToArray();
        output.Take(3).Should().Equal(bom);
        Encoding.UTF8.GetString(output, 3, output.Length - 3).Should().StartWith($"{{\"{DatadogKey}\":").And.EndWith(",\"a\":1}");
    }
#endif

    [Fact]
    public async Task InjectTraceIntoData_WithExistingDatadogKey_ReplacesIt()
    {
        var proxy = new PutRecordRequest
        {
            StreamName = StreamName,
            Data = new MemoryStream(Encoding.UTF8.GetBytes("{\"_datadog\":{\"x-datadog-trace-id\":\"1\"},\"a\":1}"))
        }.DuckCast<IPutRecordRequest>();

        await using var tracer = GetTracer();
        var scope = AwsKinesisCommon.CreateScope(tracer, "PutRecord", SpanKinds.Producer, null, out _);
        ContextPropagation.InjectTraceIntoData(tracer, proxy, scope, "streamname");

        var output = Encoding.UTF8.GetString(proxy.Data!.ToArray());
        output.Split([$"\"{DatadogKey}\""], StringSplitOptions.None).Should().HaveCount(2);
        ReadInjectedContext(proxy)!["x-datadog-trace-id"].Should().Be(scope?.Span.TraceId.ToString());
    }

    [Fact]
    public async Task InjectTraceIntoData_WithLenientJson_StillInjects()
    {
        var proxy = new PutRecordRequest { StreamName = StreamName, Data = new MemoryStream(Encoding.UTF8.GetBytes("{'name':'Jordan', /* comment */ 'age':24}")) }.DuckCast<IPutRecordRequest>();

        await using var tracer = GetTracer();
        var scope = AwsKinesisCommon.CreateScope(tracer, "PutRecord", SpanKinds.Producer, null, out _);
        ContextPropagation.InjectTraceIntoData(tracer, proxy, scope, "streamname");

        ReadInjectedContext(proxy).Should().NotBeNull();
    }

    [Theory]
    [InlineData("/* meta */ {\"name\":\"Jordan\"}")]
    [InlineData("// meta\n{\"name\":\"Jordan\"}")]
    public async Task InjectTraceIntoData_WithLeadingComment_StillInjects(string json)
    {
        var proxy = new PutRecordRequest { StreamName = StreamName, Data = new MemoryStream(Encoding.UTF8.GetBytes(json)) }.DuckCast<IPutRecordRequest>();

        await using var tracer = GetTracer();
        var scope = AwsKinesisCommon.CreateScope(tracer, "PutRecord", SpanKinds.Producer, null, out _);
        ContextPropagation.InjectTraceIntoData(tracer, proxy, scope, "streamname");

        ReadInjectedContext(proxy).Should().NotBeNull();
    }

    [Fact]
    public async Task InjectTraceIntoData_WithMultipleJsonObjects_LeavesDataUnchanged()
    {
        const string json = "{\"a\":1}\n{\"b\":2}\n";
        var data = new MemoryStream(Encoding.UTF8.GetBytes(json));
        var proxy = new PutRecordRequest { StreamName = StreamName, Data = data }.DuckCast<IPutRecordRequest>();

        await using var tracer = GetTracer();
        var scope = AwsKinesisCommon.CreateScope(tracer, "PutRecord", SpanKinds.Producer, null, out _);
        ContextPropagation.InjectTraceIntoData(tracer, proxy, scope, "streamname");

        proxy.Data.Should().BeSameAs(data);
        Encoding.UTF8.GetString(proxy.Data!.ToArray()).Should().Be(json);
    }

    [Fact]
    public async Task InjectTraceIntoData_WithMetadataLikePropertiesOnFullParsePath_KeepsThem()
    {
        var proxy = new PutRecordRequest
        {
            StreamName = StreamName,
            Data = new MemoryStream(Encoding.UTF8.GetBytes("{\"$id\":\"order-1\",\"$type\":\"Order\",\"_datadog\":{},\"a\":1}"))
        }.DuckCast<IPutRecordRequest>();

        await using var tracer = GetTracer();
        var scope = AwsKinesisCommon.CreateScope(tracer, "PutRecord", SpanKinds.Producer, null, out _);
        ContextPropagation.InjectTraceIntoData(tracer, proxy, scope, "streamname");

        var output = JsonConvert.DeserializeObject<Dictionary<string, object>>(
            Encoding.UTF8.GetString(proxy.Data!.ToArray()),
            new JsonSerializerSettings { MetadataPropertyHandling = MetadataPropertyHandling.Ignore });
        output.Should().Contain("$id", "order-1").And.Contain("$type", "Order");
        ReadInjectedContext(proxy)!["x-datadog-trace-id"].Should().Be(scope?.Span.TraceId.ToString());
    }

    [Fact]
    public async Task InjectTraceIntoData_WhenPartitionKeyPushesRecordOverLimit_LeavesDataUnchanged()
    {
        const int maxRecordSize = 1024 * 1024;
        var partitionKey = new string('k', 256);
        var emptyBlobRecordLength = (int)ContextPropagation.DictionaryToMemoryStream(new Dictionary<string, object> { { "blob", string.Empty } }).Length;

        await using var tracer = GetTracer();
        var scope = AwsKinesisCommon.CreateScope(tracer, "PutRecord", SpanKinds.Producer, null, out _);

        var probe = ContextPropagation.DictionaryToMemoryStream(PersonDictionary);
        var probeProxy = new PutRecordRequest { StreamName = StreamName, Data = probe }.DuckCast<IPutRecordRequest>();
        ContextPropagation.InjectTraceIntoData(tracer, probeProxy, scope, "streamname");
        var carrierLength = (int)(probeProxy.Data!.Length - probe.Length);
        carrierLength.Should().BeGreaterThan(0);

        MemoryStream NearLimitRecord() => ContextPropagation.DictionaryToMemoryStream(
            new Dictionary<string, object> { { "blob", new string('x', maxRecordSize - carrierLength - 100 - emptyBlobRecordLength) } });

        var withoutKey = new PutRecordRequest { StreamName = StreamName, Data = NearLimitRecord() }.DuckCast<IPutRecordRequest>();
        ContextPropagation.InjectTraceIntoData(tracer, withoutKey, scope, "streamname");
        ReadInjectedContext(withoutKey).Should().NotBeNull();

        var data = NearLimitRecord();
        var withKey = new PutRecordRequest { StreamName = StreamName, PartitionKey = partitionKey, Data = data }.DuckCast<IPutRecordRequest>();
        ContextPropagation.InjectTraceIntoData(tracer, withKey, scope, "streamname");
        withKey.Data.Should().BeSameAs(data);
    }

    [Fact]
    public async Task InjectTraceIntoRecords_WithDisposedStream_DoesNotThrow()
    {
        var disposed = new MemoryStream(Encoding.UTF8.GetBytes("{\"a\":1}"));
        disposed.Dispose();
        var request = GeneratePutRecordsRequest(new List<MemoryStream> { ContextPropagation.DictionaryToMemoryStream(PersonDictionary), disposed });
        var proxy = request.DuckCast<IPutRecordsRequest>();

        await using var tracer = GetTracer();
        var scope = AwsKinesisCommon.CreateScope(tracer, "PutRecords", SpanKinds.Producer, null, out _);

        var act = () => ContextPropagation.InjectTraceIntoRecords(tracer, proxy, scope, "streamname");
        act.Should().NotThrow();
    }

    [Fact]
    public async Task InjectTraceIntoData_WithDisposedStream_DoesNotThrow()
    {
        var disposed = new MemoryStream(Encoding.UTF8.GetBytes("{\"a\":1}"));
        disposed.Dispose();
        var proxy = new PutRecordRequest { StreamName = StreamName, Data = disposed }.DuckCast<IPutRecordRequest>();

        await using var tracer = GetTracer();
        var scope = AwsKinesisCommon.CreateScope(tracer, "PutRecord", SpanKinds.Producer, null, out _);

        var act = () => ContextPropagation.InjectTraceIntoData(tracer, proxy, scope, "streamname");
        act.Should().NotThrow();
    }

    [Fact]
    public async Task InjectTraceIntoRecords_WithSharedStreamOnFullParsePath_InjectsBothRecords()
    {
        var shared = new MemoryStream(Encoding.UTF8.GetBytes("{'name':'Jordan','age':24}"));
        var request = GeneratePutRecordsRequest(new List<MemoryStream> { shared, shared });
        var proxy = request.DuckCast<IPutRecordsRequest>();

        await using var tracer = GetTracer();
        var scope = AwsKinesisCommon.CreateScope(tracer, "PutRecords", SpanKinds.Producer, null, out _);
        ContextPropagation.InjectTraceIntoRecords(tracer, proxy, scope, "streamname");

        ReadInjectedContext(proxy.Records[0].DuckCast<IContainsData>()).Should().NotBeNull();
        ReadInjectedContext(proxy.Records[1].DuckCast<IContainsData>()).Should().NotBeNull();
    }

    [Theory]
    [InlineData("[1,2,3]")]
    [InlineData("{}")]
    [InlineData("  { }  ")]
    [InlineData("\"just a string\"")]
    public async Task InjectTraceIntoData_WithNonObjectOrEmptyObject_LeavesDataUnchanged(string json)
    {
        var data = new MemoryStream(Encoding.UTF8.GetBytes(json));
        var proxy = new PutRecordRequest { StreamName = StreamName, Data = data }.DuckCast<IPutRecordRequest>();

        await using var tracer = GetTracer();
        var scope = AwsKinesisCommon.CreateScope(tracer, "PutRecord", SpanKinds.Producer, null, out _);
        ContextPropagation.InjectTraceIntoData(tracer, proxy, scope, "streamname");

        proxy.Data.Should().BeSameAs(data);
        Encoding.UTF8.GetString(proxy.Data!.ToArray()).Should().Be(json);
    }

    [Fact]
    public async Task InjectTraceIntoData_WithSmallRecordInDefaultMode_SkipsPathwayContext()
    {
        var proxy = new PutRecordRequest { StreamName = StreamName, Data = SmallJsonRecord() }.DuckCast<IPutRecordRequest>();

        await using var tracer = GetTracer();
        var scope = AwsKinesisCommon.CreateScope(tracer, "PutRecord", SpanKinds.Producer, null, out _);
        ContextPropagation.InjectTraceIntoData(tracer, proxy, scope, "streamname");

        var context = ReadInjectedContext(proxy);
        context.Should().ContainKey("x-datadog-trace-id");
        context.Should().NotContainKey("dd-pathway-ctx-base64");
    }

    [Fact]
    public async Task InjectTraceIntoData_WithSmallRecordAndDsmExplicitlyEnabled_AddsPathwayContext()
    {
        var proxy = new PutRecordRequest { StreamName = StreamName, Data = SmallJsonRecord() }.DuckCast<IPutRecordRequest>();

        await using var tracer = GetDsmEnabledTracer();
        var scope = AwsKinesisCommon.CreateScope(tracer, "PutRecord", SpanKinds.Producer, null, out _);
        ContextPropagation.InjectTraceIntoData(tracer, proxy, scope, "streamname");

        ReadInjectedContext(proxy).Should().ContainKey("dd-pathway-ctx-base64");
    }

    [Fact]
    public async Task InjectTraceIntoRecords_WithSmallAndLargeRecordsInDefaultMode_AddsPathwayOnlyToLargeRecords()
    {
        var request = GeneratePutRecordsRequest(
            new List<MemoryStream>
            {
                SmallJsonRecord(),
                ContextPropagation.DictionaryToMemoryStream(PersonDictionary),
                SmallJsonRecord(),
                ContextPropagation.DictionaryToMemoryStream(PokemonDictionary)
            });

        var proxy = request.DuckCast<IPutRecordsRequest>();

        await using var tracer = GetTracer();
        var scope = AwsKinesisCommon.CreateScope(tracer, "PutRecords", SpanKinds.Producer, null, out _);
        ContextPropagation.InjectTraceIntoRecords(tracer, proxy, scope, "streamname");

        var contexts = proxy.Records.Cast<object>().Select(r => ReadInjectedContext(r.DuckCast<IContainsData>())).ToList();
        contexts.Should().OnlyContain(c => c != null && (string)c["x-datadog-trace-id"] == scope!.Span.TraceId.ToString());
        contexts[0].Should().NotContainKey("dd-pathway-ctx-base64");
        contexts[1].Should().ContainKey("dd-pathway-ctx-base64");
        contexts[2].Should().NotContainKey("dd-pathway-ctx-base64");
        contexts[3].Should().ContainKey("dd-pathway-ctx-base64");
    }

    [Fact]
    public async Task InjectTraceIntoRecords_WithMixedRecords_InjectsOnlyJsonRecords()
    {
        var plainData = new MemoryStream(Encoding.UTF8.GetBytes("Jordan Gonzalez"));
        var request = GeneratePutRecordsRequest(
            new List<MemoryStream>
            {
                plainData,
                ContextPropagation.DictionaryToMemoryStream(PokemonDictionary)
            });

        var proxy = request.DuckCast<IPutRecordsRequest>();

        await using var tracer = GetTracer();
        var scope = AwsKinesisCommon.CreateScope(tracer, "PutRecords", SpanKinds.Producer, null, out _);
        ContextPropagation.InjectTraceIntoRecords(tracer, proxy, scope, "streamname");

        var firstRecord = proxy.Records[0].DuckCast<IContainsData>();
        firstRecord.Data.Should().BeSameAs(plainData);
        Encoding.UTF8.GetString(firstRecord.Data!.ToArray()).Should().Be("Jordan Gonzalez");

        ReadInjectedContext(proxy.Records[1].DuckCast<IContainsData>()).Should().NotBeNull();
    }

    [Fact]
    public async Task InjectTraceIntoRecords_NearRequestSizeLimit_StopsInjectingBeforeExceedingIt()
    {
        const int maxRequestSize = 10 * 1024 * 1024;
        const int recordCount = 20;
        const int headroom = 1000;
        var partitionKeyLength = Guid.NewGuid().ToString().Length;
        var emptyBlobRecordLength = ContextPropagation.DictionaryToMemoryStream(new Dictionary<string, object> { { "blob", string.Empty } }).Length;
        var blobLength = ((maxRequestSize - headroom) / recordCount) - partitionKeyLength - (int)emptyBlobRecordLength;

        var records = new List<MemoryStream>();
        for (var i = 0; i < recordCount; i++)
        {
            records.Add(ContextPropagation.DictionaryToMemoryStream(new Dictionary<string, object> { { "blob", new string('x', blobLength) } }));
        }

        var request = GeneratePutRecordsRequest(records);
        var proxy = request.DuckCast<IPutRecordsRequest>();

        await using var tracer = GetTracer();
        var scope = AwsKinesisCommon.CreateScope(tracer, "PutRecords", SpanKinds.Producer, null, out _);
        ContextPropagation.InjectTraceIntoRecords(tracer, proxy, scope, "streamname");

        long totalSize = 0;
        var injected = 0;
        for (var i = 0; i < recordCount; i++)
        {
            var record = proxy.Records[i].DuckCast<IContainsData>();
            totalSize += record.Data!.Length + partitionKeyLength;
            if (ReadInjectedContext(record) is not null)
            {
                injected++;
            }
            else
            {
                record.Data.Should().BeSameAs(records[i]);
            }
        }

        totalSize.Should().BeLessOrEqualTo(maxRequestSize);
        injected.Should().BeInRange(1, recordCount - 1);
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

    private static Dictionary<string, object> ReadInjectedContext(IContainsData record)
    {
        var dataDictionary = JsonConvert.DeserializeObject<Dictionary<string, object>>(Encoding.UTF8.GetString(record.Data!.ToArray()));
        return dataDictionary.TryGetValue(DatadogKey, out var datadogDictionary)
                   ? JsonConvert.DeserializeObject<Dictionary<string, object>>(datadogDictionary.ToString())
                   : null;
    }

    private static ScopedTracer GetTracer(string schemaVersion = "v1")
    {
        var settings = TracerSettings.Create(new() { { ConfigurationKeys.MetadataSchemaVersion, schemaVersion } });
        var writerMock = new Mock<IAgentWriter>();
        var samplerMock = new Mock<ITraceSampler>();
        return TracerHelper.Create(settings, writerMock.Object, samplerMock.Object);
    }

    private static MemoryStream SmallJsonRecord()
        => ContextPropagation.DictionaryToMemoryStream(new Dictionary<string, object> { { "a", 1 } });

    private static ScopedTracer GetDsmEnabledTracer()
    {
        var settings = TracerSettings.Create(new() { { ConfigurationKeys.DataStreamsMonitoring.Enabled, true } });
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
