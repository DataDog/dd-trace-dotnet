// <copyright file="CollectibleAssemblyUnload.cs" company="Datadog">
// Unless explicitly stated otherwise all files in this repository are licensed under the Apache 2 License.
// This product includes software developed at Datadog (https://www.datadoghq.com/). Copyright 2022 Datadog, Inc.
// </copyright>

#if NETCOREAPP3_0_OR_GREATER
using System;
using System.Collections;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Runtime.Loader;
using System.Threading;

namespace Samples.Computer01
{
    // In a loop, on each thread: load an assembly into a collectible AssemblyLoadContext,
    // run code from it for a few hundred milliseconds, unload the context and check the context's weak reference.
    // The profiler then resolves instruction pointers sampled in code that is unloaded.
    // The assembly is System.Text.RegularExpressions.dll of the shared framework, a ReadyToRun image, but
    // CoreCLR does not use the ReadyToRun code of a collectible module (ReadyToRunInfo::Initialize):
    // the code that runs is JIT-compiled.
    internal class CollectibleAssemblyUnload : ScenarioBase
    {
        private const int MaxUnloadAttempts = 100;
        private const string Pattern = @"(\w+)@(\w+)\.(com|net|org)";

        // no '@': the interpreter scans the whole input
        private const string Input = "The quick brown fox jumps over the lazy dog. The quick brown fox jumps over the lazy dog.";

        private static readonly TimeSpan RunDuration = TimeSpan.FromMilliseconds(300);
        private static readonly string AssemblyPath = Path.Combine(RuntimeEnvironment.GetRuntimeDirectory(), "System.Text.RegularExpressions.dll");

        private static int _contextCount;

        public CollectibleAssemblyUnload(int nbThreads)
            : base(nbThreads)
        {
        }

        public override void OnProcess()
        {
            var context = LoadRunAndUnload();

            var sw = Stopwatch.StartNew();
            var isUnloaded = WaitForUnload(context);
            var count = Interlocked.Increment(ref _contextCount);

            Console.WriteLine(isUnloaded
                ? $"Collectible context #{count} collected in {sw.ElapsedMilliseconds} ms after List<RegexOptions>.Add"
                : $"Collectible context #{count} still alive after {MaxUnloadAttempts} garbage collections");
        }

        // Not inlined: no reference to the context or to its types must stay on the stack of the caller
        [MethodImpl(MethodImplOptions.NoInlining)]
        private static WeakReference LoadRunAndUnload()
        {
            var context = new AssemblyLoadContext(nameof(CollectibleAssemblyUnload), isCollectible: true);
            var assembly = context.LoadFromAssemblyPath(AssemblyPath);

            // List<T> is defined in CoreLib, but its value-type argument and
            // the specialized code for this list belong to the collectible context.
            var options = assembly.GetType("System.Text.RegularExpressions.RegexOptions", throwOnError: true);
            var list = (IList)Activator.CreateInstance(typeof(List<>).MakeGenericType(options));
            list.Add(Activator.CreateInstance(options));
            if (list.Count != 1 || !options.IsValueType || AssemblyLoadContext.GetLoadContext(options.Assembly) != context)
            {
                throw new InvalidOperationException("Expected a List<T> with a collectible value-type argument.");
            }

            var regexType = assembly.GetType("System.Text.RegularExpressions.Regex", throwOnError: true);
            var regex = Activator.CreateInstance(regexType, Pattern);
            var isMatch = (Func<string, bool>)Delegate.CreateDelegate(
                typeof(Func<string, bool>),
                regex,
                regexType.GetMethod("IsMatch", new[] { typeof(string) }));

            var sw = Stopwatch.StartNew();
            while (sw.Elapsed < RunDuration)
            {
                isMatch(Input);
            }

            context.Unload();
            return new WeakReference(context);
        }

        // A collected context is a workload check, not proof of native code retirement.
        private static bool WaitForUnload(WeakReference context)
        {
            for (var i = 0; context.IsAlive && i < MaxUnloadAttempts; i++)
            {
                GC.Collect();
                GC.WaitForPendingFinalizers();
            }

            return !context.IsAlive;
        }
    }
}
#endif
