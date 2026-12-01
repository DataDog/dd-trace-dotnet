// <copyright file="DebuggerGuardrailTelemetryTests.cs" company="Datadog">
// Unless explicitly stated otherwise all files in this repository are licensed under the Apache 2 License.
// This product includes software developed at Datadog (https://www.datadoghq.com/). Copyright 2017 Datadog, Inc.
// </copyright>

#nullable enable

using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Datadog.Trace.Debugger;
using Datadog.Trace.Debugger.Expressions;
using Datadog.Trace.Debugger.Sink;
using Datadog.Trace.Debugger.Upload;
using Datadog.Trace.Telemetry;
using Datadog.Trace.Telemetry.Metrics;
using Datadog.Trace.Tests.Telemetry;
using FluentAssertions;
using FluentAssertions.Execution;
using Moq;
using Xunit;

namespace Datadog.Trace.Tests.Telemetry.Collectors;

[Collection(nameof(TelemetryFactoryTests))]
public class DebuggerGuardrailTelemetryTests
{
    private static readonly string[] SkippedEventTypeTags = ["event_type:snapshot", "event_type:log", "event_type:metric", "event_type:span"];
    private static readonly string[] CaptureEventTypeTags = ["event_type:snapshot", "event_type:log"];
    private static readonly string[] EventsSkippedReasonTags = ["reason:rateLimitGlobal", "reason:rateLimitProbe", "reason:evaluationTimeout"];
    private static readonly string[] EventsDroppedReasonTags = ["reason:queueFull", "reason:payloadTooLarge", "reason:routeUnavailable"];
    private static readonly string[] CaptureIncompleteReasonTags = ["reason:runtimeError", "reason:timeout", "reason:depth", "reason:fieldCount", "reason:collectionSize", "reason:stringLength", "reason:payloadTooLarge", "reason:other"];

    [Fact]
    public async Task MetricsHaveExpectedContractAndAllCombinations()
    {
        var collector = new MetricsTelemetryCollector(Timeout.InfiniteTimeSpan);

        foreach (var reason in GetEnumValues<MetricTags.DebuggerEventsSkippedReason>())
        {
            foreach (var eventType in GetEnumValues<MetricTags.DebuggerEventType>())
            {
                collector.RecordCountDebuggerEventsSkipped(reason, eventType);
            }
        }

        foreach (var reason in GetEnumValues<MetricTags.DebuggerEventsDroppedReason>())
        {
            foreach (var eventType in GetEnumValues<MetricTags.DebuggerCaptureEventType>())
            {
                collector.RecordCountDebuggerEventsDropped(reason, eventType);
            }
        }

        foreach (var eventType in GetEnumValues<MetricTags.DebuggerCaptureEventType>())
        {
            foreach (var reason in GetEnumValues<MetricTags.DebuggerCaptureIncompleteReason>())
            {
                collector.RecordCountDebuggerCaptureIncomplete(eventType, reason);
            }
        }

        collector.AggregateMetrics();
        var metrics = collector.GetMetrics().Metrics!;

        using (new AssertionScope())
        {
            metrics.Should().HaveCount(34);
            metrics.Should().OnlyContain(
                metric => metric.Namespace == MetricNamespaceConstants.Debugger
                       && metric.Common
                       && metric.Type == TelemetryMetricType.Count
                       && metric.Points.Count == 1
                       && metric.Points[0].Value == 1);

            GetTagCombinations(metrics, "events.skipped")
               .Should()
               .BeEquivalentTo(GetExpectedCombinations(EventsSkippedReasonTags, SkippedEventTypeTags));
            GetTagCombinations(metrics, "events.dropped")
               .Should()
               .BeEquivalentTo(GetExpectedCombinations(EventsDroppedReasonTags, CaptureEventTypeTags));
            GetTagCombinations(metrics, "capture.incomplete")
               .Should()
               .BeEquivalentTo(GetExpectedCombinations(CaptureEventTypeTags, CaptureIncompleteReasonTags));
        }

        await collector.DisposeAsync();
    }

    [Fact]
    public async Task RecordEventsSkipped_EmitsOnlyCaptureEventTypes()
    {
        var collector = new MetricsTelemetryCollector(Timeout.InfiniteTimeSpan);
        var previous = TelemetryFactory.SetMetricsForTesting(collector);
        try
        {
            DebuggerGuardrailMetrics.RecordEventsSkipped(ProbeType.Metric, MetricTags.DebuggerEventsSkippedReason.RateLimitProbe);
            DebuggerGuardrailMetrics.RecordEventsSkipped(ProbeType.SpanDecoration, MetricTags.DebuggerEventsSkippedReason.RateLimitGlobal);
            DebuggerGuardrailMetrics.RecordEventsSkipped(ProbeType.Snapshot, MetricTags.DebuggerEventsSkippedReason.RateLimitProbe);
            DebuggerGuardrailMetrics.RecordEventsSkipped(ProbeType.Log, MetricTags.DebuggerEventsSkippedReason.RateLimitProbe);

            collector.AggregateMetrics();
            var metrics = collector.GetMetrics().Metrics!;

            GetTagCombinations(metrics, "events.skipped")
               .Should()
               .BeEquivalentTo(["reason:rateLimitProbe;event_type:snapshot", "reason:rateLimitProbe;event_type:log"]);
        }
        finally
        {
            TelemetryFactory.SetMetricsForTesting(previous);
            await collector.DisposeAsync();
        }
    }

    [Theory]
    [InlineData(false, "event_type:snapshot")]
    [InlineData(true, "event_type:log")]
    public async Task Upload_CountsEventsInRouteRejectedBatches(bool log, string eventTag)
    {
        var collector = new MetricsTelemetryCollector(Timeout.InfiniteTimeSpan);
        var previous = TelemetryFactory.SetMetricsForTesting(collector);
        try
        {
            var api = new Mock<IBatchUploadApi>();
            api.SetupSequence(x => x.SendBatchAsync(It.IsAny<ArraySegment<byte>>()))
               .ReturnsAsync(BatchUploadResult.RouteUnavailable)
               .ReturnsAsync(BatchUploadResult.Failed)
               .ReturnsAsync(BatchUploadResult.Sent);
            var eventType = log ? MetricTags.DebuggerCaptureEventType.Log : MetricTags.DebuggerCaptureEventType.Snapshot;
            var uploader = BatchUploader.Create(api.Object, eventType);

            await uploader.Upload(["{}", new string('x', BatchUploader.MaxSinglePayloadSize), "{}"]);
            await uploader.Upload(["{}"]);
            await uploader.Upload(["{}"]);

            collector.AggregateMetrics();
            var metric = collector.GetMetrics().Metrics!.Should()
                                  .ContainSingle(candidate => candidate.Namespace == MetricNamespaceConstants.Debugger && candidate.Metric == "events.dropped").Which;
            metric.Tags.Should().BeEquivalentTo(["reason:routeUnavailable", eventTag]);
            metric.Points.Should().ContainSingle().Which.Value.Should().Be(2);
        }
        finally
        {
            TelemetryFactory.SetMetricsForTesting(previous);
            await collector.DisposeAsync();
        }
    }

    private static T[] GetEnumValues<T>()
        => Enum.GetValues(typeof(T)).Cast<T>().ToArray();

    private static IEnumerable<string> GetExpectedCombinations(string[] firstTags, string[] secondTags)
    {
        for (var i = 0; i < firstTags.Length; i++)
        {
            for (var j = 0; j < secondTags.Length; j++)
            {
                yield return string.Concat(firstTags[i], ";", secondTags[j]);
            }
        }
    }

    private static IEnumerable<string> GetTagCombinations(IEnumerable<MetricData> metrics, string metricName)
        => metrics.Where(metric => metric.Metric == metricName).Select(metric => string.Join(";", metric.Tags!));
}
