using System.Runtime.CompilerServices;
using System.Threading.Tasks;

namespace Samples.Probes.TestRuns.SmokeTests
{
    [LogLineProbeTestData(lineNumber: 30)]
    [LogLineProbeTestData(lineNumber: 32)]
    public class AsyncRefLocalBeforeAwait : IAsyncRun
    {
        private readonly int[] _numbers = [1, 2, 3];

        [MethodImpl(MethodImplOptions.NoInlining)]
        public async Task RunAsync()
        {
            await Method(1);
        }

        // The runtime doesn't preserve a byref local across a suspension, so the captures after the await
        // must skip `number` instead of reading it. The branch keeps `number` an IL local in optimized builds.
        [MethodImpl(MethodImplOptions.NoInlining)]
        [LogMethodProbeTestData]
        public async Task<int> Method(int index)
        {
            ref var number = ref _numbers[index];
            if (number > 0)
            {
                number += 10;
            }

            number *= 2;
            await Task.Delay(20);
            return _numbers[index];
        }
    }
}
