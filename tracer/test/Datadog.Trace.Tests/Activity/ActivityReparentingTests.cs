// <copyright file="ActivityReparentingTests.cs" company="Datadog">
// Unless explicitly stated otherwise all files in this repository are licensed under the Apache 2 License.
// This product includes software developed at Datadog (https://www.datadoghq.com/). Copyright 2017 Datadog, Inc.
// </copyright>

#nullable enable

using System;
using System.Collections.Generic;
using System.Threading.Tasks;
using Datadog.Trace.Activity.Handlers;
using Datadog.Trace.Agent;
using Datadog.Trace.Configuration;
using Datadog.Trace.Sampling;
using Datadog.Trace.TestHelpers;
using Datadog.Trace.TestHelpers.TestTracer;
using FluentAssertions;
using Moq;
using Xunit;
using SD = System.Diagnostics;

namespace Datadog.Trace.Tests.Activity;

[Collection(nameof(TracerInstanceTestCollection))]
[TracerRestorer]
public class ActivityReparentingTests
{
    private const string SourceName = "ActivityReparentingTests";

    // A parent started 5s after the active span is well beyond the 50ms clock-skew tolerance, so it counts as newer
    [Theory]
    [InlineData(-5, true)]
    [InlineData(5, false)]
    public async Task ChildIsReparentedUnderActiveSpan_OnlyWhenItsParentIsOlder(int parentStartOffsetSeconds, bool expectReparented)
    {
        var parentStartOffset = TimeSpan.FromSeconds(parentStartOffsetSeconds);
        await using var tracer = CreateTracer();

        using var activeScope = (Scope)tracer.StartActive("active-span");
        var activeSpan = activeScope.Span;

        var parent = new SD.Activity("parent");
        parent.SetIdFormat(SD.ActivityIdFormat.W3C);
        parent.Start();
        parent.SetStartTime(activeSpan.StartTime.UtcDateTime + parentStartOffset);

        var child = new SD.Activity("child");
        child.SetIdFormat(SD.ActivityIdFormat.W3C);
        child.Start();
        child.Parent.Should().BeSameAs(parent);

        var handler = new DefaultActivityHandler();
        handler.StartActivity(SourceName, child);

        try
        {
            // Reparenting rewrites the Activity onto the active span, so later propagation continues the Datadog trace
            if (expectReparented)
            {
                child.TraceId.ToHexString().Should().Be(activeSpan.Context.RawTraceId);
                child.ParentSpanId.ToHexString().Should().Be(activeSpan.Context.RawSpanId);
            }
            else
            {
                child.TraceId.Should().Be(parent.TraceId);
                child.ParentSpanId.Should().Be(parent.SpanId);
            }
        }
        finally
        {
            child.Stop();
            handler.StopActivity(SourceName, child);

            parent.Stop();
        }
    }

    [Theory]
    [InlineData(1)]
    [InlineData(3)]
    public async Task ExplicitContext_OfALiveActivityInTheActiveScopeChain_ResolvesToItsSpan(int depth)
    {
        await using var tracer = CreateTracer();
        var handler = new DefaultActivityHandler();
        var activities = new ActivityStack(handler);

        try
        {
            var target = activities.Start(SD.ActivityIdFormat.W3C);
            for (var i = 1; i < depth; i++)
            {
                activities.Start(SD.ActivityIdFormat.W3C);
            }

            var child = activities.Start(SD.ActivityIdFormat.W3C, a => a.SetParentId(target.TraceId, target.SpanId));
            child.Parent.Should().BeNull("an explicit parent context means the Activity has no Parent object");

            var targetSpan = GetSpan(target);
            var childSpan = GetSpan(child);
            childSpan.Context.ParentId.Should().Be(targetSpan.SpanId);
            childSpan.Context.TraceContext.Should().BeSameAs(targetSpan.Context.TraceContext, "a local parent keeps the child in the same trace segment");
        }
        finally
        {
            activities.StopAll();
        }
    }

    [Fact]
    public async Task ExplicitContext_FromADifferentTrace_IsTreatedAsRemote()
    {
        await using var tracer = CreateTracer();
        var handler = new DefaultActivityHandler();
        var activities = new ActivityStack(handler);

        try
        {
            var current = activities.Start(SD.ActivityIdFormat.W3C);
            var remoteTraceId = SD.ActivityTraceId.CreateRandom();
            var remoteSpanId = SD.ActivitySpanId.CreateRandom();

            var child = activities.Start(SD.ActivityIdFormat.W3C, a => a.SetParentId(remoteTraceId, remoteSpanId));

            var childSpan = GetSpan(child);
            childSpan.Context.RawTraceId.Should().Be(remoteTraceId.ToHexString());
            childSpan.Context.ParentId.Should().Be(Convert.ToUInt64(remoteSpanId.ToHexString(), 16));
            childSpan.Context.TraceContext.Should().NotBeSameAs(GetSpan(current).Context.TraceContext);
        }
        finally
        {
            activities.StopAll();
        }
    }

    [Fact]
    public async Task ExplicitContext_OfALiveActivityOutsideTheActiveScopeChain_StartsAChunkWithTheTracesState()
    {
        // A configured sampling rate, so the sampling decision adds both the decision maker and the Knuth sampling rate tags
        await using var tracer = CreateTracer(TracerSettings.Create(new() { [ConfigurationKeys.GlobalSamplingRate] = 1.0 }));
        var handler = new DefaultActivityHandler();
        var activities = new ActivityStack(handler);
        SD.Activity? otherFlow = null;

        try
        {
            var current = activities.Start(SD.ActivityIdFormat.W3C);

            // Started in a different async flow, so it's in the same trace but not in our active scope chain
            otherFlow = await Task.Run(
                () =>
                {
                    var activity = new SD.Activity("other-flow");
                    activity.SetIdFormat(SD.ActivityIdFormat.W3C);
                    activity.Start();
                    handler.StartActivity(SourceName, activity);
                    return activity;
                });

            var otherFlowSpan = GetSpan(otherFlow);
            var activeTrace = GetSpan(current).Context.TraceContext;
            otherFlowSpan.Context.TraceContext.Should().BeSameAs(activeTrace, "the other flow inherited the active trace");

            activeTrace.AdditionalW3CTraceState = "foo=bar";
            activeTrace.SamplingPriority.Should().BeNull("the decision should be made when the child chunk is created");

            var child = activities.Start(SD.ActivityIdFormat.W3C, a => a.SetParentId(otherFlow.TraceId, otherFlow.SpanId));

            var childSpan = GetSpan(child);
            var childTrace = childSpan.Context.TraceContext;
            childSpan.Context.ParentId.Should().Be(otherFlowSpan.SpanId);
            childTrace.Should().NotBeSameAs(activeTrace, "only parents in the active scope chain are resolved locally");

            // The new chunk carries the trace's state, so it has the same sampling decision and metadata, and propagates the same tracestate
            activeTrace.SamplingPriority.Should().NotBeNull();
            childTrace.SamplingPriority.Should().Be(activeTrace.SamplingPriority);
            childTrace.Tags.GetTag(Tags.Propagated.DecisionMaker).Should().Be(SamplingMechanism.LocalTraceSamplingRule);
            childTrace.Tags.GetTag(Tags.Propagated.KnuthSamplingRate).Should().Be("1");
            childTrace.Tags.Should().NotBeSameAs(activeTrace.Tags);
            childTrace.AdditionalW3CTraceState.Should().Be("foo=bar");
        }
        finally
        {
            activities.StopAll();
            if (otherFlow is not null)
            {
                otherFlow.Stop();
                handler.StopActivity(SourceName, otherFlow);
            }
        }
    }

    [Fact]
    public async Task Hierarchical_WithAParentObject_UsesTheParentActivitysSpan()
    {
        await using var tracer = CreateTracer();
        var handler = new DefaultActivityHandler();
        var activities = new ActivityStack(handler);

        try
        {
            var parent = activities.Start(SD.ActivityIdFormat.Hierarchical);

            // A manual span in between, so that the active span is not the parent Activity's span
            using var manualScope = tracer.StartActive("manual");

            var child = activities.Start(SD.ActivityIdFormat.Hierarchical);
            child.Parent.Should().BeSameAs(parent);

            GetSpan(child).Context.ParentId.Should().Be(GetSpan(parent).SpanId);
        }
        finally
        {
            activities.StopAll();
        }
    }

    [Fact]
    public async Task Hierarchical_WithAnExplicitParentIdOfTheCurrentActivity_UsesTheActiveSpan()
    {
        await using var tracer = CreateTracer();
        var handler = new DefaultActivityHandler();
        var activities = new ActivityStack(handler);

        try
        {
            var parent = activities.Start(SD.ActivityIdFormat.Hierarchical);

            var child = activities.Start(SD.ActivityIdFormat.Hierarchical, a => a.SetParentId(parent.Id!));
            child.Parent.Should().BeNull();

            GetSpan(child).Context.ParentId.Should().Be(GetSpan(parent).SpanId);
        }
        finally
        {
            activities.StopAll();
        }
    }

    // Documents a known limitation: an explicit hierarchical parent ID is never resolved, so we use the active span
    [Fact]
    public async Task Hierarchical_WithAnExplicitParentIdOfAnAncestor_UsesTheActiveSpan()
    {
        await using var tracer = CreateTracer();
        var handler = new DefaultActivityHandler();
        var activities = new ActivityStack(handler);

        try
        {
            var grandparent = activities.Start(SD.ActivityIdFormat.Hierarchical);
            var parent = activities.Start(SD.ActivityIdFormat.Hierarchical);

            var child = activities.Start(SD.ActivityIdFormat.Hierarchical, a => a.SetParentId(grandparent.Id!));

            GetSpan(child).Context.ParentId.Should().Be(GetSpan(parent).SpanId);
        }
        finally
        {
            activities.StopAll();
        }
    }

    [Fact]
    public async Task StartingTheSameActivityTwice_CreatesASingleSpan()
    {
        await using var tracer = CreateTracer();
        var handler = new DefaultActivityHandler();
        var activities = new ActivityStack(handler);

        try
        {
            var activity = activities.Start(SD.ActivityIdFormat.W3C);
            var firstScope = tracer.ActiveScope;

            handler.StartActivity(SourceName, activity);

            tracer.ActiveScope.Should().BeSameAs(firstScope, "a second start must not create and activate another span");
            activity.TryGetStoredScope(out var stored).Should().BeTrue();
            stored.Should().BeSameAs(firstScope);
        }
        finally
        {
            activities.StopAll();
        }
    }

    [Fact]
    public async Task StoppingAnActivity_ReleasesItsScope()
    {
        await using var tracer = CreateTracer();
        var handler = new DefaultActivityHandler();
        var activities = new ActivityStack(handler);
        var activity = activities.Start(SD.ActivityIdFormat.W3C);

        activities.StopAll();

        activity.TryGetStoredScope(out _).Should().BeFalse("a stopped Activity must not keep its trace alive");
    }

    private static ScopedTracer CreateTracer(TracerSettings? settings = null)
    {
        var tracer = TracerHelper.Create(settings ?? new TracerSettings(), agentWriter: Mock.Of<IAgentWriter>());
        TracerRestorerAttribute.SetTracer(tracer);
        return tracer;
    }

    private static Span GetSpan(SD.Activity activity)
    {
        activity.TryGetStoredScope(out var scope).Should().BeTrue($"the handler should have created a span for {activity.OperationName}");
        return scope!.Span;
    }

    // Starts activities through the handler, and stops them in reverse order
    private sealed class ActivityStack(DefaultActivityHandler handler)
    {
        private readonly Stack<SD.Activity> _activities = new();

        public SD.Activity Start(SD.ActivityIdFormat format, Action<SD.Activity>? configure = null)
        {
            var activity = new SD.Activity($"activity-{_activities.Count}");
            activity.SetIdFormat(format);
            configure?.Invoke(activity);
            activity.Start();
            handler.StartActivity(SourceName, activity);
            _activities.Push(activity);
            return activity;
        }

        public void StopAll()
        {
            while (_activities.Count > 0)
            {
                var activity = _activities.Pop();
                activity.Stop();
                handler.StopActivity(SourceName, activity);
            }
        }
    }
}
