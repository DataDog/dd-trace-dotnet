// <copyright file="ActivityBackingStore.cs" company="Datadog">
// Unless explicitly stated otherwise all files in this repository are licensed under the Apache 2 License.
// This product includes software developed at Datadog (https://www.datadoghq.com/). Copyright 2017 Datadog, Inc.
// </copyright>

#nullable enable

using System;
using System.Collections;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using Datadog.Trace.Activity.DuckTypes;
using Datadog.Trace.Activity.Handlers;
using Datadog.Trace.Activity.Helpers;
using Datadog.Trace.DuckTyping;
using Datadog.Trace.Logging;
using Datadog.Trace.Propagators;
using Datadog.Trace.Tagging;
using Datadog.Trace.Util;

namespace Datadog.Trace.Activity;

/// <summary>
/// Owns the application's Activity for the manual-span storage experiment.
/// DiagnosticSource remains an optional dependency, including on .NET Framework.
/// </summary>
internal sealed class ActivityBackingStore : TagsList
{
    internal const string FeatureName = "activity_backed_spans";
    internal const string SourceName = "Datadog.Trace.ActivityBackedSpans";

    private static readonly IDatadogLogger Log = DatadogLogging.GetLoggerFor<ActivityBackingStore>();
    private static readonly Lazy<Factory?> ActivityFactory = new(CreateFactory);
    private ActivityEventCollection? _events;

    private ActivityBackingStore(IActivity6 activity, SpanContext context)
    {
        Activity = activity;
        Context = context;
    }

    internal IActivity6 Activity { get; }

    internal SpanContext Context { get; }

    internal object? PreviousActivity { get; set; }

    // The view reads Activity.Events on every enumeration, including after stop callbacks.
    // No second event list or completion-time snapshot is retained by Datadog.
    internal IReadOnlyCollection<SpanEvent>? Events => Activity.HasEvents() ? _events ??= new ActivityEventCollection(Activity) : null;

    public override string? GetTag(string key) => Activity.GetTagItem(key) as string;

    public override void SetTag(string key, string? value) => Activity.SetTag(key, value);

    public override void EnumerateTags<TProcessor>(ref TProcessor processor, bool openTelemetrySemanticsEnabled)
    {
        foreach (var tag in Activity.TagObjects)
        {
            if (tag.Value is string value)
            {
                processor.Process(new TagItem<string>(tag.Key, value, default));
            }
            else if (tag.Value is int intValue)
            {
                processor.Process(new TagItem<int>(tag.Key, intValue, default));
            }
        }
    }

    internal static ActivityBackingStore? TryStart(Tracer tracer, string operationName, ISpanContext? parent, DateTimeOffset? startTime)
    {
        try
        {
            return ActivityFactory.Value?.Start(tracer, operationName, parent, startTime);
        }
        catch (Exception ex)
        {
            Log.Error(ex, "Unable to create Activity-backed manual span; using Datadog span storage");
            return null;
        }
    }

    // Called through delegates whose signatures use the application's DiagnosticSource types.
    public static bool ShouldListenTo<T>(T source)
        where T : IActivitySource
        => source.Name == SourceName;

    internal void AddEvent(SpanEvent spanEvent) => ActivityFactory.Value!.AddEvent(Activity, spanEvent);

    internal void Finish(TimeSpan duration)
    {
        var previous = Activity.Current;
        var restore = ReferenceEquals(previous, Activity.Instance) ? PreviousActivity : previous;
        try
        {
            // Detached spans may finish under another Activity. Stop observers should
            // see this operation, then the caller's context must be restored.
            if (!ReferenceEquals(previous, Activity.Instance))
            {
                Activity.Current = Activity.Instance;
            }

            // Activity reserves zero duration for an operation without an end time.
            Activity.Duration = duration > TimeSpan.Zero ? duration : TimeSpan.FromTicks(1);
            Activity.Stop();
        }
        catch (Exception ex)
        {
            // A consumer's stop callback must not prevent Datadog from exporting the span.
            Log.Warning(ex, "Error stopping Activity-backed manual span");
        }
        finally
        {
            // Stop normally restores the parent automatically. Explicit roots were
            // started with Current cleared, so restore the scope's saved context there.
            if (!ReferenceEquals(Activity.Current, restore))
            {
                Activity.Current = restore;
            }
        }
    }

    private static Factory? CreateFactory()
    {
        var sourceType = Type.GetType("System.Diagnostics.ActivitySource, System.Diagnostics.DiagnosticSource", throwOnError: false);
        if (sourceType?.Assembly.GetName().Version?.Major is not >= 6)
        {
            return null;
        }

        return new Factory(sourceType);
    }

    private sealed class ActivityEventCollection : IReadOnlyCollection<SpanEvent>
    {
        private readonly IActivity6 _activity;

        internal ActivityEventCollection(IActivity6 activity) => _activity = activity;

        public int Count
        {
            get
            {
                var events = _activity.Events;
                if (events is ICollection collection)
                {
                    return collection.Count;
                }

                var count = 0;
                foreach (var activityEvent in events)
                {
                    count++;
                }

                return count;
            }
        }

        public IEnumerator<SpanEvent> GetEnumerator()
        {
            foreach (var item in _activity.Events)
            {
                var activityEvent = item.DuckCast<ActivityEvent>();
                List<KeyValuePair<string, object>>? attributes = null;
                foreach (var tag in activityEvent.Tags)
                {
                    (attributes ??= []).Add(new(tag.Key, tag.Value!));
                }

                yield return new SpanEvent(activityEvent.Name, activityEvent.Timestamp, attributes);
            }
        }

        IEnumerator IEnumerable.GetEnumerator() => GetEnumerator();
    }

    private sealed class Factory
    {
        private readonly object _source;
        private readonly MethodInfo _createActivity;
        private readonly MethodInfo _parseContext;
        private readonly ConstructorInfo _createContext;
        private readonly ConstructorInfo _createEvent;
        private readonly ConstructorInfo _createEventTags;
        private readonly MethodInfo _addEvent;
        private readonly PropertyInfo _current;
        private readonly object _emptyContext;
        private readonly object _kind;
        private readonly object _idFormat;

        internal Factory(Type sourceType)
        {
            var assembly = sourceType.Assembly;
            var activityCreationOptionsType = assembly.GetType("System.Diagnostics.ActivityCreationOptions`1", throwOnError: true)!;
            var activityContextType = assembly.GetType("System.Diagnostics.ActivityContext", throwOnError: true)!;
            var samplingResultType = assembly.GetType("System.Diagnostics.ActivitySamplingResult", throwOnError: true)!;
            var sampleActivityType = assembly.GetType("System.Diagnostics.SampleActivity`1", throwOnError: true)!;
            var listenerType = assembly.GetType("System.Diagnostics.ActivityListener", throwOnError: true)!;
            var activityType = assembly.GetType("System.Diagnostics.Activity", throwOnError: true)!;
            var eventType = assembly.GetType("System.Diagnostics.ActivityEvent", throwOnError: true)!;
            var tagsType = assembly.GetType("System.Diagnostics.ActivityTagsCollection", throwOnError: true)!;

            _createActivity = sourceType.GetMethods().Single(
                m => m.Name == "CreateActivity" && m.GetParameters() is { Length: 6 } parameters && parameters[2].ParameterType == activityContextType);
            _parseContext = activityContextType.GetMethod("Parse", [typeof(string), typeof(string)])!;
            _createContext = activityContextType.GetConstructors().Single(c => c.GetParameters().Length == 5);
            _createEvent = eventType.GetConstructor([typeof(string), typeof(DateTimeOffset), tagsType])!;
            _createEventTags = tagsType.GetConstructor([typeof(IEnumerable<KeyValuePair<string, object>>)])!;
            _addEvent = activityType.GetMethod("AddEvent", [eventType])!;
            _current = activityType.GetProperty("Current")!;
            _emptyContext = Activator.CreateInstance(activityContextType)!;
            _kind = Enum.ToObject(assembly.GetType("System.Diagnostics.ActivityKind", throwOnError: true)!, 0);
            _idFormat = Enum.ToObject(assembly.GetType("System.Diagnostics.ActivityIdFormat", throwOnError: true)!, (int)ActivityIdFormat.W3C);

            // This listener guarantees storage even when no external consumer subscribes.
            // It requests data without making a Datadog sampling decision or creating spans.
            var listener = Activator.CreateInstance(listenerType)!;
            var proxy = listener.DuckCast<IActivityListener>();
            var sample = typeof(ActivityListenerHandler).GetMethod(nameof(ActivityListenerHandler.OnSample))!;
            proxy.Sample = ActivityListenerDelegatesBuilder.CreateOnSampleDelegate(samplingResultType, activityCreationOptionsType, activityContextType, sampleActivityType, sample);
            proxy.ShouldListenTo = ActivityListenerDelegatesBuilder.CreateOnShouldListenToDelegate(sourceType, typeof(ActivityBackingStore).GetMethod(nameof(ShouldListenTo))!);

            try
            {
                sourceType.GetMethod("AddActivityListener")!.Invoke(null, [listener]);
                _source = Activator.CreateInstance(sourceType, [SourceName, null])!;
            }
            catch
            {
                ((IDisposable)listener).Dispose();
                throw;
            }

            // Source and listener intentionally live for the process lifetime in this POC.
        }

        internal ActivityBackingStore Start(Tracer tracer, string operationName, ISpanContext? parent, DateTimeOffset? startTime)
        {
            // Read Current directly: the existing Activity-to-span bridge is optional.
            var previous = _current.GetValue(null);
            IActivity6? activity = null;
            try
            {
                var current = previous?.DuckCast<IActivity6>();
                var currentContext = current?.Context;
                var currentTraceId = currentContext?.TraceId.TraceId;
                var currentSpanId = currentContext?.SpanId.SpanId;
                if (parent is null && current is not null &&
                    !ActivityHandlersRegister.IgnoreHandler.ShouldListenTo(current.Source.Name, current.Source.Version) &&
                    currentTraceId is not null && currentSpanId is not null &&
                    HexString.TryParseTraceId(currentTraceId, out var ambientTraceId) && ambientTraceId != Trace.TraceId.Zero &&
                    HexString.TryParseUInt64(currentSpanId, out var ambientSpanId) && ambientSpanId != 0)
                {
                    // Preserve all 128 bits when adapting an application Activity into
                    // a Datadog parent. Datadog retains its own sampling decisions.
                    parent = new SpanContext(ambientTraceId, ambientSpanId, samplingPriority: null, serviceName: null, origin: null, currentTraceId, currentSpanId);
                }

                parent ??= SpanContext.None;
                if (ReferenceEquals(parent, SpanContext.None))
                {
                    // Suppress an explicit, ignored, or hierarchical ambient parent
                    // before sampling as well as before Start().
                    _current.SetValue(null, null);
                }

                var parentContext = CreateParentContext(parent, currentTraceId, currentSpanId);
                var instance = _createActivity.Invoke(_source, [operationName, _kind, parentContext, null, null, _idFormat])!;
                activity = instance.DuckCast<IActivity6>();
                var start = startTime ?? ((parent as SpanContext)?.TraceContext?.Clock ?? TraceClock.Instance).UtcNow;
                activity.SetStartTime(start.UtcDateTime);
                activity.Start();

                if (activity.TraceId is not { } activityTraceId || activity.SpanId is not { } activitySpanId ||
                    !HexString.TryParseTraceId(activityTraceId, out var traceId) || traceId == Trace.TraceId.Zero ||
                    !HexString.TryParseUInt64(activitySpanId, out var spanId) || spanId == 0)
                {
                    throw new InvalidOperationException("Activity did not generate valid span identifiers.");
                }

                var context = tracer.CreateSpanContext(parent, traceId: traceId, spanId: spanId, rawTraceId: activityTraceId, rawSpanId: activitySpanId);
                return new ActivityBackingStore(activity, context);
            }
            catch
            {
                activity?.Stop();
                throw;
            }
            finally
            {
                // Creation and activation are separate. Scope activation makes it current.
                _current.SetValue(null, previous);
            }
        }

        internal void AddEvent(IActivity6 activity, SpanEvent spanEvent)
        {
            var tags = spanEvent.Attributes is null ? null : _createEventTags.Invoke([spanEvent.Attributes]);
            var activityEvent = _createEvent.Invoke([spanEvent.Name, spanEvent.Timestamp, tags]);
            _addEvent.Invoke(activity.Instance, [activityEvent]);
        }

        private object CreateParentContext(ISpanContext parent, string? currentTraceId, string? currentSpanId)
        {
            if (ReferenceEquals(parent, SpanContext.None))
            {
                return _emptyContext;
            }

            var rawTraceId = parent switch
            {
                SpanContext context => context.RawTraceId,
                ReadOnlySpanContext context => HexString.ToHexString(context.TraceId128),
                _ => HexString.ToHexString((TraceId)parent.TraceId),
            };
            var rawSpanId = HexString.ToHexString(parent.SpanId);
            var datadogParent = parent as SpanContext;
            if (datadogParent?.IsRemote != true && rawTraceId == currentTraceId && rawSpanId == currentSpanId)
            {
                // Inherit Current's parent object, flags, and tracestate.
                return _emptyContext;
            }

            var traceParent = datadogParent is null ? "00-" + rawTraceId + "-" + rawSpanId + "-00" : W3CTraceContextPropagator.CreateTraceParentHeader(datadogParent);
            var traceState = datadogParent is null ? null : W3CTraceContextPropagator.CreateTraceStateHeader(datadogParent);
            var parsed = _parseContext.Invoke(null, [traceParent, traceState])!;
            if (datadogParent?.IsRemote != true)
            {
                return parsed;
            }

            // DiagnosticSource 6 only accepts isRemote through the constructor.
            var contextProxy = parsed.DuckCast<IActivityContext>();
            var flags = Enum.ToObject(_createContext.GetParameters()[2].ParameterType, (int)contextProxy.TraceFlags);
            return _createContext.Invoke([contextProxy.TraceId.Instance, contextProxy.SpanId.Instance, flags, contextProxy.TraceState, true]);
        }
    }
}
