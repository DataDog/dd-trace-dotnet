// <copyright file="ActivityBackedSpan.cs" company="Datadog">
// Unless explicitly stated otherwise all files in this repository are licensed under the Apache 2 License.
// This product includes software developed at Datadog (https://www.datadoghq.com/). Copyright 2017 Datadog, Inc.
// </copyright>

using System;
using System.Threading;
using Datadog.Trace.Debugger;
using Datadog.Trace.Logging;
using Datadog.Trace.Telemetry;

namespace Datadog.Trace.Activity;

/// <summary>
/// Uses the application's Activity as live storage while retaining Datadog metadata semantics.
/// The metadata Span never enters the pipeline; all consumers retain this implementation.
/// </summary>
internal sealed class ActivityBackedSpan : TraceSpan
{
    private static readonly IDatadogLogger Log = DatadogLogging.GetLoggerFor<ActivityBackedSpan>();
    private readonly ActivityBackingStore _activityBackingStore;
    private int _isFinished;

    internal ActivityBackedSpan(ActivityBackingStore activityBackingStore, bool openTelemetrySemanticsEnabled)
        : base(new Span(activityBackingStore.Context, new DateTimeOffset(activityBackingStore.Activity.StartTimeUtc), activityBackingStore, openTelemetrySemanticsEnabled: openTelemetrySemanticsEnabled))
    {
        _activityBackingStore = activityBackingStore;
        RegisterAdapter();
    }

    internal override ActivityBackingStore ActivityBackingStore => _activityBackingStore;

    internal override string ResourceName
    {
        get => _activityBackingStore.Activity.DisplayName;
        set => _activityBackingStore.Activity.DisplayName = value ?? OperationName;
    }

    internal override DateTimeOffset StartTime => new(_activityBackingStore.Activity.StartTimeUtc);

    internal override TimeSpan Duration => _activityBackingStore.Activity.Duration;

    internal override bool IsFinished => Volatile.Read(ref _isFinished) != 0;

    internal override ISpan SetTag(string key, string value) => IsFinished ? this : base.SetTag(key, value);

    internal override void Finish() => Finish(Context.TraceContext.Clock.ElapsedSince(StartTime));

    internal override void Finish(DateTimeOffset finishTimestamp) => Finish(finishTimestamp - StartTime);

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

    internal override void SetException(Exception exception, bool markAsError)
    {
        if (exception != null && exception is not AppSec.BlockException)
        {
            if (markAsError)
            {
                Error = true;
            }

            try
            {
                // for AggregateException, use the first inner exception until we can support multiple errors.
                // there will be only one error in most cases, and even if there are more and we lose
                // the other ones, it's still better than the generic "one or more errors occurred" message.
                if (exception is AggregateException { InnerExceptions.Count: > 0 } aggregateException)
                {
                    exception = aggregateException.InnerExceptions[0];
                }

                if (OpenTelemetrySemanticsEnabled)
                {
                    AddEvent(new SpanEvent(
                        OtlpHelpers.OpenTelemetryException,
                        attributes:
                        [
                            new(OtlpHelpers.OpenTelemetryErrorType, exception.GetType().ToString()),
                            new(OtlpHelpers.OpenTelemetryErrorMsg, exception.Message),
                            new(OtlpHelpers.OpenTelemetryErrorStack, exception.ToString()),
                        ]));
                }
                else
                {
                    SetTag(Trace.Tags.ErrorMsg, exception.Message);
                    SetTag(Trace.Tags.ErrorType, exception.GetType().ToString());
                    SetTag(Trace.Tags.ErrorStack, exception.ToString());
                }

                DebuggerManager.Instance.ExceptionReplay?.Report(this, exception);
            }
            catch (Exception ex)
            {
                // We have found rare cases where exception.ToString() throws an exception, such as in a FileNotFoundException
                Log.Warning(ex, "Error setting exception tags on span {SpanId} in trace {TraceId128}", SpanId, TraceId128);
            }
        }
    }

    internal override void SetStartTime(DateTimeOffset startTime) => _activityBackingStore.Activity.SetStartTime(startTime.UtcDateTime);

    internal override void SetDuration(TimeSpan duration) => _activityBackingStore.Activity.Duration = duration;

    internal override TraceSpan AddLink(SpanLink spanLink) => IsFinished ? this : base.AddLink(spanLink);

    internal override void AddEvent(SpanEvent spanEvent)
    {
        if (!IsFinished)
        {
            base.AddEvent(spanEvent);
        }
    }
}
