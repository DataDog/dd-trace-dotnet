// <copyright file="TraceSpan.cs" company="Datadog">
// Unless explicitly stated otherwise all files in this repository are licensed under the Apache 2 License.
// This product includes software developed at Datadog (https://www.datadoghq.com/). Copyright 2017 Datadog, Inc.
// </copyright>

using System;
using System.Collections.Generic;
using System.Runtime.CompilerServices;
using Datadog.Trace.Activity;
using Datadog.Trace.Sampling;
using Datadog.Trace.Tagging;
using Datadog.Trace.Util;

namespace Datadog.Trace;

/// <summary>
/// Internal span contract used by scopes and the trace pipeline. The default implementation
/// adapts the original Span; alternate storage implementations override the relevant members.
/// </summary>
#pragma warning disable DDSEAL001 // Base class for alternate internal span storage implementations.
internal partial class TraceSpan : ISpan
#pragma warning restore DDSEAL001
{
    private static readonly ConditionalWeakTable<Span, TraceSpan> Adapters = new();
    private readonly Span _span;

    internal TraceSpan(SpanContext context, DateTimeOffset? start, ITags tags = null, IEnumerable<SpanLink> links = null, bool openTelemetrySemanticsEnabled = false)
        : this(new Span(context, start, tags, links, openTelemetrySemanticsEnabled))
    {
        RegisterAdapter();
    }

    protected TraceSpan(Span span)
    {
        _span = span;
    }

    internal virtual string OperationName { get => _span.OperationName; set => _span.OperationName = value; }

    internal virtual string ResourceName { get => _span.ResourceName; set => _span.ResourceName = value; }

    internal string Type { get => _span.Type; set => _span.Type = value; }

    internal bool Error { get => _span.Error; set => _span.Error = value; }

    internal bool OpenTelemetrySemanticsEnabled => _span.OpenTelemetrySemanticsEnabled;

    internal string ServiceName
    {
        get => _span.ServiceName;
        [Obsolete("Use SetService(serviceName, source) instead to explicitly provide a source.")]
        set => SetService(value, value is not null ? Configuration.Schema.ServiceNameMetadata.Manual : null);
    }

    internal TraceId TraceId128 => Context.TraceId128;

    internal ulong TraceId => TraceId128.Lower;

    internal ulong SpanId => Context.SpanId;

    internal ulong RootSpanId => Context.TraceContext?.RootSpan?.SpanId ?? SpanId;

    internal ITags Tags { get => _span.Tags; set => _span.Tags = value; }

    internal SpanContext Context => _span.Context;

    internal virtual ActivityBackingStore ActivityBackingStore => null;

    internal List<SpanLink> SpanLinks => _span.SpanLinks;

    internal List<SpanEvent> SpanEvents => _span.SpanEvents;

    internal virtual DateTimeOffset StartTime => _span.StartTime;

    internal virtual TimeSpan Duration => _span.Duration;

    internal virtual bool IsFinished => _span.IsFinished;

    internal bool IsRootSpan => ReferenceEquals(Context.TraceContext?.RootSpan, this);

    internal bool IsTopLevel => _span.IsTopLevel;

    // A stable adapter preserves root identity and allows the unchanged Span.Finish()
    // to re-enter the pipeline with the same object that was registered at creation.
    public static implicit operator TraceSpan(Span span)
        => span is null ? null : Adapters.GetValue(span, static value => new TraceSpan(value));

    // The unchanged Span.IsRootSpan compares the pipeline root with its concrete
    // instance. Preserve that identity across the adapter boundary.
    public static bool operator ==(TraceSpan left, Span right) => ReferenceEquals(left?._span, right);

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

    internal void SetService(string serviceName, string source) => _span.SetService(serviceName, source);

    internal virtual ISpan SetTag(string key, string value)
    {
        _span.SetTag(key, value);
        return this;
    }

    internal virtual void Finish() => _span.Finish();

    internal virtual void Finish(DateTimeOffset finishTimestamp) => _span.Finish(finishTimestamp);

    internal virtual void Finish(TimeSpan duration) => _span.Finish(duration);

    internal void SetException(Exception exception) => SetException(exception, markAsError: true);

    internal virtual void SetException(Exception exception, bool markAsError) => _span.SetException(exception, markAsError);

    internal string GetTag(string key) => _span.GetTag(key);

    internal double? GetMetric(string key) => _span.GetMetric(key);

    internal TraceSpan SetMetric(string key, double? value)
    {
        _span.SetMetric(key, value);
        return this;
    }

    internal TraceSpan SetMetaStruct(string key, byte[] value)
    {
        _span.SetMetaStruct(key, value);
        return this;
    }

    internal void ResetStartTime() => SetStartTime(Context.TraceContext.Clock.UtcNow);

    internal virtual void SetStartTime(DateTimeOffset startTime) => _span.SetStartTime(startTime);

    internal virtual void SetDuration(TimeSpan duration) => _span.SetDuration(duration);

    internal void MarkSpanForExceptionReplay() => _span.MarkSpanForExceptionReplay();

    internal virtual TraceSpan AddLink(SpanLink spanLink)
    {
        _span.AddLink(spanLink);
        return this;
    }

    internal virtual void AddEvent(SpanEvent spanEvent) => _span.AddEvent(spanEvent);

    protected void RegisterAdapter() => Adapters.Add(_span, this);
}
