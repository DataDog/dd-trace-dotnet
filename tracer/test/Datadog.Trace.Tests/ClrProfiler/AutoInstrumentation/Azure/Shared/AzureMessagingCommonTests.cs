// <copyright file="AzureMessagingCommonTests.cs" company="Datadog">
// Unless explicitly stated otherwise all files in this repository are licensed under the Apache 2 License.
// This product includes software developed at Datadog (https://www.datadoghq.com/). Copyright 2017 Datadog, Inc.
// </copyright>

#nullable enable

using System.Threading.Tasks;
using Datadog.Trace.Agent;
using Datadog.Trace.ClrProfiler.AutoInstrumentation.Azure.Shared;
using Datadog.Trace.OtelThreadContext;
using Datadog.Trace.Sampling;
using Datadog.Trace.Tagging;
using Datadog.Trace.TestHelpers.TestTracer;
using FluentAssertions;
using Moq;
using Xunit;

namespace Datadog.Trace.Tests.ClrProfiler.AutoInstrumentation.Azure.Shared;

public class AzureMessagingCommonTests
{
    [Theory]
    [InlineData(SamplingPriorityValues.AutoKeep, SamplingMechanism.AgentRate)]
    [InlineData(SamplingPriorityValues.AutoReject, null)]
    [InlineData(null, null)]
    public async Task StartReceiveScope_UsesLinkedDecisionBeforeActivation(int? producerPriority, string? expectedDecisionMaker)
    {
        int? priorityAtActivation = null;
        var publisher = new Mock<IOtelThreadContextPublisher>();
        publisher.SetupGet(p => p.IsEnabled).Returns(true);
        publisher.Setup(p => p.Set(It.IsAny<Span>())).Callback<Span>(span => priorityAtActivation = span.Context.TraceContext.SamplingPriority);
        var scopeManager = new AsyncLocalScopeManager(publisher.Object);
        await using var tracer = TracerHelper.Create(agentWriter: Mock.Of<IAgentWriter>(), scopeManager: scopeManager);
        var link = CreateLink(traceId: 1, spanId: 1, producerPriority);

        using var scope = AzureMessagingCommon.StartReceiveScope(
            tracer, "azure_eventgrid.receive", [link], new TagsList(), "test-service", serviceNameSource: null, parent: SpanContext.None);

        var context = scope.Span.Context;
        context.TraceId128.Should().NotBe(link.Context.TraceId128);
        priorityAtActivation.Should().Be(producerPriority);
        context.TraceContext.SamplingPriority.Should().Be(producerPriority);
        context.TraceContext.Tags.GetTag(Tags.Propagated.DecisionMaker).Should().Be(expectedDecisionMaker);
        context.TraceContext.Tags.GetTag(Tags.Propagated.KnuthSamplingRate).Should().BeNull();
    }

    [Theory]
    [InlineData(1, SamplingPriorityValues.AutoKeep)]
    [InlineData(2, SamplingPriorityValues.AutoReject)]
    public async Task StartReceiveScope_BatchInheritsHighestPriority(int firstTraceId, int firstPriority)
    {
        await using var tracer = TracerHelper.CreateWithFakeAgent();
        var firstLink = CreateLink(traceId: firstTraceId, spanId: 1, firstPriority);
        var secondLink = CreateLink(traceId: 1, spanId: 2, SamplingPriorityValues.AutoKeep);

        using var scope = AzureMessagingCommon.StartReceiveScope(
            tracer, "azure_eventhubs.receive", [firstLink, secondLink], new TagsList(), "test-service", serviceNameSource: null);

        var traceContext = scope.Span.Context.TraceContext;
        traceContext.SamplingPriority.Should().Be(SamplingPriorityValues.AutoKeep);
        traceContext.Tags.GetTag(Tags.Propagated.DecisionMaker).Should().Be(SamplingMechanism.AgentRate);
        traceContext.Tags.GetTag(Tags.Propagated.KnuthSamplingRate).Should().BeNull();
    }

    [Fact]
    public async Task StartReceiveScope_WithUndecidedRemoteParent_ContinuesParentTrace()
    {
        await using var tracer = TracerHelper.CreateWithFakeAgent();
        var parent = new SpanContext((TraceId)1, spanId: 1, samplingPriority: null, serviceName: null, origin: null, isRemote: true);
        var link = CreateLink(traceId: 2, spanId: 2, SamplingPriorityValues.UserKeep);

        using var scope = AzureMessagingCommon.StartReceiveScope(
            tracer, "azure_servicebus.receive", [link], new TagsList(), "test-service", serviceNameSource: null, parent: parent);

        scope.Span.Context.TraceId128.Should().Be(parent.TraceId128);
        scope.Span.Context.TraceContext.SamplingPriority.Should().BeNull();
    }

    private static SpanLink CreateLink(int traceId, ulong spanId, int? samplingPriority)
    {
        var tags = new TraceTagCollection();
        tags.SetTag(Tags.Propagated.DecisionMaker, SamplingMechanism.AgentRate);
        tags.SetTag(Tags.Propagated.KnuthSamplingRate, "0.5");
        return new SpanLink(new SpanContext((TraceId)traceId, spanId, samplingPriority, serviceName: null, origin: null, isRemote: true) { PropagatedTags = tags });
    }
}
