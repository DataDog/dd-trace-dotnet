using System.Collections.Generic;
using System.Runtime.CompilerServices;

namespace Samples.Probes.TestRuns.SmokeTests
{
    public class NestedTypeParameters : IRun
    {
        [MethodImpl(MethodImplOptions.NoInlining)]
        public void Run()
        {
            var input = new Input { Name = "Nested" };
            Method(input, [input], [input]);
        }

        [MethodImpl(MethodImplOptions.NoInlining)]
        [LogMethodProbeTestData(
            "System.String",
            [
                "Samples.Probes.TestRuns.SmokeTests.NestedTypeParameters+Input",
                "System.Collections.Generic.List`1<Samples.Probes.TestRuns.SmokeTests.NestedTypeParameters+Input>",
                "Samples.Probes.TestRuns.SmokeTests.NestedTypeParameters+Input[]"
            ])]
        public static string Method(Input input, List<Input> inputs, Input[] array)
        {
            return input.Name + inputs.Count + array.Length;
        }

        public class Input
        {
            public string Name { get; set; }
        }
    }
}
