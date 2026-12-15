// <copyright file="IteratorWithoutHoistedLocals.cs" company="Datadog">
// Unless explicitly stated otherwise all files in this repository are licensed under the Apache 2 License.
// This product includes software developed at Datadog (https://www.datadoghq.com/). Copyright 2017 Datadog, Inc.
// </copyright>

using System.Collections.Generic;
#if NETCOREAPP3_0_OR_GREATER
using System.Threading.Tasks;
#endif

namespace Datadog.Trace.Tests.Debugger.SymbolsTests.IteratorSamples;

internal class IteratorWithoutHoistedLocals
{
    internal IEnumerable<int> Twice(int x)
    {
        yield return x;
        yield return x * 2;
    }

#if NETCOREAPP3_0_OR_GREATER
    internal async IAsyncEnumerable<int> TwiceAsync(int x)
    {
        await Task.Yield();
        yield return x;
        yield return x * 2;
    }
#endif
}
