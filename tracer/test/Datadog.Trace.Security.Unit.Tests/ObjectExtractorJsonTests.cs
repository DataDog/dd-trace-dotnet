// <copyright file="ObjectExtractorJsonTests.cs" company="Datadog">
// Unless explicitly stated otherwise all files in this repository are licensed under the Apache 2 License.
// This product includes software developed at Datadog (https://www.datadoghq.com/). Copyright 2017 Datadog, Inc.
// </copyright>

#if NETCOREAPP

#nullable enable

using System.Collections.Generic;
using System.Text.Json;
using Datadog.Trace.AppSec;
using FluentAssertions;
using Xunit;

namespace Datadog.Trace.Security.Unit.Tests;

// [FromBody] object and [FromBody] JsonElement bind the request body to a JsonElement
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
        var extracted = ObjectExtractor.Extract(JsonDocument.Parse("""{"key": 1, "key": 2}""").RootElement);

        extracted.Should().BeEquivalentTo(new Dictionary<string, object?> { { "key", 2L } });
    }
}
#endif
