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
        private static readonly IDatadogLogger Log = DatadogLogging.GetLoggerFor(typeof(ContextPropagation));

        public static void InjectTraceIntoRecords<TRecordsRequest>(Tracer tracer, TRecordsRequest request, Scope? scope, string? streamName)
            where TRecordsRequest : IContainsRecords
        {
            // request.Records is not null and has at least one element
            if (request.Records is not { Count: > 0 })
            {
                return;
            }

            if (request.Records[0].DuckCast<IContainsData>() is { } record)
            {
                InjectTraceIntoData(tracer, record, scope, streamName);
            }
        }

        public static void InjectTraceIntoData<TRecordRequest>(Tracer tracer, TRecordRequest record, Scope? scope, string? streamName)
            where TRecordRequest : IContainsData
        {
            if (scope is null)
            {
                return;
            }

            Dictionary<string, object>? jsonData = null;
            if (record.Data is not null)
            {
                jsonData = ParseDataObject(record.Data);
            }

            var propagatedContext = new Dictionary<string, object>();
            if (scope.Span.Context != null && !StringUtil.IsNullOrEmpty(streamName))
            {
                var dataStreamsManager = tracer.TracerManager.DataStreamsManager;
                if (dataStreamsManager is { IsEnabled: true })
                {
                    var payloadSize = jsonData?.Count > 0 && record.Data != null ? record.Data.Length : 0;
                    var edgeTags = dataStreamsManager.GetOrCreateEdgeTags(
                        new KinesisEdgeTagCacheKey(streamName, IsConsume: false),
                        static k => new EdgeTags(["direction:out", $"topic:{k.StreamName}", "type:kinesis"]));
                    scope.Span.SetDataStreamsCheckpoint(
                        dataStreamsManager,
                        CheckpointKind.Produce,
                        edgeTags,
                        payloadSizeBytes: payloadSize,
                        timeInQueueMs: 0);

                    var adapter = new KinesisContextAdapter();
                    // We should not inject context if its size is comparable to the message size itself.
                    // This block doesn't modify the payload, the actual injection will happen later and only if the
                    // payload was parsed to json.
                    if (payloadSize != 0 && payloadSize > MaxDsmHeaderSize)
                    {
                        dataStreamsManager.InjectPathwayContextAsBase64String(scope.Span.Context.PathwayContext, adapter);
                    }

                    propagatedContext = adapter.GetDictionary();
                }
            }

            if (jsonData is null || jsonData.Count == 0)
            {
                return;
            }

            if (scope.Span.Context is { } context)
            {
                try
                {
                    var propagationContext = new PropagationContext(context, Baggage.Current);
                    tracer.TracerManager.SpanContextPropagator.Inject(propagationContext, propagatedContext, default(DictionaryGetterAndSetter));
                    jsonData[KinesisKey] = propagatedContext;

                    var memoryStreamData = DictionaryToMemoryStream(jsonData);
                    if (memoryStreamData.Length > MaxKinesisDataSize)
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

        public static PathwayContext? ExtractPathwayContext(DataStreamsManager dataStreamsManager, MemoryStream? data)
        {
            if (data is null || data.Length <= MaxDsmHeaderSize)
            {
                return null;
            }

            var originalPosition = data.Position;
            try
            {
                data.Position = 0;
                ReadPropagatedContext(data, out var stringHeaders, out var arrayHeaders);
                if (stringHeaders is { } stringAdapter)
                {
                    try
                    {
                        var context = dataStreamsManager.ExtractPathwayContextAsBase64String(stringAdapter);
                        if (context is not null)
                        {
                            return context;
                        }
                    }
                    catch (FormatException)
                    {
                        Log.Debug("Invalid base64 Data Streams context in Kinesis data.");
                    }
                }

                return arrayHeaders is { } arrayAdapter ? dataStreamsManager.ExtractPathwayContext(arrayAdapter) : null;
            }
            catch (Exception)
            {
                Log.Debug("Unable to extract data streams context from Kinesis data.");
                return null;
            }
            finally
            {
                data.Position = originalPosition;
            }
        }

        private static void ReadPropagatedContext(MemoryStream stream, out KinesisContextAdapter? stringHeaders, out KinesisContextAdapter? arrayHeaders)
        {
            stringHeaders = null;
            arrayHeaders = null;

            using var streamReader = new StreamReader(stream, Encoding.UTF8, detectEncodingFromByteOrderMarks: true, bufferSize: 1024, leaveOpen: true);
            using var reader = new JsonTextReader(streamReader) { ArrayPool = JsonArrayPool.Shared };

            if (!reader.Read() || reader.TokenType != JsonToken.StartObject)
            {
                return;
            }

            while (reader.Read() && reader.TokenType == JsonToken.PropertyName)
            {
                if (!string.Equals((string?)reader.Value, KinesisKey, StringComparison.Ordinal))
                {
                    reader.Read();
                    reader.Skip();
                    continue;
                }

                if (!reader.Read() || reader.TokenType != JsonToken.StartObject)
                {
                    return;
                }

                var objectDepth = reader.Depth;
                while (reader.Read() && reader.Depth > objectDepth)
                {
                    if (reader.TokenType != JsonToken.PropertyName)
                    {
                        continue;
                    }

                    var name = (string)reader.Value!;
                    reader.Read();
                    if (reader.TokenType == JsonToken.String)
                    {
                        stringHeaders ??= new KinesisContextAdapter();
                        stringHeaders.Value.Add(name, (string)reader.Value!);
                    }
                    else if (reader.TokenType == JsonToken.StartArray)
                    {
                        while (reader.Read() && reader.TokenType != JsonToken.EndArray)
                        {
                            if (reader.TokenType == JsonToken.String)
                            {
                                arrayHeaders ??= new KinesisContextAdapter();
                                arrayHeaders.Value.Add(name, (string)reader.Value!);
                            }
                        }
                    }
                    else
                    {
                        reader.Skip();
                    }
                }

                return;
            }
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
            using var reader = new JsonTextReader(streamReader) { ArrayPool = JsonArrayPool.Shared };
            var serializer = new JsonSerializer();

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
    }
}
