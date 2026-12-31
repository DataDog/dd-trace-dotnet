// <copyright file="OutgoingMessageParents.cs" company="Datadog">
// Unless explicitly stated otherwise all files in this repository are licensed under the Apache 2 License.
// This product includes software developed at Datadog (https://www.datadoghq.com/). Copyright 2017 Datadog, Inc.
// </copyright>

#nullable enable

using System.Runtime.CompilerServices;
using Datadog.Trace.DataStreamsMonitoring;

namespace Datadog.Trace.ClrProfiler.AutoInstrumentation.AWS.Shared;

internal static class OutgoingMessageParents
{
    private static readonly ConditionalWeakTable<object, CapturedParentHolder> Parents = new();

    internal static void Capture(object? message, DataStreamsManager? dataStreamsManager)
    {
        if (message is not null && dataStreamsManager is { IsEnabled: true, HasConsumed: true })
        {
            Parents.GetOrCreateValue(message).Captured = new CapturedParent(dataStreamsManager.CurrentConsumePathway);
        }
    }

    internal static bool TryGetParent(object? message, out PathwayContext? parent)
    {
        if (message is not null && Parents.TryGetValue(message, out var holder) && holder.Captured is { } captured)
        {
            parent = captured.Pathway;
            return true;
        }

        parent = null;
        return false;
    }

    private sealed class CapturedParentHolder
    {
        public CapturedParent? Captured { get; set; }
    }

    private sealed class CapturedParent
    {
        public CapturedParent(PathwayContext? pathway)
        {
            Pathway = pathway;
        }

        public PathwayContext? Pathway { get; }
    }
}
