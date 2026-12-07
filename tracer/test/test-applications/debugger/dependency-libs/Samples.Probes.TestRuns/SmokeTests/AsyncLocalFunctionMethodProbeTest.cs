using System;
using System.Runtime.CompilerServices;
using System.Threading.Tasks;

namespace Samples.Probes.TestRuns.SmokeTests
{
    // A method probe on an async local function, targeted by its source name, instruments its state machine
    public class AsyncLocalFunctionMethodProbeTest : IAsyncRun
    {
        [MethodImpl(MethodImplOptions.NoInlining)]
        public async Task RunAsync()
        {
            Console.WriteLine(await FetchAsync(nameof(RunAsync)));

            [MethodImpl(MethodImplOptions.NoInlining)]
            [LogMethodProbeTestData]
            static async Task<string> FetchAsync(string input)
            {
                await Task.Delay(20);
                return input + "." + nameof(FetchAsync);
            }
        }
    }
}
