// <copyright file="AzureServiceBusCommon.cs" company="Datadog">
// Unless explicitly stated otherwise all files in this repository are licensed under the Apache 2 License.
// This product includes software developed at Datadog (https://www.datadoghq.com/). Copyright 2017 Datadog, Inc.
// </copyright>

#nullable enable

using System;
using System.Collections;
using System.Collections.Generic;
using System.Runtime.CompilerServices;
using System.Text;
using System.Threading;
using Datadog.Trace.ClrProfiler.AutoInstrumentation.Azure.Shared;
using Datadog.Trace.ClrProfiler.CallTarget;
using Datadog.Trace.Configuration;
using Datadog.Trace.Configuration.Schema;
using Datadog.Trace.DataStreamsMonitoring;
using Datadog.Trace.DataStreamsMonitoring.Utils;
using Datadog.Trace.DuckTyping;
using Datadog.Trace.Logging;
using Datadog.Trace.Util;

namespace Datadog.Trace.ClrProfiler.AutoInstrumentation.Azure.ServiceBus
{
    internal static class AzureServiceBusCommon
    {
        private static readonly IDatadogLogger Log = DatadogLogging.GetLoggerFor(typeof(AzureServiceBusCommon));

        private static readonly EdgeTags DefaultConsumeEdgeTags = new(["direction:in", "type:servicebus"]);

        // A pull receive sets its consume checkpoints in a task continuation, whose execution context is
        // not the one the received messages are handled in, so the pathway that the next produce from the
        // same handler should chain from cannot travel in an AsyncLocal. It is remembered here keyed by
        // the connection the receiver was created from, and the produce side restores it for a sender
        // built from the same connection, which is the narrowest correlation the SDK exposes. The
        // pathway is boxed so the cross-thread hand-off is an atomic reference swap.
        private static readonly ConditionalWeakTable<object, StrongBox<object?>> PullConsumePathwaysByConnection = new();

        internal static void RememberPullConsumePathway(IServiceBusConnection? connection, PathwayContext? pathway)
        {
            var connectionInstance = connection?.Instance;
            if (connectionInstance is null)
            {
                return;
            }

            var holder = PullConsumePathwaysByConnection.GetOrCreateValue(connectionInstance);
            Volatile.Write(ref holder.Value, (object?)pathway);
        }

        internal static void RestoreLastPullConsumePathway(Tracer tracer, IServiceBusConnection? connection)
        {
            var connectionInstance = connection?.Instance;
            if (connectionInstance is null
                || !PullConsumePathwaysByConnection.TryGetValue(connectionInstance, out var holder))
            {
                return;
            }

            var pathway = (PathwayContext?)Volatile.Read(ref holder.Value);
            var span = tracer.InternalActiveScope?.Span;
            if (pathway is { } consumePathway
                && (span is null || span.Context.PathwayContext is null)
                && DataStreamsManager.GetCurrentLastConsumePathway() is null)
            {
                DataStreamsManager.SetLastConsumePathway(consumePathway);
            }
        }

        internal static void SetConsumeCheckpoint(DataStreamsManager dataStreamsManager, Span span, IServiceBusReceivedMessage message, string? entityPath)
        {
            try
            {
                PathwayContext? pathwayContext = null;

                if (message.ApplicationProperties is not null)
                {
                    var headers = new AzureHeadersCollectionAdapter(message.ApplicationProperties);

                    try
                    {
                        pathwayContext = dataStreamsManager.ExtractPathwayContextAsBase64String(headers);
                    }
                    catch (Exception ex)
                    {
                        Log.Error(ex, "Error extracting PathwayContext from Azure Service Bus message");
                    }
                }

                var consumeTime = span.StartTime.UtcDateTime;
                var produceTime = message.EnqueuedTime.UtcDateTime;
                var messageQueueTimeMs = Math.Max(0, (consumeTime - produceTime).TotalMilliseconds);
                span.Tags.SetMetric(Trace.Metrics.MessageQueueTimeMs, messageQueueTimeMs);

                // NOTE: the tags must be sorted in alphabetical order
                var edgeTags = StringUtil.IsNullOrEmpty(entityPath)
                                    ? DefaultConsumeEdgeTags
                                    : dataStreamsManager.GetOrCreateEdgeTags(
                                        new ServiceBusEdgeTagCacheKey(entityPath, IsConsume: true),
                                        static k => new EdgeTags(["direction:in", $"topic:{k.EntityPath}", "type:servicebus"]));
                var msgSize = dataStreamsManager.IsInDefaultState ? 0 : GetMessageSize(message);
                span.SetDataStreamsCheckpoint(
                    dataStreamsManager,
                    CheckpointKind.Consume,
                    edgeTags,
                    msgSize,
                    (long)messageQueueTimeMs,
                    pathwayContext);
            }
            catch (Exception ex)
            {
                Log.Error(ex, "Error setting consume checkpoint on Azure Service Bus message");
            }
        }

        internal static long GetMessageSize<T>(T message)
            where T : IServiceBusMessage
        {
            if (message.Instance is null)
            {
                return 0;
            }

            long size = message.Body.ToMemory().Length;

            if (message.ApplicationProperties is null)
            {
                return size;
            }

            foreach (var pair in message.ApplicationProperties)
            {
                size += Encoding.UTF8.GetByteCount(pair.Key);
                size += MessageSizeHelper.TryGetSize(pair.Value);
            }

            return size;
        }

        internal static CallTargetState CreateSenderSpan(
            IServiceBusSender instance,
            string operationName,
            IEnumerable? messages = null,
            int? messageCount = null,
            IEnumerable<SpanLink>? spanLinks = null)
        {
            var entityPath = instance.EntityPath;
            var endpoint = instance.Connection?.ServiceEndpoint;
            var networkDestinationName = endpoint?.Host;
            // https://learn.microsoft.com/en-us/dotnet/api/system.uri.port#remarks
            var networkDestinationPort = endpoint?.Port is null or -1 or 5671 ?
                                            "5671" :
                                            endpoint.Port.ToStringInvariant();

            return CreateSenderSpanInternal(
                entityPath,
                networkDestinationName,
                networkDestinationPort,
                operationName,
                messages,
                messageCount,
                spanLinks);
        }

        internal static CallTargetState CreateSenderSpan(
            IMessagingClientDiagnostics clientDiagnostics,
            string operationName,
            IEnumerable? messages = null,
            int? messageCount = null,
            IEnumerable<SpanLink>? spanLinks = null)
        {
            var entityPath = clientDiagnostics.EntityPath;
            var networkDestinationName = clientDiagnostics.FullyQualifiedNamespace;

            return CreateSenderSpanInternal(
                entityPath,
                networkDestinationName,
                null,
                operationName,
                messages,
                messageCount,
                spanLinks);
        }

        private static CallTargetState CreateSenderSpanInternal(
            string? entityPath,
            string? networkDestinationName,
            string? networkDestinationPort,
            string operationName,
            IEnumerable? messages,
            int? messageCount,
            IEnumerable<SpanLink>? spanLinks)
        {
            var tracer = Tracer.Instance;
            var perTraceSettings = tracer.CurrentTraceSettings;
            if (!perTraceSettings.Settings.IsIntegrationEnabled(IntegrationId.AzureServiceBus))
            {
                return new CallTargetState(null);
            }

            var tags = perTraceSettings.Schema.Messaging.CreateAzureServiceBusTags(SpanKinds.Producer);

            tags.MessagingDestinationName = entityPath;
            tags.MessagingOperation = operationName;
            tags.MessagingSystem = "servicebus";

            var (serviceName, serviceNameSource) = perTraceSettings.Schema.Messaging.GetServiceNameMetadata(MessagingSchema.ServiceType.AzureServiceBus);
            var scope = tracer.StartActiveInternal(
                "azure_servicebus." + operationName,
                tags: tags,
                serviceName: serviceName,
                serviceNameSource: serviceNameSource,
                links: spanLinks);
            var span = scope.Span;

            span.Type = SpanTypes.Queue;
            span.ResourceName = entityPath;

            var actualMessageCount = messageCount ?? (messages is ICollection collection ? collection.Count : 0);
            string? singleMessageId = null;

            if (actualMessageCount > 1)
            {
                span.SetTag(Tags.MessagingBatchMessageCount, actualMessageCount.ToStringInvariant());
            }

            if (actualMessageCount == 1 && messages != null)
            {
                foreach (var message in messages)
                {
                    var duckTypedMessage = message?.DuckCast<IServiceBusMessage>();
                    singleMessageId = duckTypedMessage?.MessageId;
                    break;
                }

                if (!string.IsNullOrEmpty(singleMessageId))
                {
                    span.SetTag(Tags.MessagingMessageId, singleMessageId);
                }
            }

            if (!string.IsNullOrEmpty(networkDestinationName))
            {
                tags.NetworkDestinationName = networkDestinationName;
            }

            if (!string.IsNullOrEmpty(networkDestinationPort))
            {
                tags.NetworkDestinationPort = networkDestinationPort;
            }

            tracer.TracerManager.Telemetry.IntegrationGeneratedSpan(IntegrationId.AzureServiceBus);

            return new CallTargetState(scope);
        }
    }
}
