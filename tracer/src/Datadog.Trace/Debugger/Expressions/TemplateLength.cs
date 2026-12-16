// <copyright file="TemplateLength.cs" company="Datadog">
// Unless explicitly stated otherwise all files in this repository are licensed under the Apache 2 License.
// This product includes software developed at Datadog (https://www.datadoghq.com/). Copyright 2017 Datadog, Inc.
// </copyright>

#nullable enable

using System.Text;

namespace Datadog.Trace.Debugger.Expressions;

/// <summary>
/// Caps a rendered template: a log message or a span decoration value.
/// </summary>
internal static class TemplateLength
{
    // Java, Node and Go cap log messages at 8192. 8192 UTF-16 characters are at most 24,576 UTF-8 bytes,
    // so a decoration value also stays under the agent's 25,000-byte limit for span tags.
    internal const int MaxLength = 8192;

    internal const string TruncationMarker = "...";

    /// <summary>
    /// Appends as much of <paramref name="value"/> as fits in <see cref="MaxLength"/>.
    /// When it doesn't all fit, also appends <see cref="TruncationMarker"/> and returns false: the caller stops rendering.
    /// </summary>
    internal static bool AppendCapped(StringBuilder builder, string? value)
    {
        if (value is null)
        {
            return true;
        }

        var remaining = MaxLength - builder.Length;
        if (value.Length <= remaining)
        {
            builder.Append(value);
            return true;
        }

        if (remaining > 0)
        {
            builder.Append(value, 0, remaining);
        }

        // Don't leave half a surrogate pair, from this value or an earlier one.
        if (builder.Length > 0 && char.IsHighSurrogate(builder[builder.Length - 1]))
        {
            builder.Length--;
        }

        builder.Append(TruncationMarker);
        return false;
    }

    /// <summary>
    /// Cuts a value inside a dump to <see cref="MaxLength"/>, so a dump doesn't copy a large string whole.
    /// Adds no marker: a dump holding a cut value is longer than <see cref="MaxLength"/>, so <see cref="AppendCapped"/> marks it.
    /// </summary>
    internal static string? Truncate(string? value)
    {
        return value is null || value.Length <= MaxLength ? value : value.Substring(0, CutLength(value, MaxLength));
    }

    // Don't split a surrogate pair.
    private static int CutLength(string value, int length)
    {
        return char.IsHighSurrogate(value[length - 1]) ? length - 1 : length;
    }
}
