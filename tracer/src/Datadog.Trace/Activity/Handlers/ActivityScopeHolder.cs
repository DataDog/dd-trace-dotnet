// <copyright file="ActivityScopeHolder.cs" company="Datadog">
// Unless explicitly stated otherwise all files in this repository are licensed under the Apache 2 License.
// This product includes software developed at Datadog (https://www.datadoghq.com/). Copyright 2017 Datadog, Inc.
// </copyright>

#nullable enable

using System.Collections.Generic;

namespace Datadog.Trace.Activity.Handlers;

/// <summary>
/// Installed as an Activity's <c>_customProperties</c> dictionary so the Activity can carry its <see cref="Scope"/>
/// without allocating a dictionary entry. The base dictionary is left untouched (and so allocates no buckets)
/// unless customer code calls <c>Activity.SetCustomProperty</c>, which keeps working as normal.
/// </summary>
internal sealed class ActivityScopeHolder : Dictionary<string, object>
{
    public ActivityScopeHolder(Scope scope)
    {
        Scope = scope;
    }

    public Scope? Scope { get; set; }
}
