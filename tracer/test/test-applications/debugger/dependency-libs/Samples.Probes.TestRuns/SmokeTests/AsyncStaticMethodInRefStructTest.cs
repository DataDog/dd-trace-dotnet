using System.Runtime.CompilerServices;
using System.Threading.Tasks;

namespace Samples.Probes.TestRuns.SmokeTests
{
    [LogLineProbeTestData(24)]
    public class AsyncStaticMethodInRefStructTest : IAsyncRun
    {
        [MethodImpl(MethodImplOptions.NoInlining)]
        public async Task RunAsync()
        {
            await RefStruct.Method(nameof(RunAsync));
        }

        ref struct RefStruct
        {
            private static readonly string StaticField = nameof(RefStruct);

            [MethodImpl(MethodImplOptions.NoInlining)]
            [LogMethodProbeTestData]
            public static async Task<string> Method(string input)
            {
                await Task.Delay(20);
                return input + StaticField;
            }
        }
    }
}
