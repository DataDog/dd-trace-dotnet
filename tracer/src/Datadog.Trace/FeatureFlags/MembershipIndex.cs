// <copyright file="MembershipIndex.cs" company="Datadog">
// Unless explicitly stated otherwise all files in this repository are licensed under the Apache 2 License.
// This product includes software developed at Datadog (https://www.datadoghq.com/). Copyright 2017 Datadog, Inc.
// </copyright>

#nullable enable

using System;
using System.Collections.Generic;
using System.Globalization;
using Datadog.Trace.SourceGenerators;
using Datadog.Trace.Vendors.Newtonsoft.Json.Linq;

namespace Datadog.Trace.FeatureFlags;

/// <summary>
/// A hash index over the values of a ONE_OF or NOT_ONE_OF list, built when the configuration is
/// parsed. It gives the same result as <see cref="FeatureFlagsEvaluator.ScanOneOf"/>, which
/// compares the attribute's text with each value's text, both formatted in the current culture.
/// The index keys each value by its invariant text, and a key whose text a culture can change
/// (a negative or fractional number) counts only while the current culture formats numbers like
/// the invariant culture; otherwise the evaluator compares those values one by one, as the scan does.
/// </summary>
internal sealed class MembershipIndex
{
    internal const int MinimumSize = 2;

    // Key flags. Zero marks an empty slot of the integer table.
    private const byte CultureInvariant = 1;
    private const byte CultureSensitive = 2;

    private const ulong Fibonacci = 0x9E3779B97F4A7C15UL;

    // Keys whose text is not a canonical integer, such as "user-1", "True", "" (null) or "1.5".
    private readonly Dictionary<string, byte>? _strings;

    // Keys whose text is a canonical integer ("0", "42", "-7"), whether the value was a number or
    // a string: an integer attribute is looked up by value, without formatting it.
    private readonly long[]? _integerKeys;
    private readonly byte[]? _integerFlags;
    private readonly int _integerShift;

    // Values whose text depends on the culture, compared one by one when the current culture
    // formats numbers differently from the invariant culture.
    private readonly JToken[]? _cultureSensitive;

    // Values that no key decides (nested arrays and objects, NaN and the infinities, and other
    // token types), always compared one by one.
    private readonly JToken[]? _unindexed;

    private MembershipIndex(Dictionary<string, byte>? strings, List<KeyValuePair<long, byte>>? integers, JToken[]? cultureSensitive, JToken[]? unindexed)
    {
        _strings = strings;
        _cultureSensitive = cultureSensitive;
        _unindexed = unindexed;

        if (integers is { Count: > 0 })
        {
            // At most half full, so a probe ends quickly at an empty slot.
            var bits = 1;
            while ((1 << bits) < integers.Count * 2)
            {
                bits++;
            }

            _integerKeys = new long[1 << bits];
            _integerFlags = new byte[1 << bits];
            _integerShift = 64 - bits;
            foreach (var pair in integers)
            {
                var slot = FindSlot(pair.Key);
                _integerKeys[slot] = pair.Key;
                _integerFlags[slot] |= pair.Value;
            }
        }
    }

    /// <summary>
    /// Builds the index for a list of at least <see cref="MinimumSize"/> values; a shorter list
    /// keeps the scan.
    /// </summary>
    public static MembershipIndex? Build(JArray values)
    {
        if (values.Count < MinimumSize)
        {
            return null;
        }

        // Two passes, so that the string table is sized for its own keys: a list of numeric IDs puts
        // nearly every key in the integer table.
        List<KeyValuePair<string, byte>>? texts = null;
        List<KeyValuePair<long, byte>>? integers = null;
        List<JToken>? cultureSensitive = null;
        List<JToken>? unindexed = null;

        foreach (var token in values)
        {
            byte flag;
            switch (token.Type)
            {
                case JTokenType.String:
                case JTokenType.Boolean:
                case JTokenType.Null:
                case JTokenType.Undefined:
                    flag = CultureInvariant;
                    break;
                case JTokenType.Integer:
                    flag = 0;
                    break;
                case JTokenType.Float when IsFinite(((JValue)token).Value):
                    flag = 0;
                    break;
                default:
                    (unindexed ??= []).Add(token);
                    continue;
            }

            // The scan's text for the value, in the invariant culture: a string itself, "True" or
            // "False" for a boolean, "" for null.
            var text = Convert.ToString(token, CultureInfo.InvariantCulture) ?? string.Empty;
            if (flag == 0)
            {
                // A number's text is the same in every culture only when it is all digits.
                flag = IsAllDigits(text) ? CultureInvariant : CultureSensitive;
                if (flag == CultureSensitive)
                {
                    (cultureSensitive ??= []).Add(token);
                }
            }

            if (TryParseCanonicalInteger(text, out var integer))
            {
                (integers ??= []).Add(new KeyValuePair<long, byte>(integer, flag));
            }
            else
            {
                (texts ??= []).Add(new KeyValuePair<string, byte>(text, flag));
            }
        }

        Dictionary<string, byte>? strings = null;
        if (texts is not null)
        {
            strings = new Dictionary<string, byte>(texts.Count, StringComparer.Ordinal);
            foreach (var pair in texts)
            {
                strings[pair.Key] = strings.TryGetValue(pair.Key, out var existing) ? (byte)(existing | pair.Value) : pair.Value;
            }
        }

        return new MembershipIndex(strings, integers, cultureSensitive?.ToArray(), unindexed?.ToArray());
    }

    /// <summary>
    /// Gives the scan's result for an attribute, or returns false when only the scan can decide:
    /// for an attribute of another type, whose equality or text the index cannot predict.
    /// </summary>
    public bool TryMatch(object attributeValue, out bool matched)
    {
        var lookup = new Lookup(this);
        switch (attributeValue)
        {
            case string text:
                matched = lookup.MatchesText(text, attributeValue);
                return true;
            case bool:
            case char:
            case float:
            case double:
            case decimal:
                matched = lookup.MatchesText(FeatureFlagsEvaluator.ScanText(attributeValue)!, attributeValue);
                return true;
            case int value:
                matched = lookup.MatchesInteger(value, attributeValue);
                return true;
            case long value:
                matched = lookup.MatchesInteger(value, attributeValue);
                return true;
            case short value:
                matched = lookup.MatchesInteger(value, attributeValue);
                return true;
            case sbyte value:
                matched = lookup.MatchesInteger(value, attributeValue);
                return true;
            case byte value:
                matched = lookup.MatchesInteger(value, attributeValue);
                return true;
            case ushort value:
                matched = lookup.MatchesInteger(value, attributeValue);
                return true;
            case uint value:
                matched = lookup.MatchesInteger(value, attributeValue);
                return true;
            case ulong value:
                matched = value <= long.MaxValue
                              ? lookup.MatchesInteger((long)value, attributeValue)
                              : lookup.MatchesText(FeatureFlagsEvaluator.ScanText(attributeValue)!, attributeValue);
                return true;
            default:
                matched = false;
                return false;
        }
    }

    // The canonical text of a long in the invariant culture: an optional '-', then digits without
    // a leading zero, or "0". The text of every other key goes to the string table.
    internal static bool TryParseCanonicalInteger(string text, out long value)
    {
        value = 0;
        var length = text.Length;
        if (length == 0)
        {
            return false;
        }

        var negative = text[0] == '-';
        var start = negative ? 1 : 0;
        if (start == length || length - start > 19)
        {
            return false;
        }

        if (text[start] == '0')
        {
            // "0" only: not "-0", "00" or "01".
            return !negative && length == 1;
        }

        ulong magnitude = 0;
        for (var i = start; i < length; i++)
        {
            var digit = (uint)(text[i] - '0');
            if (digit > 9)
            {
                return false;
            }

            magnitude = (magnitude * 10) + digit;
        }

        if (negative)
        {
            if (magnitude > 1UL << 63)
            {
                return false;
            }

            value = unchecked(-(long)magnitude);
            return true;
        }

        if (magnitude > long.MaxValue)
        {
            return false;
        }

        value = (long)magnitude;
        return true;
    }

    // True when the culture's symbols for finite numbers match the invariant culture's, so every
    // indexed number value formats to its invariant text. These are the symbols that the default
    // formats of the integer, floating-point and decimal types use. The symbols for NaN and the
    // infinities differ more often (ICU's en-US writes "∞"), so those values are never indexed.
    private static bool FormatsNumbersLikeInvariant(NumberFormatInfo info)
    {
        var invariant = NumberFormatInfo.InvariantInfo;
        return ReferenceEquals(info, invariant)
            || (info.NegativeSign == invariant.NegativeSign
                && info.PositiveSign == invariant.PositiveSign
                && info.NumberDecimalSeparator == invariant.NumberDecimalSeparator);
    }

    private static bool IsFinite(object? value)
        => value switch
        {
            double d => !double.IsNaN(d) && !double.IsInfinity(d),
            float f => !float.IsNaN(f) && !float.IsInfinity(f),
            _ => true,
        };

    private static bool IsAllDigits(string text)
    {
        if (text.Length == 0)
        {
            return false;
        }

        foreach (var c in text)
        {
            if (c is < '0' or > '9')
            {
                return false;
            }
        }

        return true;
    }

    /// <summary>The slots that a lookup of the integer reads, which bounds the cost of a hit or a miss.</summary>
    [TestingAndPrivateOnly]
    internal int IntegerProbeLength(long key)
    {
        if (_integerKeys is null)
        {
            return 0;
        }

        FindSlot(key, out var probes);
        return probes;
    }

    private int FindSlot(long key) => FindSlot(key, out _);

    private int FindSlot(long key, out int probes)
    {
        // The high bits of the product: small integers and powers of two have zero low bits, and
        // a slot from the low bits would put them all in one place.
        var mask = _integerKeys!.Length - 1;
        var slot = (int)(((ulong)key * Fibonacci) >> _integerShift);
        probes = 1;
        while (_integerFlags![slot] != 0 && _integerKeys[slot] != key)
        {
            slot = (slot + 1) & mask;
            probes++;
        }

        return slot;
    }

    private byte IntegerFlags(long key)
    {
        if (_integerKeys is null)
        {
            return 0;
        }

        var slot = FindSlot(key);
        return _integerFlags![slot];
    }

    // One lookup, which reads the current culture at most once.
    private ref struct Lookup(MembershipIndex index)
    {
        private readonly MembershipIndex _index = index;
        private NumberFormatInfo? _numberFormat;
        private bool _numberFormatChecked;
        private bool _invariantNumbers;

        private NumberFormatInfo NumberFormat => _numberFormat ??= NumberFormatInfo.GetInstance(CultureInfo.CurrentCulture);

        private bool InvariantNumbers
        {
            get
            {
                if (!_numberFormatChecked)
                {
                    _invariantNumbers = FormatsNumbersLikeInvariant(NumberFormat);
                    _numberFormatChecked = true;
                }

                return _invariantNumbers;
            }
        }

        public bool MatchesInteger(long value, object attributeValue)
        {
            // The scan formats a negative attribute with the culture's negative sign; with another
            // sign than '-', its text is not the key's.
            if (value < 0 && NumberFormat.NegativeSign != NumberFormatInfo.InvariantInfo.NegativeSign)
            {
                return MatchesText(FeatureFlagsEvaluator.ScanText(attributeValue)!, attributeValue);
            }

            return Accepts(_index.IntegerFlags(value)) || MatchesOneByOne(attributeValue);
        }

        public bool MatchesText(string text, object attributeValue)
        {
            byte flags = 0;
            if (TryParseCanonicalInteger(text, out var value))
            {
                flags = _index.IntegerFlags(value);
            }
            else if (_index._strings is not null)
            {
                _index._strings.TryGetValue(text, out flags);
            }

            return Accepts(flags) || MatchesOneByOne(attributeValue);
        }

        private bool Accepts(byte flags)
            => (flags & CultureInvariant) != 0
            || ((flags & CultureSensitive) != 0 && InvariantNumbers);

        private bool MatchesOneByOne(object attributeValue)
        {
            if (_index._cultureSensitive is { } sensitive && !InvariantNumbers)
            {
                foreach (var token in sensitive)
                {
                    if (FeatureFlagsEvaluator.CompareString(attributeValue, token))
                    {
                        return true;
                    }
                }
            }

            if (_index._unindexed is { } unindexed)
            {
                foreach (var token in unindexed)
                {
                    if (FeatureFlagsEvaluator.CompareString(attributeValue, token))
                    {
                        return true;
                    }
                }
            }

            return false;
        }
    }
}
