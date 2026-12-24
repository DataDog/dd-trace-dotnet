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
/// The index keys each value by its invariant text, and a key whose text a culture can change (a
/// negative number, or one written with a fraction or an exponent) counts only while the current
/// culture formats numbers like the invariant culture; otherwise the evaluator compares those
/// values one by one, as the scan does.
/// </summary>
internal sealed class MembershipIndex
{
    private const int MinimumSize = 2;

    // Key flags. Zero marks an empty slot of the integer table.
    private const byte CultureInvariant = 1;
    private const byte CultureSensitive = 2;

    private const ulong Fibonacci = 0x9E3779B97F4A7C15UL;

    // A table at most half full probes about 1.5 slots for each insert. Keys chosen to share
    // slots probe far more; past this budget the list keeps the scan instead.
    private const int ProbesPerKey = 8;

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

    private MembershipIndex(int stringCount, int integerCount, JToken[]? cultureSensitive, JToken[]? unindexed)
    {
        _cultureSensitive = cultureSensitive;
        _unindexed = unindexed;

        if (stringCount > 0)
        {
            _strings = new Dictionary<string, byte>(stringCount, StringComparer.Ordinal);
        }

        if (integerCount > 0)
        {
            // At most half full, so a probe ends quickly at an empty slot.
            var bits = 1;
            while ((1 << bits) < integerCount * 2)
            {
                bits++;
            }

            _integerKeys = new long[1 << bits];
            _integerFlags = new byte[1 << bits];
            _integerShift = 64 - bits;
        }
    }

    private enum KeyKind
    {
        Unindexed,
        Text,
        Integer,
    }

    /// <summary>
    /// Builds the index for a list of at least <see cref="MinimumSize"/> values; a shorter list,
    /// or one whose integers share too many slots, keeps the scan.
    /// </summary>
    public static MembershipIndex? Build(JArray values)
    {
        if (values.Count < MinimumSize)
        {
            return null;
        }

        // Two passes, so that each table is sized for its own keys without collecting them first.
        // The first counts the keys of each kind; the second inserts them.
        var stringCount = 0;
        var integerCount = 0;
        List<JToken>? cultureSensitive = null;
        List<JToken>? unindexed = null;
        foreach (var token in values)
        {
            switch (Classify(token, out _, out _, out var flag))
            {
                case KeyKind.Text:
                    stringCount++;
                    break;
                case KeyKind.Integer:
                    integerCount++;
                    break;
                default:
                    (unindexed ??= []).Add(token);
                    continue;
            }

            if (flag == CultureSensitive)
            {
                (cultureSensitive ??= []).Add(token);
            }
        }

        var index = new MembershipIndex(stringCount, integerCount, cultureSensitive?.ToArray(), unindexed?.ToArray());
        var probeBudget = (long)integerCount * ProbesPerKey;
        foreach (var token in values)
        {
            switch (Classify(token, out var text, out var integer, out var flag))
            {
                case KeyKind.Text:
                    var strings = index._strings!;
                    strings[text!] = strings.TryGetValue(text!, out var existing) ? (byte)(existing | flag) : flag;
                    break;
                case KeyKind.Integer:
                    var slot = index.FindSlot(integer, out var probes);
                    probeBudget -= probes;
                    if (probeBudget < 0)
                    {
                        return null;
                    }

                    index._integerKeys![slot] = integer;
                    index._integerFlags![slot] |= flag;
                    break;
            }
        }

        return index;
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
    [TestingAndPrivateOnly]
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

    // The key of a value: its text in the invariant culture, which is the scan's text for it ("True"
    // or "False" for a boolean, "" for null), and whether a culture can change that text.
    private static KeyKind Classify(JToken token, out string? text, out long integer, out byte flag)
    {
        text = null;
        integer = 0;
        switch (token.Type)
        {
            case JTokenType.String:
                text = (string)((JValue)token).Value!;
                flag = CultureInvariant;
                break;
            case JTokenType.Boolean:
            case JTokenType.Null:
            case JTokenType.Undefined:
                text = Convert.ToString(token, CultureInfo.InvariantCulture) ?? string.Empty;
                flag = CultureInvariant;
                break;
            case JTokenType.Integer when ((JValue)token).Value is long value:
                // The invariant text of a long is canonical, and a culture changes only its sign.
                integer = value;
                flag = value >= 0 ? CultureInvariant : CultureSensitive;
                return KeyKind.Integer;
            case JTokenType.Integer:
            case JTokenType.Float when IsFinite(((JValue)token).Value):
                // A number's text is the same in every culture only when it is all digits.
                text = Convert.ToString(token, CultureInfo.InvariantCulture) ?? string.Empty;
                flag = IsAllDigits(text) ? CultureInvariant : CultureSensitive;
                break;
            default:
                flag = 0;
                return KeyKind.Unindexed;
        }

        if (TryParseCanonicalInteger(text, out integer))
        {
            text = null;
            return KeyKind.Integer;
        }

        return KeyKind.Text;
    }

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
        // The high bits of the product: keys that are multiples of a large power of two (powers of
        // two, IDs in steps of 1024) share their low bits, and so do their products, so a slot
        // from the low bits would put them in one place. The high bits mix in every bit of the key.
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

    private byte TextFlags(string text)
    {
        if (TryParseCanonicalInteger(text, out var value))
        {
            return IntegerFlags(value);
        }

        byte flags = 0;
        _strings?.TryGetValue(text, out flags);
        return flags;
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
            return Accepts(_index.TextFlags(text)) || MatchesOneByOne(attributeValue);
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
