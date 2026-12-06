// <copyright file="IActivitySourceStart.cs" company="Datadog">
// Unless explicitly stated otherwise all files in this repository are licensed under the Apache 2 License.
// This product includes software developed at Datadog (https://www.datadoghq.com/). Copyright 2017 Datadog, Inc.
// </copyright>

#nullable enable

using Datadog.Trace.DuckTyping;

namespace Datadog.Trace.Activity.DuckTypes
{
    // Runtime dependency: NotifyActivityStart is an internal DiagnosticSource method.
    // The reserved-ID path relies on it notifying ActivityStarted without rerunning
    // sampling or regenerating IDs. Revalidate its signature and behavior on upgrades.
    internal interface IActivitySourceStart : IDuckType
    {
        [Duck(ParameterTypeNames = new[] { "System.Diagnostics.Activity" })]
        void NotifyActivityStart(object activity);
    }
}
