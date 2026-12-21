// <copyright file="StatsAggregatorTests.cs" company="Datadog">
// Unless explicitly stated otherwise all files in this repository are licensed under the Apache 2 License.
// This product includes software developed at Datadog (https://www.datadoghq.com/). Copyright 2017 Datadog, Inc.
// </copyright>

using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Datadog.Trace;
using Datadog.Trace.Agent;
using Datadog.Trace.Agent.DiscoveryService;
using Datadog.Trace.Configuration;
using Datadog.Trace.DogStatsd;
using Datadog.Trace.ExtensionMethods;
using Datadog.Trace.Processors;
using Datadog.Trace.Sampling;
using Datadog.Trace.Tagging;
using Datadog.Trace.TestHelpers;
using Datadog.Trace.TestHelpers.Stats;
using Datadog.Trace.TestHelpers.TestTracer;
using Datadog.Trace.Tests.Util;
using Datadog.Trace.Util;
using FluentAssertions;
using MessagePack;
using Moq;
using Xunit;

namespace Datadog.Trace.Tests.Agent
{
    public class StatsAggregatorTests
    {
        [Fact]
        public async Task CallFlushAutomatically()
        {
            const int bucketDurationSeconds = 1;
            var bucketDuration = TimeSpan.FromSeconds(bucketDurationSeconds);

            using var mutex = new ManualResetEventSlim();

            int invocationCount = 0;

            var api = new Mock<IApi>();
            api.Setup(a => a.SendStatsAsync(It.IsAny<StatsBuffer>(), bucketDuration.ToNanoseconds(), It.IsAny<int>()))
                .Callback(
                    () =>
                    {
                        if (Interlocked.Increment(ref invocationCount) == 2)
                        {
                            mutex.Set();
                        }
                    })
                .Returns(Task.FromResult(true));

            // Mock the DiscoveryService so StatsAggregator.CanComputeStats = true and Api.SendStatsAsync will be called
            var aggregator = new StatsAggregator(api.Object, GetSettings(bucketDurationSeconds), new StubDiscoveryService(), Mock.Of<IStatsdManager>(), isOtlp: false);

            try
            {
                var stopwatch = Stopwatch.StartNew();

                bool success = false;

                while (stopwatch.Elapsed.Minutes < 1)
                {
                    // Flush is not called if no spans are processed
                    aggregator.Add(CreateTopLevelSpan(DateTime.UtcNow));

                    if (mutex.Wait(TimeSpan.FromMilliseconds(100)))
                    {
                        success = true;
                        break;
                    }
                }

                success.Should().BeTrue();
            }
            finally
            {
                await aggregator.DisposeAsync();
            }
        }

        [Fact]
        public async Task EmptyBuckets()
        {
            var api = new Mock<IApi>();

            // First, validate that Flush does call SendStatsAsync even if disposed
            // If this behavior change then the test needs to be rewritten
            var aggregator = new StatsAggregator(api.Object, GetSettings(), new StubDiscoveryService(), Mock.Of<IStatsdManager>(), isOtlp: false);

            // Dispose immediately to make Flush complete without delay
            await aggregator.DisposeAsync();

            aggregator.Add(CreateTopLevelSpan(DateTimeOffset.UtcNow));

            await aggregator.Flush();

            // Make sure that SendStatsAsync was called
            api.Verify(a => a.SendStatsAsync(It.IsAny<StatsBuffer>(), It.IsAny<long>(), It.IsAny<int>()), Times.Once);
            api.Reset();

            // Now the actual test
            aggregator = new StatsAggregator(api.Object, GetSettings(), new StubDiscoveryService(), Mock.Of<IStatsdManager>(), isOtlp: false);
            await aggregator.DisposeAsync();

            await aggregator.Flush();

            // No span is pushed so SendStatsAsync shouldn't be called
            api.Verify(a => a.SendStatsAsync(It.IsAny<StatsBuffer>(), It.IsAny<long>(), It.IsAny<int>()), Times.Never);
        }

        [Fact]
        public async Task StaleBuckets_DoNotTriggerFlush()
        {
            var api = new Mock<IApi>();
            var aggregator = new StatsAggregator(api.Object, GetSettings(), new StubDiscoveryService(), Mock.Of<IStatsdManager>(), isOtlp: false);
            await aggregator.DisposeAsync();

            // Add a span and flush — this should send stats
            aggregator.Add(CreateTopLevelSpan(DateTimeOffset.UtcNow));
            await aggregator.Flush();
            api.Verify(a => a.SendStatsAsync(It.IsAny<StatsBuffer>(), It.IsAny<long>(), It.IsAny<int>()), Times.Once);
            api.Reset();

            // Flush again with no new spans. The buffer still has stale keys (retained
            // for DDSketch reuse) but with Hits == 0. This should NOT trigger a send,
            // otherwise the agent receives an empty stats array.
            await aggregator.Flush();
            api.Verify(a => a.SendStatsAsync(It.IsAny<StatsBuffer>(), It.IsAny<long>(), It.IsAny<int>()), Times.Never);
        }

        [Fact]
        public async Task IdleFlush_StillAdvancesStartAndResetsBuffer()
        {
            var api = new Mock<IApi>();
            var aggregator = new StatsAggregator(api.Object, GetSettings(), new StubDiscoveryService(), Mock.Of<IStatsdManager>(), isOtlp: false);
            await aggregator.DisposeAsync();

            // Add a span and flush to populate the buffer
            aggregator.Add(CreateTopLevelSpan(DateTimeOffset.UtcNow));
            await aggregator.Flush();
            api.Reset();

            var bufferAfterFirstFlush = aggregator.CurrentBuffer;
            var startAfterFirstFlush = bufferAfterFirstFlush.Start;

            // Flush with no new spans. The next window must still advance and the flushed
            // buffer must still be reset so stale keys are pruned.
            await aggregator.Flush();

            aggregator.CurrentBuffer.Start.Should().BeGreaterOrEqualTo(startAfterFirstFlush);
            bufferAfterFirstFlush.Buckets.Should().BeEmpty("stale keys with zero hits should be pruned by Reset");
        }

        [Fact]
        public async Task Otlp_FlushesUseContiguousTimestamps()
        {
            const int bucketDurationSeconds = 60;
            var windows = new List<(long Start, long Duration)>();
            var api = new Mock<IApi>();
            api.Setup(a => a.SendStatsAsync(It.IsAny<StatsBuffer>(), It.IsAny<long>(), It.IsAny<int>()))
               .Callback<StatsBuffer, long, int>((buffer, duration, _) => windows.Add((buffer.Start, duration)))
               .Returns(Task.FromResult(true));

            var aggregator = new StatsAggregator(api.Object, GetSettings(bucketDurationSeconds), NullDiscoveryService.Instance, Mock.Of<IStatsdManager>(), isOtlp: true);
            await aggregator.DisposeAsync();

            aggregator.Add(CreateTopLevelSpan(DateTimeOffset.UtcNow));
            await aggregator.Flush();
            aggregator.Add(CreateTopLevelSpan(DateTimeOffset.UtcNow));
            await aggregator.Flush();

            windows.Should().HaveCount(2);
            windows[0].Duration.Should().BePositive();
            windows[0].Duration.Should().BeLessThan(TimeSpan.FromSeconds(bucketDurationSeconds).ToNanoseconds());
            windows[1].Start.Should().Be(windows[0].Start + windows[0].Duration);
        }

        [Fact]
        public async Task CreatesDistinctBuckets_TS003()
        {
            const int millisecondsToNanoseconds = 1_000_000;
            const long durationMs = 100;
            const long duration = durationMs * millisecondsToNanoseconds;

            var start = DateTimeOffset.UtcNow;

            var aggregator = new StatsAggregator(Mock.Of<IApi>(), GetSettings(), Mock.Of<IDiscoveryService>(), Mock.Of<IStatsdManager>(), isOtlp: false);

            try
            {
                // Baseline
                var baselineSpan = CreateSpan(start, durationMs);

                // Unique Name (Operation)
                var operationSpan = CreateSpan(start, durationMs, operationName: "unique-name");

                // Unique Resource
                var resourceSpan = CreateSpan(start, durationMs, resourceName: "unique-resource");

                // Unique Service
                var serviceSpan = CreateSpan(start, durationMs, serviceName: "unique-service");

                // Unique Type
                var typeSpan = CreateSpan(start, durationMs, type: "unique-type");

                // Unique Synthetics
                var syntheticsSpan = CreateSpan(start, durationMs, origin: "synthetics");

                // Unique HTTP Status Code
                var httpSpan = CreateSpan(start, durationMs, httpStatusCode: "400");

                var spans = new Span[] { baselineSpan, operationSpan, resourceSpan, serviceSpan, typeSpan, syntheticsSpan, httpSpan };
                aggregator.Add(spans);

                var buffer = aggregator.CurrentBuffer;
                buffer.Buckets.Should().HaveCount(7);

                foreach (var span in spans)
                {
                    var key = aggregator.BuildKey(span);
                    buffer.Buckets.Should().ContainKey(key);

                    var bucket = buffer.Buckets[key];
                    bucket.Duration.Should().Be(duration);
                    bucket.Hits.Should().Be(1);
                    bucket.Errors.Should().Be(0);
                    bucket.TopLevelHits.Should().Be(1);
                    bucket.ErrorSummary.Should().BeNull();
                    bucket.OkSummary.GetCount().Should().Be(1.0);
                    bucket.OkSummary.GetSum().Should().BeApproximately(
                        duration, duration * bucket.OkSummary.IndexMapping.RelativeAccuracy);
                }
            }
            finally
            {
                await aggregator.DisposeAsync();
            }

            Span CreateSpan(DateTimeOffset start, long durationMs, string operationName = "name", string resourceName = "resource", string serviceName = "service", string type = "http", string httpStatusCode = "200", string origin = "rum")
            {
                var span = CreateTopLevelSpan(start, serviceName);
                span.SetDuration(TimeSpan.FromMilliseconds(durationMs));

                span.ResourceName = resourceName;
                span.OperationName = operationName;
                span.Type = type;
                span.SetTag(Tags.HttpStatusCode, httpStatusCode);
                span.Context.Origin = origin;

                return span;
            }
        }

        [Fact]
        public async Task CollectsMeasuredSpans_TS004()
        {
            const int millisecondsToNanoseconds = 1_000_000;

            // All spans should be recorded except childSpan
            const long expectedTotalDuration = 100 * millisecondsToNanoseconds;
            const long expectedOkDuration = 100 * millisecondsToNanoseconds;

            var start = DateTimeOffset.UtcNow;

            var aggregator = new StatsAggregator(Mock.Of<IApi>(), GetSettings(), Mock.Of<IDiscoveryService>(), Mock.Of<IStatsdManager>(), isOtlp: false);

            try
            {
                var parentSpan = CreateTopLevelSpan(start, "service");
                parentSpan.OperationName = "web.request";
                parentSpan.SetDuration(TimeSpan.FromMilliseconds(100));

                // childSpan shouldn't be recorded, because it's not top-level and doesn't have the Measured tag
                var childSpan = new Span(new SpanContext(parentSpan.Context, new TraceContext(new StubDatadogTracer()), "service"), start);
                childSpan.SetDuration(TimeSpan.FromMilliseconds(100));

                var measuredChildSpan1 = new Span(new SpanContext(parentSpan.Context, new TraceContext(new StubDatadogTracer()), "service"), start);
                measuredChildSpan1.OperationName = "child.op1";
                measuredChildSpan1.SetTag(Tags.Measured, "1");
                measuredChildSpan1.SetDuration(TimeSpan.FromMilliseconds(100));

                var measuredChildSpan2 = new Span(new SpanContext(parentSpan.Context, new TraceContext(new StubDatadogTracer()), "service"), start);
                measuredChildSpan2.OperationName = "child.op2";
                measuredChildSpan2.SetTag(Tags.Measured, "1");
                measuredChildSpan2.SetDuration(TimeSpan.FromMilliseconds(100));

                aggregator.Add(parentSpan, childSpan, measuredChildSpan1, measuredChildSpan2);

                var buffer = aggregator.CurrentBuffer;

                buffer.Buckets.Should().HaveCount(3);

                foreach (var bucket in buffer.Buckets.Values)
                {
                    var topLevelHits = bucket.Key.OperationName == "web.request" ? 1 : 0;

                    bucket.Duration.Should().Be(expectedTotalDuration);
                    bucket.Hits.Should().Be(1);
                    bucket.Errors.Should().Be(0);
                    bucket.TopLevelHits.Should().Be(topLevelHits);
                    bucket.ErrorSummary.Should().BeNull();
                    bucket.OkSummary.GetCount().Should().Be(1.0);
                    bucket.OkSummary.GetSum().Should().BeApproximately(
                        expectedOkDuration, expectedOkDuration * bucket.OkSummary.IndexMapping.RelativeAccuracy);
                }
            }
            finally
            {
                await aggregator.DisposeAsync();
            }
        }

        [Fact]
        public async Task CollectsTopLevelSpans_TS005()
        {
            const int millisecondsToNanoseconds = 1_000_000;

            // All spans should be recorded except snapshotSpan
            const long expectedTotalDuration = (100 + 200) * millisecondsToNanoseconds;
            const long expectedOkDuration = (100 + 200) * millisecondsToNanoseconds;

            const long expectedHttpClientTotalDuration = 400 * millisecondsToNanoseconds;
            const long expectedHttpClientOkDuration = 400 * millisecondsToNanoseconds;

            var start = DateTimeOffset.UtcNow;

            var aggregator = new StatsAggregator(Mock.Of<IApi>(), GetSettings(), Mock.Of<IDiscoveryService>(), Mock.Of<IStatsdManager>(), isOtlp: false);

            try
            {
                var simpleSpan = CreateTopLevelSpan(start, "service");
                simpleSpan.SetDuration(TimeSpan.FromMilliseconds(100));

                var parentSpan = CreateTopLevelSpan(start, "service");
                parentSpan.SetDuration(TimeSpan.FromMilliseconds(200));

                // snapshotSpan shouldn't be recorded, because it has the PartialSnapshot metric (even though it is top-level)
                var snapshotSpan = CreateTopLevelSpan(start, "service");
                snapshotSpan.SetMetric(Tags.PartialSnapshot, 1.0);
                snapshotSpan.SetDuration(TimeSpan.FromMilliseconds(300));

                // Create a new child span that is a service entry span, which means it will have stats computed for it
                var httpClientServiceSpan = new Span(new SpanContext(parentSpan.Context, new TraceContext(new StubDatadogTracer()), "service-http-client"), start);
                httpClientServiceSpan.SetDuration(TimeSpan.FromMilliseconds(400));

                aggregator.Add(simpleSpan, parentSpan, snapshotSpan, httpClientServiceSpan);

                var buffer = aggregator.CurrentBuffer;

                buffer.Buckets.Should().HaveCount(2);

                var serviceKey = aggregator.BuildKey(simpleSpan);
                buffer.Buckets.Should().ContainKey(serviceKey);
                var serviceBucket = buffer.Buckets[serviceKey];

                serviceBucket.Duration.Should().Be(expectedTotalDuration);
                serviceBucket.Hits.Should().Be(2);
                serviceBucket.Errors.Should().Be(0);
                serviceBucket.TopLevelHits.Should().Be(2);
                serviceBucket.ErrorSummary.Should().BeNull();
                serviceBucket.OkSummary.GetCount().Should().Be(2.0);
                serviceBucket.OkSummary.GetSum().Should().BeApproximately(
                    expectedOkDuration, expectedOkDuration * serviceBucket.OkSummary.IndexMapping.RelativeAccuracy);

                var httpClientServiceKey = aggregator.BuildKey(httpClientServiceSpan);
                buffer.Buckets.Should().ContainKey(httpClientServiceKey);
                var httpClientServiceBucket = buffer.Buckets[httpClientServiceKey];

                httpClientServiceBucket.Duration.Should().Be(expectedHttpClientTotalDuration);
                httpClientServiceBucket.Hits.Should().Be(1);
                httpClientServiceBucket.Errors.Should().Be(0);
                httpClientServiceBucket.TopLevelHits.Should().Be(1);
                httpClientServiceBucket.ErrorSummary.Should().BeNull();
                httpClientServiceBucket.OkSummary.GetCount().Should().Be(1.0);
                httpClientServiceBucket.OkSummary.GetSum().Should().BeApproximately(
                    expectedHttpClientOkDuration, expectedHttpClientOkDuration * httpClientServiceBucket.OkSummary.IndexMapping.RelativeAccuracy);
            }
            finally
            {
                await aggregator.DisposeAsync();
            }
        }

        [Fact]
        public async Task ExcludesSpanWithPartialVersionZero_TS014()
        {
            // A span with _dd.partial_version=0 must be excluded from stats (spec §7: partial_version >= 0 means excluded)
            var expectedTotalDuration = TimeSpan.FromMilliseconds(100).ToNanoseconds();

            var start = DateTimeOffset.UtcNow;

            var aggregator = new StatsAggregator(Mock.Of<IApi>(), GetSettings(), Mock.Of<IDiscoveryService>(), Mock.Of<IStatsdManager>(), isOtlp: false);

            try
            {
                var normalSpan = CreateTopLevelSpan(start, "service");
                normalSpan.SetDuration(TimeSpan.FromMilliseconds(100));

                // partialVersionZeroSpan should be excluded because _dd.partial_version=0 (>= 0)
                var partialVersionZeroSpan = CreateTopLevelSpan(start, "service");
                partialVersionZeroSpan.SetMetric(Tags.PartialSnapshot, 0.0);
                partialVersionZeroSpan.SetDuration(TimeSpan.FromMilliseconds(200));

                aggregator.Add(normalSpan, partialVersionZeroSpan);

                var buffer = aggregator.CurrentBuffer;

                buffer.Buckets.Should().HaveCount(1);
                var bucket = buffer.Buckets.Values.Single();

                bucket.Hits.Should().Be(1);
                bucket.Duration.Should().Be(expectedTotalDuration);
            }
            finally
            {
                await aggregator.DisposeAsync();
            }
        }

        [Fact]
        public async Task RecordsSuccessesAndErrorsSeparately_TS006()
        {
            const int millisecondsToNanoseconds = 1_000_000;

            const long expectedTotalDuration = (100 + 200 + 400) * millisecondsToNanoseconds;
            const long expectedOkDuration = (100 + 200) * millisecondsToNanoseconds;
            const long expectedErrorDuration = 400 * millisecondsToNanoseconds;

            var start = DateTimeOffset.UtcNow;

            var aggregator = new StatsAggregator(Mock.Of<IApi>(), GetSettings(), Mock.Of<IDiscoveryService>(), Mock.Of<IStatsdManager>(), isOtlp: false);

            try
            {
                var success1Span = CreateTopLevelSpan(start, "service");
                success1Span.SetDuration(TimeSpan.FromMilliseconds(100));

                var success2Span = CreateTopLevelSpan(start, "service");
                success2Span.SetDuration(TimeSpan.FromMilliseconds(200));

                var errorSpan = CreateTopLevelSpan(start, "service");
                errorSpan.Error = true;
                errorSpan.SetDuration(TimeSpan.FromMilliseconds(400));

                aggregator.Add(success1Span, success2Span, errorSpan);

                var buffer = aggregator.CurrentBuffer;

                buffer.Buckets.Should().HaveCount(1);
                var bucket = buffer.Buckets.Values.Single();

                bucket.Duration.Should().Be(expectedTotalDuration);
                bucket.Hits.Should().Be(3);
                bucket.Errors.Should().Be(1);
                bucket.TopLevelHits.Should().Be(3);
                bucket.ErrorSummary.GetCount().Should().Be(1.0);
                bucket.ErrorSummary.GetSum().Should().BeApproximately(
                    expectedErrorDuration, expectedErrorDuration * bucket.ErrorSummary.IndexMapping.RelativeAccuracy);
                bucket.OkSummary.GetCount().Should().Be(2.0);
                bucket.OkSummary.GetSum().Should().BeApproximately(
                    expectedOkDuration, expectedOkDuration * bucket.OkSummary.IndexMapping.RelativeAccuracy);
            }
            finally
            {
                await aggregator.DisposeAsync();
            }
        }

        [Fact]
        public async Task RelativeErrorIsAccurate_TS009()
        {
            var start = DateTimeOffset.UtcNow;

            var aggregator = new StatsAggregator(Mock.Of<IApi>(), GetSettings(), Mock.Of<IDiscoveryService>(), Mock.Of<IStatsdManager>(), isOtlp: false);

            try
            {
                int sampleCount = 100;
                var durations = new double[sampleCount];
                for (int i = 0; i < sampleCount; i++)
                {
                    var span = CreateTopLevelSpan(start, "service");
                    var duration = TimeSpan.FromMilliseconds(i * 100);

                    span.SetDuration(duration);
                    durations[i] = ConvertTimestamp(duration.ToNanoseconds());
                    aggregator.Add(span);
                }

                var buffer = aggregator.CurrentBuffer;
                buffer.Buckets.Should().HaveCount(1);
                var bucket = buffer.Buckets.Values.Single();

                // Sort the durations so we can grab the actual sample that corresponds with a quantile
                Array.Sort(durations);
                double[] quantiles = new double[] { 0.5, 0.75, 0.95, 0.99, 1 };

                foreach (var quantile in quantiles)
                {
                    var actualQuantileValue = durations[GetQuantileIndex(quantile, sampleCount)];
                    var ddSketchQuantileValue = bucket.OkSummary.GetValueAtQuantile(quantile);
                    ddSketchQuantileValue.Should().BeApproximately(actualQuantileValue, actualQuantileValue * bucket.OkSummary.IndexMapping.RelativeAccuracy, "We expect quantiles to be accurate at quantile {0}", quantile);
                }
            }
            finally
            {
                await aggregator.DisposeAsync();
            }

            // Accepted values of quantile are 0 <= q <= 1
            // If q = 0, returns 0
            // If q = 1, returns arrayLength - 1
            static int GetQuantileIndex(double quantile, int arrayLength)
            {
                var numberOfElementsLessThanOrEqualTo = (int)Math.Floor(1 + (quantile * (arrayLength - 1)));
                return numberOfElementsLessThanOrEqualTo - 1;
            }
        }

        [Theory]
        [CombinatorialData]
        public async Task CreateStatsAggregator_Otlp_RequiresExplicitEnablement(bool spanMetricsEnabled)
        {
            var settings = GetOtlpSettings(spanMetricsEnabled);
            await using var aggregator = StatsAggregator.Create(Mock.Of<IApi>(), settings, NullDiscoveryService.Instance, Mock.Of<IStatsdManager>(), isOtlp: true);

            aggregator.Should().BeOfType(spanMetricsEnabled ? typeof(StatsAggregator) : typeof(NullStatsAggregator));
            aggregator.CanComputeStats.Should().Be(spanMetricsEnabled);
        }

        [Fact]
        public async Task Otlp_ProcessTrace_WhenTraceSampled_ReturnsAggregateAndExport()
        {
            var aggregator = StatsAggregator.Create(Mock.Of<IApi>(), GetOtlpSettings(spanMetricsEnabled: true), NullDiscoveryService.Instance, Mock.Of<IStatsdManager>(), isOtlp: true);
            await using var tracer = TracerHelper.CreateWithFakeAgent();

            var traceContext = new TraceContext(tracer);
            var spanContext = new SpanContext(null, traceContext, "service");
            var span = new Span(spanContext, DateTimeOffset.UtcNow) { OperationName = "operation" };
            traceContext.AddSpan(span);
            traceContext.SetSamplingPriority(priority: SamplingPriorityValues.AutoKeep, mechanism: SamplingMechanism.LocalTraceSamplingRule, rate: null, limiterRate: null);

            var traceChunk = new SpanCollection([span]);
            var dropReason = aggregator.ProcessTrace(ref traceChunk);
            dropReason.Should().Be(TraceKeepState.AggregateAndExport);
        }

        [Fact]
        public async Task Otlp_ProcessTrace_WhenTraceNotSampled_ReturnsAggregateOnly()
        {
            var aggregator = StatsAggregator.Create(Mock.Of<IApi>(), GetOtlpSettings(spanMetricsEnabled: true), NullDiscoveryService.Instance, Mock.Of<IStatsdManager>(), isOtlp: true);
            await using var tracer = TracerHelper.CreateWithFakeAgent();

            var traceContext = new TraceContext(tracer);
            var spanContext = new SpanContext(null, traceContext, "service");
            var span = new Span(spanContext, DateTimeOffset.UtcNow) { OperationName = "operation" };
            traceContext.AddSpan(span);
            traceContext.SetSamplingPriority(priority: SamplingPriorityValues.AutoReject, mechanism: SamplingMechanism.LocalTraceSamplingRule, rate: null, limiterRate: null);

            var traceChunk = new SpanCollection([span]);
            var dropReason = aggregator.ProcessTrace(ref traceChunk);
            dropReason.Should().Be(TraceKeepState.AggregateOnly);
        }

        [Fact]
        public async Task Otlp_UnmeasuredChildSpan_ExcludedFromStats()
        {
// SEMCON-1093 FR04: only service-entry (top-level) or explicitly measured (_dd.measured=1) spans
// should generate OTLP trace metrics — unmeasured child spans must be excluded.
            var start = DateTimeOffset.UtcNow;
            await using var aggregator = new StatsAggregator(Mock.Of<IApi>(), GetSettings(), NullDiscoveryService.Instance, Mock.Of<IStatsdManager>(), isOtlp: true);

            var parentSpan = CreateTopLevelSpan(start, "service");
            parentSpan.OperationName = "web.request";
            parentSpan.SetDuration(TimeSpan.FromMilliseconds(100));

            // Non-top-level, non-measured child — must not produce a stats bucket
            var childSpan = new Span(new SpanContext(parentSpan.Context, new TraceContext(new StubDatadogTracer()), "service"), start);
            childSpan.OperationName = "child.op";
            childSpan.SetDuration(TimeSpan.FromMilliseconds(50));

            aggregator.Add(parentSpan, childSpan);

            var buffer = aggregator.CurrentBuffer;
            buffer.Buckets.Should().HaveCount(1);
            buffer.Buckets.Should().ContainKey(aggregator.BuildKey(parentSpan));
            buffer.Buckets.Should().NotContainKey(aggregator.BuildKey(childSpan));
        }

        [Fact]
        public async Task Otlp_MeasuredChildSpan_IncludedInStats()
        {
            // FR04: spans with _dd.measured=1 should be included in OTLP mode even when non-top-level.
            var start = DateTimeOffset.UtcNow;
            await using var aggregator = new StatsAggregator(Mock.Of<IApi>(), GetSettings(), NullDiscoveryService.Instance, Mock.Of<IStatsdManager>(), isOtlp: true);

            var parentSpan = CreateTopLevelSpan(start, "service");
            parentSpan.OperationName = "web.request";
            parentSpan.SetDuration(TimeSpan.FromMilliseconds(100));

            var measuredChild = new Span(new SpanContext(parentSpan.Context, new TraceContext(new StubDatadogTracer()), "service"), start);
            measuredChild.OperationName = "measured.child";
            measuredChild.SetTag(Tags.Measured, "1");
            measuredChild.SetDuration(TimeSpan.FromMilliseconds(50));

            aggregator.Add(parentSpan, measuredChild);

            var buffer = aggregator.CurrentBuffer;
            buffer.Buckets.Should().HaveCount(2);
            buffer.Buckets.Should().ContainKey(aggregator.BuildKey(parentSpan));
            buffer.Buckets.Should().ContainKey(aggregator.BuildKey(measuredChild));
        }

        [Fact]
        public async Task Otlp_SpanKindEligibleChildSpan_ExcludedFromStats()
        {
            // FR04: span-kind-eligible (client/server) is a Datadog stats concept; for OTLP only
            // top-level and _dd.measured=1 spans are included — span kind alone is not enough.
            var start = DateTimeOffset.UtcNow;
            await using var aggregator = new StatsAggregator(Mock.Of<IApi>(), GetSettings(), NullDiscoveryService.Instance, Mock.Of<IStatsdManager>(), isOtlp: true);

            var parentSpan = CreateTopLevelSpan(start, "service");
            parentSpan.OperationName = "web.request";
            parentSpan.SetDuration(TimeSpan.FromMilliseconds(100));

            var clientChild = new Span(new SpanContext(parentSpan.Context, new TraceContext(new StubDatadogTracer()), "service"), start);
            clientChild.OperationName = "http.client";
            clientChild.SetTag(Tags.SpanKind, SpanKinds.Client);
            clientChild.SetDuration(TimeSpan.FromMilliseconds(50));

            aggregator.Add(parentSpan, clientChild);

            var buffer = aggregator.CurrentBuffer;
            buffer.Buckets.Should().HaveCount(1);
            buffer.Buckets.Should().ContainKey(aggregator.BuildKey(parentSpan));
            buffer.Buckets.Should().NotContainKey(aggregator.BuildKey(clientChild));
        }

        [Theory]
        [CombinatorialData]
        public async Task WriteTrace_NormalizesOperationNameOnlyWhenComputingStats(bool statsEnabled, bool apmTracingEnabled)
        {
            var settings = TracerSettings.Create(new()
            {
                { ConfigurationKeys.StatsComputationEnabled, statsEnabled },
                { ConfigurationKeys.StatsComputationInterval, 3600 },
            });
            var api = new Mock<IApi>();
            api.SetupGet(x => x.TracesEncoding).Returns(TracesEncoding.DatadogV0_4);
            byte[] payload = [];
            api.Setup(x => x.SendTracesAsync(It.IsAny<ArraySegment<byte>>(), 1, It.IsAny<bool>(), It.IsAny<long>(), It.IsAny<long>(), It.IsAny<bool>()))
               .Callback((ArraySegment<byte> traces, int _, bool _, long _, long _, bool _) => payload = traces.ToArray())
               .ReturnsAsync(true);
            var aggregator = StatsAggregator.Create(api.Object, settings, new StubDiscoveryService(), TestStatsdManager.NoOp, isOtlp: false);
            var writer = new AgentWriter(api.Object, aggregator, TestStatsdManager.NoOp, automaticFlush: false, apmTracingEnabled: apmTracingEnabled);
            var span = CreateTopLevelSpan(DateTimeOffset.UtcNow, "service");
            span.OperationName = "bad-name";
            span.Context.TraceContext.SetSamplingPriority(SamplingPriorityValues.AutoKeep, SamplingMechanism.Manual, rate: null, limiterRate: null);
            span.SetDuration(TimeSpan.FromMilliseconds(10));

            try
            {
                writer.WriteTrace(new SpanCollection([span]));
                await writer.FlushTracesAsync();

                var expectedName = statsEnabled && apmTracingEnabled ? "bad_name" : "bad-name";
                MessagePackSerializer.Deserialize<MockSpan[][]>(payload).Should().ContainSingle().Which.Should().ContainSingle().Which.Name.Should().Be(expectedName);
                if (aggregator is StatsAggregator stats)
                {
                    stats.CurrentBuffer.Buckets.Keys.Select(key => key.OperationName).Should().Equal(apmTracingEnabled ? ["bad_name"] : []);
                }
            }
            finally
            {
                await writer.FlushAndCloseAsync();
            }
        }

        [Fact]
        public async Task ProcessTrace_WhenSampled_ReturnsAggregateAndExport()
        {
            var discoveryService = new StubDiscoveryService(obfuscationVersion: 1);
            await using var aggregator = new StatsAggregator(Mock.Of<IApi>(), GetSettings(), discoveryService, Mock.Of<IStatsdManager>(), isOtlp: false);

            var tracer = new StubDatadogTracer();
            var traceContext = new TraceContext(tracer);
            var spanContext = new SpanContext(null, traceContext, "service");
            var span = new Span(spanContext, DateTimeOffset.UtcNow) { OperationName = "operation" };
            span.Type = "sql";
            span.ResourceName = "SELECT * FROM users WHERE id = 123";
            traceContext.AddSpan(span);
            traceContext.SetSamplingPriority(SamplingPriorityValues.AutoKeep, SamplingMechanism.LocalTraceSamplingRule, rate: null, limiterRate: null);
            span.Finish();

            var traceChunk = new SpanCollection([span]);
            traceChunk = new NormalizerTraceProcessor().Process(in traceChunk);
            var result = aggregator.ProcessTrace(ref traceChunk);
            result.Should().Be(TraceKeepState.AggregateAndExport);
            traceChunk.Count.Should().Be(1);
            // obfuscated
            traceChunk[0].ResourceName.Should().NotBe("SELECT * FROM users WHERE id = 123");
        }

        [Fact]
        public async Task ProcessTrace_WhenFilterRejects_ReturnsRejected()
        {
            var filterConfig = new AgentTraceFilterConfig(
                FilterTagsRequire: null,
                FilterTagsReject: ["env:production"],
                FilterTagsRegexRequire: null,
                FilterTagsRegexReject: null,
                IgnoreResourcesRegex: null);

            var discoveryService = new StubDiscoveryService(traceFilterConfig: filterConfig);
            await using var aggregator = new StatsAggregator(Mock.Of<IApi>(), GetSettings(), discoveryService, Mock.Of<IStatsdManager>(), isOtlp: false);

            var tracer = new StubDatadogTracer();
            var traceContext = new TraceContext(tracer);
            var spanContext = new SpanContext(null, traceContext, "service");
            var span = new Span(spanContext, DateTimeOffset.UtcNow) { OperationName = "operation" };
            span.SetTag("env", "production");
            traceContext.AddSpan(span);

            var traceChunk = new SpanCollection([span]);
            var result = aggregator.ProcessTrace(ref traceChunk);
            result.Should().Be(TraceKeepState.Rejected);
        }

        [Fact]
        public async Task ProcessTrace_WhenFilterKeepsAndSampled_ReturnsAggregateAndExport()
        {
            // Configure a reject filter that does NOT match → trace passes filter, then goes to sampling
            var filterConfig = new AgentTraceFilterConfig(
                FilterTagsRequire: null,
                FilterTagsReject: ["env:staging"],
                FilterTagsRegexRequire: null,
                FilterTagsRegexReject: null,
                IgnoreResourcesRegex: null);

            var discoveryService = new StubDiscoveryService(traceFilterConfig: filterConfig);
            await using var aggregator = new StatsAggregator(Mock.Of<IApi>(), GetSettings(), discoveryService, Mock.Of<IStatsdManager>(), isOtlp: false);

            var tracer = new StubDatadogTracer();
            var traceContext = new TraceContext(tracer);
            var spanContext = new SpanContext(null, traceContext, "service");
            var span = new Span(spanContext, DateTimeOffset.UtcNow) { OperationName = "operation" };
            span.SetTag("env", "production");
            traceContext.AddSpan(span);
            traceContext.SetSamplingPriority(SamplingPriorityValues.AutoKeep, SamplingMechanism.LocalTraceSamplingRule, rate: null, limiterRate: null);

            var traceChunk = new SpanCollection([span]);
            var result = aggregator.ProcessTrace(ref traceChunk);
            result.Should().Be(TraceKeepState.AggregateAndExport);
        }

        [Fact]
        public async Task ProcessTrace_WhenFilterKeepsAndNotSampled_ReturnsAggregateOnly()
        {
            // Configure a reject filter that does NOT match → trace passes filter, then goes to sampling
            var filterConfig = new AgentTraceFilterConfig(
                FilterTagsRequire: null,
                FilterTagsReject: ["env:staging"],
                FilterTagsRegexRequire: null,
                FilterTagsRegexReject: null,
                IgnoreResourcesRegex: null);

            var discoveryService = new StubDiscoveryService(traceFilterConfig: filterConfig);
            await using var aggregator = new StatsAggregator(Mock.Of<IApi>(), GetSettings(), discoveryService, Mock.Of<IStatsdManager>(), isOtlp: false);

            var tracer = new StubDatadogTracer();
            var traceContext = new TraceContext(tracer);
            var spanContext = new SpanContext(null, traceContext, "service");
            var span = new Span(spanContext, DateTimeOffset.UtcNow) { OperationName = "operation" };
            span.SetTag("env", "production");
            traceContext.AddSpan(span);
            traceContext.SetSamplingPriority(SamplingPriorityValues.AutoReject, SamplingMechanism.LocalTraceSamplingRule, rate: null, limiterRate: null);

            var traceChunk = new SpanCollection([span]);
            var result = aggregator.ProcessTrace(ref traceChunk);
            result.Should().Be(TraceKeepState.AggregateOnly);
        }

        [Fact]
        public async Task ShouldFilterTrace_WhenNoFilter_ReturnsFalse()
        {
            // No discovery service → no trace filter configured
            await using var aggregator = new StatsAggregator(Mock.Of<IApi>(), GetSettings(), Mock.Of<IDiscoveryService>(), Mock.Of<IStatsdManager>(), isOtlp: false);

            var span = CreateTopLevelSpan(DateTimeOffset.UtcNow, "service");
            span.OperationName = "operation";
            span.SetDuration(TimeSpan.FromMilliseconds(100));

            var traceChunk = new SpanCollection([span]);
            aggregator.ShouldFilterTrace(in traceChunk).Should().BeFalse();
        }

        [Fact]
        public async Task ShouldFilterTrace_WhenFilterKeepsTrace_ReturnsFalse()
        {
            // Configure a reject filter that does NOT match the span → trace should be kept (not filtered)
            var filterConfig = new AgentTraceFilterConfig(
                FilterTagsRequire: null,
                FilterTagsReject: ["env:staging"],
                FilterTagsRegexRequire: null,
                FilterTagsRegexReject: null,
                IgnoreResourcesRegex: null);

            var discoveryService = new StubDiscoveryService(traceFilterConfig: filterConfig);
            await using var aggregator = new StatsAggregator(Mock.Of<IApi>(), GetSettings(), discoveryService, Mock.Of<IStatsdManager>(), isOtlp: false);

            var tracer = new StubDatadogTracer();
            var traceContext = new TraceContext(tracer);
            var spanContext = new SpanContext(null, traceContext, "service");
            var span = new Span(spanContext, DateTimeOffset.UtcNow) { OperationName = "operation" };
            span.SetTag("env", "production");
            traceContext.AddSpan(span);

            var traceChunk = new SpanCollection([span]);
            aggregator.ShouldFilterTrace(in traceChunk).Should().BeFalse();
        }

        [Fact]
        public async Task ShouldFilterTrace_WhenFilterRejectsTrace_ReturnsTrue()
        {
            // Configure a reject filter that matches the span → trace should be filtered
            var filterConfig = new AgentTraceFilterConfig(
                FilterTagsRequire: null,
                FilterTagsReject: ["env:production"],
                FilterTagsRegexRequire: null,
                FilterTagsRegexReject: null,
                IgnoreResourcesRegex: null);

            var discoveryService = new StubDiscoveryService(traceFilterConfig: filterConfig);
            await using var aggregator = new StatsAggregator(Mock.Of<IApi>(), GetSettings(), discoveryService, Mock.Of<IStatsdManager>(), isOtlp: false);

            var tracer = new StubDatadogTracer();
            var traceContext = new TraceContext(tracer);
            var spanContext = new SpanContext(null, traceContext, "service");
            var span = new Span(spanContext, DateTimeOffset.UtcNow) { OperationName = "operation" };
            span.SetTag("env", "production");
            traceContext.AddSpan(span);

            var traceChunk = new SpanCollection([span]);
            aggregator.ShouldFilterTrace(in traceChunk).Should().BeTrue();
        }

        [Fact]
        public async Task ShouldFilterTrace_WhenIgnoreResourceMatches_ReturnsTrue()
        {
            var filterConfig = new AgentTraceFilterConfig(
                FilterTagsRequire: null,
                FilterTagsReject: null,
                FilterTagsRegexRequire: null,
                FilterTagsRegexReject: null,
                IgnoreResourcesRegex: ["^GET /health"]);

            var discoveryService = new StubDiscoveryService(traceFilterConfig: filterConfig);
            await using var aggregator = new StatsAggregator(Mock.Of<IApi>(), GetSettings(), discoveryService, Mock.Of<IStatsdManager>(), isOtlp: false);

            var tracer = new StubDatadogTracer();
            var traceContext = new TraceContext(tracer);
            var spanContext = new SpanContext(null, traceContext, "service");
            var span = new Span(spanContext, DateTimeOffset.UtcNow) { OperationName = "http.request" };
            span.ResourceName = "GET /healthcheck";
            traceContext.AddSpan(span);

            var traceChunk = new SpanCollection([span]);
            aggregator.ShouldFilterTrace(in traceChunk).Should().BeTrue();
        }

        [Fact]
        public async Task ShouldKeepTrace_WhenPrioritySampled_ReturnsTrue()
        {
            await using var aggregator = new StatsAggregator(Mock.Of<IApi>(), GetSettings(), Mock.Of<IDiscoveryService>(), Mock.Of<IStatsdManager>(), isOtlp: false);

            var tracer = new StubDatadogTracer();
            var traceContext = new TraceContext(tracer);
            var spanContext = new SpanContext(null, traceContext, "service");
            var span = new Span(spanContext, DateTimeOffset.UtcNow) { OperationName = "operation" };
            traceContext.AddSpan(span);
            traceContext.SetSamplingPriority(SamplingPriorityValues.AutoKeep, SamplingMechanism.LocalTraceSamplingRule, rate: null, limiterRate: null);

            var traceChunk = new SpanCollection([span]);
            aggregator.ShouldKeepTrace(in traceChunk).Should().BeTrue();
        }

        [Fact]
        public async Task ShouldKeepTrace_WhenNotSampled_ReturnsFalse()
        {
            await using var aggregator = new StatsAggregator(Mock.Of<IApi>(), GetSettings(), Mock.Of<IDiscoveryService>(), Mock.Of<IStatsdManager>(), isOtlp: false);

            var tracer = new StubDatadogTracer();
            var traceContext = new TraceContext(tracer);
            var spanContext = new SpanContext(null, traceContext, "service");
            var span = new Span(spanContext, DateTimeOffset.UtcNow) { OperationName = "operation" };
            traceContext.AddSpan(span);
            traceContext.SetSamplingPriority(SamplingPriorityValues.AutoReject, SamplingMechanism.LocalTraceSamplingRule, rate: null, limiterRate: null);

            var traceChunk = new SpanCollection([span]);
            aggregator.ShouldKeepTrace(in traceChunk).Should().BeFalse();
        }

        [Fact]
        public async Task ShouldKeepTrace_Otlp_WhenSampled_ReturnsTrue()
        {
            await using var aggregator = (StatsAggregator)StatsAggregator.Create(Mock.Of<IApi>(), GetOtlpSettings(spanMetricsEnabled: true), NullDiscoveryService.Instance, Mock.Of<IStatsdManager>(), isOtlp: true);

            var tracer = new StubDatadogTracer();
            var traceContext = new TraceContext(tracer);
            var spanContext = new SpanContext(null, traceContext, "service");
            var span = new Span(spanContext, DateTimeOffset.UtcNow) { OperationName = "operation" };
            traceContext.AddSpan(span);
            traceContext.SetSamplingPriority(SamplingPriorityValues.AutoKeep, SamplingMechanism.LocalTraceSamplingRule, rate: null, limiterRate: null);

            var traceChunk = new SpanCollection([span]);
            aggregator.ShouldKeepTrace(in traceChunk).Should().BeTrue();
        }

        [Fact]
        public async Task ObfuscateTrace_WhenNotEnabled_ReturnsUnmodified()
        {
            // Default: obfuscation version is 0 (not enabled), so ObfuscateTrace should return the same collection
            await using var aggregator = new StatsAggregator(Mock.Of<IApi>(), GetSettings(), Mock.Of<IDiscoveryService>(), Mock.Of<IStatsdManager>(), isOtlp: false);

            var span = CreateTopLevelSpan(DateTimeOffset.UtcNow, "service");
            span.OperationName = "operation";
            span.Type = "sql";
            span.ResourceName = "SELECT * FROM users WHERE id = 123";
            span.SetDuration(TimeSpan.FromMilliseconds(100));

            var traceChunk = new SpanCollection([span]);
            var result = aggregator.ObfuscateTrace(in traceChunk);

            result.Count.Should().Be(1);
            // The SQL should not have been obfuscated (numeric literal replaced)
            result[0].ResourceName.Should().Be("SELECT * FROM users WHERE id = 123");
        }

        [Fact]
        public async Task ObfuscateTrace_WhenEnabled_RunsObfuscation()
        {
            // Use StubDiscoveryService with obfuscation version 1 to enable tracer obfuscation
            var discoveryService = new StubDiscoveryService(obfuscationVersion: 1);
            await using var aggregator = new StatsAggregator(Mock.Of<IApi>(), GetSettings(), discoveryService, Mock.Of<IStatsdManager>(), isOtlp: false);

            var span = CreateTopLevelSpan(DateTimeOffset.UtcNow, "service");
            span.OperationName = "operation";
            span.Type = "sql";
            span.ResourceName = "SELECT * FROM users WHERE id = 123";
            span.SetDuration(TimeSpan.FromMilliseconds(100));

            var traceChunk = new SpanCollection([span]);
            var result = aggregator.ObfuscateTrace(in traceChunk);

            // Obfuscation should run and not throw; it should return a valid collection
            result.Count.Should().Be(1);
            // The SQL should have been obfuscated (numeric literal replaced)
            result[0].ResourceName.Should().NotBe("SELECT * FROM users WHERE id = 123");
        }

        [Fact]
        public async Task SpanKindEligibility_ServerAndClientSpansAreIncluded()
        {
            var start = DateTimeOffset.UtcNow;
            var aggregator = new StatsAggregator(Mock.Of<IApi>(), GetSettings(), Mock.Of<IDiscoveryService>(), Mock.Of<IStatsdManager>(), isOtlp: false);

            try
            {
                var parentSpan = CreateTopLevelSpan(start, "service");
                parentSpan.SetDuration(TimeSpan.FromMilliseconds(100));

                // Child span with span.kind = "server" — should be included even though not top-level
                var serverChildSpan = new Span(new SpanContext(parentSpan.Context, new TraceContext(new StubDatadogTracer()), "service"), start);
                serverChildSpan.SetTag(Tags.SpanKind, SpanKinds.Server);
                serverChildSpan.OperationName = "server.child";
                serverChildSpan.SetDuration(TimeSpan.FromMilliseconds(100));

                // Child span with span.kind = "client" — should be included
                var clientChildSpan = new Span(new SpanContext(parentSpan.Context, new TraceContext(new StubDatadogTracer()), "service"), start);
                clientChildSpan.SetTag(Tags.SpanKind, SpanKinds.Client);
                clientChildSpan.OperationName = "client.child";
                clientChildSpan.SetDuration(TimeSpan.FromMilliseconds(100));

                // Child span with span.kind = "internal" — should NOT be included
                var internalChildSpan = new Span(new SpanContext(parentSpan.Context, new TraceContext(new StubDatadogTracer()), "service"), start);
                internalChildSpan.SetTag(Tags.SpanKind, SpanKinds.Internal);
                internalChildSpan.OperationName = "internal.child";
                internalChildSpan.SetDuration(TimeSpan.FromMilliseconds(100));

                // Child span with no span.kind — should NOT be included
                var noKindChildSpan = new Span(new SpanContext(parentSpan.Context, new TraceContext(new StubDatadogTracer()), "service"), start);
                noKindChildSpan.OperationName = "nokind.child";
                noKindChildSpan.SetDuration(TimeSpan.FromMilliseconds(100));

                aggregator.Add(parentSpan, serverChildSpan, clientChildSpan, internalChildSpan, noKindChildSpan);

                var buffer = aggregator.CurrentBuffer;

                // parent, server child, client child are included; internal and no-kind are not
                buffer.Buckets.Should().HaveCount(3);
                buffer.Buckets.Should().ContainKey(aggregator.BuildKey(parentSpan));
                buffer.Buckets.Should().ContainKey(aggregator.BuildKey(serverChildSpan));
                buffer.Buckets.Should().ContainKey(aggregator.BuildKey(clientChildSpan));
                buffer.Buckets.Should().NotContainKey(aggregator.BuildKey(internalChildSpan));
                buffer.Buckets.Should().NotContainKey(aggregator.BuildKey(noKindChildSpan));
            }
            finally
            {
                await aggregator.DisposeAsync();
            }
        }

        [Fact]
        public async Task SpanKindCreatesDistinctBuckets()
        {
            var start = DateTimeOffset.UtcNow;
            var aggregator = new StatsAggregator(Mock.Of<IApi>(), GetSettings(), Mock.Of<IDiscoveryService>(), Mock.Of<IStatsdManager>(), isOtlp: false);

            try
            {
                // Two top-level spans identical except span.kind
                var clientSpan = CreateTopLevelSpan(start, "service");
                clientSpan.OperationName = "op";
                clientSpan.SetTag(Tags.SpanKind, SpanKinds.Client);
                clientSpan.SetDuration(TimeSpan.FromMilliseconds(100));

                var serverSpan = CreateTopLevelSpan(start, "service");
                serverSpan.OperationName = "op";
                serverSpan.SetTag(Tags.SpanKind, SpanKinds.Server);
                serverSpan.SetDuration(TimeSpan.FromMilliseconds(100));

                aggregator.Add(clientSpan, serverSpan);

                var buffer = aggregator.CurrentBuffer;
                buffer.Buckets.Should().HaveCount(2);
            }
            finally
            {
                await aggregator.DisposeAsync();
            }
        }

        [Fact]
        public async Task IsTraceRootCreatesDistinctBuckets()
        {
            var start = DateTimeOffset.UtcNow;
            var aggregator = new StatsAggregator(Mock.Of<IApi>(), GetSettings(), Mock.Of<IDiscoveryService>(), Mock.Of<IStatsdManager>(), isOtlp: false);

            try
            {
                // Span A: no parent (IsTraceRoot = true)
                var rootSpan = CreateTopLevelSpan(start, "svc");
                rootSpan.OperationName = "op";
                rootSpan.SetDuration(TimeSpan.FromMilliseconds(100));

                // Span B: has a parent from a different trace (IsTraceRoot = false, but IsTopLevel = true via service boundary)
                var upstreamContext = new SpanContext(traceId: 2, spanId: 999, serviceName: "upstream-svc");
                var entrySpan = new Span(new SpanContext(upstreamContext, new TraceContext(new StubDatadogTracer()), "svc"), start);
                entrySpan.OperationName = "op";
                entrySpan.SetDuration(TimeSpan.FromMilliseconds(100));

                aggregator.Add(rootSpan, entrySpan);

                var buffer = aggregator.CurrentBuffer;
                // They have the same resource/operation/type but different IsTraceRoot → 2 buckets
                buffer.Buckets.Should().HaveCount(2);

                var rootKey = aggregator.BuildKey(rootSpan);
                var entryKey = aggregator.BuildKey(entrySpan);
                rootKey.IsTraceRoot.Should().BeTrue();
                entryKey.IsTraceRoot.Should().BeFalse();
            }
            finally
            {
                await aggregator.DisposeAsync();
            }
        }

        [Fact]
        public async Task HttpMethodCreatesDistinctBuckets()
        {
            var start = DateTimeOffset.UtcNow;
            var aggregator = new StatsAggregator(Mock.Of<IApi>(), GetSettings(), Mock.Of<IDiscoveryService>(), Mock.Of<IStatsdManager>(), isOtlp: false);

            try
            {
                var getSpan = CreateTopLevelSpan(start, "svc");
                getSpan.OperationName = "http.request";
                getSpan.SetTag(Tags.HttpMethod, "GET");
                getSpan.SetDuration(TimeSpan.FromMilliseconds(100));

                var postSpan = CreateTopLevelSpan(start, "svc");
                postSpan.OperationName = "http.request";
                postSpan.SetTag(Tags.HttpMethod, "POST");
                postSpan.SetDuration(TimeSpan.FromMilliseconds(100));

                aggregator.Add(getSpan, postSpan);

                var buffer = aggregator.CurrentBuffer;
                buffer.Buckets.Should().HaveCount(2);
            }
            finally
            {
                await aggregator.DisposeAsync();
            }
        }

        [Fact]
        public async Task HttpEndpointCreatesDistinctBuckets()
        {
            var start = DateTimeOffset.UtcNow;
            var aggregator = new StatsAggregator(Mock.Of<IApi>(), GetSettings(), Mock.Of<IDiscoveryService>(), Mock.Of<IStatsdManager>(), isOtlp: false);

            try
            {
                var usersSpan = CreateTopLevelSpan(start, "svc");
                usersSpan.OperationName = "http.request";
                usersSpan.SetTag(Tags.HttpRoute, "/users/{id}");
                usersSpan.SetDuration(TimeSpan.FromMilliseconds(100));

                var ordersSpan = CreateTopLevelSpan(start, "svc");
                ordersSpan.OperationName = "http.request";
                ordersSpan.SetTag(Tags.HttpRoute, "/orders/{id}");
                ordersSpan.SetDuration(TimeSpan.FromMilliseconds(100));

                aggregator.Add(usersSpan, ordersSpan);

                var buffer = aggregator.CurrentBuffer;
                buffer.Buckets.Should().HaveCount(2);
            }
            finally
            {
                await aggregator.DisposeAsync();
            }
        }

        [Fact]
        public async Task GrpcStatusCodeCreatesDistinctBuckets()
        {
            var start = DateTimeOffset.UtcNow;
            var aggregator = new StatsAggregator(Mock.Of<IApi>(), GetSettings(), Mock.Of<IDiscoveryService>(), Mock.Of<IStatsdManager>(), isOtlp: false);

            try
            {
                var okSpan = CreateTopLevelSpan(start, "svc");
                okSpan.OperationName = "grpc.call";
                okSpan.SetTag(Tags.GrpcStatusCode, "0");
                okSpan.SetDuration(TimeSpan.FromMilliseconds(100));

                var errorSpan = CreateTopLevelSpan(start, "svc");
                errorSpan.OperationName = "grpc.call";
                errorSpan.SetTag(Tags.GrpcStatusCode, "2");
                errorSpan.SetDuration(TimeSpan.FromMilliseconds(100));

                aggregator.Add(okSpan, errorSpan);

                var buffer = aggregator.CurrentBuffer;
                buffer.Buckets.Should().HaveCount(2);
            }
            finally
            {
                await aggregator.DisposeAsync();
            }
        }

        [Theory]
        [InlineData("rpc.grpc.status_code", "5")]
        [InlineData("grpc.code", "5")]
        [InlineData("rpc.grpc.status.code", "5")]
        [InlineData("grpc.status.code", "5")]
        public async Task GrpcStatusCodeFallbackTags(string tagName, string tagValue)
        {
            var start = DateTimeOffset.UtcNow;
            var aggregator = new StatsAggregator(Mock.Of<IApi>(), GetSettings(), Mock.Of<IDiscoveryService>(), Mock.Of<IStatsdManager>(), isOtlp: false);

            try
            {
                var span = CreateTopLevelSpan(start, "svc");
                span.OperationName = "grpc.call";
                span.SetTag(tagName, tagValue);
                span.SetDuration(TimeSpan.FromMilliseconds(100));

                aggregator.Add(span);

                var buffer = aggregator.CurrentBuffer;
                buffer.Buckets.Should().HaveCount(1);
                var key = buffer.Buckets.Keys.First();
                key.GrpcStatusCode.Should().Be("5");
            }
            finally
            {
                await aggregator.DisposeAsync();
            }
        }

        [Fact]
        public async Task GrpcStatusCodePriorityOrder()
        {
            var start = DateTimeOffset.UtcNow;
            var aggregator = new StatsAggregator(Mock.Of<IApi>(), GetSettings(), Mock.Of<IDiscoveryService>(), Mock.Of<IStatsdManager>(), isOtlp: false);

            try
            {
                // When multiple gRPC tags are present, the highest priority one wins
                var span = CreateTopLevelSpan(start, "svc");
                span.OperationName = "grpc.call";
                span.SetTag("rpc.grpc.status_code", "1");
                span.SetTag("grpc.status.code", "2");
                span.SetDuration(TimeSpan.FromMilliseconds(100));

                aggregator.Add(span);

                var buffer = aggregator.CurrentBuffer;
                buffer.Buckets.Should().HaveCount(1);
                var key = buffer.Buckets.Keys.First();
                key.GrpcStatusCode.Should().Be("1");
            }
            finally
            {
                await aggregator.DisposeAsync();
            }
        }

        [Fact]
        public async Task ServiceSourceCreatesDistinctBuckets()
        {
            var start = DateTimeOffset.UtcNow;
            var aggregator = new StatsAggregator(Mock.Of<IApi>(), GetSettings(), Mock.Of<IDiscoveryService>(), Mock.Of<IStatsdManager>(), isOtlp: false);

            try
            {
                var span1 = CreateTopLevelSpan(start, "svc");
                span1.OperationName = "op";
                span1.Context.ServiceNameSource = "integration";
                span1.SetDuration(TimeSpan.FromMilliseconds(100));

                var span2 = CreateTopLevelSpan(start, "svc");
                span2.OperationName = "op";
                span2.Context.ServiceNameSource = "user";
                span2.SetDuration(TimeSpan.FromMilliseconds(100));

                aggregator.Add(span1, span2);

                var buffer = aggregator.CurrentBuffer;
                buffer.Buckets.Should().HaveCount(2);
            }
            finally
            {
                await aggregator.DisposeAsync();
            }
        }

        [Fact]
        public async Task PeerTagsCreateDistinctBuckets()
        {
            var start = DateTimeOffset.UtcNow;
            var aggregator = new StatsAggregator(Mock.Of<IApi>(), GetSettings(), new StubDiscoveryService(), Mock.Of<IStatsdManager>(), isOtlp: false);

            try
            {
                // Two client spans with same resource but different peer.service values
                // Use Tags.SetTag directly to avoid PeerService special handling in Span.SetTag that requires TraceContext
                var span1 = CreateTopLevelSpan(start, "svc");
                span1.OperationName = "http.client";
                span1.SetTag(Tags.SpanKind, SpanKinds.Client);
                span1.Tags.SetTag(Tags.PeerService, "service-a");
                span1.SetDuration(TimeSpan.FromMilliseconds(100));

                var span2 = CreateTopLevelSpan(start, "svc");
                span2.OperationName = "http.client";
                span2.SetTag(Tags.SpanKind, SpanKinds.Client);
                span2.Tags.SetTag(Tags.PeerService, "service-b");
                span2.SetDuration(TimeSpan.FromMilliseconds(100));

                aggregator.Add(span1, span2);

                var buffer = aggregator.CurrentBuffer;
                // Different peer.service → 2 distinct buckets
                buffer.Buckets.Should().HaveCount(2);
            }
            finally
            {
                await aggregator.DisposeAsync();
            }
        }

        [Theory]
        [InlineData(SpanKinds.Client)]
        [InlineData(SpanKinds.Producer)]
        public async Task PeerTagsHash_MatchesGoAgent_SingleTag(string spanKind)
        {
            // Golden value from Go agent's TestNewAggregation in aggregation_test.go:
            // peer.service:remote-service → hash 3430395298086625290
            // https://github.com/DataDog/datadog-agent/blob/4c45a7cf23b97bf6b904565f88d16e73da83842a/pkg/trace/stats/aggregation_test.go
            var start = DateTimeOffset.UtcNow;
            await using var aggregator = new StatsAggregator(Mock.Of<IApi>(), GetSettings(), Mock.Of<IDiscoveryService>(), Mock.Of<IStatsdManager>(), isOtlp: false);

            var span = CreateTopLevelSpan(start, "svc");
            span.SetTag(Tags.SpanKind, spanKind);
            span.Tags.SetTag("peer.service", "remote-service");

            List<StatsAggregator.PeerTagKey> peerTagKeys = [new("peer.service")];
            var key = aggregator.BuildKey(span, peerTagKeys, out _, out _);

            key.PeerTagsHash.Should().Be(3430395298086625290UL);
        }

        [Fact]
        public async Task PeerTagsHash_MatchesGoAgent_MultipleTags()
        {
            // Golden value from Go agent's TestNewAggregation in aggregation_test.go:
            // db.instance:i-1234, db.system:postgres, peer.service:remote-service → hash 9894752672193411515
            // https://github.com/DataDog/datadog-agent/blob/4c45a7cf23b97bf6b904565f88d16e73da83842a/pkg/trace/stats/aggregation_test.go
            var start = DateTimeOffset.UtcNow;
            await using var aggregator = new StatsAggregator(Mock.Of<IApi>(), GetSettings(), Mock.Of<IDiscoveryService>(), Mock.Of<IStatsdManager>(), isOtlp: false);

            var span = CreateTopLevelSpan(start, "svc");
            span.SetTag(Tags.SpanKind, SpanKinds.Client);
            span.Tags.SetTag("peer.service", "remote-service");
            span.Tags.SetTag("db.instance", "i-1234");
            span.Tags.SetTag("db.system", "postgres");

            // Keys must be pre-sorted (matching agent behavior)
            List<StatsAggregator.PeerTagKey> peerTagKeys = [new("db.instance"), new("db.system"), new("peer.service")];
            var key = aggregator.BuildKey(span, peerTagKeys, out _, out _);

            key.PeerTagsHash.Should().Be(9894752672193411515UL);
        }

        [Fact]
        public async Task PeerTagsHash_MatchesGoAgent_ConsumerMessagingTags()
        {
            // Golden value from Go agent's TestNewAggregation in aggregation_test.go:
            // messaging.destination:topic-foo, messaging.system:kafka → hash 0xf5eeb51fbe7929b4
            // https://github.com/DataDog/datadog-agent/blob/4c45a7cf23b97bf6b904565f88d16e73da83842a/pkg/trace/stats/aggregation_test.go
            var start = DateTimeOffset.UtcNow;
            await using var aggregator = new StatsAggregator(Mock.Of<IApi>(), GetSettings(), Mock.Of<IDiscoveryService>(), Mock.Of<IStatsdManager>(), isOtlp: false);

            var span = CreateTopLevelSpan(start, "svc");
            span.SetTag(Tags.SpanKind, SpanKinds.Consumer);
            span.Tags.SetTag("messaging.destination", "topic-foo");
            span.Tags.SetTag("messaging.system", "kafka");

            List<StatsAggregator.PeerTagKey> peerTagKeys = [new("db.instance"), new("db.system"), new("messaging.destination"), new("messaging.system")];
            var key = aggregator.BuildKey(span, peerTagKeys, out _, out _);

            key.PeerTagsHash.Should().Be(0xf5eeb51fbe7929b4UL);
        }

        [Fact]
        public async Task PeerTagsHash_MatchesGoAgent_EmptyTagsSkipped()
        {
            // Same hash as single tag — empty db.instance and db.system values are skipped
            // https://github.com/DataDog/datadog-agent/blob/4c45a7cf23b97bf6b904565f88d16e73da83842a/pkg/trace/stats/aggregation_test.go
            var start = DateTimeOffset.UtcNow;
            await using var aggregator = new StatsAggregator(Mock.Of<IApi>(), GetSettings(), Mock.Of<IDiscoveryService>(), Mock.Of<IStatsdManager>(), isOtlp: false);

            var span = CreateTopLevelSpan(start, "svc");
            span.SetTag(Tags.SpanKind, SpanKinds.Client);
            span.Tags.SetTag("peer.service", "remote-service");
            span.Tags.SetTag("db.instance", string.Empty);
            span.Tags.SetTag("db.system", string.Empty);

            List<StatsAggregator.PeerTagKey> peerTagKeys = [new("db.instance"), new("db.system"), new("peer.service")];
            var key = aggregator.BuildKey(span, peerTagKeys, out _, out _);

            key.PeerTagsHash.Should().Be(3430395298086625290UL);
        }

        [Fact]
        public async Task PeerTagsHash_MatchesEncodedPeerTags_MultipleTags()
        {
            // Verify that the fast-path hash from BuildKey matches
            // what you'd get by hashing the GetEncodedPeerTags output directly
            var start = DateTimeOffset.UtcNow;
            await using var aggregator = new StatsAggregator(Mock.Of<IApi>(), GetSettings(), Mock.Of<IDiscoveryService>(), Mock.Of<IStatsdManager>(), isOtlp: false);

            var span = CreateTopLevelSpan(start, "svc");
            span.SetTag(Tags.SpanKind, SpanKinds.Client);
            span.Tags.SetTag("peer.service", "remote-service");
            span.Tags.SetTag("db.instance", "i-1234");
            span.Tags.SetTag("db.system", "postgres");

            List<StatsAggregator.PeerTagKey> peerTagKeys = [new("db.instance"), new("db.system"), new("peer.service")];
            var key = aggregator.BuildKey(span, peerTagKeys, out var peerTagResults, out _);
            var encodedTags = StatsAggregator.GetEncodedPeerTags(span, peerTagKeys, in peerTagResults);

            // Hash the encoded tags the same way the Go agent does:
            // FNV-1a of each tag's bytes, chained with a [0] separator
            var expectedHash = FnvHash64.GenerateHash(encodedTags[0], FnvHash64.Version.V1A);
            for (var i = 1; i < encodedTags.Count; i++)
            {
                expectedHash = FnvHash64.GenerateHash(new byte[] { 0 }, FnvHash64.Version.V1A, expectedHash);
                expectedHash = FnvHash64.GenerateHash(encodedTags[i], FnvHash64.Version.V1A, expectedHash);
            }

            key.PeerTagsHash.Should().Be(expectedHash);
        }

        [Fact]
        public async Task PeerTagsHash_MatchesEncodedPeerTags_BaseService()
        {
            // Verify that the fast-path hash from BuildKey matches the encoded base service tag
            var start = DateTimeOffset.UtcNow;
            await using var aggregator = new StatsAggregator(Mock.Of<IApi>(), GetSettings(), Mock.Of<IDiscoveryService>(), Mock.Of<IStatsdManager>(), isOtlp: false);

            var span = CreateTopLevelSpan(start, "svc");
            span.Tags.SetTag(Tags.BaseService, "my-base-service");

            List<StatsAggregator.PeerTagKey> peerTagKeys = [new("peer.service")];
            var key = aggregator.BuildKey(span, peerTagKeys, out var peerTagResults, out _);
            var encodedTags = StatsAggregator.GetEncodedPeerTags(span, peerTagKeys, in peerTagResults);

            encodedTags.Should().HaveCount(1);
            var expectedHash = FnvHash64.GenerateHash(encodedTags[0], FnvHash64.Version.V1A);

            key.PeerTagsHash.Should().Be(expectedHash);
        }

        [Fact]
        public async Task PeerTagsHash_NoMatchingTags_ReturnsZero()
        {
            var start = DateTimeOffset.UtcNow;
            await using var aggregator = new StatsAggregator(Mock.Of<IApi>(), GetSettings(), Mock.Of<IDiscoveryService>(), Mock.Of<IStatsdManager>(), isOtlp: false);

            var span = CreateTopLevelSpan(start, "svc");
            span.SetTag(Tags.SpanKind, SpanKinds.Client);
            // No peer tags set on the span

            List<StatsAggregator.PeerTagKey> peerTagKeys = [new("peer.service")];
            var key = aggregator.BuildKey(span, peerTagKeys, out _, out _);

            key.PeerTagsHash.Should().Be(0UL);
        }

        [Fact]
        public async Task LazySketches_OkOnlyAndErrorOnlyBuckets_AllocateOnlyUsedSketch()
        {
            var start = DateTimeOffset.UtcNow;
            await using var aggregator = new StatsAggregator(Mock.Of<IApi>(), GetSettings(), Mock.Of<IDiscoveryService>(), Mock.Of<IStatsdManager>(), isOtlp: false);

            var okSpan = CreateTopLevelSpan(start, "svc");
            okSpan.OperationName = "op.ok";
            okSpan.SetDuration(TimeSpan.FromMilliseconds(25));

            var errorSpan = CreateTopLevelSpan(start, "svc");
            errorSpan.OperationName = "op.error";
            errorSpan.Error = true;
            errorSpan.SetDuration(TimeSpan.FromMilliseconds(40));

            aggregator.Add(okSpan, errorSpan);

            var okBucket = aggregator.CurrentBuffer.Buckets[aggregator.BuildKey(okSpan)];
            okBucket.OkSummary.Should().NotBeNull();
            okBucket.OkSummary.GetCount().Should().Be(1.0);
            okBucket.ErrorSummary.Should().BeNull();

            var errorBucket = aggregator.CurrentBuffer.Buckets[aggregator.BuildKey(errorSpan)];
            errorBucket.ErrorSummary.Should().NotBeNull();
            errorBucket.ErrorSummary.GetCount().Should().Be(1.0);
            errorBucket.OkSummary.Should().BeNull();
        }

        [Theory]
        [InlineData(false)]
        [InlineData(true)]
        public async Task PeerTags_TypedHttpTagsWithOtelAliases_MatchBothDatadogAndOtelNames(bool otelSemantics)
        {
            var start = DateTimeOffset.UtcNow;
            await using var aggregator = new StatsAggregator(Mock.Of<IApi>(), GetSettings(), Mock.Of<IDiscoveryService>(), Mock.Of<IStatsdManager>(), isOtlp: false);

            var httpTags = new HttpTags
            {
                HttpMethod = "GET",
                HttpUrl = "https://api.example.com/v1/items",
                Host = "api.example.com",
                HttpStatusCode = 200,
            };
            var span = new Span(new SpanContext(1, 2, null, "svc"), start, httpTags, openTelemetrySemanticsEnabled: otelSemantics);
            span.Tags.SetTag("peer.service", "orders-api");

            List<StatsAggregator.PeerTagKey> peerTagKeys =
            [
                new(Tags.HttpMethod),
                new(Tags.HttpRequestMethod),
                new(Tags.HttpResponseStatusCode),
                new(Tags.HttpStatusCode),
                new(Tags.HttpUrl),
                new(Tags.OutHost),
                new(Tags.PeerService),
                new(Tags.ServerAddress),
                new(Tags.UrlFull),
            ];

            var key = aggregator.BuildKey(span, peerTagKeys, out var peerTagResults, out _);
            var encodedTags = StatsAggregator.GetEncodedPeerTags(span, peerTagKeys, in peerTagResults);

            DecodeTags(encodedTags).Should().Equal(
                "http.method:GET",
                "http.request.method:GET",
                "http.response.status_code:200",
                "http.status_code:200",
                "http.url:https://api.example.com/v1/items",
                "out.host:api.example.com",
                "peer.service:orders-api",
                "server.address:api.example.com",
                "url.full:https://api.example.com/v1/items");

            var expectedHash = FnvHash64.GenerateHash(encodedTags[0], FnvHash64.Version.V1A);
            for (var i = 1; i < encodedTags.Count; i++)
            {
                expectedHash = FnvHash64.GenerateHash(new byte[] { 0 }, FnvHash64.Version.V1A, expectedHash);
                expectedHash = FnvHash64.GenerateHash(encodedTags[i], FnvHash64.Version.V1A, expectedHash);
            }

            key.PeerTagsHash.Should().Be(expectedHash);
            key.HttpMethod.Should().Be("GET");
            key.HttpStatusCode.Should().Be(200);
        }

        [Fact]
        public async Task PeerTags_MoreThanEightMatchedTags_SpillsToOverflowInSortedOrder()
        {
            var start = DateTimeOffset.UtcNow;
            await using var aggregator = new StatsAggregator(Mock.Of<IApi>(), GetSettings(), Mock.Of<IDiscoveryService>(), Mock.Of<IStatsdManager>(), isOtlp: false);

            var span = CreateTopLevelSpan(start, "svc");
            span.SetTag(Tags.SpanKind, SpanKinds.Client);

            // Set 10 peer tags in reverse order to exercise inline insertion sorting and overflow spilling (> 8).
            var tagNames = Enumerable.Range(0, 10).Select(i => $"peer.tag.{i:D2}").ToList();
            for (var i = tagNames.Count - 1; i >= 0; i--)
            {
                span.Tags.SetTag(tagNames[i], $"val-{i:D2}");
            }

            var peerTagKeys = tagNames.Select(t => new StatsAggregator.PeerTagKey(t)).ToList();
            var key = aggregator.BuildKey(span, peerTagKeys, out var peerTagResults, out _);
            var encodedTags = StatsAggregator.GetEncodedPeerTags(span, peerTagKeys, in peerTagResults);

            DecodeTags(encodedTags).Should().Equal(tagNames.Select((t, i) => $"{t}:val-{i:D2}"));

            var expectedHash = FnvHash64.GenerateHash(encodedTags[0], FnvHash64.Version.V1A);
            for (var i = 1; i < encodedTags.Count; i++)
            {
                expectedHash = FnvHash64.GenerateHash(new byte[] { 0 }, FnvHash64.Version.V1A, expectedHash);
                expectedHash = FnvHash64.GenerateHash(encodedTags[i], FnvHash64.Version.V1A, expectedHash);
            }

            key.PeerTagsHash.Should().Be(expectedHash);
        }

        [Fact]
        public async Task PeerTags_TraceLevelTags_ResolvedFromTraceContext()
        {
            var start = DateTimeOffset.UtcNow;
            await using var aggregator = new StatsAggregator(Mock.Of<IApi>(), GetSettings(), Mock.Of<IDiscoveryService>(), Mock.Of<IStatsdManager>(), isOtlp: false);

            var traceContext = new TraceContext(new StubDatadogTracer())
            {
                Environment = "prod",
                Origin = "synthetics",
            };
            var span = new Span(new SpanContext(null, traceContext, "svc"), start);
            span.SetTag(Tags.SpanKind, SpanKinds.Client);
            // Shadowing tag on span.Tags should not override TraceContext (matches Span.GetTag semantics).
            span.Tags.SetTag(Tags.Env, "shadowed");
            span.Tags.SetTag("peer.service", "upstream");

            List<StatsAggregator.PeerTagKey> peerTagKeys = [new(Tags.Origin), new(Tags.Env), new("peer.service")];
            var key = aggregator.BuildKey(span, peerTagKeys, out var peerTagResults, out _);
            var encodedTags = StatsAggregator.GetEncodedPeerTags(span, peerTagKeys, in peerTagResults);

            DecodeTags(encodedTags).Should().Equal("_dd.origin:synthetics", "env:prod", "peer.service:upstream");

            var expectedHash = FnvHash64.GenerateHash(encodedTags[0], FnvHash64.Version.V1A);
            for (var i = 1; i < encodedTags.Count; i++)
            {
                expectedHash = FnvHash64.GenerateHash(new byte[] { 0 }, FnvHash64.Version.V1A, expectedHash);
                expectedHash = FnvHash64.GenerateHash(encodedTags[i], FnvHash64.Version.V1A, expectedHash);
            }

            key.PeerTagsHash.Should().Be(expectedHash);
        }

        [Fact]
        public async Task AdditionalTags_PresentValuesDistinguishBuckets()
        {
            var start = DateTimeOffset.UtcNow;
            await using var aggregator = new StatsAggregator(Mock.Of<IApi>(), GetSettingsWithAdditionalTags("region"), Mock.Of<IDiscoveryService>(), Mock.Of<IStatsdManager>(), isOtlp: false);

            var span1 = CreateTopLevelSpan(start, "svc");
            span1.SetTag("region", "us-east-1");

            var span2 = CreateTopLevelSpan(start, "svc");
            span2.SetTag("region", "eu-west-1");

            aggregator.Add(span1, span2);

            // Otherwise-identical spans aggregate separately because their region values differ
            aggregator.CurrentBuffer.Buckets.Should().HaveCount(2);
            aggregator.BuildKey(span1).AdditionalMetricTagsHash.Should().NotBe(aggregator.BuildKey(span2).AdditionalMetricTagsHash);
        }

        [Fact]
        public async Task AdditionalTags_MissingTagBucketsSeparatelyFromPresent()
        {
            var start = DateTimeOffset.UtcNow;
            await using var aggregator = new StatsAggregator(Mock.Of<IApi>(), GetSettingsWithAdditionalTags("region"), Mock.Of<IDiscoveryService>(), Mock.Of<IStatsdManager>(), isOtlp: false);

            var withRegion = CreateTopLevelSpan(start, "svc");
            withRegion.SetTag("region", "us-east-1");

            var withoutRegion = CreateTopLevelSpan(start, "svc");

            aggregator.Add(withRegion, withoutRegion);

            aggregator.CurrentBuffer.Buckets.Should().HaveCount(2);

            // The span without the configured tag contributes no additional-tags dimension (hash 0, empty map)
            var withoutKey = aggregator.BuildKey(withoutRegion);
            withoutKey.AdditionalMetricTagsHash.Should().Be(0UL);
            aggregator.CurrentBuffer.Buckets[withoutKey].AdditionalMetricTags.Should().BeEmpty();

            var withKey = aggregator.BuildKey(withRegion);
            withKey.AdditionalMetricTagsHash.Should().NotBe(0UL);
            DecodeTags(aggregator.CurrentBuffer.Buckets[withKey].AdditionalMetricTags).Should().Equal("region:us-east-1");
        }

        [Fact]
        public async Task AdditionalTags_HashIsConsistentAndOrderIndependent()
        {
            var start = DateTimeOffset.UtcNow;
            await using var aggregator = new StatsAggregator(Mock.Of<IApi>(), GetSettingsWithAdditionalTags("region,tenant"), Mock.Of<IDiscoveryService>(), Mock.Of<IStatsdManager>(), isOtlp: false);

            // Same values, but set on the span in a different order: the hash must match because
            // hashing iterates the configured (sorted) key order, not the span's tag insertion order.
            var span1 = CreateTopLevelSpan(start, "svc");
            span1.SetTag("region", "us-east-1");
            span1.SetTag("tenant", "acme");

            var span2 = CreateTopLevelSpan(start, "svc");
            span2.SetTag("tenant", "acme");
            span2.SetTag("region", "us-east-1");

            aggregator.BuildKey(span1).AdditionalMetricTagsHash
                      .Should().Be(aggregator.BuildKey(span2).AdditionalMetricTagsHash)
                      .And.NotBe(0UL);
        }

        [Fact]
        public async Task AdditionalTags_MultipleKeysAggregateIndependently()
        {
            var start = DateTimeOffset.UtcNow;
            await using var aggregator = new StatsAggregator(Mock.Of<IApi>(), GetSettingsWithAdditionalTags("region,tenant"), Mock.Of<IDiscoveryService>(), Mock.Of<IStatsdManager>(), isOtlp: false);

            Span Make(string region, string tenant)
            {
                var span = CreateTopLevelSpan(start, "svc");
                span.SetTag("region", region);
                span.SetTag("tenant", tenant);
                return span;
            }

            // Four distinct (region, tenant) combinations => four buckets
            aggregator.Add(Make("us", "acme"), Make("us", "beta"), Make("eu", "acme"), Make("eu", "beta"));

            aggregator.CurrentBuffer.Buckets.Should().HaveCount(4);
        }

        [Fact]
        public async Task AdditionalTags_ValueExceedingLengthCap_SubstitutesBlockedByTracer()
        {
            var start = DateTimeOffset.UtcNow;
            await using var aggregator = new StatsAggregator(Mock.Of<IApi>(), GetSettingsWithAdditionalTags("region"), Mock.Of<IDiscoveryService>(), Mock.Of<IStatsdManager>(), isOtlp: false);

            var span = CreateTopLevelSpan(start, "svc");
            span.SetDuration(TimeSpan.FromMilliseconds(100));
            span.SetTag("region", new string('x', 201)); // one over the 200-char cap

            aggregator.Add(span);

            var key = aggregator.BuildKey(span);
            var bucket = aggregator.CurrentBuffer.Buckets[key];

            // The oversized value is masked, but the dimension key and the span's base stats survive
            DecodeTags(bucket.AdditionalMetricTags).Should().Equal("region:tracer_blocked_value");
            bucket.Hits.Should().Be(1);
            bucket.Duration.Should().Be(100 * 1_000_000);
        }

        [Fact]
        public async Task AdditionalTags_ValueAtLengthCap_IsNotBlocked()
        {
            var start = DateTimeOffset.UtcNow;
            await using var aggregator = new StatsAggregator(Mock.Of<IApi>(), GetSettingsWithAdditionalTags("region"), Mock.Of<IDiscoveryService>(), Mock.Of<IStatsdManager>(), isOtlp: false);

            var value = new string('x', 200); // exactly at the cap is allowed
            var span = CreateTopLevelSpan(start, "svc");
            span.SetTag("region", value);

            aggregator.Add(span);

            var bucket = aggregator.CurrentBuffer.Buckets[aggregator.BuildKey(span)];
            DecodeTags(bucket.AdditionalMetricTags).Should().Equal($"region:{value}");
        }

        [Fact]
        public async Task AdditionalTags_EncodedTagsAreSortedByConfiguredKeyOrder()
        {
            var start = DateTimeOffset.UtcNow;
            await using var aggregator = new StatsAggregator(Mock.Of<IApi>(), GetSettingsWithAdditionalTags("tenant,region,az"), Mock.Of<IDiscoveryService>(), Mock.Of<IStatsdManager>(), isOtlp: false);

            var span = CreateTopLevelSpan(start, "svc");
            span.SetTag("region", "us-east-1");
            span.SetTag("tenant", "acme");
            span.SetTag("az", "az-1");

            aggregator.Add(span);

            var bucket = aggregator.CurrentBuffer.Buckets[aggregator.BuildKey(span)];
            // Configured keys are deduped+sorted in settings, so encoding is alphabetical: az, region, tenant
            DecodeTags(bucket.AdditionalMetricTags).Should().Equal("az:az-1", "region:us-east-1", "tenant:acme");
        }

        [Fact]
        public async Task AdditionalTags_DisabledFeature_NoHashContribution()
        {
            var start = DateTimeOffset.UtcNow;
            // No additional tags configured (feature off)
            await using var aggregator = new StatsAggregator(Mock.Of<IApi>(), GetSettings(), Mock.Of<IDiscoveryService>(), Mock.Of<IStatsdManager>(), isOtlp: false);

            var span = CreateTopLevelSpan(start, "svc");
            span.SetTag("region", "us-east-1");

            aggregator.Add(span);

            var key = aggregator.BuildKey(span);
            key.AdditionalMetricTagsHash.Should().Be(0UL);
            aggregator.CurrentBuffer.Buckets[key].AdditionalMetricTags.Should().BeEmpty();
        }

        [Fact]
        public async Task AdditionalTags_PerBucketCap_BlocksOverflowAndMergesAdmitted()
        {
            var start = DateTimeOffset.UtcNow;
            await using var aggregator = new StatsAggregator(Mock.Of<IApi>(), GetSettingsWithAdditionalTags("tenant", cardinalityLimit: 3), Mock.Of<IDiscoveryService>(), Mock.Of<IStatsdManager>(), isOtlp: false);

            Span MakeTenant(string tenant)
            {
                var span = CreateTopLevelSpan(start, "svc");
                span.SetTag("tenant", tenant);
                return span;
            }

            // First 3 distinct tenants are admitted; "d" and "e" overflow into one masked "blocked" bucket.
            aggregator.Add(MakeTenant("a"), MakeTenant("b"), MakeTenant("c"), MakeTenant("d"), MakeTenant("e"));

            // 3 admitted + 1 blocked sink
            aggregator.CurrentBuffer.Buckets.Should().HaveCount(4);

            var blockedBucket = aggregator.CurrentBuffer.Buckets.Values
                                          .Single(b => DecodeTags(b.AdditionalMetricTags).SequenceEqual(new[] { "tracer_blocked_value" }));
            blockedBucket.Hits.Should().Be(2); // d + e merged into the blocked bucket

            // A repeat of an already-admitted key still merges into its existing entry, regardless of the cap.
            aggregator.Add(MakeTenant("a"));
            aggregator.CurrentBuffer.Buckets.Should().HaveCount(4);
            aggregator.CurrentBuffer.Buckets[aggregator.BuildKey(MakeTenant("a"))].Hits.Should().Be(2);
        }

        [Fact]
        public async Task AdditionalTags_PerBucketCap_DoesNotApplyToSpansWithoutAdditionalTags()
        {
            var start = DateTimeOffset.UtcNow;
            await using var aggregator = new StatsAggregator(Mock.Of<IApi>(), GetSettingsWithAdditionalTags("region", cardinalityLimit: 1), Mock.Of<IDiscoveryService>(), Mock.Of<IStatsdManager>(), isOtlp: false);

            // Five distinct buckets (by resource) but none carry the configured tag, so the cap never triggers.
            for (var i = 0; i < 5; i++)
            {
                var span = CreateTopLevelSpan(start, "svc");
                span.ResourceName = $"resource-{i}";
                aggregator.Add(span);
            }

            aggregator.CurrentBuffer.Buckets.Should().HaveCount(5);
            aggregator.CurrentBuffer.Buckets.Values.Should().OnlyContain(b => b.AdditionalMetricTags.Count == 0);

            // A span that does carry the tag is still admitted, since the budget was never consumed.
            var withRegion = CreateTopLevelSpan(start, "svc");
            withRegion.ResourceName = "resource-with-region";
            withRegion.SetTag("region", "us-east-1");
            aggregator.Add(withRegion);

            DecodeTags(aggregator.CurrentBuffer.Buckets[aggregator.BuildKey(withRegion)].AdditionalMetricTags)
                .Should().Equal("region:us-east-1");
        }

        [Fact]
        public async Task AdditionalTags_PerBucketCap_OverflowDropsConfiguredKeyNames()
        {
            var start = DateTimeOffset.UtcNow;
            // Two configured keys, cap of 1 so the second distinct combination overflows.
            await using var aggregator = new StatsAggregator(Mock.Of<IApi>(), GetSettingsWithAdditionalTags("region,tenant", cardinalityLimit: 1), Mock.Of<IDiscoveryService>(), Mock.Of<IStatsdManager>(), isOtlp: false);

            // First combination admitted; the second collapses into the masked overflow bucket.
            aggregator.Add(MakeSpan("us", "acme"), MakeSpan("eu", "globex"));

            var blocked = aggregator.CurrentBuffer.Buckets.Values
                                    .Single(b => DecodeTags(b.AdditionalMetricTags).SequenceEqual(new[] { "tracer_blocked_value" }));

            DecodeTags(blocked.AdditionalMetricTags).Should().Equal("tracer_blocked_value");
            blocked.Hits.Should().Be(1); // just the overflowing span

            Span MakeSpan(string region, string tenant)
            {
                var span = CreateTopLevelSpan(start, "svc");
                span.SetTag("region", region);
                span.SetTag("tenant", tenant);
                return span;
            }
        }

        [Fact]
        public async Task AdditionalTags_FlushResetsCardinalityBudget()
        {
            var start = DateTimeOffset.UtcNow;
            var aggregator = new StatsAggregator(Mock.Of<IApi>(), GetSettingsWithAdditionalTags("region", cardinalityLimit: 1), new StubDiscoveryService(), Mock.Of<IStatsdManager>(), isOtlp: false);

            // Dispose so the background flush completes and explicit Flush() runs synchronously without delay.
            await aggregator.DisposeAsync();

            Span MakeRegion(string region)
            {
                var span = CreateTopLevelSpan(start, "svc");
                span.SetTag("region", region);
                return span;
            }

            aggregator.Add(MakeRegion("a")); // admitted (budget now full)
            aggregator.Add(MakeRegion("b")); // blocked: budget of 1 exhausted

            var bufferBeforeFlush = aggregator.CurrentBuffer;
            bufferBeforeFlush.Buckets.Should().HaveCount(2); // region=a + blocked sink

            // Flush swaps the buffer and resets the per-bucket cardinality budget.
            await aggregator.Flush();

            aggregator.Add(MakeRegion("c")); // fresh budget => admitted with its real value, not masked

            var bufferAfterFlush = aggregator.CurrentBuffer;
            bufferAfterFlush.Should().NotBeSameAs(bufferBeforeFlush);
            DecodeTags(bufferAfterFlush.Buckets[aggregator.BuildKey(MakeRegion("c"))].AdditionalMetricTags)
                .Should().Equal("region:c");
        }

        [Fact]
        public async Task AdditionalTags_RetainedBucketIsGatedByCapWhenReactivated()
        {
            var start = DateTimeOffset.UtcNow;
            var aggregator = new StatsAggregator(Mock.Of<IApi>(), GetSettingsWithAdditionalTags("region", cardinalityLimit: 1), new StubDiscoveryService(), Mock.Of<IStatsdManager>(), isOtlp: false);

            // Dispose so the background flush completes and explicit Flush() runs synchronously without delay.
            await aggregator.DisposeAsync();

            // Admit one real additional-tag bucket, then rotate two flushes back to the same buffer. region=a
            // had hits, so it is retained (with Hits == 0) and the per-flush budget is reset to 0.
            aggregator.Add(MakeRegion("a"));
            var retainingBuffer = aggregator.CurrentBuffer;
            await aggregator.Flush();
            await aggregator.Flush();
            aggregator.CurrentBuffer.Should().BeSameAs(retainingBuffer);

            // In the new interval, activate two distinct additional-tag values. The first consumes the budget of
            // 1; re-activating the retained region=a is over budget, so it is masked into the blocked sink rather
            // than serializing its retained real bucket. This is the hard cap holding across the rotation.
            aggregator.Add(MakeRegion("b")); // new, admitted real (budget now full)
            aggregator.Add(MakeRegion("a")); // retained, first hit this interval, over budget => masked

            var buckets = aggregator.CurrentBuffer.Buckets.Values.ToList();

            // Exactly one real additional-tag bucket has hits this interval; region=a's retained real bucket got none.
            buckets.Count(b => b.AdditionalMetricTags.Count > 0 && b.Hits > 0 && DecodeTags(b.AdditionalMetricTags)[0] != "tracer_blocked_value")
                   .Should().Be(1);
            buckets.Single(b => DecodeTags(b.AdditionalMetricTags).SequenceEqual(new[] { "region:b" })).Hits.Should().Be(1);
            buckets.Single(b => DecodeTags(b.AdditionalMetricTags).SequenceEqual(new[] { "region:a" })).Hits.Should().Be(0);
            buckets.Single(b => DecodeTags(b.AdditionalMetricTags).SequenceEqual(new[] { "tracer_blocked_value" })).Hits.Should().Be(1);

            Span MakeRegion(string region)
            {
                var span = CreateTopLevelSpan(start, "svc");
                span.SetTag("region", region);
                return span;
            }
        }

        [Fact]
        public async Task Resource_PerFieldCap_FoldsOverflowToSentinel()
        {
            var start = DateTimeOffset.UtcNow;
            await using var aggregator = new StatsAggregator(Mock.Of<IApi>(), GetSettingsWithCardinalityLimits(resourceLimit: 2), Mock.Of<IDiscoveryService>(), Mock.Of<IStatsdManager>(), isOtlp: false);

            Span MakeResource(string resource)
            {
                var span = CreateTopLevelSpan(start, "svc");
                span.ResourceName = resource;
                return span;
            }

            // First 2 distinct resources are admitted; "c" and "d" fold into one sentinel-resource bucket.
            aggregator.Add(MakeResource("a"), MakeResource("b"), MakeResource("c"), MakeResource("d"));

            var buckets = aggregator.CurrentBuffer.Buckets.Values.ToList();
            buckets.Should().HaveCount(3); // a, b, + sentinel sink
            buckets.Count(b => b.Key.Resource is "a" or "b").Should().Be(2);
            buckets.Single(b => b.Key.Resource == "tracer_blocked_value").Hits.Should().Be(2); // c + d merged
        }

        [Fact]
        public async Task HttpEndpoint_PerFieldCap_FoldsOverflowToSentinel()
        {
            var start = DateTimeOffset.UtcNow;
            await using var aggregator = new StatsAggregator(Mock.Of<IApi>(), GetSettingsWithCardinalityLimits(httpEndpointLimit: 2), Mock.Of<IDiscoveryService>(), Mock.Of<IStatsdManager>(), isOtlp: false);

            Span MakeEndpoint(string route)
            {
                var span = CreateTopLevelSpan(start, "svc");
                span.OperationName = "http.request";
                span.SetTag(Tags.HttpRoute, route);
                return span;
            }

            // First 2 distinct endpoints are admitted; "/c" and "/d" fold into one sentinel-endpoint bucket.
            aggregator.Add(MakeEndpoint("/a"), MakeEndpoint("/b"), MakeEndpoint("/c"), MakeEndpoint("/d"));

            var buckets = aggregator.CurrentBuffer.Buckets.Values.ToList();
            buckets.Count(b => b.Key.HttpEndpoint is "/a" or "/b").Should().Be(2);
            buckets.Single(b => b.Key.HttpEndpoint == "tracer_blocked_value").Hits.Should().Be(2); // /c + /d merged
        }

        [Fact]
        public async Task PeerTags_PerFieldCap_ClearsOverflowCombinations()
        {
            var start = DateTimeOffset.UtcNow;
            // StubDiscoveryService advertises peer.service as a peer tag, so peer-tag hashing is active.
            await using var aggregator = new StatsAggregator(Mock.Of<IApi>(), GetSettingsWithCardinalityLimits(peerTagsLimit: 2), new StubDiscoveryService(), Mock.Of<IStatsdManager>(), isOtlp: false);

            Span MakePeer(string peer)
            {
                var span = CreateTopLevelSpan(start, "svc");
                span.SetTag(Tags.SpanKind, SpanKinds.Client);
                span.Tags.SetTag("peer.service", peer);
                return span;
            }

            // First 2 distinct peer-tag combinations are admitted; p3/p4 have their peer tags collapsed
            // to the sentinel and merge into the single collapsed peer-tags row.
            aggregator.Add(MakePeer("p1"), MakePeer("p2"), MakePeer("p3"), MakePeer("p4"));

            var buckets = aggregator.CurrentBuffer.Buckets.Values.ToList();
            buckets.Count(b => b.Key.PeerTagsHash != 0).Should().Be(2); // p1, p2 admitted with real peer tags

            var collapsed = buckets.Single(b => b.Key.PeerTagsHash == 0); // p3 + p4 merged
            collapsed.Hits.Should().Be(2);
            DecodeTags(collapsed.PeerTags).Should().Equal("tracer_blocked_value");
        }

        [Fact]
        public async Task WholeKeyCap_CollapsesNewBucketsToOverflowRow()
        {
            var start = DateTimeOffset.UtcNow;
            // Drive cardinality through the service dimension, which has no per-field cap, so only the
            // whole-key backstop can bound it.
            await using var aggregator = new StatsAggregator(Mock.Of<IApi>(), GetSettingsWithCardinalityLimits(bucketsLimit: 2), Mock.Of<IDiscoveryService>(), Mock.Of<IStatsdManager>(), isOtlp: false);

            aggregator.Add(
                CreateTopLevelSpan(start, "s1"),
                CreateTopLevelSpan(start, "s2"),
                CreateTopLevelSpan(start, "s3"),
                CreateTopLevelSpan(start, "s4"));

            var buckets = aggregator.CurrentBuffer.Buckets.Values.ToList();
            buckets.Should().HaveCount(3); // s1, s2 admitted + the single overflow row

            var overflow = buckets.Single(b => b.Key.Service == "tracer_blocked_value");
            overflow.Key.Resource.Should().Be("tracer_blocked_value");
            overflow.Key.OperationName.Should().Be("tracer_blocked_value");
            overflow.Hits.Should().Be(2); // s3 + s4 merged into the overflow row
        }

        [Fact]
        public async Task WholeKeyCap_ResetsAcrossFlushWindow_DoesNotCollapseRetainedBuckets()
        {
            var start = DateTimeOffset.UtcNow;
            var aggregator = new StatsAggregator(Mock.Of<IApi>(), GetSettingsWithCardinalityLimits(bucketsLimit: 2), new StubDiscoveryService(), Mock.Of<IStatsdManager>(), isOtlp: false);

            // Dispose so the background flush completes and explicit Flush() runs synchronously without delay.
            await aggregator.DisposeAsync();

            // Fill the whole-key budget of 2 with services that receive hits, so both buckets are retained
            // (cleared to Hits == 0) for sketch reuse rather than pruned when the buffer is reused.
            aggregator.Add(CreateTopLevelSpan(start, "s1"));
            aggregator.Add(CreateTopLevelSpan(start, "s2"));

            var retainingBuffer = aggregator.CurrentBuffer;
            retainingBuffer.Buckets.Should().HaveCount(2);

            // Two flushes rotate back to the same buffer (BufferCount == 2); s1/s2 are retained with Hits == 0.
            await aggregator.Flush();
            await aggregator.Flush();
            aggregator.CurrentBuffer.Should().BeSameAs(retainingBuffer);
            retainingBuffer.Buckets.Should().HaveCount(2, "retained buckets survive across the rotation for sketch reuse");
            retainingBuffer.ActiveBucketCount.Should().Be(0, "the per-window active-bucket count resets each flush");

            // A new distinct service in the fresh window must get its own real bucket, not be collapsed into
            // the overflow row by the stale retained buckets that still occupy Buckets.Count.
            aggregator.Add(CreateTopLevelSpan(start, "s3"));

            var newBucket = aggregator.CurrentBuffer.Buckets.Values.Single(b => b.Key.Service == "s3");
            newBucket.Hits.Should().Be(1);
            aggregator.CurrentBuffer.Buckets.Values.Should().NotContain(
                b => b.Key.Service == "tracer_blocked_value" && b.Hits > 0,
                "normal endpoint churn under the cap must not be collapsed in a fresh window");
        }

        [Fact]
        public async Task WholeKeyCap_OverflowRow_EncodesSentinelPeerAndAdditionalTags()
        {
            var start = DateTimeOffset.UtcNow;
            await using var aggregator = new StatsAggregator(Mock.Of<IApi>(), GetSettingsWithCardinalityLimits(bucketsLimit: 1), Mock.Of<IDiscoveryService>(), Mock.Of<IStatsdManager>(), isOtlp: false);

            // s1 fills the single-bucket budget; s2 collapses into the whole-key overflow row.
            aggregator.Add(
                CreateTopLevelSpan(start, "s1"),
                CreateTopLevelSpan(start, "s2"));

            var overflow = aggregator.CurrentBuffer.Buckets.Values.Single(b => b.Key.Service == "tracer_blocked_value");

            DecodeTags(overflow.PeerTags).Should().Equal("tracer_blocked_value");
            DecodeTags(overflow.AdditionalMetricTags).Should().Equal("tracer_blocked_value");
        }

        [Fact]
        public async Task Resource_PerFieldCap_ResetsOnFlush()
        {
            var start = DateTimeOffset.UtcNow;
            var aggregator = new StatsAggregator(Mock.Of<IApi>(), GetSettingsWithCardinalityLimits(resourceLimit: 1), new StubDiscoveryService(), Mock.Of<IStatsdManager>(), isOtlp: false);

            // Dispose so the background flush completes and explicit Flush() runs synchronously without delay.
            await aggregator.DisposeAsync();

            Span MakeResource(string resource)
            {
                var span = CreateTopLevelSpan(start, "svc");
                span.ResourceName = resource;
                return span;
            }

            aggregator.Add(MakeResource("a")); // admitted (budget now full)
            aggregator.Add(MakeResource("b")); // folded: budget of 1 exhausted

            var bufferBeforeFlush = aggregator.CurrentBuffer;
            bufferBeforeFlush.Buckets.Should().HaveCount(2); // resource=a + sentinel sink

            // Flush swaps the buffer and resets the per-field admission set.
            await aggregator.Flush();

            aggregator.Add(MakeResource("c")); // fresh budget => admitted with its real resource

            var bufferAfterFlush = aggregator.CurrentBuffer;
            bufferAfterFlush.Should().NotBeSameAs(bufferBeforeFlush);
            bufferAfterFlush.Buckets.Values.Should().ContainSingle(b => b.Key.Resource == "c");
        }

        [Theory]
        [InlineData(false, 5000)]
        [InlineData(true, 15000)]
        public async Task ResourceLength_TruncatedToConfiguredByteCap(bool bigResource, int expectedMaxBytes)
        {
            // Resource truncation only runs when the tracer owns obfuscation (version 1).
            var discovery = new StubDiscoveryService(obfuscationVersion: 1, featureFlags: bigResource ? ["big_resource"] : null);
            await using var aggregator = new StatsAggregator(Mock.Of<IApi>(), GetSettings(), discovery, Mock.Of<IStatsdManager>(), isOtlp: false);

            var span = CreateTopLevelSpan(DateTimeOffset.UtcNow, "svc");
            span.OperationName = "op";
            span.ResourceName = new string('x', 20000); // ASCII: 1 byte per char
            var chunk = new SpanCollection([span]);

            aggregator.ProcessTrace(ref chunk);

            // ASCII => byte length == char length, truncated to exactly the configured cap.
            System.Text.Encoding.UTF8.GetByteCount(chunk[0].ResourceName).Should().BeLessOrEqualTo(expectedMaxBytes);
            chunk[0].ResourceName.Length.Should().Be(expectedMaxBytes);
        }

        [Fact]
        public async Task ResourceLength_NotTruncatedWhenObfuscationDisabled()
        {
            // Obfuscation disabled (version 0): the tracer does not own normalization/obfuscation, so the
            // RFC §4 resource length cap is not applied and the agent caps the resource instead.
            var discovery = new StubDiscoveryService(obfuscationVersion: 0);
            await using var aggregator = new StatsAggregator(Mock.Of<IApi>(), GetSettings(), discovery, Mock.Of<IStatsdManager>(), isOtlp: false);

            var span = CreateTopLevelSpan(DateTimeOffset.UtcNow, "svc");
            span.OperationName = "op";
            span.ResourceName = new string('x', 20000);
            var chunk = new SpanCollection([span]);

            aggregator.ProcessTrace(ref chunk);

            chunk[0].ResourceName.Length.Should().Be(20000); // left untouched
        }

        [Fact]
        public async Task CollapsedSpans_RecordedOnStatsdHealthMetric()
        {
            var start = DateTimeOffset.UtcNow;
            var dogStatsd = new Mock<Vendors.StatsdClient.IDogStatsd>();
            var statsd = new TestStatsdManager(dogStatsd.Object);
            var settings = TracerSettings.Create(new Dictionary<string, object>
            {
                { ConfigurationKeys.TracerMetricsEnabled, true },
                { ConfigurationKeys.StatsResourceCardinalityLimit, 1 },
            });

            var aggregator = new StatsAggregator(Mock.Of<IApi>(), settings, new StubDiscoveryService(), statsd, isOtlp: false);

            // Dispose so the explicit Flush() below runs synchronously without waiting on the interval.
            await aggregator.DisposeAsync();

            Span MakeResource(string resource)
            {
                var span = CreateTopLevelSpan(start, "svc");
                span.ResourceName = resource;
                return span;
            }

            aggregator.Add(MakeResource("a")); // admitted (budget of 1 now full)
            aggregator.Add(MakeResource("b")); // folded => one collapsed span

            await aggregator.Flush();

            // The statsd health metric is aggregated per cardinality-tag combination and emitted once per flush.
            dogStatsd.Verify(
                s => s.Counter(
                    TracerMetricNames.Stats.CollapsedSpans,
                    1d,
                    It.IsAny<double>(),
                    It.Is<string[]>(tags => tags.Contains("collapsed:resource"))),
                Times.Once());
        }

        [Fact]
        public async Task CollapsedSpans_HealthMetricIsScopedPerFlushWindow()
        {
            var start = DateTimeOffset.UtcNow;
            var dogStatsd = new Mock<Vendors.StatsdClient.IDogStatsd>();
            var statsd = new TestStatsdManager(dogStatsd.Object);
            var settings = TracerSettings.Create(new Dictionary<string, object>
            {
                { ConfigurationKeys.TracerMetricsEnabled, true },
                { ConfigurationKeys.StatsResourceCardinalityLimit, 1 },
            });

            var aggregator = new StatsAggregator(Mock.Of<IApi>(), settings, new StubDiscoveryService(), statsd, isOtlp: false);

            // Dispose so the explicit Flush() calls below run synchronously without waiting on the interval.
            await aggregator.DisposeAsync();

            // Three flush windows that all reuse the same two buffers (BufferCount == 2). Each window collapses
            // exactly one span ("b" folds into the sentinel resource), so each flush must emit the counter with
            // value 1. Without resetting the reporter per window, the reused buffer's count would accumulate and
            // the third window would emit value 2.
            for (var i = 0; i < 3; i++)
            {
                aggregator.Add(MakeResource("a")); // admitted (budget of 1 now full)
                aggregator.Add(MakeResource("b")); // folded => one collapsed span this window
                await aggregator.Flush();
            }

            dogStatsd.Verify(
                s => s.Counter(
                    TracerMetricNames.Stats.CollapsedSpans,
                    1d,
                    It.IsAny<double>(),
                    It.Is<string[]>(tags => tags.Contains("collapsed:resource"))),
                Times.Exactly(3));

            Span MakeResource(string resource)
            {
                var span = CreateTopLevelSpan(start, "svc");
                span.ResourceName = resource;
                return span;
            }
        }

        private static List<string> DecodeTags(List<byte[]> encoded)
            => encoded.Select(bytes => System.Text.Encoding.UTF8.GetString(bytes)).ToList();

        /// <summary>
        /// Creates a top-level span with a TraceContext.
        /// </summary>
        private static Span CreateTopLevelSpan(DateTimeOffset start, string serviceName = null)
        {
            var tracer = new StubDatadogTracer();
            var traceContext = new TraceContext(tracer);
            var context = new SpanContext(null, traceContext, serviceName);
            return new Span(context, start);
        }

        private static TracerSettings GetOtlpSettings(bool spanMetricsEnabled)
        {
            return TracerSettings.Create(new()
            {
                { ConfigurationKeys.OpenTelemetry.TracesExporter, "otlp" },
                { ConfigurationKeys.OpenTelemetry.TracesSpanMetricsEnabled, spanMetricsEnabled },
                { ConfigurationKeys.StatsComputationEnabled, true },
            });
        }

        private static TracerSettings GetSettings(int? statsComputationIntervalSeconds = null)
        {
            var settings = statsComputationIntervalSeconds.HasValue
                               ? TracerSettings.Create(new() { { ConfigurationKeys.StatsComputationInterval, statsComputationIntervalSeconds.Value } })
                               : new TracerSettings();

            return settings;
        }

        private static TracerSettings GetSettingsWithAdditionalTags(string additionalTags, int? cardinalityLimit = null)
        {
            var config = new Dictionary<string, object>
            {
                { ConfigurationKeys.ExperimentalFeaturesEnabled, ConfigurationKeys.StatsAdditionalTags },
                { ConfigurationKeys.StatsAdditionalTags, additionalTags },
            };

            if (cardinalityLimit.HasValue)
            {
                config[ConfigurationKeys.StatsAdditionalTagsCardinalityLimit] = cardinalityLimit.Value;
            }

            return TracerSettings.Create(config);
        }

        private static TracerSettings GetSettingsWithCardinalityLimits(
            int? resourceLimit = null,
            int? httpEndpointLimit = null,
            int? peerTagsLimit = null,
            int? bucketsLimit = null)
        {
            var config = new Dictionary<string, object>();

            if (resourceLimit.HasValue)
            {
                config[ConfigurationKeys.StatsResourceCardinalityLimit] = resourceLimit.Value;
            }

            if (httpEndpointLimit.HasValue)
            {
                config[ConfigurationKeys.StatsHttpEndpointCardinalityLimit] = httpEndpointLimit.Value;
            }

            if (peerTagsLimit.HasValue)
            {
                config[ConfigurationKeys.StatsPeerTagsCardinalityLimit] = peerTagsLimit.Value;
            }

            if (bucketsLimit.HasValue)
            {
                config[ConfigurationKeys.StatsComputationBucketsCardinalityLimit] = bucketsLimit.Value;
            }

            return TracerSettings.Create(config);
        }

        // Re-implement timestamp conversion to independently verify the operation
        private static double ConvertTimestamp(long ns)
        {
            // 10 bits precision (any value will be +/- 1/1024)
            const long roundMask = 1 << 10;

            int shift = 0;

            while (ns > roundMask)
            {
                ns >>= 1;
                shift++;
            }

            return ns << shift;
        }

        private class StubDiscoveryService(
            int obfuscationVersion = 0,
            AgentTraceFilterConfig traceFilterConfig = null,
            List<string> featureFlags = null) : IDiscoveryService
        {
            public void SubscribeToChanges(Action<AgentConfiguration> callback)
            {
                callback(new AgentConfiguration(
                             configurationEndpoint: "configurationEndpoint",
                             debuggerEndpoint: "debuggerEndpoint",
                             debuggerV2Endpoint: "debuggerV2Endpoint",
                             diagnosticsEndpoint: "diagnosticsEndpoint",
                             symbolDbEndpoint: "symbolDbEndpoint",
                             agentVersion: null,
                             statsEndpoint: "traceStatsEndpoint",
                             dataStreamsMonitoringEndpoint: "dataStreamsMonitoringEndpoint",
                             eventPlatformProxyEndpoint: "eventPlatformProxyEndpoint",
                             telemetryProxyEndpoint: "telemetryProxyEndpoint",
                             tracerFlareEndpoint: "tracerFlareEndpoint",
                             containerTagsHash: "containerTagsHash",
                             clientDropP0: true,
                             spanMetaStructs: true,
                             spanEvents: true,
                             peerTags: [Tags.PeerService],
                             obfuscationVersion: obfuscationVersion,
                             traceFilterConfig: traceFilterConfig,
                             featureFlags: featureFlags));
            }

            public void RemoveSubscription(Action<AgentConfiguration> callback)
            {
            }

            public Task DisposeAsync() => Task.CompletedTask;

            public void SetCurrentConfigStateHash(string configStateHash)
            {
            }
        }
    }
}
