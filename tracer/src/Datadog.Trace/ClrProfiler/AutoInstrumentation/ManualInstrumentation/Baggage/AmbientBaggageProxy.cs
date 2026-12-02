// <copyright file="AmbientBaggageProxy.cs" company="Datadog">
// Unless explicitly stated otherwise all files in this repository are licensed under the Apache 2 License.
// This product includes software developed at Datadog (https://www.datadoghq.com/). Copyright 2017 Datadog, Inc.
// </copyright>

#nullable enable

using System.Collections;
using System.Collections.Generic;
using Datadog.Trace.Util;

namespace Datadog.Trace.ClrProfiler.AutoInstrumentation.ManualInstrumentation.Baggage;

/// <summary>
/// Stateless copy-on-write proxy for <c>Datadog.Trace.Manual.Baggage.Current</c>.
/// Reads delegate to the current execution context's <see cref="Trace.Baggage"/>, while writes
/// clone and replace <see cref="Trace.Baggage.Current"/> so mutations do not leak across
/// awaited async helpers or forked execution contexts.
/// </summary>
/// <remarks>
/// Because <c>Baggage.Current</c> always returns this singleton ambient proxy, storing
/// <c>var saved = Baggage.Current</c> does not capture a point-in-time snapshot; callers that
/// need to save and restore entries should copy them (for example, into a new dictionary).
/// </remarks>
internal sealed class AmbientBaggageProxy : IDictionary<string, string?>
{
    public static readonly AmbientBaggageProxy Instance = new();

    private static readonly IDictionary<string, string?> EmptyBaggage = new Trace.Baggage();

    private AmbientBaggageProxy()
    {
    }

    public int Count => Trace.Baggage.CurrentOrDefault?.Count ?? 0;

    public bool IsReadOnly => false;

    public ICollection<string> Keys => CurrentOrEmpty.Keys;

    public ICollection<string?> Values => CurrentOrEmpty.Values;

    private static IDictionary<string, string?> CurrentOrEmpty => Trace.Baggage.CurrentOrDefault ?? EmptyBaggage;

    public string? this[string key]
    {
        get => CurrentOrEmpty[key];
        set
        {
            var updated = Trace.Baggage.CurrentOrDefault?.Clone() ?? new Trace.Baggage();
            updated[key] = value;
            Trace.Baggage.Current = updated;
        }
    }

    public void Add(string key, string? value)
    {
        var updated = Trace.Baggage.CurrentOrDefault?.Clone() ?? new Trace.Baggage();
        updated.Add(key, value);
        Trace.Baggage.Current = updated;
    }

    public void Add(KeyValuePair<string, string?> item)
        => Add(item.Key, item.Value);

    public bool Remove(string key)
    {
        if (key is null)
        {
            ThrowHelper.ThrowArgumentNullException(nameof(key));
        }

        var current = Trace.Baggage.CurrentOrDefault;
        if (current is null || !((IDictionary<string, string?>)current).ContainsKey(key))
        {
            return false;
        }

        var updated = current.Clone();
        if (!updated.Remove(key))
        {
            return false;
        }

        Trace.Baggage.Current = updated;
        return true;
    }

    public bool Remove(KeyValuePair<string, string?> item)
    {
        if (item.Key is null)
        {
            ThrowHelper.ThrowArgumentNullException(nameof(item));
        }

        var current = Trace.Baggage.CurrentOrDefault;
        if (current is null || !((ICollection<KeyValuePair<string, string?>>)current).Contains(item))
        {
            return false;
        }

        var updated = current.Clone();
        if (!((ICollection<KeyValuePair<string, string?>>)updated).Remove(item))
        {
            return false;
        }

        Trace.Baggage.Current = updated;
        return true;
    }

    public void Clear()
    {
        if (Trace.Baggage.CurrentOrDefault is not null)
        {
            Trace.Baggage.Current = new Trace.Baggage();
        }
    }

    public bool ContainsKey(string key) => CurrentOrEmpty.ContainsKey(key);

    public bool TryGetValue(string key, out string? value) => CurrentOrEmpty.TryGetValue(key, out value);

    public bool Contains(KeyValuePair<string, string?> item) => CurrentOrEmpty.Contains(item);

    public void CopyTo(KeyValuePair<string, string?>[] array, int arrayIndex) => CurrentOrEmpty.CopyTo(array, arrayIndex);

    public IEnumerator<KeyValuePair<string, string?>> GetEnumerator() => CurrentOrEmpty.GetEnumerator();

    IEnumerator IEnumerable.GetEnumerator() => GetEnumerator();
}
