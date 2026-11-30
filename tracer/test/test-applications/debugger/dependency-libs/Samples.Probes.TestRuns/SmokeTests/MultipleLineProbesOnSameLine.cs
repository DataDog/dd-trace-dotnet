using System.Runtime.CompilerServices;

namespace Samples.Probes.TestRuns.SmokeTests
{
    // Phase 1: three line probes on the same line, installed together: a plain one, one whose condition is true and one whose condition is false.
    // The line is the first line of a loop body, so it is also a branch target.
    [LogLineProbeTestData(lineNumber: 51, phase: 1, expectedNumberOfSnapshots: 3, probeId: KeptProbeId)]
    [LogLineProbeTestData(lineNumber: 51, phase: 1, expectedNumberOfSnapshots: 3, conditionJson: ConditionEvaluatesToTrueJson)]
    [LogLineProbeTestData(lineNumber: 51, phase: 1, expectedNumberOfSnapshots: 0, conditionJson: ConditionEvaluatesToFalseJson)]

    // Phase 2: the two conditional probes are removed and a new probe is added on the same line. The kept probe keeps emitting.
    [LogLineProbeTestData(lineNumber: 51, phase: 2, expectedNumberOfSnapshots: 3, probeId: KeptProbeId)]
    [LogLineProbeTestData(lineNumber: 51, phase: 2, expectedNumberOfSnapshots: 3)]

    // Phase 3: two line probes on the same line next to a method probe and a span probe on the same method.
    // The span probe starts a trace, and a probe captures only once per trace, so each line probe emits once.
    [LogLineProbeTestData(lineNumber: 51, phase: 3, expectedNumberOfSnapshots: 1, probeId: KeptProbeId)]
    [LogLineProbeTestData(lineNumber: 51, phase: 3, expectedNumberOfSnapshots: 1, conditionJson: ConditionEvaluatesToTrueJson)]
    public class MultipleLineProbesOnSameLine : IRun
    {
        private const string KeptProbeId = "6472b5e1-0001-4c7e-9a52-3d6f1c2e8a01";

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
        public void Run()
        {
            Compute(2);
        }

        [MethodImpl(MethodImplOptions.NoInlining)]
        [LogMethodProbeTestData(phase: 3)]
        [SpanOnMethodProbeTestData(phase: 3)]
        public int Compute(int num)
        {
            int a = num * 2;
            for (int i = 0; i < 3; i++)
            {
                a++;
            }

            return a;
        }
    }
}
