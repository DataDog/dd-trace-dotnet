// <copyright file="TraceSpan.cs" company="Datadog">
// Unless explicitly stated otherwise all files in this repository are licensed under the Apache 2 License.
// This product includes software developed at Datadog (https://www.datadoghq.com/). Copyright 2017 Datadog, Inc.
// </copyright>

using System;
using System.Collections.Generic;
using System.Globalization;
using System.Runtime.CompilerServices;
using Datadog.Trace.Activity;
using Datadog.Trace.Debugger;
using Datadog.Trace.ExtensionMethods;
using Datadog.Trace.Logging;
using Datadog.Trace.Sampling;
using Datadog.Trace.Tagging;
using Datadog.Trace.Util;

namespace Datadog.Trace;

/// <summary>
/// Internal span contract used by scopes and the trace pipeline. The default implementation
/// adapts the original Span; alternate storage implementations override the storage members.
/// </summary>
internal partial class TraceSpan : ISpan
{
    private static readonly IDatadogLogger Log = DatadogLogging.GetLoggerFor<TraceSpan>();
    private static readonly ConditionalWeakTable<Span, TraceSpan> Adapters = new();
    private readonly Span _span;

    internal TraceSpan(SpanContext context, DateTimeOffset? start, ITags tags = null, IEnumerable<SpanLink> links = null, bool openTelemetrySemanticsEnabled = false)
        : this(new Span(context, start, tags, links, openTelemetrySemanticsEnabled))
    {
        Adapters.Add(_span, this);
    }

    // Alternate implementations provide their own storage without creating a Span.
    protected TraceSpan()
    {
    }

    private TraceSpan(Span span)
    {
        _span = span;
    }

    internal virtual string OperationName { get => _span.OperationName; set => _span.OperationName = value; }

    internal virtual string ResourceName { get => _span.ResourceName; set => _span.ResourceName = value; }

    internal virtual string Type { get => _span.Type; set => _span.Type = value; }

    internal virtual bool Error { get => _span.Error; set => _span.Error = value; }

    internal virtual bool OpenTelemetrySemanticsEnabled => _span.OpenTelemetrySemanticsEnabled;

    internal string ServiceName
    {
        get => Context.ServiceName;
        [Obsolete("Use SetService(serviceName, source) instead to explicitly provide a source.")]
        set => SetService(value, value is not null ? Configuration.Schema.ServiceNameMetadata.Manual : null);
    }

    internal TraceId TraceId128 => Context.TraceId128;

    internal ulong TraceId => TraceId128.Lower;

    internal ulong SpanId => Context.SpanId;

    internal ulong RootSpanId => Context.TraceContext?.RootSpan?.SpanId ?? SpanId;

    internal virtual ITags Tags { get => _span.Tags; set => _span.Tags = value; }

    // Integration code must retain its concrete tag type. Storage may additionally
    // expose live Activity attributes to span APIs, sampling, and serializers.
    internal virtual ITags TagStorage => Tags;

    internal virtual SpanContext Context => _span.Context;

    internal virtual ActivityBackingStore ActivityBackingStore => null;

    internal virtual List<SpanLink> SpanLinks => _span.SpanLinks;

    internal virtual IReadOnlyCollection<SpanEvent> SpanEvents => _span.SpanEvents;

    internal virtual DateTimeOffset StartTime => _span.StartTime;

    internal virtual TimeSpan Duration => _span.Duration;

    internal virtual bool IsFinished => _span.IsFinished;

    internal bool IsRootSpan => ReferenceEquals(Context.TraceContext?.RootSpan, this);

    internal bool IsTopLevel => Context.Parent is null
                                || Context.Parent.SpanId == 0
                                || Context.Parent.ServiceName != ServiceName;

    // A stable adapter preserves root identity and allows the unchanged Span.Finish()
    // to re-enter the pipeline with the same object that was registered at creation.
    public static implicit operator TraceSpan(Span span)
        => span is null ? null : Adapters.GetValue(span, static value => new TraceSpan(value));

    // The unchanged Span.IsRootSpan compares the pipeline root with its concrete
    // instance. Preserve that identity across the adapter boundary.
    public static bool operator ==(TraceSpan left, Span right)
        => left is null ? right is null : right is not null && ReferenceEquals(left._span, right);

    public static bool operator !=(TraceSpan left, Span right) => !(left == right);

    public override bool Equals(object obj) => ReferenceEquals(this, obj);

    public override int GetHashCode() => RuntimeHelpers.GetHashCode(this);

    internal static TraceSpan TryGet(ISpan span) => span switch
    {
        TraceSpan value => value,
        Span value => value,
        _ => null,
    };

    public void Dispose() => Finish();

    public override string ToString()
    {
        var sb = StringBuilderCache.Acquire();
        sb.AppendLine($"TraceId64: {Context.TraceId128.Lower}");
        sb.AppendLine($"TraceId128: {Context.TraceId128}");
        sb.AppendLine($"RawTraceId: {Context.RawTraceId}");
        sb.AppendLine($"ParentId: {Context.ParentId}");
        sb.AppendLine($"SpanId: {Context.SpanId}");
        sb.AppendLine($"RawSpanId: {Context.RawSpanId}");
        sb.AppendLine($"Origin: {Context.Origin}");
        sb.AppendLine($"ServiceName: {ServiceName}");
        sb.AppendLine($"OperationName: {OperationName}");
        sb.AppendLine($"Resource: {ResourceName}");
        sb.AppendLine($"Type: {Type}");
        sb.AppendLine($"Start: {StartTime:O}");
        sb.AppendLine($"Duration: {Duration}");
        sb.AppendLine($"End: {StartTime.Add(Duration):O}");
        sb.AppendLine($"Error: {Error}");

        var samplingPriority = Context.TraceContext?.SamplingPriority;
        sb.AppendLine($"TraceSamplingPriority: {SamplingPriorityValues.ToString(samplingPriority) ?? "not set"}");

        sb.AppendLine($"Meta: {Tags}");

        return StringBuilderCache.GetStringAndRelease(sb);
    }

    internal void SetService(string serviceName, string source)
    {
        Context.ServiceName = serviceName;
        Context.ServiceNameSource = source;
    }

    internal virtual ISpan SetTag(string key, string value)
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
                if (StringUtil.IsNullOrEmpty(value))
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
                if (StringUtil.IsNullOrEmpty(value))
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
                TagStorage.SetTag(key, value);
                Context.TraceContext.CurrentTraceSettings.Schema.RemapPeerService(TagStorage);
                break;
            default:
                TagStorage.SetTag(key, value);
                break;
        }

        return this;
    }

    internal virtual void Finish() => Finish(Context.TraceContext.Clock.ElapsedSince(StartTime));

    internal virtual void Finish(DateTimeOffset finishTimestamp) => Finish(finishTimestamp - StartTime);

    internal virtual void Finish(TimeSpan duration) => _span.Finish(duration);

    internal void SetException(Exception exception) => SetException(exception, markAsError: true);

    internal virtual void SetException(Exception exception, bool markAsError)
    {
        if (exception is not null && exception is not AppSec.BlockException)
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

    internal virtual string GetTag(string key)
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
            _ => TagStorage.GetTag(key)
        };
    }

    internal double? GetMetric(string key) => TagStorage.GetMetric(key);

    internal TraceSpan SetMetric(string key, double? value)
    {
        TagStorage.SetMetric(key, value);
        return this;
    }

    internal TraceSpan SetMetaStruct(string key, byte[] value)
    {
        TagStorage.SetMetaStruct(key, value);
        return this;
    }

    internal void ResetStartTime() => SetStartTime(Context.TraceContext.Clock.UtcNow);

    internal virtual void SetStartTime(DateTimeOffset startTime) => _span.SetStartTime(startTime);

    internal virtual void SetDuration(TimeSpan duration) => _span.SetDuration(duration);

    internal void MarkSpanForExceptionReplay() => DebuggerManager.Instance.ExceptionReplay?.BeginRequest();

    internal virtual TraceSpan AddLink(SpanLink spanLink)
    {
        _span.AddLink(spanLink);
        return this;
    }

    internal virtual void AddEvent(SpanEvent spanEvent) => _span.AddEvent(spanEvent);
}
