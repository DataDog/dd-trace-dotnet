// <copyright file="CompletionPortThreadWarmUp.cs" company="Datadog">
// Unless explicitly stated otherwise all files in this repository are licensed under the Apache 2 License.
// This product includes software developed at Datadog (https://www.datadoghq.com/). Copyright 2017 Datadog, Inc.
// </copyright>

#nullable enable

#if NETFRAMEWORK
using System;
using System.Globalization;
using System.Threading;
using Datadog.Trace.Configuration;
using Datadog.Trace.Logging;
using Datadog.Trace.SourceGenerators;

namespace Datadog.Trace.Util;

/// <summary>
/// Works around a .NET Framework crash (access violation in
/// <c>clr!ThreadpoolMgr::CallbackForContinueDrainageOfCompletionPortQueue</c>).
/// An I/O completion port (CP) thread that the CLR created before its startup finished (e.g. by IIS for ASP.NET
/// performance counters) has no CLR <c>Thread</c> object until it runs its first completion callback.
/// When an AppDomain unloads with overlapped I/O pending (such as the tracer's agent sockets), the CLR drains the
/// completion port by passing "continue drainage" packets between CP threads; a CP thread without a <c>Thread</c>
/// object that receives one dereferences a null pointer (the CLR is missing a null check there).
/// The fix is to make every CP thread run one no-op callback once per process, which gives it its <c>Thread</c>
/// object. The completion port wakes waiting threads in LIFO order, so each callback blocks until all of them run
/// at the same time (bounded by a timeout): that way the packets also reach the oldest waiting thread.
/// </summary>
internal static class CompletionPortThreadWarmUp
{
    // Callbacks that must run at the same time. Must be at least the number of CP threads alive when the tracer
    // starts: usually 1 to 4, as the tracer runs before most I/O starts. When it's higher, the CLR creates new CP
    // threads for the extra callbacks (immediately up to the minimum IO thread count, which defaults to the
    // processor count, then throttled) and they retire when idle. The cap bounds those threads on large machines.
    private const int MinCallbackCount = 8;
    private const int MaxCallbackCount = 16;

    // Upper bound for how long a callback blocks its CP thread when not all callbacks run at the same time.
    // The caller never waits for the callbacks.
    private const int CallbackTimeoutMilliseconds = 500;

    private static readonly IDatadogLogger Log = DatadogLogging.GetLoggerFor(typeof(CompletionPortThreadWarmUp));

    /// <summary>
    /// Queues the warm-up callbacks unless disabled or already done in this process (by another AppDomain).
    /// Returns immediately and never throws. Must be called before the tracer starts its own I/O.
    /// </summary>
    /// <param name="enabled">Whether the warm-up is enabled, see <see cref="GlobalSettings.CompletionPortThreadWarmupEnabled"/>.</param>
    /// <returns>The number of callbacks queued, 0 when skipped.</returns>
    public static int RunOnce(bool enabled)
    {
        try
        {
            if (!enabled)
            {
                Log.Debug("Completion port thread warm-up is disabled.");
                return 0;
            }

            // Environment variables are per process, unlike static fields, which are per AppDomain.
            // The value is the process ID because child processes inherit environment variables.
            // Read directly rather than through configuration: it's an internal marker, not a setting.
            var processId = DomainMetadata.Instance.ProcessId.ToString(CultureInfo.InvariantCulture);
            if (EnvironmentHelpers.GetEnvironmentVariable(ConfigurationKeys.InternalCompletionPortThreadWarmupPid) == processId)
            {
                Log.Debug("Completion port thread warm-up already ran in this process.");
                return 0;
            }

            EnvironmentHelpers.SetEnvironmentVariable(ConfigurationKeys.InternalCompletionPortThreadWarmupPid, processId);

            // The CLR creates CP threads without delay up to the minimum (which honors the process CPU affinity,
            // unlike Environment.ProcessorCount), so staying within it lets all callbacks run at the same time quickly
            ThreadPool.GetMinThreads(out _, out var minCompletionPortThreads);
            var count = Math.Min(Math.Max(minCompletionPortThreads, MinCallbackCount), MaxCallbackCount);
            return QueueCallbacks(count, CallbackTimeoutMilliseconds, onCompleted: null);
        }
        catch (Exception ex)
        {
            Log.Error(ex, "Error warming up completion port threads");
            return 0;
        }
    }

    /// <summary>
    /// Queues <paramref name="count"/> no-op completions to the CLR I/O completion port.
    /// </summary>
    /// <param name="count">Number of callbacks that must run at the same time.</param>
    /// <param name="timeoutMilliseconds">Maximum time a callback waits for the others.</param>
    /// <param name="onCompleted">Invoked once, when every callback has finished or failed to queue, with the
    /// number of callbacks that ran and whether all of them ran at the same time.</param>
    /// <returns>The number of callbacks queued.</returns>
    [TestingAndPrivateOnly]
    internal static unsafe int QueueCallbacks(int count, int timeoutMilliseconds, Action<int, bool>? onCompleted)
    {
        var state = new WarmUpState(count, timeoutMilliseconds, onCompleted);
        var callback = new IOCompletionCallback(state.OnCompletion);
        var queued = 0;

        for (var i = 0; i < count; i++)
        {
            NativeOverlapped* nativeOverlapped = null;
            try
            {
                nativeOverlapped = new Overlapped().UnsafePack(callback, userData: null);
                if (ThreadPool.UnsafeQueueNativeOverlapped(nativeOverlapped))
                {
                    queued++;
                    continue;
                }
            }
            catch (Exception ex)
            {
                Log.Error(ex, "Error queuing a completion port thread warm-up callback");
            }

            // Not queued, so the callback won't run and free it
            if (nativeOverlapped != null)
            {
                Overlapped.Free(nativeOverlapped);
            }

            state.OnNotQueued();
        }

        Log.Debug<int, int>("Queued {Queued} of {Count} completion port thread warm-up callbacks.", queued, count);
        return queued;
    }

    private sealed class WarmUpState
    {
        private readonly ManualResetEvent _allRunning = new(initialState: false);
        private readonly int _count;
        private readonly int _timeoutMilliseconds;
        private readonly Action<int, bool>? _onCompleted;
        private int _started;
        private int _remaining;
        private int _released;

        public WarmUpState(int count, int timeoutMilliseconds, Action<int, bool>? onCompleted)
        {
            _count = count;
            _remaining = count;
            _timeoutMilliseconds = timeoutMilliseconds;
            _onCompleted = onCompleted;
        }

        public unsafe void OnCompletion(uint errorCode, uint numBytes, NativeOverlapped* nativeOverlapped)
        {
            // Runs on a CP thread: by now the CLR has given this thread its Thread object.
            // An exception escaping an IO completion callback crashes the process, so catch everything.
            try
            {
                if (Interlocked.Increment(ref _started) == _count)
                {
                    // Only reached while no callback has given up waiting (see below), so all of them are running now
                    if (Interlocked.CompareExchange(ref _released, 1, 0) == 0)
                    {
                        _allRunning.Set();
                    }
                }
                else if (!_allRunning.WaitOne(_timeoutMilliseconds))
                {
                    // This callback stops waiting, so the remaining ones can't all run at the same time anymore.
                    // Keep this thread busy otherwise, so the completion port gives the next packet to another (older) thread.
                    Release(timedOut: true);
                }
            }
            catch (Exception ex)
            {
                Log.Debug(ex, "Error in completion port thread warm-up callback");
            }
            finally
            {
                try
                {
                    Overlapped.Free(nativeOverlapped);
                }
                catch (Exception ex)
                {
                    Log.Debug(ex, "Error freeing completion port thread warm-up overlapped");
                }

                Complete();
            }
        }

        public void OnNotQueued()
        {
            // That callback will never run, so the others can't all run at the same time: release them now
            Release(timedOut: true);
            Complete();
        }

        private void Release(bool timedOut)
        {
            try
            {
                // 2 = released without all callbacks running at the same time
                if (Interlocked.CompareExchange(ref _released, timedOut ? 2 : 1, 0) == 0)
                {
                    _allRunning.Set();
                }
            }
            catch (Exception ex)
            {
                Log.Debug(ex, "Error releasing completion port thread warm-up callbacks");
            }
        }

        private void Complete()
        {
            // Every callback (or failed queuing) uses the handle only before calling Complete(), so the last one disposes it
            if (Interlocked.Decrement(ref _remaining) != 0)
            {
                return;
            }

            try
            {
                _allRunning.Dispose();
                var started = Volatile.Read(ref _started);
                var allRanTogether = Volatile.Read(ref _released) == 1;
                Log.Debug<int, bool>("Completion port thread warm-up finished: {Started} callbacks ran, all at the same time: {AllRanTogether}.", started, allRanTogether);
                _onCompleted?.Invoke(started, allRanTogether);
            }
            catch (Exception ex)
            {
                Log.Debug(ex, "Error completing completion port thread warm-up");
            }
        }
    }
}
#endif
