using System.Runtime.CompilerServices;

namespace Samples.Probes.TestRuns.SmokeTests
{
    /// <summary>
    /// Only one span probe per method is supported: one of these probes emits, the other reports an error.
    /// </summary>
    public class TwoSpanProbesOnSameMethodTest : IRun
    {
        [MethodImpl(MethodImplOptions.NoInlining)]
        public void Run()
        {
            Method(21);
        }

        [MethodImpl(MethodImplOptions.NoInlining)]
        [SpanOnMethodProbeTestData(unlisted: true)]
        [SpanOnMethodProbeTestData(unlisted: true)]
        internal int Method(int value)
        {
            return value * 2;
        }
    }
}
