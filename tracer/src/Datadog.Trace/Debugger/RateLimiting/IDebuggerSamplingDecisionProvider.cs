// <copyright file="IDebuggerSamplingDecisionProvider.cs" company="Datadog">
// Unless explicitly stated otherwise all files in this repository are licensed under the Apache 2 License.
// This product includes software developed at Datadog (https://www.datadoghq.com/). Copyright 2017 Datadog, Inc.
// </copyright>

#nullable enable

namespace Datadog.Trace.Debugger.RateLimiting
{
    internal enum DebuggerSamplingDecision
    {
        Undecided,
        Keep,
        DropGlobal,
        DropProbe,

        /// <summary>
        /// A later firing in a trace that an earlier firing dropped.
        /// </summary>
        DropTrace
    }

    internal interface IDebuggerSamplingDecisionProvider
    {
        DebuggerSamplingDecision Sample();

        void CountLaterSnapshot();
    }
}
