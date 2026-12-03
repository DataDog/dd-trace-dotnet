// <copyright file="IW3CActivity.cs" company="Datadog">
// Unless explicitly stated otherwise all files in this repository are licensed under the Apache 2 License.
// This product includes software developed at Datadog (https://www.datadoghq.com/). Copyright 2017 Datadog, Inc.
// </copyright>

#nullable enable

using Datadog.Trace.DuckTyping;

namespace Datadog.Trace.Activity.DuckTypes
{
    internal interface IW3CActivity : IActivity
    {
        // Note that TraceId and SpanId will not be null when using W3C IDs, but they
        // _Can_ be nullable when using Hierarchical IDs. Also note that IW3CActivity
        // could be using _either_ type of ID
        // Runtime dependency: these are private DiagnosticSource fields, not public
        // writable ID properties. Field names/layout and formatted-ID caching can
        // change; ActivityBackingStore's reserved-ID start path depends on them.
        [DuckField(Name = "_traceId")]
        string? TraceId { get; set; }

        [DuckField(Name = "_spanId")]
        string? SpanId { get; set; }

        [DuckField(Name = "_parentSpanId")]
        string? RawParentSpanId { get; set; }

        [DuckField(Name = "_id")]
        string? RawId { get; set; }

        [DuckField(Name = "_parentId")]
        string? RawParentId { get; set; }

        // [DuckField(Name = "_traceState")] // Access from property so it can look up the Activity hierarchy
        string? TraceStateString { get; set; }
    }
}
