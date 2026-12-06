// <copyright file="IActivityStart.cs" company="Datadog">
// Unless explicitly stated otherwise all files in this repository are licensed under the Apache 2 License.
// This product includes software developed at Datadog (https://www.datadoghq.com/). Copyright 2017 Datadog, Inc.
// </copyright>

#nullable enable

using Datadog.Trace.DuckTyping;

namespace Datadog.Trace.Activity.DuckTypes
{
    // Runtime dependency: these private members implement part of Activity.Start.
    // Names, signatures, and start ordering are verified with DiagnosticSource 6+;
    // revalidate them on upgrades. Kept separate from general Activity proxies so
    // only the reserved-ID start path requires these implementation details.
    internal interface IActivityStart : IDuckType
    {
        [DuckField(Name = "_previousActiveActivity", FallbackToBaseTypes = true)]
        object? PreviousActiveActivity { get; set; }

        void GenerateW3CId();
    }
}
