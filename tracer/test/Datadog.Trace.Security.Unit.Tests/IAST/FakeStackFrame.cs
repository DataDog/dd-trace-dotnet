// <copyright file="FakeStackFrame.cs" company="Datadog">
// Unless explicitly stated otherwise all files in this repository are licensed under the Apache 2 License.
// This product includes software developed at Datadog (https://www.datadoghq.com/). Copyright 2017 Datadog, Inc.
// </copyright>

#nullable enable

using System.Diagnostics;
using System.Reflection;

namespace Datadog.Trace.Security.Unit.Tests.IAST;

internal sealed class FakeStackFrame(MethodBase method, int line, string? fileName = "File.cs") : StackFrame
{
    public override MethodBase GetMethod() => method;

    public override int GetFileLineNumber() => line;

    public override string? GetFileName() => line > 0 ? fileName : null;
}
