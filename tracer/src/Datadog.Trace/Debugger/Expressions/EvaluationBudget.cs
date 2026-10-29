// <copyright file="EvaluationBudget.cs" company="Datadog">
// Unless explicitly stated otherwise all files in this repository are licensed under the Apache 2 License.
// This product includes software developed at Datadog (https://www.datadoghq.com/). Copyright 2017 Datadog, Inc.
// </copyright>

#nullable enable

using System;
using System.Diagnostics;
using System.Diagnostics.CodeAnalysis;
using System.Runtime.CompilerServices;
using Datadog.Trace.SourceGenerators;

namespace Datadog.Trace.Debugger.Expressions;

internal struct EvaluationBudget
{
    private const int OperationsBeforeTimeCheck = 32;
    private static readonly double StopwatchTicksPerMillisecond = Stopwatch.Frequency / 1000.0;

    // Stores an absolute deadline while running and remaining ticks while paused.
    // Reusing one field keeps this hot-path struct compact.
    private long _deadlineOrRemainingStopwatchTicks;
    private int _operationsUntilTimeCheck;
    private int _budgetMilliseconds;
    private EvaluationBudgetState _state;

    // Set when a runtime redaction guard of the root block redacts a value. It travels here because every compiled
    // expression already receives the budget by reference.
    private bool _hasRuntimeRedaction;

    // Set when a guard of a predicate's item redacts it, which only makes that item not match. A guard stores it only
    // then, and the evaluator logs the skip once per probe.
    private bool _hasSkippedItem;

    private EvaluationBudget(long deadlineTimestamp, int budgetMilliseconds)
    {
        _deadlineOrRemainingStopwatchTicks = deadlineTimestamp;
        _operationsUntilTimeCheck = OperationsBeforeTimeCheck;
        _budgetMilliseconds = budgetMilliseconds;
        _state = EvaluationBudgetState.Running;
    }

    private enum EvaluationBudgetState : byte
    {
        Uninitialized,
        Running,
        Paused,
        TimedOut
    }

    internal readonly bool IsInitialized => _state != EvaluationBudgetState.Uninitialized;

    internal readonly bool IsPaused => _state == EvaluationBudgetState.Paused;

    internal readonly bool TimedOut => _state == EvaluationBudgetState.TimedOut;

    internal static EvaluationBudget Create(int maxEvaluationTimeInMilliseconds)
    {
        var now = Stopwatch.GetTimestamp();
        var duration = ToStopwatchTicks(maxEvaluationTimeInMilliseconds);
        var deadline = long.MaxValue - now <= duration ? long.MaxValue : now + duration;
        return new EvaluationBudget(deadline, maxEvaluationTimeInMilliseconds);
    }

    internal static void ThrowIfExceeded(ref EvaluationBudget budget)
    {
        budget.ThrowIfExceeded();
    }

    internal static void ThrowIfExceededImmediately(ref EvaluationBudget budget)
    {
        budget.ThrowIfExceededImmediately();
    }

    internal static void MarkRuntimeRedaction(ref EvaluationBudget budget)
    {
        budget._hasRuntimeRedaction = true;
    }

    internal static void MarkSkippedItem(ref EvaluationBudget budget)
    {
        budget._hasSkippedItem = true;
    }

    // .NET 6+ keys its process-wide Regex cache, shared with customer code, on the match timeout: each distinct
    // value takes an entry, and a miss re-parses the pattern. There, halve budget - 1 ms, what is left after under
    // 1 ms of evaluation, until it fits in the whole milliseconds left. Older runtimes don't key on the timeout.
    [TestingAndPrivateOnly]
    internal static int GetRegexMatchTimeoutMilliseconds(int budgetMilliseconds, int remainingMilliseconds)
    {
#if NET6_0_OR_GREATER
        var timeout = budgetMilliseconds - 1;
        while (timeout > 1 && timeout > remainingMilliseconds)
        {
            timeout /= 2;
        }

        return Math.Max(1, timeout);
#else
        return Math.Max(1, remainingMilliseconds);
#endif
    }

    private static long ToStopwatchTicks(int milliseconds)
    {
        if (milliseconds <= 0)
        {
            return 0;
        }

        return (long)(milliseconds * StopwatchTicksPerMillisecond);
    }

    [DoesNotReturn]
    private static void ThrowTimedOut()
    {
        throw new EvaluationTimeBudgetExceededException();
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal void ThrowIfExceeded()
    {
        if (_state != EvaluationBudgetState.Running)
        {
            MarkTimedOutAndThrow();
        }

        if (--_operationsUntilTimeCheck > 0)
        {
            return;
        }

        ThrowIfTimeExceeded();
    }

    internal void ThrowIfExceededImmediately()
    {
        ThrowIfTimeExceeded();
    }

    internal void Pause()
    {
        if (_state != EvaluationBudgetState.Running)
        {
            return;
        }

        _deadlineOrRemainingStopwatchTicks -= Stopwatch.GetTimestamp();
        _state = EvaluationBudgetState.Paused;
    }

    internal void Resume()
    {
        if (_state != EvaluationBudgetState.Paused)
        {
            return;
        }

        var remainingStopwatchTicks = _deadlineOrRemainingStopwatchTicks;
        var now = Stopwatch.GetTimestamp();
        _deadlineOrRemainingStopwatchTicks =
            remainingStopwatchTicks <= 0
                ? now
                : long.MaxValue - now <= remainingStopwatchTicks
                    ? long.MaxValue
                    : now + remainingStopwatchTicks;
        _state = EvaluationBudgetState.Running;
    }

    internal TimeSpan GetRegexMatchTimeout()
    {
        ThrowIfTimeExceeded();

        var remainingStopwatchTicks = _deadlineOrRemainingStopwatchTicks - Stopwatch.GetTimestamp();
        if (remainingStopwatchTicks <= 0)
        {
            MarkTimedOutAndThrow();
        }

        var remainingMilliseconds = (int)(remainingStopwatchTicks / StopwatchTicksPerMillisecond);
        return TimeSpan.FromMilliseconds(GetRegexMatchTimeoutMilliseconds(_budgetMilliseconds, remainingMilliseconds));
    }

    internal void MarkTimedOut()
    {
        _state = EvaluationBudgetState.TimedOut;
    }

    internal void ClearRuntimeRedaction()
    {
        _hasRuntimeRedaction = false;
    }

    internal bool TakeRuntimeRedaction()
    {
        if (!_hasRuntimeRedaction)
        {
            return false;
        }

        _hasRuntimeRedaction = false;
        return true;
    }

    internal bool TakeSkippedItem()
    {
        if (!_hasSkippedItem)
        {
            return false;
        }

        _hasSkippedItem = false;
        return true;
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private void ThrowIfTimeExceeded()
    {
        if (_state != EvaluationBudgetState.Running)
        {
            MarkTimedOutAndThrow();
        }

        _operationsUntilTimeCheck = OperationsBeforeTimeCheck;
        if (Stopwatch.GetTimestamp() >= _deadlineOrRemainingStopwatchTicks)
        {
            MarkTimedOutAndThrow();
        }
    }

    [DoesNotReturn]
    private void MarkTimedOutAndThrow()
    {
        _state = EvaluationBudgetState.TimedOut;
        ThrowTimedOut();
    }
}
