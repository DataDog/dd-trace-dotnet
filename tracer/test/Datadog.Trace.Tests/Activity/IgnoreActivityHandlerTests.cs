// <copyright file="IgnoreActivityHandlerTests.cs" company="Datadog">
// Unless explicitly stated otherwise all files in this repository are licensed under the Apache 2 License.
// This product includes software developed at Datadog (https://www.datadoghq.com/). Copyright 2017 Datadog, Inc.
// </copyright>

using System;
using System.Threading.Tasks;
using Datadog.Trace.Activity.DuckTypes;
using Datadog.Trace.Activity.Handlers;
using Datadog.Trace.Agent;
using Datadog.Trace.Configuration;
using Datadog.Trace.DuckTyping;
using Datadog.Trace.TestHelpers.TestTracer;
using FluentAssertions;
using Moq;
using Xunit;
using SD = System.Diagnostics;

namespace Datadog.Trace.Tests.Activity;

public class IgnoreActivityHandlerTests
{
    // The tolerance is 50ms, see ActivityHandlerCommon.ParentReorderingClockSkewTolerance
    private const int WithinClockSkewToleranceMs = 5;
    private const int BeyondClockSkewToleranceMs = 1_000;

    [Theory]
    [InlineData(null, true)]
    [InlineData(-BeyondClockSkewToleranceMs, true)]
    [InlineData(0, true)]
    [InlineData(WithinClockSkewToleranceMs, true)]
    [InlineData(BeyondClockSkewToleranceMs, false)]
    public async Task IgnoreActivity_UsesTheSameReparentingRuleAsHandledActivities(int? parentStartOffsetMs, bool expectReparented)
    {
        await using var tracer = TracerHelper.Create(new TracerSettings(), agentWriter: Mock.Of<IAgentWriter>());
        var spanStart = DateTimeOffset.UtcNow;
        var span = tracer.StartSpan("active span", startTime: spanStart);

        // W3C IDs are only the default on .NET 5+, and reparenting only applies to W3C activities
        var parent = parentStartOffsetMs is { } offset
                         ? new SD.Activity("parent").SetIdFormat(SD.ActivityIdFormat.W3C).SetStartTime(spanStart.UtcDateTime.AddMilliseconds(offset)).Start()
                         : null;
        var activity = new SD.Activity("ignored").SetIdFormat(SD.ActivityIdFormat.W3C).Start();

        try
        {
            // IActivity is the base duck type, which works with every supported DiagnosticSource version
            IgnoreActivityHandler.IgnoreActivity(activity.DuckCast<IActivity>(), span);

            var description = $"the parent started {parentStartOffsetMs?.ToString() ?? "(no parent)"}ms relative to the active span";
            if (expectReparented)
            {
                activity.TraceId.ToString().Should().Be(span.Context.RawTraceId, description);
                activity.ParentSpanId.ToString().Should().Be(span.Context.RawSpanId, description);
            }
            else
            {
                activity.TraceId.Should().Be(parent!.TraceId, description);
                activity.ParentSpanId.Should().Be(parent.SpanId, description);
            }
        }
        finally
        {
            activity.Stop();
            parent?.Stop();
        }
    }
}
