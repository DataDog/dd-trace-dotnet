// <copyright file="ExceptionSnapshotCreator.cs" company="Datadog">
// Unless explicitly stated otherwise all files in this repository are licensed under the Apache 2 License.
// This product includes software developed at Datadog (https://www.datadoghq.com/). Copyright 2017 Datadog, Inc.
// </copyright>

using Datadog.Trace.Debugger.Snapshots;

#nullable enable
namespace Datadog.Trace.Debugger.ExceptionAutoInstrumentation
{
    internal sealed class ExceptionSnapshotCreator : IDebuggerSnapshotCreator
    {
        public ExceptionSnapshotCreator(ExceptionProbeProcessor[] processors, string probeId, ShadowStackTree shadowStack)
        {
            Processors = processors;
            ProbeId = probeId;
            ShadowStack = shadowStack;
        }

        public string ProbeId { get; }

        public ExceptionProbeProcessor[] Processors { get; }

        // The tree the method entered on; its exit is recorded there too.
        public ShadowStackTree ShadowStack { get; }

        public int EnterHash { get; set; }

        public int LeaveHash { get; set; }

        public TrackedStackFrameNode? TrackedStackFrameNode { get; set; }
    }
}
