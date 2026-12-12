// <copyright file="ReferenceWorkload.Graphs.cs" company="Datadog">
// Unless explicitly stated otherwise all files in this repository are licensed under the Apache 2 License.
// This product includes software developed at Datadog (https://www.datadoghq.com/). Copyright 2022 Datadog, Inc.
// </copyright>

#if NET6_0_OR_GREATER
using System;
using System.Collections.Generic;
using System.Globalization;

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

            CheckBudget((48L * _scale) + (80L * Math.Min(_scale, 2_000_000)));
            int entries = Math.Min(50_000, _scale);
            int third = _variant == "early" ? 0 : _variant == "late" ? 2 : 1;
            int rare = _random.Next(third * entries / 3, (third + 1) * entries / 3);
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
            return new { expectedRetainer = "Root.Dictionary -> Session.Target -> RarePayload", rareIndex = rare, entries, slots, typeCount };
        }

        private object BuildChain()
        {
            Require("single", "double", "cycle", "rediscover");
            var head = new Link();
            var tail = head;
            for (int i = 1; i < _scale; i++)
            {
                tail.Next = new Link { Previous = _variant == "double" ? tail : null };
                tail = tail.Next;
            }

            if (_variant == "cycle")
            {
                tail.Next = head;
            }

            // A second shallow route to the *same* tail exposes depth-limited rediscovery.
            Root = new[] { head, _variant == "rediscover" ? tail : null };
            return new { expectedRetainer = "Root[0] -> Link", nodes = _scale, shallowTail = _variant == "rediscover" };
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
