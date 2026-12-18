// <copyright file="ReferenceWorkload.Graphs.cs" company="Datadog">
// Unless explicitly stated otherwise all files in this repository are licensed under the Apache 2 License.
// This product includes software developed at Datadog (https://www.datadoghq.com/). Copyright 2022 Datadog, Inc.
// </copyright>

#if NET6_0_OR_GREATER
using System;
using System.Collections.Generic;
using System.Globalization;
using System.Runtime.InteropServices;

namespace Samples.Computer01
{
    internal sealed partial class ReferenceWorkload
    {
        private object BuildWide()
        {
            bool grouped = _variant.StartsWith("grouped-", StringComparison.Ordinal);
            int typeCount = 1;
            if (grouped || _variant.StartsWith("alternating-", StringComparison.Ordinal))
            {
                typeCount = Suffix(grouped ? "grouped" : "alternating", 1, 16);
                if (typeCount is not (1 or 4 or 5 or 16) || typeCount > _scale)
                {
                    throw InvalidVariant();
                }
            }
            else
            {
                Require("early", "middle", "late", "string", "string-null", "string-alias", "string-null-alias", "object", "object-null", "object-alias", "object-null-alias");
            }

            if (_scale < 3 && _variant is "early" or "middle" or "late")
            {
                throw new ArgumentException("Three placement bands require at least three entries.");
            }

            CheckBudget((48L * _scale) + (80L * Math.Min(_scale, 2_000_000)));
            int entries = Math.Min(50_000, _scale);
            int third = _variant == "early" ? 0 : _variant == "late" ? 2 : 1;

            // The native walker queues dictionary values in entry order, then pops
            // those sessions LIFO before discovering their children.
            int rareOrdinal = _random.Next(third * entries / 3, (third + 1) * entries / 3);
            int rare = entries - 1 - rareOrdinal;
            var dictionary = new Dictionary<int, Session>(entries);
            for (int i = 0; i < entries; i++)
            {
                dictionary.Add(i, new Session { Target = i == rare ? new RarePayload() : new Payload() });
            }

            int slots = Math.Min(_scale, 2_000_000);
            object[] strings = _variant.StartsWith("object", StringComparison.Ordinal) ? new object[slots] : new string[slots];
            bool nulls = _variant.Contains("-null", StringComparison.Ordinal);
            bool aliases = _variant.EndsWith("-alias", StringComparison.Ordinal);
            for (int i = 0; i < slots; i++)
            {
                if (!nulls || (i % 2) == 0)
                {
                    strings[i] = aliases ? "alias" : i.ToString(CultureInfo.InvariantCulture);
                }
            }

            var sparse = new object[slots];
            var structs = new Entry[slots];
            for (int i = 0; i < slots; i += 128)
            {
                sparse[i] = new Payload();
                structs[i] = new Entry { Target = sparse[i] };
            }

            var items = new List<Session>(_scale);
            var types = SessionTypes(typeCount);

            // Allocate in alternating order for both layouts, even for uneven groups.
            for (int i = 0; i < _scale; i++)
            {
                items.Add(null);
            }

            for (int i = 0; i < _scale; i++)
            {
                int type = i % typeCount;
                int offset = (type * (_scale / typeCount)) + Math.Min(type, _scale % typeCount);
                items[grouped ? offset + (i / typeCount) : i] = (Session)Activator.CreateInstance(types[type]);
            }

            Root = new Wide
            {
                Items = items,
                Strings = strings,
                Matrix = new[] { sparse, new object[slots] },
                Structs = structs,
                Dictionary = dictionary
            };
            return new { expectedRetainer = "Root.Dictionary -> Session.Target -> RarePayload", rareIndex = rare, rareOrdinal, entries, slots, typeCount };
        }

        private object BuildChain()
        {
            Require("single", "double", "cycle", "rediscover");
            const int depthLimit = 128;
            if (_variant == "rediscover" && _scale < depthLimit)
            {
                throw new ArgumentException("Depth-limited rediscovery requires at least 128 links.");
            }

            var head = new Link();
            var tail = head;
            Link boundary = null;
            for (int i = 1; i < _scale; i++)
            {
                tail.Next = new Link { Previous = _variant == "double" ? tail : null };
                tail = tail.Next;
                if (i == depthLimit - 1)
                {
                    boundary = tail;
                }
            }

            if (_variant == "cycle")
            {
                tail.Next = head;
            }

            if (_variant == "rediscover")
            {
                // The handle fixes the array at depth 1. The second slot drains first:
                // link 128 is marked at depth 129 but not expanded. Only then does
                // the first slot's wrapper expose the same address at depth 3.
                Hold(new object[] { new Session { Target = boundary }, head }, GCHandleType.Normal);
                return new { expectedRetainer = "strong handle -> array", nodes = _scale, deepDepth = depthLimit + 1, shallowDepth = 3 };
            }

            Root = new Link[] { head, null };
            return new { expectedRetainer = "Root[0] -> Link", nodes = _scale, shallowTail = false };
        }

        internal struct Entry
        {
            public object Target { get; set; }
        }

        internal sealed class Wide
        {
            public List<Session> Items { get; set; }
            public object[] Strings { get; set; }
            public object[][] Matrix { get; set; }
            public Entry[] Structs { get; set; }
            public Dictionary<int, Session> Dictionary { get; set; }
        }

        internal sealed class Link
        {
            public Payload Data { get; } = new();
            public Link Previous { get; set; }
            public Link Next { get; set; }
        }

        internal sealed class RarePayload
        {
        }
    }
}
#endif
