using System;
using System.Runtime.CompilerServices;

namespace Samples.Probes.TestRuns.SmokeTests
{
    // Method probes target local functions by their source name, as Symbol Database shows them
    [LogLineProbeTestData(lineNumber: 62)]
    public class LocalFunctionMethodProbeTest : IRun
    {
        private readonly string _prefix = "Item";

        [MethodImpl(MethodImplOptions.NoInlining)]
        public void Run()
        {
            var suffix = "!";
            Func<string> getSuffix = () => suffix;

            Console.WriteLine(Greet("Last"));
            Console.WriteLine(Describe(2));
            Console.WriteLine(Shout("name"));
            Console.WriteLine(getSuffix());
            Console.WriteLine(Repeat("twice"));

            // A method of this type takes precedence over a local function with the same name
            Console.WriteLine(Compute("local"));
            Console.WriteLine(this.Compute(1));

            // Captures nothing: emitted as a static method of this type
            [MethodImpl(MethodImplOptions.NoInlining)]
            [LogMethodProbeTestData("System.String", ["System.String"])]
            static string Greet(string name) => "Hi " + name;

            // Shares `suffix` with a lambda: emitted as an instance method of a closure class
            [MethodImpl(MethodImplOptions.NoInlining)]
            [LogMethodProbeTestData("System.String", ["System.String"])]
            string Shout(string value) => value.ToUpperInvariant() + suffix;

            [MethodImpl(MethodImplOptions.NoInlining)]
            static int Compute(string value) => value.Length;
        }

        [MethodImpl(MethodImplOptions.NoInlining)]
        private string Describe(int count)
        {
            return Label(count);

            // Captures only `this`, in a method without lambdas: emitted as an instance method of this type
            [MethodImpl(MethodImplOptions.NoInlining)]
            [LogMethodProbeTestData("System.String", ["System.Int32"])]
            string Label(int value) => _prefix + value;
        }

        [MethodImpl(MethodImplOptions.NoInlining)]
        private static string Repeat(string value)
        {
            var times = 2;
            return Twice(value);

            // Captures `times`, which no lambda captures: gets it through a by-ref closure struct parameter
            [MethodImpl(MethodImplOptions.NoInlining)]
            [LogMethodProbeTestData("System.String", ["System.String"])]
            string Twice(string text) => text + times;
        }

        [MethodImpl(MethodImplOptions.NoInlining)]
        [LogMethodProbeTestData]
        public int Compute(int value) => value + 1;
    }
}
