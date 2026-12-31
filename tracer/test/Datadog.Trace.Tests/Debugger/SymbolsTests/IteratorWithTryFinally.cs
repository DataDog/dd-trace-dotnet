// <copyright file="IteratorWithTryFinally.cs" company="Datadog">
// Unless explicitly stated otherwise all files in this repository are licensed under the Apache 2 License.
// This product includes software developed at Datadog (https://www.datadoghq.com/). Copyright 2017 Datadog, Inc.
// </copyright>

using System.Collections.Generic;

namespace Datadog.Trace.Tests.Debugger.SymbolsTests.IteratorSamples;

internal class IteratorWithTryFinally
{
    private int _total;

    internal IEnumerable<int> Numbers(int max)
    {
        try
        {
            try
            {
                for (var i = 0; i < max; i++)
                {
                    yield return i;
                }
            }
            finally
            {
                _total += max;
            }
        }
        finally
        {
            _total *= 2;
        }
    }
}
