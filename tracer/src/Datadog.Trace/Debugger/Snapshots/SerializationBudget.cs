// <copyright file="SerializationBudget.cs" company="Datadog">
// Unless explicitly stated otherwise all files in this repository are licensed under the Apache 2 License.
// This product includes software developed at Datadog (https://www.datadoghq.com/). Copyright 2017 Datadog, Inc.
// </copyright>

#nullable enable

using System.Diagnostics;
using Datadog.Trace.SourceGenerators;

namespace Datadog.Trace.Debugger.Snapshots;

/// <summary>
/// The time left to serialize one captured context of a snapshot: method entry, method exit, or a line.
/// Only time inside the serializer counts: it resumes the budget for each root value and pauses it after.
/// <c>default</c> has no time left: a non-null value is written as not captured, with reason timeout.
/// </summary>
internal struct SerializationBudget
{
    private static readonly double StopwatchTicksPerMillisecond = Stopwatch.Frequency / 1000.0;

    // The absolute deadline while running, the remaining ticks while paused, as in EvaluationBudget.
    private long _deadlineOrRemainingStopwatchTicks;
    private BudgetState _state;

    private enum BudgetState : byte
    {
        TimedOut,
        Unlimited,
        Paused,
        Running,
    }

    /// <summary>
    /// Gets a value indicating whether the budget is used up. It doesn't read the clock; <see cref="TimedOutNow"/> does.
    /// </summary>
    internal readonly bool TimedOut => _state == BudgetState.TimedOut;

    /// <summary>
    /// Creates a paused budget, or an unlimited one while a debugger is attached, so stepping through a capture doesn't cut it short.
    /// </summary>
    internal static SerializationBudget Create(int maxSerializationTimeInMilliseconds, bool isDebuggerAttached)
    {
        if (isDebuggerAttached)
        {
            return new SerializationBudget { _state = BudgetState.Unlimited };
        }

        return new SerializationBudget
        {
            _deadlineOrRemainingStopwatchTicks = (long)(maxSerializationTimeInMilliseconds * StopwatchTicksPerMillisecond),
            _state = BudgetState.Paused,
        };
    }

    internal void Resume()
    {
        if (_state != BudgetState.Paused)
        {
            return;
        }

        if (_deadlineOrRemainingStopwatchTicks <= 0)
        {
            _state = BudgetState.TimedOut;
            return;
        }

        ResumeAt(Stopwatch.GetTimestamp());
    }

    [TestingAndPrivateOnly]
    internal void ResumeAt(long stopwatchTimestamp)
    {
        _deadlineOrRemainingStopwatchTicks += stopwatchTimestamp;
        _state = BudgetState.Running;
    }

    internal void Pause()
    {
        if (_state != BudgetState.Running)
        {
            return;
        }

        PauseAt(Stopwatch.GetTimestamp());
    }

    [TestingAndPrivateOnly]
    internal void PauseAt(long stopwatchTimestamp)
    {
        _deadlineOrRemainingStopwatchTicks -= stopwatchTimestamp;
        _state = BudgetState.Paused;
    }

    /// <summary>
    /// Reads the clock while the budget is running. Once the deadline has passed, the budget stays timed out.
    /// </summary>
    internal bool TimedOutNow()
    {
        if (_state != BudgetState.Running)
        {
            return TimedOut;
        }

        if (Stopwatch.GetTimestamp() < _deadlineOrRemainingStopwatchTicks)
        {
            return false;
        }

        _state = BudgetState.TimedOut;
        return true;
    }

    /// <summary>
    /// Makes the deadline pass now: the next clock read, or the next resume, finds the budget used up.
    /// It has no effect on an unlimited budget, which is what a capture gets while a debugger is attached.
    /// </summary>
    [TestingAndPrivateOnly]
    internal void Expire()
    {
        _deadlineOrRemainingStopwatchTicks = 0;
    }
}
