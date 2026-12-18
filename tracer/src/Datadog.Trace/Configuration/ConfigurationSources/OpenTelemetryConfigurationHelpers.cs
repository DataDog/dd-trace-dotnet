// <copyright file="OpenTelemetryConfigurationHelpers.cs" company="Datadog">
// Unless explicitly stated otherwise all files in this repository are licensed under the Apache 2 License.
// This product includes software developed at Datadog (https://www.datadoghq.com/). Copyright 2017 Datadog, Inc.
// </copyright>

#nullable enable

using System;
using System.Collections.Generic;
using System.Diagnostics.CodeAnalysis;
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
    /// and <paramref name="problems"/> describes the offending members, matching dd-trace-go.
    /// https://opentelemetry.io/docs/specs/otel/resource/sdk/#specifying-resource-information-via-an-environment-variable
    /// </summary>
    /// <param name="value">The raw value of the environment variable</param>
    /// <param name="problems">null on success, otherwise a description of the malformed members</param>
    internal static ParsingResult<IDictionary<string, string>> ParseResourceAttributes(string value, out string? problems)
    {
        var result = new Dictionary<string, string>(StringComparer.Ordinal);
        List<string>? malformed = null;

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
            if (key.Length == 0)
            {
                (malformed ??= new()).Add(member);
                continue;
            }

            result[key] = rawValue;
        }

        if (malformed is null)
        {
            problems = null;
            return ParsingResult<IDictionary<string, string>>.Success(result);
        }

        problems = $"malformed member(s) {FormatMembers(malformed)}, expected key=value";
        return ParsingResult<IDictionary<string, string>>.Failure();
    }

    // Mirrors Go's %q on a []string: ["a" "b"], with '"' and '\' escaped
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
            foreach (var c in members[i])
            {
                if (c is '"' or '\\')
                {
                    sb.Append('\\');
                }

                sb.Append(c);
            }

            sb.Append('"');
        }

        return sb.Append(']').ToString();
    }
}
