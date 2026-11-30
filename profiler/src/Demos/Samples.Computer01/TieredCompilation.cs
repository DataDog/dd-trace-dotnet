// <copyright file="TieredCompilation.cs" company="Datadog">
// Unless explicitly stated otherwise all files in this repository are licensed under the Apache 2 License.
// This product includes software developed at Datadog (https://www.datadoghq.com/). Copyright 2022 Datadog, Inc.
// </copyright>

using System;
using System.Diagnostics;
using System.Diagnostics.Tracing;
using System.Runtime.CompilerServices;
using System.Threading;

namespace Samples.Computer01
{
    internal class TieredCompilation : ScenarioBase
    {
        private const int WarmupCallCount = 60;
        private const int HotWorkIterations = 25_000_000;
        private const int OsrWorkIterations = 150_000_000;

        private bool _warmedUp;
        private bool _osrExecuted;
        private volatile int _workIterations;
        private long _sink;

        public override void OnProcess()
        {
            if (!_warmedUp)
            {
                WarmUpToTier1();
                _warmedUp = true;
            }

            if (!_osrExecuted)
            {
                _osrExecuted = true;
                OsrOuterCaller();
            }

            _workIterations = HotWorkIterations;
            OuterTieredCaller();
        }

        private void WarmUpToTier1()
        {
            _workIterations = 1;

            using (var listener = new TieredCompilationEventListener())
            {
                var sw = Stopwatch.StartNew();

                for (var i = 0; i < WarmupCallCount; i++)
                {
                    OuterTieredCaller();
                }

                // Wait for background Tier 1 compilation to finish for the call chain.
                // Poking the chain periodically triggers call-count tiering after the runtime delay timer elapses.
                var deadline = TimeSpan.FromSeconds(3);
                while (!listener.AllPromoted && sw.Elapsed < deadline && !IsEventSet())
                {
                    Thread.Sleep(25);
                    for (var i = 0; i < 5; i++)
                    {
                        OuterTieredCaller();
                    }
                }

                Console.WriteLine(
                    $"TieredCompilation warmup finished in {sw.ElapsedMilliseconds}ms " +
                    $"(OuterLoads={listener.OuterLoads}, MiddleLoads={listener.MiddleLoads}, WorkerLoads={listener.WorkerLoads}, AllPromoted={listener.AllPromoted})");
            }
        }

        [MethodImpl(MethodImplOptions.NoInlining)]
        private void OuterTieredCaller()
        {
            MiddleTieredCaller();
        }

        [MethodImpl(MethodImplOptions.NoInlining)]
        private void MiddleTieredCaller()
        {
            HotTier1Worker();
        }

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

        [MethodImpl(MethodImplOptions.NoInlining)]
        private void OsrOuterCaller()
        {
            OsrMiddleCaller();
        }

        [MethodImpl(MethodImplOptions.NoInlining)]
        private void OsrMiddleCaller()
        {
            OsrLoopWorker();
        }

        [MethodImpl(MethodImplOptions.NoInlining)]
        private void OsrLoopWorker()
        {
            long acc = 7;
            for (var i = 0; i < OsrWorkIterations; i++)
            {
                acc = (acc * 17L) ^ i;
            }

            Volatile.Write(ref _sink, acc);
        }

        private sealed class TieredCompilationEventListener : EventListener
        {
            private const EventKeywords JitKeyword = (EventKeywords)0x10;

            private int _outerLoads;
            private int _middleLoads;
            private int _workerLoads;

            public int OuterLoads => Volatile.Read(ref _outerLoads);

            public int MiddleLoads => Volatile.Read(ref _middleLoads);

            public int WorkerLoads => Volatile.Read(ref _workerLoads);

            public bool AllPromoted => OuterLoads >= 2 && MiddleLoads >= 2 && WorkerLoads >= 2;

            protected override void OnEventSourceCreated(EventSource eventSource)
            {
                if (eventSource.Name == "Microsoft-Windows-DotNETRuntime")
                {
                    EnableEvents(eventSource, EventLevel.Verbose, JitKeyword);
                }
            }

            protected override void OnEventWritten(EventWrittenEventArgs eventData)
            {
                if (eventData.EventName is null ||
                    !eventData.EventName.StartsWith("MethodLoadVerbose", StringComparison.Ordinal) ||
                    eventData.PayloadNames is null ||
                    eventData.Payload is null)
                {
                    return;
                }

                string methodName = null;
                for (var i = 0; i < eventData.PayloadNames.Count; i++)
                {
                    if (eventData.PayloadNames[i] == "MethodName" && i < eventData.Payload.Count)
                    {
                        methodName = eventData.Payload[i] as string;
                        break;
                    }
                }

                if (methodName == nameof(OuterTieredCaller))
                {
                    Interlocked.Increment(ref _outerLoads);
                }
                else if (methodName == nameof(MiddleTieredCaller))
                {
                    Interlocked.Increment(ref _middleLoads);
                }
                else if (methodName == nameof(HotTier1Worker))
                {
                    Interlocked.Increment(ref _workerLoads);
                }
            }
        }
    }
}
