// <copyright file="ReferenceWorkload.Memory.cs" company="Datadog">
// Unless explicitly stated otherwise all files in this repository are licensed under the Apache 2 License.
// This product includes software developed at Datadog (https://www.datadoghq.com/). Copyright 2022 Datadog, Inc.
// </copyright>

#if NET6_0_OR_GREATER
using System;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;

namespace Samples.Computer01
{
    internal sealed partial class ReferenceWorkload
    {
        private const int MiB = 1024 * 1024;

        // x64 estimate only: two references + header + index slot. The W13 control
        // also has a 24-byte array header and an index slot per buffer.
        internal static int MatchedNodeCount(int buffers) => (int)((long)buffers * (MiB + 32) / 40);

        private static void CheckBudget(long bytes)
        {
            // An upper bound on what the runtime can use, not evidence of physical headroom.
            // The driver must also preflight the host and reserve room for the profiler.
            var available = GC.GetGCMemoryInfo().TotalAvailableMemoryBytes;
            if (bytes > 9L * 1024 * MiB || bytes + GC.GetTotalMemory(false) > available * 0.85)
            {
                throw new InvalidOperationException("Insufficient managed heap budget for this workload.");
            }
        }

        private static void FillBuffers(byte[][] buffers, int bytes)
        {
            for (int i = 0; i < buffers.Length; i++)
            {
                var buffer = new byte[bytes];
                for (int page = 0; page < bytes; page += Environment.SystemPageSize)
                {
                    buffer[page] = 1;
                }

                buffer[bytes - 1] = 1;
                buffers[i] = buffer;
            }
        }

        private object BuildCache()
        {
            bool shuffle = _variant.StartsWith("shuffled-", StringComparison.Ordinal);
            int bufferBytes = 0;
            if (_param == 32)
            {
                if (_scale < 4)
                {
                    throw new ArgumentException("A mixed cache needs an order, two documents and a buffer.");
                }

                bufferBytes = Suffix(shuffle ? "shuffled" : "ordered", 1, MiB);
            }
            else
            {
                Require("cache");
            }

            CheckBudget((64L * _scale) + ((long)bufferBytes * (_scale / 4)));
            var cache = new object[_scale];
            for (int i = 0; i < cache.Length; i++)
            {
                cache[i] = (_param == 36 ? 0 : i % 4) switch
                {
                    0 => new CacheOrder { Key = i },
                    1 or 2 => new Document { Value = cache[i - 1] },
                    _ => new byte[bufferBytes]
                };
            }

            if (shuffle)
            {
                // Move complete order/document/document/buffer groups together.
                // Preserve slot types, links and any partial group at the end.
                var order = new Random(_seed);
                for (int i = (cache.Length / 4) - 1; i > 0; i--)
                {
                    int j = order.Next(i + 1);
                    for (int slot = 0; slot < 4; slot++)
                    {
                        int left = (4 * i) + slot;
                        int right = (4 * j) + slot;
                        (cache[left], cache[right]) = (cache[right], cache[left]);
                    }
                }
            }

            Root = cache;
            return new
            {
                expectedRetainer = "Root",
                applicationObjects = _scale,
                indexObjects = 1,
                bufferBytes,
                expectedEdges = _scale + (_param == 36 ? 0 : (_scale / 4 * 2) + Math.Max(0, (_scale % 4) - 1))
            };
        }

        [MethodImpl(MethodImplOptions.NoInlining)]
        private void RunBatch()
        {
            if (_param is 32 or 36)
            {
                var cache = (object[])Root;
                for (int i = 0; i < 1024; i++)
                {
                    var entry = cache[_random.Next(cache.Length)];
                    if (_param == 36)
                    {
                        ((CacheOrder)entry).Requests++;
                    }
                    else
                    {
                        GC.KeepAlive(new Document { Value = entry });
                    }
                }

                _workUnits = 1024;
            }
            else if (_param == 35)
            {
                for (int i = 0; i < 8; i++)
                {
                    LoadCollectibleModule();
                }

                _workUnits = 8;
            }
        }

        private object BuildBuffers()
        {
            int bytes = _variant == "grow" ? MiB : Suffix("buffers", 128, 8192) * 1024;
            long payloadBytes = (long)_scale * bytes;
            CheckBudget(_variant == "grow" ? (2 * payloadBytes) + bytes : payloadBytes);
            var buffers = new byte[_scale][];
            FillBuffers(buffers, bytes);
            Root = buffers;
            return new { expectedRetainer = "Root", buffers = _scale, bufferBytes = bytes, payloadBytes, expectedEdges = _scale };
        }

        private object BuildNodes()
        {
            Require("sparse", "dense", "match");
            int count = _scale;
            if (_variant == "match")
            {
                if (IntPtr.Size != 8 || _scale > 256)
                {
                    throw InvalidVariant();
                }

                count = MatchedNodeCount(_scale);
            }

            CheckBudget(40L * count);
            var nodes = new CompactNode[count];
            for (int i = 0; i < nodes.Length; i++)
            {
                nodes[i] = new CompactNode();
            }

            int edges = count;
            for (int i = 1; i < count; i++)
            {
                var parent = nodes[(i - 1) / 2];
                if ((i % 2) == 1)
                {
                    parent.Left = nodes[i];
                    edges++;
                }
                else if (_variant == "dense")
                {
                    parent.Right = nodes[i];
                    edges++;
                }
            }

            Root = nodes;
            return new { expectedRetainer = "Root", nodes = count, expectedEdges = edges, estimatedX64Bytes = 24 + (40L * count) };
        }

        private object BuildLayout()
        {
            Require("packed", "fragmented", "poh");
            CheckBudget(2L * _scale * 4160);
            AllocateLayout();
            GC.Collect(2, GCCollectionMode.Forced, blocking: true, compacting: false);
            var info = GC.GetGCMemoryInfo();
            return new
            {
                expectedRetainer = "Root and selected pinned handles",
                buffers = _scale,
                handles = HandleCount,
                heapFragmentedBytes = info.FragmentedBytes,
                heapPinnedObjects = info.PinnedObjectsCount
            };
        }

        [MethodImpl(MethodImplOptions.NoInlining)]
        private void AllocateLayout()
        {
            var survivors = new byte[_scale][];
            var fillers = new byte[_scale][];
            for (int i = 0; i < _scale; i++)
            {
                survivors[i] = GC.AllocateArray<byte>(4096, pinned: _variant == "poh");
                if (i % 8 == 0)
                {
                    Hold(survivors[i], GCHandleType.Pinned);
                }

                if (_variant == "fragmented")
                {
                    fillers[i] = new byte[4096];
                }
            }

            if (_variant != "fragmented")
            {
                for (int i = 0; i < _scale; i++)
                {
                    fillers[i] = new byte[4096];
                }
            }

            Root = survivors;
            GC.KeepAlive(fillers);
        }

        internal sealed class CacheOrder
        {
            public int Key { get; set; }
            public int Requests { get; set; }
        }

        internal sealed class Document
        {
            public object Value { get; set; }
        }

        internal sealed class CompactNode
        {
            public CompactNode Left { get; set; }
            public CompactNode Right { get; set; }
        }
    }
}
#endif
