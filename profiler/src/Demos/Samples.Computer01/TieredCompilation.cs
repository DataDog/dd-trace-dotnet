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

        private static readonly TimeSpan WarmupTimeout = TimeSpan.FromSeconds(20);
        private static readonly TimeSpan SamplingDuration = TimeSpan.FromSeconds(6);

        private Stopwatch _sampling;
        private volatile int _callerIterations = 4;
        private volatile int _workIterations;
        private long _sink;

        public override void OnProcess()
        {
            if (_sampling == null)
            {
                if (!WarmUpToTier1())
                {
                    return;
                }

                _workIterations = HotWorkIterations;
                RunAfterTier1Promotion();
                _sampling = Stopwatch.StartNew();
                return;
            }

            RunAfterTier1Promotion();
            if (_sampling.IsRunning && _sampling.Elapsed >= SamplingDuration)
            {
                _sampling.Stop();
                Console.WriteLine($"TieredCompilation post-promotion sampling completed after {_sampling.ElapsedMilliseconds}ms");
            }
        }

        private bool WarmUpToTier1()
        {
            _workIterations = 1;

            using (var listener = new TieredCompilationEventListener())
            {
                for (var i = 0; i < WarmupCallCount && !listener.AllPromoted && !IsEventSet(); i++)
                {
                    OuterTieredCaller();
                }

                // Start the polling budget after the initial call loop so one-time tracer
                // cold-start on the first [Trace] call does not consume the Tier-1 deadline.
                // Burst 35 calls only when observed method loads advance (so a newly activated
                // InstrumentedTier CallCountingStub reaches threshold immediately) and otherwise
                // poke lightly so [Trace] spans do not starve the background Tiered JIT thread.
                var pollSw = Stopwatch.StartNew();
                var lastObservedLoads = listener.TotalLoads;
                while (!listener.AllPromoted && pollSw.Elapsed < WarmupTimeout && !IsEventSet())
                {
                    Thread.Sleep(50);

                    var currentLoads = listener.TotalLoads;
                    var callBatch = 2;
                    if (currentLoads != lastObservedLoads)
                    {
                        lastObservedLoads = currentLoads;
                        callBatch = 35;
                    }

                    for (var i = 0; i < callBatch && !listener.AllPromoted && pollSw.Elapsed < WarmupTimeout && !IsEventSet(); i++)
                    {
                        OuterTieredCaller();
                    }
                }

                var (outer, middle, worker) = listener.GetSnapshot();
                var allPromoted = outer.Promoted && middle.Promoted && worker.Promoted;
                var diagnostic =
                    $"elapsed={listener.ElapsedMilliseconds}ms, poll={pollSw.ElapsedMilliseconds}ms, " +
                    $"OuterTieredCaller={outer}, MiddleTieredCaller={middle}, HotTier1Worker={worker}, AllPromoted={allPromoted}";

                if (IsEventSet())
                {
                    Console.WriteLine($"TieredCompilation stopped before post-promotion sampling: {diagnostic}");
                    return false;
                }

                if (!allPromoted)
                {
                    throw new TimeoutException($"TieredCompilation timed out waiting for Tier 1: {diagnostic}");
                }

                Console.WriteLine($"TieredCompilation warmup finished: {diagnostic}");
                return true;
            }
        }

        [MethodImpl(MethodImplOptions.NoInlining)]
        private void RunAfterTier1Promotion()
        {
            OuterTieredCaller();
            // Keep this frame on the sampled stack even if the JIT considers a tail call.
            Volatile.Write(ref _sink, Volatile.Read(ref _sink));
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

            private readonly object _gate = new object();
            private readonly Stopwatch _clock = Stopwatch.StartNew();
            private MethodLoad _outer;
            private MethodLoad _middle;
            private MethodLoad _worker;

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

            public long ElapsedMilliseconds => _clock.ElapsedMilliseconds;

            public int TotalLoads
            {
                get
                {
                    lock (_gate)
                    {
                        return _outer.Count + _middle.Count + _worker.Count;
                    }
                }
            }

            public bool AllPromoted
            {
                get
                {
                    lock (_gate)
                    {
                        return _outer.Promoted && _middle.Promoted && _worker.Promoted;
                    }
                }
            }

            public (MethodLoad Outer, MethodLoad Middle, MethodLoad Worker) GetSnapshot()
            {
                lock (_gate)
                {
                    return (_outer, _middle, _worker);
                }
            }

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

                if (methodName != nameof(OuterTieredCaller) &&
                    methodName != nameof(MiddleTieredCaller) &&
                    methodName != nameof(HotTier1Worker))
                {
                    return;
                }

                var tier = (JitOptimizationTier)((methodFlags >> MethodFlagsJitOptimizationTierShift) & MethodFlagsJitOptimizationTierMask);
                lock (_gate)
                {
                    switch (methodName)
                    {
                        case nameof(OuterTieredCaller):
                            _outer.Record(tier, ElapsedMilliseconds);
                            break;
                        case nameof(MiddleTieredCaller):
                            _middle.Record(tier, ElapsedMilliseconds);
                            break;
                        case nameof(HotTier1Worker):
                            _worker.Record(tier, ElapsedMilliseconds);
                            break;
                    }
                }
            }

            public struct MethodLoad
            {
                private JitOptimizationTier _tier;
                private long _observedAtMs;

                public int Count { get; private set; }

                public bool Promoted { get; private set; }

                public void Record(JitOptimizationTier tier, long elapsedMs)
                {
                    Count++;
                    _tier = tier;
                    _observedAtMs = elapsedMs;
                    Promoted |= tier == JitOptimizationTier.OptimizedTier1 ||
                                tier == JitOptimizationTier.OptimizedTier1OSR ||
                                tier == JitOptimizationTier.InstrumentedTierOptimized;
                }

                public override string ToString() =>
                    Count == 0 ? "no loads observed" : $"{_tier} at {_observedAtMs}ms ({Count} loads, promoted={Promoted})";
            }
        }
    }
}
