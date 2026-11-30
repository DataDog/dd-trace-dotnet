// <copyright file="ITraceProcessor.cs" company="Datadog">
// Unless explicitly stated otherwise all files in this repository are licensed under the Apache 2 License.
// This product includes software developed at Datadog (https://www.datadoghq.com/). Copyright 2017 Datadog, Inc.
// </copyright>
#nullable enable

using System;
using Datadog.Trace.Agent;

namespace Datadog.Trace.Processors
{
    internal interface ITraceProcessor
    {
        SpanCollection Process(in SpanCollection trace);

        TraceSpan? Process(TraceSpan span);

        ITagProcessor? GetTagProcessor();
    }
}
