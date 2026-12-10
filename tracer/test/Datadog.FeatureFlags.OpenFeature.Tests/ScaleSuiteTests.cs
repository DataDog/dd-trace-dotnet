// <copyright file="ScaleSuiteTests.cs" company="Datadog">
// Unless explicitly stated otherwise all files in this repository are licensed under the Apache 2 License.
// This product includes software developed at Datadog (https://www.datadoghq.com/). Copyright 2017 Datadog, Inc.
// </copyright>

#nullable enable

extern alias Tracer;

using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using FluentAssertions;
using Tracer::Datadog.Trace.FeatureFlags;
using Tracer::Datadog.Trace.FeatureFlags.Rcm.Model;
using Tracer::Datadog.Trace.Vendors.Newtonsoft.Json;
using Tracer::Datadog.Trace.Vendors.Newtonsoft.Json.Linq;
using Xunit;
using EvaluationContext = Tracer::Datadog.Trace.FeatureFlags.EvaluationContext;
using ValueType = Tracer::Datadog.Trace.FeatureFlags.ValueType;

namespace Datadog.FeatureFlags.OpenFeature.Tests;

/// <summary>
/// Evaluates every case of the opt-in scale suite of the shared FFE fixtures: large ONE_OF lists,
/// many flags, deep rules, wide contexts. A change that resolves a large configuration wrongly
/// fails here, not only in a benchmark run.
/// </summary>
public class ScaleSuiteTests
{
    private const string CasesPrefix = "Fixtures.scale.cases.";

    // Every case file of the suite. A new file in the fixtures fails ListsEveryCaseFile until it
    // is added here.
    private static readonly string[] CaseFiles =
    [
        "flags.json",
        "numeric.json",
        "one-of-many.json",
        "one-of-small-numbers.json",
        "one-of.json",
        "regex-many.json",
        "regex.json",
        "rules-sweep.json",
        "rules.json",
        "semver.json",
        "splits.json",
        "time-windows.json",
        "variations.json",
        "wide-context.json",
    ];

    // Parsed once: the configuration is large.
    private static readonly Lazy<FeatureFlagsEvaluator> Evaluator = new(() =>
    {
        var json = ReadResource("Fixtures.scale.ufc-config.json");
        using var reader = new JsonTextReader(new StringReader(json)) { DateParseHandling = DateParseHandling.None };
        var config = JsonSerializer.CreateDefault().Deserialize<ServerConfiguration>(reader);

        // Span enrichment emits the split serial id for every allocation, not only for logged ones.
        return new FeatureFlagsEvaluator(null, config, spanEnrichmentEnabled: true);
    });

    public static IEnumerable<object[]> Files() => CaseFiles.Select(file => new object[] { file });

    [Fact]
    public void ListsEveryCaseFile()
    {
        var found = typeof(ScaleSuiteTests).Assembly.GetManifestResourceNames()
                                           .Where(name => name.StartsWith(CasesPrefix, StringComparison.Ordinal))
                                           .Select(name => name.Substring(CasesPrefix.Length))
                                           .OrderBy(name => name, StringComparer.Ordinal);
        found.Should().Equal(CaseFiles.OrderBy(name => name, StringComparer.Ordinal));
    }

    [Theory]
    [MemberData(nameof(Files))]
    public void EvaluatesEveryCase(string file)
    {
        var json = ReadResource(CasesPrefix + file);
        var cases = JArray.Parse(json);
        cases.Should().NotBeEmpty();

        foreach (var testCase in cases.Cast<JObject>())
        {
            var flag = testCase.Value<string>("flag")!;
            var type = testCase.Value<string>("variationType") switch
            {
                "STRING" => ValueType.String,
                "BOOLEAN" => ValueType.Boolean,
                "INTEGER" => ValueType.Integer,
                "NUMERIC" => ValueType.Numeric,
                "JSON" => ValueType.Json,
                var other => throw new InvalidOperationException($"Unknown variation type {other}"),
            };
            var attributes = testCase["attributes"]!.ToObject<Dictionary<string, object?>>()!;
            var context = new EvaluationContext(testCase.Value<string>("targetingKey"), attributes);
            var defaultValue = testCase["defaultValue"]!.ToObject<object?>();
            var expected = (JObject)testCase["result"]!;

            // Twice: an evaluation must leave nothing behind that changes the next one.
            for (var round = 0; round < 2; round++)
            {
                var result = Evaluator.Value.Evaluate(flag, type, defaultValue, context);
                var because = $"{file}: {flag} with {testCase["attributes"]!.ToString(Formatting.None)}, round {round + 1}";

                // As JSON, so a string "true" does not pass for the boolean true.
                JToken.DeepEquals(result.Value is null ? JValue.CreateNull() : JToken.FromObject(result.Value), expected["value"]!)
                      .Should().BeTrue($"{because}: got {Text(result.Value)}, expected {expected["value"]!.ToString(Formatting.None)}");
                Reason(result.Reason).Should().Be(expected.Value<string>("reason"), because);
                if (expected["variant"] is { } variant)
                {
                    result.Variant.Should().Be(variant.Value<string>(), because);
                }

                var metadata = result.FlagMetadata ?? new Dictionary<string, string>();
                if (expected.TryGetValue("serialId", out var serialId))
                {
                    metadata.TryGetValue(FeatureFlagMetadataKeys.SplitSerialId, out var actual);
                    actual.Should().Be(serialId.Type == JTokenType.Null ? null : serialId.Value<long>().ToString(CultureInfo.InvariantCulture), because);
                }

                if (expected.TryGetValue("doLog", out var doLog))
                {
                    metadata.Should().ContainKey(FeatureFlagMetadataKeys.DoLog, because)
                            .WhoseValue.Should().Be(doLog.Value<bool>() ? "true" : "false", because);
                }

                if (expected["features"] is JObject features)
                {
                    Features(metadata, FeatureFlagMetadataKeys.FeaturePrefix).Should().BeEquivalentTo(Expected(features, "HOOK"), because);
                    Features(metadata, FeatureFlagMetadataKeys.ExposureFeaturePrefix).Should().BeEquivalentTo(Expected(features, "EXPOSURE"), because);
                    Features(metadata, FeatureFlagMetadataKeys.EvaluationFeaturePrefix).Should().BeEquivalentTo(Expected(features, "EVALUATION"), because);
                }
            }
        }
    }

    private static string ReadResource(string name)
    {
        using var stream = typeof(ScaleSuiteTests).Assembly.GetManifestResourceStream(name)
                        ?? throw new InvalidOperationException($"Missing scale fixture: {name}");
        using var reader = new StreamReader(stream);
        return reader.ReadToEnd();
    }

    private static Dictionary<string, string> Features(IDictionary<string, string> metadata, string prefix)
        => metadata.Where(pair => pair.Key.StartsWith(prefix, StringComparison.Ordinal))
                   .ToDictionary(pair => pair.Key.Substring(prefix.Length), pair => pair.Value);

    private static Dictionary<string, string> Expected(JObject features, string destination)
        => features[destination] is JObject map
               ? map.Properties().ToDictionary(property => property.Name, property => Text(property.Value.ToObject<object?>()))
               : new Dictionary<string, string>();

    private static string Text(object? value) => value switch
    {
        null => "null",
        bool b => b ? "true" : "false",
        double d => d.ToString("R", CultureInfo.InvariantCulture),
        _ => Convert.ToString(value, CultureInfo.InvariantCulture) ?? "null",
    };

    private static string Reason(EvaluationReason reason) => reason switch
    {
        EvaluationReason.Default => "DEFAULT",
        EvaluationReason.Static => "STATIC",
        EvaluationReason.TargetingMatch => "TARGETING_MATCH",
        EvaluationReason.Split => "SPLIT",
        EvaluationReason.Disabled => "DISABLED",
        EvaluationReason.Error => "ERROR",
        _ => reason.ToString(),
    };
}
