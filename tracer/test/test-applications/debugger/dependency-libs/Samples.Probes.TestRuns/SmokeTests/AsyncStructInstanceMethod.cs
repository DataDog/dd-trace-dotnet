using System.Runtime.CompilerServices;
using System.Threading.Tasks;

namespace Samples.Probes.TestRuns.SmokeTests
{
    [LogLineProbeTestData(lineNumber: 33)]
    public class AsyncStructInstanceMethod : IAsyncRun
    {
        [MethodImpl(MethodImplOptions.NoInlining)]
        public async Task RunAsync()
        {
            var receiver = new StructReceiver(42, nameof(AsyncStructInstanceMethod));
            await receiver.Method(nameof(RunAsync));
        }

        internal struct StructReceiver
        {
            private int _number;
            private readonly string _name;

            public StructReceiver(int number, string name)
            {
                _number = number;
                _name = name;
            }

            [MethodImpl(MethodImplOptions.NoInlining)]
            [LogMethodProbeTestData]
            public async Task<string> Method(string input)
            {
                var output = _name + "." + input;
                await Task.Delay(20);
                return output + "." + ++_number;
            }
        }
    }
}
