// <copyright file="DataStreamsManagerTests.cs" company="Datadog">
// Unless explicitly stated otherwise all files in this repository are licensed under the Apache 2 License.
// This product includes software developed at Datadog (https://www.datadoghq.com/). Copyright 2017 Datadog, Inc.
// </copyright>

using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Runtime.CompilerServices;
using System.Threading;
using System.Threading.Tasks;
using Datadog.Trace.Agent.DiscoveryService;
using Datadog.Trace.ClrProfiler.AutoInstrumentation.AWS.EventBridge;
using Datadog.Trace.ClrProfiler.AutoInstrumentation.AWS.Kinesis;
using Datadog.Trace.ClrProfiler.AutoInstrumentation.AWS.Shared;
using Datadog.Trace.ClrProfiler.AutoInstrumentation.AWS.SNS;
using Datadog.Trace.ClrProfiler.AutoInstrumentation.AWS.SQS;
using Datadog.Trace.ClrProfiler.AutoInstrumentation.Azure.ServiceBus;
using Datadog.Trace.ClrProfiler.AutoInstrumentation.IbmMq;
using Datadog.Trace.ClrProfiler.AutoInstrumentation.Kafka;
using Datadog.Trace.ClrProfiler.AutoInstrumentation.ManualInstrumentation;
using Datadog.Trace.ClrProfiler.AutoInstrumentation.RabbitMQ;
using Datadog.Trace.Configuration;
using Datadog.Trace.Configuration.ConfigurationSources;
using Datadog.Trace.Configuration.Telemetry;
using Datadog.Trace.DataStreamsMonitoring;
using Datadog.Trace.DataStreamsMonitoring.Aggregation;
using Datadog.Trace.DataStreamsMonitoring.Hashes;
using Datadog.Trace.DataStreamsMonitoring.TransactionTracking;
using Datadog.Trace.ExtensionMethods;
using Datadog.Trace.PlatformHelpers;
using Datadog.Trace.TestHelpers.FluentAssertionsExtensions;
using Datadog.Trace.Tests.Agent;
using FluentAssertions;
using Moq;
using Xunit;

namespace Datadog.Trace.Tests.DataStreamsMonitoring;

public class DataStreamsManagerTests
{
    [Fact]
    public void WhenDisabled_DoesNotInjectContext()
    {
        var dsm = GetDataStreamManager(false, out _);

        var headers = new TestHeadersCollection();
        var context = new PathwayContext(new PathwayHash(123), 1234, 5678);

        dsm.InjectPathwayContext(context, headers);

        headers.Values.Should().BeEmpty();
    }

    [Fact]
    public void WhenEnabled_InjectsContext()
    {
        var dsm = GetDataStreamManager(true, out _);

        var headers = new TestHeadersCollection();
        var context = new PathwayContext(new PathwayHash(123), 1234, 5678);

        dsm.InjectPathwayContext(context, headers);

        headers.Values.Should().NotBeEmpty();
    }

    [Fact]
    public void WhenDisabled_DoesNotExtractContext()
    {
        var enabledDsm = GetDataStreamManager(true, out _);
        var disabledDsm = GetDataStreamManager(false, out _);

        var headers = new TestHeadersCollection();
        var context = new PathwayContext(new PathwayHash(123), 1234, 5678);

        enabledDsm.InjectPathwayContext(context, headers);
        headers.Values.Should().NotBeEmpty();

        disabledDsm.ExtractPathwayContext(headers).Should().BeNull();
    }

    [Fact]
    public void WhenEnabled_ExtractsContext()
    {
        var dsm = GetDataStreamManager(true, out _);

        var headers = new TestHeadersCollection();
        var context = new PathwayContext(new PathwayHash(123), 1_234_000_000, 5_678_000_000);

        dsm.InjectPathwayContext(context, headers);
        headers.Values.Should().NotBeEmpty();

        var extracted = dsm.ExtractPathwayContext(headers);
        extracted.Should().NotBeNull();
        extracted.Value.Hash.Value.Should().Be(context.Hash.Value);
        extracted.Value.PathwayStart.Should().Be(context.PathwayStart);
        extracted.Value.EdgeStart.Should().Be(context.EdgeStart);
    }

    [Fact]
    public void WhenEnabled_AndNoContext_ReturnsNewContext()
    {
        var dsm = GetDataStreamManager(true, out _);

        var context = dsm.SetCheckpoint(parentPathway: null, CheckpointKind.Consume, new EdgeTags(["some-tags"]), 100, 100);
        context.Should().NotBeNull();
    }

    [Fact]
    public void WhenEnabled_TimeInQueueIsUsedForPipelineStart()
    {
        long latencyMs = 100;
        var latencyNs = latencyMs * 1_000_000;

        var dsm = GetDataStreamManager(true, out var writer);
        var context = dsm.SetCheckpoint(parentPathway: null, CheckpointKind.Consume, new EdgeTags(["some-tags"]), 100, latencyMs);

        context.Should().NotBeNull();
        context?.EdgeStart.Should().Be(context.Value.PathwayStart);
        (DateTimeOffset.UtcNow.ToUnixTimeNanoseconds() - context?.EdgeStart).Should().BeGreaterOrEqualTo(latencyNs);

        writer.Points.Should().ContainSingle();
        writer.Points.TryPeek(out var point).Should().BeTrue();

        point.EdgeLatencyNs.Should().Be(latencyNs);
        point.PathwayLatencyNs.Should().Be(latencyNs);
    }

    [Fact]
    public void WhenEnabled_TracksBacklog()
    {
        const string tags = "tag:value";
        const long value = 100;

        var dsm = GetDataStreamManager(true, out var writer);
        dsm.TrackBacklog(tags, value);

        var point = writer.BacklogPoints.Should().ContainSingle().Subject;
        point.Value.Should().Be(value);
        point.Tags.Should().Be(tags);
    }

    [Fact]
    public void WhenEnabled_TracksTransactions()
    {
        var dsm = GetDataStreamManager(true, out var writer);
        dsm.TrackTransaction("transaction-id", "checkpoint");

        writer.DataStreamsTransactions.Size().Should().BeGreaterThan(0);
    }

    [Fact]
    public async Task WhenEnabled_TimeInQueueIsNotUsedForSecondCheckpoint()
    {
        long latencyMs = 100;
        var latencyNs = latencyMs * 1_000_000;

        var dsm = GetDataStreamManager(true, out var writer);
        var parent = dsm.SetCheckpoint(parentPathway: null, CheckpointKind.Consume, new EdgeTags(["some-tags"]), 100, latencyMs);
        await Task.Delay(1);
        dsm.SetCheckpoint(parentPathway: parent, CheckpointKind.Consume, new EdgeTags(["some-tags"]), 100, latencyMs);

        writer.Points.Should().HaveCount(2);
        writer.Points.TryDequeue(out var _).Should().BeTrue();
        writer.Points.TryDequeue(out var point).Should().BeTrue();

        point.EdgeLatencyNs.Should().BeGreaterThan(latencyNs);
        point.PathwayLatencyNs.Should().BeGreaterThan(latencyNs);
    }

    [Fact]
    public void WhenEnabled_PayloadSizeIsUsed()
    {
        var dsm = GetDataStreamManager(true, out var writer);
        dsm.SetCheckpoint(parentPathway: null, CheckpointKind.Consume, new EdgeTags(["some-tags"]), 100, 0);

        writer.Points.Should().ContainSingle();
        writer.Points.TryPeek(out var point).Should().BeTrue();
        point.PayloadSizeBytes.Should().Be(100);
    }

    [Fact]
    public void WhenEnabled_AndNoContext_HashShouldUseParentHashOfZero()
    {
        var env = "foo";
        var service = "bar";
        var edgeTags = new[] { "some-tags" };
        var dsm = GetDataStreamManager(true, out _);

        var context = dsm.SetCheckpoint(parentPathway: null, CheckpointKind.Consume, new EdgeTags(edgeTags), 100, 100);
        context.Should().NotBeNull();

        var baseHash = HashHelper.CalculateNodeHashBase(service, env, primaryTag: null, processTags: null, containerTagsHash: null);
        var nodeHash = HashHelper.CalculateNodeHash(baseHash, edgeTags);
        var hash = HashHelper.CalculatePathwayHash(nodeHash, parentHash: new PathwayHash(0));

        context.Value.Hash.Value.Should().Be(hash.Value);
    }

    [Fact]
    public void WhenEnabled_AndHashContext_HashShouldUseParentHash()
    {
        var env = "foo";
        var service = "bar";
        var edgeTags = new[] { "some-tags" };
        var dsm = GetDataStreamManager(true, out _);
        var parent = new PathwayContext(new PathwayHash(123), 12340000, 56780000);

        var context = dsm.SetCheckpoint(parent, CheckpointKind.Consume, new EdgeTags(edgeTags), 100, 100);
        context.Should().NotBeNull();

        var baseHash = HashHelper.CalculateNodeHashBase(service, env, primaryTag: null, processTags: null, containerTagsHash: null);
        var nodeHash = HashHelper.CalculateNodeHash(baseHash, edgeTags);
        var hash = HashHelper.CalculatePathwayHash(nodeHash, parentHash: parent.Hash);

        context.Value.Hash.Value.Should().Be(hash.Value);
    }

    [Fact]
    public void ProcessTagsUsedInBaseHash()
    {
        var env = "foo";
        var service = "bar";

        var hashWithout = HashHelper.CalculateNodeHashBase(service, env, primaryTag: null, processTags: null, containerTagsHash: null);
        var hashWith = HashHelper.CalculateNodeHashBase(service, env, primaryTag: null, "hello:world", containerTagsHash: null);

        hashWith.Value.Should().NotBe(hashWithout.Value);
    }

    [Fact]
    public void ContainerTagsHashUsedInBaseHash()
    {
        var env = "foo";
        var service = "bar";

        var hashWithout = HashHelper.CalculateNodeHashBase(service, env, primaryTag: null, processTags: "hello:world", containerTagsHash: null);
        var hashWith = HashHelper.CalculateNodeHashBase(service, env, primaryTag: null, processTags: "hello:world", "12345ABCDE");

        hashWith.Value.Should().NotBe(hashWithout.Value);
    }

    [Fact]
    public void ContainerTagsHashNotUsedWithoutProcessTags()
    {
        var env = "foo";
        var service = "bar";

        var hashWithout = HashHelper.CalculateNodeHashBase(service, env, primaryTag: null, processTags: null, containerTagsHash: null);
        var hashWith = HashHelper.CalculateNodeHashBase(service, env, primaryTag: null, processTags: null, "12345ABCDE");

        hashWith.Value.Should().Be(hashWithout.Value);
    }

    [Fact]
    public void WhenDisabled_SetCheckpoint_ReturnsNull()
    {
        var dsm = GetDataStreamManager(false, out _);
        var parent = new PathwayContext(new PathwayHash(123), 12340000, 56780000);

        var context = dsm.SetCheckpoint(parent, CheckpointKind.Consume, new EdgeTags(["some-tags"]), 100, 100);
        context.Should().BeNull();
    }

    [Fact]
    public void WhenEnabled_SetCheckpoint_SetsSpanTags()
    {
        var dsm = GetDataStreamManager(true, out _);
        var span = new Span(new SpanContext(traceId: 123, spanId: 456), DateTimeOffset.UtcNow);

        span.SetDataStreamsCheckpoint(dsm, CheckpointKind.Produce, new EdgeTags(["direction:out"]), 100, 0);
        span.Tags.GetTag("pathway.hash").Should().NotBeNull();
    }

    [Fact]
    public void WhenEnabled_TrackTransaction_AddsTransactionAndTagsSpan()
    {
        var dsm = GetDataStreamManager(true, out var writer);
        var span = new Span(new SpanContext(traceId: 123, spanId: 456), DateTimeOffset.UtcNow);

        span.TrackTransaction(dsm, "tx-abc", "some-checkpoint");

        writer.DataStreamsTransactions.GetDataAndReset().Should().NotBeEmpty();
        span.Tags.GetTag("dsm.transaction.id").Should().Be("tx-abc");
    }

    [Fact]
    public void WhenDisabled_TrackTransaction_DoesNothing()
    {
        var dsm = GetDataStreamManager(false, out var writer);
        var span = new Span(new SpanContext(traceId: 123, spanId: 456), DateTimeOffset.UtcNow);

        span.TrackTransaction(dsm, "tx-abc", "some-checkpoint");

        span.Tags.GetTag("dsm.transaction.id").Should().BeNull();
        // writer is null when DSM is disabled, so nothing could have been enqueued
        writer.Should().BeNull();
    }

    [Fact]
    public void WhenInDefaultState_TrackTransaction_DoesNotSetTag()
    {
        // DSM is "in default state" when DD_DATA_STREAMS_MONITORING_ENABLED is absent from config.
        // IsTransactionTrackingEnabled = !IsInDefaultState && IsEnabled, so even with a live writer
        // the tag must not be set and nothing should be enqueued.
        var writer = new DataStreamsWriterMock();
        var settings = TracerSettings.Create(new()
        {
            { ConfigurationKeys.Environment, "foo" },
            { ConfigurationKeys.ServiceName, "bar" },
            // DD_DATA_STREAMS_MONITORING_ENABLED intentionally absent → IsInDefaultState = true
        });
        var dsm = new DataStreamsManager(settings, writer, Mock.Of<IDiscoveryService>());
        dsm.IsInDefaultState.Should().BeTrue("precondition: DSM must be in default state");

        var span = new Span(new SpanContext(traceId: 123, spanId: 456), DateTimeOffset.UtcNow);

        span.TrackTransaction(dsm, "tx-abc", "some-checkpoint");

        span.Tags.GetTag("dsm.transaction.id").Should().BeNull();
        writer.DataStreamsTransactions.Size().Should().Be(0);
    }

    [Fact]
    public void WhenManagerIsNull_TrackTransaction_DoesNothing()
    {
        var span = new Span(new SpanContext(traceId: 123, spanId: 456), DateTimeOffset.UtcNow);

        var act = () => span.TrackTransaction(null, "tx-abc", "some-checkpoint");
        act.Should().NotThrow();
    }

    [Fact]
    public async Task WhenEnabled_OneConsumeTwoProduceUsesTwiceConsumePathway()
    {
        var dsm = GetDataStreamManager(enabled: true, out var writer);

        dsm.SetCheckpoint(parentPathway: null, CheckpointKind.Consume, new EdgeTags(["in"]), payloadSizeBytes: 100, timeInQueueMs: 100);

        dsm.SetCheckpoint(parentPathway: null, CheckpointKind.Produce, new EdgeTags(["out"]), payloadSizeBytes: 100, timeInQueueMs: 100);
        dsm.SetCheckpoint(parentPathway: null, CheckpointKind.Produce, new EdgeTags(["out"]), payloadSizeBytes: 100, timeInQueueMs: 100);

        await dsm.DisposeAsync();

        writer.Points.Should().HaveCount(expected: 3);
        var points = writer.Points.ToArray();
        // checking that points are in the expected order
        points[0].EdgeTags.Should().Contain("in");
        points[1].EdgeTags.Should().Contain("out");
        points[2].EdgeTags.Should().Contain("out");
        // both produces should be considered as children of the consume
        points[1].ParentHash.Should().BeEquivalentTo(points[0].Hash);
        points[2].ParentHash.Should().BeEquivalentTo(points[0].Hash);
        // as a result, they should have the same hash (because their tags are the same too)
        points[1].Hash.Should().BeEquivalentTo(points[2].Hash);
        // just checking that the produce had a different hash
        points[0].Hash.Should().NotBeSameAs(points[1].Hash);
    }

    [Fact]
    public async Task WhenEnabled_ConsumeSetInAsyncContinuationIsNotParentOfNextProduce()
    {
        var dsm = GetDataStreamManager(enabled: true, out var writer);

        await ConsumeInAsyncContinuation(dsm, new EdgeTags(["in"]));
        dsm.SetCheckpoint(parentPathway: null, CheckpointKind.Produce, new EdgeTags(["out"]), payloadSizeBytes: 100, timeInQueueMs: 0);

        await dsm.DisposeAsync();

        var points = writer.Points.ToArray();
        points.Should().HaveCount(2);
        points[1].ParentHash.Value.Should().Be(0);
    }

    [Fact]
    public async Task WhenEnabled_ResumedConsumePathwayIsParentOfNextProduce()
    {
        var dsm = GetDataStreamManager(enabled: true, out var writer);

        var consumed = await ConsumeInAsyncContinuation(dsm, new EdgeTags(["in"]));
        dsm.ResumeConsumePathway(consumed!.Value);
        dsm.SetCheckpoint(parentPathway: null, CheckpointKind.Produce, new EdgeTags(["out"]), payloadSizeBytes: 100, timeInQueueMs: 0);

        await dsm.DisposeAsync();

        var points = writer.Points.ToArray();
        points.Should().HaveCount(2);
        points[1].ParentHash.Should().Be(points[0].Hash);
    }

    [Fact]
    public async Task WhenEnabled_SqsMessageBodyReadMakesItsConsumeTheParentOfTheNextProduce()
    {
        var dsm = GetDataStreamManager(enabled: true, out var writer);
        var fromQueueA = new object();
        var fromQueueB = new object();

        var consumedA = await ConsumeInAsyncContinuation(dsm, new EdgeTags(["direction:in", "topic:a", "type:sqs"]));
        var consumedB = await ConsumeInAsyncContinuation(dsm, new EdgeTags(["direction:in", "topic:b", "type:sqs"]));
        SqsMessagePathways.Remember(fromQueueA, consumedA!.Value);
        SqsMessagePathways.Remember(fromQueueB, consumedB!.Value);

        SqsMessagePathways.Resume(fromQueueB, dsm);
        dsm.SetCheckpoint(parentPathway: null, CheckpointKind.Produce, new EdgeTags(["direction:out", "topic:c", "type:sqs"]), payloadSizeBytes: 100, timeInQueueMs: 0);
        SqsMessagePathways.Resume(fromQueueA, dsm);
        dsm.SetCheckpoint(parentPathway: null, CheckpointKind.Produce, new EdgeTags(["direction:out", "topic:c", "type:sqs"]), payloadSizeBytes: 100, timeInQueueMs: 0);

        await dsm.DisposeAsync();

        var points = writer.Points.ToArray();
        points.Should().HaveCount(4);
        points[2].ParentHash.Should().Be(points[1].Hash);
        points[3].ParentHash.Should().Be(points[0].Hash);
    }

    [Fact]
    public async Task WhenEnabled_SqsMessageWithoutConsumeLeavesTheParentUnchanged()
    {
        var dsm = GetDataStreamManager(enabled: true, out var writer);

        SqsMessagePathways.Resume(new object(), dsm);
        dsm.SetCheckpoint(parentPathway: null, CheckpointKind.Produce, new EdgeTags(["out"]), payloadSizeBytes: 100, timeInQueueMs: 0);

        await dsm.DisposeAsync();

        writer.Points.Should().ContainSingle().Which.ParentHash.Value.Should().Be(0);
    }

    [Fact]
    public async Task WhenDisabled_SqsMessageResumeDoesNothing()
    {
        var enabled = GetDataStreamManager(enabled: true, out _);
        var message = new object();
        SqsMessagePathways.Remember(message, enabled.SetCheckpoint(parentPathway: null, CheckpointKind.Consume, new EdgeTags(["in"]), payloadSizeBytes: 100, timeInQueueMs: 0)!.Value);
        await enabled.DisposeAsync();

        var disabled = GetDataStreamManager(enabled: false, out _);
        var act = () => SqsMessagePathways.Resume(message, disabled);

        act.Should().NotThrow();
    }

    [Fact]
    public async Task WhenEnabled_OutgoingMessageKeepsTheConsumeOfTheFlowThatSetItsBody()
    {
        var dsm = GetDataStreamManager(enabled: true, out var writer);
        var fromQueueA = new object();
        var fromQueueB = new object();
        var forwardOfA = new object();
        var forwardOfB = new object();

        var consumedA = await ConsumeInAsyncContinuation(dsm, new EdgeTags(["direction:in", "topic:a", "type:sqs"]));
        var consumedB = await ConsumeInAsyncContinuation(dsm, new EdgeTags(["direction:in", "topic:b", "type:sqs"]));
        SqsMessagePathways.Remember(fromQueueA, consumedA!.Value);
        SqsMessagePathways.Remember(fromQueueB, consumedB!.Value);

        SqsMessagePathways.Resume(fromQueueA, dsm);
        OutgoingMessageParents.Capture(forwardOfA, dsm);
        SqsMessagePathways.Resume(fromQueueB, dsm);
        OutgoingMessageParents.Capture(forwardOfB, dsm);

        SqsMessagePathways.Resume(fromQueueA, dsm);
        ProduceFor(dsm, forwardOfB);
        ProduceFor(dsm, forwardOfA);

        await dsm.DisposeAsync();

        var points = writer.Points.ToArray();
        points.Should().HaveCount(4);
        points[2].ParentHash.Should().Be(points[1].Hash);
        points[3].ParentHash.Should().Be(points[0].Hash);
    }

    [Fact]
    public async Task WhenEnabled_OutgoingMessageWithBodySetOutsideAConsumeHasNoParent()
    {
        var dsm = GetDataStreamManager(enabled: true, out var writer);
        var fromQueueA = new object();
        var published = new object();

        var consumedA = await ConsumeInAsyncContinuation(dsm, new EdgeTags(["direction:in", "topic:a", "type:sqs"]));
        OutgoingMessageParents.Capture(published, dsm);
        SqsMessagePathways.Remember(fromQueueA, consumedA!.Value);
        SqsMessagePathways.Resume(fromQueueA, dsm);
        ProduceFor(dsm, published);

        await dsm.DisposeAsync();

        var points = writer.Points.ToArray();
        points.Should().HaveCount(2);
        points[1].ParentHash.Value.Should().Be(0);
    }

    [Fact]
    public async Task WhenEnabled_OutgoingMessageWithoutCapturedBodyTakesTheConsumeOfTheSendingFlow()
    {
        var dsm = GetDataStreamManager(enabled: true, out var writer);

        dsm.SetCheckpoint(parentPathway: null, CheckpointKind.Consume, new EdgeTags(["in"]), payloadSizeBytes: 100, timeInQueueMs: 0);
        ProduceFor(dsm, new object());

        await dsm.DisposeAsync();

        var points = writer.Points.ToArray();
        points.Should().HaveCount(2);
        points[1].ParentHash.Should().Be(points[0].Hash);
    }

    [Fact]
    public async Task WhenEnabled_OutgoingMessageCaptureRecordsNothingBeforeAnyConsume()
    {
        var dsm = GetDataStreamManager(enabled: true, out _);
        var message = new object();

        OutgoingMessageParents.Capture(message, dsm);

        OutgoingMessageParents.TryGetParent(message, out _).Should().BeFalse();
        await dsm.DisposeAsync();
    }

    [Fact]
    public async Task WhenDisabled_OutgoingMessageCaptureRecordsNothing()
    {
        var dsm = GetDataStreamManager(enabled: false, out _);
        var message = new object();

        OutgoingMessageParents.Capture(message, dsm);

        OutgoingMessageParents.TryGetParent(message, out _).Should().BeFalse();
        await dsm.DisposeAsync();
    }

    [Fact]
    public async Task DisposeAsync_DisablesDsm()
    {
        var dsm = GetDataStreamManager(true, out _);
        var parent = new PathwayContext(new PathwayHash(123), 12340000, 56780000);

        dsm.IsEnabled.Should().BeTrue();

        await dsm.DisposeAsync();
        dsm.IsEnabled.Should().BeFalse();

        var context = dsm.SetCheckpoint(parent, CheckpointKind.Consume, new EdgeTags(["some-tags"]), 100, 100);
        context.Should().BeNull();
    }

    [Fact]
    public async Task WhenDisabled_DoesNotSendPointsToWriter()
    {
        var dsm = GetDataStreamManager(enabled: false, out var writer);
        writer.Should().BeNull(); // can't send points to it, because it's null!

        dsm.SetCheckpoint(parentPathway: null, CheckpointKind.Consume, new EdgeTags(["edge"]), 100, 100);

        await dsm.DisposeAsync();
    }

    [Fact]
    public async Task WhenEnabled_SendsPointsToWriter()
    {
        var dsm = GetDataStreamManager(enabled: true, out var writer);

        dsm.SetCheckpoint(parentPathway: null, CheckpointKind.Consume, new EdgeTags(["edge"]), 100, 100);

        await dsm.DisposeAsync();

        writer.Points.Should().ContainSingle();
    }

    [Fact]
    public async Task WhenDisposed_DisposesWriter()
    {
        var dsm = GetDataStreamManager(enabled: true, out var writer);

        await dsm.DisposeAsync();

        writer.DisposeCount.Should().Be(1);
    }

    [Fact]
    public async Task WhenDisposedTwice_DisposesWriterOnce()
    {
        var dsm = GetDataStreamManager(enabled: true, out var writer);

        var task = dsm.DisposeAsync();
        var task2 = dsm.DisposeAsync();

        await Task.WhenAll(task, task2);

        writer.DisposeCount.Should().Be(1);
    }

    [Fact]
    public void GetOrCreateEdgeTags_ReturnsSameArrayReference_WhenCalledTwiceWithSameKey()
    {
        var dsm = GetDataStreamManager(true, out _);
        var key = new ProduceEdgeTagCacheKey("cluster1", "topic1");

        var first = dsm.GetOrCreateEdgeTags(key, static k => new EdgeTags([$"kafka_cluster_id:{k.ClusterId}", $"topic:{k.Topic}", "type:kafka"]));
        var second = dsm.GetOrCreateEdgeTags(key, static k => new EdgeTags([$"kafka_cluster_id:{k.ClusterId}", $"topic:{k.Topic}", "type:kafka"]));

        second.Should().BeSameAs(first);
    }

    [Fact]
    public void GetOrCreateEdgeTags_ReturnsDifferentArrayReferences_ForDifferentKeys()
    {
        var dsm = GetDataStreamManager(true, out _);

        var forTopic1 = dsm.GetOrCreateEdgeTags(new ProduceEdgeTagCacheKey(string.Empty, "topic1"), static k => new EdgeTags([$"topic:{k.Topic}", "type:kafka"]));
        var forTopic2 = dsm.GetOrCreateEdgeTags(new ProduceEdgeTagCacheKey(string.Empty, "topic2"), static k => new EdgeTags([$"topic:{k.Topic}", "type:kafka"]));

        forTopic2.Should().NotBeSameAs(forTopic1);
    }

    [Fact]
    public void GetOrCreateEdgeTags_KafkaConsume_ReturnsSameArrayReference_WhenCalledTwiceWithSameKey()
    {
        var dsm = GetDataStreamManager(true, out _);
        var key = new ConsumeEdgeTagCacheKey("group1", "topic1", "cluster1");

        var first = dsm.GetOrCreateEdgeTags(key, static k => new EdgeTags([$"group:{k.GroupId}", $"topic:{k.Topic}", $"kafka_cluster_id:{k.ClusterId}"]));
        var second = dsm.GetOrCreateEdgeTags(key, static k => new EdgeTags([$"group:{k.GroupId}", $"topic:{k.Topic}", $"kafka_cluster_id:{k.ClusterId}"]));

        second.Should().BeSameAs(first);
    }

    [Fact]
    public void GetOrCreateEdgeTags_RabbitMQProduce_ReturnsSameArrayReference_WhenCalledTwiceWithSameKey()
    {
        var dsm = GetDataStreamManager(true, out _);
        var key = new RabbitMQProduceEdgeTagCacheKey("exchange1", string.Empty, HasRoutingKey: true);

        var first = dsm.GetOrCreateEdgeTags(key, static k => new EdgeTags([$"exchange:{k.Exchange}", "has_routing_key:true", "type:rabbitmq"]));
        var second = dsm.GetOrCreateEdgeTags(key, static k => new EdgeTags([$"exchange:{k.Exchange}", "has_routing_key:true", "type:rabbitmq"]));

        second.Should().BeSameAs(first);
    }

    [Fact]
    public void GetOrCreateEdgeTags_RabbitMQConsume_ReturnsSameArrayReference_WhenCalledTwiceWithSameKey()
    {
        var dsm = GetDataStreamManager(true, out _);
        var key = new RabbitMQConsumeEdgeTagCacheKey("queue1");

        var first = dsm.GetOrCreateEdgeTags(key, static k => new EdgeTags([$"topic:{k.TopicOrRoutingKey}", "type:rabbitmq"]));
        var second = dsm.GetOrCreateEdgeTags(key, static k => new EdgeTags([$"topic:{k.TopicOrRoutingKey}", "type:rabbitmq"]));

        second.Should().BeSameAs(first);
    }

    [Fact]
    public void GetOrCreateEdgeTags_IbmMq_ReturnsSameArrayReference_WhenCalledTwiceWithSameKey()
    {
        var dsm = GetDataStreamManager(true, out _);
        var produceKey = new IbmMqEdgeTagCacheKey("queue1", IsConsume: false);
        var consumeKey = new IbmMqEdgeTagCacheKey("queue1", IsConsume: true);

        var produce1 = dsm.GetOrCreateEdgeTags(produceKey, static k => new EdgeTags(["direction:out", $"topic:{k.QueueName}", "type:ibmmq"]));
        var produce2 = dsm.GetOrCreateEdgeTags(produceKey, static k => new EdgeTags(["direction:out", $"topic:{k.QueueName}", "type:ibmmq"]));
        var consume1 = dsm.GetOrCreateEdgeTags(consumeKey, static k => new EdgeTags(["direction:in", $"topic:{k.QueueName}", "type:ibmmq"]));
        var consume2 = dsm.GetOrCreateEdgeTags(consumeKey, static k => new EdgeTags(["direction:in", $"topic:{k.QueueName}", "type:ibmmq"]));

        produce2.Should().BeSameAs(produce1);
        consume2.Should().BeSameAs(consume1);
        consume1.Should().NotBeSameAs(produce1); // same queue but different direction → different entry
    }

    [Fact]
    public void GetOrCreateEdgeTags_Kinesis_ReturnsSameArrayReference_WhenCalledTwiceWithSameKey()
    {
        var dsm = GetDataStreamManager(true, out _);
        var produceKey = new KinesisEdgeTagCacheKey("stream1", IsConsume: false);
        var consumeKey = new KinesisEdgeTagCacheKey("stream1", IsConsume: true);

        var produce1 = dsm.GetOrCreateEdgeTags(produceKey, static k => new EdgeTags(["direction:out", $"topic:{k.StreamName}", "type:kinesis"]));
        var produce2 = dsm.GetOrCreateEdgeTags(produceKey, static k => new EdgeTags(["direction:out", $"topic:{k.StreamName}", "type:kinesis"]));
        var consume1 = dsm.GetOrCreateEdgeTags(consumeKey, static k => new EdgeTags(["direction:in", $"topic:{k.StreamName}", "type:kinesis"]));
        var consume2 = dsm.GetOrCreateEdgeTags(consumeKey, static k => new EdgeTags(["direction:in", $"topic:{k.StreamName}", "type:kinesis"]));

        produce2.Should().BeSameAs(produce1);
        consume2.Should().BeSameAs(consume1);
        consume1.Should().NotBeSameAs(produce1);
    }

    [Fact]
    public void GetOrCreateEdgeTags_EventBridge_ReturnsExpectedTagsAndCachesByEventBusAndDetailType()
    {
        var dsm = GetDataStreamManager(true, out _);
        var key = new EventBridgeEdgeTagCacheKey("event-bus-1", "detail-type-1");

        var first = dsm.GetOrCreateEdgeTags(key, static k => new EdgeTags(["direction:out", $"exchange:{k.EventBusName}", $"topic:{k.DetailType}", "type:eventbridge"]));
        var second = dsm.GetOrCreateEdgeTags(key, static k => new EdgeTags(["direction:out", $"exchange:{k.EventBusName}", $"topic:{k.DetailType}", "type:eventbridge"]));

        second.Should().BeSameAs(first);
        first.Tags.Should().Equal("direction:out", "exchange:event-bus-1", "topic:detail-type-1", "type:eventbridge");
    }

    [Fact]
    public void GetOrCreateEdgeTags_Sns_ReturnsSameArrayReference_WhenCalledTwiceWithSameKey()
    {
        var dsm = GetDataStreamManager(true, out _);
        var key = new SnsEdgeTagCacheKey("arn:topic1");

        var first = dsm.GetOrCreateEdgeTags(key, static k => new EdgeTags(["direction:out", $"topic:{k.TopicName}", "type:sns"]));
        var second = dsm.GetOrCreateEdgeTags(key, static k => new EdgeTags(["direction:out", $"topic:{k.TopicName}", "type:sns"]));

        second.Should().BeSameAs(first);
    }

    [Fact]
    public void GetOrCreateEdgeTags_Sqs_ReturnsSameArrayReference_WhenCalledTwiceWithSameKey()
    {
        var dsm = GetDataStreamManager(true, out _);
        var produceKey = new SqsEdgeTagCacheKey("queue1", IsConsume: false);
        var consumeKey = new SqsEdgeTagCacheKey("queue1", IsConsume: true);

        var produce1 = dsm.GetOrCreateEdgeTags(produceKey, static k => new EdgeTags(["direction:out", $"topic:{k.QueueName}", "type:sqs"]));
        var produce2 = dsm.GetOrCreateEdgeTags(produceKey, static k => new EdgeTags(["direction:out", $"topic:{k.QueueName}", "type:sqs"]));
        var consume1 = dsm.GetOrCreateEdgeTags(consumeKey, static k => new EdgeTags(["direction:in", $"topic:{k.QueueName}", "type:sqs"]));
        var consume2 = dsm.GetOrCreateEdgeTags(consumeKey, static k => new EdgeTags(["direction:in", $"topic:{k.QueueName}", "type:sqs"]));

        produce2.Should().BeSameAs(produce1);
        consume2.Should().BeSameAs(consume1);
        consume1.Should().NotBeSameAs(produce1);
    }

    [Fact]
    public void GetOrCreateEdgeTags_ServiceBus_ReturnsSameArrayReference_WhenCalledTwiceWithSameKey()
    {
        var dsm = GetDataStreamManager(true, out _);
        var key = new ServiceBusEdgeTagCacheKey("my-entity", IsConsume: true);

        var first = dsm.GetOrCreateEdgeTags(key, static k => new EdgeTags(["direction:in", $"topic:{k.EntityPath}", "type:servicebus"]));
        var second = dsm.GetOrCreateEdgeTags(key, static k => new EdgeTags(["direction:in", $"topic:{k.EntityPath}", "type:servicebus"]));

        second.Should().BeSameAs(first);
    }

    [Fact]
    public void SetCheckpoint_DoesNotRetainUncachedEdgeTags()
    {
        // One-off edge tags (e.g. SpanContextExtractor/Injector) must not be retained by the manager,
        // or memory grows per message.
        var dsm = GetDataStreamManager(true, out var writer);

        var edgeTags = SetCheckpointWithUncachedEdgeTags(dsm, writer);
        GC.Collect();
        GC.WaitForPendingFinalizers();
        GC.Collect();

        edgeTags[0].IsAlive.Should().BeFalse("the EdgeTags wrapper should be collected");
        edgeTags[1].IsAlive.Should().BeFalse("the tag array must not be retained by the manager");
        GC.KeepAlive(dsm);
    }

    [Fact]
    public void SetCheckpoint_WithUncachedEdgeTags_ProducesSameHashAsCachedEdgeTags()
    {
        var dsm = GetDataStreamManager(true, out _);
        var cached = dsm.GetOrCreateEdgeTags(new ConsumeEdgeTagCacheKey("group1", "topic1", "cluster1"), static k => new EdgeTags(["direction:in", $"group:{k.GroupId}", $"topic:{k.Topic}", "type:kafka"]));

        var expected = dsm.SetCheckpoint(parentPathway: null, CheckpointKind.Consume, cached, payloadSizeBytes: 0, timeInQueueMs: 0);
        var actual = dsm.SetCheckpoint(parentPathway: null, CheckpointKind.Consume, new EdgeTags([.. cached.Tags]), payloadSizeBytes: 0, timeInQueueMs: 0);

        actual.Should().NotBeNull();
        actual.Value.Hash.Should().Be(expected.Value.Hash);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    // Previously, the manager cleared its hash cache when configuration changed. Now, each EdgeTags
    // object detects a changed base hash and recalculates its cached hash. Verify that this preserves
    // configuration updates when reusing the same cached edge tags.
    public async Task SetCheckpoint_CachedEdgeTagsReflectConfigurationChanges(bool updateContainerTags)
    {
        var settings = TracerSettings.Create(new()
        {
            { ConfigurationKeys.Environment, "foo" },
            { ConfigurationKeys.ServiceName, "bar" },
            { ConfigurationKeys.PropagateProcessTags, "true" },
            { ConfigurationKeys.DataStreamsMonitoring.Enabled, "true" },
        });
        var discovery = new DiscoveryServiceMock();
        var dsm = new DataStreamsManager(settings, new DataStreamsWriterMock(), discovery);
        try
        {
            var key = new TestEdgeTagCacheKey(1);
            var cached = dsm.GetOrCreateEdgeTags(key, static k => new EdgeTags(["direction:out", $"topic:{k.Value}", "type:kafka"]));
            var before = dsm.SetCheckpoint(parentPathway: null, CheckpointKind.Consume, cached, payloadSizeBytes: 0, timeInQueueMs: 0);

            // Both scenarios change hash inputs: either the Agent reports new container tags,
            // or manual configuration changes the environment from "foo" to "updated".
            if (updateContainerTags)
            {
                discovery.TriggerChange(containerTagsHash: "updated-container-hash");
            }
            else
            {
                settings.Manager.UpdateManualConfigurationSettings(
                    new ManualInstrumentationConfigurationSource(
                        new Dictionary<string, object> { { TracerSettingKeyConstants.EnvironmentKey, "updated" } },
                        useDefaultSources: true),
                    NullConfigurationTelemetry.Instance);
            }

            dsm.GetOrCreateEdgeTags(key, static k => new EdgeTags(["direction:out", $"topic:{k.Value}", "type:kafka"])).Should().BeSameAs(cached);
            var after = dsm.SetCheckpoint(parentPathway: null, CheckpointKind.Consume, cached, payloadSizeBytes: 0, timeInQueueMs: 0);
            var initial = settings.Manager.InitialMutableSettings;
            var expectedBase = HashHelper.CalculateNodeHashBase(
                initial.DefaultServiceName,
                updateContainerTags ? "foo" : "updated",
                primaryTag: null,
                initial.ProcessTags.SerializedTags,
                updateContainerTags ? "updated-container-hash" : null);
            var expectedHash = HashHelper.CalculatePathwayHash(HashHelper.CalculateNodeHash(expectedBase, cached.Tags), parentHash: default);

            // The tag values and cached object are unchanged, but the configuration contributes to the hash.
            // Verify that the configuration update invalidates the cached hash: the result must match
            // the updated configuration and differ from the hash calculated before the update.
            before.Should().NotBeNull();
            after.Should().NotBeNull();
            after.Value.Hash.Should().Be(expectedHash);
            after.Value.Hash.Should().NotBe(before.Value.Hash);
        }
        finally
        {
            await dsm.DisposeAsync();
        }
    }

    // Keep the allocation in a separate stack frame so the helper's local references are gone
    // before the caller forces GC. Inlining could keep those references alive in the caller,
    // making the GC test fail even when the manager does not retain the tags.
    [MethodImpl(MethodImplOptions.NoInlining)]
    private static WeakReference[] SetCheckpointWithUncachedEdgeTags(DataStreamsManager dsm, DataStreamsWriterMock writer)
    {
        var edgeTags = new EdgeTags(["direction:in", "group:group1", "topic:topic1", "type:kafka"]);
        var context = dsm.SetCheckpoint(parentPathway: null, CheckpointKind.Consume, edgeTags, payloadSizeBytes: 0, timeInQueueMs: 0);

        context.Should().NotBeNull();
        // Check the count without enumerating the queue, which can retain dequeued items for snapshots.
        writer.Points.Count.Should().Be(1);
        // The writer legitimately owns the array until its pending stats have been processed.
        while (writer.Points.TryDequeue(out _))
        {
        }

        return [new WeakReference(edgeTags), new WeakReference(edgeTags.Tags)];
    }

    private static void ProduceFor(DataStreamsManager dsm, object message)
    {
        var captured = OutgoingMessageParents.TryGetParent(message, out var parent);
        dsm.SetCheckpoint(parent, CheckpointKind.Produce, new EdgeTags(["direction:out", "topic:c", "type:sqs"]), payloadSizeBytes: 100, timeInQueueMs: 0, inheritConsumePathway: !captured);
    }

    private static async Task<PathwayContext?> ConsumeInAsyncContinuation(DataStreamsManager dsm, EdgeTags edgeTags)
    {
        await Task.Yield();
        return dsm.SetCheckpoint(parentPathway: null, CheckpointKind.Consume, edgeTags, payloadSizeBytes: 100, timeInQueueMs: 0);
    }

    private static DataStreamsManager GetDataStreamManager(bool enabled, out DataStreamsWriterMock writer)
    {
        writer = enabled ? new DataStreamsWriterMock() : null;
        var settings = TracerSettings.Create(
            new()
            {
                { ConfigurationKeys.Environment, "foo" },
                { ConfigurationKeys.ServiceName, "bar" },
                { ConfigurationKeys.DataStreamsMonitoring.Enabled, enabled.ToString() },
                // TODO: inject a deterministic value for process tags instead, to make test closer to reality
                // there are already tests about process tags, so this one is not required to "prove" it works
                // but it'd be cleaner not to have exclusions like this
                { ConfigurationKeys.PropagateProcessTags, "false" }
            });
        return new DataStreamsManager(settings, writer, Mock.Of<IDiscoveryService>());
    }

    private readonly struct TestEdgeTagCacheKey : IEquatable<TestEdgeTagCacheKey>
    {
        public readonly int Value;

        public TestEdgeTagCacheKey(int value) => Value = value;

        public bool Equals(TestEdgeTagCacheKey other) => Value == other.Value;

        public override bool Equals(object obj) => obj is TestEdgeTagCacheKey other && Equals(other);

        public override int GetHashCode() => Value;
    }

    internal class DataStreamsWriterMock : IDataStreamsWriter
    {
        private int _disposeCount;

        public ConcurrentQueue<StatsPoint> Points { get; } = new();

        public ConcurrentQueue<BacklogPoint> BacklogPoints { get; } = new();

        public DataStreamsTransactionContainer DataStreamsTransactions { get; } = new(1024);

        public int DisposeCount => Volatile.Read(ref _disposeCount);

        public void Add(in StatsPoint point)
        {
            Points.Enqueue(point);
        }

        public void AddTransaction(in DataStreamsTransactionInfo transaction)
        {
            DataStreamsTransactions.Add(transaction);
        }

        public void AddBacklog(in BacklogPoint point)
        {
            BacklogPoints.Enqueue(point);
        }

        public async Task DisposeAsync()
        {
            Interlocked.Increment(ref _disposeCount);
            await Task.Yield();
        }

        public async Task FlushAsync()
        {
            await Task.Yield();
        }
    }
}
