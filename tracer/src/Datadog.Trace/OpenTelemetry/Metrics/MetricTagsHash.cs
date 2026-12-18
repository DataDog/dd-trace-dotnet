// <copyright file="MetricTagsHash.cs" company="Datadog">
// Unless explicitly stated otherwise all files in this repository are licensed under the Apache 2 License.
// This product includes software developed at Datadog (https://www.datadoghq.com/). Copyright 2017 Datadog, Inc.
// </copyright>

#if NET6_0_OR_GREATER

#nullable enable

using System;
using System.Collections.Generic;
using System.Runtime.InteropServices;
using Datadog.Trace.OpenTelemetry.Common;
using Datadog.Trace.Util;

namespace Datadog.Trace.OpenTelemetry.Metrics;

/// <summary>
/// Computes a 64-bit FNV hash of the OTLP types and values of a set of metric attributes (tags), used as the
/// dictionary key that identifies a unique <see cref="MetricPoint"/> stream. Tags are sorted by
/// key (ordinal) before hashing so that the same attribute set produces the same
/// hash regardless of the order the attributes were supplied in.
/// </summary>
internal static class MetricTagsHash
{
    private const FnvHash64.Version HashVersion = FnvHash64.Version.V1A;

    private static readonly IComparer<KeyValuePair<string, object?>> KeyComparer =
        Comparer<KeyValuePair<string, object?>>.Create(static (a, b) => string.CompareOrdinal(a.Key, b.Key));

    // These are the AnyValue oneof field numbers; zero represents an unset value.
    private enum AnyValueType
    {
        Unset = 0,
        String = 1,
        Bool = 2,
        Int = 3,
        Double = 4,
        Array = 5,
        Bytes = 7,
    }

    public static ulong Compute(ReadOnlySpan<KeyValuePair<string, object?>> tags)
    {
        var len = tags.Length;
        if (len == 0)
        {
            return FnvHash64.Empty;
        }

        var hash = FnvHash64.Empty;

        // No need to allocate to sort if only a single item
        if (len == 1)
        {
            return HashPair(tags[0], hash);
        }

        var sorted = ArrayPool<KeyValuePair<string, object?>>.Shared.Rent(len);
        try
        {
            tags.CopyTo(sorted);
            Array.Sort(sorted, 0, len, KeyComparer);

            for (var i = 0; i < len; i++)
            {
                hash = HashPair(sorted[i], hash);
            }

            return hash;
        }
        finally
        {
            ArrayPool<KeyValuePair<string, object?>>.Shared.Return(sorted);
        }
    }

    private static ulong HashPair(KeyValuePair<string, object?> tag, ulong hash)
        => HashValue(tag.Value, HashChars(tag.Key, hash));

    private static ulong HashValue(object? value, ulong hash, bool expandArrays = true)
    {
        // Use the same dispatch as serialization, including its invariant string fallback and
        // one-level array expansion. CLR types that encode identically must share an identity.
        var sink = new AnyValueHashSink(hash);
        OtlpAnyValueMapper.Write(ref sink, value, expandArrays);
        return sink.Hash;
    }

    // The hash is only an in-process dictionary key for a MetricPoint stream; it is never persisted or
    // compared across processes. So rather than transcoding to UTF-8 (as FnvHash64's string overloads
    // do), we hash the raw UTF-16 char bytes directly, which avoids the encoding step. We include the
    // length of the char bytes as a prefix to avoid collisions.
    private static ulong HashChars(ReadOnlySpan<char> chars, ulong hash)
    {
        hash = HashInt(chars.Length, hash);
        return FnvHash64.GenerateHash(MemoryMarshal.AsBytes(chars), HashVersion, hash);
    }

    // Hashes an int as fixed-width bytes. Used to length-prefix each field so the hashed byte stream
    // is deterministically decodable; endianness is irrelevant as the hash is only used in-process.
    private static ulong HashInt(int value, ulong hash)
    {
        Span<byte> bytes = stackalloc byte[sizeof(int)];
        BitConverter.TryWriteBytes(bytes, value);
        return FnvHash64.GenerateHash(bytes, HashVersion, hash);
    }

    private static ulong HashLong(long value, ulong hash)
    {
        Span<byte> bytes = stackalloc byte[sizeof(long)];
        BitConverter.TryWriteBytes(bytes, value);
        return FnvHash64.GenerateHash(bytes, HashVersion, hash);
    }

    private struct AnyValueHashSink : IOtlpAnyValueSink
    {
        private readonly ulong _initialHash;

        public AnyValueHashSink(ulong hash)
        {
            _initialHash = hash;
            // The mapper writes nothing for null (or a fallback that returns null).
            Hash = HashInt((int)AnyValueType.Unset, hash);
        }

        public ulong Hash { readonly get; private set; }

        public void WriteString(string value)
            => Hash = HashChars(value, HashInt((int)AnyValueType.String, _initialHash));

        public void WriteChar(char value)
        {
            ReadOnlySpan<char> chars = [value];
            Hash = HashChars(chars, HashInt((int)AnyValueType.String, _initialHash));
        }

        public void WriteBool(bool value)
            => Hash = HashInt(value ? 1 : 0, HashInt((int)AnyValueType.Bool, _initialHash));

        public void WriteInt(long value)
            => Hash = HashLong(value, HashInt((int)AnyValueType.Int, _initialHash));

        public void WriteDouble(double value)
            => Hash = HashLong(BitConverter.DoubleToInt64Bits(value), HashInt((int)AnyValueType.Double, _initialHash));

        public void WriteBytes(byte[] value)
        {
            var hash = HashInt(value.Length, HashInt((int)AnyValueType.Bytes, _initialHash));
            Hash = FnvHash64.GenerateHash(value, HashVersion, hash);
        }

        public void WriteArray(Array value)
        {
            var hash = HashInt(value.Length, HashInt((int)AnyValueType.Array, _initialHash));
            foreach (var item in value)
            {
                hash = HashValue(item, hash, expandArrays: false);
            }

            Hash = hash;
        }
    }
}
#endif
