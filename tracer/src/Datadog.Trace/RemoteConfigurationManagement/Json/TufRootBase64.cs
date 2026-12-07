// <copyright file="TufRootBase64.cs" company="Datadog">
// Unless explicitly stated otherwise all files in this repository are licensed under the Apache 2 License.
// This product includes software developed at Datadog (https://www.datadoghq.com/). Copyright 2017 Datadog, Inc.
// </copyright>

#nullable enable

using System;
using System.Collections.Generic;
using System.IO;
using System.Text;
using Datadog.Trace.RemoteConfigurationManagement.Protocol.Tuf;
using Datadog.Trace.Util.Json;
using Datadog.Trace.Util.Streams;
using Datadog.Trace.Vendors.Newtonsoft.Json;

namespace Datadog.Trace.RemoteConfigurationManagement.Json
{
    internal static class TufRootBase64
    {
        public static TufRoot? Decode(string encodedTargets, List<string>? clientConfigs)
        {
            using var stream = new Base64DecodingStream(encodedTargets);
            using var streamReader = new StreamReader(stream);
            using var jsonReader = new JsonTextReader(streamReader)
            {
                ArrayPool = JsonArrayPool.Shared,
            };
            var serializer = JsonSerializer.Create();
            serializer.Converters.Add(new ClientTargetsConverter(clientConfigs));
            return serializer.Deserialize<TufRoot>(jsonReader);
        }

        public static string Encode(TufRoot targets)
            => Convert.ToBase64String(Encoding.UTF8.GetBytes(JsonHelper.SerializeObject(targets)));

        private sealed class ClientTargetsConverter(List<string>? clientConfigs) : JsonConverter<Dictionary<string, Target>>
        {
            private readonly string? _singlePath = clientConfigs is { Count: 1 } ? clientConfigs[0] : null;
            private readonly HashSet<string>? _paths = clientConfigs is { Count: > 1 } ? new(clientConfigs, StringComparer.Ordinal) : null;

            public override bool CanWrite => false;

            public override Dictionary<string, Target>? ReadJson(
                JsonReader reader,
                Type objectType,
                Dictionary<string, Target>? existingValue,
                bool hasExistingValue,
                JsonSerializer serializer)
            {
                if (reader.TokenType == JsonToken.Null)
                {
                    return null;
                }

                if (reader.TokenType != JsonToken.StartObject)
                {
                    throw JsonSerializationException.Create(reader, "Expected a targets object.");
                }

                // Signed metadata describes every target available to the Agent. Only these paths reach the SDK.
                var targets = existingValue ?? new Dictionary<string, Target>();
                if (_paths is null && _singlePath is null)
                {
                    reader.Skip();
                    return targets;
                }

                while (reader.ReadAndMoveToContent())
                {
                    if (reader.TokenType == JsonToken.EndObject)
                    {
                        return targets;
                    }

                    var path = (string)reader.Value!;
                    if (!reader.ReadAndMoveToContent())
                    {
                        break;
                    }

                    if (_paths?.Contains(path) ?? path == _singlePath)
                    {
                        targets[path] = serializer.Deserialize<Target>(reader)!;
                    }
                    else
                    {
                        reader.Skip();
                    }
                }

                throw JsonSerializationException.Create(reader, "Unexpected end of targets object.");
            }

            public override void WriteJson(JsonWriter writer, Dictionary<string, Target>? value, JsonSerializer serializer)
                => throw new NotSupportedException();
        }
    }
}
