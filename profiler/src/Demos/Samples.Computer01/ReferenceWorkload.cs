// <copyright file="ReferenceWorkload.cs" company="Datadog">
// Unless explicitly stated otherwise all files in this repository are licensed under the Apache 2 License.
// This product includes software developed at Datadog (https://www.datadoghq.com/). Copyright 2022 Datadog, Inc.
// </copyright>

#if NET6_0_OR_GREATER
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.Runtime.InteropServices;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Threading;

namespace Samples.Computer01
{
    internal sealed partial class ReferenceWorkload
    {
        private readonly int _param;
        private readonly int _scale;
        private readonly int _seed;
        private readonly string _profile;
        private readonly string _variant;
        private readonly Random _random;
        private readonly List<GCHandle> _handles = new();
        private readonly List<Thread> _threads = new(64);
        private readonly ManualResetEventSlim _release = new();
        private CountdownEvent _ready;
        private long _workUnits;

        internal ReferenceWorkload(int param, string scale, string seed, string profile, string variant)
        {
            _param = param;
            _seed = Parse(seed ?? "37", 0, int.MaxValue);
            _random = new Random(_seed);
            _profile = profile ?? "default";
            if (_profile.Length is 0 or > 80 || !Regex.IsMatch(_profile, @"\A[A-Za-z0-9_-]+\z"))
            {
                throw new ArgumentException("Invalid REFERENCE_CHAIN_PROFILE.");
            }

            var (shape, maximum) = param switch
            {
                25 => ("same-1", 100_000),
                26 => ("equal-1", 100_000),
                27 => ("closed-32-2", 100_000),
                28 => ("first-32-2", 100_000),
                29 => ("owners", 1_000_000),
                30 => ("middle", 10_000_000),
                31 => ("single", 1_000_000),
                32 => ("ordered-64", 25_000_000),
                33 => ("low", 524_288),
                34 => ("leak", 524_288),
                35 => ("disjoint", 1_000_000),
                36 => ("cache", 500_000),
                37 => ("buffers-1024", 4096),
                38 => ("sparse", 10_000_000),
                39 => ("packed", 500_000),
                _ => throw new ArgumentOutOfRangeException(nameof(param))
            };

            _scale = Parse(scale ?? (param == 37 ? "1" : "128"), 1, maximum);
            _variant = variant ?? shape;
            if (_variant.Length is 0 or > 64)
            {
                throw InvalidVariant();
            }
        }

        internal object Root { get; private set; }

        internal int HandleCount => _handles.Count;

        internal int WorkerCount => _threads.Count;

        internal static ReferenceWorkload FromEnvironment(int param) =>
            new(
                param,
                Environment.GetEnvironmentVariable("REFERENCE_CHAIN_SCALE"),
                Environment.GetEnvironmentVariable("REFERENCE_CHAIN_SEED"),
                Environment.GetEnvironmentVariable("REFERENCE_CHAIN_PROFILE"),
                Environment.GetEnvironmentVariable("REFERENCE_CHAIN_VARIANT"));

        // The service supplies its interruptible wait. Iteration mode stops after one batch.
        internal void Run(Func<TimeSpan, bool> waitForStop, Action<string> write, Func<bool> isStopping = null)
        {
            var clock = new Stopwatch();
            void Mark(string name, object details)
            {
                double elapsedMs = clock.Elapsed.TotalMilliseconds;
                var marker = new Dictionary<string, object>
                {
                    ["event"] = name,
                    ["param"] = _param,
                    ["seed"] = _seed,
                    ["scale"] = _scale,
                    ["profile"] = _profile,
                    ["variant"] = _variant,
                    ["workUnits"] = _workUnits,
                    ["elapsedMs"] = elapsedMs,
                    ["details"] = details
                };
                if (name == "ready" && ReadManagedLimit() is long limit)
                {
                    marker["managedLimitBytes"] = limit;
                }

                write("RC_WORKLOAD " + JsonSerializer.Serialize(marker));
            }

            try
            {
                var manifest = _param switch
                {
                    <= 29 => BuildRoots(),
                    30 => BuildWide(),
                    31 => BuildChain(),
                    32 => BuildCache(),
                    33 or 34 => BuildStream(),
                    35 => BuildDiverse(),
                    36 => BuildCache(),
                    37 => BuildBuffers(),
                    38 => BuildNodes(),
                    39 => BuildLayout(),
                    _ => throw new InvalidOperationException()
                };

                Mark("ready", manifest);
                if (_param is 33 or 34)
                {
                    clock.Start();
                    RunEpisodes(waitForStop, Mark, clock);
                }
                else if (isStopping?.Invoke() == true)
                {
                    Mark("workInterrupted", new { phase = "setup" });
                }
                else
                {
                    clock.Start();
                    RunBatch();

                    // Stop the batch clock before polling the service event or writing JSON.
                    clock.Stop();
                    if (isStopping?.Invoke() == true)
                    {
                        Mark("workInterrupted", new { phase = "batch" });
                    }
                    else
                    {
                        if (_workUnits > 0)
                        {
                            Mark("workEnd", null);
                        }

                        clock.Start();
                        WaitForObservation(waitForStop, Mark);
                    }
                }

                Mark("stop", null);
            }
            finally
            {
                _release.Set();
                foreach (var thread in _threads)
                {
                    thread.Join();
                }

                _threads.Clear();
                _ready?.Dispose();
                _release.Dispose();
                foreach (var handle in _handles)
                {
                    handle.Free();
                }

                _handles.Clear();
                ClearStatics();
                Root = null;
            }

            Mark("released", new { handles = HandleCount, workers = WorkerCount });
        }

        private static long? ReadManagedLimit()
        {
#if NET7_0_OR_GREATER
            try
            {
                return ManagedLimitBytes(GC.GetConfigurationVariables());
            }
            catch (PlatformNotSupportedException)
            {
                return null;
            }
#else
            return null;
#endif
        }

        private static long? ManagedLimitBytes(IReadOnlyDictionary<string, object> configuration)
        {
            const string key = "GCHeapHardLimit";
            long? limit = null;
            foreach (var setting in configuration)
            {
                if (!setting.Key.StartsWith(key, StringComparison.Ordinal))
                {
                    continue;
                }

                long? value = setting.Value switch
                {
                    ulong bytes when bytes <= long.MaxValue => (long)bytes,
                    long bytes when bytes >= 0 => bytes,
                    uint bytes => bytes,
                    int bytes when bytes >= 0 => bytes,
                    _ => null
                };
                if (setting.Key == key)
                {
                    limit = value;
                }
                else if (value != 0)
                {
                    // A percentage or per-heap limit cannot be reported as a single byte limit.
                    return null;
                }
            }

            return limit;
        }

        private static int Parse(string text, int minimum, int maximum)
        {
            if (!int.TryParse(text, NumberStyles.None, CultureInfo.InvariantCulture, out int value) ||
                value < minimum || value > maximum)
            {
                throw new ArgumentException($"Expected a decimal integer between {minimum} and {maximum}.");
            }

            return value;
        }

        private ArgumentException InvalidVariant() => new($"Invalid REFERENCE_CHAIN_VARIANT for parameter {_param}.");

        private void WaitForObservation(Func<TimeSpan, bool> waitForStop, Action<string, object> mark)
        {
            if (_param == 37 && _variant == "grow")
            {
                if (waitForStop(TimeSpan.FromSeconds(5)))
                {
                    return;
                }

                FillBuffers((byte[][])Root, 2 * MiB);
                mark("growth", new { payloadBytes = (long)_scale * 2 * MiB });
            }

            waitForStop(Timeout.InfiniteTimeSpan);
        }

        private int Suffix(string prefix, int minimum, int maximum)
        {
            if (!_variant.StartsWith(prefix + "-", StringComparison.Ordinal))
            {
                throw InvalidVariant();
            }

            return Parse(_variant.Substring(prefix.Length + 1), minimum, maximum);
        }

        private void Require(params string[] choices)
        {
            if (Array.IndexOf(choices, _variant) < 0)
            {
                throw InvalidVariant();
            }
        }

        private void Hold(object target, GCHandleType type)
        {
            _handles.EnsureCapacity(_handles.Count + 1);
            _handles.Add(GCHandle.Alloc(target, type));
        }
    }
}
#endif
