// <copyright file="ICoverageTimer.cs" company="Datadog">
// Unless explicitly stated otherwise all files in this repository are licensed under the Apache 2 License.
// This product includes software developed at Datadog (https://www.datadoghq.com/). Copyright 2017 Datadog, Inc.
// </copyright>

#nullable enable

using System;
using System.Diagnostics;
using System.Threading;
using Datadog.Trace.Util;

namespace Datadog.Trace.Ci.Coverage.Util;

/// <summary>
/// Measures time and waits for the coverage code that retries or waits for a deadline, so tests can replace both.
/// </summary>
internal interface ICoverageTimer
{
    /// <summary>Gets monotonic time elapsed since the timer was created.</summary>
    TimeSpan Elapsed { get; }

    /// <summary>Blocks the current thread for the given time.</summary>
    /// <param name="delay">The time to wait.</param>
    void Sleep(TimeSpan delay);
}

internal sealed class CoverageTimer : ICoverageTimer
{
    private readonly long _started = Stopwatch.GetTimestamp();

    public TimeSpan Elapsed => StopwatchHelpers.GetElapsed(Stopwatch.GetTimestamp() - _started);

    public void Sleep(TimeSpan delay) => Thread.Sleep(delay);
}
