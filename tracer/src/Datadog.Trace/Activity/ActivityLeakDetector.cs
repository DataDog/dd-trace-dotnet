// <copyright file="ActivityLeakDetector.cs" company="Datadog">
// Unless explicitly stated otherwise all files in this repository are licensed under the Apache 2 License.
// This product includes software developed at Datadog (https://www.datadoghq.com/). Copyright 2017 Datadog, Inc.
// </copyright>

#nullable enable

using System;
using System.Collections.Concurrent;
using System.Threading;
using Datadog.Trace.Activity.DuckTypes;
using Datadog.Trace.Activity.Handlers;
using Datadog.Trace.Configuration;
using Datadog.Trace.DuckTyping;
using Datadog.Trace.Logging;
using Datadog.Trace.SourceGenerators;
using Datadog.Trace.Tagging;
using Datadog.Trace.Vendors.Serilog.Events;

namespace Datadog.Trace.Activity;

/// <summary>
/// A diagnostic mode, enabled with <see cref="ConfigurationKeys.ActivityLeakDetectionEnabled"/>, which tracks the Activities
/// we create spans for, and periodically closes the spans of Activities that were garbage collected without being stopped,
/// or whose stop event we missed. Without it, the span is never finished, so its trace is never sent.
/// </summary>
internal sealed class ActivityLeakDetector : IDisposable
{
    // Spans we close are tagged with the reason, so customers can find the Activities they need to fix
    private const string ClosedReasonTag = "closed_reason";
    private const string GarbageCollectedReason = "garbage_collected";
    private const string MissedStopReason = "missed_stop";

    private static readonly TimeSpan DefaultSweepInterval = TimeSpan.FromSeconds(10);

    // Activity.Stop() sets Duration before our listener callback runs, so the sweep can race that callback.
    // We only treat a stopped Activity as "missed" once it's been stopped for long enough that an in-flight
    // listener callback would have completed.
    [TestingAndPrivateOnly]
    internal static readonly TimeSpan DefaultMissedStopGracePeriod = TimeSpan.FromMinutes(1);

    private static readonly IDatadogLogger Log = DatadogLogging.GetLoggerFor<ActivityLeakDetector>();

    // Keyed by the Scope, which keeps the span alive, so we can still finish it after its Activity is collected.
    // The Activity is only weakly referenced, so we never keep it alive. Removing an entry claims the scope:
    // only the caller that removes it (the Stop callback or the sweep) closes the scope.
    private readonly ConcurrentDictionary<Scope, WeakReference<object>> _activities = new();
    private readonly TimeSpan _sweepInterval;
    private readonly TimeSpan _missedStopGracePeriod;
    private readonly Timer? _timer;
    private int _disposed;

    public ActivityLeakDetector()
        : this(DefaultSweepInterval, DefaultMissedStopGracePeriod)
    {
    }

    /// <param name="sweepInterval">How often to sweep. <see cref="Timeout.InfiniteTimeSpan"/> disables the timer, for tests.</param>
    /// <param name="missedStopGracePeriod">How long an Activity must have been stopped before we close it ourselves.</param>
    [TestingAndPrivateOnly]
    internal ActivityLeakDetector(TimeSpan sweepInterval, TimeSpan missedStopGracePeriod)
    {
        _sweepInterval = sweepInterval;
        _missedStopGracePeriod = missedStopGracePeriod;

        Log.Warning(
            "Activity leak detection is enabled ({ConfigurationKey}). This tracks every Activity the tracer creates a span for, which impacts performance, and is intended for diagnostic purposes only.",
            ConfigurationKeys.ActivityLeakDetectionEnabled);

        if (sweepInterval != Timeout.InfiniteTimeSpan)
        {
            // The tracer can be created inside a request, so don't let the timer capture (and retain for the lifetime of
            // the detector) the caller's execution context, which would include its Activity.Current and active scope.
            // Don't change the flow if it's already suppressed, as SuppressFlow() throws in that case.
            if (ExecutionContext.IsFlowSuppressed())
            {
                _timer = CreateTimer();
            }
            else
            {
                using (ExecutionContext.SuppressFlow())
                {
                    _timer = CreateTimer();
                }
            }

            // Only start the timer once it's assigned to _timer, so the first callback can't run before then and fail to re-arm it
            _timer.Change(sweepInterval, Timeout.InfiniteTimeSpan);
        }

        Timer CreateTimer() => new(static state => ((ActivityLeakDetector)state!).OnTimer(), this, Timeout.InfiniteTimeSpan, Timeout.InfiniteTimeSpan);
    }

    [TestingAndPrivateOnly]
    internal int Count => _activities.Count;

    /// <summary>
    /// Tracks the Activity whose span is wrapped by <paramref name="scope"/>.
    /// </summary>
    public void Register(Scope scope, object activity)
        => Register(scope, new WeakReference<object>(activity));

    [TestingAndPrivateOnly]
    internal void Register(Scope scope, WeakReference<object> activity)
        => _activities.TryAdd(scope, activity);

    /// <summary>
    /// Stops tracking <paramref name="scope"/>, claiming it for the caller to close.
    /// </summary>
    /// <returns><c>false</c> if the sweep already claimed (and closed) the scope, so the caller must not close it.</returns>
    public bool TryUnregister(Scope scope)
        => _activities.TryRemove(scope, out _);

    public void Dispose()
    {
        if (Interlocked.CompareExchange(ref _disposed, 1, 0) == 1 || _timer is null)
        {
            return;
        }

        // Callbacks can occur after Dispose() is called, so wait for any in-flight callback to complete.
        // ManualResetEventSlim doesn't do well with Timer so need to use ManualResetEvent
        using var manualResetEvent = new ManualResetEvent(false);
        if (_timer.Dispose(manualResetEvent) && !manualResetEvent.WaitOne(5_000))
        {
            Log.Warning("Failed to dispose the Activity leak detection timer after 5 seconds");
        }
    }

    /// <summary>
    /// Closes the spans of tracked Activities that were garbage collected without being stopped, and of
    /// Activities that stopped before <paramref name="missedStopCutoff"/> without our Stop callback running.
    /// </summary>
    [TestingAndPrivateOnly]
    internal SweepResult Sweep(DateTime missedStopCutoff)
    {
        var garbageCollected = 0;
        var missedStop = 0;

        foreach (var kvp in _activities)
        {
            var scope = kvp.Key;
            if (!kvp.Value.TryGetTarget(out var activity))
            {
                // The Activity was collected without being stopped
                if (_activities.TryRemove(scope, out _))
                {
                    CloseGarbageCollectedScope(scope);
                    garbageCollected++;
                }

                continue;
            }

            // The sweep only has the raw Activity, so we duck type it on demand. This only runs when
            // leak detection is enabled, off the hot path.
            if (activity.TryDuckCast<IActivity6>(out var activity6))
            {
                if (IsMissedStop(activity6, missedStopCutoff) && _activities.TryRemove(scope, out _))
                {
                    ActivityScopeStore.TryTake(activity6, out var storedScope);
                    AssertSameScope(storedScope, scope);
                    LogAndTagMissedStop(activity6, scope.Span);
                    ActivityHandlerCommon.CloseActivityScope(activity6, scope, ActivityStatus.From(activity6));
                    missedStop++;
                }
            }
            else if (activity.TryDuckCast<IActivity5>(out var activity5))
            {
                if (IsMissedStop(activity5, missedStopCutoff) && _activities.TryRemove(scope, out _))
                {
                    ActivityScopeStore.TryTake(activity5, out var storedScope);
                    AssertSameScope(storedScope, scope);
                    LogAndTagMissedStop(activity5, scope.Span);
                    ActivityHandlerCommon.CloseActivityScope(activity5, scope, default);
                    missedStop++;
                }
            }
            else if (activity.TryDuckCast<IActivity>(out var legacyActivity))
            {
                if (IsMissedStop(legacyActivity, missedStopCutoff) && _activities.TryRemove(scope, out _))
                {
                    ActivityScopeStore.TryTakeLegacy(activity, out var storedScope);
                    AssertSameScope(storedScope, scope);
                    LogAndTagMissedStop(legacyActivity, scope.Span);
                    ActivityHandlerCommon.CloseLegacyActivityScope(legacyActivity, scope);
                    missedStop++;
                }
            }
        }

        if (garbageCollected > 0 || missedStop > 0)
        {
            Log.Warning<int, int, string>(
                "Activity leak detection closed the spans of {GarbageCollected} Activities that were garbage collected without being stopped, and {MissedStop} Activities whose stop event was missed. " +
                "To find them, search for spans with the closed_reason tag (closed_reason:garbage_collected or closed_reason:missed_stop) in Datadog, " +
                "or enable debug logging ({DebugConfigurationKey}=true) to log each one to this file.",
                garbageCollected,
                missedStop,
                ConfigurationKeys.DebugEnabled);
        }

        return new SweepResult(garbageCollected, missedStop);
    }

    // The sweep takes the Activity's stored scope only to release it, as removing the registry entry is what decides who
    // closes the scope. The store is empty if the Stop callback already took it; otherwise it must be the scope we registered.
    [System.Diagnostics.Conditional("DEBUG")]
    private static void AssertSameScope(Scope? storedScope, Scope registeredScope)
    {
        System.Diagnostics.Debug.Assert(
            storedScope is null || ReferenceEquals(storedScope, registeredScope),
            "The Activity's stored scope should be the scope registered for it");
    }

    private static bool IsMissedStop<T>(T activity, DateTime missedStopCutoff)
        where T : IActivity
        => activity.Duration != TimeSpan.Zero && activity.StartTimeUtc.Add(activity.Duration) < missedStopCutoff;

    private static void CloseGarbageCollectedScope(Scope scope)
    {
        var span = scope.Span;

        // The Activity is gone, so we can't run the normal Activity to span conversion. Give the span sensible defaults,
        // roughly analogous to OtlpHelpers.AgentConvertSpan, but much more basic, so it isn't malformed when it reaches the agent
        if (span.Tags is OpenTelemetryTags tags)
        {
            if (StringUtil.IsNullOrEmpty(tags.SpanKind))
            {
                tags.SpanKind = SpanKinds.Internal;
            }

            if (StringUtil.IsNullOrEmpty(span.OperationName))
            {
                span.OperationName = OperationNameMapper.GetOperationName(tags);
            }

            if (StringUtil.IsNullOrEmpty(tags.OtelStatusCode))
            {
                tags.OtelStatusCode = "STATUS_CODE_UNSET";
            }

            // A peer.service tag is _very_ unlikely to be set, as we won't have copied the tags
            // across before the Activity was "lost" to GC, but the fallback checks for it just in case
            OtlpHelpers.ApplyServiceNameFallback(span);

            if (StringUtil.IsNullOrEmpty(span.ResourceName))
            {
                span.ResourceName = "ONGOING_ACTIVITY";
            }

            if (StringUtil.IsNullOrWhiteSpace(span.Type))
            {
                span.Type = SpanTypes.Custom;
            }
        }

        span.SetTag(ClosedReasonTag, GarbageCollectedReason);

        if (Log.IsEnabled(LogEventLevel.Debug))
        {
            Log.Debug<string?, string, string>(
                "Activity leak detection: closed the span {OperationName} (TraceId={TraceId}, SpanId={SpanId}), as its Activity was garbage collected without being stopped",
                span.OperationName,
                span.Context.RawTraceId,
                span.Context.RawSpanId);
        }

        span.Finish();

        // Not the active scope on this thread, so this doesn't change any thread's active scope
        scope.Close();
    }

    private static void LogAndTagMissedStop<T>(T activity, Span span)
        where T : IActivity
    {
        span.SetTag(ClosedReasonTag, MissedStopReason);

        if (Log.IsEnabled(LogEventLevel.Debug))
        {
            Log.Debug(
                "Activity leak detection: closed the span for Activity {OperationName} ({ActivityId}, TraceId={TraceId}, SpanId={SpanId}), as its stop event was missed",
                activity.OperationName,
                activity.Id,
                span.Context.RawTraceId,
                span.Context.RawSpanId);
        }
    }

    private void OnTimer()
    {
        if (Volatile.Read(ref _disposed) == 1)
        {
            return;
        }

        try
        {
            Sweep(DateTime.UtcNow - _missedStopGracePeriod);
        }
        catch (Exception ex)
        {
            Log.Error(ex, "Error during the Activity leak detection sweep");
        }
        finally
        {
            try
            {
                // Re-arm the one-shot timer, so callbacks never overlap
                _timer?.Change(_sweepInterval, Timeout.InfiniteTimeSpan);
            }
            catch (ObjectDisposedException)
            {
                // Disposed while sweeping
            }
        }
    }

    internal readonly struct SweepResult
    {
        public readonly int GarbageCollected;
        public readonly int MissedStop;

        public SweepResult(int garbageCollected, int missedStop)
        {
            GarbageCollected = garbageCollected;
            MissedStop = missedStop;
        }
    }
}
