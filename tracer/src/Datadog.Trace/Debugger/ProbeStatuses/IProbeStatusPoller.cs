// <copyright file="IProbeStatusPoller.cs" company="Datadog">
// Unless explicitly stated otherwise all files in this repository are licensed under the Apache 2 License.
// This product includes software developed at Datadog (https://www.datadoghq.com/). Copyright 2017 Datadog, Inc.
// </copyright>

using System;

namespace Datadog.Trace.Debugger.ProbeStatuses
{
    internal interface IProbeStatusPoller : IDisposable
    {
        void StartPolling();

        void AddProbes(FetchProbeStatus[] newProbes);

        void RemoveProbes(string[] removeProbes);

        void UpdateProbes(string[] probeIds, FetchProbeStatus[] newProbeStatuses);

        void UpdateProbe(string probeId, FetchProbeStatus newProbeStatus);

        /// <summary>
        /// Marks a probe as EMITTING only if it is still tracked with this version and is not EMITTING yet.
        /// An emit from a call that started before the probe was removed or updated can still arrive,
        /// and must not bring back that probe's status.
        /// </summary>
        /// <returns><c>true</c> if the status changed to EMITTING.</returns>
        bool TryMarkEmitting(string probeId, int probeVersion);

        string[] GetBoundedProbes();
    }
}
