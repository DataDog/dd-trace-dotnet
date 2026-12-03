// <copyright file="IActivity6.cs" company="Datadog">
// Unless explicitly stated otherwise all files in this repository are licensed under the Apache 2 License.
// This product includes software developed at Datadog (https://www.datadoghq.com/). Copyright 2017 Datadog, Inc.
// </copyright>

#nullable enable

using System;

namespace Datadog.Trace.Activity.DuckTypes
{
    internal interface IActivity6 : IActivity5
    {
        ActivityStatusCode Status { get; }

        string StatusDescription { get; }

        IActivityContext Context { get; }

        object? Current { get; set; }

        // Activity's duration setter is non-public; duck typing provides access to it.
        // This depends on DiagnosticSource's implementation and must be checked on
        // upgrades together with ActivityBackingStore.Finish's Stop/sentinel logic.
        new TimeSpan Duration { get; set; }

        object Start();

        void Stop();

        object SetTag(string key, object? value);

        object? GetTagItem(string key);
    }
}
