// <copyright file="FakeStackTrace.cs" company="Datadog">
// Unless explicitly stated otherwise all files in this repository are licensed under the Apache 2 License.
// This product includes software developed at Datadog (https://www.datadoghq.com/). Copyright 2017 Datadog, Inc.
// </copyright>

#nullable enable

using System.Diagnostics;

namespace Datadog.Trace.Security.Unit.Tests.IAST;

internal sealed class FakeStackTrace(params StackFrame[] frames) : StackTrace
{
    public override int FrameCount => frames.Length;

    public override StackFrame[] GetFrames() => frames;
}
