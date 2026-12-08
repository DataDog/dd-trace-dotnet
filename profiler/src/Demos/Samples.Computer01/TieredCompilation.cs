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

        private static readonly TimeSpan DemoWarmupTimeout = TimeSpan.FromSeconds(5);
        private static readonly TimeSpan TestWarmupTimeout = TimeSpan.FromSeconds(20);
        private static readonly TimeSpan SamplingDuration = TimeSpan.FromSeconds(6);

        private bool _warmedUp;
        private volatile int _callerIterations = 4;
        private volatile int _workIterations;
        private long _sink;

        public override void Run()
        {
            // Only the integration test's synchronous one-shot opts into strict promotion
            // and owns the entire sampling window. The timed demo still uses OnProcess.
            if (Environment.GetEnvironmentVariable("SAMPLES_COMPUTER01_TEST_TIERED_COMPILATION") != "1")
            {
                base.Run();
                return;
            }

            if (!WarmUpToTier1(TestWarmupTimeout))
            {
                Environment.ExitCode = 1;
                return;
            }

            _workIterations = HotWorkIterations;
            RunAfterTier1Promotion();
            var sampling = Stopwatch.StartNew();
            do
            {
                RunAfterTier1Promotion();
            }
            while (sampling.Elapsed < SamplingDuration);

            Console.WriteLine($"TieredCompilation post-promotion sampling completed after {sampling.ElapsedMilliseconds}ms");
        }

        public override void OnProcess()
        {
            if (!_warmedUp)
            {
                WarmUpToTier1(DemoWarmupTimeout);
                _warmedUp = true;
            }

            if (!IsEventSet())
            {
                _workIterations = HotWorkIterations;
                OuterTieredCaller();
            }
        }

        private bool WarmUpToTier1(TimeSpan pollBudget)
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
                // Burst only when method loads advance to help a newly activated call-counting
                // stub reach its threshold. Otherwise poke lightly to avoid competing with tiered JIT.
                var pollStarted = listener.Elapsed;
                var deadline = pollStarted + pollBudget;
                var lastObservedLoads = listener.TotalLoads;
                while (!listener.AllPromoted && listener.Elapsed < deadline && !IsEventSet())
                {
                    Thread.Sleep(50);

                    var currentLoads = listener.TotalLoads;
                    var callBatch = 2;
                    if (currentLoads != lastObservedLoads)
                    {
                        lastObservedLoads = currentLoads;
                        callBatch = 35;
                    }

                    for (var i = 0; i < callBatch && !listener.AllPromoted && listener.Elapsed < deadline && !IsEventSet(); i++)
                    {
                        OuterTieredCaller();
                    }
                }

                var (outer, middle, worker) = listener.GetSnapshot();
                var allPromoted = outer.PromotedBy(deadline) && middle.PromotedBy(deadline) && worker.PromotedBy(deadline);
                var elapsed = listener.Elapsed;
                var diagnostic =
                    $"elapsed={elapsed.TotalMilliseconds:F0}ms, poll={(elapsed - pollStarted).TotalMilliseconds:F0}ms, " +
                    $"OuterTieredCaller={outer}, MiddleTieredCaller={middle}, HotTier1Worker={worker}, AllPromoted={allPromoted}";

                if (IsEventSet())
                {
                    Console.WriteLine($"TieredCompilation warmup stopped: {diagnostic}");
                    return false;
                }

                var outcome = allPromoted ? "warmup finished" : "timed out waiting for Tier 1";
                Console.WriteLine($"TieredCompilation {outcome}: {diagnostic}");
                return allPromoted;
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

            public TimeSpan Elapsed => _clock.Elapsed;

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

                var tier = (JitOptimizationTier)((methodFlags >> MethodFlagsJitOptimizationTierShift) & MethodFlagsJitOptimizationTierMask);
                switch (methodName)
                {
                    case nameof(OuterTieredCaller):
                        Record(ref _outer, tier);
                        break;
                    case nameof(MiddleTieredCaller):
                        Record(ref _middle, tier);
                        break;
                    case nameof(HotTier1Worker):
                        Record(ref _worker, tier);
                        break;
                }
            }

            private void Record(ref MethodLoad load, JitOptimizationTier tier)
            {
                // Timestamp when this observation enters the same state read by GetSnapshot.
                lock (_gate)
                {
                    load.Record(tier, Elapsed);
                }
            }

            public struct MethodLoad
            {
                private JitOptimizationTier _tier;
                private TimeSpan _observedAt;
                private TimeSpan? _firstPromotion;

                public int Count { get; private set; }

                public bool Promoted => _firstPromotion.HasValue;

                public bool PromotedBy(TimeSpan deadline) => _firstPromotion <= deadline;

                public void Record(JitOptimizationTier tier, TimeSpan observedAt)
                {
                    Count++;
                    _tier = tier;
                    _observedAt = observedAt;
                    if (tier == JitOptimizationTier.OptimizedTier1 ||
                        tier == JitOptimizationTier.OptimizedTier1OSR ||
                        tier == JitOptimizationTier.InstrumentedTierOptimized)
                    {
                        _firstPromotion = _firstPromotion ?? observedAt;
                    }
                }

                public override string ToString() =>
                    Count == 0
                        ? "no loads observed"
                        : $"{_tier} at {_observedAt.TotalMilliseconds:F0}ms ({Count} loads, firstTier1Ms={_firstPromotion?.TotalMilliseconds.ToString("F0") ?? "not observed"})";
            }
        }
    }
}
