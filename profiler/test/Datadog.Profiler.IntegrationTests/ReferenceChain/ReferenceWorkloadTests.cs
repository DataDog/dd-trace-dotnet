// <copyright file="ReferenceWorkloadTests.cs" company="Datadog">
// Unless explicitly stated otherwise all files in this repository are licensed under the Apache 2 License.
// This product includes software developed at Datadog (https://www.datadoghq.com/). Copyright 2022 Datadog, Inc.
// </copyright>

using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text.Json;
using FluentAssertions;
using Samples.Computer01;
using Xunit;
using static Samples.Computer01.ReferenceWorkload;

namespace Datadog.Profiler.IntegrationTests.ReferenceChain
{
    public class ReferenceWorkloadTests
    {
        [Theory]
        [InlineData(25, "same-2", 2)]
        [InlineData(26, "equal-2", 2)]
        [InlineData(26, "varied-2", 2)]
        [InlineData(25, "same-4", 4)]
        [InlineData(26, "equal-4", 4)]
        [InlineData(26, "varied-4", 4)]
        public void WorkersShareOneHubAtTheRequestedDepth(int param, string variant, int count)
        {
            Inspect(param, variant, 8, w =>
            {
                w.WorkerCount.Should().Be(count);
                var targets = w.WorkerArguments.Select(reference => reference.Target).ToArray();
                targets.Should().HaveCount(count).And.NotContainNulls();
                targets.Distinct().Should().HaveCount(param == 25 ? 1 : count);
                var depths = new List<int>();
                var hubs = new List<Payload[]>();
                foreach (var target in targets)
                {
                    object current = target;
                    int depth = 0;
                    while (current is Session wrapper && depth < 5)
                    {
                        depth++;
                        current = wrapper.Target;
                    }

                    depths.Add(depth);
                    hubs.Add((Payload[])current);
                }

                hubs.Distinct().Should().ContainSingle();
                hubs[0].Distinct().Should().HaveCount(8);
                var expected = variant.StartsWith("varied-", StringComparison.Ordinal)
                    ? Enumerable.Range(1, count)
                    : Enumerable.Repeat(param == 25 ? 0 : 1, count);
                depths.OrderBy(d => d).Should().Equal(expected);
            });
        }

        [Theory]
        [InlineData(27, "closed-3-2")]
        [InlineData(28, "first-3-2")]
        [InlineData(28, "last-3-2")]
        public void SharedWorkersAndStaticsAreReleased(int param, string variant)
        {
            Inspect(param, variant, 8, w =>
            {
                w.WorkerCount.Should().Be(2);
                w.HandleCount.Should().Be(3);
                Enumerable.Range(0, 32).Select(i => GetSlot(i).GetType()).Distinct().Should().HaveCount(32);
                var handle = (Session)w.GetHandleTarget(0);
                if (param == 27)
                {
                    handle.Target.Should().BeSameAs(GetSlot(1).Target);
                    ((Payload[])handle.Target).Should().OnlyContain(p => p.Parent == null && p.Catalog == null);
                }
                else
                {
                    int sibling = variant == "first-3-2" ? 0 : 1;
                    var children = (object[])handle.Target;
                    var hub = (Payload[])children[1 - sibling];
                    children[sibling].Should().BeSameAs(hub[0]);
                    hub[0].Parent.Should().BeSameAs(hub);
                    hub[0].Catalog.Should().BeSameAs(Catalog.Entries);
                }
            });
            Catalog.Entries.Should().BeNull();
            GetSlot(1).Should().BeNull();
        }

        [Fact]
        public void OwnerControlsSurviveUntilFailureAndAreReleased()
        {
            var w = new ReferenceWorkload(29, "8", null, null, null);
            Action run = () => w.Run(
                _ =>
                {
                    Primary.Cache.Should().HaveCount(8);
                    Primary.Decoy.Should().NotBeSameAs(Primary.Cache);
                    Secondary.Cache.Target.Should().BeSameAs(Primary.Cache);
                    w.GetHandleTarget(0).Should().BeSameAs(Primary.Cache);
                    w.GetHandleTarget(1).Should().BeSameAs(Primary.Cache);
                    w.WorkerCount.Should().Be(1);
                    throw new OperationCanceledException();
                },
                _ => { });
            run.Should().Throw<OperationCanceledException>();
            Primary.Cache.Should().BeNull();
            Secondary.Cache.Should().BeNull();
            Primary.Decoy.Should().BeNull();
            w.WorkerCount.Should().Be(0);
            w.HandleCount.Should().Be(0);
        }

        [Theory]
        [InlineData("early", 0, 90)]
        [InlineData("middle", 1, 90)]
        [InlineData("late", 2, 90)]
        [InlineData("early", 0, 3)]
        [InlineData("middle", 1, 3)]
        [InlineData("late", 2, 3)]
        public void RareChildHasOneSeededParent(string variant, int third, int count)
        {
            var positions = new List<int>();
            for (int i = 0; i < 2; i++)
            {
                var manifest = Inspect(30, variant, count, w =>
                {
                    var wide = (Wide)w.Root;
                    wide.Matrix[1].Should().OnlyContain(item => item == null);
                    wide.Structs[0].Target.Should().BeSameAs(wide.Matrix[0][0]);
                    var pending = new Stack<Session>(wide.Dictionary.Values);
                    int ordinal = pending.Select((parent, index) => (parent, index)).Single(p => p.parent.Target is RarePayload).index;
                    (ordinal / (count / 3)).Should().Be(third);
                    positions.Add(ordinal);
                });
                manifest.GetProperty("rareOrdinal").GetInt32().Should().Be(positions[i]);
                manifest.GetProperty("rareIndex").GetInt32().Should().Be(count - 1 - positions[i]);
            }

            positions[0].Should().Be(positions[1]);
        }

        [Theory]
        [InlineData(1)]
        [InlineData(4)]
        [InlineData(5)]
        [InlineData(16)]
        public void LocalityPreservesTypeCounts(int types)
        {
            Type[] grouped = null;
            Inspect(30, $"grouped-{types}", 37, w => grouped = ((Wide)w.Root).Items.Select(x => x.GetType()).ToArray());
            Inspect(30, $"alternating-{types}", 37, w =>
            {
                var alternating = ((Wide)w.Root).Items.Select(x => x.GetType()).ToArray();
                alternating.Take(types).Distinct().Should().HaveCount(types);
                grouped.Should().BeEquivalentTo(alternating);
                grouped.Zip(grouped.Skip(1)).Count(pair => pair.First != pair.Second).Should().Be(types - 1);
            });
        }

        [Theory]
        [InlineData("string", false, false)]
        [InlineData("object-alias", false, true)]
        [InlineData("string-null-alias", true, true)]
        [InlineData("object-null", true, false)]
        public void StringShapeIsIndependent(string variant, bool nulls, bool aliases)
        {
            Inspect(30, variant, 8, w =>
            {
                var slots = ((Wide)w.Root).Strings;
                (slots is string[]).Should().Be(variant.StartsWith("string", StringComparison.Ordinal));
                (slots[1] is null).Should().Be(nulls);
                ReferenceEquals(slots[0], slots[2]).Should().Be(aliases);
            });
        }

        [Theory]
        [InlineData("single", 127)]
        [InlineData("double", 128)]
        [InlineData("cycle", 129)]
        public void ChainHasExpectedDepthAndLinks(string variant, int count)
        {
            Inspect(31, variant, count, w =>
            {
                var roots = (Link[])w.Root;
                var node = roots[0];
                for (int i = 1; i < count; i++)
                {
                    node.Next.Previous.Should().BeSameAs(variant == "double" ? node : null);
                    node = node.Next;
                }

                node.Next.Should().BeSameAs(variant == "cycle" ? roots[0] : null);
                roots[1].Should().BeNull();
            });
        }

        [Theory]
        [InlineData(128)]
        [InlineData(129)]
        public void RediscoveryMarksTheBoundaryBeforeTheShortcut(int count)
        {
            Inspect(31, "rediscover", count, w =>
            {
                var root = (object[])w.GetHandleTarget(0);
                var shared = (Link)((Session)root[0]).Target;
                var head = (Link)root[1];
                var chain = new List<Link>();
                for (var node = head; node is not null && chain.Count <= count; node = node.Next)
                {
                    chain.Add(node);
                }

                chain.Should().HaveCount(count);
                chain.Should().OnlyContain(link => link.Previous == null);
                chain.Last().Next.Should().BeNull();
                chain[127].Should().BeSameAs(shared);

                // ReferenceChainTraverser marks during enumeration, pushes first
                // visits, and discards frames deeper than 128 only when popped.
                var pending = new Stack<(object Node, int Depth)>();
                var seen = new HashSet<object>(ReferenceEqualityComparer.Instance);
                var discoveries = new List<int>();
                pending.Push((root, 1));
                while (pending.TryPop(out var frame))
                {
                    if (frame.Depth > 128)
                    {
                        continue;
                    }

                    object[] children = frame.Node switch
                    {
                        object[] array => array,
                        Session session => [session.Target],
                        Link link => [link.Next, link.Data],
                        _ => []
                    };
                    foreach (var child in children)
                    {
                        if (ReferenceEquals(child, shared))
                        {
                            discoveries.Add(frame.Depth + 1);
                        }

                        if (child is not null && seen.Add(child))
                        {
                            pending.Push((child, frame.Depth + 1));
                        }
                    }
                }

                discoveries.Should().Equal(129, 3);
                seen.Should().NotContain(shared.Data);
            });
        }

        [Theory]
        [InlineData(128)]
        [InlineData(131)]
        public void MixedCacheChangesOnlyTargetOrder(int size)
        {
            int[] Order(string variant)
            {
                int[] keys = null;
                Inspect(32, variant, size, w =>
                {
                    var cache = (object[])w.Root;
                    cache.OfType<byte[]>().Should().HaveCount(32).And.OnlyContain(b => b.Length == 16);
                    for (int i = 0; i < cache.Length; i++)
                    {
                        if (i % 4 == 0)
                        {
                            cache[i].Should().BeOfType<CacheOrder>();
                        }
                        else if (i % 4 == 3)
                        {
                            cache[i].Should().BeOfType<byte[]>();
                        }
                        else
                        {
                            ((Document)cache[i]).Value.Should().BeSameAs(cache[i - 1]);
                        }
                    }

                    keys = cache.OfType<CacheOrder>().Select(x => x.Key).ToArray();
                });
                return keys;
            }

            var ordered = Order("ordered-16");
            var shuffled = Order("shuffled-16");
            shuffled.Should().BeEquivalentTo(ordered).And.NotEqual(ordered);
            shuffled.Should().Equal(Order("shuffled-16"));
            if (size == 131)
            {
                shuffled.Last().Should().Be(128);
            }
        }

        [Theory]
        [InlineData(33, "low")]
        [InlineData(34, "leak")]
        public void EpisodeWaitHasNoDirectStackRootForPages(int param, string variant)
        {
            var w = new ReferenceWorkload(param, "20", "7", "S1_test", variant);
            int waits = 0;
            w.Run(
                _ =>
                {
                    waits++;
                    var detached = w.DetachPages();
                    GC.Collect(2, GCCollectionMode.Forced, blocking: true);
                    detached.IsAlive.Should().BeFalse();
                    return true;
                },
                _ => { });
            waits.Should().Be(1);
        }

        [Theory]
        [InlineData(33, "low", 6)]
        [InlineData(33, "high", 6)]
        [InlineData(34, "leak", 7)]
        public void AcceleratedEpisodesRepeatUntilStop(int param, string variant, int phases)
        {
            var w = new ReferenceWorkload(param, "20", "7", "S1_test", variant);
            var rows = new List<JsonElement>();
            int ticks = 0;
            w.Run(_ => ++ticks > phases * 4, line => rows.Add(ParseMarker(line)));
            var ends = rows.Where(row => row.GetProperty("event").GetString() == "episodeEnd").ToArray();
            ends.Should().HaveCount(phases);
            var counts = ends.Select(row => row.GetProperty("details").GetProperty("count").GetInt32());
            int[] expected = param == 33 ? [20, 20, 20, 20, 0, 20] : [8, 16, 20, 0, 10, 18, 0];
            counts.Should().Equal(expected);
            rows.Should().Contain(row => row.GetProperty("event").GetString() == "episodeInterrupted" && row.GetProperty("details").GetProperty("cycle").GetInt32() == 1);
            rows.Select(row => row.GetProperty("event").GetString()).Should().NotContain("batch").And.NotContain("workEnd");
            rows.Last().GetProperty("workUnits").GetInt32().Should().Be(ticks * 16);
            w.Root.Should().BeNull();
        }

        [Theory]
        [InlineData("shared")]
        [InlineData("disjoint")]
        public void GraphOverlapPreservesObjects(string variant)
        {
            Inspect(35, variant, 65, w =>
            {
                var left = (Session[][])((Session)w.GetHandleTarget(0)).Target;
                var right = (Session[][])((Session)w.GetHandleTarget(1)).Target;
                left[0].Should().NotBeSameAs(right[0]);
                left[0].Length.Should().Be(32);
                right[0].Length.Should().Be(33);
                left[1].Should().BeSameAs(variant == "shared" ? right[0] : left[0]);
                right[1].Should().BeSameAs(variant == "shared" ? left[0] : right[0]);
            });
        }

        [Fact]
        public void CacheRunsFixedBatch()
        {
            Inspect(36, null, 32, w =>
            {
                var entries = ((object[])w.Root).Cast<CacheOrder>();
                entries.Select(x => x.Key).Should().Equal(Enumerable.Range(0, 32));
                entries.Sum(x => x.Requests).Should().Be(1024);
            });
        }

        [Theory]
        [InlineData(1, "setup", 0)]
        [InlineData(2, "batch", 1024)]
        public void ServiceStopInvalidatesWorkBeforeOrAfterBatch(int stopCheck, string phase, int units)
        {
            var w = new ReferenceWorkload(36, "32", "7", "L1", "cache");
            var rows = new List<JsonElement>();
            int checks = 0;
            w.Run(
                _ => throw new InvalidOperationException("An interrupted batch cannot enter observation."),
                line => rows.Add(ParseMarker(line)),
                () => ++checks == stopCheck);
            rows.Select(row => row.GetProperty("event").GetString()).Should().Equal("ready", "workInterrupted", "stop", "released");
            rows[1].GetProperty("details").GetProperty("phase").GetString().Should().Be(phase);
            rows[1].GetProperty("workUnits").GetInt32().Should().Be(units);
            w.Root.Should().BeNull();
        }

        [Theory]
        [InlineData(32, "ordered-16", 1024)]
        [InlineData(35, "shared", 8)]
        [InlineData(36, "cache", 1024)]
        public void WorkEndPrecedesWaitAndIdentifiesTheBatch(int param, string variant, int units)
        {
            var w = new ReferenceWorkload(param, "32", "7", "L1", variant);
            var rows = new List<JsonElement>();
            w.Run(
                _ =>
                {
                    rows.Select(row => row.GetProperty("event").GetString()).Should().Equal("ready", "workEnd");
                    return true;
                },
                line => rows.Add(ParseMarker(line)));
            var batch = rows.Single(row => row.GetProperty("event").GetString() == "workEnd");
            batch.GetProperty("param").GetInt32().Should().Be(param);
            batch.GetProperty("seed").GetInt32().Should().Be(7);
            batch.GetProperty("scale").GetInt32().Should().Be(32);
            batch.GetProperty("profile").GetString().Should().Be("L1");
            batch.GetProperty("variant").GetString().Should().Be(variant);
            batch.GetProperty("workUnits").GetInt32().Should().Be(units);
            batch.GetProperty("elapsedMs").GetDouble().Should().BePositive();
            foreach (var row in rows.Skip(1))
            {
                row.TryGetProperty("managedLimitBytes", out _).Should().BeFalse();
            }

            long? observed = GetManagedLimit(GC.GetConfigurationVariables());
            rows[0].TryGetProperty("managedLimitBytes", out var bytes).Should().Be(observed.HasValue);
            if (observed.HasValue)
            {
                bytes.GetInt64().Should().Be(observed.Value);
            }
        }

        [Fact]
        public void OnlyAnObservedByteLimitCanVerifyL1()
        {
            var config = new Dictionary<string, object>();
            GetManagedLimit(config).Should().BeNull();
            config["GCHeapHardLimit"] = "0";
            GetManagedLimit(config).Should().BeNull();
            config["GCHeapHardLimit"] = ulong.MaxValue;
            GetManagedLimit(config).Should().BeNull();
            config["GCHeapHardLimit"] = 0UL;
            GetManagedLimit(config).Should().Be(0);
            config["GCHeapHardLimitPercent"] = 70;
            GetManagedLimit(config).Should().BeNull();
            config["GCHeapHardLimitPercent"] = 0;
            config["GCHeapHardLimit"] = 2147483648UL;
            GetManagedLimit(config).Should().Be(2147483648L);
            config["GCHeapHardLimitLOH"] = 1048576L;
            GetManagedLimit(config).Should().BeNull();
        }

        [Fact]
        public void GrowthDoublesTouchedBuffersAtFixedCount()
        {
            var w = new ReferenceWorkload(37, "1", null, null, "grow");
            var events = new List<string>();
            int calls = 0;
            w.Run(
                _ =>
                {
                    var buffer = ((byte[][])w.Root).Single();
                    buffer.Length.Should().Be(++calls * 1024 * 1024);
                    buffer[0].Should().Be(1);
                    buffer.Last().Should().Be(1);
                    return calls == 2;
                },
                line => events.Add(ParseMarker(line).GetProperty("event").GetString()));
            calls.Should().Be(2);
            events.Should().Equal("ready", "growth", "stop", "released");
        }

        [Theory]
        [InlineData(64)]
        [InlineData(256)]
        public void MatchedEstimateIncludesArrayHeadersAndBothIndexes(int buffers)
        {
            long expected = 24L + (buffers * ((1024 * 1024) + 24 + 8));
            long estimate = 24L + (MatchedNodeCount(buffers) * (16 + 16 + 8));
            (expected - estimate).Should().BeInRange(0, 39);
        }

        [Fact]
        public void MatchedNodesRequire64BitPointers()
        {
            if (IntPtr.Size == 8)
            {
                Inspect(38, "match", 1, w => ((CompactNode[])w.Root).Should().HaveCount(MatchedNodeCount(1)));
            }
            else
            {
                Action run = () => new ReferenceWorkload(38, "1", null, null, "match").Run(_ => true, _ => { });
                run.Should().Throw<ArgumentException>();
            }
        }

        [Theory]
        [InlineData("dense", 14)]
        [InlineData("sparse", 7)]
        public void DensityPreservesIndex(string variant, int edges)
        {
            Inspect(38, variant, 15, w =>
            {
                var nodes = (CompactNode[])w.Root;
                nodes.Distinct().Should().HaveCount(15);
                nodes.Count(n => n.Left != null).Should().Be(7);
                nodes.Count(n => n.Right != null).Should().Be(edges - 7);
            });
        }

        [Theory]
        [InlineData("packed")]
        [InlineData("fragmented")]
        [InlineData("poh")]
        public void LayoutPreservesSurvivorsAndPins(string variant)
        {
            Inspect(39, variant, 16, w =>
            {
                var survivors = (byte[][])w.Root;
                survivors.Distinct().Should().HaveCount(16);
                w.HandleCount.Should().Be(2);
                w.GetHandleTarget(1).Should().BeSameAs(survivors[8]);
            });
        }

        [Theory]
        [InlineData("ordered-16")]
        [InlineData("shuffled-16")]
        public void MinimumMixedCacheHasABuffer(string variant)
        {
            Inspect(32, variant, 4, w => ((object[])w.Root)[3].Should().BeOfType<byte[]>().Which.Should().HaveCount(16));
        }

        [Theory]
        [InlineData(24, "1", null, null, null)]
        [InlineData(40, "1", null, null, null)]
        [InlineData(30, "1", null, null, "early")]
        [InlineData(30, "2", null, null, "early")]
        [InlineData(30, "1", null, null, "middle")]
        [InlineData(30, "2", null, null, "middle")]
        [InlineData(30, "1", null, null, "late")]
        [InlineData(30, "2", null, null, "late")]
        [InlineData(31, "127", null, null, "rediscover")]
        [InlineData(32, "1", null, null, "ordered-16")]
        [InlineData(32, "2", null, null, "ordered-16")]
        [InlineData(32, "3", null, null, "shuffled-16")]
        [InlineData(36, "-1", null, null, null)]
        [InlineData(36, "0", null, null, null)]
        [InlineData(36, "1e3", null, null, null)]
        [InlineData(36, "500001", null, null, null)]
        [InlineData(36, "1", "2147483648", null, null)]
        [InlineData(36, "1", null, "S1\n", null)]
        [InlineData(25, "1", null, null, "same-65")]
        [InlineData(30, "8", null, null, "grouped-3")]
        [InlineData(38, "257", null, null, "match")]
        [InlineData(39, "4", null, null, "unknown")]
        public void RejectsInvalidInputs(int param, string scale, string seed, string profile, string variant)
        {
            Action run = () => new ReferenceWorkload(param, scale, seed, profile, variant).Run(_ => true, _ => { });
            run.Should().Throw<ArgumentException>();
        }

        private static JsonElement Inspect(int param, string variant, int scale, Action<ReferenceWorkload> inspect)
        {
            var w = new ReferenceWorkload(param, scale.ToString(CultureInfo.InvariantCulture), null, null, variant);
            var events = new List<string>();
            JsonElement manifest = default;
            w.Run(
                _ =>
                {
                    inspect(w);
                    return true;
                },
                line =>
                {
                    var row = ParseMarker(line);
                    if (row.GetProperty("event").GetString() == "ready")
                    {
                        manifest = row.GetProperty("details");
                    }

                    row.GetProperty("param").GetInt32().Should().Be(param);
                    row.GetProperty("scale").GetInt32().Should().Be(scale);
                    row.GetProperty("seed").GetInt32().Should().Be(37);
                    if (param is not (32 or 35 or 36))
                    {
                        row.GetProperty("workUnits").GetInt64().Should().Be(0);
                    }

                    events.Add(row.GetProperty("event").GetString());
                });
            if (param is 32 or 35 or 36)
            {
                events.Should().Equal("ready", "workEnd", "stop", "released");
            }
            else
            {
                events.Should().Equal("ready", "stop", "released");
            }

            w.WorkerCount.Should().Be(0);
            w.HandleCount.Should().Be(0);
            w.Root.Should().BeNull();
            return manifest;
        }

        private static JsonElement ParseMarker(string line)
        {
            const string prefix = "RC_WORKLOAD ";
            line.Should().StartWith(prefix).And.NotContain("\n");
            return JsonSerializer.Deserialize<JsonElement>(line.Substring(prefix.Length));
        }
    }
}
