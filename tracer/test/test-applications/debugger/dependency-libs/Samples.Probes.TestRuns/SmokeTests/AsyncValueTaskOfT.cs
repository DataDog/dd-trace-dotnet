#if NETCOREAPP3_0_OR_GREATER
using System.Runtime.CompilerServices;
using System.Threading.Tasks;

namespace Samples.Probes.TestRuns.SmokeTests
{
    [LogLineProbeTestData(lineNumber: 24)]
    public class AsyncValueTaskOfT : IAsyncRun
    {
        private readonly string _suffix = nameof(Method);

        [MethodImpl(MethodImplOptions.NoInlining)]
        public async Task RunAsync()
        {
            await Method(nameof(RunAsync));
        }

        [MethodImpl(MethodImplOptions.NoInlining)]
        [LogMethodProbeTestData]
        public async ValueTask<string> Method(string input)
        {
            var output = input + ".";
            await Task.Delay(20);
            return output + _suffix;
        }
    }
}
#endif
