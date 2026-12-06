// <copyright file="ActivityBackingStore.cs" company="Datadog">
// Unless explicitly stated otherwise all files in this repository are licensed under the Apache 2 License.
// This product includes software developed at Datadog (https://www.datadoghq.com/). Copyright 2017 Datadog, Inc.
// </copyright>

#nullable enable

using System;
using System.Collections.Generic;
using System.Globalization;
using System.Text;
using System.Threading;
using Datadog.Trace.Activity.DuckTypes;
using Datadog.Trace.Activity.Helpers;
using Datadog.Trace.Logging;
using Datadog.Trace.Tagging;
using Datadog.Trace.Util;

namespace Datadog.Trace.Activity
{
    internal sealed class ActivityBackingStore : OpenTelemetryTags
    {
        internal const string FeatureName = "activity_backed_spans";
        internal const string SourceName = "Datadog.Trace.ActivityBackedSpans";

        private static readonly IDatadogLogger Log = DatadogLogging.GetLoggerFor<ActivityBackingStore>();

        private static readonly bool IsDotNet10
#if NET10_0_OR_GREATER
            = true;
#else
            = FrameworkDescription.Instance.RuntimeVersion.Major >= 10;
#endif

        private readonly IActivity6 _activity;
        private ITags? _integrationTags;
        private object? _integrationTagsLock;
        private int _durationWasClamped;
        private ActivityEventCollection? _events;

        internal ActivityBackingStore(IActivity6 activity)
        {
            _activity = activity;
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

        internal object ActivityObject => _activity.Instance!;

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
                if (!ActivityBackedFactory.HasEvents(_activity))
                {
                    return null;
                }

                return Volatile.Read(ref _events) ?? CreateEventsCollection();

                ActivityEventCollection CreateEventsCollection()
                {
                    var created = new ActivityEventCollection(_activity);
                    return Interlocked.CompareExchange(ref _events, created, null) ?? created;
                }
            }
        }

        internal string ResourceName
        {
            get => _activity.DisplayName;
            set => _activity.DisplayName = value ?? _activity.OperationName ?? string.Empty;
        }

        internal DateTime StartTimeUtc
        {
            get => _activity.StartTimeUtc;
            set => _activity.SetStartTime(value.Kind == DateTimeKind.Utc ? value : value.ToUniversalTime());
        }

        internal TimeSpan Duration
        {
            get
            {
                var duration = _activity.Duration;
                return Volatile.Read(ref _durationWasClamped) != 0 && duration == TimeSpan.FromTicks(1)
                    ? TimeSpan.Zero
                    : duration;
            }

            set
            {
                if (value <= TimeSpan.Zero)
                {
                    Volatile.Write(ref _durationWasClamped, 1);
                    _activity.SetEndTime(_activity.StartTimeUtc);
                }
                else
                {
                    Volatile.Write(ref _durationWasClamped, 0);
                    _activity.SetEndTime(_activity.StartTimeUtc + value);
                }
            }
        }

        public override string? GetTag(string key)
        {
            if (key is null)
            {
                return null;
            }

            return ConvertTagValue(_activity.GetTagItem(key)) ?? IntegrationTags?.GetTag(key);
        }

        public override void SetTag(string key, string? value)
        {
            if (key is null)
            {
                return;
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
                        var isAdditional = integrationTags is TagsList tagsList && tagsList.GetAdditionalTag(key) is not null;
                        _activity.SetTag(key, isAdditional ? value : null);
                        return;
                    }
                }
            }

            _activity.SetTag(key, value);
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
            if (IntegrationTags is { } integrationTags)
            {
                if (_activity.HasTagObjects())
                {
                    var filter = new TagFilter<TProcessor>(processor, _activity);
                    integrationTags.EnumerateTags(ref filter, openTelemetrySemanticsEnabled);
                    processor = filter.Processor;
                }
                else
                {
                    integrationTags.EnumerateTags(ref processor, openTelemetrySemanticsEnabled);
                    return;
                }
            }
            else if (!_activity.HasTagObjects())
            {
                return;
            }

            TagObjectEnumerator<TProcessor>.Enumerate(_activity.TagObjects, ref processor);
        }

        public override double? GetMetric(string key)
            => IntegrationTags?.GetMetric(key) ?? base.GetMetric(key);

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
            if (IntegrationTags is { } integrationTags)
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

        internal void AddEvent(SpanEvent spanEvent)
        {
            if (spanEvent is null)
            {
                return;
            }

            ActivityBackedFactory.AddEvent(ActivityObject, spanEvent);
        }

        internal void Finish(TimeSpan duration, object? restoreCandidate = null)
        {
            if (duration < TimeSpan.Zero)
            {
                duration = TimeSpan.Zero;
            }

            var currentBeforeStop = ActivityBackedFactory.GetCurrentActivity();
            var wasCurrent = ReferenceEquals(currentBeforeStop, ActivityObject);
            var restoreActivity = ActivityBackedFactory.FindRunningActivityOrNull(
                wasCurrent ? restoreCandidate : currentBeforeStop);

            try
            {
                // Activity.SetEndTime clamps zero/negative durations to 1 tick so Activity.Stop()
                // does not overwrite an explicit zero duration with wall-clock elapsed time.
                Volatile.Write(ref _durationWasClamped, duration == TimeSpan.Zero ? 1 : 0);
                _activity.SetEndTime(_activity.StartTimeUtc + duration);
                _activity.Stop();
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
            EnumerateTags(ref processor, openTelemetrySemanticsEnabled: false);
        }

        protected override void WriteAdditionalMetrics(StringBuilder builder)
        {
            if (IntegrationTags is { } integrationTags)
            {
                var processor = new StringBuilderMetricProcessor(builder);
                integrationTags.EnumerateMetrics(ref processor);
            }
        }

        private static bool HasActivityTagValue(object? value)
            => value is int || ConvertTagValue(value) is not null;

        private static string? ConvertTagValue(object? value) => value switch
        {
            null => null,
            string text => text,
            bool boolean => boolean ? "true" : "false",
            int intValue => IntStringCache.ToInvariantString(intValue),
            IFormattable formattable => formattable.ToString(null, CultureInfo.InvariantCulture),
            _ => value.ToString(),
        };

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

        private struct TagFilter<TProcessor> : IItemProcessor<string>, IItemProcessor<int>
            where TProcessor : struct, IItemProcessor<string>, IItemProcessor<int>
        {
            private readonly IActivity6 _activity;
            internal TProcessor Processor;

            internal TagFilter(TProcessor processor, IActivity6 activity)
            {
                Processor = processor;
                _activity = activity;
            }

#pragma warning disable MA0102 // Make member readonly - TProcessor is a mutable struct; marking Process readonly would mutate a defensive copy and drop state
            public void Process(TagItem<string> item)
            {
                if (!HasActivityTagValue(_activity.GetTagItem(item.Key)))
                {
                    Processor.Process(item);
                }
            }

            public void Process(TagItem<int> item)
            {
                if (!HasActivityTagValue(_activity.GetTagItem(item.Key)))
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

        private static class TagObjectEnumerator<TProcessor>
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
    }
}
