// <copyright file="ActivityBackingStore.cs" company="Datadog">
// Unless explicitly stated otherwise all files in this repository are licensed under the Apache 2 License.
// This product includes software developed at Datadog (https://www.datadoghq.com/). Copyright 2017 Datadog, Inc.
// </copyright>

#nullable enable

using System;
using System.Collections;
using System.Collections.Generic;
using System.Diagnostics.CodeAnalysis;
using System.Linq;
using System.Reflection;
using System.Threading;
using Datadog.Trace.Activity.DuckTypes;
using Datadog.Trace.Activity.Handlers;
using Datadog.Trace.Activity.Helpers;
using Datadog.Trace.DuckTyping;
using Datadog.Trace.Logging;
using Datadog.Trace.Propagators;
using Datadog.Trace.Tagging;
using Datadog.Trace.Util;
using Datadog.Trace.Util.Json;

namespace Datadog.Trace.Activity;

/// <summary>
/// Provides live Activity storage for Datadog spans and adopted application Activities.
/// DiagnosticSource remains an optional dependency, including on .NET Framework.
/// </summary>
internal sealed class ActivityBackingStore : OpenTelemetryTags
{
    internal const string FeatureName = "activity_backed_spans";
    internal const string SourceName = "Datadog.Trace.ActivityBackedSpans";

    private static readonly IDatadogLogger Log = DatadogLogging.GetLoggerFor<ActivityBackingStore>();
    private static readonly Lazy<Factory?> ActivityFactory = new(CreateFactory);
    private readonly WeakReference<object>? _activityReference;
    private readonly DateTime _initialStartTime;
    private IActivity6? _activity;
    private string _resourceName;
    private TimeSpan _duration;
    private int _durationWasClamped;
    private ActivityEventCollection? _events;

    private ActivityBackingStore(IActivity6 activity, SpanContext context, bool ownsActivity = true)
    {
        Context = context;
        _initialStartTime = activity.StartTimeUtc;
        _resourceName = activity.DisplayName;
        if (ownsActivity)
        {
            _activity = activity;
        }
        else
        {
            // The bridge's mapping must not keep abandoned Activities alive. Retain
            // the Activity only after the mapping is removed during Stop processing.
            _activityReference = new WeakReference<object>(activity.Instance!);
            SpanKind = OtlpHelpers.GetSpanKind(activity.Kind);
        }
    }

    internal IActivity6 Activity => TryGetActivity(out var activity) ? activity : throw new InvalidOperationException("The adopted Activity has been collected.");

    internal bool OwnsActivity => _activityReference is null;

    internal string ResourceName
    {
        get => TryGetActivity(out var activity) ? activity.DisplayName : _resourceName;
        set
        {
            _resourceName = value;
            if (TryGetActivity(out var activity))
            {
                activity.DisplayName = value;
            }
        }
    }

    internal DateTime StartTimeUtc => TryGetActivity(out var activity) ? activity.StartTimeUtc : _initialStartTime;

    internal TimeSpan Duration
    {
        get
        {
            var duration = TryGetActivity(out var activity) ? activity.Duration : _duration;
            return Volatile.Read(ref _durationWasClamped) != 0 && duration == TimeSpan.FromTicks(1) ? TimeSpan.Zero : duration;
        }

        set
        {
            Volatile.Write(ref _durationWasClamped, 0);
            _duration = value;
            if (TryGetActivity(out var activity))
            {
                activity.Duration = value;
            }
        }
    }

    internal SpanContext Context { get; }

    internal ITags? IntegrationTags { get; set; }

    internal bool OpenTelemetrySemanticsEnabled { get; set; }

    internal object? PreviousActivity { get; set; }

    // The view reads Activity.Events on every enumeration, including after stop callbacks.
    // No second event list or completion-time snapshot is retained by Datadog.
    internal IReadOnlyCollection<SpanEvent>? Events => TryGetActivity(out var activity) && activity.HasEvents() ? _events ??= new ActivityEventCollection(this) : null;

    public override string? GetTag(string key)
        => (TryGetActivity(out var activity) ? GetActivityTag(activity, key) : null) ?? IntegrationTags?.GetTag(key) ?? base.GetTag(key);

    public override void SetTag(string key, string? value)
    {
        // Preserve generated-property setters used by typed integration tags.
        // Those properties stay authoritative as integrations update them directly.
        IntegrationTags?.SetTag(key, value);
        if (TryGetActivity(out var activity))
        {
            var additional = IntegrationTags is null || (IntegrationTags is TagsList tags && tags.GetAdditionalTag(key) is not null);
            activity.SetTag(key, additional ? value : null);
        }
        else
        {
            base.SetTag(key, value);
        }
    }

    public override void EnumerateTags<TProcessor>(ref TProcessor processor, bool openTelemetrySemanticsEnabled)
    {
        if (!TryGetActivity(out var activity))
        {
            IntegrationTags?.EnumerateTags(ref processor, openTelemetrySemanticsEnabled);
            base.EnumerateTags(ref processor, openTelemetrySemanticsEnabled);
            return;
        }

        var filter = new TagFilter<TProcessor>(processor, activity, IntegrationTags, filterIntegration: true, remapReservedKeys: !OwnsActivity && !OpenTelemetrySemanticsEnabled);
        base.EnumerateTags(ref filter, openTelemetrySemanticsEnabled);
        filter.FilterIntegration = false;
        IntegrationTags?.EnumerateTags(ref filter, openTelemetrySemanticsEnabled);
        processor = filter.Processor;

        foreach (var tag in OwnsActivity ? activity.TagObjects : ConvertedTags(activity))
        {
            if (tag.Value is string value)
            {
                processor.Process(new TagItem<string>(tag.Key, value, default));
            }
            else if (OwnsActivity && tag.Value is int intValue)
            {
                processor.Process(new TagItem<int>(tag.Key, intValue, default));
            }
        }
    }

    public override double? GetMetric(string key)
        => (!OwnsActivity && TryGetActivity(out var activity) ? GetActivityMetric(activity, key) : null) ?? IntegrationTags?.GetMetric(key) ?? base.GetMetric(key);

    public override void SetMetric(string key, double? value)
    {
        if (IntegrationTags is { } tags)
        {
            tags.SetMetric(key, value);
        }
        else
        {
            base.SetMetric(key, value);
        }
    }

    public override void SetMetaStruct(string key, byte[]? value)
    {
        if (IntegrationTags is { } tags)
        {
            tags.SetMetaStruct(key, value);
        }
        else
        {
            base.SetMetaStruct(key, value);
        }
    }

    public override bool HasMetaStruct() => IntegrationTags?.HasMetaStruct() ?? base.HasMetaStruct();

    public override void EnumerateMetaStruct<TProcessor>(ref TProcessor processor)
    {
        if (IntegrationTags is { } tags)
        {
            tags.EnumerateMetaStruct(ref processor);
        }
        else
        {
            base.EnumerateMetaStruct(ref processor);
        }
    }

    public override void EnumerateMetrics<TProcessor>(ref TProcessor processor)
    {
        if (OwnsActivity || !TryGetActivity(out var activity))
        {
            base.EnumerateMetrics(ref processor);
            IntegrationTags?.EnumerateMetrics(ref processor);
            return;
        }

        var filter = new MetricFilter<TProcessor>(processor, this, activity);
        base.EnumerateMetrics(ref filter);
        IntegrationTags?.EnumerateMetrics(ref filter);
        processor = filter.Processor;

        foreach (var tag in ConvertedTags(activity))
        {
            if (GetNumber(tag.Value) is { } number)
            {
                processor.Process(new TagItem<double>(tag.Key, number, default));
            }
        }
    }

    internal static ActivityBackingStore? TryAdopt(IActivity activity, SpanContext context)
    {
        try
        {
            if (activity.Instance?.GetType().Assembly.GetName().Version?.Major is >= 6 && activity.Instance.TryDuckCast<IActivity6>(out var activity6))
            {
                if (activity6.TraceId == context.RawTraceId && activity6.SpanId == context.RawSpanId)
                {
                    return new ActivityBackingStore(activity6, context, ownsActivity: false);
                }
            }
        }
        catch (Exception ex)
        {
            Log.Error(ex, "Unable to adopt Activity for span storage; using Datadog span storage");
        }

        return null;
    }

    internal void RetainStoppedActivity(IActivity6 activity) => Volatile.Write(ref _activity, activity);

    // SDK resources are fallback Datadog metadata, not Activity attributes. In
    // particular, service.name must not overwrite a span's explicit override.
    internal void SetResourceAttribute(string key, string? value) => base.SetTag(key, value);

    private static double? GetNumber(object? value) => value switch
    {
        byte number => number,
        sbyte number => number,
        short number => number,
        ushort number => number,
        int number => number,
        uint number => number,
        long number => number,
        ulong number => number,
        float number => number,
        double number => number,
        _ => null,
    };

    private static IEnumerable<KeyValuePair<string, object?>> ConvertTag(string key, object? value, bool unroll)
    {
        switch (value)
        {
            case null:
                yield break;
            case string text:
                yield return new(key, text);
                break;
            case bool boolean:
                yield return new(key, boolean ? "true" : "false");
                break;
            case IEnumerable items when unroll:
                var index = 0;
                foreach (var item in items)
                {
                    foreach (var converted in ConvertTag(key + "." + IntStringCache.ToInvariantString(index++), item, unroll: false))
                    {
                        yield return converted;
                    }
                }

                if (index == 0)
                {
                    yield return new(key, "[]");
                }

                break;
            case IEnumerable:
                yield return new(key, JsonHelper.SerializeObject(value));
                break;
            default:
                yield return new(key, GetNumber(value) is { } number ? number : value.ToString());
                break;
        }
    }

    private double? GetActivityMetric(IActivity6 activity, string key)
    {
        foreach (var tag in ConvertedTags(activity))
        {
            if (tag.Key == key && tag.Value is double number)
            {
                return number;
            }
        }

        return null;
    }

    private string? GetActivityTag(IActivity6 activity, string key)
    {
        if (OwnsActivity)
        {
            return activity.GetTagItem(key) as string;
        }

        foreach (var tag in ConvertedTags(activity))
        {
            if (tag.Key == key && tag.Value is string text)
            {
                return text;
            }
        }

        return null;
    }

    // Convert at enumeration time without copying the Activity's tags into another
    // collection. This preserves the bridge's legacy scalar/array conversion.
    private IEnumerable<KeyValuePair<string, object?>> ConvertedTags(IActivity6 activity)
    {
        foreach (var tag in activity.TagObjects)
        {
            var key = tag.Key;
            var value = tag.Value;
            if (!OpenTelemetrySemanticsEnabled)
            {
                if (OtlpHelpers.IsReservedSpanAttribute(key))
                {
                    continue;
                }

                if (key == "http.response.status_code")
                {
                    key = Trace.Tags.HttpStatusCode;
                    if (activity.GetTagItem(key) is not null)
                    {
                        continue;
                    }
                }

                if (key == Trace.Tags.HttpStatusCode && value is int statusCode)
                {
                    value = IntStringCache.ToInvariantString(statusCode);
                }

                if (key == "otel.status_code")
                {
                    value = value switch
                    {
                        "OK" => "STATUS_CODE_OK",
                        "ERROR" => "STATUS_CODE_ERROR",
                        "UNSET" => "STATUS_CODE_UNSET",
                        _ => value,
                    };
                }
            }

            foreach (var converted in ConvertTag(key, value, unroll: true))
            {
                if (converted.Key == tag.Key || activity.GetTagItem(converted.Key) is null)
                {
                    yield return converted;
                }
            }
        }
    }

    private bool TryGetActivity([NotNullWhen(true)] out IActivity6? activity)
    {
        if (Volatile.Read(ref _activity) is { } retained)
        {
            activity = retained;
            return true;
        }

        if (_activityReference is not null && _activityReference.TryGetTarget(out var instance))
        {
            activity = instance.DuckCast<IActivity6>();
            return true;
        }

        activity = null;
        return false;
    }

    internal static ActivityBackingStore? TryStart(Tracer tracer, string operationName, ISpanContext? parent, DateTimeOffset? startTime, ITags? tags = null, string? serviceName = null, string? serviceNameSource = null, TraceId traceId = default, ulong spanId = 0, string? rawTraceId = null, string? rawSpanId = null)
    {
        try
        {
            return ActivityFactory.Value?.Start(tracer, operationName, parent, startTime, tags, serviceName, serviceNameSource, traceId, spanId, rawTraceId, rawSpanId);
        }
        catch (Exception ex)
        {
            Log.Error(ex, "Unable to create Activity-backed span; using Datadog span storage");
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
        if (!OwnsActivity)
        {
            // The application's Stop owns its duration and Current restoration.
            // For abandoned Activities only the fallback duration is available.
            _duration = duration;
            return;
        }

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
            // Preserve Datadog's zero-duration contract while stopping the Activity
            // with its required nonzero sentinel. Later callback edits stay live.
            // Runtime dependency: the non-public Duration setter and Stop's behavior
            // of preserving a nonzero duration are implementation details, not an
            // Activity API contract. Revalidate both when upgrading DiagnosticSource.
            Volatile.Write(ref _durationWasClamped, duration <= TimeSpan.Zero ? 1 : 0);
            Activity.Duration = duration > TimeSpan.Zero ? duration : TimeSpan.FromTicks(1);
            Activity.Stop();
        }
        catch (Exception ex)
        {
            // A consumer's stop callback must not prevent Datadog from exporting the span.
            Log.Warning(ex, "Error stopping Activity-backed span");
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

    private struct TagFilter<TProcessor> : IItemProcessor<string>, IItemProcessor<int>
        where TProcessor : struct, IItemProcessor<string>, IItemProcessor<int>
    {
        private readonly IActivity6 _activity;
        private readonly ITags? _integrationTags;
        private readonly bool _remapReservedKeys;
        internal TProcessor Processor;
        internal bool FilterIntegration;

        internal TagFilter(TProcessor processor, IActivity6 activity, ITags? integrationTags, bool filterIntegration, bool remapReservedKeys)
        {
            Processor = processor;
            _activity = activity;
            _integrationTags = integrationTags;
            _remapReservedKeys = remapReservedKeys;
            FilterIntegration = filterIntegration;
        }

        public void Process(TagItem<string> item)
        {
            if (ShouldInclude(item.Key))
            {
                Processor.Process(item);
            }
        }

        public void Process(TagItem<int> item)
        {
            if (ShouldInclude(item.Key))
            {
                Processor.Process(item);
            }
        }

        private readonly bool ShouldInclude(string key)
            => (_activity.GetTagItem(key) is null || (_remapReservedKeys && OtlpHelpers.IsReservedSpanAttribute(key)))
            && (!FilterIntegration || _integrationTags?.GetTag(key) is null);
    }

    private struct MetricFilter<TProcessor> : IItemProcessor<double>
        where TProcessor : struct, IItemProcessor<double>
    {
        private readonly IActivity6 _activity;
        private readonly ActivityBackingStore _store;
        internal TProcessor Processor;

        internal MetricFilter(TProcessor processor, ActivityBackingStore store, IActivity6 activity)
        {
            Processor = processor;
            _activity = activity;
            _store = store;
        }

        public void Process(TagItem<double> item)
        {
            if (_store.GetActivityMetric(_activity, item.Key) is null)
            {
                Processor.Process(item);
            }
        }
    }

    private sealed class ActivityEventCollection : IReadOnlyCollection<SpanEvent>
    {
        private readonly ActivityBackingStore _store;

        internal ActivityEventCollection(ActivityBackingStore store) => _store = store;

        public int Count
        {
            get
            {
                if (!_store.TryGetActivity(out var activity))
                {
                    return 0;
                }

                var events = activity.Events;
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
            if (!_store.TryGetActivity(out var activity))
            {
                yield break;
            }

            foreach (var item in activity.Events)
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
        private readonly IActivitySourceStart _sourceStart;
        private readonly MethodInfo _createActivity;
        private readonly MethodInfo _parseContext;
        private readonly ConstructorInfo _createContext;
        private readonly ConstructorInfo _createEvent;
        private readonly ConstructorInfo _createEventTags;
        private readonly MethodInfo _addEvent;
        private readonly PropertyInfo _current;
        private readonly object _emptyContext;
        private readonly object[] _kinds;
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
            var kindType = assembly.GetType("System.Diagnostics.ActivityKind", throwOnError: true)!;
            _kinds = Enumerable.Range(0, 5).Select(kind => Enum.ToObject(kindType, kind)).ToArray();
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
                _sourceStart = _source.DuckCast<IActivitySourceStart>();
            }
            catch
            {
                ((IDisposable)listener).Dispose();
                throw;
            }

            // Source and listener intentionally live for the process lifetime in this POC.
        }

        internal ActivityBackingStore Start(Tracer tracer, string operationName, ISpanContext? parent, DateTimeOffset? startTime, ITags? tags, string? serviceName, string? serviceNameSource, TraceId explicitTraceId, ulong explicitSpanId, string? rawTraceId, string? rawSpanId)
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

                var parentContext = CreateParentContext(parent, explicitSpanId == 0 ? currentTraceId : null, explicitSpanId == 0 ? currentSpanId : null);
                if (ReferenceEquals(parent, SpanContext.None) && explicitTraceId != Trace.TraceId.Zero)
                {
                    // A context with a trace ID and zero parent span ID seeds root
                    // sampling without inventing an actual parent operation.
                    // Runtime dependency: ActivityCreationOptions retains the trace
                    // ID even though this is not a valid propagation parent context.
                    // Changing that behavior would change the ID seen by samplers.
                    var parsed = _parseContext.Invoke(null, ["00-" + (rawTraceId ?? HexString.ToHexString(explicitTraceId)) + "-0000000000000001-00", null])!.DuckCast<IActivityContext>();
                    parentContext = _createContext.Invoke([parsed.TraceId.Instance, Activator.CreateInstance(parsed.SpanId.Type), Enum.ToObject(_createContext.GetParameters()[2].ParameterType, 0), null, false]);
                }

                var kind = tags?.GetTag(Trace.Tags.SpanKind) switch
                {
                    SpanKinds.Server => 1,
                    SpanKinds.Client => 2,
                    SpanKinds.Producer => 3,
                    SpanKinds.Consumer => 4,
                    _ => 0,
                };
                // Ordering dependency: CreateActivity runs listener sampling before
                // returning an unstarted Activity. The supplied trace ID is already
                // visible to samplers; the reserved span ID is installed below.
                var instance = _createActivity.Invoke(_source, [operationName, _kinds[kind], parentContext, null, null, _idFormat])!;
                activity = instance.DuckCast<IActivity6>();
                var start = startTime ?? ((parent as SpanContext)?.TraceContext?.Clock ?? TraceClock.Instance).UtcNow;
                activity.SetStartTime(start.UtcDateTime);
                if (explicitSpanId == 0)
                {
                    activity.Start();
                }
                else
                {
                    // Activity.Start rejects an already assigned span ID. Follow its
                    // W3C start sequence for reserved IDs so every start observer sees
                    // the final ID, including legacy integrations resuming a context.
                    // Runtime dependency: this reproduces the private Start sequence
                    // rather than calling the public API. GenerateW3CId must leave
                    // the formatted Id uncached until we replace _spanId, and
                    // NotifyActivityStart must only notify observers, without sampling
                    // again. Keep this sequence aligned with Activity.Start's implementation.
                    var activityStart = instance.DuckCast<IActivityStart>();
                    activityStart.PreviousActiveActivity = _current.GetValue(null);
                    activityStart.GenerateW3CId();
                    activity.SpanId = rawSpanId ?? HexString.ToHexString(explicitSpanId);
                    activity.Current = instance;
                    _sourceStart.NotifyActivityStart(instance);
                }

                if (activity.TraceId is not { } activityTraceId || activity.SpanId is not { } activitySpanId ||
                    !HexString.TryParseTraceId(activityTraceId, out var traceId) || traceId == Trace.TraceId.Zero ||
                    !HexString.TryParseUInt64(activitySpanId, out var spanId) || spanId == 0)
                {
                    throw new InvalidOperationException("Activity did not generate valid span identifiers.");
                }

                var context = tracer.CreateSpanContext(parent, serviceName, traceId, spanId, rawTraceId ?? activityTraceId, rawSpanId ?? activitySpanId, serviceNameSource);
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
                // This relies on CreateActivity resolving a default context from
                // Activity.Current before sampling and retaining that parent object.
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
