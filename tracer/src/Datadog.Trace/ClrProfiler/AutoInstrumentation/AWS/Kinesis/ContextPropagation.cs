// <copyright file="ContextPropagation.cs" company="Datadog">
// Unless explicitly stated otherwise all files in this repository are licensed under the Apache 2 License.
// This product includes software developed at Datadog (https://www.datadoghq.com/). Copyright 2017 Datadog, Inc.
// </copyright>

#nullable enable

using System;
using System.Collections.Generic;
using System.IO;
using System.Text;
using Datadog.Trace.DataStreamsMonitoring;
using Datadog.Trace.DuckTyping;
using Datadog.Trace.Headers;
using Datadog.Trace.Logging;
using Datadog.Trace.Propagators;
using Datadog.Trace.SourceGenerators;
using Datadog.Trace.Util;
using Datadog.Trace.Util.Json;
using Datadog.Trace.Vendors.Newtonsoft.Json;

namespace Datadog.Trace.ClrProfiler.AutoInstrumentation.AWS.Kinesis
{
    internal static class ContextPropagation
    {
        private const string KinesisKey = "_datadog";
        private const int MaxKinesisDataSize = 1024 * 1024; // 1MB
        private const int MaxDsmHeaderSize = 34;
        private const int MaxPutRecordsRequestSize = 10 * 1024 * 1024;
        private static readonly IDatadogLogger Log = DatadogLogging.GetLoggerFor(typeof(ContextPropagation));

        internal enum DataShape
        {
            NotAnObject,
            Spliceable,
            NeedsFullParse,
        }

        public static void InjectTraceIntoRecords<TRecordsRequest>(Tracer tracer, TRecordsRequest request, Scope? scope, string? streamName)
            where TRecordsRequest : IContainsRecords
        {
            if (request.Records is not { Count: > 0 } records)
            {
                return;
            }

            try
            {
                var partitionKeySizes = new int[records.Count];
                long requestSize = 0;
                for (var i = 0; i < records.Count; i++)
                {
                    if (records[i] is { } entry)
                    {
                        partitionKeySizes[i] = GetPartitionKeySize(entry);
                        requestSize += (entry.DuckCast<IContainsData>().Data?.Length ?? 0) + partitionKeySizes[i];
                    }
                }

                var carriers = new CarrierCache();
                for (var i = 0; i < records.Count; i++)
                {
                    if (records[i]?.DuckCast<IContainsData>() is not { } record)
                    {
                        continue;
                    }

                    var originalData = record.Data;
                    var originalPosition = originalData?.Position ?? 0;
                    var originalLength = originalData?.Length ?? 0;

                    InjectTraceIntoData(tracer, record, scope, streamName, carriers, partitionKeySizes[i]);

                    var growth = (record.Data?.Length ?? 0) - originalLength;
                    if (requestSize + growth > MaxPutRecordsRequestSize)
                    {
                        record.Data = originalData;
                        if (originalData is not null)
                        {
                            originalData.Position = originalPosition;
                        }

                        continue;
                    }

                    requestSize += growth;
                }
            }
            catch (Exception)
            {
                Log.Debug("Unable to inject trace context into Kinesis records.");
            }
        }

        private static int GetPartitionKeySize(object record)
        {
            var instance = record is IDuckType { Instance: { } duckInstance } ? duckInstance : record;
            return instance.TryDuckCast<IContainsPartitionKey>(out var keyed) && keyed.PartitionKey is { } partitionKey
                       ? Encoding.UTF8.GetByteCount(partitionKey)
                       : 0;
        }

        public static void InjectTraceIntoData<TRecordRequest>(Tracer tracer, TRecordRequest record, Scope? scope, string? streamName)
            where TRecordRequest : IContainsData
        {
            try
            {
                InjectTraceIntoData(tracer, record, scope, streamName, new CarrierCache(), GetPartitionKeySize(record));
            }
            catch (Exception)
            {
                Log.Debug("Unable to inject trace context into Kinesis record.");
            }
        }

        private static void InjectTraceIntoData<TRecordRequest>(Tracer tracer, TRecordRequest record, Scope? scope, string? streamName, CarrierCache carriers, int partitionKeySize)
            where TRecordRequest : IContainsData
        {
            if (scope is null)
            {
                return;
            }

            var shape = InspectData(record.Data, out var content, out var insertAt);
            var jsonData = shape == DataShape.NeedsFullParse
                               ? ParseDataObject(new MemoryStream(content.Array!, content.Offset, content.Count, writable: false))
                               : null;
            var isNonEmptyObject = shape == DataShape.Spliceable || jsonData?.Count > 0;

            var includePathway = false;
            if (scope.Span.Context != null && !StringUtil.IsNullOrEmpty(streamName))
            {
                var dataStreamsManager = tracer.TracerManager.DataStreamsManager;
                if (dataStreamsManager is { IsEnabled: true })
                {
                    var payloadSize = isNonEmptyObject ? record.Data!.Length : 0;
                    var edgeTags = dataStreamsManager.GetOrCreateEdgeTags(
                        new KinesisEdgeTagCacheKey(streamName, IsConsume: false),
                        static k => new EdgeTags(["direction:out", $"topic:{k.StreamName}", "type:kinesis"]));
                    scope.Span.SetDataStreamsCheckpoint(
                        dataStreamsManager,
                        CheckpointKind.Produce,
                        edgeTags,
                        payloadSizeBytes: payloadSize,
                        timeInQueueMs: 0);

                    // In default mode, we should not inject context if its size is comparable to the message size itself.
                    includePathway = payloadSize != 0 && (!dataStreamsManager.IsInDefaultState || payloadSize > MaxDsmHeaderSize);
                }
            }

            if (!isNonEmptyObject)
            {
                return;
            }

            if (scope.Span.Context is { } context)
            {
                try
                {
                    MemoryStream memoryStreamData;
                    if (shape == DataShape.Spliceable)
                    {
                        memoryStreamData = SpliceContext(content, insertAt, carriers.GetSpliceBytes(tracer, context, includePathway));
                    }
                    else
                    {
                        jsonData![KinesisKey] = carriers.GetCarrier(tracer, context, includePathway);
                        memoryStreamData = DictionaryToMemoryStream(jsonData);
                    }

                    if (memoryStreamData.Length + partitionKeySize > MaxKinesisDataSize)
                    {
                        return;
                    }

                    record.Data = memoryStreamData;
                }
                catch (Exception)
                {
                    Log.Debug("Unable to inject trace context to Kinesis data.");
                }
            }
        }

        [TestingAndPrivateOnly]
        internal static DataShape InspectData(MemoryStream? data, out ArraySegment<byte> content, out int insertAt)
        {
            content = default;
            insertAt = 0;
            if (data is null || data.Length == 0)
            {
                return DataShape.NotAnObject;
            }

            content = data.TryGetBuffer(out var buffer) ? buffer : new ArraySegment<byte>(data.ToArray());
            var bytes = content.Array!;
            var offset = content.Offset;
            var count = content.Count;

            var start = 0;
            if (count >= 3 && bytes[offset] == 0xEF && bytes[offset + 1] == 0xBB && bytes[offset + 2] == 0xBF)
            {
                start = 3;
            }
            else if (count >= 2 && ((bytes[offset] == 0xFE && bytes[offset + 1] == 0xFF) || (bytes[offset] == 0xFF && bytes[offset + 1] == 0xFE)))
            {
                return DataShape.NeedsFullParse;
            }
            else if (count >= 4 && bytes[offset] == 0x00 && bytes[offset + 1] == 0x00 && bytes[offset + 2] == 0xFE && bytes[offset + 3] == 0xFF)
            {
                return DataShape.NeedsFullParse;
            }

            var first = start;
            while (first < count && bytes[offset + first] is 0x20 or 0x09 or 0x0D or 0x0A)
            {
                first++;
            }

            if (first + 1 < count && bytes[offset + first] == (byte)'/' && bytes[offset + first + 1] is (byte)'/' or (byte)'*')
            {
                return DataShape.NeedsFullParse;
            }

            if (first >= count || bytes[offset + first] != (byte)'{')
            {
                return DataShape.NotAnObject;
            }

#if NET6_0_OR_GREATER
            return InspectObject(new ReadOnlySpan<byte>(bytes, offset + start, count - start), start, out insertAt);
#else
            return DataShape.NeedsFullParse;
#endif
        }

#if NET6_0_OR_GREATER
        private static DataShape InspectObject(ReadOnlySpan<byte> json, int start, out int insertAt)
        {
            insertAt = 0;
            try
            {
                var reader = new System.Text.Json.Utf8JsonReader(json);
                if (!reader.Read() || reader.TokenType != System.Text.Json.JsonTokenType.StartObject)
                {
                    return DataShape.NeedsFullParse;
                }

                var objectStart = (int)reader.TokenStartIndex;
                var hasProperties = false;
                while (reader.Read() && reader.TokenType == System.Text.Json.JsonTokenType.PropertyName)
                {
                    if (reader.ValueTextEquals(KinesisKey))
                    {
                        return DataShape.NeedsFullParse;
                    }

                    hasProperties = true;
                    reader.Read();
                    reader.Skip();
                }

                if (reader.TokenType != System.Text.Json.JsonTokenType.EndObject || reader.Read())
                {
                    return DataShape.NeedsFullParse;
                }

                if (!hasProperties)
                {
                    return DataShape.NotAnObject;
                }

                insertAt = start + objectStart + 1;
                return DataShape.Spliceable;
            }
            catch (Exception)
            {
                return DataShape.NeedsFullParse;
            }
        }
#endif

        private static MemoryStream SpliceContext(ArraySegment<byte> content, int insertAt, byte[] carrier)
        {
            var buffer = new byte[content.Count + carrier.Length];
            Buffer.BlockCopy(content.Array!, content.Offset, buffer, 0, insertAt);
            Buffer.BlockCopy(carrier, 0, buffer, insertAt, carrier.Length);
            Buffer.BlockCopy(content.Array!, content.Offset + insertAt, buffer, insertAt + carrier.Length, content.Count - insertAt);
            return new MemoryStream(buffer);
        }

        [TestingAndPrivateOnly]
        internal static Dictionary<string, object>? ParseDataObject(MemoryStream dataStream)
        {
            try
            {
                return MemoryStreamToDictionary(dataStream);
            }
            catch (Exception)
            {
                Log.Debug("Unable to parse Kinesis data. Trace context will not be injected.");
            }

            return null;
        }

        [TestingAndPrivateOnly]
        public static Dictionary<string, object>? MemoryStreamToDictionary(MemoryStream stream)
        {
            // Convert the MemoryStream to a string
            // Default values for StreamReader, but with leaveOpen:true
            using var streamReader = new StreamReader(stream, Encoding.UTF8, detectEncodingFromByteOrderMarks: true,  bufferSize: 1024, leaveOpen: true);
            using var reader = new JsonTextReader(streamReader) { ArrayPool = JsonArrayPool.Shared, DateParseHandling = DateParseHandling.None };
            var serializer = new JsonSerializer { CheckAdditionalContent = true, MetadataPropertyHandling = MetadataPropertyHandling.Ignore };

            // Deserialize the JSON string into a Dictionary<string, object>
            // JSON size doesn't matter because only a small piece is read
            // at a time from the stream.
            return serializer.Deserialize<Dictionary<string, object>>(reader);
        }

        [TestingAndPrivateOnly]
        public static MemoryStream DictionaryToMemoryStream(Dictionary<string, object> dictionary)
        {
            var memoryStream = new MemoryStream();
            using var streamWriter = new StreamWriter(memoryStream, EncodingHelpers.Utf8NoBom, 1024, leaveOpen: true);
            using var writer = new JsonTextWriter(streamWriter) { ArrayPool = JsonArrayPool.Shared };
            var serializer = new JsonSerializer();
            serializer.Serialize(writer, dictionary);
            writer.Flush();

            // Reset the stream position before using it
            memoryStream.Position = 0;
            return memoryStream;
        }

        private sealed class CarrierCache
        {
            private Dictionary<string, object>? _withPathway;
            private Dictionary<string, object>? _withoutPathway;
            private byte[]? _withPathwayBytes;
            private byte[]? _withoutPathwayBytes;

            public Dictionary<string, object> GetCarrier(Tracer tracer, SpanContext context, bool includePathway)
            {
                if ((includePathway ? _withPathway : _withoutPathway) is { } cached)
                {
                    return cached;
                }

                var adapter = new KinesisContextAdapter();
                if (includePathway)
                {
                    tracer.TracerManager.DataStreamsManager?.InjectPathwayContextAsBase64String(context.PathwayContext, adapter);
                }

                var carrier = adapter.GetDictionary();
                tracer.TracerManager.SpanContextPropagator.Inject(new PropagationContext(context, Baggage.Current), carrier, default(DictionaryGetterAndSetter));

                if (includePathway)
                {
                    _withPathway = carrier;
                }
                else
                {
                    _withoutPathway = carrier;
                }

                return carrier;
            }

            public byte[] GetSpliceBytes(Tracer tracer, SpanContext context, bool includePathway)
            {
                if ((includePathway ? _withPathwayBytes : _withoutPathwayBytes) is { } cached)
                {
                    return cached;
                }

                var bytes = EncodingHelpers.Utf8NoBom.GetBytes($"\"{KinesisKey}\":{JsonHelper.SerializeObject(GetCarrier(tracer, context, includePathway))},");
                if (includePathway)
                {
                    _withPathwayBytes = bytes;
                }
                else
                {
                    _withoutPathwayBytes = bytes;
                }

                return bytes;
            }
        }
    }
}
