// <copyright file="AzureMessagingCommonTests.cs" company="Datadog">
// Unless explicitly stated otherwise all files in this repository are licensed under the Apache 2 License.
// This product includes software developed at Datadog (https://www.datadoghq.com/). Copyright 2017 Datadog, Inc.
// </copyright>

#nullable enable

using System.Collections.Generic;
using System.Threading.Tasks;
using Datadog.Trace.Agent;
using Datadog.Trace.ClrProfiler.AutoInstrumentation.Azure.Shared;
using Datadog.Trace.Configuration;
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
        var tags = new AzureEventGridV1Tags(SpanKinds.Consumer);

        using var scope = AzureMessagingCommon.StartReceiveScope(
            tracer, "azure_eventgrid.receive", [link], tags, "test-service", serviceNameSource: null, parent: SpanContext.None);

        var context = scope.Span.Context;
        context.TraceId128.Should().NotBe(link.Context.TraceId128);
        priorityAtActivation.Should().Be(producerPriority);
        context.TraceContext.SamplingPriority.Should().Be(producerPriority);
        context.TraceContext.Tags.GetTag(Tags.Propagated.DecisionMaker).Should().Be(expectedDecisionMaker);
        context.TraceContext.Tags.GetTag(Tags.Propagated.KnuthSamplingRate).Should().BeNull();
        tags.SamplingPrioritySource.Should().Be(producerPriority.HasValue ? "span_link" : null);
    }

    [Fact]
    public async Task StartReceiveScope_InheritsAutoRejectFromBareW3CTraceparent()
    {
        var sampler = new Mock<ITraceSampler>();
        sampler.Setup(s => s.MakeSamplingDecision(It.IsAny<Span>())).Returns(SamplingDecision.Default);
        await using var tracer = TracerHelper.Create(agentWriter: Mock.Of<IAgentWriter>(), sampler: sampler.Object);

        var properties = new Dictionary<string, object>
        {
            ["traceparent"] = $"00-{1:x32}-{1:x16}-00",
        };
        var propagationContext = tracer.TracerManager.SpanContextPropagator.Extract(properties, default(AzureMessagingCommon.DictionaryContextPropagation));
        propagationContext.SpanContext.Should().NotBeNull();

        using var scope = AzureMessagingCommon.StartReceiveScope(
            tracer, "azure_eventgrid.receive", [new SpanLink(propagationContext.SpanContext!)], new TagsList(), "test-service", serviceNameSource: null, parent: SpanContext.None);

        scope.Span.Context.TraceContext.GetOrMakeSamplingDecision().Should().Be(SamplingPriorityValues.AutoReject);
        scope.Span.GetTag(Tags.SamplingPrioritySource).Should().Be("span_link");
        sampler.Verify(s => s.MakeSamplingDecision(It.IsAny<Span>()), Times.Never);
    }

    [Fact]
    public async Task StartReceiveScope_WithSamplingInheritanceDisabled_SamplesLocallyAndKeepsLink()
    {
        var settings = TracerSettings.Create(new()
        {
            { ConfigurationKeys.AzureMessagingSamplingInheritanceEnabled, "false" },
            { ConfigurationKeys.GlobalSamplingRate, 0.0 },
        });
        await using var tracer = TracerHelper.CreateWithFakeAgent(settings);
        var link = CreateLink(traceId: 1, spanId: 1, SamplingPriorityValues.AutoKeep);

        using var scope = AzureMessagingCommon.StartReceiveScope(
            tracer, "azure_eventgrid.receive", [link], new TagsList(), "test-service", serviceNameSource: null, parent: SpanContext.None);

        scope.Span.Context.TraceContext.GetOrMakeSamplingDecision().Should().Be(SamplingPriorityValues.UserReject);
        scope.Span.SpanLinks.Should().ContainSingle().Which.Should().BeSameAs(link);
        scope.Span.GetTag(Tags.SamplingPrioritySource).Should().BeNull();
    }

    [Theory]
    [InlineData(1, SamplingPriorityValues.AutoKeep)]
    [InlineData(2, SamplingPriorityValues.AutoReject)]
    public async Task StartReceiveScope_BatchInheritsHighestPriority(int firstTraceId, int firstPriority)
    {
        await using var tracer = TracerHelper.CreateWithFakeAgent();
        var firstLink = CreateLink(traceId: firstTraceId, spanId: 1, firstPriority);
        var secondLink = CreateLink(traceId: 1, spanId: 2, SamplingPriorityValues.AutoKeep);
        var tags = new AzureEventHubsV1Tags(SpanKinds.Consumer);

        using var scope = AzureMessagingCommon.StartReceiveScope(
            tracer, "azure_eventhubs.receive", [firstLink, secondLink], tags, "test-service", serviceNameSource: null);

        var traceContext = scope.Span.Context.TraceContext;
        traceContext.SamplingPriority.Should().Be(SamplingPriorityValues.AutoKeep);
        traceContext.Tags.GetTag(Tags.Propagated.DecisionMaker).Should().Be(SamplingMechanism.AgentRate);
        traceContext.Tags.GetTag(Tags.Propagated.KnuthSamplingRate).Should().BeNull();
        tags.SamplingPrioritySource.Should().Be("span_link");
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
        scope.Span.GetTag(Tags.SamplingPrioritySource).Should().BeNull();
    }

    private static SpanLink CreateLink(int traceId, ulong spanId, int? samplingPriority)
    {
        var tags = new TraceTagCollection();
        tags.SetTag(Tags.Propagated.DecisionMaker, SamplingMechanism.AgentRate);
        tags.SetTag(Tags.Propagated.KnuthSamplingRate, "0.5");
        return new SpanLink(new SpanContext((TraceId)traceId, spanId, samplingPriority, serviceName: null, origin: null, isRemote: true) { PropagatedTags = tags });
    }
}
