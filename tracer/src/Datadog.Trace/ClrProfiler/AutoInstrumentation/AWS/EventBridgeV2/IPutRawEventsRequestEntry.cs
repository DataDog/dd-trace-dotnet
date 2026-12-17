// <copyright file="IPutRawEventsRequestEntry.cs" company="Datadog">
// Unless explicitly stated otherwise all files in this repository are licensed under the Apache 2 License.
// This product includes software developed at Datadog (https://www.datadoghq.com/). Copyright 2017 Datadog, Inc.
// </copyright>

#nullable enable

using System.Collections.Generic;
using System.IO;

namespace Datadog.Trace.ClrProfiler.AutoInstrumentation.AWS.EventBridgeV2
{
    /// <summary>
    /// Duck type for Amazon.EventBridgeV2.Model.PutRawEventsRequestEntry
    /// </summary>
    internal interface IPutRawEventsRequestEntry
    {
        MemoryStream? Data { get; set; }

        Dictionary<string, string>? Metadata { get; set; }

        object? SystemMetadata { get; }
    }
}
