using System;

namespace Samples.Probes.TestRuns
{
    [AttributeUsage(AttributeTargets.Method | AttributeTargets.Constructor, AllowMultiple = true)]
    public class SpanOnMethodProbeTestDataAttribute : MethodProbeTestDataAttribute
    {
        public SpanOnMethodProbeTestDataAttribute(bool skip = false, int phase = 1, bool unlisted = false) :
            base(skip: skip, phase: phase, unlisted: unlisted)
        {

        }
    }
}
