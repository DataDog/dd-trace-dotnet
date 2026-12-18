// <copyright file="OpenTelemetryConfigurationHelpers.cs" company="Datadog">
// Unless explicitly stated otherwise all files in this repository are licensed under the Apache 2 License.
// This product includes software developed at Datadog (https://www.datadoghq.com/). Copyright 2017 Datadog, Inc.
// </copyright>

#nullable enable

using System;
using System.Collections.Generic;
using System.Diagnostics.CodeAnalysis;
using System.Globalization;
using System.Text;
using Datadog.Trace.Configuration.ConfigurationSources.Telemetry;
using Datadog.Trace.Util;

namespace Datadog.Trace.Configuration.ConfigurationSources;

internal static class OpenTelemetryConfigurationHelpers
{
    /// <summary>
    /// Returns true when <paramref name="value"/> is null, or when <paramref name="key"/> is an OTEL_* setting
    /// and <paramref name="value"/> is empty or whitespace-only.
    /// The OpenTelemetry spec requires an empty value to be treated as unset
    /// https://opentelemetry.io/docs/specs/otel/configuration/sdk-environment-variables/#parsing-empty-value
    /// and the upstream OpenTelemetry .NET SDK also treats whitespace-only values as unset.
    /// </summary>
    internal static bool IsUnset(string key, [NotNullWhen(false)] string? value)
        => value is null
        || (StringUtil.IsNullOrWhiteSpace(value) && key.StartsWith("OTEL_", StringComparison.Ordinal));

    /// <summary>
    /// Parses the value of OTEL_RESOURCE_ATTRIBUTES: a comma-separated list of <c>key=value</c> members.
    /// If any member is malformed, the whole value is discarded (<see cref="ParsingResult{T}.Failure"/>)
    /// and <paramref name="problems"/> describes the offending members.
    /// https://opentelemetry.io/docs/specs/otel/resource/sdk/#specifying-resource-information-via-an-environment-variable
    /// </summary>
    /// <param name="value">The raw value of the environment variable</param>
    /// <param name="problems">null on success, otherwise a description of the malformed members</param>
    internal static ParsingResult<IDictionary<string, string>> ParseResourceAttributes(string value, out string? problems)
    {
        var result = new Dictionary<string, string>(StringComparer.Ordinal);
        List<string>? malformed = null;
        List<string>? undecodable = null;

        foreach (var rawMember in value.Split(','))
        {
            var member = rawMember.Trim();
            if (member.Length == 0)
            {
                continue;
            }

            var separatorIndex = member.IndexOf('=');
            if (separatorIndex <= 0)
            {
                // no "=", or an empty key
                (malformed ??= new()).Add(member);
                continue;
            }

            var key = member.Substring(0, separatorIndex).Trim();
            var rawValue = member.Substring(separatorIndex + 1).Trim();
            // keys and values are percent-decoded once, and "+" is kept as "+"
            if (!TryPercentDecode(key, out var decodedKey)
             || StringUtil.IsNullOrWhiteSpace(decodedKey)
             || !TryPercentDecode(rawValue, out var decodedValue))
            {
                (undecodable ??= new()).Add(member);
                continue;
            }

            // trim after decoding too (as DD_TAGS is), so that "key" and "%20key" cannot become two keys that GlobalTags later collapses
            result[decodedKey.Trim()] = decodedValue.Trim();
        }

        if (malformed is null && undecodable is null)
        {
            problems = null;
            return ParsingResult<IDictionary<string, string>>.Success(result);
        }

        var sb = new StringBuilder();
        if (malformed is not null)
        {
            sb.Append("malformed member(s) ").Append(FormatMembers(malformed)).Append(", expected key=value");
        }

        if (undecodable is not null)
        {
            if (sb.Length > 0)
            {
                sb.Append("; ");
            }

            sb.Append("member(s) ").Append(FormatMembers(undecodable)).Append(" that cannot be decoded (invalid percent-encoding, invalid UTF-8, or empty key)");
        }

        problems = sb.ToString();
        return ParsingResult<IDictionary<string, string>>.Failure();
    }

    /// <summary>
    /// Parses <paramref name="value"/> as <see cref="ParseResourceAttributes"/> does, for sources that take a dictionary parser.
    /// A dictionary cannot represent a failure, so a malformed value is returned as an <see cref="InvalidResourceAttributes"/>
    /// instance, which <see cref="IsValidResourceAttributes"/> rejects and which carries the problem description.
    /// </summary>
    internal static IDictionary<string, string> ParseResourceAttributesOrInvalid(string value)
    {
        var result = ParseResourceAttributes(value, out var problems);
        return result.IsValid ? result.Result : new InvalidResourceAttributes(problems);
    }

    internal static bool IsValidResourceAttributes(IDictionary<string, string> attributes)
        => attributes is not InvalidResourceAttributes;

    /// <summary>
    /// Gets the problem description when <paramref name="attributes"/> is the result of a malformed value, otherwise null
    /// </summary>
    internal static string? GetResourceAttributesProblems(object? attributes)
        => (attributes as InvalidResourceAttributes)?.Problems;

    /// <summary>
    /// Strictly percent-decodes <paramref name="value"/>: every '%' must be followed by two hex digits,
    /// and the decoded bytes must be valid UTF-8. '+' is not treated as a space.
    /// </summary>
    internal static bool TryPercentDecode(string value, [NotNullWhen(true)] out string? decoded)
    {
        if (value.IndexOf('%') < 0)
        {
            decoded = value;
            return true;
        }

        var sb = StringBuilderCache.Acquire(value.Length);
        try
        {
            var bytes = new List<byte>();
            var i = 0;
            while (i < value.Length)
            {
                if (value[i] != '%')
                {
                    sb.Append(value[i]);
                    i++;
                    continue;
                }

                // decode a run of consecutive %XX escapes together, so multi-byte UTF-8 sequences are handled
                bytes.Clear();
                while (i < value.Length && value[i] == '%')
                {
                    var high = i + 2 < value.Length ? HexConverter.FromChar(value[i + 1]) : 0xFF;
                    var low = i + 2 < value.Length ? HexConverter.FromChar(value[i + 2]) : 0xFF;
                    if (high == 0xFF || low == 0xFF)
                    {
                        decoded = null;
                        return false;
                    }

                    bytes.Add((byte)((high << 4) | low));
                    i += 3;
                }

                try
                {
                    sb.Append(EncodingHelpers.Utf8NoBom.GetString(bytes.ToArray()));
                }
                catch (ArgumentException)
                {
                    decoded = null;
                    return false;
                }
            }

            decoded = sb.ToString();
            return true;
        }
        finally
        {
            StringBuilderCache.Release(sb);
        }
    }

    /// <summary>
    /// Formats members as a bracketed list of double-quoted strings, for example <c>["a" "b"]</c>.
    /// Quotes, backslashes and non-printable characters are escaped, so that user-supplied configuration
    /// cannot inject raw newlines or other control characters into the log.
    /// </summary>
    private static string FormatMembers(List<string> members)
    {
        var sb = new StringBuilder("[");
        for (var i = 0; i < members.Count; i++)
        {
            if (i > 0)
            {
                sb.Append(' ');
            }

            sb.Append('"');
            var member = members[i];
            for (var j = 0; j < member.Length; j++)
            {
                var c = member[j];
                if (char.IsHighSurrogate(c) && j + 1 < member.Length && char.IsLowSurrogate(member[j + 1]))
                {
                    // a valid surrogate pair is one code point: keep it, unless it is not printable
                    var codePoint = char.ConvertToUtf32(c, member[j + 1]);
                    if (IsPrintable(CharUnicodeInfo.GetUnicodeCategory(member, j)))
                    {
                        sb.Append(c).Append(member[j + 1]);
                    }
                    else
                    {
                        sb.Append("\\U").Append(codePoint.ToString("x8", CultureInfo.InvariantCulture));
                    }

                    j++;
                    continue;
                }

                switch (c)
                {
                    case '"' or '\\':
                        sb.Append('\\').Append(c);
                        break;
                    case '\a':
                        sb.Append("\\a");
                        break;
                    case '\b':
                        sb.Append("\\b");
                        break;
                    case '\f':
                        sb.Append("\\f");
                        break;
                    case '\n':
                        sb.Append("\\n");
                        break;
                    case '\r':
                        sb.Append("\\r");
                        break;
                    case '\t':
                        sb.Append("\\t");
                        break;
                    case '\v':
                        sb.Append("\\v");
                        break;
                    case < ' ' or '\u007f':
                        sb.Append("\\x").Append(((int)c).ToString("x2", CultureInfo.InvariantCulture));
                        break;
                    case ' ':
                        sb.Append(c);
                        break;
                    default:
                        if (char.IsSurrogate(c) || !IsPrintable(CharUnicodeInfo.GetUnicodeCategory(c)))
                        {
                            // includes an unpaired surrogate, which has no valid UTF-8 form
                            sb.Append("\\u").Append(((int)c).ToString("x4", CultureInfo.InvariantCulture));
                        }
                        else
                        {
                            sb.Append(c);
                        }

                        break;
                }
            }

            sb.Append('"');
        }

        return sb.Append(']').ToString();
    }

    // Letters, marks, numbers, punctuation and symbols are printable. The ASCII space is handled by the caller.
    private static bool IsPrintable(UnicodeCategory category)
        => category is not (UnicodeCategory.Control
                         or UnicodeCategory.Format
                         or UnicodeCategory.LineSeparator
                         or UnicodeCategory.ParagraphSeparator
                         or UnicodeCategory.PrivateUse
                         or UnicodeCategory.OtherNotAssigned
                         or UnicodeCategory.SpaceSeparator);

    private sealed class InvalidResourceAttributes(string? problems) : Dictionary<string, string>
    {
        public string? Problems { get; } = problems;
    }
}
