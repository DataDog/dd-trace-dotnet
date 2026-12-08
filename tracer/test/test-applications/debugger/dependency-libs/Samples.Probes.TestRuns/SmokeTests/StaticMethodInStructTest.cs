using System.Runtime.CompilerServices;

namespace Samples.Probes.TestRuns.SmokeTests
{
    [LogLineProbeTestData(30)]
    [LogLineProbeTestData(79, expectedNumberOfSnapshots: 0 /* static methods in a generic struct are not supported for now */, expectProbeStatusFailure: true)]
    public class StaticMethodInStructTest : IRun
    {
        [MethodImpl(MethodImplOptions.NoInlining)]
        public void Run()
        {
            RefStruct.StaticField = nameof(RefStruct);
            RefStruct.Method(nameof(Run));
            RefStruct.SpanMethod(nameof(Run));
            Struct.Method(nameof(Run));
            GenericClass<int>.NestedStruct.Method(nameof(Run));
            GenericClass<int>.NestedGenericStruct<long>.Method(nameof(Run), 43);
            GenericStruct<int>.Method(nameof(Run), 42);
        }

        ref struct RefStruct
        {
            // Set from Run rather than by an initializer: a type initializer would keep the probes from reading it.
            internal static string StaticField;

            [MethodImpl(MethodImplOptions.NoInlining)]
            [LogMethodProbeTestData]
            public static string Method(string input)
            {
                return input + StaticField;
            }

            [MethodImpl(MethodImplOptions.NoInlining)]
            [SpanOnMethodProbeTestData]
            public static string SpanMethod(string input)
            {
                return input + nameof(SpanMethod);
            }
        }

        struct Struct
        {
            [MethodImpl(MethodImplOptions.NoInlining)]
            [LogMethodProbeTestData]
            public static void Method(string input)
            {
            }
        }

        class GenericClass<T>
        {
            public struct NestedStruct
            {
                [MethodImpl(MethodImplOptions.NoInlining)]
                [LogMethodProbeTestData]
                public static string Method(string input)
                {
                    return input + nameof(NestedStruct);
                }
            }

            public struct NestedGenericStruct<TValue>
            {
                [MethodImpl(MethodImplOptions.NoInlining)]
                [LogMethodProbeTestData]
                public static string Method(string input, TValue value)
                {
                    return input + value;
                }
            }
        }

        struct GenericStruct<T>
        {
            [MethodImpl(MethodImplOptions.NoInlining)]
            [LogMethodProbeTestData(expectedNumberOfSnapshots: 0 /* static methods in a generic struct are not supported for now */, expectProbeStatusFailure: true)]
            public static string Method(string input, T value)
            {
                return input + value;
            }
        }
    }
}
