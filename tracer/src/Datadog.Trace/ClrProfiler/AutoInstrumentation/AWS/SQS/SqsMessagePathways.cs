// <copyright file="SqsMessagePathways.cs" company="Datadog">
// Unless explicitly stated otherwise all files in this repository are licensed under the Apache 2 License.
// This product includes software developed at Datadog (https://www.datadoghq.com/). Copyright 2017 Datadog, Inc.
// </copyright>

#nullable enable

using System.Runtime.CompilerServices;
using Datadog.Trace.DataStreamsMonitoring;

namespace Datadog.Trace.ClrProfiler.AutoInstrumentation.AWS.SQS;

internal static class SqsMessagePathways
{
    private static readonly ConditionalWeakTable<object, ConsumedPathway> Pathways = new();

    internal static void Remember(object message, PathwayContext pathway)
    {
        Pathways.Remove(message);
        Pathways.Add(message, new ConsumedPathway(pathway));
    }

    internal static void Resume(object? message, DataStreamsManager? dataStreamsManager)
    {
        if (message is not null
         && dataStreamsManager is { IsEnabled: true }
         && Pathways.TryGetValue(message, out var consumed))
        {
            dataStreamsManager.ResumeConsumePathway(consumed.Pathway);
        }
    }

    private sealed class ConsumedPathway
    {
        public ConsumedPathway(PathwayContext pathway)
        {
            Pathway = pathway;
        }

        public PathwayContext Pathway { get; }
    }
}
