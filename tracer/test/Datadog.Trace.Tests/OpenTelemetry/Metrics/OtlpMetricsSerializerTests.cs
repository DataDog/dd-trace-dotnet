// <copyright file="OtlpMetricsSerializerTests.cs" company="Datadog">
// Unless explicitly stated otherwise all files in this repository are licensed under the Apache 2 License.
// This product includes software developed at Datadog (https://www.datadoghq.com/). Copyright 2017 Datadog, Inc.
// </copyright>

#if NET6_0_OR_GREATER

using System;
using System.Collections.Generic;
using System.Diagnostics.Metrics;
using System.Globalization;
using System.Linq;
using System.Reflection;
using System.Threading.Tasks;
using Datadog.Trace.Configuration;
using Datadog.Trace.OpenTelemetry.Metrics;
using FluentAssertions;
using Xunit;
using AnyValue = OpenTelemetry.Proto.Common.V1.AnyValue;
using KeyValue = OpenTelemetry.Proto.Common.V1.KeyValue;
using MetricsData = OpenTelemetry.Proto.Metrics.V1.MetricsData;
using NumberDataPoint = OpenTelemetry.Proto.Metrics.V1.NumberDataPoint;
using OtlpMetric = OpenTelemetry.Proto.Metrics.V1.Metric;

namespace Datadog.Trace.Tests.OpenTelemetry.Metrics;

// Shares the MeterListenerTests collection: MeterListener is process-global, so a concurrently
// created Meter would be captured by this pipeline.
[Collection(nameof(MeterListenerTests))]
public class OtlpMetricsSerializerTests
{
    [Theory]
    [InlineData("cumulative", "Cumulative", "Cumulative")]
    [InlineData("delta", "Delta", "Delta")]
    [InlineData("lowmemory", "Delta", "Cumulative")]
    [InlineData("LOWMEMORY", "Delta", "Cumulative")]
    [InlineData("LoWmEmOrY", "Delta", "Cumulative")]
    public async Task SerializedTemporalityMatchesAggregationTemporality(string preference, string syncTemporality, string observableCounterTemporality)
    {
        var expectedSync = Enum.Parse<AggregationTemporality>(syncTemporality);
        var expectedObservableCounter = Enum.Parse<AggregationTemporality>(observableCounterTemporality);

        var settings = TracerSettings.Create(new() { { ConfigurationKeys.OpenTelemetry.ExporterOtlpMetricsTemporalityPreference, preference } });
        var exporter = new InMemoryExporter();
        await using var pipeline = new OtelMetricsPipeline(settings, exporter);
        pipeline.Start();

        using var meter = new Meter("TestMeter");
        long observed = 0;
        var counter = meter.CreateCounter<long>("test.counter");
        meter.CreateObservableCounter("test.async.counter", () => observed);
        var histogram = meter.CreateHistogram<double>("test.histogram");
#if NET7_0_OR_GREATER
        var upDownCounter = meter.CreateUpDownCounter<long>("test.upDownCounter");
        meter.CreateObservableUpDownCounter("test.async.upDownCounter", () => observed);
#endif

        // Two collection cycles, so that delta and cumulative values differ
        foreach (var observation in new long[] { 10, 30 })
        {
            observed = observation;
            counter.Add(5);
            histogram.Record(4);
#if NET7_0_OR_GREATER
            upDownCounter.Add(5);
#endif
            await pipeline.ForceCollectAndExportAsync();
        }

        var lastCycle = exporter.ExportedMetrics.GroupBy(m => m.InstrumentName).Select(g => g.Last()).ToList();
        var exported = MetricsData.Parser.ParseFrom(new OtlpMetricsSerializer(settings).SerializeMetrics(lastCycle))
                                  .ResourceMetrics.SelectMany(r => r.ScopeMetrics).SelectMany(s => s.Metrics)
                                  .ToDictionary(m => m.Name, ReadTemporalityAndValue);

        foreach (var point in lastCycle)
        {
            exported[point.InstrumentName].Temporality.Should().Be(point.AggregationTemporality, point.InstrumentName);
        }

        AssertExported("test.counter", expectedSync, deltaValue: 5, cumulativeValue: 10);
        AssertExported("test.histogram", expectedSync, deltaValue: 4, cumulativeValue: 8);
        AssertExported("test.async.counter", expectedObservableCounter, deltaValue: 20, cumulativeValue: 30);
#if NET7_0_OR_GREATER
        AssertExported("test.upDownCounter", AggregationTemporality.Cumulative, deltaValue: 5, cumulativeValue: 10);
        AssertExported("test.async.upDownCounter", AggregationTemporality.Cumulative, deltaValue: 20, cumulativeValue: 30);
#endif

        void AssertExported(string name, AggregationTemporality temporality, double deltaValue, double cumulativeValue)
        {
            exported[name].Temporality.Should().Be(temporality, name);
            exported[name].Value.Should().Be(temporality == AggregationTemporality.Delta ? deltaValue : cumulativeValue, name);
        }
    }

    [Theory]
    [InlineData((byte)255, 255L)]
    [InlineData((sbyte)-128, -128L)]
    [InlineData((short)-32768, -32768L)]
    [InlineData((ushort)65535, 65535L)]
    [InlineData(200, 200L)]
    [InlineData(443, 443L)]
    [InlineData(0, 0L)]
    [InlineData(-1, -1L)]
    [InlineData(int.MinValue, (long)int.MinValue)]
    [InlineData(uint.MaxValue, (long)uint.MaxValue)]
    [InlineData(long.MinValue, long.MinValue)]
    [InlineData(long.MaxValue, long.MaxValue)]
    public void IntegerAttributesPreserveTheirTypeAndValue(object value, long expected)
    {
        SerializeAttributes(value).Should().AllSatisfy(attribute =>
        {
            attribute.ValueCase.Should().Be(AnyValue.ValueOneofCase.IntValue);
            attribute.IntValue.Should().Be(expected);
        });
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void BooleanAttributesPreserveTheirTypeAndValue(bool value)
    {
        SerializeAttributes(value).Should().AllSatisfy(attribute =>
        {
            attribute.ValueCase.Should().Be(AnyValue.ValueOneofCase.BoolValue);
            attribute.BoolValue.Should().Be(value);
        });
    }

    [Theory]
    [InlineData(1.5f, 1.5d)]
    [InlineData(-2.5d, -2.5d)]
    public void FloatingPointAttributesPreserveTheirTypeAndValue(object value, double expected)
    {
        SerializeAttributes(value).Should().AllSatisfy(attribute =>
        {
            attribute.ValueCase.Should().Be(AnyValue.ValueOneofCase.DoubleValue);
            attribute.DoubleValue.Should().Be(expected);
        });
    }

    [Theory]
    [InlineData("200", "200")]
    [InlineData("", "")]
    [InlineData('A', "A")]
    [InlineData('\0', "\0")]
    [InlineData('\u00e9', "\u00e9")]
    [InlineData(0UL, "0")]
    [InlineData(9223372036854775808UL, "9223372036854775808")]
    [InlineData(ulong.MaxValue, "18446744073709551615")]
    public void StringAttributesMatchOpenTelemetryEncoding(object value, string expected)
    {
        SerializeAttributes(value).Should().AllSatisfy(attribute =>
        {
            attribute.ValueCase.Should().Be(AnyValue.ValueOneofCase.StringValue);
            attribute.StringValue.Should().Be(expected);
        });
    }

    [Fact]
    public void NullAttributesRetainEmptyAnyValue()
    {
        SerializeAttributes(null).Should().AllSatisfy(attribute =>
            attribute.ValueCase.Should().Be(AnyValue.ValueOneofCase.None));
    }

    [Theory]
    [InlineData("en-US")]
    [InlineData("fr-FR")]
    public void StringifiedPrimitivesUseInvariantCulture(string cultureName)
    {
        var originalCulture = CultureInfo.CurrentCulture;
        try
        {
            var culture = (CultureInfo)new CultureInfo(cultureName).Clone();
            culture.NumberFormat.NegativeSign = "NEG";
            CultureInfo.CurrentCulture = culture;

            AssertStringValue(-1234.50m, "-1234.50");
            AssertStringValue(decimal.MinValue, "-79228162514264337593543950335");
            AssertStringValue(decimal.MaxValue, "79228162514264337593543950335");
            AssertStringValue(new IntPtr(-123), "-123");
            AssertStringValue(new UIntPtr(123), "123");
            AssertStringValue(ulong.MaxValue, "18446744073709551615");
        }
        finally
        {
            CultureInfo.CurrentCulture = originalCulture;
        }

        static void AssertStringValue(object value, string expected)
        {
            SerializeAttributes(value).Should().AllSatisfy(attribute =>
            {
                attribute.ValueCase.Should().Be(AnyValue.ValueOneofCase.StringValue);
                attribute.StringValue.Should().Be(expected);
            });
        }
    }

    [Theory]
    [InlineData("en-US")]
    [InlineData("fr-FR")]
    public void PrimitiveOverloadsMatchBoxedAttributeEncoding(string cultureName)
    {
        var originalCulture = CultureInfo.CurrentCulture;
        try
        {
            CultureInfo.CurrentCulture = new CultureInfo(cultureName);

            AssertSameEncoding(long.MinValue);
            AssertSameEncoding(long.MaxValue);
            AssertSameEncoding(0L);
            AssertSameEncoding(1.5d);
            AssertSameEncoding(true);
            AssertSameEncoding(false);
            AssertSameEncoding("value");
            AssertSameEncoding(string.Empty);
            AssertSameEncoding<string>(null);
            AssertSameEncoding(0UL);
            AssertSameEncoding(ulong.MaxValue);
            AssertSameEncoding('A');
            AssertSameEncoding('\0');
            AssertSameEncoding(-1234.50m);
            AssertSameEncoding(new IntPtr(-123));
            AssertSameEncoding(new UIntPtr(123));
        }
        finally
        {
            CultureInfo.CurrentCulture = originalCulture;
        }

        static void AssertSameEncoding<T>(T value)
        {
            var serializer = new OtlpMetricsSerializer(TracerSettings.Create(new()));
            var method = typeof(OtlpMetricsSerializer).GetMethod(
                "SerializeKeyValue", BindingFlags.Instance | BindingFlags.NonPublic, null, [typeof(string), typeof(T)], null);
            // A typed delegate exercises each primitive overload without boxing the call argument.
            var serialize = method.CreateDelegate<Func<string, T, byte[]>>(serializer);
            var actual = KeyValue.Parser.ParseFrom(serialize("attribute", value)).Value;

            SerializeAttributes(value).Should().AllSatisfy(attribute => attribute.Should().Be(actual));
        }
    }

    [Fact]
    public void HttpHistogramAttributesUseIntegerAnyValues()
    {
        var settings = TracerSettings.Create(new());
        var histogram = CreatePoint(InstrumentType.Histogram, new()
        {
            ["http.response.status_code"] = 200,
            ["server.port"] = 443,
        });
        var exported = MetricsData.Parser.ParseFrom(new OtlpMetricsSerializer(settings).SerializeMetrics([histogram]));
        var attributes = exported.ResourceMetrics.Single().ScopeMetrics.Single().Metrics.Single()
                                 .Histogram.DataPoints.Single().Attributes.ToDictionary(a => a.Key, a => a.Value);

        attributes["http.response.status_code"].ValueCase.Should().Be(AnyValue.ValueOneofCase.IntValue);
        attributes["http.response.status_code"].IntValue.Should().Be(200);
        attributes["server.port"].ValueCase.Should().Be(AnyValue.ValueOneofCase.IntValue);
        attributes["server.port"].IntValue.Should().Be(443);
    }

    [Fact]
    public void MeterScopesWithDifferentAttributeTypesAreNotMerged()
    {
        var settings = TracerSettings.Create(new());
        var points = new[]
        {
            CreatePoint(InstrumentType.Counter, new(), [new("attribute", 1)]),
            CreatePoint(InstrumentType.Counter, new(), [new("attribute", "1")]),
        };
        var exported = MetricsData.Parser.ParseFrom(new OtlpMetricsSerializer(settings).SerializeMetrics(points));
        var scopes = exported.ResourceMetrics.Single().ScopeMetrics;

        scopes.Should().HaveCount(2);
        scopes.Select(s => s.Scope.Attributes.Single().Value.ValueCase).Should().BeEquivalentTo(
            new[] { AnyValue.ValueOneofCase.IntValue, AnyValue.ValueOneofCase.StringValue });
        scopes.Single(s => s.Scope.Attributes.Single().Value.ValueCase == AnyValue.ValueOneofCase.IntValue)
              .Scope.Attributes.Single().Value.IntValue.Should().Be(1);
        scopes.Single(s => s.Scope.Attributes.Single().Value.ValueCase == AnyValue.ValueOneofCase.StringValue)
              .Scope.Attributes.Single().Value.StringValue.Should().Be("1");
    }

    private static List<AnyValue> SerializeAttributes(object value)
    {
        var settings = TracerSettings.Create(new());
        KeyValuePair<string, object>[] meterTags = [new("attribute", value)];
        var points = new[] { InstrumentType.Counter, InstrumentType.Gauge, InstrumentType.Histogram }
                    .Select(type => CreatePoint(type, new() { ["attribute"] = value }, meterTags)).ToArray();
        var exported = MetricsData.Parser.ParseFrom(new OtlpMetricsSerializer(settings).SerializeMetrics(points));
        var scope = exported.ResourceMetrics.Single().ScopeMetrics.Single();
        var attributes = new List<AnyValue> { scope.Scope.Attributes.Single().Value };
        foreach (var metric in scope.Metrics)
        {
            attributes.Add(metric.DataCase switch
            {
                OtlpMetric.DataOneofCase.Sum => metric.Sum.DataPoints.Single().Attributes.Single().Value,
                OtlpMetric.DataOneofCase.Gauge => metric.Gauge.DataPoints.Single().Attributes.Single().Value,
                OtlpMetric.DataOneofCase.Histogram => metric.Histogram.DataPoints.Single().Attributes.Single().Value,
                _ => throw new InvalidOperationException("Unexpected metric type"),
            });
        }

        attributes.Should().HaveCount(4, "meter, counter, gauge and histogram attributes all need the same encoding");
        return attributes;
    }

    private static MetricPoint CreatePoint(InstrumentType type, Dictionary<string, object> tags, KeyValuePair<string, object>[] meterTags = null)
        => new($"test.{type}", "TestMeter", "1.0", meterTags ?? [], type, AggregationTemporality.Cumulative, tags)
        {
            SnapshotCount = 1,
            SnapshotSum = 1,
            SnapshotGaugeValue = 1,
        };

    private static (AggregationTemporality? Temporality, double Value) ReadTemporalityAndValue(OtlpMetric metric)
    {
        switch (metric.DataCase)
        {
            case OtlpMetric.DataOneofCase.Sum:
                var point = metric.Sum.DataPoints.Single();
                var value = point.ValueCase == NumberDataPoint.ValueOneofCase.AsInt ? point.AsInt : point.AsDouble;
                return ((AggregationTemporality)metric.Sum.AggregationTemporality, value);
            case OtlpMetric.DataOneofCase.Histogram:
                return ((AggregationTemporality)metric.Histogram.AggregationTemporality, metric.Histogram.DataPoints.Single().Sum);
            default:
                return (null, double.NaN);
        }
    }
}

#endif
