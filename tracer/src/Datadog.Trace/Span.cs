// <copyright file="Span.cs" company="Datadog">
// Unless explicitly stated otherwise all files in this repository are licensed under the Apache 2 License.
// This product includes software developed at Datadog (https://www.datadoghq.com/). Copyright 2017 Datadog, Inc.
// </copyright>

using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Runtime.CompilerServices;
using System.Threading;
using Datadog.Trace.Activity;
using Datadog.Trace.Debugger;
using Datadog.Trace.Debugger.ExceptionAutoInstrumentation;
using Datadog.Trace.ExtensionMethods;
using Datadog.Trace.Logging;
using Datadog.Trace.OpenTelemetry.Traces;
using Datadog.Trace.Sampling;
using Datadog.Trace.Tagging;
using Datadog.Trace.Telemetry;
using Datadog.Trace.Util;
using Datadog.Trace.Vendors.Serilog.Events;

namespace Datadog.Trace
{
    /// <summary>
    /// A Span represents a logical unit of work in the system. It may be
    /// related to other spans by parent/children relationships. The span
    /// tracks the duration of an operation as well as associated metadata in
    /// the form of a resource name, a service name, and user defined tags.
    /// </summary>
    internal sealed partial class Span : ISpan
    {
        private static readonly IDatadogLogger Log = DatadogLogging.GetLoggerFor<Span>();
        private static readonly bool IsLogLevelDebugEnabled = Log.IsEnabled(LogEventLevel.Debug);

        private int _isFinished;
        private Status _status;
        private string _fallbackErrorMsg;
        private SpinLock _statusLock = new(enableThreadOwnerTracking: false);

        internal Span(SpanContext context, DateTimeOffset? start)
            : this(context, start, null)
        {
        }

        internal Span(SpanContext context, DateTimeOffset? start, ITags tags, IEnumerable<SpanLink> links = null, bool openTelemetrySemanticsEnabled = false)
        {
            Tags = tags ?? new TagsList();
            Context = context;
            StartTime = start ?? Context.TraceContext.Clock.UtcNow;
            OpenTelemetrySemanticsEnabled = openTelemetrySemanticsEnabled;

            if (links is not null)
            {
                // We're in the constructor, so doing a direct replace allows optimizations vs using AddLink()
                SpanLinks = [..links];
            }

            if (IsLogLevelDebugEnabled)
            {
                WriteCtorDebugMessage();
            }
        }

        /// <summary>
        /// Gets or sets operation name
        /// </summary>
        internal string OperationName { get; set; }

        /// <summary>
        /// Gets or sets the resource name
        /// </summary>
        internal string ResourceName { get; set; }

        /// <summary>
        /// Gets or sets the type of request this span represents (ex: web, db).
        /// Not to be confused with span kind.
        /// </summary>
        /// <seealso cref="SpanTypes"/>
        internal string Type { get; set; }

        /// <summary>
        /// Gets the status of this span.
        /// </summary>
        internal Status Status
        {
            get
            {
                var lockTaken = false;
                try
                {
                    _statusLock.Enter(ref lockTaken);
                    return _status;
                }
                finally
                {
                    if (lockTaken)
                    {
                        _statusLock.Exit(useMemoryBarrier: false);
                    }
                }
            }
        }

        /// <summary>
        /// Gets a value indicating whether this span represents an error.
        /// The private setter exists as the backing entry point for <see cref="ISpan.Error"/>
        /// and Datadog.Trace.Manual duck-typing. Internal code should call <see cref="SetStatus"/> instead.
        /// </summary>
        internal bool Error
        {
            get => Status.StatusCode == StatusCode.Error;
            private set
            {
                var lockTaken = false;
                try
                {
                    _statusLock.Enter(ref lockTaken);
                    if (value)
                    {
                        if (_status.StatusCode != StatusCode.Error)
                        {
                            _status = Status.Error.WithDescription(_fallbackErrorMsg);
                            _fallbackErrorMsg = null;
                        }
                    }
                    else if (_status.StatusCode == StatusCode.Error)
                    {
                        _status = Status.Unset;
                        _fallbackErrorMsg = null;
                    }
                }
                finally
                {
                    if (lockTaken)
                    {
                        _statusLock.Exit();
                    }
                }
            }
        }

        /// <summary>
        /// Gets a value indicating whether OpenTelemetry trace semantics are enabled for this span.
        /// </summary>
        internal bool OpenTelemetrySemanticsEnabled { get; }

        /// <summary>
        /// Gets or sets the service name.
        /// The setter marks the source as manual ("m") and exists as the
        /// duck-typed entry point for Datadog.Trace.Manual.dll users.
        /// Internal code should call <see cref="SetService"/> with an explicit source instead.
        /// </summary>
        internal string ServiceName
        {
            get => Context.ServiceName;
            [Obsolete("Use SetService(serviceName, source) instead to explicitly provide a source.")]
            set => SetService(value, value is not null ? Configuration.Schema.ServiceNameMetadata.Manual : null);
        }

        /// <summary>
        /// Gets the trace's unique 128-bit identifier.
        /// </summary>
        internal TraceId TraceId128 => Context.TraceId128;

        /// <summary>
        /// Gets the 64-bit trace id, or the lower 64 bits of a 128-bit trace id.
        /// </summary>
        internal ulong TraceId => Context.TraceId128.Lower;

        /// <summary>
        /// Gets the span's unique 64-bit identifier.
        /// </summary>
        internal ulong SpanId => Context.SpanId;

        /// <summary>
        /// Gets <i>local root span id</i>, i.e. the <c>SpanId</c> of the span that is the root of the local, non-reentrant
        /// sub-operation of the distributed operation that is represented by the trace that contains this span.
        /// </summary>
        /// <remarks>
        /// <para>If the trace has been propagated from a remote service, the <i>remote global root</i> is not relevant for this API.</para>
        /// <para>A distributed operation represented by a trace may be re-entrant (e.g. service-A calls service-B, which calls service-A again).
        /// In such cases, the local process may be concurrently executing multiple local root spans.
        /// This API returns the id of the root span of the non-reentrant trace sub-set.</para></remarks>
        internal ulong RootSpanId => Context.TraceContext?.RootSpan?.SpanId ?? SpanId;

        internal ITags Tags { get; set; }

        internal SpanContext Context { get; }

        internal List<SpanLink> SpanLinks { get; private set; }

        internal List<SpanEvent> SpanEvents { get; private set; }

        internal DateTimeOffset StartTime { get; private set; }

        internal TimeSpan Duration { get; private set; }

        internal bool IsFinished
        {
            get => _isFinished == 1;
            private set => _isFinished = value ? 1 : 0;
        }

        internal bool IsRootSpan => Context.TraceContext?.RootSpan == this;

        internal bool IsTopLevel => Context.Parent == null
                                 || Context.Parent.SpanId == 0
                                 || Context.Parent switch
                                 {
                                     SpanContext s => s.ServiceName != ServiceName,
                                     { } s => s.ServiceName != ServiceName,
                                 };

        /// <summary>
        /// Record the end time of the span and flushes it to the backend.
        /// After the span has been finished all modifications will be ignored.
        /// </summary>
        public void Dispose()
        {
            Finish();
        }

        /// <summary>
        /// Sets the status of this span.
        /// </summary>
        /// <param name="status">The status to assign to this span.</param>
        /// <param name="description">Optional error description (only applied when status is <see cref="StatusCode.Error"/>).</param>
        internal void SetStatus(Status status, string description = null)
        {
            var nextStatus = description is not null ? status.WithDescription(description) : status;
            var lockTaken = false;
            try
            {
                _statusLock.Enter(ref lockTaken);
                _status = nextStatus;
                _fallbackErrorMsg = null;
            }
            finally
            {
                if (lockTaken)
                {
                    _statusLock.Exit();
                }
            }
        }

        internal void GetStatusSnapshot(out Status status, out string errorMessage)
        {
            var lockTaken = false;
            try
            {
                _statusLock.Enter(ref lockTaken);
                status = _status;
                errorMessage = _status.Description ?? _fallbackErrorMsg;
            }
            finally
            {
                if (lockTaken)
                {
                    _statusLock.Exit(useMemoryBarrier: false);
                }
            }
        }

        /// <summary>
        /// Sets the service name with an explicit source for <c>_dd.svc_src</c>.
        /// </summary>
        internal void SetService(string serviceName, string source)
        {
            Context.ServiceName = serviceName;
            Context.ServiceNameSource = source;
        }

        /// <summary>
        /// Returns a <see cref="string" /> that represents this instance.
        /// </summary>
        /// <returns>
        /// A <see cref="string" /> that represents this instance.
        /// </returns>
        public override string ToString()
        {
            var sb = StringBuilderCache.Acquire();
            sb.Append("TraceId64: ").Append(Context.TraceId128.Lower).AppendLine();
            sb.Append("TraceId128: ").Append(Context.TraceId128).AppendLine();
            sb.Append("RawTraceId: ").AppendLine(Context.RawTraceId);
            sb.Append("ParentId: ").Append(Context.ParentId).AppendLine();
            sb.Append("SpanId: ").Append(Context.SpanId).AppendLine();
            sb.Append("RawSpanId: ").AppendLine(Context.RawSpanId);
            sb.Append("Origin: ").AppendLine(Context.Origin);
            sb.Append("ServiceName: ").AppendLine(ServiceName);
            sb.Append("OperationName: ").AppendLine(OperationName);
            sb.Append("Resource: ").AppendLine(ResourceName);
            sb.Append("Type: ").AppendLine(Type);
            sb.Append("Start: ").AppendLine(StartTime.ToString("O", CultureInfo.InvariantCulture));
            sb.Append("Duration: ").Append(Duration).AppendLine();
            sb.Append("End: ").AppendLine(StartTime.Add(Duration).ToString("O", CultureInfo.InvariantCulture));
            sb.Append("Error: ").Append(Error).AppendLine();

            var samplingPriority = Context.TraceContext?.SamplingPriority;
            sb.Append("TraceSamplingPriority: ").AppendLine(SamplingPriorityValues.ToString(samplingPriority) ?? "not set");

            sb.Append("Meta: ").Append(Tags).AppendLine();

            return StringBuilderCache.GetStringAndRelease(sb);
        }

        /// <summary>
        /// Add a the specified tag to this span.
        /// </summary>
        /// <param name="key">The tag's key.</param>
        /// <param name="value">The tag's value.</param>
        /// <returns>This span to allow method chaining.</returns>
        internal ISpan SetTag(string key, string value)
        {
            if (IsFinished)
            {
                Log.Warning(
                    "SetTag should not be called after the span was closed. key: {Key}, span_id: {SpanId}, trace_id: {TraceId}",
                    property0: key,
                    property1: SpanId,
                    property2: TraceId128);
                return this;
            }

            static void LogMissingTraceContext(string key, string value)
            {
                Log.Warning("Ignoring ISpan.SetTag({Key}, {Value}) because the span is not associated to a TraceContext.", key, value);
            }

            // since we don't expose a public API for setting trace-level attributes yet,
            // allow setting them through any span in the trace.
            // also, some "pseudo-tags" have special meaning, such as "manual.keep" and "_dd.measured".
            switch (key)
            {
                case Trace.Tags.Env:
                    if (Context.TraceContext == null)
                    {
                        LogMissingTraceContext(key, value);
                        return this;
                    }

                    Context.TraceContext.Environment = value;
                    break;
                case Trace.Tags.Version:
                    if (Context.TraceContext == null)
                    {
                        LogMissingTraceContext(key, value);
                        return this;
                    }

                    Context.TraceContext.ServiceVersion = value;
                    break;
                case Trace.Tags.Origin:
                    if (Context.TraceContext == null)
                    {
                        LogMissingTraceContext(key, value);
                        return this;
                    }

                    Context.TraceContext.Origin = value;
                    break;

                case Trace.Tags.AzureAppServicesSiteName:
                case Trace.Tags.AzureAppServicesSiteKind:
                case Trace.Tags.AzureAppServicesSiteType:
                case Trace.Tags.AzureAppServicesResourceGroup:
                case Trace.Tags.AzureAppServicesSubscriptionId:
                case Trace.Tags.AzureAppServicesResourceId:
                case Trace.Tags.AzureAppServicesInstanceId:
                case Trace.Tags.AzureAppServicesInstanceName:
                case Trace.Tags.AzureAppServicesOperatingSystem:
                case Trace.Tags.AzureAppServicesRuntime:
                case Trace.Tags.AzureAppServicesExtensionVersion:
                    Log.Warning("This tag is reserved for Azure App Service tagging. Value will be ignored");
                    break;

                case Trace.Tags.SamplingPriority:
                    if (Context.TraceContext == null)
                    {
                        LogMissingTraceContext(key, value);
                        return this;
                    }

                    // note: this tag allows numeric or string representations of the enum,
                    // (e.g. "AutoKeep" or "1"), but try parsing as `int` first since it's much faster
                    if (int.TryParseInvariant(value, out var samplingPriorityInt32))
                    {
                        Context.TraceContext.SetSamplingPriority(samplingPriorityInt32, SamplingMechanism.Manual);
                    }
                    else if (Enum.TryParse<SamplingPriority>(value, out var samplingPriorityEnum))
                    {
                        Context.TraceContext.SetSamplingPriority((int?)samplingPriorityEnum, SamplingMechanism.Manual);
                    }

                    break;
                case Trace.Tags.ManualKeep:
                    if (Context.TraceContext == null)
                    {
                        LogMissingTraceContext(key, value);
                        return this;
                    }

                    if (value?.ToBoolean() == true)
                    {
                        // user-friendly tag to set UserKeep priority
                        Context.TraceContext.SetSamplingPriority(SamplingPriorityValues.UserKeep, SamplingMechanism.Manual);
                    }

                    break;
                case Trace.Tags.ManualDrop:
                    if (Context.TraceContext == null)
                    {
                        LogMissingTraceContext(key, value);
                        return this;
                    }

                    if (value?.ToBoolean() == true)
                    {
                        // user-friendly tag to set UserReject priority
                        Context.TraceContext.SetSamplingPriority(SamplingPriorityValues.UserReject, SamplingMechanism.Manual);
                    }

                    break;
                case Trace.Tags.Analytics:
                    if (string.IsNullOrEmpty(value))
                    {
                        // remove metric
                        SetMetric(Trace.Tags.Analytics, null);
                        return this;
                    }

                    // value is a string and can represent a bool ("true") or a double ("0.5"),
                    // so try to parse both. note that "1" and "0" will parse as boolean, which is fine.
                    bool? analyticsSamplingRate = value.ToBoolean();

                    if (analyticsSamplingRate == true)
                    {
                        // always sample
                        SetMetric(Trace.Tags.Analytics, 1.0);
                    }
                    else if (analyticsSamplingRate == false)
                    {
                        // never sample
                        SetMetric(Trace.Tags.Analytics, 0.0);
                    }
                    else if (double.TryParse(
                        value,
                        NumberStyles.AllowDecimalPoint | NumberStyles.AllowLeadingWhite | NumberStyles.AllowTrailingWhite,
                        CultureInfo.InvariantCulture,
                        out double analyticsSampleRate))
                    {
                        // use specified sample rate
                        SetMetric(Trace.Tags.Analytics, analyticsSampleRate);
                    }
                    else
                    {
                        Log.Warning("Value {Value} has incorrect format for tag {TagName}", value, Trace.Tags.Analytics);
                    }

                    break;
                case Trace.Tags.Measured:
                    if (string.IsNullOrEmpty(value))
                    {
                        // Remove metric if value is null
                        SetMetric(Trace.Tags.Measured, null);
                        return this;
                    }

                    bool? measured = value.ToBoolean();

                    if (measured == true)
                    {
                        // Set metric to true by passing the value of 1.0
                        SetMetric(Trace.Tags.Measured, 1.0);
                    }
                    else if (measured == false)
                    {
                        // Set metric to false by passing the value of 0.0
                        SetMetric(Trace.Tags.Measured, 0.0);
                    }
                    else
                    {
                        Log.Warning("Value {Value} has incorrect format for tag {TagName}", value, Trace.Tags.Measured);
                    }

                    break;
                case Trace.Tags.PeerService:
                    Tags.SetTag(key, value);
                    Context.TraceContext.CurrentTraceSettings.Schema.RemapPeerService(Tags);
                    break;
                case Trace.Tags.ErrorMsg:
                    SetErrorMsgTag(value);
                    break;
                default:
                    Tags.SetTag(key, value);
                    break;
            }

            return this;
        }

        /// <summary>
        /// Record the end time of the span and flushes it to the backend.
        /// After the span has been finished all modifications will be ignored.
        /// </summary>
        internal void Finish()
        {
            Finish(Context.TraceContext.Clock.ElapsedSince(StartTime));
        }

        /// <summary>
        /// Explicitly set the end time of the span and flushes it to the backend.
        /// After the span has been finished all modifications will be ignored.
        /// </summary>
        /// <param name="finishTimestamp">Explicit value for the end time of the Span</param>
        internal void Finish(DateTimeOffset finishTimestamp)
        {
            Finish(finishTimestamp - StartTime);
        }

        /// <summary>
        /// Add the StackTrace and other exception metadata to the span
        /// </summary>
        /// <param name="exception">The exception.</param>
        internal void SetException(Exception exception)
        {
            SetException(exception, markAsError: true);
        }

        /// <summary>
        /// Add the StackTrace and other exception metadata to the span.
        /// </summary>
        /// <param name="exception">The exception.</param>
        /// <param name="markAsError">Whether to mark the span as an error. BlockExceptions are never marked as errors.</param>
        internal void SetException(Exception exception, bool markAsError)
        {
            if (exception is not null and not AppSec.BlockException)
            {
                if (markAsError)
                {
                    SetStatus(Status.Error);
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
                        if (markAsError)
                        {
                            SetStatus(Status.Error, exception.Message);
                        }
                        else
                        {
                            SetTag(Trace.Tags.ErrorMsg, exception.Message);
                        }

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

        /// <summary>
        /// Gets the value of the specified tag.
        /// </summary>
        /// <param name="key">The tag's key</param>
        /// <returns>The value for the tag with the specified key, or <c>null</c> if the tag does not exist.</returns>
        internal string GetTag(string key)
        {
            // since we don't expose a public API for getting trace-level attributes yet,
            // allow retrieval through any span in the trace
            return key switch
            {
                Trace.Tags.SamplingPriority => SamplingPriorityValues.ToString(Context.TraceContext?.SamplingPriority),
                Trace.Tags.Env => Context.TraceContext?.Environment,
                Trace.Tags.Version => Context.TraceContext?.ServiceVersion,
                Trace.Tags.Origin => Context.TraceContext?.Origin,
                Trace.Tags.TraceId => Context.RawTraceId,
                Trace.Tags.ErrorMsg => GetErrorMsgTag(),
                _ => Tags.GetTag(key)
            };
        }

        internal void Finish(TimeSpan duration)
        {
            ResourceName ??= OperationName;
            if (Interlocked.CompareExchange(ref _isFinished, 1, 0) == 0)
            {
                if (IsRootSpan)
                {
                    DebuggerManager.Instance.ExceptionReplay?.EndRequest();
                }

                Duration = duration;
                if (Duration < TimeSpan.Zero)
                {
                    Duration = TimeSpan.Zero;
                }

                Context.TraceContext.CloseSpan(this);

                if (IsLogLevelDebugEnabled)
                {
                    WriteCloseDebugMessage();
                }

                TelemetryFactory.Metrics.RecordCountSpanFinished();
            }
        }

        internal double? GetMetric(string key)
        {
            return Tags.GetMetric(key);
        }

        internal Span SetMetric(string key, double? value)
        {
            Tags.SetMetric(key, value);

            return this;
        }

        internal Span SetMetaStruct(string key, byte[] value)
        {
            Tags.SetMetaStruct(key, value);

            return this;
        }

        internal void ResetStartTime()
        {
            StartTime = Context.TraceContext.Clock.UtcNow;
        }

        internal void SetStartTime(DateTimeOffset startTime)
        {
            StartTime = startTime;
        }

        internal void SetDuration(TimeSpan duration)
        {
            Duration = duration;
        }

        internal void MarkSpanForExceptionReplay()
        {
            DebuggerManager.Instance.ExceptionReplay?.BeginRequest();
        }

        private string GetErrorMsgTag()
        {
            GetStatusSnapshot(out _, out var errorMessage);
            return errorMessage;
        }

        private void SetErrorMsgTag(string value)
        {
            var lockTaken = false;
            try
            {
                _statusLock.Enter(ref lockTaken);
                if (_status.StatusCode == StatusCode.Error)
                {
                    _status = _status.WithDescription(value);
                    _fallbackErrorMsg = null;
                }
                else
                {
                    _fallbackErrorMsg = value;
                }
            }
            finally
            {
                if (lockTaken)
                {
                    _statusLock.Exit();
                }
            }
        }

        [MethodImpl(MethodImplOptions.NoInlining)]
        private void WriteCtorDebugMessage()
        {
            var tagsType = Tags.GetType();

            Log.Debug(
                "Span started: [s_id: {SpanId}, p_id: {ParentId}, t_id: {TraceId}] with Tags: [{Tags}], Tags Type: [{TagsType}])",
                new object[] { Context.RawSpanId, Context.ParentId, Context.RawTraceId, Tags, tagsType });
        }

        [MethodImpl(MethodImplOptions.NoInlining)]
        private void WriteCloseDebugMessage()
        {
            Log.Debug(
                "Span closed: [s_id: {SpanId}, p_id: {ParentId}, t_id: {TraceId}] for (Service: {ServiceName}, Resource: {ResourceName}, Operation: {OperationName}, Tags: [{Tags}])\nDetails:{ToString}",
                new object[] { Context.RawSpanId, Context.ParentId, Context.RawTraceId, ServiceName, ResourceName, OperationName, Tags, ToString() });
        }

        /// <summary>
        /// Adds a SpanLink to the current Span if the Span is active.
        /// </summary>
        /// <param name="spanLink">The SpanLink to add</param>
        /// <returns>This span to allow method chaining.</returns>
        internal Span AddLink(SpanLink spanLink)
        {
            if (IsFinished)
            {
                Log.Warning("AddLink should not be called after the span was closed");
                return this;
            }

            SpanLinks ??= new List<SpanLink>();
            SpanLinks.Add(spanLink);
            return this;
        }

        /// <summary>
        /// Adds a SpanEvent to the current Span if the Span is active.
        /// </summary>
        /// <param name="spanEvent">The SpanEvent to add</param>
        internal void AddEvent(SpanEvent spanEvent)
        {
            if (IsFinished)
            {
                Log.Warning("Attempted to add an event to a finished span");
                return;
            }

            SpanEvents ??= new List<SpanEvent>();
            SpanEvents.Add(spanEvent);
        }
    }
}
