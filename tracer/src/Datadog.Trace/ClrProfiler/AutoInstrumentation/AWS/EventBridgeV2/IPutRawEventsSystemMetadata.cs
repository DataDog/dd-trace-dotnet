// <copyright file="IPutRawEventsSystemMetadata.cs" company="Datadog">
// Unless explicitly stated otherwise all files in this repository are licensed under the Apache 2 License.
// This product includes software developed at Datadog (https://www.datadoghq.com/). Copyright 2017 Datadog, Inc.
// </copyright>

#nullable enable

namespace Datadog.Trace.ClrProfiler.AutoInstrumentation.AWS.EventBridgeV2
{
    /// <summary>
    /// Duck type for Amazon.EventBridgeV2.Model.PutRawEventsSystemMetadata
    /// </summary>
    internal interface IPutRawEventsSystemMetadata
    {
        string? ContentType { get; }
    }
}
