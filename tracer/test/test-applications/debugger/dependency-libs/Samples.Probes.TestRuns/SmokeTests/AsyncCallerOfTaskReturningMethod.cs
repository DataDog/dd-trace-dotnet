using System.Runtime.CompilerServices;
using System.Threading.Tasks;

namespace Samples.Probes.TestRuns.SmokeTests
{
    [LogLineProbeTestData(lineNumber: 22)]
    public class AsyncCallerOfTaskReturningMethod : IAsyncRun
    {
        [MethodImpl(MethodImplOptions.NoInlining)]
        public async Task RunAsync()
        {
            await Method(nameof(RunAsync));
        }

        // Not async itself: on .NET 11 a runtime-async caller runs the variant the JIT compiles from this
        // (instrumented) IL with the returned task awaited. No snapshot capture, because the task's fields
        // differ between runtimes.
        [MethodImpl(MethodImplOptions.NoInlining)]
        [LogMethodProbeTestData(captureSnapshot: false)]
        public Task<string> Method(string input)
        {
            return Task.FromResult(input + "." + nameof(Method));
        }
    }
}
