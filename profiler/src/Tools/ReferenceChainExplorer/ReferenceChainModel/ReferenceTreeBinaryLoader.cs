// <copyright file="ReferenceTreeBinaryLoader.cs" company="Datadog">
// Unless explicitly stated otherwise all files in this repository are licensed under the Apache 2 License.
// This product includes software developed at Datadog (https://www.datadoghq.com/). Copyright 2022 Datadog, Inc.
// </copyright>

using System.Text;

namespace ReferenceChainModel;

/// <summary>
/// Loads a <see cref="ReferenceTree"/> from the binary varint DFS format.
/// Wire format documented in docs/reference-tree-serialization-formats.md.
/// Uses <see cref="BinaryReader.Read7BitEncodedInt"/> for varint decoding.
/// </summary>
public static class ReferenceTreeBinaryLoader
{
    private static readonly byte[] Magic = "DDRT"u8.ToArray();

    // Maps RootCategory ordinal (0-8) to single-letter category code used by the model.
    private static readonly string[] CategoryCodes = ["K", "S", "F", "H", "P", "W", "R", "O", "?"];

    public static ReferenceTree LoadFromFile(string path)
    {
        using var stream = File.OpenRead(path);
        return Load(stream);
    }

    public static ReferenceTree Load(Stream stream)
    {
        using var reader = new BinaryReader(stream, new UTF8Encoding(false, true), leaveOpen: true);

        var magic = reader.ReadBytes(4);
        if (magic.Length < 4 || magic[0] != Magic[0] || magic[1] != Magic[1] || magic[2] != Magic[2] || magic[3] != Magic[3])
        {
            throw new InvalidDataException("Invalid binary reference tree: missing DDRT magic bytes.");
        }

        int version = reader.Read7BitEncodedInt();
        int typeCount = ReadCount(reader, 1);
        int rootCount = ReadCount(reader, 6);

        var typeTable = new string[typeCount];
        for (int i = 0; i < typeCount; i++)
        {
            typeTable[i] = reader.ReadString();
        }

        var roots = new List<ReferenceRootNode>(rootCount);
        for (int i = 0; i < rootCount; i++)
        {
            roots.Add(ReadRootNode(reader));
        }

        if (stream.CanSeek && stream.Position != stream.Length)
        {
            throw new InvalidDataException("Trailing data after binary reference tree.");
        }

        return new ReferenceTree(version, typeTable, roots);
    }

    private static int ReadCount(BinaryReader reader, int minimumBytes)
    {
        var count = reader.Read7BitEncodedInt();
        var stream = reader.BaseStream;
        if (count < 0 || (stream.CanSeek && count > (stream.Length - stream.Position) / minimumBytes))
        {
            throw new InvalidDataException("Invalid binary reference tree entry count.");
        }

        return count;
    }

    private static ReferenceRootNode ReadRootNode(BinaryReader reader)
    {
        int typeIndex = reader.Read7BitEncodedInt();
        byte categoryByte = reader.ReadByte();
        long instanceCount = reader.Read7BitEncodedInt64();
        long totalSize = reader.Read7BitEncodedInt64();

        var field = reader.ReadString();
        string? fieldName = field.Length == 0 ? null : field;
        if (categoryByte >= CategoryCodes.Length)
        {
            throw new InvalidDataException("Invalid binary root category.");
        }

        string categoryCode = CategoryCodes[categoryByte];

        return new ReferenceRootNode(typeIndex, instanceCount, totalSize, categoryCode, fieldName, ReadChildren(reader));
    }

    private static IReadOnlyList<ReferenceNode> ReadChildren(BinaryReader reader)
    {
        int count = ReadCount(reader, 4);
        if (count == 0)
        {
            return Array.Empty<ReferenceNode>();
        }

        // DDRT is preorder. Inline value types can extend beyond the traversal
        // depth, so resume each unfinished sibling list on an explicit stack.
        var children = new List<ReferenceNode>();
        var pending = new Stack<(List<ReferenceNode> Siblings, int Remaining)>();
        pending.Push((children, count));
        while (pending.TryPop(out var frame))
        {
            var type = reader.Read7BitEncodedInt();
            var instances = reader.Read7BitEncodedInt64();
            var bytes = reader.Read7BitEncodedInt64();
            var childCount = ReadCount(reader, 4);
            if (frame.Remaining > 1)
            {
                pending.Push((frame.Siblings, frame.Remaining - 1));
            }

            List<ReferenceNode>? descendants = null;
            if (childCount > 0)
            {
                descendants = [];
                pending.Push((descendants, childCount));
            }

            frame.Siblings.Add(new ReferenceNode(type, instances, bytes, descendants is null ? [] : descendants));
        }

        return children;
    }
}
