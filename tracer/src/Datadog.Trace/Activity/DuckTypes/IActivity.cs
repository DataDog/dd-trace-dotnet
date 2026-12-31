// <copyright file="IActivity.cs" company="Datadog">
// Unless explicitly stated otherwise all files in this repository are licensed under the Apache 2 License.
// This product includes software developed at Datadog (https://www.datadoghq.com/). Copyright 2017 Datadog, Inc.
// </copyright>

#nullable enable

using System;
using System.Collections.Generic;
using Datadog.Trace.DuckTyping;

namespace Datadog.Trace.Activity.DuckTypes
{
    internal interface IActivity : IDuckType
    {
        /// <summary>
        /// Gets an ID for the activity. If the Activity is using hierarchical IDs, the Id has a hierarchical structure:
        /// '|root-id.id1_id2.id3_' and is generated when Start() is called by appending suffix to Parent.Id
        /// or ParentId; Activity has no Id until it started, but as we only see started IDs, this will always be non null.
        /// </summary>
        /// <remarks>NOTE: this property allocates when using W3C activities, and so should generally not be called
        /// unless you know that you're not using W3C activities (because <see cref="SpanId"/> is null</remarks>
        string Id { get; }

        /// <summary>
        /// Gets the ParentId, as a string calculated from <see cref="Parent"/> or from <see cref="RawParentSpanId"/>.
        /// </summary>
        /// <remarks>NOTE: this property allocates, and so should generally not be called unless the specific returned value is required</remarks>
        string? ParentId { get; }

        // The corresponding property on the Activity object is nullable,
        // but we are guaranteed that the value will not be null once the Activity is started.
        // Since we are only accessing the Activity after it has started, we can treat the value
        // as never having a null value.
        string RootId { get; }

        TimeSpan Duration { get; }

        string? OperationName { get; }

        /// <summary>
        /// Gets the in-process parent Activity, if any. Read its fields with <c>DuckCast&lt;ActivityParent&gt;()</c>,
        /// which copies them by value rather than allocating a proxy.
        /// </summary>
        object? Parent { get; }

        DateTime StartTimeUtc { get; }

        IEnumerable<KeyValuePair<string, string?>> Baggage { get; }

        IEnumerable<KeyValuePair<string, string?>> Tags { get; }

        // TraceId and SpanId are never null when using W3C IDs, but they can be null when using
        // hierarchical IDs. An Activity can use either type of ID.
        // FallbackToBaseTypes because these private fields are declared on Activity, not on any subclass.
        [DuckField(Name = "_traceId", FallbackToBaseTypes = true)]
        string? TraceId { get; set; }

        [DuckField(Name = "_spanId", FallbackToBaseTypes = true)]
        string? SpanId { get; set; }

        [DuckField(Name = "_parentSpanId", FallbackToBaseTypes = true)]
        string? RawParentSpanId { get; set; }

        [DuckField(Name = "_id", FallbackToBaseTypes = true)]
        string? RawId { get; set; }

        [DuckField(Name = "_parentId", FallbackToBaseTypes = true)]
        string? RawParentId { get; set; }

        // [DuckField(Name = "_traceState")] // Access from property so it can look up the Activity hierarchy
        string? TraceStateString { get; set; }

        object AddBaggage(string key, string value);

        object AddTag(string key, string value);

        string? GetBaggageItem(string key);

        object SetEndTime(DateTime endTimeUtc);

        object SetParentId(string parentId);

        object SetStartTime(DateTime startTimeUtc);
    }
}
