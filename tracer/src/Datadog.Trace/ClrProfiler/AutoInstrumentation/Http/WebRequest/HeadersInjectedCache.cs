// <copyright file="HeadersInjectedCache.cs" company="Datadog">
// Unless explicitly stated otherwise all files in this repository are licensed under the Apache 2 License.
// This product includes software developed at Datadog (https://www.datadoghq.com/). Copyright 2017 Datadog, Inc.
// </copyright>

#nullable enable

#if NET6_0_OR_GREATER
using System;
using System.Threading;
#endif
using System.Net;
using System.Runtime.CompilerServices;

namespace Datadog.Trace.ClrProfiler.AutoInstrumentation.Http.WebRequest;

internal static class HeadersInjectedCache
{
    private static readonly object InjectedValue = new();
    private static readonly ConditionalWeakTable<WebHeaderCollection, object> Cache = new();

    public static void SetInjectedHeaders(WebHeaderCollection headers)
    {
#if NETCOREAPP3_1_OR_GREATER
        Cache.AddOrUpdate(headers, InjectedValue);
#else
        Cache.GetValue(headers, _ => InjectedValue);
#endif
    }

    public static bool TryGetInjectedHeaders(WebHeaderCollection headers)
    {
        return Cache.TryGetValue(headers, out _);
    }

#if NET6_0_OR_GREATER
    public static bool HasUnbufferedRequest(WebHeaderCollection headers)
    {
        return Cache.TryGetValue(headers, out var value) && value is UnbufferedRequestState;
    }

    public static bool TrySetUnbufferedRequest(WebHeaderCollection headers, DateTimeOffset startTime, out UnbufferedRequestState? createdState)
    {
        if (Cache.TryGetValue(headers, out var existing) && existing is UnbufferedRequestState)
        {
            createdState = null;
            return false;
        }

        var state = new UnbufferedRequestState(startTime);
        Cache.AddOrUpdate(headers, state);
        createdState = state;
        return true;
    }

    public static bool TryTakeUnbufferedRequestStartTime(WebHeaderCollection headers, out DateTimeOffset startTime)
    {
        if (Cache.TryGetValue(headers, out var value)
         && value is UnbufferedRequestState state
         && state.TryConsume(out startTime))
        {
            return true;
        }

        startTime = default;
        return false;
    }

    public static void ClearUnbufferedRequest(WebHeaderCollection headers, UnbufferedRequestState expectedState)
    {
        if (Cache.TryGetValue(headers, out var value) && ReferenceEquals(value, expectedState))
        {
            expectedState.TryConsume(out _);
            Cache.AddOrUpdate(headers, InjectedValue);
        }
    }

    internal sealed class UnbufferedRequestState
    {
        private int _consumed;

        public UnbufferedRequestState(DateTimeOffset startTime)
        {
            StartTime = startTime;
        }

        private DateTimeOffset StartTime { get; }

        public bool TryConsume(out DateTimeOffset startTime)
        {
            if (Interlocked.Exchange(ref _consumed, 1) == 0)
            {
                startTime = StartTime;
                return true;
            }

            startTime = default;
            return false;
        }
    }
#endif
}
