// <copyright file="TieredCompilation.cs" company="Datadog">
// Unless explicitly stated otherwise all files in this repository are licensed under the Apache 2 License.
// This product includes software developed at Datadog (https://www.datadoghq.com/). Copyright 2022 Datadog, Inc.
// </copyright>

using System;
using System.Diagnostics;
using System.Diagnostics.Tracing;
using System.Runtime.CompilerServices;
using System.Threading;
using Datadog.Trace.Annotations;

namespace Samples.Computer01
{
    internal class TieredCompilation : ScenarioBase
    {
        private const int WarmupCallCount = 60;
        private const int HotWorkIterations = 25_000_000;

        private bool _warmedUp;
        private volatile int _callerIterations = 4;
        private volatile int _workIterations;
        private long _sink;

        public override void OnProcess()
        {
            if (!_warmedUp)
            {
                WarmUpToTier1();
                _warmedUp = true;
            }

            _workIterations = HotWorkIterations;
            OuterTieredCaller();
        }

        private void WarmUpToTier1()
        {
            _workIterations = 1;

            using (var listener = new TieredCompilationEventListener())
            {
                var totalSw = Stopwatch.StartNew();

                for (var i = 0; i < WarmupCallCount; i++)
                {
                    OuterTieredCaller();
                }

                // Start the polling budget after the initial call loop so one-time tracer
                // cold-start on the first [Trace] call does not consume the Tier-1 deadline.
                // Burst 35 calls only when observed method loads advance (so a newly activated
                // InstrumentedTier CallCountingStub reaches threshold immediately) and otherwise
                // poke lightly so [Trace] spans do not starve the background Tiered JIT thread.
                var pollSw = Stopwatch.StartNew();
                var deadline = TimeSpan.FromSeconds(20);
                var lastObservedLoads = listener.OuterLoads + listener.MiddleLoads + listener.WorkerLoads;
                while (!listener.AllPromoted && pollSw.Elapsed < deadline && !IsEventSet())
                {
                    Thread.Sleep(50);

                    var currentLoads = listener.OuterLoads + listener.MiddleLoads + listener.WorkerLoads;
                    var callBatch = 2;
                    if (currentLoads != lastObservedLoads)
                    {
                        lastObservedLoads = currentLoads;
                        callBatch = 35;
                    }

                    for (var i = 0; i < callBatch && !listener.AllPromoted; i++)
                    {
                        OuterTieredCaller();
                    }
                }

                pollSw.Stop();
                totalSw.Stop();

                Console.WriteLine(
                    $"TieredCompilation warmup finished in {totalSw.ElapsedMilliseconds}ms " +
                    $"(PollMs={pollSw.ElapsedMilliseconds}, " +
                    $"OuterLoads={listener.OuterLoads} [{listener.OuterTier}], " +
                    $"MiddleLoads={listener.MiddleLoads} [{listener.MiddleTier}], " +
                    $"WorkerLoads={listener.WorkerLoads} [{listener.WorkerTier}], " +
                    $"AllPromoted={listener.AllPromoted})");
            }
        }

        [Trace(ResourceName = nameof(OuterTieredCaller))]
        [MethodImpl(MethodImplOptions.NoInlining)]
        private void OuterTieredCaller()
        {
            var steps = _callerIterations;
            long acc = 3;
            for (var i = 0; i < steps; i++)
            {
                acc = (acc * 31L) ^ i;
            }

            MiddleTieredCaller();
            Volatile.Write(ref _sink, acc ^ Volatile.Read(ref _sink));
        }

        [Trace(ResourceName = nameof(MiddleTieredCaller))]
        [MethodImpl(MethodImplOptions.NoInlining)]
        private void MiddleTieredCaller()
        {
            var steps = _callerIterations;
            long acc = 5;
            for (var i = 0; i < steps; i++)
            {
                acc = (acc * 29L) ^ i;
            }

            HotTier1Worker();
            Volatile.Write(ref _sink, acc ^ Volatile.Read(ref _sink));
        }

        [Trace(ResourceName = nameof(HotTier1Worker))]
        [MethodImpl(MethodImplOptions.NoInlining)]
        private void HotTier1Worker()
        {
            var iterations = _workIterations;
            long acc = 1;
            for (var i = 0; i < iterations; i++)
            {
                acc = (acc * 31L) ^ i;
            }

            Volatile.Write(ref _sink, acc);
        }

        private sealed class TieredCompilationEventListener : EventListener
        {
            private const EventKeywords JitKeyword = (EventKeywords)0x10;
            private const int MethodFlagsJitOptimizationTierShift = 7;
            private const uint MethodFlagsJitOptimizationTierMask = 0x7u;

            private int _outerLoads;
            private int _middleLoads;
            private int _workerLoads;
            private int _outerTier;
            private int _middleTier;
            private int _workerTier;
            private int _outerPromoted;
            private int _middlePromoted;
            private int _workerPromoted;

            // Matches CoreCLR PrepareCodeConfig::JitOptimizationTier packed in MethodLoadVerbose MethodFlags bits 7..9.
            internal enum JitOptimizationTier : int
            {
                Unknown = 0,
                MinOptJitted = 1,
                Optimized = 2,
                QuickJitted = 3,
                OptimizedTier1 = 4,
                OptimizedTier1OSR = 5,
                InstrumentedTier = 6,
                InstrumentedTierOptimized = 7,
            }

            public int OuterLoads => Volatile.Read(ref _outerLoads);

            public int MiddleLoads => Volatile.Read(ref _middleLoads);

            public int WorkerLoads => Volatile.Read(ref _workerLoads);

            public JitOptimizationTier OuterTier => (JitOptimizationTier)Volatile.Read(ref _outerTier);

            public JitOptimizationTier MiddleTier => (JitOptimizationTier)Volatile.Read(ref _middleTier);

            public JitOptimizationTier WorkerTier => (JitOptimizationTier)Volatile.Read(ref _workerTier);

            public bool AllPromoted =>
                Volatile.Read(ref _outerPromoted) != 0 &&
                Volatile.Read(ref _middlePromoted) != 0 &&
                Volatile.Read(ref _workerPromoted) != 0;

            protected override void OnEventSourceCreated(EventSource eventSource)
            {
                if (eventSource.Name == "Microsoft-Windows-DotNETRuntime")
                {
                    EnableEvents(eventSource, EventLevel.Verbose, JitKeyword);
                }
            }

            protected override void OnEventWritten(EventWrittenEventArgs eventData)
            {
                if (eventData.EventName == null ||
                    !eventData.EventName.StartsWith("MethodLoadVerbose", StringComparison.Ordinal) ||
                    eventData.PayloadNames == null ||
                    eventData.Payload == null)
                {
                    return;
                }

                string methodName = null;
                uint methodFlags = 0;
                for (var i = 0; i < eventData.PayloadNames.Count && i < eventData.Payload.Count; i++)
                {
                    var name = eventData.PayloadNames[i];
                    if (name == "MethodName")
                    {
                        methodName = eventData.Payload[i] as string;
                    }
                    else if (name == "MethodFlags" && eventData.Payload[i] != null)
                    {
                        methodFlags = Convert.ToUInt32(eventData.Payload[i]);
                    }
                }

                var tier = (JitOptimizationTier)((methodFlags >> MethodFlagsJitOptimizationTierShift) & MethodFlagsJitOptimizationTierMask);
                var isTier1 = IsTier1(tier);

                if (methodName == nameof(OuterTieredCaller))
                {
                    Interlocked.Increment(ref _outerLoads);
                    Volatile.Write(ref _outerTier, (int)tier);
                    if (isTier1)
                    {
                        Volatile.Write(ref _outerPromoted, 1);
                    }
                }
                else if (methodName == nameof(MiddleTieredCaller))
                {
                    Interlocked.Increment(ref _middleLoads);
                    Volatile.Write(ref _middleTier, (int)tier);
                    if (isTier1)
                    {
                        Volatile.Write(ref _middlePromoted, 1);
                    }
                }
                else if (methodName == nameof(HotTier1Worker))
                {
                    Interlocked.Increment(ref _workerLoads);
                    Volatile.Write(ref _workerTier, (int)tier);
                    if (isTier1)
                    {
                        Volatile.Write(ref _workerPromoted, 1);
                    }
                }
            }

            private static bool IsTier1(JitOptimizationTier tier)
            {
                return tier == JitOptimizationTier.OptimizedTier1 ||
                       tier == JitOptimizationTier.OptimizedTier1OSR ||
                       tier == JitOptimizationTier.InstrumentedTierOptimized;
            }
        }
    }
}
