// <copyright file="UfcConfigurationParserTests.cs" company="Datadog">
// Unless explicitly stated otherwise all files in this repository are licensed under the Apache 2 License.
// This product includes software developed at Datadog (https://www.datadoghq.com/). Copyright 2017 Datadog, Inc.
// </copyright>

#nullable enable

using System.Collections.Generic;
using System.IO;
using Datadog.Trace.FeatureFlags;
using Datadog.Trace.FeatureFlags.Agentless;
using Datadog.Trace.FeatureFlags.Rcm.Model;
using Datadog.Trace.Vendors.Newtonsoft.Json;
using Datadog.Trace.Vendors.Newtonsoft.Json.Linq;
using FluentAssertions;
using Xunit;
using ValueType = Datadog.Trace.FeatureFlags.ValueType;

namespace Datadog.Trace.Tests.FeatureFlags;

public class UfcConfigurationParserTests
{
    private const string ValidEnvelope = """
        { "data": { "type": "universal-flag-configuration",
                    "attributes": { "format": "SERVER", "createdAt": "2025-01-01T00:00:00Z",
                                    "environment": { "name": "production" }, "flags": {} } } }
        """;

    private const string Attributes = """
        { "format": "SERVER", "createdAt": "2025-01-01T00:00:00Z",
          "environment": { "name": "production" }, "flags": {} }
        """;

    [Fact]
    public void ParsesValidEnvelope()
    {
        Parse(ValidEnvelope, out var configuration, out var error)
            .Should().BeTrue();

        error.Should().BeNull();
        configuration.Should().NotBeNull();
        configuration!.Environment!.Name.Should().Be("production");
        configuration.Flags.Should().BeEmpty();
        configuration.ObserveFullEvaluationData.Should().BeFalse();
    }

    [Theory]
    [InlineData("true", true)]
    [InlineData("false", false)]
    [InlineData("null", false)]
    [InlineData("1", false)]
    [InlineData("1.0", false)]
    [InlineData("\"true\"", false)]
    [InlineData("\"TRUE\"", false)]
    [InlineData("{}", false)]
    [InlineData("[]", false)]
    [InlineData("{\"nested\":[true]}", false)]
    [InlineData("[true,{\"nested\":true}]", false)]
    public void ConsentDoesNotRejectUsableConfiguration(string token, bool expected)
    {
        var body = ValidEnvelope.Replace("\"format\": \"SERVER\"", "\"observeFullEvaluationData\": " + token + ", \"format\": \"SERVER\"");

        Parse(body, out var configuration, out var error).Should().BeTrue();

        error.Should().BeNull();
        configuration!.ObserveFullEvaluationData.Should().Be(expected);
        configuration!.Format.Should().Be("SERVER");
        configuration!.Environment!.Name.Should().Be("production");
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("not json")]
    [InlineData("{ \"data\": ")]
    public void RejectsMalformedJson(string? body)
    {
        Parse(body, out var configuration, out var error).Should().BeFalse();

        configuration.Should().BeNull();
        error.Should().Be("Malformed UFC payload");
    }

    [Theory]
    // A raw UFC document is rejected too, so every source agrees on one wire format.
    [InlineData(Attributes)]
    // Wrong resource type
    [InlineData("""{ "data": { "type": "wrong-type", "attributes": { "format": "SERVER", "createdAt": "x", "environment": { "name": "prod" }, "flags": {} } } }""")]
    // Missing data
    [InlineData("""{ "meta": {} }""")]
    // data is not an object
    [InlineData("""{ "data": "string" }""")]
    // data.type is not a string (object)
    [InlineData("""{ "data": { "type": { "nested": true }, "attributes": { "format": "SERVER", "createdAt": "x", "environment": { "name": "prod" }, "flags": {} } } }""")]
    // data.type is not a string (array)
    [InlineData("""{ "data": { "type": [1, 2], "attributes": { "format": "SERVER", "createdAt": "x", "environment": { "name": "prod" }, "flags": {} } } }""")]
    public void RejectsInvalidEnvelope(string body)
    {
        Parse(body, out var configuration, out var error).Should().BeFalse();

        configuration.Should().BeNull();
        error.Should().Be("Expected a JSON:API Universal Flag Configuration resource");
    }

    [Theory]
    // Missing format
    [InlineData("""{ "data": { "type": "universal-flag-configuration", "attributes": { "createdAt": "x", "environment": { "name": "prod" }, "flags": {} } } }""")]
    // Missing createdAt
    [InlineData("""{ "data": { "type": "universal-flag-configuration", "attributes": { "format": "SERVER", "environment": { "name": "prod" }, "flags": {} } } }""")]
    // Missing environment
    [InlineData("""{ "data": { "type": "universal-flag-configuration", "attributes": { "format": "SERVER", "createdAt": "x", "flags": {} } } }""")]
    // Missing flags
    [InlineData("""{ "data": { "type": "universal-flag-configuration", "attributes": { "format": "SERVER", "createdAt": "x", "environment": { "name": "prod" } } } }""")]
    // flags is not an object
    [InlineData("""{ "data": { "type": "universal-flag-configuration", "attributes": { "format": "SERVER", "createdAt": "x", "environment": { "name": "prod" }, "flags": [] } } }""")]
    public void RejectsInvalidAttributes(string body)
    {
        Parse(body, out var configuration, out var error).Should().BeFalse();

        configuration.Should().BeNull();
        error.Should().Be("Expected a Universal Flag Configuration v1 object");
    }

    [Fact]
    public void ParsesFlagsFromEnvelope()
    {
        var body = """
            { "data": { "type": "universal-flag-configuration",
                        "attributes": { "format": "SERVER", "createdAt": "2025-01-01T00:00:00Z",
                                        "environment": { "name": "production" },
                                        "flags": { "test-flag": { "key": "test-flag", "enabled": true, "variationType": "BOOLEAN" } } } } }
            """;

        Parse(body, out var configuration, out _).Should().BeTrue();

        configuration!.Flags.Should().NotBeNull();
        configuration!.Flags!.Should().ContainKey("test-flag");
        configuration!.Flags!["test-flag"].Enabled.Should().BeTrue();
    }

    [Fact]
    public void ParsesOptionalEvaluatorParamsAndFlagEvaluationCondition()
    {
        var body = """
            { "data": { "type": "universal-flag-configuration",
                        "attributes": { "format": "SERVER", "createdAt": "2025-01-01T00:00:00Z",
                                        "environment": { "name": "production" },
                                        "evaluatorParams": {},
                                        "flags": { "root": { "key": "root", "enabled": true, "variationType": "STRING",
                                          "allocations": [{ "key": "allocation", "rules": [{ "conditions": [{
                                            "flagEvaluation": { "key": "prerequisite" }, "operator": "ONE_OF", "value": ["on"]
                                          }] }], "splits": [] }] } } } } }
            """;

        Parse(body, out var configuration, out var error).Should().BeTrue();

        error.Should().BeNull();
        configuration!.EvaluatorParams.Should().NotBeNull();
        ((JObject)configuration.EvaluatorParams!).Should().NotContainKey("maxDependencyDepth");
        var condition = configuration.Flags!["root"].Allocations![0].Rules![0]!.Conditions![0];
        condition.Attribute.Should().BeNull();
        condition.FlagEvaluation!.Key.Should().Be("prerequisite");
    }

    [Fact]
    public void ConditionSerializationPreservesTheSelectedSourcePresence()
    {
        var attribute = new ConditionConfiguration { Attribute = "plan", Operator = ConditionOperator.ONE_OF, Value = new[] { "paid" } };
        var dependency = new ConditionConfiguration
        {
            FlagEvaluation = new FlagEvaluationConfiguration { Key = "prerequisite" },
            Operator = ConditionOperator.ONE_OF,
            Value = new[] { "on" },
        };

        var attributeJson = JObject.Parse(JsonConvert.SerializeObject(attribute));
        var dependencyJson = JObject.Parse(JsonConvert.SerializeObject(dependency));

        attributeJson.Should().ContainKey(nameof(ConditionConfiguration.Attribute));
        attributeJson.Should().NotContainKey(nameof(ConditionConfiguration.FlagEvaluation));
        dependencyJson.Should().ContainKey(nameof(ConditionConfiguration.FlagEvaluation));
        dependencyJson.Should().NotContainKey(nameof(ConditionConfiguration.Attribute));
        JsonConvert.DeserializeObject<ConditionConfiguration>(attributeJson.ToString())!.FlagEvaluationField.IsPresent.Should().BeFalse();
        JsonConvert.DeserializeObject<ConditionConfiguration>(dependencyJson.ToString())!.AttributeField.IsPresent.Should().BeFalse();
    }

    [Fact]
    public void ConditionSerializationRetainsExplicitNullForValidation()
    {
        var condition = new ConditionConfiguration { Attribute = null, Operator = ConditionOperator.ONE_OF, Value = new[] { "paid" } };

        var json = JObject.Parse(JsonConvert.SerializeObject(condition));
        var roundTrip = JsonConvert.DeserializeObject<ConditionConfiguration>(json.ToString())!;

        json.Should().ContainKey(nameof(ConditionConfiguration.Attribute));
        json[nameof(ConditionConfiguration.Attribute)]!.Type.Should().Be(JTokenType.Null);
        roundTrip.AttributeField.IsPresent.Should().BeTrue();
        roundTrip.FlagEvaluationField.IsPresent.Should().BeFalse();
    }

    [Fact]
    public void EvaluatorParameterPresenceSurvivesJsonRoundTrips()
    {
        AssertRoundTrip(new ServerConfiguration(), isPresent: false, expected: null);
        AssertRoundTrip(new ServerConfiguration { EvaluatorParams = new JObject() }, isPresent: true, expected: new JObject());
        AssertRoundTrip(
            new ServerConfiguration { EvaluatorParams = new JObject { ["maxDependencyDepth"] = JValue.CreateNull() } },
            isPresent: true,
            expected: new JObject { ["maxDependencyDepth"] = JValue.CreateNull() });
        AssertRoundTrip(new ServerConfiguration { EvaluatorParams = null }, isPresent: true, expected: JValue.CreateNull());
        AssertRoundTrip(
            new ServerConfiguration
            {
                EvaluatorParams = new JObject
                {
                    ["maxDependencyDepth"] = 1,
                    ["futureOption"] = new JObject { ["mode"] = "preserve-me" },
                },
            },
            isPresent: true,
            expected: new JObject
            {
                ["maxDependencyDepth"] = 1,
                ["futureOption"] = new JObject { ["mode"] = "preserve-me" },
            });

        static void AssertRoundTrip(ServerConfiguration configuration, bool isPresent, JToken? expected)
        {
            var json = JObject.Parse(JsonConvert.SerializeObject(configuration));
            var roundTrip = JsonConvert.DeserializeObject<ServerConfiguration>(json.ToString())!;

            (json.Property(nameof(ServerConfiguration.EvaluatorParams)) is not null).Should().Be(isPresent);
            roundTrip.EvaluatorParamsField.IsPresent.Should().Be(isPresent);
            if (expected is null)
            {
                roundTrip.EvaluatorParams.Should().BeNull();
            }
            else
            {
                JToken.DeepEquals(roundTrip.EvaluatorParams, expected).Should().BeTrue();
            }
        }
    }

    [Fact]
    public void PreservesExplicitNullMaximumDependencyDepth()
    {
        var body = ValidEnvelope.Replace("\"flags\": {}", "\"evaluatorParams\": { \"maxDependencyDepth\": null }, \"flags\": {}");

        Parse(body, out var configuration, out var error).Should().BeTrue();

        error.Should().BeNull();
        configuration!.EvaluatorParams.Should().NotBeNull();
        configuration.EvaluatorParams!["maxDependencyDepth"]!.Type.Should().Be(JTokenType.Null);
    }

    [Theory]
    [InlineData("5")]
    [InlineData("true")]
    [InlineData("\"invalid\"")]
    [InlineData("[]")]
    public void RetainsInvalidNonObjectEvaluatorParamsForLazyFallback(string token)
    {
        var body = ValidEnvelope.Replace("\"flags\": {}", $"\"evaluatorParams\": {token}, \"flags\": {{}}");

        Parse(body, out var configuration, out var error).Should().BeTrue();

        error.Should().BeNull();
        configuration!.EvaluatorParamsField.IsPresent.Should().BeTrue();
        configuration.EvaluatorParams.Should().NotBeNull();
        configuration.EvaluatorParams!.Type.Should().NotBe(JTokenType.Object);
    }

    [Theory]
    [InlineData("{ \"key\": 123 }", "ONE_OF")]
    [InlineData("{ \"key\": \"\" }", "ONE_OF")]
    [InlineData("{ \"property\": \"variant\" }", "ONE_OF")]
    [InlineData("{ \"key\": \"dependency\" }", "MATCHES")]
    [InlineData("{ \"key\": \"dependency\" }", "NOT_MATCHES")]
    public void RejectsMalformedFlagEvaluationDescriptor(string descriptor, string operatorName)
    {
        var body = $$"""
            { "data": { "type": "universal-flag-configuration",
                        "attributes": { "format": "SERVER", "createdAt": "2025-01-01T00:00:00Z",
                                        "environment": { "name": "production" },
                                        "flags": { "root": { "key": "root", "enabled": true, "variationType": "STRING",
                                          "allocations": [{ "key": "allocation", "rules": [{ "conditions": [{
                                            "flagEvaluation": {{descriptor}}, "operator": "{{operatorName}}", "value": ["on"]
                                          }] }], "splits": [] }] } } } } }
            """;

        Parse(body, out var configuration, out var error).Should().BeTrue();

        error.Should().BeNull();
        configuration!.Flags!.Find("root", out _).Should().Be(FlagLookupResult.Invalid);
        new FeatureFlagsEvaluator(null, configuration).Evaluate("root", ValueType.String, "fallback", new EvaluationContext("subject"))
                                                      .Error.Should().Be("PARSE_ERROR");
    }

    [Fact]
    public void RejectsObjectFlagEvaluationOperand()
    {
        var body = ValidEnvelope.Replace(
            "\"flags\": {}",
            "\"flags\": { \"root\": { \"key\": \"root\", \"enabled\": true, \"variationType\": \"STRING\", \"allocations\": [{ \"key\": \"allocation\", \"rules\": [{ \"conditions\": [{ \"flagEvaluation\": { \"key\": \"dependency\" }, \"operator\": \"ONE_OF\", \"value\": {} }] }], \"splits\": [] }] } }");

        Parse(body, out var configuration, out var error).Should().BeTrue();

        error.Should().BeNull();
        configuration!.Flags!.Find("root", out _).Should().Be(FlagLookupResult.Invalid);
        new FeatureFlagsEvaluator(null, configuration).Evaluate("root", ValueType.String, "fallback", new EvaluationContext("subject"))
                                                      .Error.Should().Be("PARSE_ERROR");
    }

    [Theory]
    [InlineData("ONE_OF")]
    [InlineData("NOT_ONE_OF")]
    public void RejectsNonStringFlagEvaluationMembers(string operatorName)
    {
        var body = ValidEnvelope.Replace(
            "\"flags\": {}",
            $"\"flags\": {{ \"root\": {{ \"key\": \"root\", \"enabled\": true, \"variationType\": \"STRING\", \"allocations\": [{{ \"key\": \"allocation\", \"rules\": [{{ \"conditions\": [{{ \"flagEvaluation\": {{ \"key\": \"dependency\" }}, \"operator\": \"{operatorName}\", \"value\": [\"on\", 1] }}] }}], \"splits\": [] }}] }} }}");

        Parse(body, out var configuration, out var error).Should().BeTrue();

        error.Should().BeNull();
        configuration!.Flags!.Find("root", out _).Should().Be(FlagLookupResult.Invalid);
    }

    [Theory]
    [InlineData("1")]
    [InlineData("true")]
    public void AcceptsNonStringAttributeMembershipValues(string member)
    {
        var body = ValidEnvelope.Replace(
            "\"flags\": {}",
            $"\"flags\": {{ \"root\": {{ \"key\": \"root\", \"enabled\": true, \"variationType\": \"STRING\", \"allocations\": [{{ \"key\": \"allocation\", \"rules\": [{{ \"conditions\": [{{ \"attribute\": \"plan\", \"operator\": \"ONE_OF\", \"value\": [{member}] }}] }}], \"splits\": [] }}] }} }}");

        Parse(body, out var configuration, out var error).Should().BeTrue();

        error.Should().BeNull();
        configuration!.Flags!.Find("root", out _).Should().Be(FlagLookupResult.Found);
    }

    [Fact]
    public void RejectsConditionWithoutAttributeOrFlagEvaluation()
    {
        var body = ValidEnvelope.Replace(
            "\"flags\": {}",
            "\"flags\": { \"root\": { \"key\": \"root\", \"enabled\": true, \"variationType\": \"STRING\", \"allocations\": [{ \"key\": \"allocation\", \"rules\": [{ \"conditions\": [{ \"operator\": \"ONE_OF\", \"value\": [\"on\"] }] }], \"splits\": [] }] } }");

        Parse(body, out var configuration, out var error).Should().BeTrue();

        error.Should().BeNull();
        configuration!.Flags!.Find("root", out _).Should().Be(FlagLookupResult.Invalid);
        new FeatureFlagsEvaluator(null, configuration).Evaluate("root", ValueType.String, "fallback", new EvaluationContext("subject"))
                                                      .Error.Should().Be("PARSE_ERROR");
    }

    [Fact]
    public void RejectsConditionWithAttributeAndFlagEvaluation()
    {
        var body = ValidEnvelope.Replace(
            "\"flags\": {}",
            "\"flags\": { \"root\": { \"key\": \"root\", \"enabled\": true, \"variationType\": \"STRING\", \"allocations\": [{ \"key\": \"allocation\", \"rules\": [{ \"conditions\": [{ \"attribute\": \"plan\", \"flagEvaluation\": { \"key\": \"dependency\" }, \"operator\": \"ONE_OF\", \"value\": [\"on\"] }] }], \"splits\": [] }] } }");

        Parse(body, out var configuration, out var error).Should().BeTrue();

        error.Should().BeNull();
        configuration!.Flags!.Find("root", out _).Should().Be(FlagLookupResult.Invalid);
    }

    [Fact]
    public void RejectsConditionWithNullAttribute()
    {
        var body = ValidEnvelope.Replace(
            "\"flags\": {}",
            "\"flags\": { \"root\": { \"key\": \"root\", \"enabled\": true, \"variationType\": \"STRING\", \"allocations\": [{ \"key\": \"allocation\", \"rules\": [{ \"conditions\": [{ \"attribute\": null, \"operator\": \"ONE_OF\", \"value\": [\"on\"] }] }], \"splits\": [] }] } }");

        Parse(body, out var configuration, out var error).Should().BeTrue();

        error.Should().BeNull();
        configuration!.Flags!.Find("root", out _).Should().Be(FlagLookupResult.Invalid);
        new FeatureFlagsEvaluator(null, configuration).Evaluate("root", ValueType.String, "fallback", new EvaluationContext("subject"))
                                                      .Error.Should().Be("PARSE_ERROR");
    }

    [Fact]
    public void IgnoresUnknownFlagEvaluationFields()
    {
        var body = """
            { "data": { "type": "universal-flag-configuration",
                        "attributes": { "format": "SERVER", "createdAt": "2025-01-01T00:00:00Z",
                                        "environment": { "name": "production" },
                                        "flags": { "root": { "key": "root", "enabled": true, "variationType": "STRING",
                                          "allocations": [{ "key": "allocation", "rules": [{ "conditions": [{
                                            "flagEvaluation": { "key": "dependency", "property": "variant" }, "operator": "ONE_OF", "value": ["on"]
                                          }] }], "splits": [] }] } } } } }
            """;

        Parse(body, out var configuration, out var error).Should().BeTrue();

        error.Should().BeNull();
        configuration!.Flags.Should().ContainKey("root");
        configuration.Flags!["root"].Allocations![0].Rules![0]!.Conditions![0].FlagEvaluation!.Key.Should().Be("dependency");
    }

    [Fact]
    public void AcceptsANumericEnvironmentName()
    {
        // The attributes are deserialized straight from the reader, so a scalar of the wrong type is
        // coerced rather than rejected. The environment name is an opaque string to us, so a number
        // read as its digits is harmless: the request it targets would not have matched anyway.
        var body = """{ "data": { "type": "universal-flag-configuration", "attributes": { "format": "SERVER", "createdAt": "x", "environment": { "name": 123 }, "flags": {} } } }""";

        Parse(body, out var configuration, out var error).Should().BeTrue();

        error.Should().BeNull();
        configuration!.Environment!.Name.Should().Be("123");
    }

    [Fact]
    public void ParsesSplitFeaturesFromEnvelope()
    {
        var body = """
            {
              "data": {
                "type": "universal-flag-configuration",
                "attributes": {
                  "format": "SERVER",
                  "createdAt": "2025-01-01T00:00:00Z",
                  "environment": {
                    "name": "production"
                  },
                  "flags": {
                    "test-flag": {
                      "key": "test-flag",
                      "enabled": true,
                      "variationType": "STRING",
                      "allocations": [
                        {
                          "key": "alloc",
                          "splits": [
                            {
                              "variationKey": "on",
                              "shards": [],
                              "features": [
                                {
                                  "key": "holdout.key",
                                  "value": "06ad",
                                  "destinations": [
                                    "HOOK"
                                  ]
                                }
                              ]
                            }
                          ]
                        }
                      ]
                    }
                  }
                }
              }
            }
            """;

        Parse(body, out var configuration, out _).Should().BeTrue();

        var split = configuration!.Flags!["test-flag"].Allocations![0].Splits![0];
        split.Features.Should().ContainSingle();
        split.Features![0].Key.Should().Be("holdout.key");
        split.Features[0].Value.Should().Be("06ad");
        split.Features[0].Destinations.Should().Equal("HOOK");
    }

    [Fact]
    public void AMalformedFeaturesFieldDoesNotRejectTheEnvelope()
    {
        var body = """
            {
              "data": {
                "type": "universal-flag-configuration",
                "attributes": {
                  "format": "SERVER",
                  "createdAt": "2025-01-01T00:00:00Z",
                  "environment": {
                    "name": "production"
                  },
                  "flags": {
                    "test-flag": {
                      "key": "test-flag",
                      "enabled": true,
                      "variationType": "STRING",
                      "allocations": [
                        {
                          "key": "alloc",
                          "splits": [
                            {
                              "variationKey": "on",
                              "shards": [],
                              "features": "garbage"
                            }
                          ]
                        }
                      ]
                    }
                  }
                }
              }
            }
            """;

        Parse(body, out var configuration, out _).Should().BeTrue();

        var split = configuration!.Flags!["test-flag"].Allocations![0].Splits![0];
        split.Features.Should().BeNull();
        split.VariationKey.Should().Be("on");
    }

    // The parser reads the response stream directly, so a body under test is handed to it as a reader.
    private static bool Parse(string? body, out ServerConfiguration? configuration, out string? error)
    {
        using var reader = new StringReader(body ?? string.Empty);
        return UfcConfigurationParser.TryParse(reader, out configuration, out error);
    }
}
