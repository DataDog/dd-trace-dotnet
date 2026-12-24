// <copyright file="MetricTagsHashTests.cs" company="Datadog">
// Unless explicitly stated otherwise all files in this repository are licensed under the Apache 2 License.
// This product includes software developed at Datadog (https://www.datadoghq.com/). Copyright 2017 Datadog, Inc.
// </copyright>

#if NET6_0_OR_GREATER

#nullable enable

using System;
using System.Collections.Generic;
using System.Globalization;
using System.Threading;
using Datadog.Trace.OpenTelemetry.Metrics;
using FluentAssertions;
using Xunit;

namespace Datadog.Trace.Tests.OpenTelemetry;

public class MetricTagsHashTests
{
    public static TheoryData<object?, object?> DistinctAttributeValues => new()
    {
        { null, string.Empty },
        { 1, "1" },
        { (byte)255, "255" },
        { (sbyte)-128, "-128" },
        { (short)-123, "-123" },
        { ushort.MaxValue, "65535" },
        { int.MinValue, "-2147483648" },
        { uint.MaxValue, "4294967295" },
        { long.MinValue, "-9223372036854775808" },
        { true, "True" },
        { false, "False" },
        { 1.5f, "1.5" },
        { 3.14d, "3.14" },
        { 1, 1d },
        { 1, true },
        { new[] { 1 }, new[] { 2 } },
        { new[] { 1, 2 }, new[] { 2, 1 } },
        { new[] { 1 }, new[] { 1, 2 } },
        { new[] { 1 }, new[] { "1" } },
        { new[] { "ab", "c" }, new[] { "a", "bc" } },
        { new object?[] { null }, new[] { string.Empty } },
        { new byte[] { 1 }, new byte[] { 2 } },
        { new byte[] { 1 }, new[] { 1 } },
        { Array.Empty<int>(), Array.Empty<byte>() },
        { Array.Empty<int>(), null },
    };

    public static TheoryData<object?, object?> EquivalentAttributeValues => new()
    {
        { (byte)1, 1L },
        { (sbyte)-1, -1L },
        { (short)-123, -123L },
        { ushort.MaxValue, 65535L },
        { 1, 1L },
        { uint.MaxValue, (long)uint.MaxValue },
        { 1.5f, 1.5d },
        { 'c', "c" },
        { '\0', "\0" },
        { 1234.5678m, "1234.5678" },
        { ulong.MaxValue, "18446744073709551615" },
        { new IntPtr(42), "42" },
        { new UIntPtr(42), "42" },
        { new[] { 1, 2 }, new long[] { 1, 2 } },
        { new byte[] { 1, 2 }, new byte[] { 1, 2 } },
        { Array.Empty<int>(), Array.Empty<string>() },
        // Nested arrays stringify instead of expanding, just as in the serializer.
        { new object[] { new[] { 1 } }, new object[] { new[] { 2 } } },
    };

    [Fact]
    public void IsDeterministic()
    {
        var tags = new[] { Tag("host", "a"), Tag("region", "us") };

        MetricTagsHash.Compute(tags).Should().Be(MetricTagsHash.Compute(tags));
    }

    [Fact]
    public void IsOrderIndependent()
    {
        var ordered = new[] { Tag("a", "1"), Tag("b", "2"), Tag("c", "3") };
        var shuffled = new[] { Tag("c", "3"), Tag("a", "1"), Tag("b", "2") };

        MetricTagsHash.Compute(ordered).Should().Be(MetricTagsHash.Compute(shuffled));
    }

    [Fact]
    public void DifferentValuesProduceDifferentHashes()
    {
        var first = new[] { Tag("host", "a") };
        var second = new[] { Tag("host", "b") };

        MetricTagsHash.Compute(first).Should().NotBe(MetricTagsHash.Compute(second));
    }

    [Fact]
    public void DifferentKeysProduceDifferentHashes()
    {
        var first = new[] { Tag("host", "a") };
        var second = new[] { Tag("region", "a") };

        MetricTagsHash.Compute(first).Should().NotBe(MetricTagsHash.Compute(second));
    }

    [Fact]
    public void KeyValueBoundaryIsUnambiguous()
    {
        // "ab" = "c" must not collide with "a" = "bc"
        var first = new[] { Tag("ab", "c") };
        var second = new[] { Tag("a", "bc") };

        MetricTagsHash.Compute(first).Should().NotBe(MetricTagsHash.Compute(second));
    }

    [Fact]
    public void KeyValueBoundaryIsUnambiguousWhenContentContainsEquals()
    {
        // A '=' inside a key/value must not shift the perceived key/value boundary:
        // {"a=b" = "c"} must not collide with {"a" = "b=c"}.
        var first = new[] { Tag("a=b", "c") };
        var second = new[] { Tag("a", "b=c") };

        MetricTagsHash.Compute(first).Should().NotBe(MetricTagsHash.Compute(second));
    }

    [Fact]
    public void PairBoundaryIsUnambiguous()
    {
        // {a=b, c=d} must not collide with {a=bc, d=} style regroupings
        var first = new[] { Tag("a", "b"), Tag("c", "d") };
        var second = new[] { Tag("a", "bcd") };

        MetricTagsHash.Compute(first).Should().NotBe(MetricTagsHash.Compute(second));
    }

    [Fact]
    public void PairBoundaryIsUnambiguousWhenContentContainsSeparators()
    {
        // A key/value that itself contains the historical separators ('=' and ';') must not
        // collapse two tags into one: {a=b, c=d} must not collide with {"a=b;c" = "d"}.
        var first = new[] { Tag("a", "b"), Tag("c", "d") };
        var second = new[] { Tag("a=b;c", "d") };

        MetricTagsHash.Compute(first).Should().NotBe(MetricTagsHash.Compute(second));
    }

    [Fact]
    public void ContentIsImmaterialToFraming()
    {
        // Length framing makes collisions structurally impossible regardless of content, including a
        // literal null char. {"a\0b" = "c"} must not collide with {"a" = "b\0c"}.
        var first = new[] { Tag("a\0b", "c") };
        var second = new[] { Tag("a", "b\0c") };

        MetricTagsHash.Compute(first).Should().NotBe(MetricTagsHash.Compute(second));
    }

    [Fact]
    public void DigitContentDoesNotBlurIntoLengthPrefix()
    {
        // The length prefix is fixed-width binary, not decimal text, so content that "looks like a
        // number" (e.g. a value ending in digits) can never be re-read as an adjacent length field.
        // {k="12", x="3"} must not collide with {k="1", x="23"} (same keys, digits regrouped).
        var first = new[] { Tag("k", "12"), Tag("x", "3") };
        var second = new[] { Tag("k", "1"), Tag("x", "23") };

        MetricTagsHash.Compute(first).Should().NotBe(MetricTagsHash.Compute(second));

        // ...and regrouping digits across the key/value boundary is equally safe.
        MetricTagsHash.Compute(new[] { Tag("k", "12") })
                      .Should().NotBe(MetricTagsHash.Compute(new[] { Tag("k1", "2") }));
    }

    [Fact]
    public void EmptyTagsAreDeterministic()
    {
        MetricTagsHash.Compute(System.Array.Empty<KeyValuePair<string, object?>>())
                      .Should().Be(MetricTagsHash.Compute(System.Array.Empty<KeyValuePair<string, object?>>()));
    }

    [Theory]
    [MemberData(nameof(DistinctAttributeValues))]
    public void DistinctOtlpAttributeValuesProduceDifferentHashes(object? first, object? second)
    {
        MetricTagsHash.Compute(new[] { Tag("k", first) })
                      .Should().NotBe(MetricTagsHash.Compute(new[] { Tag("k", second) }));
    }

    [Theory]
    [MemberData(nameof(EquivalentAttributeValues))]
    public void EquivalentOtlpAttributeValuesProduceSameHash(object? first, object? second)
    {
        MetricTagsHash.Compute(new[] { Tag("k", first) })
                      .Should().Be(MetricTagsHash.Compute(new[] { Tag("k", second) }));
    }

    [Fact]
    public void FormatsValuesUsingInvariantCulture()
    {
        var typed = new[] { Tag("k", 3.14d) };
        var expected = MetricTagsHash.Compute(typed);
        var originalCulture = Thread.CurrentThread.CurrentCulture;
        try
        {
            Thread.CurrentThread.CurrentCulture = new CultureInfo("de-DE");

            MetricTagsHash.Compute(typed).Should().Be(expected);
            MetricTagsHash.Compute(new[] { Tag("k", 1234.5678m) })
                          .Should().Be(MetricTagsHash.Compute(new[] { Tag("k", "1234.5678") }));
        }
        finally
        {
            Thread.CurrentThread.CurrentCulture = originalCulture;
        }
    }

    [Fact]
    public void DifferentNonStringValuesProduceDifferentHashes()
    {
        // Sanity check that formatting actually contributes to the hash for non-string types.
        MetricTagsHash.Compute(new[] { Tag("k", 1) })
                      .Should().NotBe(MetricTagsHash.Compute(new[] { Tag("k", 2) }));

        MetricTagsHash.Compute(new[] { Tag("k", true) })
                      .Should().NotBe(MetricTagsHash.Compute(new[] { Tag("k", false) }));

        MetricTagsHash.Compute(new[] { Tag("k", 1.5d) })
                      .Should().NotBe(MetricTagsHash.Compute(new[] { Tag("k", 2.5d) }));
    }

    private static KeyValuePair<string, object?> Tag(string key, object? value) => new(key, value);
}
#endif
