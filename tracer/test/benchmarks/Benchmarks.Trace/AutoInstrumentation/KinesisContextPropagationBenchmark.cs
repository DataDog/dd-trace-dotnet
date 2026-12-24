// <copyright file="KinesisContextPropagationBenchmark.cs" company="Datadog">
// Unless explicitly stated otherwise all files in this repository are licensed under the Apache 2 License.
// This product includes software developed at Datadog (https://www.datadoghq.com/). Copyright 2017 Datadog, Inc.
// </copyright>
#if NET6_0_OR_GREATER
using System.Collections;
using System.Collections.Generic;
using System.IO;
using System.Text;
using BenchmarkDotNet.Attributes;
using Datadog.Trace;
using Datadog.Trace.ClrProfiler.AutoInstrumentation.AWS.Kinesis;
using Datadog.Trace.Configuration;
using Datadog.Trace.DuckTyping;

namespace Benchmarks.Trace;

/// <summary>
/// Measures Kinesis PutRecords context injection: first record only versus every record.
/// Run with: dotnet run -c Release -f net11.0 -- --filter '*KinesisContextPropagationBenchmark*'
/// </summary>
[MemoryDiagnoser]
[BenchmarkCategory(Constants.TracerCategory)]
public class KinesisContextPropagationBenchmark
{
    private Tracer _tracer;
    private Scope _scope;
    private byte[] _recordBytes;
    private FakePutRecordsRequest _request;
    private IContainsRecords _proxy;

    [Params("500x1KB", "500x10KB", "50x100KB")]
    public string Shape { get; set; }

    [GlobalSetup]
    public void GlobalSetup()
    {
        var config = TracerHelper.DefaultConfig;
        config[ConfigurationKeys.DataStreamsMonitoring.Enabled] = true;
        _tracer = TracerHelper.CreateTracer(config);
        _scope = AwsKinesisCommon.CreateScope(_tracer, "PutRecords", SpanKinds.Producer, null, out _);

        var (count, size) = Shape switch
        {
            "500x1KB" => (500, 1024),
            "500x10KB" => (500, 10 * 1024),
            _ => (50, 100 * 1024),
        };

        _recordBytes = BuildJsonRecord(size);
        var records = new List<FakePutRecordsRequestEntry>(count);
        for (var i = 0; i < count; i++)
        {
            records.Add(new FakePutRecordsRequestEntry { PartitionKey = i.ToString() });
        }

        _request = new FakePutRecordsRequest { StreamName = "stream", Records = records };
        _proxy = _request.DuckCast<IContainsRecords>();
    }

    [GlobalCleanup]
    public void GlobalCleanup()
    {
        _scope?.Dispose();
        _tracer.TracerManager.ShutdownAsync().GetAwaiter().GetResult();
    }

    [Benchmark]
    public void ResetOnly() => ResetRecords();

    [Benchmark(Baseline = true)]
    public void FirstRecordOnly()
    {
        ResetRecords();
        ContextPropagation.InjectTraceIntoData(_tracer, _request.Records[0].DuckCast<IContainsData>(), _scope, "stream");
    }

    [Benchmark]
    public void EveryRecord()
    {
        ResetRecords();
        ContextPropagation.InjectTraceIntoRecords(_tracer, _proxy, _scope, "stream");
    }

    private static byte[] BuildJsonRecord(int size)
    {
        var sb = new StringBuilder("{");
        var i = 0;
        while (sb.Length < size - 40)
        {
            sb.Append(i == 0 ? string.Empty : ",").Append("\"field").Append(i).Append("\":\"value-").Append(i).Append("-abcdef\"");
            i++;
        }

        return Encoding.UTF8.GetBytes(sb.Append('}').ToString());
    }

    private void ResetRecords()
    {
        foreach (FakePutRecordsRequestEntry entry in _request.Records)
        {
            entry.Data = new MemoryStream(_recordBytes, 0, _recordBytes.Length, writable: false, publiclyVisible: true);
        }
    }

    public class FakePutRecordsRequest
    {
        public string StreamName { get; set; }

        public IList Records { get; set; }
    }

    public class FakePutRecordsRequestEntry
    {
        public MemoryStream Data { get; set; }

        public string PartitionKey { get; set; }
    }
}
#endif
