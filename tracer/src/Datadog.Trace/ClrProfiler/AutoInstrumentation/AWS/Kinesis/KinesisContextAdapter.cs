// <copyright file="KinesisContextAdapter.cs" company="Datadog">
// Unless explicitly stated otherwise all files in this repository are licensed under the Apache 2 License.
// This product includes software developed at Datadog (https://www.datadoghq.com/). Copyright 2017 Datadog, Inc.
// </copyright>

#nullable enable

using System;
using System.Collections.Generic;
using System.Linq;
using Datadog.Trace.Headers;

namespace Datadog.Trace.ClrProfiler.AutoInstrumentation.AWS.Kinesis
{
    internal readonly struct KinesisContextAdapter : IHeadersCollection, IBinaryHeadersCollection
    {
        private readonly Dictionary<string, string> headers = new Dictionary<string, string>();

        public KinesisContextAdapter()
        {
        }

        public Dictionary<string, object> GetDictionary()
        {
            return headers.ToDictionary(kvp => kvp.Key, kvp => (object)kvp.Value);
        }

        public IEnumerable<string> GetValues(string name)
        {
            if (headers.TryGetValue(name, out var value))
            {
                return [value];
            }

            return Enumerable.Empty<string>();
        }

        public void Set(string name, string value)
        {
            headers[name] = value;
        }

        public void Add(string name, string value)
        {
            headers[name] = value;
        }

        public void Remove(string name)
        {
            headers.Remove(name);
        }

        public byte[]? TryGetLastBytes(string name)
        {
            if (headers.TryGetValue(name, out var value))
            {
                return Convert.FromBase64String(value);
            }

            return [];
        }

        public void Add(string name, byte[] value)
        {
            Add(name, Convert.ToBase64String(value));
        }
    }
}
