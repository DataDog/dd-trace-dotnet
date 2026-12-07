// <copyright file="ConsumeThenProduceTests.cs" company="Datadog">
// Unless explicitly stated otherwise all files in this repository are licensed under the Apache 2 License.
// This product includes software developed at Datadog (https://www.datadoghq.com/). Copyright 2017 Datadog, Inc.
// </copyright>

using System.Collections.Generic;
using System.IO;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Amazon.Kinesis.Model;
using Amazon.SQS.Model;
using Datadog.Trace.ClrProfiler.AutoInstrumentation.AWS.Kinesis;
using Datadog.Trace.ClrProfiler.AutoInstrumentation.AWS.SQS;
using Datadog.Trace.ClrProfiler.CallTarget;
using Datadog.Trace.Configuration;
using Datadog.Trace.DataStreamsMonitoring;
using Datadog.Trace.TestHelpers;
using Datadog.Trace.TestHelpers.TestTracer;
using FluentAssertions;
using Xunit;
using KinesisRecord = Amazon.Kinesis.Model.Record;

namespace Datadog.Trace.ClrProfiler.Managed.Tests.AutoInstrumentation.AWS;

[TracerRestorer]
public class ConsumeThenProduceTests
{
    private static readonly EdgeTags ProduceTags = new(["direction:out", "topic:stream-b", "type:kinesis"]);

    public enum Completion
    {
        Sync,
        AsyncAlreadyCompleted,
        AsyncPending,
    }

    [Theory]
    [CombinatorialData]
    public async Task KinesisGetRecords_ThenProduce_ParentsProduceOnConsume(Completion completion)
    {
        await using var tracer = CreateTracer();
        var dsm = tracer.TracerManager.DataStreamsManager;
        ProduceParentIsNone(dsm).Should().BeTrue();

        var request = new GetRecordsRequest { StreamARN = "arn:aws:kinesis:us-east-1:000000000000:stream/stream-a" };
        var response = KinesisResponse();

        CallTargetState state;
        if (completion == Completion.Sync)
        {
            state = CallSync<GetRecordsIntegration, GetRecordsRequest, GetRecordsResponse>(request, response);
        }
        else
        {
            var call = CallAsync<GetRecordsAsyncIntegration, GetRecordsRequest, GetRecordsResponse>(request, response, completion, out state);
            await call;
        }

        ProduceParentIs(dsm, state).Should().BeTrue();
    }

    [Theory]
    [CombinatorialData]
    public async Task SqsReceiveMessage_ThenProduce_ParentsProduceOnConsume(Completion completion)
    {
        await using var tracer = CreateTracer();
        var dsm = tracer.TracerManager.DataStreamsManager;
        ProduceParentIsNone(dsm).Should().BeTrue();

        var request = new ReceiveMessageRequest { QueueUrl = "http://localhost:4566/000000000000/queue-a" };
        var response = new ReceiveMessageResponse { Messages = [new Message { Body = "{}", MessageAttributes = new Dictionary<string, MessageAttributeValue>() }] };

        CallTargetState state;
        if (completion == Completion.Sync)
        {
            state = CallSync<ReceiveMessageIntegration, ReceiveMessageRequest, ReceiveMessageResponse>(request, response);
        }
        else
        {
            var call = CallAsync<ReceiveMessageAsyncIntegration, ReceiveMessageRequest, ReceiveMessageResponse>(request, response, completion, out state);
            await call;
        }

        ProduceParentIs(dsm, state).Should().BeTrue();
    }

    [Fact]
    public async Task KinesisGetRecordsAsync_EmptyResponse_KeepsPreviousConsumeAsParent()
    {
        await using var tracer = CreateTracer();
        var dsm = tracer.TracerManager.DataStreamsManager;
        var request = new GetRecordsRequest { StreamARN = "arn:aws:kinesis:us-east-1:000000000000:stream/stream-a" };

        var first = CallAsync<GetRecordsAsyncIntegration, GetRecordsRequest, GetRecordsResponse>(request, KinesisResponse(), Completion.AsyncPending, out var firstState);
        await first;
        var empty = CallAsync<GetRecordsAsyncIntegration, GetRecordsRequest, GetRecordsResponse>(request, new GetRecordsResponse { Records = [] }, Completion.AsyncPending, out _);
        await empty;

        ProduceParentIs(dsm, firstState).Should().BeTrue();
    }

    [Fact]
    public async Task KinesisGetRecordsAsync_ConsumeInForkedFlowAfterCompletion_DoesNotChangeCallerParent()
    {
        await using var tracer = CreateTracer();
        var dsm = tracer.TracerManager.DataStreamsManager;
        var request = new GetRecordsRequest { StreamARN = "arn:aws:kinesis:us-east-1:000000000000:stream/stream-a" };

        var call = CallAsync<GetRecordsAsyncIntegration, GetRecordsRequest, GetRecordsResponse>(request, KinesisResponse(), Completion.AsyncPending, out var state);
        await call;
        await Task.Run(() => dsm.SetCheckpoint(null, CheckpointKind.Consume, new EdgeTags(["direction:in", "topic:other", "type:kinesis"]), 0, 0));

        ProduceParentIs(dsm, state).Should().BeTrue();
    }

    private static GetRecordsResponse KinesisResponse()
        => new() { Records = [new KinesisRecord { Data = new MemoryStream(Encoding.UTF8.GetBytes("{\"a\":1}")) }] };

    private static CallTargetState CallSync<TIntegration, TRequest, TResponse>(TRequest request, TResponse response)
    {
        var client = new object();
        var state = CallTargetInvoker.BeginMethod<TIntegration, object, TRequest>(client, request);
        CallTargetInvoker.EndMethod<TIntegration, object, TResponse>(client, response, null, in state);
        return state;
    }

    private static Task<TResponse> CallAsync<TIntegration, TRequest, TResponse>(TRequest request, TResponse response, Completion completion, out CallTargetState state)
    {
        var client = new object();
        state = CallTargetInvoker.BeginMethod<TIntegration, object, TRequest, CancellationToken>(client, request, CancellationToken.None);

        var sdkResult = new TaskCompletionSource<TResponse>(TaskCreationOptions.RunContinuationsAsynchronously);
        if (completion == Completion.AsyncAlreadyCompleted)
        {
            sdkResult.SetResult(response);
        }

        var returned = CallTargetInvoker.EndMethod<TIntegration, object, Task<TResponse>>(client, sdkResult.Task, null, in state).GetReturnValue();

        if (completion == Completion.AsyncPending)
        {
            _ = Task.Run(() => sdkResult.SetResult(response));
        }

        return returned!;
    }

    private static bool ProduceParentIsNone(DataStreamsManager dsm)
        => dsm.SetCheckpoint(null, CheckpointKind.Produce, ProduceTags, 0, 0)!.Value.Hash
              .Equals(dsm.SetCheckpoint(new PathwayContext(default, 0, 0), CheckpointKind.Produce, ProduceTags, 0, 0)!.Value.Hash);

    private static bool ProduceParentIs(DataStreamsManager dsm, CallTargetState consumeState)
    {
        var consumePathway = consumeState.Scope!.Span.Context.PathwayContext;
        consumePathway.Should().NotBeNull();
        return dsm.SetCheckpoint(null, CheckpointKind.Produce, ProduceTags, 0, 0)!.Value.Hash
                  .Equals(dsm.SetCheckpoint(consumePathway, CheckpointKind.Produce, ProduceTags, 0, 0)!.Value.Hash);
    }

    private static ScopedTracer CreateTracer()
    {
        var tracer = TracerHelper.CreateWithFakeAgent(TracerSettings.Create(new() { { ConfigurationKeys.DataStreamsMonitoring.Enabled, "true" } }));
        Tracer.UnsafeSetTracerInstance(tracer);
        return tracer;
    }
}
