// <copyright file="TestOptimizationRuntimeTags.cs" company="Datadog">
// Unless explicitly stated otherwise all files in this repository are licensed under the Apache 2 License.
// This product includes software developed at Datadog (https://www.datadoghq.com/). Copyright 2017 Datadog, Inc.
// </copyright>

#nullable enable
using System;
using Datadog.Trace.Ci.Tags;
using Datadog.Trace.Vendors.Newtonsoft.Json;

namespace Datadog.Trace.Ci;

/// <summary>
/// OS and runtime tag values from DD_TEST_OPTIMIZATION_RUNTIME_TAGS that replace the detected ones. A null value keeps the detected tag.
/// </summary>
internal sealed class TestOptimizationRuntimeTags
{
    public static readonly TestOptimizationRuntimeTags Empty = new();

    [JsonProperty(CommonTags.OSPlatform)]
    [JsonConverter(typeof(TagValueConverter))]
    public string? OSPlatform { get; private set; }

    [JsonProperty(CommonTags.OSVersion)]
    [JsonConverter(typeof(TagValueConverter))]
    public string? OSVersion { get; private set; }

    [JsonProperty(CommonTags.OSArchitecture)]
    [JsonConverter(typeof(TagValueConverter))]
    public string? OSArchitecture { get; private set; }

    [JsonProperty(CommonTags.RuntimeName)]
    [JsonConverter(typeof(TagValueConverter))]
    public string? RuntimeName { get; private set; }

    [JsonProperty(CommonTags.RuntimeVersion)]
    [JsonConverter(typeof(TagValueConverter))]
    public string? RuntimeVersion { get; private set; }

    [JsonProperty(CommonTags.RuntimeArchitecture)]
    [JsonConverter(typeof(TagValueConverter))]
    public string? RuntimeArchitecture { get; private set; }

    /// <summary>
    /// Sets the overrides on a span again once it has started, because the tracer applies DD_TAGS to every new span.
    /// </summary>
    public void SetTags(Span span)
    {
        SetTag(span, CommonTags.OSPlatform, OSPlatform);
        SetTag(span, CommonTags.OSVersion, OSVersion);
        SetTag(span, CommonTags.OSArchitecture, OSArchitecture);
        SetTag(span, CommonTags.RuntimeName, RuntimeName);
        SetTag(span, CommonTags.RuntimeVersion, RuntimeVersion);
        SetTag(span, CommonTags.RuntimeArchitecture, RuntimeArchitecture);
    }

    private static void SetTag(Span span, string tag, string? value)
    {
        if (value is not null)
        {
            span.SetTag(tag, value);
        }
    }

    /// <summary>
    /// Reads a JSON string without surrounding whitespace. A blank string, a number or any other value sets no override.
    /// </summary>
    private sealed class TagValueConverter : JsonConverter
    {
        public override bool CanWrite => false;

        public override bool CanConvert(Type objectType) => objectType == typeof(string);

        public override object? ReadJson(JsonReader reader, Type objectType, object? existingValue, JsonSerializer serializer)
        {
            if (reader is { TokenType: JsonToken.String, Value: string value })
            {
                return value.Trim() is { Length: > 0 } trimmed ? trimmed : null;
            }

            reader.Skip();
            return null;
        }

        public override void WriteJson(JsonWriter writer, object? value, JsonSerializer serializer)
            => throw new NotSupportedException();
    }
}
