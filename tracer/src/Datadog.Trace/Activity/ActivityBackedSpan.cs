// <copyright file="ActivityBackedSpan.cs" company="Datadog">
// Unless explicitly stated otherwise all files in this repository are licensed under the Apache 2 License.
// This product includes software developed at Datadog (https://www.datadoghq.com/). Copyright 2017 Datadog, Inc.
// </copyright>

using System;
using System.Collections.Generic;
using System.Threading;
using Datadog.Trace.Debugger;
using Datadog.Trace.Logging;
using Datadog.Trace.Tagging;
using Datadog.Trace.Telemetry;

namespace Datadog.Trace.Activity;

/// <summary>
/// Uses the application's Activity as live storage and owns the remaining Datadog metadata.
/// This implementation never allocates or retains an inner Span.
/// </summary>
internal sealed class ActivityBackedSpan : TraceSpan
{
    private static readonly IDatadogLogger Log = DatadogLogging.GetLoggerFor<ActivityBackedSpan>();
    private readonly ActivityBackingStore _activityBackingStore;
    private int _isFinished;
    private List<SpanLink> _spanLinks;
    private ITags _tags;

    internal ActivityBackedSpan(ActivityBackingStore activityBackingStore, bool openTelemetrySemanticsEnabled, ITags tags = null, IEnumerable<SpanLink> links = null)
    {
        _activityBackingStore = activityBackingStore;
        activityBackingStore.OpenTelemetrySemanticsEnabled = openTelemetrySemanticsEnabled;
        Tags = tags ?? activityBackingStore;
        OpenTelemetrySemanticsEnabled = openTelemetrySemanticsEnabled;
        if (links is not null)
        {
            _spanLinks = [..links];
        }
    }

    internal override string OperationName { get; set; }

    internal override string Type { get; set; }

    internal override bool Error { get; set; }

    internal override bool OpenTelemetrySemanticsEnabled { get; }

    internal override ITags Tags
    {
        get => _tags;
        set
        {
            _tags = value;
            _activityBackingStore.IntegrationTags = ReferenceEquals(value, _activityBackingStore) ? null : value;
        }
    }

    internal override ITags TagStorage => _activityBackingStore;

    internal override SpanContext Context => _activityBackingStore.Context;

    internal override List<SpanLink> SpanLinks => _spanLinks;

    internal override IReadOnlyCollection<SpanEvent> SpanEvents => _activityBackingStore.Events;

    internal override ActivityBackingStore ActivityBackingStore => _activityBackingStore;

    internal override string ResourceName
    {
        get => _activityBackingStore.ResourceName;
        set => _activityBackingStore.ResourceName = value ?? OperationName;
    }

    internal override DateTimeOffset StartTime => new(_activityBackingStore.StartTimeUtc);

    internal override TimeSpan Duration => _activityBackingStore.Duration;

    internal override bool IsFinished => Volatile.Read(ref _isFinished) != 0;

    internal override void Finish(TimeSpan duration)
    {
        if (Interlocked.CompareExchange(ref _isFinished, 1, 0) != 0)
        {
            return;
        }

        if (IsRootSpan)
        {
            DebuggerManager.Instance.ExceptionReplay?.EndRequest();
        }

        _activityBackingStore.Finish(duration);
        Context.TraceContext.CloseSpan(this);
        TelemetryFactory.Metrics.RecordCountSpanFinished();
    }

    internal override void SetStartTime(DateTimeOffset startTime) => _activityBackingStore.Activity.SetStartTime(startTime.UtcDateTime);

    internal override void SetDuration(TimeSpan duration) => _activityBackingStore.Duration = duration;

    internal override TraceSpan AddLink(SpanLink spanLink)
    {
        // DiagnosticSource 6-8 only accepts Activity links at creation; Activity.AddLink
        // is available starting in version 9. Keep Datadog's mutable link storage until
        // we define how to support links added after creation across these versions.
        if (IsFinished)
        {
            Log.Warning("AddLink should not be called after the span was closed");
            return this;
        }

        (_spanLinks ??= []).Add(spanLink);
        return this;
    }

    internal override void AddEvent(SpanEvent spanEvent)
    {
        if (IsFinished)
        {
            Log.Warning("Attempted to add an event to a finished span");
            return;
        }

        _activityBackingStore.AddEvent(spanEvent);
    }
}
