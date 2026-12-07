// <copyright file="MembershipIndexTests.cs" company="Datadog">
// Unless explicitly stated otherwise all files in this repository are licensed under the Apache 2 License.
// This product includes software developed at Datadog (https://www.datadoghq.com/). Copyright 2017 Datadog, Inc.
// </copyright>

#nullable enable

using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text;
using Datadog.Trace.FeatureFlags;
using Datadog.Trace.FeatureFlags.Rcm.Model;
using Datadog.Trace.Vendors.Newtonsoft.Json;
using Datadog.Trace.Vendors.Newtonsoft.Json.Linq;
using FluentAssertions;
using Xunit;
using ValueType = Datadog.Trace.FeatureFlags.ValueType;

namespace Datadog.Trace.Tests.FeatureFlags;

public class MembershipIndexTests
{
    // JSON values for the lists: numeric and non-numeric strings, numbers of each JSON form,
    // booleans, null, and nested values. Newtonsoft reads NaN, Infinity and constructors too.
    private static readonly string[] ListValues =
    [
        "\"42\"", "\"042\"", "\"-0\"", "\"0\"", "\" 42 \"", "\"4.2e1\"", "\"42.0\"", "\"NaN\"", "\"Infinity\"", "\"-Infinity\"",
        "\"True\"", "\"true\"", "\"False\"", "\"false\"", "\"\"", "\"1.5\"", "\"1,5\"", "\"-5\"", "\"−5\"", "\"~5\"",
        "\"-1.5\"", "\"1E+20\"", "\"1Ep20\"", "\"255\"", "\"9223372036854775807\"", "\"9223372036854775808\"",
        "\"-9223372036854775808\"", "\"18446744073709551615\"", "\"user-1\"", "\"a\"", "\"4\"", "\"nan\"",
        "42", "0", "-0", "-5", "1.5", "-1.5", "4.2e1", "42.0", "1e20", "1E+20", "0.1", "255", "65535", "1.0", "-0.0", "1e-7",
        "9223372036854775807", "9223372036854775808", "-9223372036854775808", "-9223372036854775809", "18446744073709551615",
        "NaN", "Infinity", "-Infinity",
        "true", "false", "null", "undefined",
        "[]", "[1,2]", "[\"a\"]", "{}", "{\"k\":\"v\"}", "{\"a\":1,\"b\":2}", "new Date(1)",
    ];

    private static readonly object?[] Attributes =
    [
        "42", "042", "-0", "0", " 42 ", "4.2e1", "NaN", "Infinity", "-Infinity", "True", "true", "false", string.Empty, "1.5", "1,5",
        "-5", "−5", "~5", "-1.5", "1E+20", "1Ep20", "255", "9223372036854775807", "9223372036854775808", "user-1", "a",
        "nan", "[]", "System.Object",
        42, 42L, -5, -5L, 0, 0L, (short)42, (sbyte)-5, (byte)255, (ushort)65535, 42u, 42UL, ulong.MaxValue, long.MinValue,
        long.MaxValue, int.MinValue,
        42.0, 1.5, -1.5, -0.0, 0.1, 1e20, 1e-7, double.NaN, double.PositiveInfinity, double.NegativeInfinity, 1.5f, 42f,
        1.50m, 42m, -5m,
        true, false, 'a', '4',
        new DateTime(2024, 1, 1, 0, 0, 0, DateTimeKind.Utc), Guid.Empty, new List<object> { 1, 2 },
        new Dictionary<string, object> { ["k"] = "v" }, new JValue(42L), new JValue("a"), new JArray(1, 2), new object(),
    ];

    public static IEnumerable<object[]> Cultures()
        => new[] { "invariant", "en-US", "de-DE", "sv-SE", "custom", "decimal-only", "negative-only", "positive-only", "nan-infinity-only" }
              .Select(name => new object[] { name });

    [Theory]
    [MemberData(nameof(Cultures))]
    public void IndexMatchesScanOnRandomLists(string cultureName)
    {
        var culture = Culture(cultureName);
        var random = new Random(20261201);
        var lists = new List<string>();
        for (var i = 0; i < 1500; i++)
        {
            var length = random.Next(10) switch
            {
                0 => random.Next(2),
                < 8 => 2 + random.Next(8),
                _ => 10 + random.Next(40),
            };

            var values = new string[length];
            for (var j = 0; j < length; j++)
            {
                values[j] = random.Next(5) == 0
                                ? (random.Next(2) == 0 ? random.Next(-300, 300).ToString(CultureInfo.InvariantCulture) : $"\"{random.Next(-300, 300).ToString(CultureInfo.InvariantCulture)}\"")
                                : ListValues[random.Next(ListValues.Length)];
            }

            lists.Add("[" + string.Join(",", values) + "]");
        }

        var json = BuildConfiguration(lists);
        var indexed = Parse(json);
        var scanned = Parse(json);
        foreach (var condition in Conditions(scanned))
        {
            condition.DropMembership();
        }

        Conditions(indexed).Count(c => c.Membership is not null).Should().BeGreaterThan(1000);
        Conditions(scanned).Should().OnlyContain(c => c.Membership == null);

        var withIndex = new FeatureFlagsEvaluator(null, indexed);
        var withScan = new FeatureFlagsEvaluator(null, scanned);
        var previous = CultureInfo.CurrentCulture;
        CultureInfo.CurrentCulture = culture;
        try
        {
            var matches = 0;
            foreach (var flagKey in FlagKeys(lists.Count))
            {
                foreach (var attribute in Attributes)
                {
                    var context = new EvaluationContext("subject", new Dictionary<string, object?> { ["attr"] = attribute });
                    var expected = withScan.Evaluate(flagKey, ValueType.String, "default", context);
                    var actual = withIndex.Evaluate(flagKey, ValueType.String, "default", context);

                    // Compared cheaply, then asserted with a message only on a difference: the test makes
                    // millions of comparisons on each target framework.
                    if (!Equals(actual.Value, expected.Value) || actual.Reason != expected.Reason || actual.Variant != expected.Variant
                        || actual.Error != expected.Error || !SameMetadata(actual.FlagMetadata, expected.FlagMetadata))
                    {
                        var because = $"flag {flagKey} with attribute {Describe(attribute)} in culture '{cultureName}' over {ListOf(lists, flagKey)}";
                        actual.Value.Should().Be(expected.Value, because);
                        actual.Reason.Should().Be(expected.Reason, because);
                        actual.Variant.Should().Be(expected.Variant, because);
                        actual.Error.Should().Be(expected.Error, because);
                        actual.FlagMetadata.Should().BeEquivalentTo(expected.FlagMetadata, because);
                    }

                    if (expected.Reason == EvaluationReason.TargetingMatch)
                    {
                        matches++;
                    }
                }
            }

            // Both outcomes occur often enough to compare.
            matches.Should().BeGreaterThan(10_000);
        }
        finally
        {
            CultureInfo.CurrentCulture = previous;
        }
    }

    [Theory]
    [InlineData("0", true, 0L)]
    [InlineData("42", true, 42L)]
    [InlineData("-7", true, -7L)]
    [InlineData("9223372036854775807", true, long.MaxValue)]
    [InlineData("-9223372036854775808", true, long.MinValue)]
    [InlineData("9223372036854775808", false, 0L)]
    [InlineData("-9223372036854775809", false, 0L)]
    [InlineData("18446744073709551615", false, 0L)]
    [InlineData("99999999999999999999", false, 0L)]
    [InlineData("-0", false, 0L)]
    [InlineData("00", false, 0L)]
    [InlineData("042", false, 0L)]
    [InlineData("+42", false, 0L)]
    [InlineData(" 42", false, 0L)]
    [InlineData("42 ", false, 0L)]
    [InlineData("4.2", false, 0L)]
    [InlineData("-", false, 0L)]
    [InlineData("", false, 0L)]
    [InlineData("٤٢", false, 0L)]
    public void CanonicalIntegerTextIsTheInvariantTextOfALong(string text, bool expected, long expectedValue)
    {
        MembershipIndex.TryParseCanonicalInteger(text, out var value).Should().Be(expected);
        value.Should().Be(expectedValue);
        if (expected)
        {
            value.ToString(CultureInfo.InvariantCulture).Should().Be(text);
        }
    }

    [Fact]
    public void ParserBuildsIndexForListsOfTwoOrMore()
    {
        var config = Parse(BuildConfiguration(["[]", "[\"a\"]", "[\"a\",\"b\"]", "[1,2,3]"]));
        var conditions = Conditions(config).ToList();
        conditions.Select(c => c.Membership is not null).Should().Equal(false, false, true, true, false, false, true, true);
    }

    [Fact]
    public void ConditionWithoutJsonArrayKeepsTheScan()
    {
        var condition = new ConditionConfiguration { Operator = ConditionOperator.ONE_OF, Attribute = "plan", Value = new[] { "premium", "basic" } };
        condition.Membership.Should().BeNull();

        condition.Value = new JArray("premium", "basic");
        condition.Membership.Should().NotBeNull();
        Match(condition.Membership!, "premium").Should().BeTrue();

        // A new list replaces the index of the old one.
        condition.Value = new JArray("enterprise", "basic");
        Match(condition.Membership!, "premium").Should().BeFalse();
        Match(condition.Membership!, "enterprise").Should().BeTrue();

        condition.Value = "premium";
        condition.Membership.Should().BeNull();
    }

    [Fact]
    public void IntegersChosenToShareSlotsKeepTheScan()
    {
        // Multiples of the inverse of the hash multiplier land in one slot, which would make every
        // insert and lookup probe the whole table.
        var keys = Enumerable.Range(1, 5_000).Select(i => unchecked((long)((ulong)i * 0xF1DE83E19937733DUL))).ToList();
        MembershipIndex.Build(new JArray(keys)).Should().BeNull();

        var condition = new ConditionConfiguration { Operator = ConditionOperator.ONE_OF, Attribute = "id", Value = new JArray(keys) };
        condition.Membership.Should().BeNull();
        FeatureFlagsEvaluator.ScanOneOf(keys[4_999], condition.Value).Should().BeTrue();

        MembershipIndex.Build(new JArray(Enumerable.Range(1, 5_000).Select(i => (long)i))).Should().NotBeNull();
    }

    [Theory]
    [InlineData("user-0", true)]
    [InlineData("user-9999", true)]
    [InlineData("user-10000", false)]
    [InlineData(5000, false)]
    public void LargeStringList(object attribute, bool expected)
    {
        var list = new JArray(Enumerable.Range(0, 10_000).Select(i => "user-" + i.ToString(CultureInfo.InvariantCulture)));
        var index = MembershipIndex.Build(list)!;
        index.TryMatch(attribute, out var matched).Should().BeTrue();
        matched.Should().Be(expected);
        FeatureFlagsEvaluator.ScanOneOf(attribute, list).Should().Be(expected);
    }

    [Fact]
    public void IntegerKeysSpreadOverTheTable()
    {
        // Powers of two and IDs in large steps share their low bits, so a slot from the low bits of
        // the product would put them in one place.
        var keys = Enumerable.Range(1, 1000).Select(i => (long)i)
                             .Concat(Enumerable.Range(0, 53).Select(i => 1L << i))
                             .Concat(Enumerable.Range(1, 500).Select(i => -(long)i))
                             .Concat(Enumerable.Range(0, 500).Select(i => 1_000_000_000_000L + (i * 1024L)))
                             .Distinct()
                             .ToList();
        var index = MembershipIndex.Build(new JArray(keys.Select(k => k.ToString(CultureInfo.InvariantCulture))))!;

        keys.Average(k => (double)index.IntegerProbeLength(k)).Should().BeLessThan(2);
        var misses = Enumerable.Range(1, 1000).Select(i => 5_000_000L + (i * 4096L)).ToList();
        misses.Average(k => (double)index.IntegerProbeLength(k)).Should().BeLessThan(3);
        foreach (var key in keys)
        {
            index.TryMatch(key, out var matched).Should().BeTrue();
            matched.Should().BeTrue();
        }

        foreach (var key in misses)
        {
            index.TryMatch(key, out var matched).Should().BeTrue();
            matched.Should().BeFalse();
        }
    }

    [Theory]
    [InlineData("1.5", true, false)]
    [InlineData("1,5", false, true)]
    [InlineData("-5", true, false)]
    [InlineData("~5", false, true)]
    [InlineData("42", true, true)]
    public void NumberValuesFollowTheCurrentCulture(string attribute, bool invariantMatch, bool customMatch)
    {
        var list = JArray.Parse("[1.5, -5, 42, \"x\"]");
        var index = MembershipIndex.Build(list)!;
        var custom = (CultureInfo)CultureInfo.InvariantCulture.Clone();
        custom.NumberFormat.NegativeSign = "~";
        custom.NumberFormat.NumberDecimalSeparator = ",";

        var previous = CultureInfo.CurrentCulture;
        try
        {
            CultureInfo.CurrentCulture = CultureInfo.InvariantCulture;
            index.TryMatch(attribute, out var matched).Should().BeTrue();
            matched.Should().Be(invariantMatch);

            CultureInfo.CurrentCulture = custom;
            index.TryMatch(attribute, out matched).Should().BeTrue();
            matched.Should().Be(customMatch);
            FeatureFlagsEvaluator.ScanOneOf(attribute, list).Should().Be(customMatch);
        }
        finally
        {
            CultureInfo.CurrentCulture = previous;
        }
    }

    [Fact]
    public void BooleanValuesKeepTheirScanText()
    {
        // The scan formats a boolean attribute as "true" and a boolean value as "True".
        var index = MembershipIndex.Build(JArray.Parse("[true, \"false\"]"))!;
        Match(index, true).Should().BeFalse();
        Match(index, "True").Should().BeTrue();
        Match(index, false).Should().BeTrue();
    }

    [Fact]
    public void AttributesOfOtherTypesKeepTheScan()
    {
        var index = MembershipIndex.Build(JArray.Parse("[42, \"a\"]"))!;
        index.TryMatch(new JValue(42L), out _).Should().BeFalse();
        index.TryMatch(new List<object>(), out _).Should().BeFalse();
        index.TryMatch(DateTime.UtcNow, out _).Should().BeFalse();
    }

    private static CultureInfo Culture(string name)
    {
        // Each clone changes the number symbols that the name says, whether or not the platform
        // ships cultures that do so.
        var culture = (CultureInfo)CultureInfo.InvariantCulture.Clone();
        var format = culture.NumberFormat;
        switch (name)
        {
            case "invariant":
                return CultureInfo.InvariantCulture;
            case "custom":
                format.NegativeSign = "~";
                format.PositiveSign = "p";
                format.NumberDecimalSeparator = ",";
                format.NaNSymbol = "nan";
                format.PositiveInfinitySymbol = "inf";
                format.NegativeInfinitySymbol = "~inf";
                return culture;
            case "decimal-only":
                format.NumberDecimalSeparator = ",";
                return culture;
            case "negative-only":
                format.NegativeSign = "\u2212";
                return culture;
            case "positive-only":
                format.PositiveSign = "p";
                return culture;
            case "nan-infinity-only":
                format.NaNSymbol = "nan";
                format.PositiveInfinitySymbol = "inf";
                format.NegativeInfinitySymbol = "-inf";
                return culture;
            default:
                return CultureInfo.GetCultureInfo(name);
        }
    }

    private static bool SameMetadata(IDictionary<string, string>? actual, IDictionary<string, string>? expected)
    {
        if (actual is null || expected is null)
        {
            return actual is null && expected is null;
        }

        if (actual.Count != expected.Count)
        {
            return false;
        }

        foreach (var pair in expected)
        {
            if (!actual.TryGetValue(pair.Key, out var value) || value != pair.Value)
            {
                return false;
            }
        }

        return true;
    }

    private static bool Match(MembershipIndex index, object attribute)
    {
        index.TryMatch(attribute, out var matched).Should().BeTrue();
        return matched;
    }

    private static IEnumerable<string> FlagKeys(int lists)
    {
        for (var i = 0; i < lists; i++)
        {
            yield return "one-of-" + i.ToString(CultureInfo.InvariantCulture);
            yield return "not-one-of-" + i.ToString(CultureInfo.InvariantCulture);
        }
    }

    private static string ListOf(List<string> lists, string flagKey)
        => lists[int.Parse(flagKey.Substring(flagKey.LastIndexOf('-') + 1), CultureInfo.InvariantCulture)];

    private static string Describe(object? attribute)
        => attribute is null ? "null" : $"{attribute.GetType().Name} '{Convert.ToString(attribute, CultureInfo.InvariantCulture)}'";

    private static string BuildConfiguration(IReadOnlyList<string> lists)
    {
        var json = new StringBuilder("{\"flags\":{");
        for (var i = 0; i < lists.Count; i++)
        {
            foreach (var op in new[] { "ONE_OF", "NOT_ONE_OF" })
            {
                var key = (op == "ONE_OF" ? "one-of-" : "not-one-of-") + i.ToString(CultureInfo.InvariantCulture);
                json.Append('"').Append(key).Append("\":{\"key\":\"").Append(key).Append("\",\"enabled\":true,\"variationType\":\"STRING\",")
                    .Append("\"variations\":{\"on\":{\"key\":\"on\",\"value\":\"on\"}},")
                    .Append("\"allocations\":[{\"key\":\"listed\",\"rules\":[{\"conditions\":[{\"attribute\":\"attr\",\"operator\":\"")
                    .Append(op).Append("\",\"value\":").Append(lists[i]).Append("}]}],")
                    .Append("\"splits\":[{\"variationKey\":\"on\",\"shards\":[]}],\"doLog\":false}]},");
            }
        }

        json.Length--;
        json.Append("}}");
        return json.ToString();
    }

    // As the Remote Configuration product reads a file.
    private static ServerConfiguration Parse(string json)
    {
        using var reader = new JsonTextReader(new StringReader(json)) { DateParseHandling = DateParseHandling.None };
        var config = JsonSerializer.CreateDefault().Deserialize<ServerConfiguration>(reader)!;
        config.Flags!.Count.Should().Be(config.Flags.Count(), "every flag parses");
        return config;
    }

    private static IEnumerable<ConditionConfiguration> Conditions(ServerConfiguration config)
        => config.Flags!.OrderBy(pair => pair.Key.StartsWith("one-of-", StringComparison.Ordinal) ? 0 : 1)
                 .ThenBy(pair => int.Parse(pair.Key.Substring(pair.Key.LastIndexOf('-') + 1), CultureInfo.InvariantCulture))
                 .SelectMany(pair => pair.Value.Allocations!)
                 .SelectMany(allocation => allocation.Rules!)
                 .SelectMany(rule => rule!.Conditions!);
}
