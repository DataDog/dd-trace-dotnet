// <copyright file="ActivityScopeStore.cs" company="Datadog">
// Unless explicitly stated otherwise all files in this repository are licensed under the Apache 2 License.
// This product includes software developed at Datadog (https://www.datadoghq.com/). Copyright 2017 Datadog, Inc.
// </copyright>

#nullable enable

using System;
using System.Diagnostics.CodeAnalysis;
using System.Runtime.CompilerServices;
using Datadog.Trace.Activity.DuckTypes;
using Datadog.Trace.SourceGenerators;

namespace Datadog.Trace.Activity.Handlers;

/// <summary>
/// Associates the <see cref="Scope"/> created for an Activity with the Activity instance itself.
/// </summary>
/// <remarks>
/// On DiagnosticSource 5.0+ the scope is stored in the Activity's private <c>_customProperties</c> field using an
/// <see cref="ActivityScopeHolder"/>, which avoids allocating a dictionary entry. If the customer has already set a
/// custom property, the scope is stored with <c>SetCustomProperty</c> instead. Older versions of DiagnosticSource
/// have no custom properties, so they use a <see cref="ConditionalWeakTable{TKey,TValue}"/>.
/// </remarks>
internal static class ActivityScopeStore
{
    [TestingAndPrivateOnly]
    internal const string CustomPropertyKey = "__dd.scope";

    private static readonly ConditionalWeakTable<object, Scope> LegacyScopes = new();

    /// <summary>
    /// Gets the scope previously associated with <paramref name="activity"/>, without removing it.
    /// </summary>
    public static bool TryGet<T>(T activity, [NotNullWhen(true)] out Scope? scope)
        where T : IActivity5
    {
        scope = activity.CustomProperties switch
        {
            null => null,
            ActivityScopeHolder holder => holder.Scope,
            _ => activity.GetCustomProperty(CustomPropertyKey) as Scope,
        };

        return scope is not null;
    }

    /// <summary>
    /// Associates <paramref name="scope"/> with <paramref name="activity"/>.
    /// </summary>
    public static void Attach<T>(T activity, Scope scope)
        where T : IActivity5
    {
        // This isn't atomic, but the Activity has only just started, so nothing should be setting custom properties concurrently
        if (activity.CustomProperties is null)
        {
            activity.CustomProperties = new ActivityScopeHolder(scope);
        }
        else
        {
            // The customer (or another library) has already set a custom property
            activity.SetCustomProperty(CustomPropertyKey, scope);
        }
    }

    /// <summary>
    /// Removes and returns the scope associated with <paramref name="activity"/>. Clearing the reference ensures
    /// that an Activity which is kept alive after it stops (e.g. by an exporter) doesn't keep the trace alive.
    /// </summary>
    public static bool TryTake<T>(T activity, [NotNullWhen(true)] out Scope? scope)
        where T : IActivity5
    {
        switch (activity.CustomProperties)
        {
            case null:
                scope = null;
                return false;

            case ActivityScopeHolder holder:
                scope = holder.Scope;
                holder.Scope = null;
                return scope is not null;

            default:
                scope = activity.GetCustomProperty(CustomPropertyKey) as Scope;
                if (scope is null)
                {
                    return false;
                }

                activity.SetCustomProperty(CustomPropertyKey, null);
                return true;
        }
    }

    /// <summary>
    /// Gets the scope previously associated with a legacy (DiagnosticSource [4.0.4, 5.0)) Activity, without removing it.
    /// </summary>
    public static bool TryGetLegacy(object activity, [NotNullWhen(true)] out Scope? scope)
        => LegacyScopes.TryGetValue(activity, out scope);

    /// <summary>
    /// Associates <paramref name="scope"/> with a legacy (DiagnosticSource [4.0.4, 5.0)) Activity.
    /// </summary>
    public static void AttachLegacy(object activity, Scope scope)
    {
        try
        {
            LegacyScopes.Add(activity, scope);
        }
        catch (ArgumentException)
        {
            // Already attached (a concurrent start of the same Activity). Keep the first scope.
        }
    }

    /// <summary>
    /// Removes and returns the scope associated with a legacy (DiagnosticSource [4.0.4, 5.0)) Activity.
    /// </summary>
    public static bool TryTakeLegacy(object activity, [NotNullWhen(true)] out Scope? scope)
    {
        if (LegacyScopes.TryGetValue(activity, out scope) && LegacyScopes.Remove(activity))
        {
            return true;
        }

        scope = null;
        return false;
    }
}
