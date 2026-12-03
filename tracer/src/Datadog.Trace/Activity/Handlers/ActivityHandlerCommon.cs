// <copyright file="ActivityHandlerCommon.cs" company="Datadog">
// Unless explicitly stated otherwise all files in this repository are licensed under the Apache 2 License.
// This product includes software developed at Datadog (https://www.datadoghq.com/). Copyright 2017 Datadog, Inc.
// </copyright>

#nullable enable

using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Diagnostics.CodeAnalysis;
using System.Threading;
using Datadog.Trace.Activity.DuckTypes;
using Datadog.Trace.Configuration;
using Datadog.Trace.DuckTyping;
using Datadog.Trace.Logging;
using Datadog.Trace.SourceGenerators;
using Datadog.Trace.Tagging;
using Datadog.Trace.Telemetry;
using Datadog.Trace.Telemetry.Metrics;
using Datadog.Trace.Util;
using Datadog.Trace.Vendors.Serilog.Events;

namespace Datadog.Trace.Activity.Handlers
{
    internal sealed class ActivityHandlerCommon
    {
        private const string ClosedReasonTag = "closed_reason";

        // Bounds the search for an explicit in-process parent in the active scope chain
        private const int MaxParentSearchDepth = 32;

        private static readonly IDatadogLogger Log = DatadogLogging.GetLoggerFor(typeof(ActivityHandlerCommon));
        internal static readonly ConcurrentDictionary<ActivityKey, ActivityMapping> ActivityMappingById = new();

        // Periodic sweep that handles two reliability cases that the hot-path Stop callback
        // cannot: 1. Activities the customer abandoned without calling Stop (their WeakReference
        // target is GC'd); 2. Activities whose Stop fired but our listener callback missed.
        private static readonly TimeSpan ReconciliationInterval = TimeSpan.FromSeconds(10);

        // Activity.Stop() sets Duration before our listener callback runs. The sweep can race
        // that callback, so we only treat a stopped activity as "missed" once it's been stopped
        // long enough that an in-flight listener would have completed.
        private static readonly TimeSpan MissedStopGracePeriod = TimeSpan.FromMinutes(1);

        // Activity.StartTimeUtc comes from DateTime.UtcNow while Span.StartTime comes from
        // TraceClock (a Stopwatch-based clock calibrated against DateTime.UtcNow periodically).
        // The two sources can drift apart, so when comparing parent/child ordering across them
        // we allow a small tolerance to avoid spurious "parent appears newer than child" results.
        private static readonly TimeSpan ParentReorderingClockSkewTolerance = TimeSpan.FromMilliseconds(50);

        private static int _sweepInProgress;
        private static Timer? _reconciliationTimer;

        // Used to read the static Activity.DefaultIdFormat for telemetry. Re-read whenever we start
        // listening to a new source rather than per-Activity, to keep the hot path cheap. Sources are
        // mostly created during startup, which is also when customers typically change the default.
        private static IActivityFormat? _activityFormat;
        private static MetricTags.ActivityDefaultIdType _defaultIdType = MetricTags.ActivityDefaultIdType.W3C;

        /// <summary>
        /// Handles when a new Activity is started to map it to a new <see cref="Span"/>/<see cref="Scope"/>.
        /// </summary>
        /// <param name="tracer">The tracer used to create the <see cref="Span"/>.</param>
        /// <param name="metrics">The collector the activity_created metric is recorded to.</param>
        /// <param name="integrationId">The integration that generated the Activity.</param>
        /// <param name="sourceName">The name of the Activity source</param>
        /// <param name="activity">The Activity object</param>
        /// <param name="tags">
        /// The tags that will be associated with the <see cref="Span"/>.
        /// <see cref="OpenTelemetryTags"/> is used for mapping the operation name.
        /// </param>
        /// <typeparam name="T">The <see cref="IActivity5"/>.</typeparam>
        public static void ActivityStarted<T>(Tracer tracer, IMetricsTelemetryCollector metrics, IntegrationId integrationId, string sourceName, T activity, OpenTelemetryTags? tags)
            where T : IActivity5
        {
            tracer.TracerManager.Telemetry.IntegrationRunning(integrationId);

            if (TryIgnoreByOperationName(tracer, metrics, activity))
            {
                return;
            }

            try
            {
                if (ActivityScopeStore.TryGet(activity, out _))
                {
                    // We've already created a span for this Activity
                    return;
                }

                var activeScope = tracer.ActiveScope as Scope;
                SpanContext? parent;
                if (IsHierarchical(activity))
                {
                    parent = GetHierarchicalParent(activity);
                }
                else
                {
                    parent = GetW3CParent(tracer, activeScope, activity);
                }

                if (CreateScope(tracer, activeScope, metrics, integrationId, sourceName, activity, tags, parent) is { } scope)
                {
                    ActivityScopeStore.Attach(activity, scope);
                }
            }
            catch (Exception ex)
            {
                Log.Error(ex, "Error processing the OnActivityStarted callback");
            }
        }

        /// <summary>
        /// Handles when a new legacy Activity (DiagnosticSource [4.0.4, 5.0)) is started to map it to a new <see cref="Span"/>/<see cref="Scope"/>.
        /// </summary>
        /// <param name="tracer">The tracer used to create the <see cref="Span"/>.</param>
        /// <param name="metrics">The collector the activity_created metric is recorded to.</param>
        /// <param name="integrationId">The integration that generated the Activity.</param>
        /// <param name="sourceName">The name of the Activity source</param>
        /// <param name="activity">The Activity object</param>
        /// <param name="tags">
        /// The tags that will be associated with the <see cref="Span"/>.
        /// <see cref="OpenTelemetryTags"/> is used for mapping the operation name.
        /// </param>
        /// <typeparam name="T">The <see cref="IActivity"/>.</typeparam>
        public static void LegacyActivityStarted<T>(Tracer tracer, IMetricsTelemetryCollector metrics, IntegrationId integrationId, string sourceName, T activity, OpenTelemetryTags? tags)
            where T : IActivity
        {
            tracer.TracerManager.Telemetry.IntegrationRunning(integrationId);

            if (TryIgnoreByOperationName(tracer, metrics, activity))
            {
                return;
            }

            try
            {
                if (activity.Instance is not { } instance)
                {
                    return;
                }

                if (ActivityScopeStore.TryGetLegacy(instance, out _))
                {
                    // We've already created a span for this Activity
                    return;
                }

                var activeScope = tracer.ActiveScope as Scope;
                SpanContext? parent;
                if (IsHierarchical(activity))
                {
                    parent = GetLegacyHierarchicalParent(activity);
                }
                else
                {
                    parent = GetW3CParent(tracer, activeScope, activity);
                }

                if (CreateScope(tracer, activeScope, metrics, integrationId, sourceName, activity, tags, parent) is { } scope)
                {
                    ActivityScopeStore.AttachLegacy(instance, scope);
                }
            }
            catch (Exception ex)
            {
                Log.Error(ex, "Error processing the OnActivityStarted callback");
            }
        }

        // Ignored activities only need reparenting, so we skip the span-creation work. IgnoreActivity uses the same
        // reparenting rule as CreateScope, without the remote-parent check, so it gives the same result as running both.
        private static bool TryIgnoreByOperationName<T>(Tracer tracer, IMetricsTelemetryCollector metrics, T activity)
            where T : IActivity
        {
            if (!IgnoreActivityHandler.ShouldIgnoreByOperationName(activity.OperationName))
            {
                return false;
            }

            RecordActivityCreated(metrics, activity, MetricTags.ActivityHandling.IgnoredOperationName);
            IgnoreActivityHandler.IgnoreActivity(activity, tracer.ActiveScope?.Span as Span);
            return true;
        }

        // Activities without a W3C trace ID use hierarchical IDs
        private static bool IsHierarchical<T>(T activity)
            where T : IActivity
            => StringUtil.IsNullOrEmpty(activity.TraceId);

        // Gets the explicit parent context of a W3C Activity, or null if it doesn't have one
        private static SpanContext? GetW3CParent<T>(Tracer tracer, Scope? activeScope, T activity)
            where T : IActivity
        {
            // This will be true for activities using W3C IDs which were given an explicit parent context,
            // either from a remote caller, or explicitly in-process (e.g. StartActivity(..., Activity.Current.Context)).
            // We explicitly don't check the case where we _do_ have a Parent object (i.e. in-process activity)
            // as in that scenario we may need to remap the parent instead (see CreateScope).
            if (activity is not { RawParentSpanId: { } parentSpanId, TraceId: { } activityTraceId })
            {
                return null;
            }

            // Parse the explicit parent's IDs so we can look for it in the active scope chain
            _ = HexString.TryParseTraceId(activityTraceId, out var parentTraceId);
            _ = HexString.TryParseUInt64(parentSpanId, out var parentSpanIdValue);

            // If the explicit parent is in the active trace segment, use the local span so that we stay in
            // the same TraceContext. Otherwise, the span starts a new trace chunk.
            return FindInActiveScopeChain(activeScope, parentTraceId, parentSpanIdValue)
                ?? CreateDetachedParent(tracer, activeScope, parentTraceId, parentSpanIdValue, activityTraceId, parentSpanId);

            // Creates a parent context without a TraceContext, so the span starts a new trace chunk, just as it would for an
            // extracted parent. If the parent is in the same trace as the active span (e.g. an Activity in another async flow),
            // the context carries that trace's state, so the new chunk makes the same sampling decision, and propagates the
            // same tags and tracestate. We could add to the existing TraceContext here, but it's not clear what is the more
            // correct approach, so we can always revisit that later if needs be.
            static SpanContext CreateDetachedParent(Tracer tracer, Scope? activeScope, TraceId traceId, ulong spanId, string rawTraceId, string rawSpanId)
            {
                if (activeScope?.Span is { Context.TraceContext: { } activeContext } activeSpan
                 && activeSpan.TraceId128 == traceId)
                {
                    // Make the sampling decision before copying the tags, as it adds the sampling tags (e.g. _dd.p.dm, _dd.p.ksr)
                    var samplingPriority = activeContext.GetOrMakeSamplingDecision();

                    // The new TraceContext takes ownership of the tags collection, so it must be a copy
                    var propagatedTags = new TraceTagCollection(activeContext.Tags);

                    return new SpanContext(traceId, spanId, samplingPriority, tracer.DefaultServiceName, activeContext.Origin, rawTraceId, rawSpanId)
                    {
                        PropagatedTags = propagatedTags,
                        AdditionalW3CTraceState = activeContext.AdditionalW3CTraceState,
                        OtelTraceState = activeContext.OtelTraceState,
                    };
                }

                return new SpanContext(traceId, spanId, samplingPriority: null, tracer.DefaultServiceName, origin: null, rawTraceId, rawSpanId);
            }
        }

        // Gets the context of the in-process Parent of a hierarchical Activity, or null if it doesn't have one.
        // If the parent was given as a string ID (SetParentId(...)) we never resolve it, and deliberately return
        // null so that the span is parented to the active span. That's correct when the parent ID was
        // Activity.Current.Id, and is the same fallback used for any other unmatched hierarchical parent ID,
        // such as a remote Request-Id.
        private static SpanContext? GetHierarchicalParent<T>(T activity)
            where T : IActivity5
        {
            // Hierarchical IDs are rare, so we duck type the parent on demand rather than on every Activity
            if (!HasUnexpectedParentSpanId(activity)
             && activity.Parent is { } parentActivity
             && parentActivity.TryDuckCast<IActivity5>(out var parent)
             && ActivityScopeStore.TryGet(parent, out var parentScope))
            {
                return parentScope.Span.Context;
            }

            return null;
        }

        // See GetHierarchicalParent
        private static SpanContext? GetLegacyHierarchicalParent<T>(T activity)
            where T : IActivity
        {
            if (!HasUnexpectedParentSpanId(activity)
             && activity.Parent is { } parentActivity
             && ActivityScopeStore.TryGetLegacy(parentActivity, out var parentScope))
            {
                return parentScope.Span.Context;
            }

            return null;
        }

        private static bool HasUnexpectedParentSpanId<T>(T activity)
            where T : IActivity
        {
            if (activity is { RawParentSpanId: { } parentSpanId })
            {
                // This is a weird scenario - we're in a hierarchical ID, we don't have a trace ID, but we _do_ have a _parentSpanID?!
                // should never hit this path unless we've gone wrong somewhere
                Log.Error("Activity with ID {ActivityId} had parent span ID {ParentSpanId} but TraceID was missing", activity.Id, parentSpanId);
                return true;
            }

            return false;
        }

        // Creates and activates the span for a newly started Activity, or returns null if the Activity should be ignored
        private static Scope? CreateScope<T>(Tracer tracer, Scope? activeScope, IMetricsTelemetryCollector metrics, IntegrationId integrationId, string sourceName, T activity, OpenTelemetryTags? tags, SpanContext? parent)
            where T : IActivity
        {
            TraceId traceId = default;
            ulong spanId = 0;
            string? rawTraceId = null;
            string? rawSpanId = null;

            var activityTraceId = activity.TraceId;
            var activitySpanId = activity.SpanId;

            // If we don't have a remote context, then we may need to remap the current activity to
            // reparent it with a datadog span
            if (parent is null
             && activitySpanId is not null
             && activityTraceId is not null
             && activeScope?.Span is { } activeSpan
             && TryReparentToSpan(activity, activeSpan))
            {
                activityTraceId = activity.TraceId;

                // Avoid recalculation of the traceId.
                traceId = activeSpan.TraceId128;
            }

            // if there's an existing Activity we try to use its TraceId and SpanId,
            // but if Activity.IdFormat is not ActivityIdFormat.W3C, they may be null or unparsable
            if (activityTraceId != null && activitySpanId != null)
            {
                if (traceId == TraceId.Zero)
                {
                    _ = HexString.TryParseTraceId(activityTraceId, out traceId);
                }

                _ = HexString.TryParseUInt64(activitySpanId, out spanId);

                rawTraceId = activityTraceId;
                rawSpanId = activitySpanId;
            }

            if (Log.IsEnabled(LogEventLevel.Debug))
            {
                Log.Debug(
                    "DefaultActivityHandler.ActivityStarted: [Source={SourceName}, Id={Id}, RootId={RootId}, OperationName={OperationName}, StartTimeUtc={StartTimeUtc}, Duration={Duration}]",
                    new object[]
                    {
                        sourceName,
                        activity.Id,
                        activity.RootId,
                        activity.OperationName!,
                        activity.StartTimeUtc,
                        activity.Duration
                    });
            }

            if ((activityTraceId is null || activitySpanId is null) && activity.Id is null)
            {
                // identified by Error Tracking
                // unsure how exactly this occurs after reading through the Activity source code
                // Activity.Id, Activity.SpanId and/or Activity.TraceId were null
                // if this is the case, just ignore the Activity
                return null;
            }

            RecordActivityCreated(metrics, activity, MetricTags.ActivityHandling.Span);

            var span = tracer.StartSpan(
                activity.OperationName,
                tags: tags ?? new OpenTelemetryTags(),
                parent: parent,
                startTime: (DateTimeOffset)activity.StartTimeUtc,
                traceId: traceId,
                spanId: spanId,
                rawTraceId: rawTraceId,
                rawSpanId: rawSpanId);

            tracer.TracerManager.Telemetry.IntegrationGeneratedSpan(integrationId);
            return tracer.ActivateSpan(span, finishOnClose: false);
        }

        /// <summary>
        /// Finds the span with the given IDs in the active scope chain, stopping once the chain leaves the trace.
        /// This handles in-process activities created with an explicit parent context, e.g.
        /// <c>StartActivity(name, kind, Activity.Current.Context)</c>, which have no <c>Parent</c> object.
        /// </summary>
        private static SpanContext? FindInActiveScopeChain(Scope? activeScope, TraceId traceId, ulong spanId)
        {
            if (traceId == TraceId.Zero || spanId == 0)
            {
                return null;
            }

            var scope = activeScope;
            for (var depth = 0; scope is not null && depth < MaxParentSearchDepth; depth++, scope = scope.Parent)
            {
                var span = scope.Span;
                if (span.TraceId128 != traceId)
                {
                    // We've left the current trace segment
                    return null;
                }

                if (span.SpanId == spanId)
                {
                    return span.Context;
                }
            }

            return null;
        }

        // ActivityListener path (DiagnosticSource 5.0+)
        public static void ActivityStopped<T>(string sourceName, T activity, in ActivityStatus status)
            where T : IActivity5
        {
            try
            {
                if (!IsIgnoredStop(activity))
                {
                    if (ActivityScopeStore.TryTake(activity, out var scope))
                    {
                        LogStopped(sourceName, activity, foundScope: true);
                        CloseActivityScope(activity, scope, in status);
                    }
                    else
                    {
                        LogStopped(sourceName, activity, foundScope: false);
                    }
                }
            }
            catch (Exception ex)
            {
                Log.Error(ex, "Error processing the DefaultActivityHandler.ActivityStopped callback");
            }
        }

        // DiagnosticListener path (DiagnosticSource [4.0.4, 5.0))
        public static void LegacyActivityStopped<T>(string sourceName, T activity)
            where T : IActivity
        {
            try
            {
                if (!IsIgnoredStop(activity) && activity.Instance is { } instance)
                {
                    if (ActivityScopeStore.TryTakeLegacy(instance, out var scope))
                    {
                        LogStopped(sourceName, activity, foundScope: true);
                        CloseLegacyActivityScope(activity, scope);
                    }
                    else
                    {
                        LogStopped(sourceName, activity, foundScope: false);
                    }
                }
            }
            catch (Exception ex)
            {
                Log.Error(ex, "Error processing the DefaultActivityHandler.ActivityStopped callback");
            }
        }

        // Stops we don't create spans for, so there's no scope to take
        private static bool IsIgnoredStop<T>(T activity)
            where T : IActivity
        {
            if (activity.Instance is null)
            {
                Log.Information("DefaultActivityHandler.ActivityStopped: [Missing Activity]");
                return true;
            }

            return IgnoreActivityHandler.ShouldIgnoreByOperationName(activity.OperationName);
        }

        private static void LogStopped<T>(string sourceName, T activity, bool foundScope)
            where T : IActivity
        {
            if (foundScope)
            {
                // We have the exact scope associated with the Activity
                if (Log.IsEnabled(LogEventLevel.Debug))
                {
                    Log.Debug("DefaultActivityHandler.ActivityStopped: [Source={SourceName}, Id={Id}, RootId={RootId}, OperationName={OperationName}, StartTimeUtc={StartTimeUtc}, Duration={Duration}]", new object[] { sourceName, activity.Id, activity.RootId, activity.OperationName!, activity.StartTimeUtc, activity.Duration });
                }
            }
            else if (Log.IsEnabled(LogEventLevel.Information))
            {
                // No matching scope, either Start was never observed, or the scope was already taken. Nothing to do here.
                Log.Information("DefaultActivityHandler.ActivityStopped: MISSING SCOPE [Source={SourceName}, Id={Id}, RootId={RootId}, OperationName={OperationName}, StartTimeUtc={StartTimeUtc}, Duration={Duration}]", new object[] { sourceName, activity.Id, activity.RootId, activity.OperationName!, activity.StartTimeUtc, activity.Duration });
            }
        }

        /// <summary>
        /// Reparents <paramref name="activity"/> to <paramref name="span"/>, unless the activity's in-process parent
        /// started after the span, which means the parent is the more recent ancestor. Used for both handled and
        /// ignored activities, so they follow the same rule.
        /// The caller must have checked that the activity has W3C trace and span IDs.
        /// </summary>
        /// <returns><see langword="true"/> if the activity was reparented</returns>
        internal static bool TryReparentToSpan<T>(T activity, Span span)
            where T : IActivity
        {
            if (activity.Parent is { } activityParent
             && (activityParent.DuckCast<ActivityParent>().StartTimeUtc - span.StartTime.UtcDateTime) > ParentReorderingClockSkewTolerance)
            {
                return false;
            }

            // We ensure the activity follows the same TraceId as the span
            // And marks the ParentId the current spanId
            // TraceId (always 32 chars long even when using 64-bit ids)
            activity.TraceId = span.Context.RawTraceId;

            // SpanId (always 16 chars long)
            activity.RawParentSpanId = span.Context.RawSpanId;

            // We clear internal IDs to force recalculation.
            activity.RawId = null;
            activity.RawParentId = null;
            return true;
        }

        internal static void StartReconciliationLoop()
        {
            if (Volatile.Read(ref _reconciliationTimer) is not null)
            {
                return;
            }

            var timer = new Timer(static _ => RunReconciliationSweep(), state: null, dueTime: ReconciliationInterval, period: ReconciliationInterval);
            if (Interlocked.CompareExchange(ref _reconciliationTimer, timer, null) is not null)
            {
                // Another thread won the race and already started the loop
                timer.Dispose();
            }
        }

        internal static void StopReconciliationLoop()
        {
            var timer = Interlocked.Exchange(ref _reconciliationTimer, null);
            timer?.Dispose();
        }

        /// <summary>
        /// Records the activity_created metric for an Activity start that is converted to a span, or ignored by
        /// source or operation name. Starts from disabled sources, or with an invalid ID, are not recorded.
        /// </summary>
        internal static void RecordActivityCreated<T>(IMetricsTelemetryCollector metrics, T activity, MetricTags.ActivityHandling handling)
            where T : IActivity
        {
            // Reparenting only rewrites TraceId when it's already set, so this reflects the Activity's original ID format
            var idType = StringUtil.IsNullOrEmpty(activity.TraceId) ? MetricTags.ActivityIdType.Hierarchical : MetricTags.ActivityIdType.W3C;

            // The shape is set before any listener is created, so None is unreachable once we receive Activities
            var shape = ActivityListener.Shape switch
            {
                ActivityShape.Activity6 => MetricTags.ActivityShape.Activity6,
                ActivityShape.Activity5 => MetricTags.ActivityShape.Activity5,
                _ => MetricTags.ActivityShape.Activity,
            };

            metrics.RecordCountActivityCreated(idType, _defaultIdType, shape, handling);
        }

        internal static void SetActivityFormat(IActivityFormat activityFormat)
        {
            _activityFormat = activityFormat;
            RefreshDefaultIdType();
        }

        internal static void RefreshDefaultIdType()
        {
            if (_activityFormat is { } activityFormat)
            {
                _defaultIdType = activityFormat.DefaultIdFormat == ActivityIdFormat.W3C
                                     ? MetricTags.ActivityDefaultIdType.W3C
                                     : MetricTags.ActivityDefaultIdType.Hierarchical;
            }
        }

        internal static void RunReconciliationSweep()
        {
            // Skip if a sweep is already in flight (Timer callbacks can overlap on the threadpool).
            if (Interlocked.CompareExchange(ref _sweepInProgress, 1, 0) == 1)
            {
                return;
            }

            try
            {
                // Activities whose end time is at or after missedStopCutoff are considered "still
                // in the grace period" and skipped — the listener callback may still be in flight.
                var result = ReconcileSweepCore(ActivityMappingById, missedStopCutoff: DateTime.UtcNow - MissedStopGracePeriod);
                if ((result.GcCollected > 0 || result.MissedStop > 0) && Log.IsEnabled(LogEventLevel.Debug))
                {
                    Log.Debug<int, int, int>(
                        "ActivityHandlerCommon: reconciliation swept {GcCollected} GC'd activities and {MissedStop} missed-Stop activities (iterated {Iterated})",
                        result.GcCollected,
                        result.MissedStop,
                        result.Iterated);
                }
            }
            catch (Exception ex)
            {
                Log.Error(ex, "Error during Activity reconciliation sweep");
            }
            finally
            {
                Interlocked.Exchange(ref _sweepInProgress, 0);
            }
        }

        [TestingAndPrivateOnly]
        internal static ReconciliationSweepResult ReconcileSweepCore(
            ConcurrentDictionary<ActivityKey, ActivityMapping> mappings,
            DateTime missedStopCutoff)
        {
            var gcCollected = 0;
            var missedStop = 0;
            var iterated = 0;

            foreach (var kvp in mappings)
            {
                iterated++;
                var activityRef = kvp.Value.Activity;

                if (!activityRef.TryGetTarget(out var activityObject))
                {
                    // Activity was GC'd before Stop was called. Take ownership atomically; if
                    // another thread already removed this entry, bail without closing.
                    if (mappings.TryRemove(kvp.Key, out var owned) && owned.Scope is { Span: { } span } scope)
                    {
                        // Do some "clean up" of the span, to make sure it has sensible defaults
                        // Roughly analogous to OtlpHelpers.AgentConvertSpan, but much more basic with extra assumption
                        if (span.Tags is OpenTelemetryTags tags)
                        {
                            if (string.IsNullOrEmpty(tags.SpanKind))
                            {
                                tags.SpanKind = SpanKinds.Internal;
                            }

                            if (string.IsNullOrEmpty(span.OperationName))
                            {
                                span.OperationName = OperationNameMapper.GetOperationName(tags);
                            }

                            if (string.IsNullOrEmpty(tags.OtelStatusCode))
                            {
                                tags.OtelStatusCode = "STATUS_CODE_UNSET";
                            }

                            if (span.ServiceName is null)
                            {
                                // this is _Very_ unlikely to be set, as we won't have copied the tags
                                // across before the Activity was "lost" to GC, but check it just in case
                                span.SetService(
                                    span.GetTag("peer.service") switch
                                    {
                                        { } peerService when !string.IsNullOrEmpty(peerService) => peerService,
                                        _ => "OTLPResourceNoServiceName",
                                    },
                                    source: null);
                            }

                            if (string.IsNullOrEmpty(span.ResourceName))
                            {
                                span.ResourceName = "ONGOING_ACTIVITY";
                            }

                            if (string.IsNullOrWhiteSpace(span.Type))
                            {
                                span.Type = SpanTypes.Custom;
                            }
                        }

                        span.SetTag(ClosedReasonTag, "garbage_collected");

                        span.Finish();
                        scope.Close();
                        gcCollected++;
                    }

                    continue;
                }

                // Activity is still alive. A non-zero Duration on an entry that's still in
                // the dictionary means Stop() was called but our listener callback hasn't
                // processed it yet. Skip if it stopped inside the grace window — the
                // listener may still be in flight, and closing here would double-close the
                // scope. Past the grace window, close it using the real end time.
                if (activityObject.TryDuckCast<IActivity6>(out var activity6))
                {
                    if (IsMissedStop(activity6, missedStopCutoff)
                     && mappings.TryRemove(kvp.Key, out var owned)
                     && owned.Scope is { } scope)
                    {
                        scope.Span.SetTag(ClosedReasonTag, "missed_stop");
                        CloseActivityScope(activity6, scope, ActivityStatus.From(activity6));
                        missedStop++;
                    }
                }
                else if (activityObject.TryDuckCast<IActivity5>(out var activity5))
                {
                    if (IsMissedStop(activity5, missedStopCutoff)
                     && mappings.TryRemove(kvp.Key, out var owned)
                     && owned.Scope is { } scope)
                    {
                        scope.Span.SetTag(ClosedReasonTag, "missed_stop");
                        CloseActivityScope(activity5, scope, default);
                        missedStop++;
                    }
                }
                else if (activityObject.TryDuckCast<IActivity>(out var legacyActivity))
                {
                    if (IsMissedStop(legacyActivity, missedStopCutoff)
                     && mappings.TryRemove(kvp.Key, out var owned)
                     && owned.Scope is { } scope)
                    {
                        scope.Span.SetTag(ClosedReasonTag, "missed_stop");
                        CloseLegacyActivityScope(legacyActivity, scope);
                        missedStop++;
                    }
                }
            }

            return new ReconciliationSweepResult(gcCollected, missedStop, iterated);
        }

        private static bool IsMissedStop<T>(T activity, DateTime missedStopCutoff)
            where T : IActivity
            => activity.Duration != TimeSpan.Zero && activity.StartTimeUtc.Add(activity.Duration) < missedStopCutoff;

        private static void CloseActivityScope<TInner>(TInner activity, Scope scope, in ActivityStatus status)
            where TInner : IActivity5
        {
            OtlpHelpers.UpdateSpanFromActivity(activity, scope.Span, in status, openTelemetrySemanticsEnabled: scope.Span.OpenTelemetrySemanticsEnabled);
            FinishActivityScope(activity, scope);
        }

        private static void CloseLegacyActivityScope<TInner>(TInner activity, Scope scope)
            where TInner : IActivity
        {
            OtlpHelpers.UpdateSpanFromLegacyActivity(activity, scope.Span, openTelemetrySemanticsEnabled: scope.Span.OpenTelemetrySemanticsEnabled);
            FinishActivityScope(activity, scope);
        }

        internal static void FinishActivityScope<TInner>(TInner activity, Scope scope)
            where TInner : IActivity
        {
            // OpenTelemtry SDK / OTLP Fixups
            // TODO
            // 3) Add resources to spans
            // OpenTelemetry SDK resources are added to the span attributes by the configured exporter when OpenTelemetry.BaseExporter<T>.Export is called (e.g. OpenTelemetry.Exporter.ConsoleActivityExporter.Export)
            // **** Note: The exporter has a ParentProvider field that is populated with the TracerProviderSdk when everything is initially built, so this is technically per instance
            // **** To reliably get this, we might consider addding a Processor to the TracerProviderBuilder, though not sure where to invoke it
            // - service.instance.id
            // - service.name
            // - service.namespace
            // - service.version
            scope.Span.Finish((DateTimeOffset)activity.StartTimeUtc.Add(activity.Duration));

            scope.Close();
        }

        internal readonly struct ReconciliationSweepResult
        {
            public readonly int GcCollected;
            public readonly int MissedStop;
            public readonly int Iterated;

            public ReconciliationSweepResult(int gcCollected, int missedStop, int iterated)
            {
                GcCollected = gcCollected;
                MissedStop = missedStop;
                Iterated = iterated;
            }
        }
    }
}
