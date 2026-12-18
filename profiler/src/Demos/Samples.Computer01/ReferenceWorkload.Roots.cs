// <copyright file="ReferenceWorkload.Roots.cs" company="Datadog">
// Unless explicitly stated otherwise all files in this repository are licensed under the Apache 2 License.
// This product includes software developed at Datadog (https://www.datadoghq.com/). Copyright 2022 Datadog, Inc.
// </copyright>

#if NET6_0_OR_GREATER
using System;
using System.Reflection;
using System.Reflection.Emit;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Threading;

namespace Samples.Computer01
{
    internal sealed partial class ReferenceWorkload
    {
        private static readonly Type[] Tags =
        {
            typeof(byte), typeof(short), typeof(int), typeof(long), typeof(float), typeof(double), typeof(char), typeof(bool)
        };

        private static Payload[] CreatePayloads(int count)
        {
            var items = new Payload[count];
            for (int i = 0; i < count; i++)
            {
                items[i] = new Payload();
            }

            return items;
        }

        private static Session Wrap(object target, int depth)
        {
            for (int i = 0; i < depth; i++)
            {
                target = new Session { Target = target };
            }

            return (Session)target;
        }

        private static Type Tag(int i) => typeof(ValueTuple<,>).MakeGenericType(Tags[(i / 8) % 8], Tags[i % 8]);

        private static Type[] SessionTypes(int count)
        {
            var types = new Type[count];
            for (int i = 0; i < count; i++)
            {
                types[i] = typeof(Session<>).MakeGenericType(Tag(i));
            }

            return types;
        }

        private static PropertyInfo StaticSlot(int i) => typeof(Slot<>).MakeGenericType(Tag(i)).GetProperty(nameof(Slot<int>.Value));

        private static void LoadCollectibleModule()
        {
            var name = new AssemblyName("ReferenceChainTransient");
            var assembly = AssemblyBuilder.DefineDynamicAssembly(name, AssemblyBuilderAccess.RunAndCollect);
            assembly.DefineDynamicModule(name.Name).DefineType("Transient").CreateType();
        }

        // Return metadata only: retaining the hub or worker arguments in the driver
        // would accidentally introduce another path into the graph.
        [MethodImpl(MethodImplOptions.NoInlining)]
        private object BuildRoots()
        {
            if (_param == 29)
            {
                Require("owners");
                var payloads = CreatePayloads(_scale);
                Primary.Cache = payloads;
                Primary.Decoy = new Payload[1];
                Secondary.Cache = new Session { Target = payloads };
                Hold(payloads, GCHandleType.Normal);
                Hold(payloads, GCHandleType.Weak);
                Park(1, _ => payloads);
                return new
                {
                    expectedRetainers = new[] { "Primary.<Cache>k__BackingField", "Secondary.<Cache>k__BackingField -> Session.Target", "strong handle", "stack" },
                    negativeControls = new[] { "Primary.<Decoy>k__BackingField", "weak handle" },
                    payloads = _scale
                };
            }

            var varied = _variant.StartsWith("varied-", StringComparison.Ordinal);
            var first = _variant.StartsWith("first-", StringComparison.Ordinal);
            var prefix = _param switch
            {
                25 => "same",
                26 => varied ? "varied" : "equal",
                27 => "closed",
                _ => first ? "first" : "last"
            };
            var hub = CreatePayloads(_scale);
            if (_param <= 26)
            {
                int count = Suffix(prefix, 1, 64);
                Park(count, i => _param == 25 ? hub : Wrap(hub, varied ? 1 + (i % 4) : 1));
                return new { expectedRetainer = "stack", workers = count, distinctTargets = _param == 25 ? 1 : count, hubObjects = _scale };
            }

            string[] parts = _variant.Split('-');
            if (parts.Length is not (2 or 3) || parts[0] != prefix)
            {
                throw InvalidVariant();
            }

            int handles = Parse(parts[1], 1, 32_000);
            int workers = parts.Length == 3 ? Parse(parts[2], 1, 64) : 64;
            if (_param == 28)
            {
                Catalog.Entries = new[] { hub[0] };
                foreach (var item in hub)
                {
                    item.Parent = hub;
                    item.Catalog = Catalog.Entries;
                }
            }

            var types = SessionTypes(64);
            Session Create(int index)
            {
                var session = (Session)Activator.CreateInstance(types[index % types.Length]);
                session.Target = _param == 27 ? hub :
                    first ? new object[] { hub[0], hub } : new object[] { hub, hub[0] };
                return session;
            }

            for (int i = 0; i < handles; i++)
            {
                Hold(Create(i), GCHandleType.Normal);
            }

            for (int i = 0; i < 32; i++)
            {
                StaticSlot(i).SetValue(null, Create(i));
            }

            Park(workers, Create);
            return new
            {
                expectedRetainers = new[] { "stack", "Slot<T>.<Value>k__BackingField", "strong handle" },
                catalog = _param == 28 ? "Catalog.<Entries>k__BackingField" : null,
                workers,
                statics = 32,
                handles,
                hubObjects = _scale
            };
        }

        // Implemented only in the linked test assembly; the sample has no observer.
        partial void ObserveWorker(object target);

        private void ClearStatics()
        {
            if (_param is 27 or 28)
            {
                Catalog.Entries = null;
                for (int i = 0; i < 32; i++)
                {
                    StaticSlot(i).SetValue(null, null);
                }
            }
            else if (_param == 29)
            {
                Primary.Cache = null;
                Primary.Decoy = null;
                Secondary.Cache = null;
            }
        }

        private void Park(int count, Func<int, object> create)
        {
            _ready = new CountdownEvent(count);
            for (int i = 0; i < count; i++)
            {
                var thread = new Thread(ParkWorker) { IsBackground = true };
                thread.Start(create(i));
                _threads.Add(thread);
            }

            if (!_ready.Wait(TimeSpan.FromSeconds(30)))
            {
                throw new TimeoutException("Reference workload workers were not ready.");
            }
        }

        [MethodImpl(MethodImplOptions.NoInlining)]
        private void ParkWorker(object target)
        {
            ObserveWorker(target);
            _ready.Signal();
            _release.Wait();
            GC.KeepAlive(target);
        }

        private object BuildDiverse()
        {
            Require("shared", "disjoint");
            if (_scale < 2)
            {
                throw new ArgumentException("Two groups need at least two items.");
            }

            var groups = new[] { new Session[_scale / 2], new Session[_scale - (_scale / 2)] };
            var types = SessionTypes(64);
            int index = _random.Next(types.Length);
            foreach (var group in groups)
            {
                for (int i = 0; i < group.Length; i++)
                {
                    group[i] = (Session)Activator.CreateInstance(types[index++ % types.Length]);
                }
            }

            // Same objects and number of edges. Change only which group is referenced.
            for (int i = 0; i < 2; i++)
            {
                Hold(new Session { Target = new[] { groups[i], groups[_variant == "shared" ? 1 - i : i] } }, GCHandleType.Normal);
            }

            return new { expectedRetainer = "two strong handles", items = _scale, types = Math.Min(64, _scale) };
        }

        internal static class Primary
        {
            public static Payload[] Cache { get; set; }
            public static Payload[] Decoy { get; set; }
        }

        internal static class Secondary
        {
            public static Session Cache { get; set; }
        }

        internal static class Catalog
        {
            public static Payload[] Entries { get; set; }
        }

        internal sealed class Payload
        {
            public object Parent { get; set; }
            public Payload[] Catalog { get; set; }
        }

        internal class Session
        {
            public object Target { get; set; }
        }

        internal sealed class Session<T> : Session
        {
        }

        private static class Slot<T>
        {
            public static Session Value { get; set; }
        }
    }
}
#endif
