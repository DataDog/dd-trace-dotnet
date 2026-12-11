using System.Runtime.CompilerServices;
using System.Threading.Tasks;

namespace Samples.Probes.TestRuns.SmokeTests
{
    /// <summary>
    /// The first run leaves a call to <see cref="Method"/> suspended; the second releases it and makes a new call.
    /// A span probe installed between the runs should give a span to the new call only.
    /// </summary>
    public class AsyncSpanProbeInstalledMidCallTest : IAsyncRun
    {
        private TaskCompletionSource<bool> _releaseRunningCall;
        private Task<int> _runningCall;

        [MethodImpl(MethodImplOptions.NoInlining)]
        public async Task RunAsync()
        {
            if (_runningCall == null)
            {
                _releaseRunningCall = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
                _runningCall = Method(_releaseRunningCall.Task);
                return;
            }

            _releaseRunningCall.SetResult(true);
            await _runningCall;

            var releaseNewCall = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            var newCall = Method(releaseNewCall.Task);
            releaseNewCall.SetResult(true);
            await newCall;
        }

        [MethodImpl(MethodImplOptions.NoInlining)]
        [SpanOnMethodProbeTestData(unlisted: true)]
        internal async Task<int> Method(Task<bool> released)
        {
            var value = await released ? 1 : 0;
            return value + 41;
        }
    }
}
