// <copyright file="IPutEventsRequestEntry.cs" company="Datadog">
// Unless explicitly stated otherwise all files in this repository are licensed under the Apache 2 License.
// This product includes software developed at Datadog (https://www.datadoghq.com/). Copyright 2017 Datadog, Inc.
// </copyright>

#nullable enable

using System.Collections;

namespace Datadog.Trace.ClrProfiler.AutoInstrumentation.AWS.EventBridgeV2
{
    /// <summary>
    /// Duck type for Amazon.EventBridgeV2.Model.PutEventsRequestEntry
    /// </summary>
    internal interface IPutEventsRequestEntry
    {
        string? Source { get; }

        string? DetailType { get; }

        string? Detail { get; set; }

        IList? Resources { get; }
    }
}
