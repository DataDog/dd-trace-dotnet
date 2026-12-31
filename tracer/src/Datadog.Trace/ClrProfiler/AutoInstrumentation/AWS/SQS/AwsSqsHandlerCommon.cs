// <copyright file="AwsSqsHandlerCommon.cs" company="Datadog">
// Unless explicitly stated otherwise all files in this repository are licensed under the Apache 2 License.
// This product includes software developed at Datadog (https://www.datadoghq.com/). Copyright 2017 Datadog, Inc.
// </copyright>

#nullable enable

using System;
using Datadog.Trace.ClrProfiler.AutoInstrumentation.AWS.Shared;
using Datadog.Trace.ClrProfiler.CallTarget;
using Datadog.Trace.DataStreamsMonitoring;
using Datadog.Trace.DuckTyping;
using Datadog.Trace.Vendors.Newtonsoft.Json.Utilities;

namespace Datadog.Trace.ClrProfiler.AutoInstrumentation.AWS.SQS;

/// <summary>
/// Contains the code that is shared between the integrations of sync/async and batch/single send and receive.
/// </summary>
internal sealed class AwsSqsHandlerCommon
{
    internal static CallTargetState BeforeSend<TSendMessageRequest>(TSendMessageRequest request, SendType sendType)
    {
        if (request is null)
        {
            return CallTargetState.GetDefault();
        }

        // we can't use generic constraints for this duck typing, because we need the original type
        // for the Inject call below
        var requestProxy = request.DuckCast<IAmazonSQSRequestWithQueueUrl>();

        var tracer = Tracer.Instance;
        var scope = AwsSqsCommon.CreateScope(tracer, sendType.OperationName, out var tags, spanKind: SpanKinds.Producer);

        var queueName = AwsSqsCommon.GetQueueName(requestProxy.QueueUrl);
        if (tags is not null && requestProxy.QueueUrl is not null)
        {
            tags.QueueUrl = requestProxy.QueueUrl;
            tags.QueueName = queueName;
        }

        if (scope?.Span.Context != null && !string.IsNullOrEmpty(queueName))
        {
            if (sendType == SendType.SingleMessage)
            {
                InjectForSingleMessage(tracer, request, scope, queueName);
            }
            else if (sendType == SendType.Batch)
            {
                InjectForBatch(tracer, request, scope, queueName);
            }
        }

        return new CallTargetState(scope);
    }

    private static void InjectForSingleMessage<TSendMessageRequest>(Tracer tracer, TSendMessageRequest request, Scope scope, string queueName)
    {
        var requestProxy = request.DuckCast<IContainsMessageAttributes>();
        if (requestProxy == null)
        {
            return;
        }

        var dataStreamsManager = tracer.TracerManager.DataStreamsManager;
        if (dataStreamsManager != null && dataStreamsManager.IsEnabled)
        {
            var edgeTags = dataStreamsManager.GetOrCreateEdgeTags(
                new SqsEdgeTagCacheKey(queueName, IsConsume: false),
                static k => new EdgeTags(["direction:out", $"topic:{k.QueueName}", "type:sqs"]));
            var captured = OutgoingMessageParents.TryGetParent(request, out var parent);
            scope.Span.SetDataStreamsCheckpoint(dataStreamsManager, CheckpointKind.Produce, edgeTags, payloadSizeBytes: 0, timeInQueueMs: 0, parent, inheritConsumePathway: !captured);
        }

        ContextPropagation.InjectHeadersIntoMessage(tracer, requestProxy, scope.Span.Context, dataStreamsManager, CachedMessageHeadersHelper<TSendMessageRequest>.Instance);
    }

    private static void InjectForBatch<TSendMessageBatchRequest>(Tracer tracer, TSendMessageBatchRequest request, Scope scope, string queueName)
    {
        var requestProxy = request.DuckCast<ISendMessageBatchRequest>();
        if (requestProxy == null || requestProxy.Entries == null)
        {
            return;
        }

        var dataStreamsManager = tracer.TracerManager.DataStreamsManager;
        var edgeTags = dataStreamsManager is { IsEnabled: true }
                           ? dataStreamsManager.GetOrCreateEdgeTags(
                               new SqsEdgeTagCacheKey(queueName, IsConsume: false),
                               static k => new EdgeTags(["direction:out", $"topic:{k.QueueName}", "type:sqs"]))
                           : EdgeTags.Empty;
        foreach (var e in requestProxy.Entries)
        {
            var entry = e.DuckCast<IContainsMessageAttributes>();
            if (entry != null)
            {
                var captured = OutgoingMessageParents.TryGetParent(e, out var parent);
                // this has no effect if DSM is disabled
                scope.Span.SetDataStreamsCheckpoint(dataStreamsManager, CheckpointKind.Produce, edgeTags, payloadSizeBytes: 0, timeInQueueMs: 0, parent, inheritConsumePathway: !captured);
                // this needs to be done for context propagation even when DSM is disabled
                // (when DSM is enabled, it injects the pathway context on top of the trace context)
                ContextPropagation.InjectHeadersIntoMessage(tracer, entry, scope.Span.Context, dataStreamsManager, CachedMessageHeadersHelper<TSendMessageBatchRequest>.Instance);
            }
        }
    }

    internal static TResponse AfterSend<TResponse>(TResponse response, Exception? exception, in CallTargetState state)
    {
        state.Scope.DisposeWithException(exception);
        return response;
    }

    internal static CallTargetState BeforeReceive(IReceiveMessageRequest request)
    {
        if (request.Instance is null)
        {
            return CallTargetState.GetDefault();
        }

        var queueName = AwsSqsCommon.GetQueueName(request.QueueUrl);
        var scope = AwsSqsCommon.CreateScope(Tracer.Instance, "ReceiveMessage", out var tags, spanKind: SpanKinds.Consumer);
        if (tags is not null && request.QueueUrl is not null)
        {
            tags.QueueUrl = request.QueueUrl;
            tags.QueueName = queueName;
        }

        // request the message attributes that a datadog instrumentation might have set when sending
        if (request.MessageAttributeNames is null)
        {
            request.MessageAttributeNames = [ContextPropagation.InjectionKey];
        }
        else
        {
            request.MessageAttributeNames.AddDistinct(ContextPropagation.InjectionKey);
        }

        if (request.AttributeNames is null)
        {
            request.AttributeNames = ["SentTimestamp"];
        }
        else
        {
            request.AttributeNames.AddDistinct("SentTimestamp");
        }

        return new CallTargetState(scope, queueName);
    }

    internal static TResponse AfterReceive<TResponse>(TResponse response, Exception? exception, in CallTargetState state)
        where TResponse : IReceiveMessageResponse
    {
        if (response.Instance != null && response.Messages is { Count: > 0 } && state is { State: not null, Scope.Span: { } span })
        {
            var dataStreamsManager = Tracer.Instance.TracerManager.DataStreamsManager;
            if (dataStreamsManager is { IsEnabled: true })
            {
                var edgeTags = dataStreamsManager.GetOrCreateEdgeTags(
                    new SqsEdgeTagCacheKey((string)state.State, IsConsume: true),
                    static k => new EdgeTags(["direction:in", $"topic:{k.QueueName}", "type:sqs"]));
                foreach (var o in response.Messages)
                {
                    var message = o.DuckCast<IMessage>();
                    if (message == null)
                    {
                        continue; // should not happen
                    }

                    var sentTime = 0;
                    if (message.Attributes != null && message.Attributes.TryGetValue("SentTimestamp", out var sentTimeStr) && sentTimeStr != null)
                    {
                        if (!int.TryParseInvariant(sentTimeStr, out sentTime))
                        {
                            sentTime = 0;
                        }
                    }

                    var adapter = AwsMessageAttributesHeadersAdapters.GetExtractionAdapter(message.MessageAttributes);
                    var parentPathway = dataStreamsManager.ExtractPathwayContext(adapter);
                    span.SetDataStreamsCheckpoint(dataStreamsManager, CheckpointKind.Consume, edgeTags, payloadSizeBytes: 0, sentTime, parentPathway);
                    if (o is not null && span.Context.PathwayContext is { } consumedPathway)
                    {
                        SqsMessagePathways.Remember(o, consumedPathway);
                    }
                }
            }
        }

        state.Scope.DisposeWithException(exception);
        return response;
    }

    public sealed class SendType
    {
        public static readonly SendType SingleMessage = new("SendMessage");

        public static readonly SendType Batch = new("SendMessageBatch");

        private SendType(string value)
        {
            OperationName = value;
        }

        public string OperationName { get; }

        public override string ToString()
        {
            return OperationName;
        }
    }
}
