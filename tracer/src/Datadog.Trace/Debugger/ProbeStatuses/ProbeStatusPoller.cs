// <copyright file="ProbeStatusPoller.cs" company="Datadog">
// Unless explicitly stated otherwise all files in this repository are licensed under the Apache 2 License.
// This product includes software developed at Datadog (https://www.datadoghq.com/). Copyright 2017 Datadog, Inc.
// </copyright>

using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using Datadog.Trace.Debugger.PInvoke;
using Datadog.Trace.Debugger.Sink;
using Datadog.Trace.Debugger.Sink.Models;
using Datadog.Trace.Logging;

namespace Datadog.Trace.Debugger.ProbeStatuses
{
    internal sealed class ProbeStatusPoller : IProbeStatusPoller
    {
        private static readonly IDatadogLogger Log = DatadogLogging.GetLoggerFor(typeof(ProbeStatusPoller));

        private readonly DiagnosticsSink _diagnosticsSink;
        private readonly TimeSpan _shortPeriod = TimeSpan.FromSeconds(10);
        private readonly TimeSpan _longPeriod = TimeSpan.FromMinutes(60);
        private readonly HashSet<FetchProbeStatus> _probes = new();
        private readonly object _locker = new object();
        private volatile Timer _pollerTimer;
        private volatile bool _isDisposed;
        private volatile bool _isPolling;
        private volatile bool _isRecentlyForcedSchedule;

        private ProbeStatusPoller(DiagnosticsSink diagnosticsSink)
        {
            _diagnosticsSink = diagnosticsSink;
        }

        internal static ProbeStatusPoller Create(DiagnosticsSink diagnosticsSink, DebuggerSettings settings)
        {
            return new ProbeStatusPoller(diagnosticsSink);
        }

        private void PollerCallback(object state)
        {
            if (_isDisposed)
            {
                return;
            }

            if (TryAcquireLock())
            {
                if (_isDisposed)
                {
                    return;
                }

                try
                {
                    PausePollerTimer();
                    OnProbeStatusesPoll();
                }
                catch (Exception ex)
                {
                    Log.Error(ex, "Polling probe status has failed.");
                }
                finally
                {
                    ResumePollerTimer();
                    ReleaseLock();
                }
            }
        }

        private bool TryAcquireLock()
        {
            var lockTaken = false;
            try
            {
                Monitor.TryEnter(_locker, ref lockTaken);
            }
            catch (Exception ex)
            {
                Log.Error(ex, "Probe Status Poller: Lock acquisition failed.");
            }

            return lockTaken;
        }

        private void ReleaseLock()
        {
            Monitor.Exit(_locker);
        }

        private void PausePollerTimer()
        {
            try
            {
                var timer = _pollerTimer;
                if (timer != null && !_isDisposed)
                {
                    timer.Change(Timeout.Infinite, Timeout.Infinite);
                }
            }
            catch (Exception ex)
            {
                Log.Error(ex, "Probe Status Poller: Pausing the poller has failed.");
            }
        }

        private void ResumePollerTimer()
        {
            try
            {
                var timer = _pollerTimer;
                if (timer != null && !_isDisposed)
                {
                    var waitPeriod = _isRecentlyForcedSchedule ? _shortPeriod : _longPeriod;
                    timer.Change(waitPeriod, waitPeriod);
                    _isRecentlyForcedSchedule = false;
                }
            }
            catch (Exception ex)
            {
                Log.Error(ex, "Probe Status Poller: Resuming the poller has failed.");
            }
        }

        private void OnProbeStatusesPoll()
        {
            if (_probes.Count == 0 || _isDisposed)
            {
                return;
            }

            var probesToFetch = _probes.
                                Where(p => p.ShouldFetch())
                               .Select(p => p.ProbeId)
                               .ToArray();

            PInvoke.ProbeStatus[] probeStatuses = null;

            if (probesToFetch.Length != 0)
            {
                probeStatuses = DebuggerNativeMethods.GetProbesStatuses(probesToFetch);
            }

            if (probeStatuses is null || probeStatuses.Length == 0)
            {
                return;
            }

            foreach (var probeStatus in probeStatuses)
            {
                var probeVersion = _probes.SingleOrDefault(p => p.ProbeId == probeStatus.ProbeId)?.ProbeVersion ?? 0;
                AddProbeStatus(probeStatus, probeVersion);
            }
        }

        private void AddProbeStatus(PInvoke.ProbeStatus probeStatus, int probeVersion)
        {
            // Normalize `INSTRUMENTED` status to `INSTALLED`. The `INSTRUMENTED` status is not recognized by the backend,
            // it was added to satisfy Exception Debugging to better distinguish between RequestReJIT (INSTALLED) and actual instrumentation (INSTRUMENTED).
            var status = probeStatus.Status == Status.INSTRUMENTED ? Status.INSTALLED : probeStatus.Status;
            _diagnosticsSink.AddProbeStatus(probeStatus.ProbeId, status, probeVersion, errorMessage: probeStatus.ErrorMessage);
        }

        public void StartPolling()
        {
            if (_isPolling || _isDisposed)
            {
                return;
            }

            lock (_locker)
            {
                if (_isPolling || _isDisposed)
                {
                    return;
                }

                _pollerTimer = new Timer(PollerCallback, state: null, dueTime: TimeSpan.Zero, _shortPeriod);
                _isPolling = true;
            }
        }

        public void AddProbes(FetchProbeStatus[] newProbes)
        {
            if (_isDisposed)
            {
                return;
            }

            lock (_locker)
            {
                if (_isDisposed)
                {
                    return;
                }

                AddProbesLocked(newProbes);
            }
        }

        private void AddProbesLocked(FetchProbeStatus[] newProbes)
        {
            _probes.UnionWith(newProbes);
            EmitKnownStatuses(newProbes);
            ScheduleNextPollInOneSecond();
        }

        private void EmitKnownStatuses(FetchProbeStatus[] probes)
        {
            // Explicit statuses are already known, so emit them without waiting for the delayed native status poll.
            // Default/fetchable statuses still rely on ScheduleNextPollInOneSecond() to query the native status.
            foreach (var probe in probes)
            {
                if (probe.ShouldFetch())
                {
                    continue;
                }

                AddProbeStatus(probe.ProbeStatus, probe.ProbeVersion);
            }
        }

        private void ScheduleNextPollInOneSecond()
        {
            lock (_locker)
            {
                if (_isPolling && !_isDisposed)
                {
                    var timer = _pollerTimer;
                    if (timer != null)
                    {
                        timer.Change(TimeSpan.FromSeconds(1), _shortPeriod);
                        _isRecentlyForcedSchedule = true;
                    }
                }
            }
        }

        public void RemoveProbes(string[] removedProbes)
        {
            if (_isDisposed)
            {
                return;
            }

            lock (_locker)
            {
                if (_isDisposed)
                {
                    return;
                }

                _probes.RemoveWhere(p => removedProbes.Contains(p.ProbeId));

                foreach (var rmProbe in removedProbes)
                {
                    _diagnosticsSink.Remove(rmProbe);
                }
            }
        }

        public void UpdateProbes(string[] probeIds, FetchProbeStatus[] newProbeStatuses)
        {
            if (_isDisposed)
            {
                return;
            }

            lock (_locker)
            {
                if (_isDisposed)
                {
                    return;
                }

                UpdateProbesLocked(probeIds, newProbeStatuses);
            }
        }

        private void UpdateProbesLocked(string[] probeIds, FetchProbeStatus[] newProbeStatuses)
        {
            _probes.RemoveWhere(p => probeIds.Contains(p.ProbeId));
            ResetProbeDiagnostics(probeIds);
            AddProbesLocked(newProbeStatuses);
        }

        public bool TryMarkEmitting(string probeId, int probeVersion)
        {
            if (_isDisposed)
            {
                return false;
            }

            lock (_locker)
            {
                if (_isDisposed || !IsTrackedAndNotEmitting(probeId, probeVersion))
                {
                    return false;
                }

                var emitting = new FetchProbeStatus(probeId, probeVersion, new PInvoke.ProbeStatus(probeId, Status.EMITTING));
                UpdateProbesLocked([probeId], [emitting]);
                return true;
            }
        }

        private bool IsTrackedAndNotEmitting(string probeId, int probeVersion)
        {
            foreach (var probe in _probes)
            {
                if (probe.ProbeId == probeId)
                {
                    return probe.ProbeVersion == probeVersion && probe.ProbeStatus.Status != Status.EMITTING;
                }
            }

            return false;
        }

        private void ResetProbeDiagnostics(string[] probeIds)
        {
            foreach (var probeId in probeIds)
            {
                // Calling DiagnosticsSink.Remove preserves a not-yet-returned EMITTING once before the probe entry is dropped.
                _diagnosticsSink.Remove(probeId);
            }
        }

        public void UpdateProbe(string probeId, FetchProbeStatus newProbeStatus)
        {
            UpdateProbes(new[] { probeId }, new[] { newProbeStatus });
        }

        /// <summary>
        /// Returns a subset of probeIds that have native representation (e.g either requested rejit or rejitted).
        /// Note that <see cref="Status.EMITTING"/> is taken into account, since EMITTING probes are those that not only have native representation,
        /// but their instrumentation is actively executing.
        /// </summary>
        /// <returns>An array of ProbeIds that have native representation.</returns>
        public string[] GetBoundedProbes()
        {
            if (_isDisposed)
            {
                return Array.Empty<string>();
            }

            lock (_locker)
            {
                if (_isDisposed)
                {
                    return Array.Empty<string>();
                }

                return _probes
                      .Where(p => (p.ShouldFetch() || p.ProbeStatus.Status == Status.EMITTING))
                      .Select(p => p.ProbeId)
                      .ToArray();
            }
        }

        public void Dispose()
        {
            if (_isDisposed)
            {
                return;
            }

            lock (_locker)
            {
                if (_isDisposed)
                {
                    return;
                }

                _isDisposed = true;
                _isPolling = false;

                var timer = _pollerTimer;
                _pollerTimer = null;
                timer?.Dispose();
            }
        }
    }
}
