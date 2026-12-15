// <copyright file="ReferenceTreeComparator.cs" company="Datadog">
// Unless explicitly stated otherwise all files in this repository are licensed under the Apache 2 License.
// This product includes software developed at Datadog (https://www.datadoghq.com/). Copyright 2022 Datadog, Inc.
// </copyright>

using System.Runtime.CompilerServices;
using System.Text.Json;

namespace ReferenceChainModel;

/// <summary>
/// Compares v1 counted output. Only the caller can establish that two complete
/// walks had the same ordered roots, snapshot and metadata cache state.
/// </summary>
public static class ReferenceTreeComparator
{
    /// <summary>
    /// Compare two JSON or DDRT files. Supply both histogram paths or neither.
    /// Malformed inputs throw rather than returning a match.
    /// </summary>
    public static Comparison CompareFiles(string expected, string actual, string? expectedHistogram = null, string? actualHistogram = null)
    {
        if ((expectedHistogram is null) != (actualHistogram is null))
        {
            throw new ArgumentException("Supply both histogram paths or neither.", expectedHistogram is null ? nameof(expectedHistogram) : nameof(actualHistogram));
        }

        var trees = Compare(ReferenceTreeLoader.LoadFromFile(expected), ReferenceTreeLoader.LoadFromFile(actual));
        return expectedHistogram is not null && actualHistogram is not null
                   ? trees with { HistogramDifferences = Diff(ReadHistogram(expectedHistogram), ReadHistogram(actualHistogram)) }
                   : trees;
    }

    /// <summary>
    /// Compare preloaded trees independently of file I/O and histogram validation.
    /// </summary>
    public static Comparison Compare(ReferenceTree expected, ReferenceTree actual) =>
        new(Diff(Index(expected), Index(actual)), null);

    /// <summary>
    /// Opt-in validation cost only. No file or timing result establishes a valid
    /// acceptance reservation. Persist the returned record with the trial inputs.
    /// </summary>
    public static Measurement MeasureFiles(string label, string expected, string actual, TimeProvider? clock = null)
    {
        const string prefix = "rc-m4-";
        if (!label.StartsWith(prefix, StringComparison.Ordinal) || label.AsSpan(prefix.Length).IsWhiteSpace())
        {
            throw new ArgumentException("Expected rc-m4- followed by a variant label.", nameof(label));
        }

        clock ??= TimeProvider.System;
        var start = clock.GetTimestamp();
        var before = ReferenceTreeLoader.LoadFromFile(expected);
        var after = ReferenceTreeLoader.LoadFromFile(actual);
        var loaded = clock.GetTimestamp();
        var result = Compare(before, after);
        var compared = clock.GetTimestamp();
        return new(label, clock.GetElapsedTime(start, loaded).TotalMilliseconds, clock.GetElapsedTime(loaded, compared).TotalMilliseconds, result);
    }

    private static List<Difference> Diff(Node[] expected, Node[] actual)
    {
        List<Difference> differences = [];
        List<string> path = [];
        CompareSiblings(expected, actual);
        return differences;

        // Merge sorted siblings. Only materialize full paths for disagreements:
        // large equal trees may have long, heavily repeated prefixes.
        void CompareSiblings(Node[] left, Node[] right)
        {
            RuntimeHelpers.EnsureSufficientExecutionStack();
            var i = 0;
            var j = 0;
            string? previous = null;
            var ordinal = 0;
            while (i < left.Length || j < right.Length)
            {
                var order = i == left.Length ? 1 : j == right.Length ? -1 : string.CompareOrdinal(left[i].Label, right[j].Label);
                var label = order <= 0 ? left[i].Label : right[j].Label;
                var before = order <= 0 ? left[i++] : null;
                var after = order >= 0 ? right[j++] : null;
                ordinal = label == previous ? ordinal + 1 : 0;
                previous = label;
                path.Add(ordinal == 0 ? label : $"{label}#{ordinal}");
                if (before?.Value != after?.Value)
                {
                    differences.Add(new(string.Join("/", path), before?.Value, after?.Value));
                }

                CompareSiblings(before?.Children ?? [], after?.Children ?? []);
                path.RemoveAt(path.Count - 1);
            }
        }
    }

    private static Node[] Index(ReferenceTree tree)
    {
        if (tree.Version != 1)
        {
            throw new InvalidDataException($"Unsupported reference tree version {tree.Version}.");
        }

        foreach (var root in tree.Roots)
        {
            if (root.InstanceCount <= 0 || !RootCategoryHelper.IsValidCategory(root.CategoryCode))
            {
                throw new InvalidDataException("Invalid root instance count or category.");
            }
        }

        // Quote each component so punctuation inside a name cannot create a path.
        var names = tree.TypeTable.Select(name => JsonSerializer.Serialize(name)).ToArray();
        return Canonicalize(tree.Roots);

        Node[] Canonicalize(IReadOnlyList<ReferenceNode> siblings)
        {
            // Binary input can be arbitrarily deep. Fail the comparison safely
            // if the remaining stack cannot accommodate another recursive call.
            RuntimeHelpers.EnsureSufficientExecutionStack();
            if (siblings.Count == 0)
            {
                return [];
            }

            var nodes = new Node[siblings.Count];
            for (var i = 0; i < nodes.Length; i++)
            {
                var node = siblings[i];
                if ((uint)node.TypeIndex >= tree.TypeTable.Count || tree.TypeTable[node.TypeIndex] is null or "" ||
                    node.InstanceCount < 0 || node.TotalSize < 0)
                {
                    throw new InvalidDataException($"Invalid type index, count or size at type index {node.TypeIndex}.");
                }

                var label = node is ReferenceRootNode root
                                ? JsonSerializer.Serialize<string?[]>([root.CategoryCode, root.FieldName, tree.TypeTable[node.TypeIndex]])
                                : names[node.TypeIndex];
                nodes[i] = new(label, new(node.InstanceCount, node.TotalSize), Canonicalize(node.Children));
            }

            Array.Sort(nodes);
            return nodes;
        }
    }

    private static Node[] ReadHistogram(string path)
    {
        using var stream = File.OpenRead(path);
        using var document = JsonDocument.Parse(stream);
        if (document.RootElement.ValueKind != JsonValueKind.Array)
        {
            throw new InvalidDataException("Expected an array of histogram rows.");
        }

        var entries = document.RootElement.EnumerateArray().Select(row =>
        {
            if (row.ValueKind != JsonValueKind.Array || row.GetArrayLength() != 3 ||
                row[0].ValueKind != JsonValueKind.String || row[0].GetString() is not { Length: > 0 } type ||
                row[1].ValueKind != JsonValueKind.Number || !row[1].TryGetInt64(out var instances) || instances < 0 ||
                row[2].ValueKind != JsonValueKind.Number || !row[2].TryGetInt64(out var bytes) || bytes < 0)
            {
                throw new InvalidDataException("Expected [type, instance count, total bytes] in histogram.");
            }

            return new Node(JsonSerializer.Serialize(type), new(instances, bytes), []);
        });
        return entries.Order().ToArray();
    }

    public readonly record struct Totals(long Instances, long Bytes);

    public sealed record Measurement(string Label, double LoadMs, double CompareMs, Comparison Result)
    {
        public bool ValidForAcceptance => false;

        public string ValidityReason => Result.TreeMatches ? "Validation only; reservation unverified." : "Counted trees differ.";
    }

    public sealed record Difference(string Path, Totals? Expected, Totals? Actual);

    public sealed record Comparison(IReadOnlyList<Difference> TreeDifferences, IReadOnlyList<Difference>? HistogramDifferences)
    {
        public bool TreeMatches => TreeDifferences.Count == 0;

        // Unknown when histograms were omitted. A tree isn't a heap histogram.
        public bool? HistogramMatches => HistogramDifferences is null ? null : HistogramDifferences.Count == 0;

        // Neither wire format preserves object addresses or individual owners.
        public bool? ObjectPathsMatch => null;

        public bool? UniqueIdentitiesMatch => null;
    }

    // Distinct ClassIDs can resolve to identical names. Sort ties by the whole
    // subtree so neither row order nor merging same-name siblings can hide loss.
    private sealed record Node(string Label, Totals Value, Node[] Children) : IComparable<Node>
    {
        public int CompareTo(Node? other)
        {
            if (other is null)
            {
                return 1;
            }

            var order = string.CompareOrdinal(Label, other.Label);
            if (order == 0)
            {
                order = Value.Instances.CompareTo(other.Value.Instances);
            }

            if (order == 0)
            {
                order = Value.Bytes.CompareTo(other.Value.Bytes);
            }

            if (order != 0)
            {
                return order;
            }

            RuntimeHelpers.EnsureSufficientExecutionStack();
            return Children.AsSpan().SequenceCompareTo(other.Children);
        }
    }
}
