// <copyright file="ConditionConfiguration.cs" company="Datadog">
// Unless explicitly stated otherwise all files in this repository are licensed under the Apache 2 License.
// This product includes software developed at Datadog (https://www.datadoghq.com/). Copyright 2017 Datadog, Inc.
// </copyright>

#nullable enable

using System;
using System.Collections.Generic;
using System.Globalization;
using System.Text.RegularExpressions;
using Datadog.Trace.SourceGenerators;
using Datadog.Trace.Vendors.Newtonsoft.Json.Linq;

namespace Datadog.Trace.FeatureFlags.Rcm.Model;

internal sealed class ConditionConfiguration
{
    private Regex? _regex;
    private object? _value;

    public ConditionOperator? Operator { get; set; }

    public string? Attribute { get; set; }

    public object? Value
    {
        get => _value;
        set
        {
            _value = value;

            // A JArray gets an index of the list as it is now, rebuilt on each assignment; any other
            // value keeps the scan. The parser assigns the value while it reads the configuration.
            Membership = value is JArray list ? MembershipIndex.Build(list) : null;
        }
    }

    internal MembershipIndex? Membership { get; private set; }

    /// <summary>Leaves only the scan, which the tests compare the index with.</summary>
    [TestingAndPrivateOnly]
    internal void DropMembership() => Membership = null;

    internal bool MatchesRegex(object attributeValue)
    {
        if (_regex == null)
        {
            var pattern = Value?.ToString() ?? string.Empty;
            if (pattern is not { Length: > 0 })
            {
                throw new FormatException("Condition value can not be null nor empty");
            }

            if (pattern.StartsWith("(?u)", StringComparison.Ordinal))
            {
                pattern = pattern.Substring(4);
            }

            pattern = pattern.Replace("[:alnum:]", @"\p{L}\p{N}");

            try
            {
                _regex = new Regex(pattern, RegexOptions.Compiled);
            }
            catch (ArgumentException ex)
            {
                throw new FormatException($"Invalid regex pattern: {pattern}", ex);
            }
        }

        try
        {
            return _regex.IsMatch(ToString(attributeValue));
        }
        catch
        {
            return false;
        }

        static string ToString(object attributeValue)
        {
            if (attributeValue is null) { return string.Empty; }
            if (attributeValue is bool boolValue) { return boolValue ? "true" : "false"; }
            return Convert.ToString(attributeValue, CultureInfo.InvariantCulture) ?? string.Empty;
        }
    }
}
