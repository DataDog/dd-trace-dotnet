// <copyright file="ActivityCreatedTelemetryTests.cs" company="Datadog">
// Unless explicitly stated otherwise all files in this repository are licensed under the Apache 2 License.
// This product includes software developed at Datadog (https://www.datadoghq.com/). Copyright 2017 Datadog, Inc.
// </copyright>

using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Datadog.Trace.Activity.Handlers;
using Datadog.Trace.Agent;
using Datadog.Trace.Configuration;
using Datadog.Trace.Telemetry;
using Datadog.Trace.TestHelpers.TestTracer;
using FluentAssertions;
using Moq;
using Xunit;
using SD = System.Diagnostics;

namespace Datadog.Trace.Tests.Activity;

public class ActivityCreatedTelemetryTests
{
    private const string SourceName = "ActivityCreatedTelemetryTests";
    private const string MetricName = "activity_created";

    public enum HandlerKind
    {
        Default,
        Ignore,
    }

    [Theory]
    [InlineData(HandlerKind.Default, "custom-operation", SD.ActivityIdFormat.W3C, "handling:span", "id_type:w3c")]
    [InlineData(HandlerKind.Default, "custom-operation", SD.ActivityIdFormat.Hierarchical, "handling:span", "id_type:hierarchical")]
    [InlineData(HandlerKind.Default, "System.Net.Http.HttpRequestOut", SD.ActivityIdFormat.W3C, "handling:ignored_operation_name", "id_type:w3c")]
    [InlineData(HandlerKind.Default, "Microsoft.AspNetCore.Hosting.HttpRequestIn", SD.ActivityIdFormat.Hierarchical, "handling:ignored_operation_name", "id_type:hierarchical")]
    [InlineData(HandlerKind.Ignore, "custom-operation", SD.ActivityIdFormat.W3C, "handling:ignored_source", "id_type:w3c")]
    [InlineData(HandlerKind.Ignore, "custom-operation", SD.ActivityIdFormat.Hierarchical, "handling:ignored_source", "id_type:hierarchical")]
    public async Task RecordsActivityCreatedOnceWithHandling(HandlerKind handlerKind, string operationName, SD.ActivityIdFormat idFormat, string expectedHandlingTag, string expectedIdTypeTag)
    {
        await using var tracer = TracerHelper.Create(new TracerSettings(), agentWriter: Mock.Of<IAgentWriter>());

        var collector = new MetricsTelemetryCollector(Timeout.InfiniteTimeSpan);

        // Inject the tracer and collector rather than replacing the global instances, so Activities started
        // by tests running in parallel (e.g. via the global ActivityListener) aren't counted here
        IActivityHandler handler = handlerKind == HandlerKind.Ignore
                                       ? new IgnoreActivityHandler(IgnoreActivityHandler.UnsampledSourceNames, sampleActivities: false, tracer, collector)
                                       : new DefaultActivityHandler(tracer, collector);
        var activity = new SD.Activity(operationName);
        activity.SetIdFormat(idFormat);
        activity.Start();

        try
        {
            handler.StartActivity(SourceName, activity);

            collector.AggregateMetrics();
            var metric = collector.GetMetrics().Metrics!.Should().ContainSingle(m => m.Metric == MetricName).Subject;
            metric.Tags.Should().Contain(expectedHandlingTag).And.Contain(expectedIdTypeTag);
            metric.Points.Sum(point => point.Value).Should().Be(1, $"a single {handlerKind} start of '{operationName}' should be counted exactly once");
        }
        finally
        {
            activity.Stop();
            handler.StopActivity(SourceName, activity);
        }
    }
}
