// <copyright file="ActivityBackingStore.cs" company="Datadog">
// Unless explicitly stated otherwise all files in this repository are licensed under the Apache 2 License.
// This product includes software developed at Datadog (https://www.datadoghq.com/). Copyright 2017 Datadog, Inc.
// </copyright>

#nullable enable

using System;
using System.Collections;
using System.Collections.Generic;
using System.Globalization;
using System.Runtime.CompilerServices;
using System.Text;
using System.Threading;
using Datadog.Trace.Activity.DuckTypes;
using Datadog.Trace.Activity.Helpers;
using Datadog.Trace.DuckTyping;
using Datadog.Trace.Logging;
using Datadog.Trace.Tagging;
using Datadog.Trace.Util;
using Datadog.Trace.Util.Json;

namespace Datadog.Trace.Activity
{
    internal sealed class ActivityBackingStore : OpenTelemetryTags
    {
        internal const string FeatureName = "activity_backed_spans";
        internal const string SourceName = "Datadog.Trace.ActivityBackedSpans";

        private static readonly IDatadogLogger Log = DatadogLogging.GetLoggerFor<ActivityBackingStore>();
        private static readonly object UnsetAdoptedResourceName = new();
        private static readonly ConditionalWeakTable<object, IActivity6> AdoptedActivityProxies = new();
        private static readonly ConditionalWeakTable<object, MaterializedEnumerableCache> AdoptedEnumerableCaches = new();

        private static readonly bool IsDotNet10
#if NET10_0_OR_GREATER
            = true;
#else
            = FrameworkDescription.Instance.RuntimeVersion.Major >= 10;
#endif

        private readonly IActivity6? _ownedActivity;
        private readonly WeakReference<object>? _adoptedActivity;
        private readonly string? _fallbackResourceName;
        private IActivity6? _retainedStoppedActivity;
        private ITags? _integrationTags;
        private object? _integrationTagsLock;
        private TagsList? _fallbackTags;
        private object? _adoptedResourceName = UnsetAdoptedResourceName;
        private long _fallbackStartTimeTicks;
        private long _fallbackDurationTicks;
        private int _durationWasClamped;
        private ActivityEventCollection? _events;

        internal ActivityBackingStore(IActivity6 activity)
        {
            _ownedActivity = activity;
        }

        private ActivityBackingStore(IActivity6 activity, object activityInstance)
        {
            _adoptedActivity = new WeakReference<object>(activityInstance);
            GetOrCreateAdoptedProxy(activityInstance, activity);
            _fallbackResourceName = activity.DisplayName ?? activity.OperationName ?? string.Empty;
            _fallbackStartTimeTicks = activity.StartTimeUtc.Ticks;
        }

        public override string? SpanKind
        {
            get => GetTag(Tags.SpanKind);
            set => SetTag(Tags.SpanKind, value);
        }

        public override string? OtelTraceId
        {
            get => GetTag("otel.trace_id");
            set => SetTag("otel.trace_id", value);
        }

        public override string? OtelLibraryName
        {
            get => GetTag("otel.library.name");
            set => SetTag("otel.library.name", value);
        }

        public override string? OtelLibraryVersion
        {
            get => GetTag("otel.library.version");
            set => SetTag("otel.library.version", value);
        }

        public override string? OtelStatusCode
        {
            get => GetTag("otel.status_code");
            set => SetTag("otel.status_code", value);
        }

        internal bool OwnsActivity => _ownedActivity is not null;

        internal bool OpenTelemetrySemanticsEnabled { get; set; }

        internal object? ActivityObject
        {
            get
            {
                if (_ownedActivity is not null)
                {
                    return _ownedActivity.Instance;
                }

                if (Volatile.Read(ref _retainedStoppedActivity) is { } retained)
                {
                    return retained.Instance;
                }

                return _adoptedActivity is not null && _adoptedActivity.TryGetTarget(out var target)
                    ? target
                    : null;
            }
        }

        internal ITags? IntegrationTags
        {
            get => Volatile.Read(ref _integrationTags);
            set => Volatile.Write(ref _integrationTags, value);
        }

        // Reads Activity.Events live on every enumeration, including after stop callbacks.
        // No second event list or completion-time snapshot is retained by Datadog.
        internal IReadOnlyCollection<SpanEvent>? Events
        {
            get
            {
                if (TryGetActivity() is not { } activity || !ActivityBackedFactory.HasEvents(activity))
                {
                    return null;
                }

                return Volatile.Read(ref _events) ?? CreateEventsCollection();

                ActivityEventCollection CreateEventsCollection()
                {
                    var created = new ActivityEventCollection(this);
                    return Interlocked.CompareExchange(ref _events, created, null) ?? created;
                }
            }
        }

        internal string? ResourceName
        {
            get
            {
                if (_ownedActivity is not null)
                {
                    return _ownedActivity.DisplayName;
                }

                var overrideName = Volatile.Read(ref _adoptedResourceName);
                if (!ReferenceEquals(overrideName, UnsetAdoptedResourceName))
                {
                    return (string?)overrideName;
                }

                return TryGetActivity()?.DisplayName ?? _fallbackResourceName;
            }

            set
            {
                if (_ownedActivity is not null)
                {
                    _ownedActivity.DisplayName = value ?? _ownedActivity.OperationName ?? string.Empty;
                }
                else
                {
                    Volatile.Write(ref _adoptedResourceName, value);
                }
            }
        }

        internal DateTime StartTimeUtc
        {
            get => TryGetActivity()?.StartTimeUtc ?? new DateTime(Interlocked.Read(ref _fallbackStartTimeTicks), DateTimeKind.Utc);
            set
            {
                var utc = value.Kind == DateTimeKind.Utc ? value : value.ToUniversalTime();
                if (_ownedActivity is not null)
                {
                    _ownedActivity.SetStartTime(utc);
                }
                else
                {
                    Interlocked.Exchange(ref _fallbackStartTimeTicks, utc.Ticks);
                }
            }
        }

        internal TimeSpan Duration
        {
            get
            {
                if (_ownedActivity is not null)
                {
                    var duration = _ownedActivity.Duration;
                    return Volatile.Read(ref _durationWasClamped) != 0 && duration == TimeSpan.FromTicks(1)
                        ? TimeSpan.Zero
                        : duration;
                }

                if (TryGetActivity() is { } activity && activity.Duration > TimeSpan.Zero)
                {
                    return activity.Duration;
                }

                return TimeSpan.FromTicks(Interlocked.Read(ref _fallbackDurationTicks));
            }

            set
            {
                if (_ownedActivity is not null)
                {
                    if (value <= TimeSpan.Zero)
                    {
                        Volatile.Write(ref _durationWasClamped, 1);
                        _ownedActivity.SetEndTime(_ownedActivity.StartTimeUtc);
                    }
                    else
                    {
                        Volatile.Write(ref _durationWasClamped, 0);
                        _ownedActivity.SetEndTime(_ownedActivity.StartTimeUtc + value);
                    }
                }
                else
                {
                    var clamped = value < TimeSpan.Zero ? TimeSpan.Zero : value;
                    Interlocked.Exchange(ref _fallbackDurationTicks, clamped.Ticks);
                }
            }
        }

        internal static ActivityBackingStore? TryAdopt(IActivity? activity, SpanContext? context)
        {
            if (activity?.Instance is not { } instance || context is null)
            {
                return null;
            }

            try
            {
                if (!ActivityBackedFactory.IsActivityInstance(instance))
                {
                    return null;
                }

                var activity6 = activity as IActivity6;
                if (activity6 is null && !instance.TryDuckCast<IActivity6>(out activity6))
                {
                    return null;
                }

                if (activity6 is null || string.Equals(activity6.Source.Name, SourceName, StringComparison.Ordinal))
                {
                    return null;
                }

                if (activity6.TraceId is not { Length: 32 } activityTraceId
                    || activity6.SpanId is not { Length: 16 } activitySpanId
                    || !HexString.TryParseTraceId(activityTraceId, out var parsedTraceId)
                    || parsedTraceId == TraceId.Zero
                    || parsedTraceId != context.TraceId128
                    || !HexString.TryParseUInt64(activitySpanId, out var parsedSpanId)
                    || parsedSpanId == 0
                    || parsedSpanId != context.SpanId
                    || !string.Equals(activityTraceId, context.RawTraceId, StringComparison.OrdinalIgnoreCase)
                    || !string.Equals(activitySpanId, context.RawSpanId, StringComparison.OrdinalIgnoreCase))
                {
                    return null;
                }

                return new ActivityBackingStore(activity6, instance);
            }
            catch (Exception ex)
            {
                Log.Error(ex, "Unable to adopt Activity for span storage; using Datadog span storage");
                return null;
            }
        }

        public override string? GetTag(string key)
        {
            if (key is null)
            {
                return null;
            }

            if (TryGetActivity() is { } activity)
            {
                if (OwnsActivity)
                {
                    var rawValue = activity.GetTagItem(key);
                    if (rawValue is not null && ConvertTagValue(rawValue) is { } converted)
                    {
                        return converted;
                    }
                }
                else if (TryGetAdoptedActivityTag(activity, key, remapOtelKeys: !OpenTelemetrySemanticsEnabled, out var adoptedTag))
                {
                    return adoptedTag;
                }
            }

            return IntegrationTags?.GetTag(key) ?? Volatile.Read(ref _fallbackTags)?.GetTag(key);
        }

        public override void SetTag(string key, string? value)
        {
            if (key is null)
            {
                return;
            }

            if (value is null)
            {
                Volatile.Read(ref _fallbackTags)?.SetTag(key, null);
            }

            if (IntegrationTags is not null)
            {
                // Order the IntegrationTags write and Activity mirror as one operation so
                // concurrent writers cannot leave Span.Tags and Activity out of sync.
                lock (GetIntegrationTagsLock())
                {
                    if (IntegrationTags is { } integrationTags)
                    {
                        // Preserve generated-property setters used by typed integration tags.
                        // Those properties stay authoritative as integrations update them directly.
                        integrationTags.SetTag(key, value);
                        if (TryGetActivity() is { } liveActivity)
                        {
                            var isAdditional = integrationTags is TagsList tagsList && tagsList.GetAdditionalTag(key) is not null;
                            liveActivity.SetTag(key, isAdditional ? value : null);
                        }

                        return;
                    }
                }
            }

            if (TryGetActivity() is { } activity)
            {
                activity.SetTag(key, value);
            }
            else if (value is not null)
            {
                GetOrCreateFallbackTags().SetTag(key, value);
            }
        }

        public override void SetTags(
            KeyValuePair<string, string?> tag1,
            KeyValuePair<string, string?> tag2,
            KeyValuePair<string, string?> tag3)
        {
            SetTag(tag1.Key, tag1.Value);
            SetTag(tag2.Key, tag2.Value);
            SetTag(tag3.Key, tag3.Value);
        }

        public override void SetTags(
            KeyValuePair<string, string?> tag1,
            KeyValuePair<string, string?> tag2,
            KeyValuePair<string, string?> tag3,
            KeyValuePair<string, string?> tag4)
        {
            SetTag(tag1.Key, tag1.Value);
            SetTag(tag2.Key, tag2.Value);
            SetTag(tag3.Key, tag3.Value);
            SetTag(tag4.Key, tag4.Value);
        }

        public override void SetTags(
            KeyValuePair<string, string?> tag1,
            KeyValuePair<string, string?> tag2,
            KeyValuePair<string, string?> tag3,
            KeyValuePair<string, string?> tag4,
            KeyValuePair<string, string?> tag5,
            KeyValuePair<string, string?> tag6,
            KeyValuePair<string, string?> tag7)
        {
            SetTag(tag1.Key, tag1.Value);
            SetTag(tag2.Key, tag2.Value);
            SetTag(tag3.Key, tag3.Value);
            SetTag(tag4.Key, tag4.Value);
            SetTag(tag5.Key, tag5.Value);
            SetTag(tag6.Key, tag6.Value);
            SetTag(tag7.Key, tag7.Value);
        }

        public override void EnumerateTags<TProcessor>(ref TProcessor processor, bool openTelemetrySemanticsEnabled)
        {
            var activity = TryGetActivity();
            var liveActivity = activity is not null && activity.HasTagObjects() ? activity : null;
            var integrationTags = IntegrationTags;
            var fallbackTags = Volatile.Read(ref _fallbackTags);
            var remapOtelKeys = !OwnsActivity && !openTelemetrySemanticsEnabled;

            if (liveActivity is not null && !OwnsActivity)
            {
                // Enumerate adopted Activity TagObjects before acquiring any TagsList lock so lazy
                // IEnumerable values are materialized outside TagsList locks and never deadlock if
                // an iterator reads fallback or integration tags on the same span.
                var state = new AdoptedTagEnumerationState<TProcessor>(this, liveActivity, processor, remapOtelKeys);
                AdoptedTagObjectEnumerator<TProcessor>.Enumerate(liveActivity.TagObjects, ref state);
                processor = state.Processor;
            }

            if (fallbackTags is not null)
            {
                if (liveActivity is not null || integrationTags is not null)
                {
                    var fallbackFilter = new FallbackTagFilter<TProcessor>(this, processor, liveActivity, integrationTags, remapOtelKeys);
                    fallbackTags.EnumerateTags(ref fallbackFilter, openTelemetrySemanticsEnabled);
                    processor = fallbackFilter.Processor;
                }
                else
                {
                    fallbackTags.EnumerateTags(ref processor, openTelemetrySemanticsEnabled);
                }
            }

            if (integrationTags is not null)
            {
                if (liveActivity is not null)
                {
                    var filter = new TagFilter<TProcessor>(this, processor, liveActivity, remapOtelKeys);
                    integrationTags.EnumerateTags(ref filter, openTelemetrySemanticsEnabled);
                    processor = filter.Processor;
                }
                else
                {
                    integrationTags.EnumerateTags(ref processor, openTelemetrySemanticsEnabled);
                }
            }

            if (liveActivity is not null && OwnsActivity)
            {
                OwnedTagObjectEnumerator<TProcessor>.Enumerate(liveActivity.TagObjects, ref processor);
            }
        }

        public override double? GetMetric(string key)
        {
            if (key is null)
            {
                return null;
            }

            if (!OwnsActivity
                && TryGetActivity() is { } activity
                && GetAdoptedActivityMetric(activity, key, remapOtelKeys: !OpenTelemetrySemanticsEnabled) is { } metric)
            {
                return metric;
            }

            return IntegrationTags?.GetMetric(key) ?? base.GetMetric(key);
        }

        public override void SetMetric(string key, double? value)
        {
            if (IntegrationTags is { } integrationTags)
            {
                integrationTags.SetMetric(key, value);
                if (value is null && base.GetMetric(key) is not null)
                {
                    base.SetMetric(key, null);
                }
            }
            else
            {
                base.SetMetric(key, value);
            }
        }

        public override void EnumerateMetrics<TProcessor>(ref TProcessor processor)
        {
            var adoptedActivity = !OwnsActivity ? TryGetActivity() : null;
            var liveAdoptedActivity = adoptedActivity is not null && adoptedActivity.HasTagObjects() ? adoptedActivity : null;
            var integrationTags = IntegrationTags;
            var remapOtelKeys = !OpenTelemetrySemanticsEnabled;

            if (liveAdoptedActivity is not null)
            {
                // Enumerate adopted Activity TagObjects before acquiring any TagsList lock so lazy
                // IEnumerable values are materialized outside TagsList locks.
                var state = new AdoptedMetricEnumerationState<TProcessor>(this, liveAdoptedActivity, processor, remapOtelKeys);
                TagObjectMetricEnumerator<TProcessor>.Enumerate(liveAdoptedActivity.TagObjects, ref state);
                processor = state.Processor;

                if (integrationTags is not null)
                {
                    var baseFilter = new CombinedMetricFilter<TProcessor>(this, processor, integrationTags, liveAdoptedActivity, remapOtelKeys);
                    base.EnumerateMetrics(ref baseFilter);
                    processor = baseFilter.Processor;

                    var integrationFilter = new ActivityMetricFilter<TProcessor>(this, processor, liveAdoptedActivity, remapOtelKeys);
                    integrationTags.EnumerateMetrics(ref integrationFilter);
                    processor = integrationFilter.Processor;
                }
                else
                {
                    var baseFilter = new ActivityMetricFilter<TProcessor>(this, processor, liveAdoptedActivity, remapOtelKeys);
                    base.EnumerateMetrics(ref baseFilter);
                    processor = baseFilter.Processor;
                }

                return;
            }

            if (integrationTags is not null)
            {
                var filter = new MetricFilter<TProcessor>(processor, integrationTags);
                base.EnumerateMetrics(ref filter);
                processor = filter.Processor;
                integrationTags.EnumerateMetrics(ref processor);
                return;
            }

            base.EnumerateMetrics(ref processor);
        }

        public override bool HasMetaStruct()
            => IntegrationTags?.HasMetaStruct() ?? base.HasMetaStruct();

        public override void SetMetaStruct(string key, byte[]? value)
        {
            if (IntegrationTags is { } integrationTags)
            {
                integrationTags.SetMetaStruct(key, value);
            }
            else
            {
                base.SetMetaStruct(key, value);
            }
        }

        public override void EnumerateMetaStruct<TProcessor>(ref TProcessor processor)
        {
            if (IntegrationTags is { } integrationTags)
            {
                integrationTags.EnumerateMetaStruct(ref processor);
            }
            else
            {
                base.EnumerateMetaStruct(ref processor);
            }
        }

        internal IActivity6? TryGetActivity()
        {
            if (_ownedActivity is not null)
            {
                return _ownedActivity;
            }

            if (Volatile.Read(ref _retainedStoppedActivity) is { } retained)
            {
                return retained;
            }

            return _adoptedActivity is not null && _adoptedActivity.TryGetTarget(out var target)
                ? GetOrCreateAdoptedProxy(target)
                : null;
        }

        /// <summary>
        /// Retains the stopped Activity for asynchronous serialization without pinning still-running
        /// adopted Activities. Because <see cref="Span.Finish(DateTimeOffset)"/> queues the span
        /// immediately inside Datadog's Stop callback, visibility of mutations performed by later
        /// ActivityListener Stop callbacks is best-effort relative to export timing.
        /// </summary>
        internal void RetainStoppedActivity(IActivity6? activity)
        {
            if (activity is null || OwnsActivity || activity.Instance is null)
            {
                return;
            }

            if (_adoptedActivity is not null
                && _adoptedActivity.TryGetTarget(out var target)
                && ReferenceEquals(target, activity.Instance))
            {
                Volatile.Write(ref _retainedStoppedActivity, activity);
            }
        }

        internal void ClearAdoptedResourceNameOverride()
        {
            Volatile.Write(ref _adoptedResourceName, UnsetAdoptedResourceName);
        }

        /// <summary>
        /// Returns <paramref name="enumerable"/> unchanged when it already exposes a repeatable
        /// collection count, or materializes non-collection/single-pass iterators once into an
        /// Activity-scoped repeatable snapshot keyed weakly by the Activity instance.
        /// </summary>
        internal IEnumerable GetRepeatableEnumerable(IEnumerable enumerable)
            => GetRepeatableEnumerable(ActivityObject, enumerable);

        internal void SetResourceAttribute(string key, string? value)
        {
            if (key is null)
            {
                return;
            }

            if (value is null)
            {
                Volatile.Read(ref _fallbackTags)?.SetTag(key, null);
                return;
            }

            GetOrCreateFallbackTags().SetTag(key, value);
        }

        internal void AddEvent(SpanEvent spanEvent)
        {
            if (spanEvent is null || ActivityObject is not { } activityObject)
            {
                return;
            }

            ActivityBackedFactory.AddEvent(activityObject, spanEvent);
        }

        internal void Finish(TimeSpan duration, object? restoreCandidate = null)
        {
            if (duration < TimeSpan.Zero)
            {
                duration = TimeSpan.Zero;
            }

            if (_ownedActivity is null)
            {
                Interlocked.Exchange(ref _fallbackDurationTicks, duration.Ticks);
                return;
            }

            var currentBeforeStop = ActivityBackedFactory.GetCurrentActivity();
            var wasCurrent = ReferenceEquals(currentBeforeStop, _ownedActivity.Instance);
            var restoreActivity = ActivityBackedFactory.FindRunningActivityOrNull(
                wasCurrent ? restoreCandidate : currentBeforeStop);

            try
            {
                // Activity.SetEndTime clamps zero/negative durations to 1 tick so Activity.Stop()
                // does not overwrite an explicit zero duration with wall-clock elapsed time.
                Volatile.Write(ref _durationWasClamped, duration == TimeSpan.Zero ? 1 : 0);
                _ownedActivity.SetEndTime(_ownedActivity.StartTimeUtc + duration);
                _ownedActivity.Stop();
            }
            catch (Exception ex)
            {
                Log.Warning(ex, "Error stopping Activity-backed span");
            }
            finally
            {
                // Re-validate in case restoreActivity was stopped during Activity.Stop() callbacks.
                var safeRestore = ActivityBackedFactory.FindRunningActivityOrNull(restoreActivity);
                if (!ReferenceEquals(ActivityBackedFactory.GetCurrentActivity(), safeRestore))
                {
                    ActivityBackedFactory.SetCurrentActivity(safeRestore);
                }
            }
        }

        protected override void WriteAdditionalTags(StringBuilder builder)
        {
            var processor = new StringBuilderTagProcessor(builder);
            EnumerateTags(ref processor, openTelemetrySemanticsEnabled: OpenTelemetrySemanticsEnabled);
        }

        protected override void WriteAdditionalMetrics(StringBuilder builder)
        {
            var processor = new StringBuilderMetricProcessor(builder);
            var adoptedActivity = !OwnsActivity ? TryGetActivity() : null;
            var liveAdoptedActivity = adoptedActivity is not null && adoptedActivity.HasTagObjects() ? adoptedActivity : null;
            var remapOtelKeys = !OpenTelemetrySemanticsEnabled;

            if (liveAdoptedActivity is not null)
            {
                var state = new AdoptedMetricEnumerationState<StringBuilderMetricProcessor>(this, liveAdoptedActivity, processor, remapOtelKeys);
                TagObjectMetricEnumerator<StringBuilderMetricProcessor>.Enumerate(liveAdoptedActivity.TagObjects, ref state);
                processor = state.Processor;
            }

            if (IntegrationTags is { } integrationTags)
            {
                if (liveAdoptedActivity is not null)
                {
                    var filter = new ActivityMetricFilter<StringBuilderMetricProcessor>(this, processor, liveAdoptedActivity, remapOtelKeys);
                    integrationTags.EnumerateMetrics(ref filter);
                }
                else
                {
                    integrationTags.EnumerateMetrics(ref processor);
                }
            }
        }

        private static IActivity6? GetOrCreateAdoptedProxy(object target, IActivity6? existing = null)
        {
            if (AdoptedActivityProxies.TryGetValue(target, out var cached))
            {
                return cached;
            }

            var proxy = existing ?? (target.TryDuckCast<IActivity6>(out var created) ? created : null);
            if (proxy is null)
            {
                return null;
            }

            try
            {
                AdoptedActivityProxies.Add(target, proxy);
                return proxy;
            }
            catch (ArgumentException)
            {
                return AdoptedActivityProxies.TryGetValue(target, out cached) ? cached : proxy;
            }
        }

        private static bool IsUnrollableEnumerable(object value)
            => value is not string and IEnumerable items
               && OtlpHelpers.TryGetNonEnumeratedCount(items, out var count)
               && count > 0;

        private static bool IsNumericTypedEnumerable(IEnumerable items)
            => items is IEnumerable<byte>
                or IEnumerable<sbyte>
                or IEnumerable<short>
                or IEnumerable<ushort>
                or IEnumerable<int>
                or IEnumerable<uint>
                or IEnumerable<long>
                or IEnumerable<ulong>
                or IEnumerable<float>
                or IEnumerable<double>;

        private static bool IsNonNumericTypedEnumerable(IEnumerable items)
            => items is IEnumerable<string>
                or IEnumerable<bool>
                or IEnumerable<char>;

        private static string? ConvertDirectAdoptedTagValue(object? value)
        {
            switch (value)
            {
                case null:
                    return null;
                case string text:
                    return text;
                case bool boolean:
                    return boolean ? "true" : "false";
                case IEnumerable items:
                    return OtlpHelpers.TryGetNonEnumeratedCount(items, out var count) && count == 0
                        ? "[]"
                        : null;

                default:
                    return TryConvertMetricValue(value, out _) ? null : ConvertTagValue(value);
            }
        }

        private static string? ConvertUnrolledTagValue(object? value) => value switch
        {
            null => null,
            string text => text,
            bool boolean => boolean ? "true" : "false",
            IEnumerable => JsonHelper.SerializeObject(value),
            _ => ConvertTagValue(value),
        };

        private static bool TryConvertMetricValue(object? value, out double metric)
        {
            switch (value)
            {
                case byte b:
                    metric = b;
                    return true;
                case sbyte sb:
                    metric = sb;
                    return true;
                case short s:
                    metric = s;
                    return true;
                case ushort us:
                    metric = us;
                    return true;
                case int i:
                    metric = i;
                    return true;
                case uint ui:
                    metric = ui;
                    return true;
                case long l:
                    metric = l;
                    return true;
                case ulong ul:
                    metric = ul;
                    return true;
                case float f:
                    metric = f;
                    return true;
                case double d:
                    metric = d;
                    return true;
                default:
                    metric = 0;
                    return false;
            }
        }

        private static string? ConvertTagValue(object? value) => value switch
        {
            null => null,
            string text => text,
            bool boolean => boolean ? "true" : "false",
            int intValue => IntStringCache.ToInvariantString(intValue),
            IFormattable formattable => formattable.ToString(null, CultureInfo.InvariantCulture),
            _ => value.ToString(),
        };

        private static IEnumerable GetRepeatableEnumerable(object? activityObject, IEnumerable enumerable)
        {
            if (OtlpHelpers.TryGetNonEnumeratedCount(enumerable, out _))
            {
                return enumerable;
            }

            if (activityObject is null)
            {
                return MaterializedEnumerableEntry.MaterializeEnumerable(enumerable);
            }

            return AdoptedEnumerableCaches.GetOrCreateValue(activityObject).GetOrMaterialize(enumerable);
        }

        private bool HasActivityTag(IActivity6 activity, string key, bool remapOtelKeys)
        {
            if (OwnsActivity)
            {
                var value = activity.GetTagItem(key);
                return value is not null && (value is int || ConvertTagValue(value) is not null);
            }

            return TryGetAdoptedActivityTag(activity, key, remapOtelKeys, out _);
        }

        private bool TryNormalizeAdoptedTag(
            IActivity6 activity,
            string rawKey,
            object? rawValue,
            bool remapOtelKeys,
            out string key,
            out object? value)
        {
            if (rawValue is null)
            {
                key = rawKey;
                value = null;
                return false;
            }

            key = rawKey;
            value = rawValue is not string and IEnumerable rawEnumerable
                ? GetRepeatableEnumerable(activity.Instance, rawEnumerable)
                : rawValue;

            // Trace-level directives (e.g. manual.keep, manual.drop, env, version) are applied
            // to TraceContext in OtlpHelpers when scalar; numeric values and non-empty/unrollable
            // enumerables remain on the live metric / unrolling paths to match OtlpHelpers.SetTagObject.
            if (TraceContext.IsTraceContextTag(key)
                && !TryConvertMetricValue(value, out _)
                && !IsUnrollableEnumerable(value))
            {
                return false;
            }

            if (remapOtelKeys)
            {
                // Reserved Datadog metadata keys (operation.name, service.name, resource.name,
                // span.type, analytics.event) are converted in OtlpHelpers only for scalar/empty-collection
                // values; numeric values (e.g. analytics.event=0.5) stay live metrics and non-empty or
                // single-pass enumerables unroll to indexed attributes just like OtlpHelpers.SetTagObject.
                if (OtlpHelpers.IsReservedSpanAttribute(key)
                    && !TryConvertMetricValue(value, out _)
                    && !IsUnrollableEnumerable(value))
                {
                    return false;
                }

                if (string.Equals(key, "http.response.status_code", StringComparison.Ordinal)
                    && (value is int || (!TryConvertMetricValue(value, out _) && !IsUnrollableEnumerable(value))))
                {
                    key = Tags.HttpStatusCode;
                    if (activity.GetTagItem(key) is not null)
                    {
                        return false;
                    }
                }

                if (string.Equals(key, Tags.HttpStatusCode, StringComparison.Ordinal) && value is int statusCode)
                {
                    value = IntStringCache.ToInvariantString(statusCode);
                }
                else if (string.Equals(key, "otel.status_code", StringComparison.Ordinal) && value is string statusString)
                {
                    value = statusString switch
                    {
                        "OK" => "STATUS_CODE_OK",
                        "ERROR" => "STATUS_CODE_ERROR",
                        "UNSET" => "STATUS_CODE_UNSET",
                        _ => statusString,
                    };
                }
            }

            return true;
        }

        private bool TryGetAdoptedActivityTag(IActivity6 activity, string key, bool remapOtelKeys, out string? tagValue)
        {
            tagValue = null;
            var direct = activity.GetTagItem(key);
            if (direct is not null)
            {
                if (!TryNormalizeAdoptedTag(activity, key, direct, remapOtelKeys, out var normalizedKey, out var normalizedValue)
                    || !string.Equals(normalizedKey, key, StringComparison.Ordinal))
                {
                    return false;
                }

                if (TryConvertMetricValue(normalizedValue, out _))
                {
                    // Live numeric Activity attributes shadow fallback/integration string tags with the same key.
                    return true;
                }

                tagValue = ConvertDirectAdoptedTagValue(normalizedValue);
                return tagValue is not null;
            }

            if (remapOtelKeys && string.Equals(key, Tags.HttpStatusCode, StringComparison.Ordinal))
            {
                var otelStatusCode = activity.GetTagItem("http.response.status_code");
                if (otelStatusCode is not null
                    && TryNormalizeAdoptedTag(activity, "http.response.status_code", otelStatusCode, remapOtelKeys: true, out var normalizedKey, out var normalizedStatus)
                    && string.Equals(normalizedKey, Tags.HttpStatusCode, StringComparison.Ordinal))
                {
                    tagValue = ConvertDirectAdoptedTagValue(normalizedStatus);
                    return tagValue is not null;
                }
            }

            if (TryGetUnrolledElement(activity, key, remapOtelKeys, out var element)
                && element is not null)
            {
                if (TryConvertMetricValue(element, out _))
                {
                    return true;
                }

                tagValue = ConvertUnrolledTagValue(element);
                return tagValue is not null;
            }

            return false;
        }

        private double? GetAdoptedActivityMetric(IActivity6 activity, string key, bool remapOtelKeys)
        {
            var direct = activity.GetTagItem(key);
            if (direct is not null)
            {
                if (TryNormalizeAdoptedTag(activity, key, direct, remapOtelKeys, out var normalizedKey, out var normalizedValue)
                    && string.Equals(normalizedKey, key, StringComparison.Ordinal)
                    && TryConvertMetricValue(normalizedValue, out var metric))
                {
                    return metric;
                }

                return null;
            }

            if (TryGetUnrolledElement(activity, key, remapOtelKeys, out var element)
                && TryConvertMetricValue(element, out var elementMetric))
            {
                return elementMetric;
            }

            return null;
        }

        private bool TryGetUnrolledElement(IActivity6 activity, string key, bool remapOtelKeys, out object? element)
        {
            element = null;
            var dotIndex = key.LastIndexOf('.');
            if (dotIndex <= 0 || dotIndex >= key.Length - 1)
            {
                return false;
            }

            // Parse canonical non-negative integer suffix without allocating a Substring on hot-path misses.
            var firstChar = key[dotIndex + 1];
            if (firstChar < '0' || firstChar > '9')
            {
                return false;
            }

            if (firstChar == '0' && dotIndex + 2 < key.Length)
            {
                return false;
            }

            var targetIndex = 0;
            for (var i = dotIndex + 1; i < key.Length; i++)
            {
                var c = key[i];
                if (c < '0' || c > '9')
                {
                    return false;
                }

                var digit = c - '0';
                if (targetIndex > (int.MaxValue - digit) / 10)
                {
                    return false;
                }

                targetIndex = (targetIndex * 10) + digit;
            }

            var prefix = key.Substring(0, dotIndex);
            var rawPrefixValue = activity.GetTagItem(prefix);
            if (rawPrefixValue is null or string
                || !TryNormalizeAdoptedTag(activity, prefix, rawPrefixValue, remapOtelKeys, out _, out var normalizedPrefixValue)
                || normalizedPrefixValue is not IEnumerable items)
            {
                return false;
            }

            var index = 0;
            foreach (var item in items)
            {
                if (index == targetIndex)
                {
                    element = item;
                    return true;
                }

                index++;
            }

            return false;
        }

        private object GetIntegrationTagsLock()
        {
            var existing = Volatile.Read(ref _integrationTagsLock);
            if (existing is not null)
            {
                return existing;
            }

            var created = new object();
            return Interlocked.CompareExchange(ref _integrationTagsLock, created, null) ?? created;
        }

        private TagsList GetOrCreateFallbackTags()
        {
            var existing = Volatile.Read(ref _fallbackTags);
            if (existing is not null)
            {
                return existing;
            }

            var created = new TagsList();
            return Interlocked.CompareExchange(ref _fallbackTags, created, null) ?? created;
        }

        private struct TagFilter<TProcessor> : IItemProcessor<string>, IItemProcessor<int>
            where TProcessor : struct, IItemProcessor<string>, IItemProcessor<int>
        {
            private readonly ActivityBackingStore _store;
            private readonly IActivity6 _activity;
            private readonly bool _remapOtelKeys;
            internal TProcessor Processor;

            internal TagFilter(ActivityBackingStore store, TProcessor processor, IActivity6 activity, bool remapOtelKeys)
            {
                _store = store;
                Processor = processor;
                _activity = activity;
                _remapOtelKeys = remapOtelKeys;
            }

#pragma warning disable MA0102 // Make member readonly - TProcessor is a mutable struct; marking Process readonly would mutate a defensive copy and drop state
            public void Process(TagItem<string> item)
            {
                if (!_store.HasActivityTag(_activity, item.Key, _remapOtelKeys))
                {
                    Processor.Process(item);
                }
            }

            public void Process(TagItem<int> item)
            {
                if (!_store.HasActivityTag(_activity, item.Key, _remapOtelKeys))
                {
                    Processor.Process(item);
                }
            }
#pragma warning restore MA0102
        }

        private struct FallbackTagFilter<TProcessor> : IItemProcessor<string>, IItemProcessor<int>
            where TProcessor : struct, IItemProcessor<string>, IItemProcessor<int>
        {
            private readonly ActivityBackingStore _store;
            private readonly IActivity6? _activity;
            private readonly ITags? _integrationTags;
            private readonly bool _remapOtelKeys;
            internal TProcessor Processor;

            internal FallbackTagFilter(ActivityBackingStore store, TProcessor processor, IActivity6? activity, ITags? integrationTags, bool remapOtelKeys)
            {
                _store = store;
                Processor = processor;
                _activity = activity;
                _integrationTags = integrationTags;
                _remapOtelKeys = remapOtelKeys;
            }

#pragma warning disable MA0102 // Make member readonly - TProcessor is a mutable struct; marking Process readonly would mutate a defensive copy and drop state
            public void Process(TagItem<string> item)
            {
                if ((_activity is null || !_store.HasActivityTag(_activity, item.Key, _remapOtelKeys))
                    && _integrationTags?.GetTag(item.Key) is null)
                {
                    Processor.Process(item);
                }
            }

            public void Process(TagItem<int> item)
            {
                if ((_activity is null || !_store.HasActivityTag(_activity, item.Key, _remapOtelKeys))
                    && _integrationTags?.GetTag(item.Key) is null)
                {
                    Processor.Process(item);
                }
            }
#pragma warning restore MA0102
        }

        private struct MetricFilter<TProcessor> : IItemProcessor<double>
            where TProcessor : struct, IItemProcessor<double>
        {
            private readonly ITags _integrationTags;
            internal TProcessor Processor;

            internal MetricFilter(TProcessor processor, ITags integrationTags)
            {
                Processor = processor;
                _integrationTags = integrationTags;
            }

#pragma warning disable MA0102 // Make member readonly - TProcessor is a mutable struct; marking Process readonly would mutate a defensive copy and drop state
            public void Process(TagItem<double> item)
            {
                if (_integrationTags.GetMetric(item.Key) is null)
                {
                    Processor.Process(item);
                }
            }
#pragma warning restore MA0102
        }

        private struct ActivityMetricFilter<TProcessor> : IItemProcessor<double>
            where TProcessor : struct, IItemProcessor<double>
        {
            private readonly ActivityBackingStore _store;
            private readonly IActivity6 _activity;
            private readonly bool _remapOtelKeys;
            internal TProcessor Processor;

            internal ActivityMetricFilter(ActivityBackingStore store, TProcessor processor, IActivity6 activity, bool remapOtelKeys)
            {
                _store = store;
                Processor = processor;
                _activity = activity;
                _remapOtelKeys = remapOtelKeys;
            }

#pragma warning disable MA0102 // Make member readonly - TProcessor is a mutable struct; marking Process readonly would mutate a defensive copy and drop state
            public void Process(TagItem<double> item)
            {
                if (_store.GetAdoptedActivityMetric(_activity, item.Key, _remapOtelKeys) is null)
                {
                    Processor.Process(item);
                }
            }
#pragma warning restore MA0102
        }

        private struct CombinedMetricFilter<TProcessor> : IItemProcessor<double>
            where TProcessor : struct, IItemProcessor<double>
        {
            private readonly ActivityBackingStore _store;
            private readonly ITags _integrationTags;
            private readonly IActivity6 _activity;
            private readonly bool _remapOtelKeys;
            internal TProcessor Processor;

            internal CombinedMetricFilter(ActivityBackingStore store, TProcessor processor, ITags integrationTags, IActivity6 activity, bool remapOtelKeys)
            {
                _store = store;
                Processor = processor;
                _integrationTags = integrationTags;
                _activity = activity;
                _remapOtelKeys = remapOtelKeys;
            }

#pragma warning disable MA0102 // Make member readonly - TProcessor is a mutable struct; marking Process readonly would mutate a defensive copy and drop state
            public void Process(TagItem<double> item)
            {
                if (_integrationTags.GetMetric(item.Key) is null
                    && _store.GetAdoptedActivityMetric(_activity, item.Key, _remapOtelKeys) is null)
                {
                    Processor.Process(item);
                }
            }
#pragma warning restore MA0102
        }

        private struct AdoptedTagEnumerationState<TProcessor>
            where TProcessor : struct, IItemProcessor<string>, IItemProcessor<int>
        {
            internal readonly ActivityBackingStore Store;
            internal readonly IActivity6 Activity;
            internal readonly bool RemapOtelKeys;
            internal TProcessor Processor;

            internal AdoptedTagEnumerationState(ActivityBackingStore store, IActivity6 activity, TProcessor processor, bool remapOtelKeys)
            {
                Store = store;
                Activity = activity;
                Processor = processor;
                RemapOtelKeys = remapOtelKeys;
            }
        }

        private struct AdoptedMetricEnumerationState<TProcessor>
            where TProcessor : struct, IItemProcessor<double>
        {
            internal readonly ActivityBackingStore Store;
            internal readonly IActivity6 Activity;
            internal readonly bool RemapOtelKeys;
            internal TProcessor Processor;

            internal AdoptedMetricEnumerationState(ActivityBackingStore store, IActivity6 activity, TProcessor processor, bool remapOtelKeys)
            {
                Store = store;
                Activity = activity;
                Processor = processor;
                RemapOtelKeys = remapOtelKeys;
            }
        }

        private readonly struct StringBuilderTagProcessor : IItemProcessor<string>, IItemProcessor<int>
        {
            private readonly StringBuilder _builder;

            public StringBuilderTagProcessor(StringBuilder builder)
            {
                _builder = builder;
            }

            public void Process(TagItem<string> item)
            {
                _builder.Append(item.Key).Append(" (tag):").Append(item.Value).Append(',');
            }

            public void Process(TagItem<int> item)
            {
                _builder.Append(item.Key).Append(" (tag):").Append(IntStringCache.ToInvariantString(item.Value)).Append(',');
            }
        }

        private readonly struct StringBuilderMetricProcessor : IItemProcessor<double>
        {
            private readonly StringBuilder _builder;

            public StringBuilderMetricProcessor(StringBuilder builder)
            {
                _builder = builder;
            }

            public void Process(TagItem<double> item)
            {
                _builder.Append(item.Key).Append(" (metric):").Append(item.Value).Append(',');
            }
        }

        private static class OwnedTagObjectEnumerator<TProcessor>
            where TProcessor : struct, IItemProcessor<string>, IItemProcessor<int>
        {
            private static readonly AllocationFreeEnumerator<IEnumerable<KeyValuePair<string, object?>>, KeyValuePair<string, object?>, TProcessor>.ForEachDelegate ProcessItemDelegate = ProcessItem;
            private static AllocationFreeEnumerator<IEnumerable<KeyValuePair<string, object?>>, KeyValuePair<string, object?>, TProcessor>.AllocationFreeForEachDelegate? _enumerator;
            private static Type? _expectedType;

            public static void Enumerate(IEnumerable<KeyValuePair<string, object?>> tagObjects, ref TProcessor processor)
            {
                if (IsDotNet10)
                {
                    foreach (var tag in tagObjects)
                    {
                        ProcessItem(ref processor, tag);
                    }

                    return;
                }

                var runtimeType = tagObjects.GetType();
                var expected = Volatile.Read(ref _expectedType);
                if (expected == runtimeType || expected is null)
                {
                    var forEach = Volatile.Read(ref _enumerator) ?? BuildDelegate(runtimeType);
                    forEach(tagObjects, ref processor, ProcessItemDelegate);
                    return;
                }

                foreach (var tag in tagObjects)
                {
                    ProcessItem(ref processor, tag);
                }

                static AllocationFreeEnumerator<IEnumerable<KeyValuePair<string, object?>>, KeyValuePair<string, object?>, TProcessor>.AllocationFreeForEachDelegate BuildDelegate(Type runtimeType)
                {
                    var forEach = AllocationFreeEnumerator<IEnumerable<KeyValuePair<string, object?>>, KeyValuePair<string, object?>, TProcessor>.BuildAllocationFreeForEachDelegate(runtimeType);
                    Volatile.Write(ref _expectedType, runtimeType);
                    return Interlocked.CompareExchange(ref _enumerator, forEach, null) ?? forEach;
                }
            }

            private static bool ProcessItem(ref TProcessor processor, KeyValuePair<string, object?> tag)
            {
                if (tag.Value is int intValue)
                {
                    processor.Process(new TagItem<int>(tag.Key, intValue, default));
                }
                else if (ConvertTagValue(tag.Value) is { } value)
                {
                    processor.Process(new TagItem<string>(tag.Key, value, default));
                }

                return true;
            }
        }

        private static class AdoptedTagObjectEnumerator<TProcessor>
            where TProcessor : struct, IItemProcessor<string>, IItemProcessor<int>
        {
            private static readonly AllocationFreeEnumerator<IEnumerable<KeyValuePair<string, object?>>, KeyValuePair<string, object?>, AdoptedTagEnumerationState<TProcessor>>.ForEachDelegate ProcessItemDelegate = ProcessItem;
            private static AllocationFreeEnumerator<IEnumerable<KeyValuePair<string, object?>>, KeyValuePair<string, object?>, AdoptedTagEnumerationState<TProcessor>>.AllocationFreeForEachDelegate? _enumerator;
            private static Type? _expectedType;

            public static void Enumerate(IEnumerable<KeyValuePair<string, object?>> tagObjects, ref AdoptedTagEnumerationState<TProcessor> state)
            {
                if (IsDotNet10)
                {
                    foreach (var tag in tagObjects)
                    {
                        ProcessItem(ref state, tag);
                    }

                    return;
                }

                var runtimeType = tagObjects.GetType();
                var expected = Volatile.Read(ref _expectedType);
                if (expected == runtimeType || expected is null)
                {
                    var forEach = Volatile.Read(ref _enumerator) ?? BuildDelegate(runtimeType);
                    forEach(tagObjects, ref state, ProcessItemDelegate);
                    return;
                }

                foreach (var tag in tagObjects)
                {
                    ProcessItem(ref state, tag);
                }

                static AllocationFreeEnumerator<IEnumerable<KeyValuePair<string, object?>>, KeyValuePair<string, object?>, AdoptedTagEnumerationState<TProcessor>>.AllocationFreeForEachDelegate BuildDelegate(Type runtimeType)
                {
                    var forEach = AllocationFreeEnumerator<IEnumerable<KeyValuePair<string, object?>>, KeyValuePair<string, object?>, AdoptedTagEnumerationState<TProcessor>>.BuildAllocationFreeForEachDelegate(runtimeType);
                    Volatile.Write(ref _expectedType, runtimeType);
                    return Interlocked.CompareExchange(ref _enumerator, forEach, null) ?? forEach;
                }
            }

            private static bool ProcessItem(ref AdoptedTagEnumerationState<TProcessor> state, KeyValuePair<string, object?> tag)
            {
                if (!state.Store.TryNormalizeAdoptedTag(state.Activity, tag.Key, tag.Value, state.RemapOtelKeys, out var key, out var value))
                {
                    return true;
                }

                switch (value)
                {
                    case string text:
                        state.Processor.Process(new TagItem<string>(key, text, default));
                        break;
                    case bool boolean:
                        state.Processor.Process(new TagItem<string>(key, boolean ? "true" : "false", default));
                        break;
                    case IEnumerable items:
                        if (OtlpHelpers.TryGetNonEnumeratedCount(items, out var knownCount) && knownCount == 0)
                        {
                            if (!TraceContext.IsTraceContextTag(key)
                                && !(state.RemapOtelKeys && OtlpHelpers.IsReservedSpanAttribute(key)))
                            {
                                state.Processor.Process(new TagItem<string>(key, "[]", default));
                            }

                            break;
                        }

                        if (IsNumericTypedEnumerable(items))
                        {
                            // Non-empty numeric collections emit only metrics; avoid boxing elements here.
                            break;
                        }

                        var index = 0;
                        foreach (var item in items)
                        {
                            var currentIndex = index++;
                            if (item is null || TryConvertMetricValue(item, out _))
                            {
                                continue;
                            }

                            var elementKey = key + "." + IntStringCache.ToInvariantString(currentIndex);
                            if (state.Activity.GetTagItem(elementKey) is not null)
                            {
                                continue;
                            }

                            if (ConvertUnrolledTagValue(item) is { } elementValue)
                            {
                                state.Processor.Process(new TagItem<string>(elementKey, elementValue, default));
                            }
                        }

                        break;
                    default:
                        if (!TryConvertMetricValue(value, out _) && ConvertTagValue(value) is { } converted)
                        {
                            state.Processor.Process(new TagItem<string>(key, converted, default));
                        }

                        break;
                }

                return true;
            }
        }

        private static class TagObjectMetricEnumerator<TProcessor>
            where TProcessor : struct, IItemProcessor<double>
        {
            private static readonly AllocationFreeEnumerator<IEnumerable<KeyValuePair<string, object?>>, KeyValuePair<string, object?>, AdoptedMetricEnumerationState<TProcessor>>.ForEachDelegate ProcessItemDelegate = ProcessItem;
            private static AllocationFreeEnumerator<IEnumerable<KeyValuePair<string, object?>>, KeyValuePair<string, object?>, AdoptedMetricEnumerationState<TProcessor>>.AllocationFreeForEachDelegate? _enumerator;
            private static Type? _expectedType;

            public static void Enumerate(IEnumerable<KeyValuePair<string, object?>> tagObjects, ref AdoptedMetricEnumerationState<TProcessor> state)
            {
                if (IsDotNet10)
                {
                    foreach (var tag in tagObjects)
                    {
                        ProcessItem(ref state, tag);
                    }

                    return;
                }

                var runtimeType = tagObjects.GetType();
                var expected = Volatile.Read(ref _expectedType);
                if (expected == runtimeType || expected is null)
                {
                    var forEach = Volatile.Read(ref _enumerator) ?? BuildDelegate(runtimeType);
                    forEach(tagObjects, ref state, ProcessItemDelegate);
                    return;
                }

                foreach (var tag in tagObjects)
                {
                    ProcessItem(ref state, tag);
                }

                static AllocationFreeEnumerator<IEnumerable<KeyValuePair<string, object?>>, KeyValuePair<string, object?>, AdoptedMetricEnumerationState<TProcessor>>.AllocationFreeForEachDelegate BuildDelegate(Type runtimeType)
                {
                    var forEach = AllocationFreeEnumerator<IEnumerable<KeyValuePair<string, object?>>, KeyValuePair<string, object?>, AdoptedMetricEnumerationState<TProcessor>>.BuildAllocationFreeForEachDelegate(runtimeType);
                    Volatile.Write(ref _expectedType, runtimeType);
                    return Interlocked.CompareExchange(ref _enumerator, forEach, null) ?? forEach;
                }
            }

            private static bool ProcessItem(ref AdoptedMetricEnumerationState<TProcessor> state, KeyValuePair<string, object?> tag)
            {
                if (!state.Store.TryNormalizeAdoptedTag(state.Activity, tag.Key, tag.Value, state.RemapOtelKeys, out var key, out var value))
                {
                    return true;
                }

                if (value is string or bool)
                {
                    return true;
                }

                if (TryConvertMetricValue(value, out var metric))
                {
                    state.Processor.Process(new TagItem<double>(key, metric, default));
                }
                else if (value is IEnumerable items)
                {
                    if (IsNonNumericTypedEnumerable(items)
                        || (OtlpHelpers.TryGetNonEnumeratedCount(items, out var knownCount) && knownCount == 0))
                    {
                        return true;
                    }

                    var index = 0;
                    foreach (var item in items)
                    {
                        var currentIndex = index++;
                        if (item is not null && TryConvertMetricValue(item, out var elementMetric))
                        {
                            var elementKey = key + "." + IntStringCache.ToInvariantString(currentIndex);
                            if (state.Activity.GetTagItem(elementKey) is null)
                            {
                                state.Processor.Process(new TagItem<double>(elementKey, elementMetric, default));
                            }
                        }
                    }
                }

                return true;
            }
        }

        private sealed class MaterializedEnumerableCache
        {
            private readonly List<KeyValuePair<IEnumerable, MaterializedEnumerableEntry>> _entries = new();

            public object?[] GetOrMaterialize(IEnumerable enumerable)
            {
                MaterializedEnumerableEntry? entry = null;
                lock (_entries)
                {
                    for (var i = 0; i < _entries.Count; i++)
                    {
                        if (ReferenceEquals(_entries[i].Key, enumerable))
                        {
                            entry = _entries[i].Value;
                            break;
                        }
                    }

                    if (entry is null)
                    {
                        entry = new MaterializedEnumerableEntry(enumerable);
                        _entries.Add(new KeyValuePair<IEnumerable, MaterializedEnumerableEntry>(enumerable, entry));
                    }
                }

                // Evaluate per-enumerable entries outside the cache lock so concurrent reads of
                // unrelated lazy tags on the same Activity never block each other.
                return entry.GetValue();
            }
        }

        private sealed class MaterializedEnumerableEntry
        {
            private readonly object _evalLock = new();
            private IEnumerable? _source;
            private object?[]? _materialized;

            public MaterializedEnumerableEntry(IEnumerable source)
            {
                _source = source;
            }

            public static object?[] MaterializeEnumerable(IEnumerable enumerable)
            {
                List<object?>? items = null;
                foreach (var item in enumerable)
                {
                    items ??= new List<object?>();
                    items.Add(item);
                }

                return items is null ? Array.Empty<object?>() : items.ToArray();
            }

            public object?[] GetValue()
            {
                var materialized = Volatile.Read(ref _materialized);
                if (materialized is not null)
                {
                    return materialized;
                }

                lock (_evalLock)
                {
                    materialized = _materialized;
                    if (materialized is not null)
                    {
                        return materialized;
                    }

                    var source = _source;
                    materialized = source is null ? Array.Empty<object?>() : MaterializeEnumerable(source);
                    Volatile.Write(ref _materialized, materialized);
                    _source = null;
                    return materialized;
                }
            }
        }
    }
}
