// <copyright file="TraceSpanTests.cs" company="Datadog">
// Unless explicitly stated otherwise all files in this repository are licensed under the Apache 2 License.
// This product includes software developed at Datadog (https://www.datadoghq.com/). Copyright 2017 Datadog, Inc.
// </copyright>

using System;
using System.Linq;
using System.Threading.Tasks;
using Datadog.Trace.Agent;
using Datadog.Trace.Configuration;
using Datadog.Trace.TestHelpers.TestTracer;
using FluentAssertions;
using Moq;
using Xunit;

namespace Datadog.Trace.Tests;

public class TraceSpanTests
{
    [Fact]
    public async Task AdaptingNativeSpanPreservesRootIdentityAndDirectCompletion()
    {
        var writer = new Mock<IAgentWriter>();
        await using var tracer = TracerHelper.Create(new TracerSettings(), writer.Object);
        var context = tracer.CreateSpanContext();
        var native = new Span(context, DateTimeOffset.UtcNow) { OperationName = "native" };
        TraceSpan adapted = native;
        context.TraceContext.AddSpan(adapted);

        ((TraceSpan)native).Should().BeSameAs(adapted);
        native.IsRootSpan.Should().BeTrue();
        adapted.IsRootSpan.Should().BeTrue();
        adapted.Context.TraceContext.RootSpan.Should().BeSameAs(adapted);
        adapted.SetTag("tag", "shared");
        native.GetTag("tag").Should().Be("shared");
        native.ResourceName = "native-resource";
        adapted.ResourceName.Should().Be("native-resource");

        native.Finish();
        adapted.Finish();

        adapted.IsFinished.Should().BeTrue();
        writer.Verify(w => w.WriteTrace(in It.Ref<SpanCollection>.IsAny), Times.Once);
        var trace = (SpanCollection)writer.Invocations.Single(i => i.Method.Name == nameof(IAgentWriter.WriteTrace)).Arguments[0];
        trace.FirstSpan.Should().BeSameAs(adapted);
    }

    [Fact]
    public void OriginalSpanStillSupportsPublicMetricExtension()
    {
        var native = new Span(new SpanContext(1, 2), DateTimeOffset.UtcNow);
        ISpan span = native;

        span.SetTag("metric", 1.5);

        native.GetMetric("metric").Should().Be(1.5);
        native.GetTag("metric").Should().BeNull();
    }
}
