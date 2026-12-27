// <copyright file="ObjectExtractorJsonTests.cs" company="Datadog">
// Unless explicitly stated otherwise all files in this repository are licensed under the Apache 2 License.
// This product includes software developed at Datadog (https://www.datadoghq.com/). Copyright 2017 Datadog, Inc.
// </copyright>

#if NETCOREAPP3_1_OR_GREATER

#nullable enable

using System.Collections.Generic;
using System.Text.Json;
using System.Text.Json.Serialization;
using Datadog.Trace.AppSec;
using FluentAssertions;
using Xunit;

namespace Datadog.Trace.Security.Unit.Tests;

public class ObjectExtractorJsonTests
{
    private const string Json = """
        {
          "string": "value",
          "negative": -1,
          "large": 18446744073709551615,
          "decimal": 0.5,
          "true": true,
          "false": false,
          "null": null,
          "array": [1, "value", [true], {"key": null}],
          "object": {"key": "value", "nested": {"key": 2}}
        }
        """;

    private static readonly Dictionary<string, object?> Expected = new()
    {
        { "string", "value" },
        { "negative", -1L },
        { "large", 18446744073709551615UL },
        { "decimal", 0.5 },
        { "true", true },
        { "false", false },
        { "null", null },
        { "array", new List<object?> { 1L, "value", new List<object?> { true }, new Dictionary<string, object?> { { "key", null } } } },
        { "object", new Dictionary<string, object?> { { "key", "value" }, { "nested", new Dictionary<string, object?> { { "key", 2L } } } } },
    };

    [Fact]
    public void GivenAJsonElement_WhenExtracted_ThenItHasTheShapeOfTheJson()
    {
        var extracted = ObjectExtractor.Extract(JsonSerializer.Deserialize<JsonElement>(Json));

        extracted.Should().BeEquivalentTo(Expected, options => options.RespectingRuntimeTypes());
    }

    [Fact]
    public void GivenAJsonDocument_WhenExtracted_ThenItHasTheShapeOfItsRoot()
    {
        using var document = JsonDocument.Parse(Json);

        var extracted = ObjectExtractor.Extract(document);

        extracted.Should().BeEquivalentTo(Expected, options => options.RespectingRuntimeTypes());
    }

    [Fact]
    public void GivenAJsonElementInAnObject_WhenExtracted_ThenItHasTheShapeOfTheJson()
    {
        var extracted = ObjectExtractor.Extract(new { Body = JsonSerializer.Deserialize<JsonElement>("""{"key": ["value"]}""") });

        extracted.Should().BeEquivalentTo(
            new Dictionary<string, object?> { { "Body", new Dictionary<string, object?> { { "key", new List<object?> { "value" } } } } },
            options => options.RespectingRuntimeTypes());
    }

    [Theory]
    [InlineData("\"value\"", "value")]
    [InlineData("1", 1L)]
    [InlineData("true", true)]
    public void GivenAJsonScalar_WhenExtracted_ThenItIsItsValue(string json, object expected)
    {
        ObjectExtractor.Extract(JsonSerializer.Deserialize<JsonElement>(json)).Should().Be(expected);
    }

    [Fact]
    public void GivenAJsonObjectWithRepeatedNames_WhenExtracted_ThenTheLastValueIsKept()
    {
        using var document = JsonDocument.Parse("""{"key": 1, "key": 2}""");

        var extracted = ObjectExtractor.Extract(document.RootElement);

        extracted.Should().BeEquivalentTo(new Dictionary<string, object?> { { "key", 2L } });
    }

    // values the parser accepts but can't convert: they mustn't stop the rest of the body from reaching the WAF
    [Theory]
    [InlineData("1e400", "1e400")]
    [InlineData("\"\\uD800\"", "\"\\uD800\"")]
    public void GivenAJsonValueThatCantBeConverted_WhenExtracted_ThenItsRawTextIsKept(string json, string expected)
    {
        var extracted = ObjectExtractor.Extract(JsonSerializer.Deserialize<JsonElement>($$"""{"attack": "value", "other": {{json}}}"""));

        extracted.Should().BeEquivalentTo(new Dictionary<string, object?> { { "attack", "value" }, { "other", expected } });
    }

    [Fact]
    public void GivenAJsonNameThatCantBeConverted_WhenExtracted_ThenItsValueIsKeptUnderItsRawText()
    {
        var extracted = ObjectExtractor.Extract(JsonSerializer.Deserialize<JsonElement>("""{"attack": "value", "a\"\uD800": "payload"}"""));

        extracted.Should().BeEquivalentTo(new Dictionary<string, object?> { { "attack", "value" }, { "a\\\"\\uD800", "payload" } });
    }

    [Fact]
    public void GivenAModelWithJsonExtensionDataThatCantBeConverted_WhenExtracted_ThenItsOtherMembersAreKept()
    {
        var model = JsonSerializer.Deserialize<ModelWithExtensionData>("""{"Attack": "value", "unknown": 1e400}""")!;

        var extracted = ObjectExtractor.Extract(model);

        extracted.Should().BeEquivalentTo(
            new Dictionary<string, object?> { { "Attack", "value" }, { "Extra", new Dictionary<string, object?> { { "unknown", "1e400" } } } },
            options => options.RespectingRuntimeTypes());
    }

    private sealed class ModelWithExtensionData
    {
        public string? Attack { get; set; }

        [JsonExtensionData]
        public Dictionary<string, JsonElement>? Extra { get; set; }
    }
}
#endif
