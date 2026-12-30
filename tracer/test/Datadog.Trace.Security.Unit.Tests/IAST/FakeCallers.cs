// <copyright file="FakeCallers.cs" company="Datadog">
// Unless explicitly stated otherwise all files in this repository are licensed under the Apache 2 License.
// This product includes software developed at Datadog (https://www.datadoghq.com/). Copyright 2017 Datadog, Inc.
// </copyright>

#nullable enable

namespace Datadog.Trace.Security.Unit.Tests.IAST;

/// <summary>
/// Methods for <see cref="FakeStackFrame"/> to point at. Whether a frame has debug info depends on the line
/// the fake frame is given, the names only make the tests read better.
/// </summary>
internal static class FakeCallers
{
    internal sealed class NoPdbCaller
    {
        public void Call()
        {
        }
    }

    internal sealed class PdbCaller
    {
        public void Call()
        {
        }
    }

    internal sealed class OtherPdbCaller
    {
        public void Call()
        {
        }
    }
}
