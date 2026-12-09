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
using Datadog.Trace.DuckTyping;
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

        private const string JsonContentType = "application/json";

        private static readonly IDatadogLogger Log = DatadogLogging.GetLoggerFor(typeof(ContextPropagation));
        private static readonly UTF8Encoding StrictUtf8 = new(encoderShouldEmitUTF8Identifier: false, throwOnInvalidBytes: true);
        private static readonly JsonLoadSettings LoadSettings = new() { DuplicatePropertyNameHandling = DuplicatePropertyNameHandling.Error };

        public static void InjectIntoPutEvents<TRequest>(Tracer tracer, TRequest request, PropagationContext context)
            where TRequest : IAmazonEventBridgeV2PutRequest
        {
            try
            {
                // Inject even when the request uses CONTENT_BASED deduplication. The carrier changes on every call,
                // so EventBridge no longer deduplicates retries of the same event. Customers who rely on it can
                // turn injection off with DD_TRACE_EVENTBRIDGEV2_INJECT_DATADOG_ATTRIBUTE_ENABLED=false.
                var entries = request.Entries;
                if (!tracer.Settings.AwsEventBridgeV2InjectDatadogAttributeEnabled || entries is not { Count: > 0 })
                {
                    return;
                }

                var duckEntries = new IPutEventsRequestEntry[entries.Count];
                var updatedDetails = new string?[entries.Count];
                long totalSize = 0;

                for (var i = 0; i < entries.Count; i++)
                {
                    if (!entries[i].TryDuckCast<IPutEventsRequestEntry>(out var entry))
                    {
                        // The request size can't be computed, so leave the whole request unchanged
                        return;
                    }

                    duckEntries[i] = entry;
                    var detail = entry.Detail;
                    var json = StringUtil.IsNullOrWhiteSpace(detail) ? "{}" : detail;
                    if (TryInjectIntoJsonObject(json, CreateCarrier(tracer, context, request.EventBusArn), out var updatedDetail))
                    {
                        updatedDetails[i] = updatedDetail;
                    }

                    totalSize += GetByteCount(entry.Source)
                               + GetByteCount(entry.DetailType)
                               + GetByteCount(updatedDetails[i] ?? detail)
                               + GetResourcesByteCount(entry.Resources);
                }

                if (totalSize >= MaxRequestSizeBytes)
                {
                    Log.Debug("EventBridgeV2 PutEvents request would be {Size} bytes after injection. Not injecting trace context.", totalSize);
                    return;
                }

                for (var i = 0; i < duckEntries.Length; i++)
                {
                    if (updatedDetails[i] is { } updatedDetail)
                    {
                        duckEntries[i].Detail = updatedDetail;
                    }
                }
            }
            catch (Exception ex)
            {
                Log.Debug(ex, "Error injecting trace context into EventBridgeV2 PutEvents request.");
            }
        }

        public static void InjectIntoPutRawEvents<TRequest>(Tracer tracer, TRequest request, PropagationContext context)
            where TRequest : IAmazonEventBridgeV2PutRequest
        {
            try
            {
                // Inject even when the request uses CONTENT_BASED deduplication. The carrier changes on every call,
                // so EventBridge no longer deduplicates retries of the same event. Customers who rely on it can
                // turn injection off with DD_TRACE_EVENTBRIDGEV2_INJECT_DATADOG_ATTRIBUTE_ENABLED=false.
                var entries = request.Entries;
                if (!tracer.Settings.AwsEventBridgeV2InjectDatadogAttributeEnabled || entries is not { Count: > 0 })
                {
                    return;
                }

                var duckEntries = new IPutRawEventsRequestEntry[entries.Count];
                var updatedData = new byte[]?[entries.Count];
                var metadataCarriers = new string?[entries.Count];
                long totalSize = 0;

                for (var i = 0; i < entries.Count; i++)
                {
                    if (!entries[i].TryDuckCast<IPutRawEventsRequestEntry>(out var entry))
                    {
                        // The request size can't be computed, so leave the whole request unchanged
                        return;
                    }

                    duckEntries[i] = entry;
                    var data = entry.Data;
                    var carrier = CreateCarrier(tracer, context, request.EventBusArn);
                    if (IsJsonContentType(entry.SystemMetadata) && TryInjectIntoData(data, carrier, out var newData))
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

                if (totalSize >= MaxRequestSizeBytes)
                {
                    Log.Debug("EventBridgeV2 PutRawEvents request would be {Size} bytes after injection. Not injecting trace context.", totalSize);
                    return;
                }

                for (var i = 0; i < duckEntries.Length; i++)
                {
                    var entry = duckEntries[i];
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

                var jsonObject = JObject.Load(reader, LoadSettings);
                if (reader.Read())
                {
                    return false;
                }

                if (jsonObject.Property(DatadogKey, StringComparison.Ordinal) is { } existing && existing.Value.Type != JTokenType.String)
                {
                    // A non-string datadog value belongs to the customer
                    return false;
                }

                jsonObject[DatadogKey] = carrier;
                updatedJson = JsonHelper.TokenToString(jsonObject, Formatting.None);
                return true;
            }
            catch (Exception ex)
            {
                Log.Debug(ex, "EventBridgeV2 payload is not a single JSON object. Not injecting into it.");
                return false;
            }
        }

        private static bool TryInjectIntoData(MemoryStream? data, string carrier, [NotNullWhen(true)] out byte[]? updatedData)
        {
            updatedData = null;

            // Only rewrite streams positioned at the start, so the bytes the SDK sends stay unambiguous
            if (data is null || data.Position != 0)
            {
                return false;
            }

            try
            {
                var json = StrictUtf8.GetString(data.ToArray());
                if (!TryInjectIntoJsonObject(json, carrier, out var updatedJson))
                {
                    return false;
                }

                updatedData = StrictUtf8.GetBytes(updatedJson);
                return true;
            }
            catch (ArgumentException)
            {
                // Invalid UTF-8 (DecoderFallbackException and EncoderFallbackException both derive from ArgumentException)
                return false;
            }
        }

        private static string CreateCarrier(Tracer tracer, PropagationContext context, string? eventBusArn)
            => EventBridgeCarrier.Serialize(EventBridgeCarrier.Create(tracer, context, eventBusArn));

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
