// <copyright file="MeterListenerTests.cs" company="Datadog">
// Unless explicitly stated otherwise all files in this repository are licensed under the Apache 2 License.
// This product includes software developed at Datadog (https://www.datadoghq.com/). Copyright 2017 Datadog, Inc.
// </copyright>

#if NET6_0_OR_GREATER

using System;
using System.Collections.Generic;
using System.Diagnostics.Metrics;
using System.Linq;
using System.Threading.Tasks;
using Datadog.Trace.Configuration;
using Datadog.Trace.OpenTelemetry.Metrics;
using FluentAssertions;
using VerifyXunit;
using Xunit;

namespace Datadog.Trace.Tests
{
    // MeterListener is process-global: a started MetricReader enables every instrument whose meter
    // name is not System.*/Microsoft.*, so a concurrently-created Meter anywhere in the process would
    // be captured here and break the exact metric-point counts these tests assert. Serialize the
    // collection so nothing else can publish instruments while a pipeline is live.
    [CollectionDefinition(nameof(MeterListenerTests), DisableParallelization = true)]
    [Collection(nameof(MeterListenerTests))]
    [UsesVerify]
    public class MeterListenerTests
    {
        [Fact]
        public async Task CreatesSeparateMetricPointsForDifferentTagSets()
        {
            var settings = TracerSettings.Create(new());

            var testExporter = new InMemoryExporter();
            await using var pipeline = new OtelMetricsPipeline(settings, testExporter);
            pipeline.Start();

            // Create a test meter
            using var meter = new Meter("TestMeter");

            var defaultTags = new KeyValuePair<string, object>[]
            {
                new("test_attr", "test_value")
            };

            var nonDefaultTags = new KeyValuePair<string, object>[]
            {
                new("test_attr", "non_default_value")
            };

            // Test Counter
            var counter = meter.CreateCounter<long>("test.counter");
            counter.Add(10, defaultTags);
            counter.Add(5, nonDefaultTags);

            // Test Histogram
            var histogram = meter.CreateHistogram<double>("test.histogram");
            histogram.Record(3.5, defaultTags);
            histogram.Record(2.1, nonDefaultTags);

#if NET7_0_OR_GREATER
            // Test UpDownCounter
            var upDownCounter = meter.CreateUpDownCounter<long>("test.upDownCounter");
            upDownCounter.Add(15, defaultTags);
            upDownCounter.Add(-8, nonDefaultTags);
#endif

#if NET9_0_OR_GREATER
            // Test Gauge
            var gauge = meter.CreateGauge<double>("test.gauge");
            gauge.Record(42.0, defaultTags);
            gauge.Record(99.0, nonDefaultTags);
#endif

            // Collect metrics
            await pipeline.ForceCollectAndExportAsync();
            var capturedMetrics = testExporter.ExportedMetrics;

            // Verify we have separate metric points for each tag set
            var counterMetrics = capturedMetrics.Where(m => m.InstrumentName == "test.counter").ToList();
            counterMetrics.Count.Should().Be(2, "Counter should have 2 separate metric points for different tag sets");

            // Verify the actual tag values for counter metrics
            var counterWithTestValue = counterMetrics.FirstOrDefault(m => m.Tags.ContainsKey("test_attr") && m.Tags["test_attr"]?.ToString() == "test_value");
            var counterWithNonDefaultValue = counterMetrics.FirstOrDefault(m => m.Tags.ContainsKey("test_attr") && m.Tags["test_attr"]?.ToString() == "non_default_value");

            counterWithTestValue.Should().NotBeNull("Counter should have a metric point with test_attr=test_value");
            counterWithNonDefaultValue.Should().NotBeNull("Counter should have a metric point with test_attr=non_default_value");

            // Verify SnapshotSum values for counter metrics
            counterWithTestValue!.SnapshotSum.Should().Be(10.0, "Counter with test_value should have SnapshotSum of 10");
            counterWithNonDefaultValue!.SnapshotSum.Should().Be(5.0, "Counter with non_default_value should have SnapshotSum of 5");

            var histogramMetrics = capturedMetrics.Where(m => m.InstrumentName == "test.histogram").ToList();
            histogramMetrics.Count.Should().Be(2, "Histogram should have 2 separate metric points for different tag sets");

            // Verify the actual tag values for histogram metrics
            var histogramWithTestValue = histogramMetrics.FirstOrDefault(m => m.Tags.ContainsKey("test_attr") && m.Tags["test_attr"]?.ToString() == "test_value");
            var histogramWithNonDefaultValue = histogramMetrics.FirstOrDefault(m => m.Tags.ContainsKey("test_attr") && m.Tags["test_attr"]?.ToString() == "non_default_value");

            histogramWithTestValue.Should().NotBeNull("Histogram should have a metric point with test_attr=test_value");
            histogramWithNonDefaultValue.Should().NotBeNull("Histogram should have a metric point with test_attr=non_default_value");

            // Verify RunningSum values for histogram metrics
            histogramWithTestValue!.SnapshotSum.Should().Be(3.5, "Histogram with test_value should have SnapshotSum of 3.5");
            histogramWithNonDefaultValue!.SnapshotSum.Should().Be(2.1, "Histogram with non_default_value should have SnapshotSum of 2.1");

#if NET7_0_OR_GREATER
            var upDownMetrics = capturedMetrics.Where(m => m.InstrumentName == "test.upDownCounter").ToList();
            upDownMetrics.Count.Should().Be(2, "UpDownCounter should have 2 separate metric points for different tag sets");

            // Verify the actual tag values for upDownCounter metrics
            var upDownWithTestValue = upDownMetrics.FirstOrDefault(m => m.Tags.ContainsKey("test_attr") && m.Tags["test_attr"]?.ToString() == "test_value");
            var upDownWithNonDefaultValue = upDownMetrics.FirstOrDefault(m => m.Tags.ContainsKey("test_attr") && m.Tags["test_attr"]?.ToString() == "non_default_value");

            upDownWithTestValue.Should().NotBeNull("UpDownCounter should have a metric point with test_attr=test_value");
            upDownWithNonDefaultValue.Should().NotBeNull("UpDownCounter should have a metric point with test_attr=non_default_value");

            // Verify SnapshotSum values for upDownCounter metrics
            upDownWithTestValue!.SnapshotSum.Should().Be(15.0, "UpDownCounter with test_value should have SnapshotSum of 15");
            upDownWithNonDefaultValue!.SnapshotSum.Should().Be(-8.0, "UpDownCounter with non_default_value should have SnapshotSum of -8");
#endif

#if NET9_0_OR_GREATER
            var gaugeMetrics = capturedMetrics.Where(m => m.InstrumentName == "test.gauge").ToList();
            gaugeMetrics.Count.Should().Be(2, "Gauge should have 2 separate metric points for different tag sets");

            // Verify the actual tag values for gauge metrics
            var gaugeWithTestValue = gaugeMetrics.FirstOrDefault(m => m.Tags.ContainsKey("test_attr") && m.Tags["test_attr"]?.ToString() == "test_value");
            var gaugeWithNonDefaultValue = gaugeMetrics.FirstOrDefault(m => m.Tags.ContainsKey("test_attr") && m.Tags["test_attr"]?.ToString() == "non_default_value");

            gaugeWithTestValue.Should().NotBeNull("Gauge should have a metric point with test_attr=test_value");
            gaugeWithNonDefaultValue.Should().NotBeNull("Gauge should have a metric point with test_attr=non_default_value");

            // Verify SnapshotGaugeValue values for gauge metrics
            gaugeWithTestValue!.SnapshotGaugeValue.Should().Be(42.0, "Gauge with test_value should have SnapshotGaugeValue of 42.0");
            gaugeWithNonDefaultValue!.SnapshotGaugeValue.Should().Be(99.0, "Gauge with non_default_value should have SnapshotGaugeValue of 99.0");
#endif
        }

        [Fact]
        public async Task CapsCardinalityAndAggregatesExcessIntoOverflowPoint()
        {
            // Limit the stream to 3 distinct tag sets so the test stays small and deterministic.
            var settings = TracerSettings.Create(
                new()
                {
                    { ConfigurationKeys.FeatureFlags.OpenTelemetryMetricsCardinalityLimit, "3" },
                });

            var testExporter = new InMemoryExporter();
            await using var pipeline = new OtelMetricsPipeline(settings, testExporter);
            pipeline.Start();

            using var meter = new Meter("TestMeter");
            var counter = meter.CreateCounter<long>("test.counter");

            // First 3 distinct tag sets fill the cardinality budget.
            counter.Add(1, new KeyValuePair<string, object>("k", "v0"));
            counter.Add(1, new KeyValuePair<string, object>("k", "v1"));
            counter.Add(1, new KeyValuePair<string, object>("k", "v2"));

            // Subsequent *new* tag sets are routed to the single overflow point.
            counter.Add(10, new KeyValuePair<string, object>("k", "v3"));
            counter.Add(20, new KeyValuePair<string, object>("k", "v4"));

            // An already-tracked tag set keeps aggregating, even past the limit.
            counter.Add(5, new KeyValuePair<string, object>("k", "v0"));

            await pipeline.ForceCollectAndExportAsync();
            var counterMetrics = testExporter.ExportedMetrics.Where(m => m.InstrumentName == "test.counter").ToList();

            // 3 regular points + 1 overflow point.
            counterMetrics.Count.Should().Be(4, "should keep 3 regular points plus 1 overflow point");

            var overflowPoints = counterMetrics.Where(m => m.Tags.ContainsKey("otel.metric.overflow")).ToList();
            overflowPoints.Count.Should().Be(1, "there should be exactly one overflow point");
            overflowPoints[0].Tags["otel.metric.overflow"].Should().Be("true");
            overflowPoints[0].Tags.Count.Should().Be(1, "the overflow point should carry only the overflow attribute");
            overflowPoints[0].SnapshotSum.Should().Be(30.0, "the overflow point should aggregate the measurements that exceeded the limit (10 + 20)");

            var regularPoints = counterMetrics.Where(m => !m.Tags.ContainsKey("otel.metric.overflow")).ToList();
            regularPoints.Count.Should().Be(3);
            regularPoints
                .Where(m => m.Tags.TryGetValue("k", out var v) && (v?.ToString() == "v3" || v?.ToString() == "v4"))
                .Should().BeEmpty("excess tag sets must not get their own points");

            var v0 = regularPoints.FirstOrDefault(m => m.Tags.TryGetValue("k", out var v) && v?.ToString() == "v0");
            v0.Should().NotBeNull();
            v0!.SnapshotSum.Should().Be(6.0, "the existing v0 point should aggregate both of its measurements (1 + 5)");
        }

        [Fact]
        public async Task DoesNotCreateOverflowPointBelowLimit()
        {
            var settings = TracerSettings.Create(
                new()
                {
                    { ConfigurationKeys.FeatureFlags.OpenTelemetryMetricsCardinalityLimit, "3" },
                });

            var testExporter = new InMemoryExporter();
            await using var pipeline = new OtelMetricsPipeline(settings, testExporter);
            pipeline.Start();

            using var meter = new Meter("TestMeter");
            var counter = meter.CreateCounter<long>("test.counter");

            counter.Add(1, new KeyValuePair<string, object>("k", "v0"));
            counter.Add(1, new KeyValuePair<string, object>("k", "v1"));

            await pipeline.ForceCollectAndExportAsync();
            var counterMetrics = testExporter.ExportedMetrics.Where(m => m.InstrumentName == "test.counter").ToList();

            counterMetrics.Count.Should().Be(2);
            counterMetrics.Should().NotContain(m => m.Tags.ContainsKey("otel.metric.overflow"), "no overflow point should be created below the cardinality limit");
        }

        [Fact]
        public async Task CardinalityCapIsAppliedOverStreamLifetimeAcrossExportCycles()
        {
            // Counters default to Delta temporality: running values reset after each export, but the
            // set of tracked points (and the cardinality count) persist for the lifetime of the stream.
            var settings = TracerSettings.Create(
                new()
                {
                    { ConfigurationKeys.FeatureFlags.OpenTelemetryMetricsCardinalityLimit, "3" },
                });

            var testExporter = new InMemoryExporter();
            await using var pipeline = new OtelMetricsPipeline(settings, testExporter);
            pipeline.Start();

            using var meter = new Meter("TestMeter");
            var counter = meter.CreateCounter<long>("test.counter");

            // Cycle 1: fill the budget (v0, v1, v2) then overflow (v3, v4).
            counter.Add(1, new KeyValuePair<string, object>("k", "v0"));
            counter.Add(1, new KeyValuePair<string, object>("k", "v1"));
            counter.Add(1, new KeyValuePair<string, object>("k", "v2"));
            counter.Add(10, new KeyValuePair<string, object>("k", "v3"));
            counter.Add(20, new KeyValuePair<string, object>("k", "v4"));

            await pipeline.ForceCollectAndExportAsync();
            var cycle1 = testExporter.ExportedMetrics.Where(m => m.InstrumentName == "test.counter").ToList();

            cycle1.Count.Should().Be(4, "cycle 1 should export 3 regular points + 1 overflow point");
            cycle1.Single(m => m.Tags.ContainsKey("otel.metric.overflow")).SnapshotSum.Should().Be(30.0, "overflow should aggregate v3 + v4 (10 + 20)");

            var exportedAfterCycle1 = testExporter.ExportedMetrics.Count;

            // Cycle 2: re-touch an existing regular point (v0) and introduce a brand-new tag set (v5).
            // Because the cap is over the stream lifetime, the budget is still full, so v5 must overflow
            // and must NOT get its own point.
            counter.Add(7, new KeyValuePair<string, object>("k", "v0"));
            counter.Add(3, new KeyValuePair<string, object>("k", "v5"));

            await pipeline.ForceCollectAndExportAsync();
            var cycle2 = testExporter.ExportedMetrics.Skip(exportedAfterCycle1).Where(m => m.InstrumentName == "test.counter").ToList();

            // Only points with new measurements are exported: v0 and the overflow point. v1/v2 had no
            // new data this cycle, so they are omitted.
            cycle2.Count.Should().Be(2, "cycle 2 should export only the points that received new measurements (v0 + overflow)");

            cycle2.Where(m => m.Tags.TryGetValue("k", out var v) && v?.ToString() == "v5")
                  .Should().BeEmpty("a new tag set must still overflow once the lifetime budget is full");

            var v0 = cycle2.Single(m => m.Tags.TryGetValue("k", out var v) && v?.ToString() == "v0");
            v0.SnapshotSum.Should().Be(7.0, "delta temporality resets running values, so v0 reflects only its cycle-2 measurement");

            cycle2.Single(m => m.Tags.ContainsKey("otel.metric.overflow")).SnapshotSum.Should().Be(3.0, "the overflow point's value also resets between delta cycles, so it reflects only v5");
        }

        [Fact]
        public async Task HistogramMeasurementsBeyondLimitAggregateIntoOverflowPoint()
        {
            var settings = TracerSettings.Create(
                new()
                {
                    { ConfigurationKeys.FeatureFlags.OpenTelemetryMetricsCardinalityLimit, "2" },
                });

            var testExporter = new InMemoryExporter();
            await using var pipeline = new OtelMetricsPipeline(settings, testExporter);
            pipeline.Start();

            using var meter = new Meter("TestMeter");
            var histogram = meter.CreateHistogram<double>("test.histogram");

            // First 2 distinct tag sets fill the budget.
            histogram.Record(1.0, new KeyValuePair<string, object>("k", "v0"));
            histogram.Record(1.0, new KeyValuePair<string, object>("k", "v1"));

            // Excess tag sets overflow into a single histogram point that aggregates count/sum/buckets.
            histogram.Record(3.0, new KeyValuePair<string, object>("k", "v2"));
            histogram.Record(7.0, new KeyValuePair<string, object>("k", "v3"));

            await pipeline.ForceCollectAndExportAsync();
            var histogramMetrics = testExporter.ExportedMetrics.Where(m => m.InstrumentName == "test.histogram").ToList();

            histogramMetrics.Count.Should().Be(3, "should keep 2 regular histogram points plus 1 overflow point");

            histogramMetrics
                .Where(m => m.Tags.TryGetValue("k", out var v) && (v?.ToString() == "v2" || v?.ToString() == "v3"))
                .Should().BeEmpty("excess histogram tag sets must not get their own points");

            var overflow = histogramMetrics.Single(m => m.Tags.ContainsKey("otel.metric.overflow"));
            overflow.Tags["otel.metric.overflow"].Should().Be("true");
            overflow.SnapshotCount.Should().Be(2, "the overflow histogram should count both excess measurements (3.0 and 7.0)");
            overflow.SnapshotSum.Should().Be(10.0, "the overflow histogram should sum both excess measurements (3.0 + 7.0)");
        }

        [Fact]
        public async Task ConcurrentRecordingConservesAllMeasurementsAndBoundsCardinality()
        {
            const int threadCount = 8;
            const int perThread = 100;
            const int limit = 50;

            var settings = TracerSettings.Create(
                new()
                {
                    { ConfigurationKeys.FeatureFlags.OpenTelemetryMetricsCardinalityLimit, limit.ToString() },
                });

            var testExporter = new InMemoryExporter();
            await using var pipeline = new OtelMetricsPipeline(settings, testExporter);
            pipeline.Start();

            using var meter = new Meter("TestMeter");
            var counter = meter.CreateCounter<long>("test.counter");

            // Each thread records perThread distinct tag sets (unique across threads), one increment each.
            var tasks = Enumerable.Range(0, threadCount).Select(t => Task.Run(() =>
            {
                for (var i = 0; i < perThread; i++)
                {
                    counter.Add(1, new KeyValuePair<string, object>("k", $"t{t}_v{i}"));
                }
            })).ToArray();

            await Task.WhenAll(tasks);
            await pipeline.ForceCollectAndExportAsync();

            var counterMetrics = testExporter.ExportedMetrics.Where(m => m.InstrumentName == "test.counter").ToList();

            // Conservation: every increment must land somewhere (a regular point or the overflow point),
            // regardless of races. No measurement may be lost.
            counterMetrics.Sum(m => m.SnapshotSum).Should().Be(threadCount * perThread, "every recorded increment must be aggregated into some point");

            counterMetrics.Count(m => m.Tags.ContainsKey("otel.metric.overflow")).Should().Be(1, "the excess measurements collapse into a single overflow point");

            var regularPointCount = counterMetrics.Count(m => !m.Tags.ContainsKey("otel.metric.overflow"));

            // The lock-free counter may let the dictionary exceed the limit by a bounded amount under
            // concurrency (roughly one per racing thread), but never unbounded.
            regularPointCount.Should().BeInRange(limit, limit + threadCount, "regular points should be capped near the limit, with only bounded overshoot from races");
        }

        [Fact]
        public async Task ObservableCounterOverflowSumsAcrossFoldedSeries()
        {
            var settings = TracerSettings.Create(
                new()
                {
                    { ConfigurationKeys.FeatureFlags.OpenTelemetryMetricsCardinalityLimit, "1" },
                });

            var testExporter = new InMemoryExporter();
            await using var pipeline = new OtelMetricsPipeline(settings, testExporter);
            pipeline.Start();

            using var meter = new Meter("TestMeter");

            // The listener processes the returned measurements in array order, so with a limit of 1 the
            // first series ("reg") becomes the regular point and the rest fold into the overflow point.
            meter.CreateObservableCounter<long>("test.obs.counter", () => new[]
            {
                new Measurement<long>(5, new KeyValuePair<string, object>("k", "reg")),
                new Measurement<long>(10, new KeyValuePair<string, object>("k", "o1")),
                new Measurement<long>(20, new KeyValuePair<string, object>("k", "o2")),
            });

            await pipeline.ForceCollectAndExportAsync();
            var metrics = testExporter.ExportedMetrics.Where(m => m.InstrumentName == "test.obs.counter").ToList();

            metrics.Count.Should().Be(2, "1 regular point + 1 overflow point");

            var overflow = metrics.Single(m => m.Tags.ContainsKey("otel.metric.overflow"));
            overflow.SnapshotSum.Should().Be(30.0, "the overflow point must SUM the folded observable series (10 + 20), not overwrite with the last one");

            metrics.Single(m => !m.Tags.ContainsKey("otel.metric.overflow")).SnapshotSum.Should().Be(5.0);
        }

        [Fact]
        public async Task ObservableCounterOverflowComputesDeltaAcrossCycles()
        {
            var settings = TracerSettings.Create(
                new()
                {
                    { ConfigurationKeys.FeatureFlags.OpenTelemetryMetricsCardinalityLimit, "1" },
                });

            var testExporter = new InMemoryExporter();
            await using var pipeline = new OtelMetricsPipeline(settings, testExporter);
            pipeline.Start();

            using var meter = new Meter("TestMeter");

            // Observable counters report cumulative values; mutate the overflowed series between cycles.
            long o1 = 10;
            long o2 = 20;
            meter.CreateObservableCounter<long>("test.obs.counter", () => new[]
            {
                new Measurement<long>(5, new KeyValuePair<string, object>("k", "reg")),
                new Measurement<long>(o1, new KeyValuePair<string, object>("k", "o1")),
                new Measurement<long>(o2, new KeyValuePair<string, object>("k", "o2")),
            });

            // Cycle 1: overflow cumulative = 10 + 20 = 30; first-cycle delta from 0 is 30.
            await pipeline.ForceCollectAndExportAsync();
            var afterCycle1 = testExporter.ExportedMetrics.Count;
            testExporter.ExportedMetrics
                .Single(m => m.InstrumentName == "test.obs.counter" && m.Tags.ContainsKey("otel.metric.overflow"))
                .SnapshotSum.Should().Be(30.0);

            // Cycle 2: overflow cumulative = 15 + 25 = 40; delta = 40 - 30 = 10.
            o1 = 15;
            o2 = 25;
            await pipeline.ForceCollectAndExportAsync();
            testExporter.ExportedMetrics.Skip(afterCycle1)
                .Single(m => m.InstrumentName == "test.obs.counter" && m.Tags.ContainsKey("otel.metric.overflow"))
                .SnapshotSum.Should().Be(10.0, "delta temporality should report the change in the summed bucket cumulative (40 - 30)");
        }

        [Fact]
        public async Task ObservableCounterOverflowCumulativeDoesNotRegressWhenSeriesDrops()
        {
            var settings = TracerSettings.Create(
                new()
                {
                    { ConfigurationKeys.FeatureFlags.OpenTelemetryMetricsCardinalityLimit, "1" },
                    { ConfigurationKeys.OpenTelemetry.ExporterOtlpMetricsTemporalityPreference, "cumulative" },
                });

            var testExporter = new InMemoryExporter();
            await using var pipeline = new OtelMetricsPipeline(settings, testExporter);
            pipeline.Start();

            using var meter = new Meter("TestMeter");

            // "reg" claims the single regular slot; "o1"/"o2" fold into the overflow bucket. A monotonic
            // ObservableCounter must never regress, so when a folded series stops reporting the exported
            // cumulative must hold at its high-water mark rather than dropping with the re-summed total.
            long o1 = 10;
            long o2 = 20;
            bool includeO2 = true;
            meter.CreateObservableCounter<long>("test.obs.counter", () => includeO2
                ? new[]
                {
                    new Measurement<long>(5, new KeyValuePair<string, object>("k", "reg")),
                    new Measurement<long>(o1, new KeyValuePair<string, object>("k", "o1")),
                    new Measurement<long>(o2, new KeyValuePair<string, object>("k", "o2")),
                }
                : new[]
                {
                    new Measurement<long>(5, new KeyValuePair<string, object>("k", "reg")),
                    new Measurement<long>(o1, new KeyValuePair<string, object>("k", "o1")),
                });

            // Cycle 1: overflow cumulative = 10 + 20 = 30.
            await pipeline.ForceCollectAndExportAsync();
            var afterCycle1 = testExporter.ExportedMetrics.Count;
            testExporter.ExportedMetrics
                .Single(m => m.InstrumentName == "test.obs.counter" && m.Tags.ContainsKey("otel.metric.overflow"))
                .SnapshotSum.Should().Be(30.0);

            // Cycle 2: "o2" stops reporting so the raw sum would fall to 10; a monotonic cumulative must
            // not decrease, so it is clamped to the previous high-water mark of 30.
            includeO2 = false;
            await pipeline.ForceCollectAndExportAsync();
            var afterCycle2 = testExporter.ExportedMetrics.Count;
            testExporter.ExportedMetrics.Skip(afterCycle1)
                .Single(m => m.InstrumentName == "test.obs.counter" && m.Tags.ContainsKey("otel.metric.overflow"))
                .SnapshotSum.Should().Be(30.0, "a monotonic cumulative must not regress when a folded series stops reporting");

            // Cycle 3: "o2" returns and both series grow; the cumulative tracks the new higher total (15 + 25).
            includeO2 = true;
            o1 = 15;
            o2 = 25;
            await pipeline.ForceCollectAndExportAsync();
            testExporter.ExportedMetrics.Skip(afterCycle2)
                .Single(m => m.InstrumentName == "test.obs.counter" && m.Tags.ContainsKey("otel.metric.overflow"))
                .SnapshotSum.Should().Be(40.0, "once the raw sum exceeds the high-water mark the cumulative tracks it again");
        }

        [Fact]
        public async Task ObservableCounterOverflowDeltaDoesNotSpikeWhenSeriesDrops()
        {
            var settings = TracerSettings.Create(
                new()
                {
                    { ConfigurationKeys.FeatureFlags.OpenTelemetryMetricsCardinalityLimit, "1" },
                });

            var testExporter = new InMemoryExporter();
            await using var pipeline = new OtelMetricsPipeline(settings, testExporter);
            pipeline.Start();

            using var meter = new Meter("TestMeter");

            // ObservableCounter defaults to delta temporality. When a folded series stops reporting, the
            // raw summed cumulative drops; without the high-water clamp the negative delta would be
            // mistaken for a counter reset and re-emit the whole bucket as one over-counted delta.
            long o1 = 10;
            long o2 = 20;
            bool includeO2 = true;
            meter.CreateObservableCounter<long>("test.obs.counter", () => includeO2
                ? new[]
                {
                    new Measurement<long>(5, new KeyValuePair<string, object>("k", "reg")),
                    new Measurement<long>(o1, new KeyValuePair<string, object>("k", "o1")),
                    new Measurement<long>(o2, new KeyValuePair<string, object>("k", "o2")),
                }
                : new[]
                {
                    new Measurement<long>(5, new KeyValuePair<string, object>("k", "reg")),
                    new Measurement<long>(o1, new KeyValuePair<string, object>("k", "o1")),
                });

            // Cycle 1: cumulative = 30, first-cycle delta from 0 is 30.
            await pipeline.ForceCollectAndExportAsync();
            var afterCycle1 = testExporter.ExportedMetrics.Count;
            testExporter.ExportedMetrics
                .Single(m => m.InstrumentName == "test.obs.counter" && m.Tags.ContainsKey("otel.metric.overflow"))
                .SnapshotSum.Should().Be(30.0);

            // Cycle 2: "o2" stops reporting; the clamped cumulative holds at 30, so the delta is 0 rather
            // than the old over-counted full-bucket value.
            includeO2 = false;
            await pipeline.ForceCollectAndExportAsync();
            var afterCycle2 = testExporter.ExportedMetrics.Count;
            testExporter.ExportedMetrics.Skip(afterCycle1)
                .Single(m => m.InstrumentName == "test.obs.counter" && m.Tags.ContainsKey("otel.metric.overflow"))
                .SnapshotSum.Should().Be(0.0, "a dropped folded series must not spike the delta by re-emitting the whole bucket");

            // Cycle 3: "o2" returns and both grow to 15 + 25 = 40; delta is the real increment 40 - 30 = 10.
            includeO2 = true;
            o1 = 15;
            o2 = 25;
            await pipeline.ForceCollectAndExportAsync();
            testExporter.ExportedMetrics.Skip(afterCycle2)
                .Single(m => m.InstrumentName == "test.obs.counter" && m.Tags.ContainsKey("otel.metric.overflow"))
                .SnapshotSum.Should().Be(10.0, "delta resumes reporting the real increment once the cumulative exceeds the high-water mark");
        }

#if NET7_0_OR_GREATER
        [Fact]
        public async Task ObservableUpDownCounterOverflowMayDecreaseWhenSeriesDrops()
        {
            var settings = TracerSettings.Create(
                new()
                {
                    { ConfigurationKeys.FeatureFlags.OpenTelemetryMetricsCardinalityLimit, "1" },
                });

            var testExporter = new InMemoryExporter();
            await using var pipeline = new OtelMetricsPipeline(settings, testExporter);
            pipeline.Start();

            using var meter = new Meter("TestMeter");

            // ObservableUpDownCounter is non-monotonic (cumulative), so the high-water clamp must NOT apply:
            // when a folded series stops reporting, a genuine decrease of the overflow cumulative is valid.
            long o1 = 10;
            long o2 = 20;
            bool includeO2 = true;
            meter.CreateObservableUpDownCounter<long>("test.obs.updown", () => includeO2
                ? new[]
                {
                    new Measurement<long>(5, new KeyValuePair<string, object>("k", "reg")),
                    new Measurement<long>(o1, new KeyValuePair<string, object>("k", "o1")),
                    new Measurement<long>(o2, new KeyValuePair<string, object>("k", "o2")),
                }
                : new[]
                {
                    new Measurement<long>(5, new KeyValuePair<string, object>("k", "reg")),
                    new Measurement<long>(o1, new KeyValuePair<string, object>("k", "o1")),
                });

            // Cycle 1: cumulative = 10 + 20 = 30.
            await pipeline.ForceCollectAndExportAsync();
            var afterCycle1 = testExporter.ExportedMetrics.Count;
            testExporter.ExportedMetrics
                .Single(m => m.InstrumentName == "test.obs.updown" && m.Tags.ContainsKey("otel.metric.overflow"))
                .SnapshotSum.Should().Be(30.0);

            // Cycle 2: "o2" stops reporting; a non-monotonic counter is allowed to decrease, so the
            // cumulative falls to the current sum of 10 (no clamp).
            includeO2 = false;
            await pipeline.ForceCollectAndExportAsync();
            testExporter.ExportedMetrics.Skip(afterCycle1)
                .Single(m => m.InstrumentName == "test.obs.updown" && m.Tags.ContainsKey("otel.metric.overflow"))
                .SnapshotSum.Should().Be(10.0, "ObservableUpDownCounter is non-monotonic, so the overflow cumulative may legitimately decrease");
        }

        [Fact]
        public async Task ObservableUpDownCounterOverflowSumsCumulative()
        {
            var settings = TracerSettings.Create(
                new()
                {
                    { ConfigurationKeys.FeatureFlags.OpenTelemetryMetricsCardinalityLimit, "1" },
                });

            var testExporter = new InMemoryExporter();
            await using var pipeline = new OtelMetricsPipeline(settings, testExporter);
            pipeline.Start();

            using var meter = new Meter("TestMeter");

            // ObservableUpDownCounter is non-monotonic and cumulative; the overflow bucket should be the
            // cumulative sum of the folded series, including negative contributions.
            meter.CreateObservableUpDownCounter<long>("test.obs.updown", () => new[]
            {
                new Measurement<long>(5, new KeyValuePair<string, object>("k", "reg")),
                new Measurement<long>(10, new KeyValuePair<string, object>("k", "o1")),
                new Measurement<long>(-3, new KeyValuePair<string, object>("k", "o2")),
            });

            await pipeline.ForceCollectAndExportAsync();

            testExporter.ExportedMetrics
                .Single(m => m.InstrumentName == "test.obs.updown" && m.Tags.ContainsKey("otel.metric.overflow"))
                .SnapshotSum.Should().Be(7.0, "the overflow bucket should be the cumulative sum of the folded series (10 + -3)");
        }
#endif

#if NET7_0_OR_GREATER
        [Fact]
        public async Task UpDownCounterOverflowAggregatesCumulativeAcrossCycles()
        {
            var settings = TracerSettings.Create(
                new()
                {
                    { ConfigurationKeys.FeatureFlags.OpenTelemetryMetricsCardinalityLimit, "1" },
                });

            var testExporter = new InMemoryExporter();
            await using var pipeline = new OtelMetricsPipeline(settings, testExporter);
            pipeline.Start();

            using var meter = new Meter("TestMeter");
            var upDown = meter.CreateUpDownCounter<long>("test.updown");

            // "reg" claims the single regular slot; subsequent distinct tag sets fold into the overflow
            // point. UpDownCounter is non-monotonic, so negative contributions are valid.
            upDown.Add(100, new KeyValuePair<string, object>("k", "reg"));
            upDown.Add(10, new KeyValuePair<string, object>("k", "o1"));
            upDown.Add(-3, new KeyValuePair<string, object>("k", "o2"));

            await pipeline.ForceCollectAndExportAsync();
            var afterCycle1 = testExporter.ExportedMetrics.Count;
            testExporter.ExportedMetrics
                .Single(m => m.InstrumentName == "test.updown" && m.Tags.ContainsKey("otel.metric.overflow"))
                .SnapshotSum.Should().Be(7.0, "overflow should sum the folded series including negatives (10 + -3)");

            // UpDownCounter uses Cumulative temporality: the overflow total is not reset between cycles,
            // so a further increment accumulates on top of the previous total.
            upDown.Add(5, new KeyValuePair<string, object>("k", "o1"));
            await pipeline.ForceCollectAndExportAsync();
            testExporter.ExportedMetrics.Skip(afterCycle1)
                .Single(m => m.InstrumentName == "test.updown" && m.Tags.ContainsKey("otel.metric.overflow"))
                .SnapshotSum.Should().Be(12.0, "cumulative temporality keeps accumulating the overflow total across cycles (7 + 5)");
        }
#endif

        [Fact]
        public async Task ObservableGaugeOverflowUsesLastValue()
        {
            var settings = TracerSettings.Create(
                new()
                {
                    { ConfigurationKeys.FeatureFlags.OpenTelemetryMetricsCardinalityLimit, "1" },
                });

            var testExporter = new InMemoryExporter();
            await using var pipeline = new OtelMetricsPipeline(settings, testExporter);
            pipeline.Start();

            using var meter = new Meter("TestMeter");

            // Gauges are not summable; when distinct series fold into the overflow point, last-value-wins
            // is the accepted (lossy) behavior. The listener processes measurements in array order, so the
            // last overflowed series ("o2") deterministically wins.
            meter.CreateObservableGauge<long>("test.obs.gauge", () => new[]
            {
                new Measurement<long>(5, new KeyValuePair<string, object>("k", "reg")),
                new Measurement<long>(10, new KeyValuePair<string, object>("k", "o1")),
                new Measurement<long>(20, new KeyValuePair<string, object>("k", "o2")),
            });

            await pipeline.ForceCollectAndExportAsync();
            testExporter.ExportedMetrics
                .Single(m => m.InstrumentName == "test.obs.gauge" && m.Tags.ContainsKey("otel.metric.overflow"))
                .SnapshotGaugeValue.Should().Be(20.0, "gauge overflow keeps the last folded series value, not a sum");
        }

#if NET9_0_OR_GREATER
        [Fact]
        public async Task GaugeOverflowUsesLastValue()
        {
            var settings = TracerSettings.Create(
                new()
                {
                    { ConfigurationKeys.FeatureFlags.OpenTelemetryMetricsCardinalityLimit, "1" },
                });

            var testExporter = new InMemoryExporter();
            await using var pipeline = new OtelMetricsPipeline(settings, testExporter);
            pipeline.Start();

            using var meter = new Meter("TestMeter");
            var gauge = meter.CreateGauge<long>("test.gauge");

            // "reg" claims the regular slot; the remaining records fold into the overflow point, where
            // last-value-wins applies (gauges are not summable).
            gauge.Record(5, new KeyValuePair<string, object>("k", "reg"));
            gauge.Record(10, new KeyValuePair<string, object>("k", "o1"));
            gauge.Record(20, new KeyValuePair<string, object>("k", "o2"));

            await pipeline.ForceCollectAndExportAsync();
            testExporter.ExportedMetrics
                .Single(m => m.InstrumentName == "test.gauge" && m.Tags.ContainsKey("otel.metric.overflow"))
                .SnapshotGaugeValue.Should().Be(20.0, "gauge overflow keeps the last recorded value among folded series");
        }
#endif

        [Theory]
        [InlineData("counter", "delta", 1.0, 0.0)]
        [InlineData("counter", "cumulative", 8.0, 5.0)]
        [InlineData("counter", "lowmemory", 8.0, 5.0)]
#if NET7_0_OR_GREATER
        [InlineData("updowncounter", "delta", 8.0, 5.0)]
        [InlineData("updowncounter", "cumulative", 8.0, 5.0)]
#endif
        public async Task ObservableCounterExportsObservedSeriesEvenWhenUnchanged(string instrument, string temporalityPreference, double expectedChangedSum, double expectedUnchangedSum)
        {
            var settings = TracerSettings.Create(
                new()
                {
                    { ConfigurationKeys.OpenTelemetry.ExporterOtlpMetricsTemporalityPreference, temporalityPreference },
                });

            var testExporter = new InMemoryExporter();
            await using var pipeline = new OtelMetricsPipeline(settings, testExporter);
            pipeline.Start();

            using var meter = new Meter("TestMeter");

            // "dropped" is only observed in the first collection.
            var cycle = 1;
            IEnumerable<Measurement<long>> Observe()
            {
                yield return new Measurement<long>(cycle == 1 ? 7 : 8, new KeyValuePair<string, object>("pool", "changed"));
                yield return new Measurement<long>(5, new KeyValuePair<string, object>("pool", "unchanged"));
                if (cycle == 1)
                {
                    yield return new Measurement<long>(3, new KeyValuePair<string, object>("pool", "dropped"));
                }
            }

            const string name = "test.obs.unchanged";
            if (instrument == "counter")
            {
                meter.CreateObservableCounter<long>(name, Observe);
            }
#if NET7_0_OR_GREATER
            else
            {
                meter.CreateObservableUpDownCounter<long>(name, Observe);
            }
#endif

            await pipeline.ForceCollectAndExportAsync();
            var afterCycle1 = testExporter.ExportedMetrics.Count;
            testExporter.ExportedMetrics
                .Where(m => m.InstrumentName == name)
                .Select(m => (string)m.Tags["pool"])
                .Should().BeEquivalentTo("changed", "unchanged", "dropped");

            cycle = 2;
            await pipeline.ForceCollectAndExportAsync();
            var secondExport = testExporter.ExportedMetrics.Skip(afterCycle1)
                .Where(m => m.InstrumentName == name)
                .ToDictionary(m => (string)m.Tags["pool"], m => m.SnapshotSum);

            secondExport.Should().BeEquivalentTo(
                new Dictionary<string, double>
                {
                    ["changed"] = expectedChangedSum,
                    ["unchanged"] = expectedUnchangedSum,
                });
        }

        [Theory]
        [InlineData("counter", "cumulative", true)]
        [InlineData("histogram", "cumulative", true)]
        [InlineData("counter", "delta", false)]
        [InlineData("histogram", "delta", false)]
#if NET7_0_OR_GREATER
        [InlineData("updowncounter", "delta", true)]
        [InlineData("updowncounter", "cumulative", true)]
#endif
#if NET9_0_OR_GREATER
        [InlineData("gauge", "cumulative", true)]
        [InlineData("gauge", "lowmemory", true)]
        [InlineData("gauge", "delta", false)]
#endif
        public async Task SynchronousCumulativeSeriesIsExportedWithoutNewMeasurements(string instrument, string temporalityPreference, bool expectedExported)
        {
            var settings = TracerSettings.Create(
                new()
                {
                    { ConfigurationKeys.OpenTelemetry.ExporterOtlpMetricsTemporalityPreference, temporalityPreference },
                });

            var testExporter = new InMemoryExporter();
            await using var pipeline = new OtelMetricsPipeline(settings, testExporter);
            pipeline.Start();

            using var meter = new Meter("TestMeter");
            const string name = "test.sync.carried";
            var tag = new KeyValuePair<string, object>("pool", "steady");
            switch (instrument)
            {
                case "counter":
                    meter.CreateCounter<long>(name).Add(5, tag);
                    break;
                case "histogram":
                    meter.CreateHistogram<long>(name).Record(5, tag);
                    break;
#if NET7_0_OR_GREATER
                case "updowncounter":
                    meter.CreateUpDownCounter<long>(name).Add(5, tag);
                    break;
#endif
#if NET9_0_OR_GREATER
                case "gauge":
                    meter.CreateGauge<long>(name).Record(5, tag);
                    break;
#endif
            }

            await pipeline.ForceCollectAndExportAsync();
            testExporter.ExportedMetrics.Single(m => m.InstrumentName == name).SnapshotSum.Should().Be(5.0);

            // Two more collections without any new measurement.
            for (var cycle = 2; cycle <= 3; cycle++)
            {
                var before = testExporter.ExportedMetrics.Count;
                await pipeline.ForceCollectAndExportAsync();
                var exported = testExporter.ExportedMetrics.Skip(before).Where(m => m.InstrumentName == name).ToList();

                if (expectedExported)
                {
                    var point = exported.Should().ContainSingle().Subject;
                    point.SnapshotSum.Should().Be(5.0);
                    if (instrument == "histogram")
                    {
                        point.SnapshotCount.Should().Be(1);
                    }
                    else if (instrument == "gauge")
                    {
                        point.SnapshotGaugeValue.Should().Be(5.0);
                    }
                }
                else
                {
                    exported.Should().BeEmpty();
                }
            }
        }

        [Fact]
        public void SynchronousCumulativePointIsOnlyCarriedForwardOnceExported()
        {
            var point = new MetricPoint("test.sync.point", "TestMeter", string.Empty, [], InstrumentType.Counter, AggregationTemporality.Cumulative, new Dictionary<string, object>());

            // A point can be collected after it is created but before its first measurement is recorded.
            point.HasDataToExport().Should().BeFalse();

            point.UpdateCounter(5);
            point.HasDataToExport().Should().BeTrue();
            point.CreateSnapshotAndReset().SnapshotSum.Should().Be(5.0);

            point.HasDataToExport().Should().BeTrue();
            point.CreateSnapshotAndReset().SnapshotSum.Should().Be(5.0);
        }

        [Theory]
        [InlineData("test.ascii.name_1/x-y", true)]
        [InlineData("test.requ\u00EAtes", false)]   // ê: a letter, but not ASCII
        [InlineData("\u00E9clair.count", false)]   // non-ASCII first character
        [InlineData("test.count\u0131", false)]    // dotless ı
        // Kelvin sign, rejected on purpose: OTel .NET's case-insensitive name regex probably accepts it (it
        // case-folds to ASCII k), but the spec only allows ASCII names.
        [InlineData("test.\u212Aelvin", false)]
        [InlineData("test.count\u0662", false)]    // Arabic-Indic digit two: a digit, but not ASCII
        public async Task OnlyAsciiInstrumentNamesAreExported(string name, bool exported)
        {
            var settings = TracerSettings.Create(new());

            var testExporter = new InMemoryExporter();
            await using var pipeline = new OtelMetricsPipeline(settings, testExporter);
            pipeline.Start();

            using var meter = new Meter("TestMeter.AsciiNames");
            meter.CreateCounter<long>(name).Add(1);

            await pipeline.ForceCollectAndExportAsync();
            testExporter.ExportedMetrics.Any(m => m.InstrumentName == name).Should().Be(exported);
        }

        [Fact]
        public async Task RecreatedInstrumentIsSubscribedAgain()
        {
            var settings = TracerSettings.Create(
                new()
                {
                    { ConfigurationKeys.OpenTelemetry.ExporterOtlpMetricsTemporalityPreference, "cumulative" },
                });

            var testExporter = new InMemoryExporter();
            await using var pipeline = new OtelMetricsPipeline(settings, testExporter);
            pipeline.Start();

            const string meterName = "TestMeter.Recreated";
            const string name = "test.sync.recreated";
            var oldMeter = new Meter(meterName);
            oldMeter.CreateCounter<long>(name).Add(5);
            await pipeline.ForceCollectAndExportAsync();
            oldMeter.Dispose();

            // A new instrument with the same identity is a new series, not the old one.
            using var newMeter = new Meter(meterName);
            newMeter.CreateCounter<long>(name).Add(3);

            var before = testExporter.ExportedMetrics.Count;
            await pipeline.ForceCollectAndExportAsync();
            testExporter.ExportedMetrics.Skip(before).Where(m => m.InstrumentName == name).Select(m => m.SnapshotSum)
                .Should().BeEquivalentTo([5.0, 3.0]);

            before = testExporter.ExportedMetrics.Count;
            await pipeline.ForceCollectAndExportAsync();
            testExporter.ExportedMetrics.Skip(before).Single(m => m.InstrumentName == name).SnapshotSum.Should().Be(3.0);
        }

        [Fact]
        public async Task InstrumentsWhoseNamesDifferOnlyInCaseShareTheFirstSeenNameStream()
        {
            // Arrange
            var settings = TracerSettings.Create(new());

            var testExporter = new InMemoryExporter();
            await using var pipeline = new OtelMetricsPipeline(settings, testExporter);
            pipeline.Start();

            var meter = new Meter("TestMeter");

            // Create instruments with same name but different casing within the same meter
            var counter1 = meter.CreateCounter<long>("duplicate.test.counter");
            var counter2 = meter.CreateCounter<long>("DUPLICATE.TEST.COUNTER"); // Different casing, same meter

            counter1.Add(1, new KeyValuePair<string, object>("tag1", "value1"));
            counter2.Add(2, new KeyValuePair<string, object>("tag2", "value2"));

            await pipeline.ForceCollectAndExportAsync();

            // Both instruments record into the first one's stream.
            testExporter.ExportedMetrics.Select(m => (m.InstrumentName, m.SnapshotSum))
                .Should().BeEquivalentTo([("duplicate.test.counter", 1.0), ("duplicate.test.counter", 2.0)]);
        }

        [Fact]
        public async Task InstrumentsWithTheSameIdentityShareOneStreamUntilTheLastIsDisposed()
        {
            var settings = TracerSettings.Create(
                new()
                {
                    { ConfigurationKeys.OpenTelemetry.ExporterOtlpMetricsTemporalityPreference, "cumulative" },
                });

            var testExporter = new InMemoryExporter();
            await using var pipeline = new OtelMetricsPipeline(settings, testExporter);
            pipeline.Start();

            const string meterName = "TestMeter.SameIdentity";
            const string name = "test.sync.same.identity";
            using var oldMeter = new Meter(meterName);
            using var newMeter = new Meter(meterName);
            var oldCounter = oldMeter.CreateCounter<long>(name);
            var newCounter = newMeter.CreateCounter<long>(name);

            oldCounter.Add(1);
            newCounter.Add(2);
            await pipeline.ForceCollectAndExportAsync();
            testExporter.ExportedMetrics.Single(m => m.InstrumentName == name).SnapshotSum.Should().Be(3.0);

            // The stream outlives the first Meter while the second instrument still records into it.
            oldMeter.Dispose();
            newCounter.Add(4);
            var before = testExporter.ExportedMetrics.Count;
            await pipeline.ForceCollectAndExportAsync();
            testExporter.ExportedMetrics.Skip(before).Single(m => m.InstrumentName == name).SnapshotSum.Should().Be(7.0);
        }

        [Fact]
        public async Task IntegerAndFloatingPointInstrumentsWithTheSameNameAreSeparateStreams()
        {
            var settings = TracerSettings.Create(new());

            var testExporter = new InMemoryExporter();
            await using var pipeline = new OtelMetricsPipeline(settings, testExporter);
            pipeline.Start();

            const string meterName = "TestMeter.NumberType";
            const string name = "test.sync.number.type";
            using var longMeter = new Meter(meterName);
            using var doubleMeter = new Meter(meterName);
            longMeter.CreateCounter<long>(name).Add(1);
            doubleMeter.CreateCounter<double>(name).Add(0.5);

            await pipeline.ForceCollectAndExportAsync();
            testExporter.ExportedMetrics.Where(m => m.InstrumentName == name).Select(m => (m.IsLongType, m.SnapshotSum))
                .Should().BeEquivalentTo([(true, 1.0), (false, 0.5)]);
        }

        [Fact]
        public async Task ObservableInstrumentsWithTheSameIdentityOverwriteEachOther()
        {
            var settings = TracerSettings.Create(
                new()
                {
                    { ConfigurationKeys.OpenTelemetry.ExporterOtlpMetricsTemporalityPreference, "cumulative" },
                });

            var testExporter = new InMemoryExporter();
            await using var pipeline = new OtelMetricsPipeline(settings, testExporter);
            pipeline.Start();

            const string meterName = "TestMeter.SameIdentityObservable";
            const string name = "test.async.same.identity";
            using var meter1 = new Meter(meterName);
            using var meter2 = new Meter(meterName);
            meter1.CreateObservableCounter(name, () => 100L);
            meter2.CreateObservableCounter(name, () => 5L);

            // As in OTel .NET, the last observation wins: the values are not summed.
            await pipeline.ForceCollectAndExportAsync();
            testExporter.ExportedMetrics.Single(m => m.InstrumentName == name).SnapshotSum.Should().BeOneOf(100.0, 5.0);

            // The second instrument records into the shared stream: it keeps reporting once the first meter is disposed.
            meter1.Dispose();
            var before = testExporter.ExportedMetrics.Count;
            await pipeline.ForceCollectAndExportAsync();
            testExporter.ExportedMetrics.Skip(before).Single(m => m.InstrumentName == name).SnapshotSum.Should().Be(5.0);
        }

#if NET8_0_OR_GREATER
        [Fact]
        public void StreamNamesIgnoreCaseOnlyInTheInstrumentName()
        {
            // The duplicate-stream warning fires when two streams' names are equal under StreamNameComparer.
            var comparer = MetricReaderHandler.StreamNameComparer;
            using var prodMeter = new Meter("TestMeter.StreamName", null, [new KeyValuePair<string, object>("env", "Prod")]);
            using var lowerProdMeter = new Meter("TestMeter.StreamName", null, [new KeyValuePair<string, object>("env", "prod")]);

            // Meter tags that differ only in case: separate streams with separate names, so no warning.
            var prod = new MetricStreamIdentity(prodMeter.CreateCounter<long>("requests"), InstrumentType.Counter);
            var lowerProd = new MetricStreamIdentity(lowerProdMeter.CreateCounter<long>("requests"), InstrumentType.Counter);
            prod.Should().NotBe(lowerProd);
            comparer.Equals(prod.MetricStreamName, lowerProd.MetricStreamName).Should().BeFalse();

            // Instrument names that differ only in case, in separate streams (integer and floating-point):
            // the same stream name, so the warning still fires.
            var doubleRequests = new MetricStreamIdentity(prodMeter.CreateCounter<double>("REQUESTS"), InstrumentType.Counter);
            prod.Should().NotBe(doubleRequests);
            comparer.Equals(prod.MetricStreamName, doubleRequests.MetricStreamName).Should().BeTrue();
        }
#endif

#if NET8_0_OR_GREATER
        [Theory]
        [InlineData(1, 1L, true)]     // int and long: not Equals, both exported as "1"
        [InlineData(null, "", true)]  // both exported as an empty string
        [InlineData(1, 2, false)]     // exported differently: separate streams
        public async Task InstrumentsFromMetersWhoseTagValuesAreExportedAlikeShareOneStream(object firstValue, object secondValue, bool shareOneStream)
        {
            var settings = TracerSettings.Create(new());

            var testExporter = new InMemoryExporter();
            await using var pipeline = new OtelMetricsPipeline(settings, testExporter);
            pipeline.Start();

            const string name = "test.sync.tag.value.text";
            using var firstMeter = new Meter("TestMeter.TagValueText", null, [new KeyValuePair<string, object>("region", firstValue)]);
            using var secondMeter = new Meter("TestMeter.TagValueText", null, [new KeyValuePair<string, object>("region", secondValue)]);
            firstMeter.CreateCounter<long>(name).Add(5);
            secondMeter.CreateCounter<long>(name).Add(3);

            await pipeline.ForceCollectAndExportAsync();
            var sums = testExporter.ExportedMetrics.Where(m => m.InstrumentName == name).Select(m => m.SnapshotSum);
            if (shareOneStream)
            {
                sums.Should().Equal(8.0);
            }
            else
            {
                sums.Should().BeEquivalentTo([5.0, 3.0]);
            }
        }
#endif

#if NET8_0_OR_GREATER
        [Fact]
        public async Task InstrumentsFromATaggedMeterWithTheSameIdentityShareOneStream()
        {
            var settings = TracerSettings.Create(new());

            var testExporter = new InMemoryExporter();
            await using var pipeline = new OtelMetricsPipeline(settings, testExporter);
            pipeline.Start();

            const string name = "test.sync.tagged.meter";
            // Two meters with equal tags: on .NET 9+, a Meter returns its cached instrument for an identical second creation.
            using var meter1 = new Meter("TestMeter.Tagged", null, [new KeyValuePair<string, object>("meter.tag", "value")]);
            using var meter2 = new Meter("TestMeter.Tagged", null, [new KeyValuePair<string, object>("meter.tag", "value")]);
            meter1.CreateCounter<long>(name).Add(1);
            meter2.CreateCounter<long>(name).Add(2);

            await pipeline.ForceCollectAndExportAsync();
            testExporter.ExportedMetrics.Single(m => m.InstrumentName == name).SnapshotSum.Should().Be(3.0);
        }

        [Fact]
        public async Task MeterTagValueThatThrowsDoesNotEscapeIntoTheApplication()
        {
            var settings = TracerSettings.Create(new());

            var testExporter = new InMemoryExporter();
            await using var pipeline = new OtelMetricsPipeline(settings, testExporter);
            pipeline.Start();

            const string name = "test.throwing.meter.tag";
            using var meter = new Meter("TestMeter.ThrowingTag", null, [new KeyValuePair<string, object>("meter.tag", new ThrowingTagValue())]);

            var createCounter = () => meter.CreateCounter<long>(name).Add(1);
            createCounter.Should().NotThrow();

            await pipeline.ForceCollectAndExportAsync();
            testExporter.ExportedMetrics.Should().NotContain(m => m.InstrumentName == name);
        }
#endif

        [Fact]
        public async Task CapturesAllMetricsWithCorrectTemporality_Default()
        {
            await CapturesAllMetricsWithCorrectTemporality(
                temporalityPreference: null,
                expectedCounterTemporality: AggregationTemporality.Delta,
                expectedUpDownTemporality: AggregationTemporality.Cumulative,
                expectedHistogramTemporality: AggregationTemporality.Delta,
                expectedObservableCounterTemporality: AggregationTemporality.Delta,
                expectedObservableGaugeTemporality: null,
                expectedObservableUpDownTemporality: AggregationTemporality.Cumulative,
                expectedGaugeTemporality: null);
        }

        [Fact]
        public async Task CapturesAllMetricsWithCorrectTemporality_DeltaPreference()
        {
            await CapturesAllMetricsWithCorrectTemporality(
                temporalityPreference: "delta",
                expectedCounterTemporality: AggregationTemporality.Delta,
                expectedUpDownTemporality: AggregationTemporality.Cumulative,
                expectedHistogramTemporality: AggregationTemporality.Delta,
                expectedObservableCounterTemporality: AggregationTemporality.Delta,
                expectedObservableGaugeTemporality: null,
                expectedObservableUpDownTemporality: AggregationTemporality.Cumulative,
                expectedGaugeTemporality: null);
        }

        [Fact]
        public async Task CapturesAllMetricsWithCorrectTemporality_CumulativePreference()
        {
            await CapturesAllMetricsWithCorrectTemporality(
                temporalityPreference: "cumulative",
                expectedCounterTemporality: AggregationTemporality.Cumulative,
                expectedUpDownTemporality: AggregationTemporality.Cumulative,
                expectedHistogramTemporality: AggregationTemporality.Cumulative,
                expectedObservableCounterTemporality: AggregationTemporality.Cumulative,
                expectedObservableGaugeTemporality: null,
                expectedObservableUpDownTemporality: AggregationTemporality.Cumulative,
                expectedGaugeTemporality: AggregationTemporality.Cumulative);
        }

        [Fact]
        public async Task CapturesAllMetricsWithCorrectTemporality_LowMemoryPreference()
        {
            await CapturesAllMetricsWithCorrectTemporality(
                temporalityPreference: "lowmemory",
                expectedCounterTemporality: AggregationTemporality.Delta,
                expectedUpDownTemporality: AggregationTemporality.Cumulative,
                expectedHistogramTemporality: AggregationTemporality.Delta,
                expectedObservableCounterTemporality: AggregationTemporality.Cumulative,
                expectedObservableGaugeTemporality: null,
                expectedObservableUpDownTemporality: AggregationTemporality.Cumulative,
                expectedGaugeTemporality: AggregationTemporality.Cumulative);
        }

        private async Task CapturesAllMetricsWithCorrectTemporality(
            string temporalityPreference,
            AggregationTemporality expectedCounterTemporality,
            AggregationTemporality expectedUpDownTemporality,
            AggregationTemporality expectedHistogramTemporality,
            AggregationTemporality expectedObservableCounterTemporality,
            AggregationTemporality? expectedObservableGaugeTemporality,
            AggregationTemporality expectedObservableUpDownTemporality,
            AggregationTemporality? expectedGaugeTemporality)
        {
            var settings = TracerSettings.Create(
                new()
                {
                    { ConfigurationKeys.OpenTelemetry.ExporterOtlpMetricsTemporalityPreference, temporalityPreference },
                });

            var testExporter = new InMemoryExporter();
            await using var pipeline = new OtelMetricsPipeline(settings, testExporter);
            pipeline.Start();

            // Create a test meter
            using var meter = new Meter("TestMeter");

            var testTags = new KeyValuePair<string, object>[]
            {
                new("http.method", "GET"),
                new("rid", "1234567890")
            };

            var counter = meter.CreateCounter<long>("test.counter");
            meter.CreateObservableCounter<long>("test.async.counter", () => 22L);
            meter.CreateObservableGauge<double>("test.async.gauge", () => 88L);
            var histogram = meter.CreateHistogram<double>("test.histogram");

            counter.Add(11L, testTags);
            histogram.Record(33L, testTags);

            var expectedMetricsCount = 4;

#if NET7_0_OR_GREATER
            var upDownCounter = meter.CreateUpDownCounter<long>("test.upDownCounter");
            meter.CreateObservableUpDownCounter<long>("test.async.upDownCounter", () => 66L);

            upDownCounter.Add(55L, testTags);
            expectedMetricsCount += 2;
#endif

#if NET9_0_OR_GREATER
            var gauge = meter.CreateGauge<double>("test.gauge");
            gauge.Record(77L, testTags);
            expectedMetricsCount += 1;
#endif

            // Trigger collection and export
            await pipeline.ForceCollectAndExportAsync();
            var capturedMetrics = testExporter.ExportedMetrics;

            capturedMetrics.Count.Should().Be(expectedMetricsCount, $"Should capture exactly {expectedMetricsCount} metrics based on .NET version");

            // Verify expected temporality values are valid
            expectedCounterTemporality.Should().BeOneOf(AggregationTemporality.Delta, AggregationTemporality.Cumulative);
            expectedUpDownTemporality.Should().BeOneOf(AggregationTemporality.Delta, AggregationTemporality.Cumulative);
            expectedHistogramTemporality.Should().BeOneOf(AggregationTemporality.Delta, AggregationTemporality.Cumulative);
            expectedObservableCounterTemporality.Should().BeOneOf(AggregationTemporality.Delta, AggregationTemporality.Cumulative);

            // Verify Counter metrics
            var counterMetric = capturedMetrics.FirstOrDefault(m => m.InstrumentName == "test.counter");
            counterMetric.Should().NotBeNull();
            counterMetric!.InstrumentType.Should().Be(InstrumentType.Counter);
            counterMetric.AggregationTemporality.Should().Be(expectedCounterTemporality);
            counterMetric.SnapshotSum.Should().Be(11.0);
            counterMetric.Tags.Should().ContainKey("http.method").WhoseValue.Should().Be("GET");
            counterMetric.Tags.Should().ContainKey("rid").WhoseValue.Should().Be("1234567890");

            var asyncCounterMetric = capturedMetrics.FirstOrDefault(m => m.InstrumentName == "test.async.counter");
            asyncCounterMetric.Should().NotBeNull();
            asyncCounterMetric!.InstrumentType.Should().Be(InstrumentType.ObservableCounter);
            asyncCounterMetric.AggregationTemporality.Should().Be(expectedObservableCounterTemporality);
            asyncCounterMetric.SnapshotSum.Should().Be(22.0);
            asyncCounterMetric.Tags.Count.Should().Be(0, "Async metrics have no tags");

            var asyncGaugeMetric = capturedMetrics.FirstOrDefault(m => m.InstrumentName == "test.async.gauge");
            asyncGaugeMetric.Should().NotBeNull();
            asyncGaugeMetric!.InstrumentType.Should().Be(InstrumentType.ObservableGauge);
            asyncGaugeMetric.AggregationTemporality.Should().Be(expectedObservableGaugeTemporality, "ObservableGauge temporality should match expected value");
            asyncGaugeMetric.SnapshotGaugeValue.Should().Be(88.0);
            asyncGaugeMetric.Tags.Count.Should().Be(0, "Async metrics have no tags");

            var histogramMetric = capturedMetrics.FirstOrDefault(m => m.InstrumentName == "test.histogram");
            histogramMetric.Should().NotBeNull();
            histogramMetric!.InstrumentType.Should().Be(InstrumentType.Histogram);
            histogramMetric.AggregationTemporality.Should().Be(expectedHistogramTemporality);
            histogramMetric.SnapshotCount.Should().Be(1L);
            histogramMetric.SnapshotSum.Should().Be(33.0);
            histogramMetric.SnapshotMin.Should().Be(33.0);
            histogramMetric.SnapshotMax.Should().Be(33.0);
            histogramMetric.Tags.Should().ContainKey("http.method").WhoseValue.Should().Be("GET");
            histogramMetric.Tags.Should().ContainKey("rid").WhoseValue.Should().Be("1234567890");
            var bucketCounts = histogramMetric.SnapshotBucketCounts;
            bucketCounts[4].Should().Be(1L, "Value 33.0 should fall in bucket 4 (25 < 33.0 <= 50)");

#if NET7_0_OR_GREATER
            var upDownMetric = capturedMetrics.FirstOrDefault(m => m.InstrumentName == "test.upDownCounter");
            upDownMetric.Should().NotBeNull("UpDown counter metric should be captured");
            upDownMetric!.InstrumentType.Should().Be(InstrumentType.UpDownCounter);
            upDownMetric.AggregationTemporality.Should().Be(expectedUpDownTemporality);
            upDownMetric.SnapshotSum.Should().Be(55.0);
            upDownMetric.Tags.Should().ContainKey("http.method").WhoseValue.Should().Be("GET");

            var asyncUpDownMetric = capturedMetrics.FirstOrDefault(m => m.InstrumentName == "test.async.upDownCounter");
            asyncUpDownMetric.Should().NotBeNull("Async UpDown counter metric should be captured");
            asyncUpDownMetric!.InstrumentType.Should().Be(InstrumentType.ObservableUpDownCounter);
            asyncUpDownMetric.AggregationTemporality.Should().Be(expectedObservableUpDownTemporality);
            asyncUpDownMetric.SnapshotSum.Should().Be(66.0);
            asyncUpDownMetric.Tags.Count.Should().Be(0, "Async metrics have no tags");
#endif
#if NET9_0_OR_GREATER
            var gaugeMetric = capturedMetrics.FirstOrDefault(m => m.InstrumentName == "test.gauge");
            gaugeMetric.Should().NotBeNull("Gauge metric should be captured");
            gaugeMetric!.InstrumentType.Should().Be(InstrumentType.Gauge);
            gaugeMetric.AggregationTemporality.Should().Be(expectedGaugeTemporality, "Gauge temporality should match expected value");
            gaugeMetric.SnapshotGaugeValue.Should().Be(77.0);
            gaugeMetric.Tags.Should().ContainKey("http.method").WhoseValue.Should().Be("GET");
#endif
        }

        private sealed class ThrowingTagValue
        {
            public override string ToString() => throw new InvalidOperationException("ToString");

            public override bool Equals(object obj) => throw new InvalidOperationException("Equals");

            public override int GetHashCode() => 0;
        }
    }
}
#endif
