// <copyright file="CollectibleAssemblyLoad.cs" company="Datadog">
// Unless explicitly stated otherwise all files in this repository are licensed under the Apache 2 License.
// This product includes software developed at Datadog (https://www.datadoghq.com/). Copyright 2022 Datadog, Inc.
// </copyright>

#if NETCOREAPP
using System;
using System.Reflection;
using System.Reflection.Emit;
using System.Runtime.CompilerServices;
using System.Threading;

namespace Samples.Computer01
{
    internal class CollectibleAssemblyLoad : ScenarioBase
    {
        private const int CpuWorkIterations = 30_000_000;
        private int _cycle;
        private long _sink;

        public override void OnProcess()
        {
            var cycle = ++_cycle;
            var weakRef = ExecuteCollectibleCycle(cycle);

            for (var attempt = 0; attempt < 20 && weakRef.IsAlive; attempt++)
            {
                GC.Collect();
                GC.WaitForPendingFinalizers();
                GC.Collect();
            }

            Console.WriteLine($"CollectibleAssemblyLoad cycle {cycle}: collected={!weakRef.IsAlive}");
        }

        [MethodImpl(MethodImplOptions.NoInlining)]
        private WeakReference ExecuteCollectibleCycle(int cycle)
        {
            var assemblyName = new AssemblyName($"CollectibleWorkload_{cycle}");
            var assemblyBuilder = AssemblyBuilder.DefineDynamicAssembly(assemblyName, AssemblyBuilderAccess.RunAndCollect);
            var moduleBuilder = assemblyBuilder.DefineDynamicModule("CollectibleWorkload");
            var typeBuilder = moduleBuilder.DefineType(
                "Samples.Computer01.CollectibleWorkloadType",
                TypeAttributes.Public | TypeAttributes.Class);

            var methodBuilder = typeBuilder.DefineMethod(
                "RunCollectibleCpuWork",
                MethodAttributes.Public | MethodAttributes.Static,
                typeof(long),
                new[] { typeof(int) });

            var il = methodBuilder.GetILGenerator();
            il.DeclareLocal(typeof(long)); // local 0: acc
            il.DeclareLocal(typeof(int));  // local 1: i

            var loopStart = il.DefineLabel();
            var loopCond = il.DefineLabel();

            // long acc = 1;
            il.Emit(OpCodes.Ldc_I8, 1L);
            il.Emit(OpCodes.Stloc_0);

            // int i = 0;
            il.Emit(OpCodes.Ldc_I4_0);
            il.Emit(OpCodes.Stloc_1);
            il.Emit(OpCodes.Br_S, loopCond);

            // loop body: acc = (acc * 31L) ^ (long)i; i++;
            il.MarkLabel(loopStart);
            il.Emit(OpCodes.Ldloc_0);
            il.Emit(OpCodes.Ldc_I8, 31L);
            il.Emit(OpCodes.Mul);
            il.Emit(OpCodes.Ldloc_1);
            il.Emit(OpCodes.Conv_I8);
            il.Emit(OpCodes.Xor);
            il.Emit(OpCodes.Stloc_0);

            il.Emit(OpCodes.Ldloc_1);
            il.Emit(OpCodes.Ldc_I4_1);
            il.Emit(OpCodes.Add);
            il.Emit(OpCodes.Stloc_1);

            // loop condition: i < iterations
            il.MarkLabel(loopCond);
            il.Emit(OpCodes.Ldloc_1);
            il.Emit(OpCodes.Ldarg_0);
            il.Emit(OpCodes.Blt_S, loopStart);

            il.Emit(OpCodes.Ldloc_0);
            il.Emit(OpCodes.Ret);

            var createdType = typeBuilder.CreateTypeInfo().AsType();
            var method = createdType.GetMethod("RunCollectibleCpuWork", BindingFlags.Public | BindingFlags.Static);
            var work = (Func<int, long>)Delegate.CreateDelegate(typeof(Func<int, long>), method);

            // Warm up to exercise tiered compilation inside a collectible assembly as well,
            // then burn CPU so the profiler samples the collectible frames.
            long acc = 0;
            for (var i = 0; i < 40; i++)
            {
                acc ^= work(1);
            }

            for (var i = 0; i < 4 && !IsEventSet(); i++)
            {
                acc ^= work(CpuWorkIterations);
            }

            Volatile.Write(ref _sink, acc);

            return new WeakReference(assemblyBuilder, trackResurrection: true);
        }
    }
}
#endif
