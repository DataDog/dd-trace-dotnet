// <copyright file="OtlpTracesJsonSerializer.cs" company="Datadog">
// Unless explicitly stated otherwise all files in this repository are licensed under the Apache 2 License.
// This product includes software developed at Datadog (https://www.datadoghq.com/). Copyright 2017 Datadog, Inc.
// </copyright>

using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Text;
using Datadog.Trace.Agent;
using Datadog.Trace.Agent.MessagePack;
using Datadog.Trace.OpenTelemetry.Common;
using Datadog.Trace.Propagators;
using Datadog.Trace.Util;
using Datadog.Trace.Vendors.MessagePack;
using Datadog.Trace.Vendors.Newtonsoft.Json;

#nullable enable

namespace Datadog.Trace.OpenTelemetry.Traces;

/// <summary>
/// OTLP JSON serializer that creates UTF-8 JSON payloads
/// compliant with the OpenTelemetry ExportTracesServiceRequest schema.
/// See: https://github.com/open-telemetry/opentelemetry-proto/blob/main/opentelemetry/proto/trace/v1/trace.proto
/// </summary>
internal sealed class OtlpTracesJsonSerializer : ISpanBufferSerializer
{
    internal const int SpanAttributeCountLimit = 128;
    internal const int EventCountLimit = 128;
    internal const int LinkCountLimit = 128;
    internal const int AttributePerEventCountLimit = 128;
    internal const int AttributePerLinkCountLimit = 128;

    // Closes one ResourceSpans: the repeated Span spans field, the ScopeSpans message,
    // the repeated ScopeSpans field and the ResourceSpans message.
    private const string ClosingResourceSpans = "]}]}";

    // Closes the payload: the current ResourceSpans, the repeated ResourceSpans field
    // and the ExportTraceServiceRequest message. Built from ClosingResourceSpans so the two can't drift.
    private const string ClosingTraces = ClosingResourceSpans + "]}";

    private static readonly byte[] ClosingTracesBytes = Encoding.UTF8.GetBytes(ClosingTraces);

    // The ResourceSpans opened in the current payload.
    private readonly OtlpResourceSpansGroups _resourceSpansGroups = new();

    public int HeaderSize => 0;

    // FinishBody appends the closing brackets, so every write reserves room for them
    public int TrailerSize => ClosingTracesBytes.Length;

    internal static void WriteSpanEvent(JsonTextWriter writer, Datadog.Trace.SpanEvent evt)
    {
        writer.WriteStartObject();

        // timeUnixNano - string representation of uint64
        writer.WritePropertyName("timeUnixNano");
        writer.WriteValue(evt.Timestamp.ToUnixTimeNanoseconds().ToStringInvariant());

        // name
        writer.WritePropertyName("name");
        writer.WriteValue(evt.Name);

        // attributes (optional)
        int droppedAttributesCount = 0;
        if (evt.Attributes != null && evt.Attributes.Count > 0)
        {
            writer.WritePropertyName("attributes");
            droppedAttributesCount = WriteKeyValueArrayWithLimit(writer, evt.Attributes, AttributePerEventCountLimit);
        }

        // droppedAttributesCount (optional)
        if (droppedAttributesCount > 0)
        {
            writer.WritePropertyName("droppedAttributesCount");
            writer.WriteValue(droppedAttributesCount);
        }

        writer.WriteEndObject();
    }

    internal static void WriteSpanLink(JsonTextWriter writer, Datadog.Trace.SpanLink link)
    {
        writer.WriteStartObject();

        // traceId - encoded as hex string in JSON
        writer.WritePropertyName("traceId");
        writer.WriteValue(link.Context.RawTraceId);

        // spanId - encoded as hex string in JSON
        writer.WritePropertyName("spanId");
        writer.WriteValue(link.Context.RawSpanId);

        // traceState (optional)
        if (link.Context.IsRemote)
        {
            writer.WritePropertyName("traceState");
            writer.WriteValue(W3CTraceContextPropagator.CreateTraceStateHeader(link.Context));
        }

        // attributes (optional)
        int droppedAttributesCount = 0;
        if (link.Attributes != null && link.Attributes.Count > 0)
        {
            writer.WritePropertyName("attributes");
            droppedAttributesCount = WriteKeyValueArrayWithLimit(writer, link.Attributes, AttributePerLinkCountLimit);
        }

        // droppedAttributesCount (optional)
        if (droppedAttributesCount > 0)
        {
            writer.WritePropertyName("droppedAttributesCount");
            writer.WriteValue(droppedAttributesCount);
        }

        // flags (optional)
        var samplingPriority = link.Context.TraceContext?.SamplingPriority ?? link.Context.SamplingPriority;
        var traceFlags = samplingPriority switch
        {
            null => 0u, // not set
            > 0 => 1u + (1u << 31), // keep
            <= 0 => 1u << 31, // drop
        };
        if (traceFlags > 0)
        {
            writer.WritePropertyName("flags");
            writer.WriteValue(traceFlags);
        }

        writer.WriteEndObject();
    }

    internal static void WriteSpanStatus(JsonTextWriter writer, StatusCode statusCode, string? errorMsg)
    {
        writer.WriteStartObject();

        // message (optional)
        if (!string.IsNullOrEmpty(errorMsg))
        {
            writer.WritePropertyName("message");
            writer.WriteValue(errorMsg);
        }

        // code (optional, default is STATUS_CODE_UNSET)
        if (statusCode != StatusCode.Unset)
        {
            writer.WritePropertyName("code");
            writer.WriteValue((int)statusCode);
        }

        writer.WriteEndObject();
    }

    internal static void WriteResource(JsonTextWriter writer, in TraceChunkModel traceChunk, OtlpResourceGlobalTags? resourceGlobalTags = null)
    {
        static Action<KeyValue> WriteKeyValue(JsonTextWriter writer)
            => keyValue => OtlpTracesJsonSerializer.WriteKeyValue(writer, keyValue);

        writer.WriteStartObject();

        // attributes (optional)
        int droppedAttributesCount = 0;

        writer.WritePropertyName("attributes");
        writer.WriteStartArray();

        OtlpMapper.EmitResourceAttributesFromTraceChunk(in traceChunk, WriteKeyValue(writer), resourceGlobalTags);

        writer.WriteEndArray();

        // droppedAttributesCount (optional)
        if (droppedAttributesCount > 0)
        {
            writer.WritePropertyName("droppedAttributesCount");
            writer.WriteValue(droppedAttributesCount);
        }

        writer.WriteEndObject();
    }

    // TODO: Emit an instrumentation scope
    /*
    internal static void WriteInstrumentationScope(JsonTextWriter writer, InstrumentationScope scope)
    {
        writer.WriteStartObject();

        // name
        writer.WritePropertyName("name");
        writer.WriteValue(scope.Name);

        // version (optional)
        if (!string.IsNullOrEmpty(scope.Version))
        {
            writer.WritePropertyName("version");
            writer.WriteValue(scope.Version);
        }

        // attributes (optional)
        if (scope.Attributes != null && scope.Attributes.Count > 0)
        {
            writer.WritePropertyName("attributes");
            WriteKeyValueArray(writer, scope.Attributes);
        }

        // droppedAttributesCount (optional)
        if (scope.DroppedAttributesCount > 0)
        {
            writer.WritePropertyName("droppedAttributesCount");
            writer.WriteValue(scope.DroppedAttributesCount);
        }

        writer.WriteEndObject();
    }
    */

    internal static void WriteKeyValueArray(JsonTextWriter writer, IReadOnlyList<KeyValue> keyValues)
    {
        writer.WriteStartArray();

        foreach (var kv in keyValues)
        {
            WriteKeyValue(writer, kv);
        }

        writer.WriteEndArray();
    }

    internal static void WriteKeyValueArray(JsonTextWriter writer, IEnumerable<KeyValuePair<string, string>> keyValues)
    {
        writer.WriteStartArray();

        foreach (var kv in keyValues)
        {
            WriteKeyValue(writer, new KeyValue(kv.Key, kv.Value));
        }

        writer.WriteEndArray();
    }

    private static int WriteKeyValueArrayWithLimit(JsonTextWriter writer, IEnumerable<KeyValuePair<string, object>> keyValues, int limit)
    {
        var count = 0;
        var droppedCount = 0;
        writer.WriteStartArray();

        foreach (var kv in keyValues)
        {
            if (count < limit)
            {
                WriteKeyValue(writer, new KeyValue(kv.Key, kv.Value));
                count++;
            }
            else
            {
                droppedCount++;
            }
        }

        writer.WriteEndArray();
        return droppedCount;
    }

    private static int WriteKeyValueArrayWithLimit(JsonTextWriter writer, IEnumerable<KeyValuePair<string, string>> keyValues, int limit)
    {
        var count = 0;
        var droppedCount = 0;
        writer.WriteStartArray();

        foreach (var kv in keyValues)
        {
            if (count < limit)
            {
                WriteKeyValue(writer, new KeyValue(kv.Key, kv.Value));
                count++;
            }
            else
            {
                droppedCount++;
            }
        }

        writer.WriteEndArray();
        return droppedCount;
    }

    internal static void WriteKeyValue(JsonTextWriter writer, KeyValue keyValue)
    {
        writer.WriteStartObject();

        writer.WritePropertyName("key");
        writer.WriteValue(keyValue.Key);

        writer.WritePropertyName("value");
        WriteAnyValue(writer, keyValue.Value);

        writer.WriteEndObject();
    }

    // `expandArrays` is false when called per element from WriteArrayAnyValue, routing byte[] / Array
    // to the stringify default — caps recursion depth at 1, matching OTel SDK's TagWriter.WriteToArrayTypeChecked.
    // https://github.com/open-telemetry/opentelemetry-dotnet/blob/main/src/Shared/TagWriter/TagWriter.cs
    internal static void WriteAnyValue(JsonTextWriter writer, object? value, bool expandArrays = true)
    {
        writer.WriteStartObject();

        if (value == null)
        {
            // Empty AnyValue
            writer.WriteEndObject();
            return;
        }

        switch (value)
        {
            case string stringValue:
                writer.WritePropertyName("stringValue");
                writer.WriteValue(stringValue);
                break;

            case bool boolValue:
                writer.WritePropertyName("boolValue");
                writer.WriteValue(boolValue);
                break;

            case int intValue:
                writer.WritePropertyName("intValue");
                writer.WriteValue(IntStringCache.ToInvariantString(intValue));
                break;

            case byte:
            case sbyte:
            case short:
            case ushort:
            case uint:
            case long:
                writer.WritePropertyName("intValue");
                writer.WriteValue(Convert.ToString(value, CultureInfo.InvariantCulture));
                break;

            case double doubleValue:
                writer.WritePropertyName("doubleValue");
                writer.WriteValue(doubleValue);
                break;

            case float floatValue:
                writer.WritePropertyName("doubleValue");
                writer.WriteValue(floatValue);
                break;

            case byte[] bytesValue when expandArrays:
                writer.WritePropertyName("bytesValue");
                writer.WriteValue(Convert.ToBase64String(bytesValue));
                break;

            case Array array when expandArrays:
                writer.WritePropertyName("arrayValue");
                WriteArrayAnyValue(writer, array);
                break;

            default:
                // ulong (overflows long), decimal (precision loss), char, nint/nuint, and unknown
                // types stringify here — plus Array / byte[] when expandArrays is false.
                writer.WritePropertyName("stringValue");
                writer.WriteValue(Convert.ToString(value, CultureInfo.InvariantCulture));
                break;
        }

        writer.WriteEndObject();
    }

    private static void WriteArrayAnyValue(JsonTextWriter writer, Array array)
    {
        writer.WriteStartObject();
        writer.WritePropertyName("values");

        writer.WriteStartArray();
        foreach (var item in array)
        {
            WriteAnyValue(writer, item, expandArrays: false);
        }

        writer.WriteEndArray();

        writer.WriteEndObject();
    }

    private static string GetStatusCodeString(StatusCode code)
    {
        return code switch
        {
            StatusCode.Unset => "STATUS_CODE_UNSET",
            StatusCode.Ok => "STATUS_CODE_OK",
            StatusCode.Error => "STATUS_CODE_ERROR",
            _ => "STATUS_CODE_UNSET"
        };
    }

    internal void ExportTraceServiceRequest(JsonTextWriter writer, in TraceChunkModel traceChunk, OtlpResourceGlobalTags? resourceGlobalTags = null)
    {
        writer.WriteStartObject();

        writer.WritePropertyName("resourceSpans");
        writer.WriteStartArray();

        WriteResourceSpans(writer, in traceChunk, resourceGlobalTags);

        // Unclosed repeated ResourceSpans field
        // Unclosed ExportTraceServiceRequest message
    }

    private void WriteResourceSpans(JsonTextWriter writer, in TraceChunkModel traceChunk, OtlpResourceGlobalTags? resourceGlobalTags = null)
    {
        writer.WriteStartObject();
        writer.WritePropertyName("resource");
        WriteResource(writer, in traceChunk, resourceGlobalTags);

        // if (!string.IsNullOrEmpty(resourceSpans.SchemaUrl))
        // {
        //     writer.WritePropertyName("schema_url");
        //     writer.WriteValue(resourceSpans.SchemaUrl);
        // }

        // Note: Since the Datadog tracer only allows one Instrumentation Scope, we collapse them all for now
        // TODO: Allow individual scopes by name/version
        writer.WritePropertyName("scopeSpans");
        writer.WriteStartArray();

        WriteScopeSpans(writer, in traceChunk);

        // Unclosed repeated ScopeSpans spans field
        // Unclosed ResourceSpans message
    }

    internal void WriteScopeSpans(JsonTextWriter writer, in TraceChunkModel traceChunk)
    {
        writer.WriteStartObject();

        // if (scopeSpans.Scope.HasValue)
        // {
        //     writer.WritePropertyName("scope");
        //     WriteInstrumentationScope(writer, scopeSpans.Scope.Value);
        // }

        // if (!string.IsNullOrEmpty(scopeSpans.SchemaUrl))
        // {
        //     writer.WritePropertyName("schema_url");
        //     writer.WriteValue(scopeSpans.SchemaUrl);
        // }

        writer.WritePropertyName("spans");
        writer.WriteStartArray();

        // Unclosed repeated Span spans field
        // Unclosed ScopeSpans message
    }

    internal void WriteSpans(JsonTextWriter writer, in TraceChunkModel traceChunk, bool emitStartingComma, OtlpResourceGlobalTags? resourceGlobalTags = null)
    {
        var otelTraceStateHeader = traceChunk.SpanCount > 0 ? traceChunk.GetSpanModel(0).Span.Context.OtelTraceState?.ToHeaderString() : null;
        var otlpTraceState = otelTraceStateHeader is null ? null : "ot=" + otelTraceStateHeader;

        for (var i = 0; i < traceChunk.SpanCount; i++)
        {
            // If we are emitting a starting comma, then our JSON writer is re-entrant and the state is not
            // synchronized to the fact that we're in the `spans` array
            if (emitStartingComma)
            {
                writer.WriteRaw(",");
            }

            // when serializing each span, we need additional information that is not
            // available in the span object itself, like its position in the trace chunk
            // or if its parent can also be found in the same chunk, so we use SpanModel
            // to pass that information to the serializer
            var spanModel = traceChunk.GetSpanModel(i);
            WriteSpan(writer, spanModel, otlpTraceState, resourceGlobalTags);
        }
    }

    internal void WriteSpan(JsonTextWriter writer, SpanModel spanModel, string? otlpTraceState, OtlpResourceGlobalTags? resourceGlobalTags = null)
    {
        static Action<KeyValue> WriteKeyValue(JsonTextWriter writer)
            => keyValue => OtlpTracesJsonSerializer.WriteKeyValue(writer, keyValue);

        writer.WriteStartObject();

        // traceId (required) - encoded as hex string in JSON
        writer.WritePropertyName("traceId");
        writer.WriteValue(spanModel.Span.Context.RawTraceId);

        // spanId (required) - encoded as hex string in JSON
        writer.WritePropertyName("spanId");
        writer.WriteValue(spanModel.Span.Context.RawSpanId);

        // traceState (optional)
        if (otlpTraceState is not null)
        {
            writer.WritePropertyName("traceState");
            writer.WriteValue(otlpTraceState);
        }

        // parentSpanId (optional) - encoded as hex string in JSON
        if (spanModel.Span.Context.ParentId is ulong parentId && parentId > 0)
        {
            writer.WritePropertyName("parentSpanId");
            writer.WriteValue(HexString.ToHexString(parentId));
        }

        // flags (optional)
        // Local spans carry the sampling decision on the trace chunk, not on their own context.
        if ((spanModel.TraceChunk.SamplingPriority ?? spanModel.Span.Context.SamplingPriority) is int samplingPriority)
        {
            writer.WritePropertyName("flags");
            writer.WriteValue(SamplingPriorityValues.IsKeep(samplingPriority) ? 1 : 0);
        }

        // name (required)
        writer.WritePropertyName("name");
        writer.WriteValue(spanModel.Span.ResourceName);

        // kind (optional, default should be SPAN_KIND_UNSPECIFIED but we use SPAN_KIND_INTERNAL instead)
        var spanKind = spanModel.Span.GetTag(Tags.SpanKind) switch
        {
            SpanKinds.Server => SpanKind.Server,
            SpanKinds.Client => SpanKind.Client,
            SpanKinds.Producer => SpanKind.Producer,
            SpanKinds.Consumer => SpanKind.Consumer,
            _ => SpanKind.Internal,
        };
        writer.WritePropertyName("kind");
        writer.WriteValue((int)spanKind);

        // startTimeUnixNano (required) - string representation of uint64
        writer.WritePropertyName("startTimeUnixNano");
        writer.WriteValue(spanModel.Span.StartTime.ToUnixTimeNanoseconds().ToStringInvariant());

        // endTimeUnixNano (required) - string representation of uint64
        writer.WritePropertyName("endTimeUnixNano");
        writer.WriteValue((spanModel.Span.StartTime + spanModel.Span.Duration).ToUnixTimeNanoseconds().ToStringInvariant());

        // attributes (optional)
        // TODO: Actually implement
        int droppedAttributesCount = 0;
        writer.WritePropertyName("attributes");
        writer.WriteStartArray();
        droppedAttributesCount = OtlpMapper.EmitAttributesFromSpan(WriteKeyValue(writer), in spanModel, SpanAttributeCountLimit, resourceGlobalTags);
        writer.WriteEndArray();

        // droppedAttributesCount (optional)
        if (droppedAttributesCount > 0)
        {
            writer.WritePropertyName("droppedAttributesCount");
            writer.WriteValue(droppedAttributesCount);
        }

        // events (optional)
        int droppedEventCount = 0;
        if (spanModel.Span.SpanEvents is { Count: > 0 } events)
        {
            writer.WritePropertyName("events");
            writer.WriteStartArray();

            if (events is List<SpanEvent> eventList)
            {
                int eventCount = 0;
                foreach (var evt in eventList)
                {
                    if (eventCount < EventCountLimit)
                    {
                        WriteSpanEvent(writer, evt);
                        eventCount++;
                    }
                    else
                    {
                        droppedEventCount++;
                    }
                }
            }
            else
            {
                int eventCount = 0;
                foreach (var evt in events)
                {
                    if (eventCount < EventCountLimit)
                    {
                        WriteSpanEvent(writer, evt);
                        eventCount++;
                    }
                    else
                    {
                        droppedEventCount++;
                    }
                }
            }

            writer.WriteEndArray();
        }

        // droppedEventsCount (optional)
        if (droppedEventCount > 0)
        {
            writer.WritePropertyName("droppedEventsCount");
            writer.WriteValue(droppedEventCount);
        }

        // links (optional)
        int linkCount = 0;
        int droppedLinkCount = 0;
        if (spanModel.Span.SpanLinks != null && spanModel.Span.SpanLinks.Count > 0)
        {
            writer.WritePropertyName("links");
            writer.WriteStartArray();

            foreach (var link in spanModel.Span.SpanLinks)
            {
                if (linkCount < LinkCountLimit)
                {
                    WriteSpanLink(writer, link);
                    linkCount++;
                }
                else
                {
                    droppedLinkCount++;
                }
            }

            writer.WriteEndArray();
        }

        // droppedLinksCount (optional)
        if (droppedLinkCount > 0)
        {
            writer.WritePropertyName("droppedLinksCount");
            writer.WriteValue(droppedLinkCount);
        }

        // status (optional)
        StatusCode? statusCode = spanModel.Span.GetTag("otel.status_code") switch
        {
            "STATUS_CODE_OK" => StatusCode.Ok,
            "STATUS_CODE_ERROR" => StatusCode.Error,
            _ => spanModel.Span.Error ? StatusCode.Error : null,
        };
        if (statusCode is not null)
        {
            writer.WritePropertyName("status");
            WriteSpanStatus(writer, statusCode.Value, spanModel.Span.GetTag(Tags.ErrorMsg));
        }

        writer.WriteEndObject();
    }

    public int SerializeSpans(ref byte[] bytes, int temporaryBufferOffset, TraceChunkModel traceChunk, int spanBufferOffset, int maxSize)
    {
        return SerializeSpans(ref bytes, temporaryBufferOffset, in traceChunk, spanBufferOffset, maxSize);
    }

    public void WriteHeader(ref byte[] bytes, int offset, int traceCount)
    {
        // No-op for JSON serialization
        return;
    }

    public int FinishBody(ref byte[] bytes, int offset, int maxSize)
    {
        // Reset for next flush cycle (same serializer instance can be reused on the same buffer).
        _resourceSpansGroups.Clear();

        // If no spans were written, there's nothing to do
        if (offset == HeaderSize)
        {
            return 0;
        }

        // jsonWriter.WriteEndArray(); // close repeated Span spans field
        // jsonWriter.WriteEndObject(); // Close ScopeSpans message
        // jsonWriter.WriteEndArray(); // close repeated ScopeSpans field
        // jsonWriter.WriteEndObject(); // Close ResourceSpans message
        // jsonWriter.WriteEndArray(); // Close repeated ResourceSpans field
        // jsonWriter.WriteEndObject(); // Close ExportTraceServiceRequest message
        ReadOnlySpan<byte> closingBytes = ClosingTracesBytes;

        // Get the length of the written JSON
        var length = closingBytes.Length;

        if (length + offset - HeaderSize >= maxSize)
        {
            // We've already reached the maximum size, give up
            return 0;
        }

        // Ensure the target buffer has enough space
        MessagePackBinary.EnsureCapacity(ref bytes, offset, length);
        closingBytes.CopyTo(bytes.AsSpan(offset, length));
        return length;
    }

    /// <summary>
    /// Serializes the input trace chunks to a UTF-8 JSON byte array following the OTLP JSON encoding specification.
    /// The JSON format follows the official OTLP specification with proper encoding:
    /// - Byte arrays (traceId, spanId) are encoded as lowercase hex strings
    /// - uint64 values (timestamps) are encoded as strings
    /// - Enum values use their integer values (e.g., "SPAN_KIND_SERVER" is encoded as 2)
    /// - Field names use camelCase (e.g., "resourceSpans", "startTimeUnixNano")
    ///
    /// Note: This method is stateful. The first time a trace chunk is serialized (the provided offset is the same as the header size),
    /// the method will write the enclosing ResourceSpans and ScopeSpans message and then write the spans into the `repeated Span spans` field.
    /// Subsequent calls to the method will only append to the `repeated Span spans` field, unless the trace chunk
    /// produces different resource attributes (see <see cref="OtlpResourceIdentity"/>), in which case the current
    /// ResourceSpans message is closed and a new one is opened.
    /// </summary>
    /// <param name="bytes">The temporary byte buffer</param>
    /// <param name="temporaryBufferOffset">The offset of the temporary byte buffer</param>
    /// <param name="traceChunk">The trace chunk to serialize</param>
    /// <param name="spanBufferOffset">The offset of the overall span buffer</param>
    /// <param name="maxSize">Maximum allowed size of the trace chunk</param>
    /// <returns>UTF-8 encoded JSON byte array</returns>
    internal int SerializeSpans(ref byte[] bytes, int temporaryBufferOffset, in TraceChunkModel traceChunk, int spanBufferOffset, int maxSize)
    {
        using var memoryStream = new MemoryStream();
        using var streamWriter = new StreamWriter(memoryStream, EncodingHelpers.Utf8NoBom, bufferSize: 4096, leaveOpen: true);
        using var jsonWriter = new JsonTextWriter(streamWriter)
        {
            CloseOutput = false
        };

        // Open a new ResourceSpans when this chunk's resource differs from the current one (see OtlpResourceSpansGroups).
        // The first chunk of a payload always opens one.
        var resourceGlobalTags = OtlpResourceGlobalTags.FromTraceChunk(in traceChunk);
        var newResource = _resourceSpansGroups.GetNewResource(in traceChunk, resourceGlobalTags, spanBufferOffset);

        // This implementation assumes that there is at least one span in the trace chunk
        if (spanBufferOffset == HeaderSize)
        {
            ExportTraceServiceRequest(jsonWriter, in traceChunk, resourceGlobalTags);
            WriteSpans(jsonWriter, in traceChunk, emitStartingComma: false, resourceGlobalTags);
        }
        else if (newResource is not null)
        {
            // Close the previous ResourceSpans, then open a new ResourceSpans.
            // The JSON writer is re-entrant and its state is not synchronized to the fact that we're
            // in the `resourceSpans` array, so the separators are written raw.
            jsonWriter.WriteRaw(ClosingResourceSpans + ",");
            WriteResourceSpans(jsonWriter, in traceChunk, resourceGlobalTags);
            WriteSpans(jsonWriter, in traceChunk, emitStartingComma: false, resourceGlobalTags);
        }
        else
        {
            WriteSpans(jsonWriter, in traceChunk, emitStartingComma: true, resourceGlobalTags);
        }

        jsonWriter.Flush();
        streamWriter.Flush();
        memoryStream.Flush();

        // Get the length of the written JSON
        var length = (int)memoryStream.Position;

        if (length - temporaryBufferOffset >= maxSize)
        {
            // We've already reached the maximum size, give up
            return 0;
        }

        // Ensure the target buffer has enough space
        MessagePackBinary.EnsureCapacity(ref bytes, temporaryBufferOffset, length);

        // Copy the internal buffer to the target buffer
        // MemoryStream.GetBuffer() returns the internal buffer without copying
        var buffer = memoryStream.GetBuffer();
        Array.Copy(buffer, 0, bytes, temporaryBufferOffset, length);

        // Only record the group once the chunk serialized successfully.
        if (newResource is not null)
        {
            _resourceSpansGroups.Add(new OtlpResourceSpansGroups.Group(spanBufferOffset, newResource));
        }

        return length;
    }
}
