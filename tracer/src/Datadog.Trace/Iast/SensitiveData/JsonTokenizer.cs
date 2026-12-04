// <copyright file="JsonTokenizer.cs" company="Datadog">
// Unless explicitly stated otherwise all files in this repository are licensed under the Apache 2 License.
// This product includes software developed at Datadog (https://www.datadoghq.com/). Copyright 2017 Datadog, Inc.
// </copyright>

using System;
using System.Collections.Generic;
using System.IO;
using System.Text.RegularExpressions;
using Datadog.Trace.Configuration;
using Datadog.Trace.SourceGenerators;
using Datadog.Trace.Util;
using Datadog.Trace.Util.Json;
using Datadog.Trace.Vendors.Newtonsoft.Json;

#nullable enable

namespace Datadog.Trace.Iast.SensitiveData;

internal sealed class JsonTokenizer : ITokenizer
{
    [TestingAndPrivateOnly]
    internal const string SourceValueRegexString =
        @"(?i)bearer\s+[a-z0-9\._\-]+|token:[a-z0-9]{13}|gh[opsu]_[0-9a-zA-Z]{36}|"
        + EvidenceRedactor.JwtRedactionRegex
        + @"|[\-]{5}BEGIN[a-z\s]+PRIVATE\sKEY[\-]{5}[^\-]+[\-]{5}END[a-z\s]+PRIVATE\sKEY|ssh-rsa\s*[a-z0-9\/\.+]{100,}";

    private Regex _sourceValueRegex;

    public JsonTokenizer(TimeSpan timeout)
    {
        _sourceValueRegex = new Regex(SourceValueRegexString, RegexOptions.Compiled | RegexOptions.IgnoreCase, timeout);
    }

    public List<Range> GetTokens(Evidence evidence, IntegrationId? integrationId = null)
    {
        var value = evidence.Value;
        if (value is null) { return []; }

        // Remove new lines from the value by space
        // to get the correct position of the token with the .LinePosition property
        value = value.Replace('\n', ' ');

        var redactedRanges = new List<Range>();
        using var sr = new StringReader(value);
        using var reader = new JsonTextReader(sr) { ArrayPool = JsonArrayPool.Shared };

        while (reader.Read())
        {
            switch (reader.TokenType)
            {
                case JsonToken.String:
                case JsonToken.Integer:
                case JsonToken.Float:
                case JsonToken.Boolean:
                    RedactValue(reader, redactedRanges);
                    break;

                case JsonToken.PropertyName:
                    if (!RedactKey(value, reader, redactedRanges))
                    {
                        return [new Range(0, value.Length)];
                    }

                    break;
            }
        }

        return redactedRanges;
    }

    private static void RedactValue(JsonTextReader reader, List<Range> ranges)
    {
        var readerValue = reader.Value?.ToString();
        if (readerValue is null)
        {
            return;
        }

        var length = readerValue.Length;
        var stringOffset = reader.TokenType == JsonToken.String ? 1 : 0; // offset to account for the closing quote
        var start = reader.LinePosition - length - stringOffset;
        ranges.Add(new Range(start, length));
    }

    private bool RedactKey(string value, JsonTextReader reader, List<Range> ranges)
    {
        var readerValue = reader.Value?.ToString();
        if (readerValue is null ||
            (readerValue.Length <= EvidenceRedactor.MaxRedactionValueLength && !_sourceValueRegex.IsMatch(readerValue)))
        {
            return true;
        }

        // Guards to not iterate over the previous ranges in case of a malformed JSON
        var minPosition = ranges.Count > 0 ? ranges[ranges.Count - 1].Start + ranges[ranges.Count - 1].Length : -1;

        // The current position is at the end of the property name, on the ':' character
        // We need to go back to the closing quote of the property name
        var end = Math.Min(reader.LinePosition - 1, value.Length - 1);
        while (end > minPosition && value[end] != '"' && value[end] != '\'')
        {
            end--;
        }

        if (end <= minPosition || (value[end] != '"' && value[end] != '\''))
        {
            return false;
        }

        var quoteChar = value[end];
        var openQuote = end - 1;
        while (openQuote > minPosition)
        {
            if (value[openQuote] == quoteChar)
            {
                var backslashCount = 0;
                for (var j = openQuote - 1; j > minPosition && value[j] == '\\'; j--)
                {
                    backslashCount++;
                }

                if ((backslashCount & 1) == 0)
                {
                    break;
                }
            }

            openQuote--;
        }

        if (openQuote <= minPosition || value[openQuote] != quoteChar)
        {
            return false;
        }

        var start = openQuote + 1;
        ranges.Add(new Range(start, end - start));
        return true;
    }
}
