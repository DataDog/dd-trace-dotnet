// <copyright file="ContextPropagation.cs" company="Datadog">
// Unless explicitly stated otherwise all files in this repository are licensed under the Apache 2 License.
// This product includes software developed at Datadog (https://www.datadoghq.com/). Copyright 2017 Datadog, Inc.
// </copyright>

#nullable enable

using System;
using System.Collections;
using System.Collections.Generic;
using System.Diagnostics.CodeAnalysis;
using System.IO;
using System.Text;
using Datadog.Trace.ClrProfiler.AutoInstrumentation.AWS.Shared;
using Datadog.Trace.DataStreamsMonitoring;
using Datadog.Trace.DuckTyping;
using Datadog.Trace.Headers;
using Datadog.Trace.Logging;
using Datadog.Trace.Propagators;
using Datadog.Trace.Util;
using Datadog.Trace.Util.Json;
using Datadog.Trace.Vendors.Newtonsoft.Json;
using Datadog.Trace.Vendors.Newtonsoft.Json.Linq;

namespace Datadog.Trace.ClrProfiler.AutoInstrumentation.AWS.EventBridgeV2
{
    internal static class ContextPropagation
    {
        internal const string DatadogKey = "datadog";
        internal const int MaxRequestSizeBytes = 1024 * 1024; // AWS limit for the whole request
        internal const string UnknownTopic = "unknown";

        private const string JsonContentType = "application/json";
        private const string CloudEventTypeKey = "type";

        private static readonly IDatadogLogger Log = DatadogLogging.GetLoggerFor(typeof(ContextPropagation));
        private static readonly UTF8Encoding StrictUtf8 = new(encoderShouldEmitUTF8Identifier: false, throwOnInvalidBytes: true);
        private static readonly JsonLoadSettings LoadSettings = new() { DuplicatePropertyNameHandling = DuplicatePropertyNameHandling.Error };

        public static void InjectIntoPutEvents<TRequest>(Tracer tracer, TRequest request, Span span, PropagationContext context)
            where TRequest : IAmazonEventBridgeV2PutRequest
        {
            try
            {
                // CONTENT_BASED deduplication does not work while trace context injection is on.
                // With DeduplicationConfiguration.DeduplicationType set to CONTENT_BASED, EventBridge drops an event
                // whose content matches an event it already received. The carrier written below (trace and span IDs,
                // x-datadog-start-time, and the DSM pathway) is different on every call, so a retry or a repeated send
                // of the same event no longer matches and is delivered again.
                // Symptom: events are delivered more than once, or EventBridge sends events that deduplication should
                // have dropped.
                // Fix: set DD_TRACE_EVENTBRIDGEV2_INJECT_DATADOG_ATTRIBUTE_ENABLED=false. It turns off only trace context
                // injection. The client span and the DSM checkpoint are still created, but consumers no longer join the
                // producer's trace.
                var entries = request.Entries;
                var injectionEnabled = tracer.Settings.AwsEventBridgeV2InjectDatadogAttributeEnabled;
                var dataStreamsManager = tracer.TracerManager.DataStreamsManager;
                if (entries is not { Count: > 0 } || (!injectionEnabled && !dataStreamsManager.IsEnabled))
                {
                    return;
                }

                var duckEntries = new IPutEventsRequestEntry?[entries.Count];
                var updatedDetails = new string?[entries.Count];
                var canInject = injectionEnabled;
                long totalSize = 0;

                // Every entry gets a DSM checkpoint, even when the trace context is not injected into it
                for (var i = 0; i < entries.Count; i++)
                {
                    if (!entries[i].TryDuckCast<IPutEventsRequestEntry>(out var entry))
                    {
                        // The request size can't be computed, so leave the whole request unchanged
                        canInject = false;
                        continue;
                    }

                    duckEntries[i] = entry;
                    var detail = entry.Detail;
                    var pathwayContext = SetDataStreamsCheckpoint(dataStreamsManager, span, request.EventBusArn, GetPutEventsTopic(entry.DetailType), GetByteCount(detail));
                    if (!canInject)
                    {
                        continue;
                    }

                    var json = StringUtil.IsNullOrWhiteSpace(detail) ? "{}" : detail;
                    var carrier = CreateCarrier(tracer, context, request.EventBusArn, dataStreamsManager, pathwayContext);
                    if (TryInjectIntoJsonObject(json, carrier, out var updatedDetail))
                    {
                        updatedDetails[i] = updatedDetail;
                    }

                    totalSize += GetByteCount(entry.Source)
                               + GetByteCount(entry.DetailType)
                               + GetByteCount(updatedDetails[i] ?? detail)
                               + GetResourcesByteCount(entry.Resources);
                }

                if (!canInject)
                {
                    return;
                }

                if (totalSize >= MaxRequestSizeBytes)
                {
                    Log.Debug("EventBridgeV2 PutEvents request would be {Size} bytes after injection. Not injecting trace context.", totalSize);
                    return;
                }

                for (var i = 0; i < duckEntries.Length; i++)
                {
                    if (duckEntries[i] is { } entry && updatedDetails[i] is { } updatedDetail)
                    {
                        entry.Detail = updatedDetail;
                    }
                }
            }
            catch (Exception ex)
            {
                Log.Debug(ex, "Error injecting trace context into EventBridgeV2 PutEvents request.");
            }
        }

        public static void InjectIntoPutRawEvents<TRequest>(Tracer tracer, TRequest request, Span span, PropagationContext context)
            where TRequest : IAmazonEventBridgeV2PutRequest
        {
            try
            {
                // CONTENT_BASED deduplication does not work while trace context injection is on.
                // With DeduplicationConfiguration.DeduplicationType set to CONTENT_BASED, EventBridge drops an event
                // whose content matches an event it already received. The carrier written below (trace and span IDs,
                // x-datadog-start-time, and the DSM pathway) is different on every call, so a retry or a repeated send
                // of the same event no longer matches and is delivered again.
                // Symptom: events are delivered more than once, or EventBridge sends events that deduplication should
                // have dropped.
                // Fix: set DD_TRACE_EVENTBRIDGEV2_INJECT_DATADOG_ATTRIBUTE_ENABLED=false. It turns off only trace context
                // injection. The client span and the DSM checkpoint are still created, but consumers no longer join the
                // producer's trace.
                var entries = request.Entries;
                var injectionEnabled = tracer.Settings.AwsEventBridgeV2InjectDatadogAttributeEnabled;
                var dataStreamsManager = tracer.TracerManager.DataStreamsManager;
                if (entries is not { Count: > 0 } || (!injectionEnabled && !dataStreamsManager.IsEnabled))
                {
                    return;
                }

                var duckEntries = new IPutRawEventsRequestEntry?[entries.Count];
                var updatedData = new byte[]?[entries.Count];
                var metadataCarriers = new string?[entries.Count];
                var canInject = injectionEnabled;
                long totalSize = 0;

                // Every entry gets a DSM checkpoint, even when the trace context is not injected into it
                for (var i = 0; i < entries.Count; i++)
                {
                    if (!entries[i].TryDuckCast<IPutRawEventsRequestEntry>(out var entry))
                    {
                        // The request size can't be computed, so leave the whole request unchanged
                        canInject = false;
                        continue;
                    }

                    duckEntries[i] = entry;
                    var data = entry.Data;
                    JObject? jsonObject = null;
                    if (IsJsonContentType(entry.SystemMetadata) && TryReadJsonObject(data, out var parsed))
                    {
                        jsonObject = parsed;
                    }

                    var pathwayContext = SetDataStreamsCheckpoint(dataStreamsManager, span, request.EventBusArn, GetCloudEventType(jsonObject), data?.Length ?? 0);
                    if (!canInject)
                    {
                        continue;
                    }

                    var carrier = CreateCarrier(tracer, context, request.EventBusArn, dataStreamsManager, pathwayContext);
                    if (jsonObject is not null
                     && TryWriteCarrier(jsonObject, carrier, out var updatedJson)
                     && TryGetUtf8Bytes(updatedJson, out var newData))
                    {
                        updatedData[i] = newData;
                    }
                    else
                    {
                        metadataCarriers[i] = carrier;
                    }

                    long dataSize = updatedData[i] is { } injected ? injected.Length : data?.Length ?? 0;
                    totalSize += dataSize + GetMetadataByteCount(entry.Metadata, metadataCarriers[i]);
                }

                if (!canInject)
                {
                    return;
                }

                if (totalSize >= MaxRequestSizeBytes)
                {
                    Log.Debug("EventBridgeV2 PutRawEvents request would be {Size} bytes after injection. Not injecting trace context.", totalSize);
                    return;
                }

                for (var i = 0; i < duckEntries.Length; i++)
                {
                    if (duckEntries[i] is not { } entry)
                    {
                        continue;
                    }

                    if (updatedData[i] is { } newData)
                    {
                        entry.Data = new MemoryStream(newData, 0, newData.Length, writable: true, publiclyVisible: true);
                    }
                    else if (metadataCarriers[i] is { } carrier)
                    {
                        // Metadata reaches a target only when the subscriber uses Transformer Type WITH_METADATA.
                        // That setting changes the payload the target receives to {"Data", "Metadata", "SystemMetadata"} for each event.
                        // Without it, these events carry no trace context.
                        if (entry.Metadata is { } metadata)
                        {
                            metadata[DatadogKey] = carrier;
                        }
                        else
                        {
                            entry.Metadata = new Dictionary<string, string> { [DatadogKey] = carrier };
                        }
                    }
                }
            }
            catch (Exception ex)
            {
                Log.Debug(ex, "Error injecting trace context into EventBridgeV2 PutRawEvents request.");
            }
        }

        internal static bool TryInjectIntoJsonObject(string json, string carrier, [NotNullWhen(true)] out string? updatedJson)
        {
            updatedJson = null;
            return TryParseJsonObject(json, out var jsonObject) && TryWriteCarrier(jsonObject, carrier, out updatedJson);
        }

        internal static string GetPutEventsTopic(string? detailType) => detailType ?? string.Empty;

        internal static string GetCloudEventType(JObject? jsonObject)
        {
            if (jsonObject?.Property(CloudEventTypeKey, StringComparison.Ordinal)?.Value is { Type: JTokenType.String } token
             && token.Value<string>() is { Length: > 0 } type)
            {
                return type;
            }

            return UnknownTopic;
        }

        internal static EdgeTags GetEdgeTags(DataStreamsManager dataStreamsManager, string? eventBusArn, string topic)
            => dataStreamsManager.GetOrCreateEdgeTags(
                new EventBridgeV2EdgeTagCacheKey(AwsEventBridgeV2Common.GetEventBusName(eventBusArn) ?? string.Empty, topic),
                static k => new EdgeTags(
                    k.EventBusName.Length == 0
                        ? ["direction:out", $"topic:{k.Topic}", "type:eventbridge"]
                        : ["direction:out", $"exchange:{k.EventBusName}", $"topic:{k.Topic}", "type:eventbridge"]));

        private static PathwayContext? SetDataStreamsCheckpoint(DataStreamsManager dataStreamsManager, Span span, string? eventBusArn, string topic, long payloadSizeBytes)
        {
            if (!dataStreamsManager.IsEnabled)
            {
                return null;
            }

            span.SetDataStreamsCheckpoint(dataStreamsManager, CheckpointKind.Produce, GetEdgeTags(dataStreamsManager, eventBusArn, topic), payloadSizeBytes, timeInQueueMs: 0);
            return span.Context.PathwayContext;
        }

        private static string CreateCarrier(Tracer tracer, PropagationContext context, string? eventBusArn, DataStreamsManager dataStreamsManager, PathwayContext? pathwayContext)
        {
            var carrier = EventBridgeCarrier.Create(tracer, context, eventBusArn);
            if (pathwayContext is not null)
            {
                dataStreamsManager.InjectPathwayContextAsBase64String(
                    pathwayContext,
                    new CarrierWithDelegate<Dictionary<string, string>>(carrier, setter: static (c, key, value) => c[key] = value));
            }

            return EventBridgeCarrier.Serialize(carrier);
        }

        private static bool TryParseJsonObject(string json, [NotNullWhen(true)] out JObject? jsonObject)
        {
            jsonObject = null;
            try
            {
                using var stringReader = new StringReader(json);
                using var reader = new JsonTextReader(stringReader)
                {
                    ArrayPool = JsonArrayPool.Shared,
                    DateParseHandling = DateParseHandling.None,
                    FloatParseHandling = FloatParseHandling.Decimal,
                };

                if (!reader.Read() || reader.TokenType != JsonToken.StartObject)
                {
                    return false;
                }

                var loaded = JObject.Load(reader, LoadSettings);
                if (reader.Read())
                {
                    return false;
                }

                jsonObject = loaded;
                return true;
            }
            catch (Exception ex)
            {
                Log.Debug(ex, "EventBridgeV2 payload is not a single JSON object. Not injecting into it.");
                return false;
            }
        }

        private static bool TryWriteCarrier(JObject jsonObject, string carrier, [NotNullWhen(true)] out string? updatedJson)
        {
            updatedJson = null;
            if (jsonObject.Property(DatadogKey, StringComparison.Ordinal) is { } existing && existing.Value.Type != JTokenType.String)
            {
                // A non-string datadog value belongs to the customer
                return false;
            }

            jsonObject[DatadogKey] = carrier;
            updatedJson = JsonHelper.TokenToString(jsonObject, Formatting.None);
            return true;
        }

        private static bool TryReadJsonObject(MemoryStream? data, [NotNullWhen(true)] out JObject? jsonObject)
        {
            jsonObject = null;

            // Only rewrite streams positioned at the start, so the bytes the SDK sends stay unambiguous
            if (data is null || data.Position != 0)
            {
                return false;
            }

            try
            {
                return TryParseJsonObject(StrictUtf8.GetString(data.ToArray()), out jsonObject);
            }
            catch (ArgumentException)
            {
                // Invalid UTF-8 (DecoderFallbackException derives from ArgumentException)
                return false;
            }
        }

        private static bool TryGetUtf8Bytes(string value, [NotNullWhen(true)] out byte[]? bytes)
        {
            try
            {
                bytes = StrictUtf8.GetBytes(value);
                return true;
            }
            catch (ArgumentException)
            {
                // EncoderFallbackException (for example, a lone surrogate) derives from ArgumentException
                bytes = null;
                return false;
            }
        }

        private static bool IsJsonContentType(object? systemMetadata)
            => systemMetadata.TryDuckCast<IPutRawEventsSystemMetadata>(out var metadata)
            && string.Equals(metadata.ContentType, JsonContentType, StringComparison.Ordinal);

        private static long GetMetadataByteCount(Dictionary<string, string>? metadata, string? carrier)
        {
            long size = 0;
            if (metadata is not null)
            {
                foreach (var pair in metadata)
                {
                    if (carrier is not null && pair.Key == DatadogKey)
                    {
                        continue;
                    }

                    size += GetByteCount(pair.Key) + GetByteCount(pair.Value);
                }
            }

            if (carrier is not null)
            {
                size += GetByteCount(DatadogKey) + GetByteCount(carrier);
            }

            return size;
        }

        private static long GetResourcesByteCount(IList? resources)
        {
            long size = 0;
            if (resources is not null)
            {
                foreach (var resource in resources)
                {
                    if (resource is string value)
                    {
                        size += GetByteCount(value);
                    }
                }
            }

            return size;
        }

        private static int GetByteCount(string? value) => value is null ? 0 : Encoding.UTF8.GetByteCount(value);
    }
}
