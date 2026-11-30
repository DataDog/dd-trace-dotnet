using System.Runtime.CompilerServices;
using System.Threading.Tasks;

namespace Samples.Probes.TestRuns.SmokeTests
{
    // Phase 1: three line probes on the same line of an async method (inside MoveNext, after an await, in a loop), installed together:
    // a plain one, one whose condition is true and one whose condition is false.
    [LogLineProbeTestData(lineNumber: 47, phase: 1, expectedNumberOfSnapshots: 3, probeId: KeptProbeId)]
    [LogLineProbeTestData(lineNumber: 47, phase: 1, expectedNumberOfSnapshots: 3, conditionJson: ConditionEvaluatesToTrueJson)]
    [LogLineProbeTestData(lineNumber: 47, phase: 1, expectedNumberOfSnapshots: 0, conditionJson: ConditionEvaluatesToFalseJson)]

    // Phase 2: the two conditional probes are removed and a new probe is added on the same line. The kept probe keeps emitting.
    [LogLineProbeTestData(lineNumber: 47, phase: 2, expectedNumberOfSnapshots: 3, probeId: KeptProbeId)]
    [LogLineProbeTestData(lineNumber: 47, phase: 2, expectedNumberOfSnapshots: 3)]
    public class AsyncMultipleLineProbesOnSameLine : IAsyncRun
    {
        private const string KeptProbeId = "6472b5e1-0002-4c7e-9a52-3d6f1c2e8a02";

        private const string ConditionEvaluatesToTrueJson = @"{
    ""lt"": [
      {""ref"": ""num""},
      {""ref"": ""a""}
    ]
}";

        private const string ConditionEvaluatesToFalseJson = @"{
    ""gt"": [
      {""ref"": ""num""},
      {""ref"": ""a""}
    ]
}";

        [MethodImpl(MethodImplOptions.NoInlining)]
        public async Task RunAsync()
        {
            await Compute(2);
        }

        [MethodImpl(MethodImplOptions.NoInlining)]
        [LogMethodProbeTestData(phase: 1)]
        public async Task<int> Compute(int num)
        {
            int a = num * 2;
            for (int i = 0; i < 3; i++)
            {
                await Task.Yield();
                a++;
            }

            return a;
        }
    }
}
