using System;
using System.Runtime.CompilerServices;

namespace Samples.Probes.TestRuns.SmokeTests
{
    // In optimized builds, the loop body is the first IL instruction, so the loop branches back to the start of the method.
    internal class LoopAtMethodStartTest : IRun
    {
        public void Run()
        {
            LoopInTry(3);
            Loop(3);
        }

        [MethodImpl(MethodImplOptions.NoInlining)]
        [LogMethodProbeTestData]
        private int LoopInTry(int count)
        {
            try
            {
                do
                {
                    count--;
                }
                while (count > 0);
            }
            catch (InvalidOperationException)
            {
                return -1;
            }

            return count;
        }

        [MethodImpl(MethodImplOptions.NoInlining)]
        [LogMethodProbeTestData]
        private int Loop(int count)
        {
            do
            {
                count--;
            }
            while (count > 0);

            return count;
        }
    }
}
