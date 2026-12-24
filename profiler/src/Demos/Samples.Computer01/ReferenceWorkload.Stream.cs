// <copyright file="ReferenceWorkload.Stream.cs" company="Datadog">
// Unless explicitly stated otherwise all files in this repository are licensed under the Apache 2 License.
// This product includes software developed at Datadog (https://www.datadoghq.com/). Copyright 2022 Datadog, Inc.
// </copyright>

#if NET6_0_OR_GREATER
using System;
using System.Diagnostics;
using System.Runtime.CompilerServices;

namespace Samples.Computer01
{
    internal sealed partial class ReferenceWorkload
    {
        private const int PageBytes = 4096;
        private const int TickMs = 250;

        private object BuildStream()
        {
            if (_param == 33)
            {
                Require("low", "high");
            }
            else
            {
                Require("leak");
            }

            CheckBudget((long)_scale * (PageBytes + 40));
            Root = new byte[_scale][];
            return new { expectedRetainer = "Root", capacity = _scale, pageBytes = PageBytes, tickMs = TickMs };
        }

        private void RunEpisodes(Func<TimeSpan, bool> waitForStop, Action<string, object> mark, Stopwatch clock)
        {
            string[] phases = _param == 33
                ? new[] { "coldFill", "plateau", "eviction", "churn", "sawtooth", "pressure" }
                : new[] { "staircase", "fastLeak", "burst", "release", "resize", "oscillation", "recovery" };
            int ticks = _profile switch
            {
                "S1_test" => 4,
                "S1" => 1200,
                _ when _profile.StartsWith("S1_", StringComparison.Ordinal) => 1200,
                _ => 16
            };
            int count = 0;
            int bytes = PageBytes;
            long deadline = 0;
            for (int cycle = 0; ; cycle++)
            {
                foreach (string phase in phases)
                {
                    mark("episodeStart", new { cycle, phase, owner = "Root", leak = _param == 34 && phase is not ("release" or "recovery") });
                    for (int tick = 1; tick <= ticks; tick++)
                    {
                        int target = phase switch
                        {
                            "coldFill" => _scale * tick / ticks,
                            "sawtooth" => _scale * (tick % (ticks / 2)) / (ticks / 2),
                            "staircase" => _scale * (1 + ((tick - 1) * 4 / ticks)) / 10,
                            "fastLeak" => (_scale * 4 / 10) + (int)(_scale * 4L * tick / (10 * ticks)),
                            "release" or "recovery" => 0,
                            "resize" => Math.Max(1, _scale / 2),
                            "oscillation" => ((tick - 1) / (ticks / 4)) % 2 == 0 ? _scale : _scale * 9 / 10,
                            _ => _scale
                        };

                        int size = phase == "resize" ? 1024 * (1 + ((tick - 1) * 4 / ticks)) : PageBytes;
                        RunTick(count, bytes, target, size, phase);
                        bytes = size;
                        count = target;
                        deadline += TickMs;
                        if (waitForStop(TimeSpan.FromMilliseconds(Math.Max(0, deadline - clock.ElapsedMilliseconds))))
                        {
                            mark("episodeInterrupted", new { cycle, phase, tick, count, payloadBytes = (long)count * bytes });
                            return;
                        }
                    }

                    mark("episodeEnd", new { cycle, phase, count, payloadBytes = (long)count * bytes, scheduledMs = deadline });
                }
            }
        }

        // Do not carry a second, direct stack root to the page array across waits.
        [MethodImpl(MethodImplOptions.NoInlining)]
        private void RunTick(int previousCount, int previousBytes, int count, int bytes, string phase)
        {
            var pages = (byte[][])Root;
            if (count < previousCount)
            {
                Array.Clear(pages, count, previousCount - count);
            }

            for (int i = previousBytes == bytes ? previousCount : 0; i < count; i++)
            {
                pages[i] = new byte[bytes];
            }

            for (int i = 0; i < 16; i++)
            {
                var request = new byte[bytes];
                if (count > 0 && phase is "eviction" or "churn")
                {
                    pages[_random.Next(count)] = request;
                }

                int extras = (_variant == "high" ? 8 : 0) + (phase == "churn" ? 16 : 0);
                for (int j = 0; j < extras; j++)
                {
                    GC.KeepAlive(new byte[bytes]);
                }

                GC.KeepAlive(request);
                _workUnits++;
            }
        }
    }
}
#endif
