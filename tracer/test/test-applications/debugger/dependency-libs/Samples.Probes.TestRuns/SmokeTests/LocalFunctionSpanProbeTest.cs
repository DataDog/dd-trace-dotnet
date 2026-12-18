using System;
using System.Runtime.CompilerServices;

namespace Samples.Probes.TestRuns.SmokeTests
{
    // A span probe on a local function, targeted by its source name, names the span resource with that name
    public class LocalFunctionSpanProbeTest : IRun
    {
        [MethodImpl(MethodImplOptions.NoInlining)]
        public void Run()
        {
            Console.WriteLine(Compute("input"));

            [MethodImpl(MethodImplOptions.NoInlining)]
            [SpanOnMethodProbeTestData]
            static string Compute(string input) => input + "." + nameof(Compute);
        }
    }
}
