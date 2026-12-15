// <copyright file="ReferenceTreeComparatorTest.cs" company="Datadog">
// Unless explicitly stated otherwise all files in this repository are licensed under the Apache 2 License.
// This product includes software developed at Datadog (https://www.datadoghq.com/). Copyright 2022 Datadog, Inc.
// </copyright>

using System;
using System.IO;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using FluentAssertions;
using ReferenceChainModel;
using Xunit;

namespace Datadog.Profiler.IntegrationTests.ReferenceChain;

public class ReferenceTreeComparatorTest
{
    private static readonly string Fixtures = Path.Combine(AppContext.BaseDirectory, "ReferenceChain", "Fixtures");
    private static readonly string Legacy = Path.Combine(Fixtures, "legacy.json");
    private static readonly string Histogram = Path.Combine(Fixtures, "histogram.json");

    // Hand-encoded DDRT v1: same as legacy.json with the roots, children and
    // table permuted. A varint count of 256 is two bytes (80 02).
    private static readonly byte[] Binary =
    [
        .. "DDRT"u8, 1, 4, 2,
        9, .. "App.Cache"u8, 11, .. "Other.Cache"u8, 3, .. "Hub"u8, 4, .. "Rare"u8,
        0, 0, 1, 0, 0, 0,
        0, 1, 3, 0, 6, .. "_first"u8, 2,
        1, 1, 0, 0,
        2, 0x80, 2, 0, 1,
        3, 1, 0, 0
    ];

    [Fact]
    public void LegacyMatchesItselfAndReorderedBinaryWithoutInferringIdentities()
    {
        var result = ReferenceTreeComparator.CompareFiles(Legacy, Legacy, Histogram, Histogram);
        result.TreeMatches.Should().BeTrue();
        result.HistogramMatches.Should().BeTrue();
        result.ObjectPathsMatch.Should().BeNull();
        result.UniqueIdentitiesMatch.Should().BeNull();

        using var stream = new MemoryStream(Binary);
        var binary = ReferenceTreeBinaryLoader.Load(stream);
        var comparison = ReferenceTreeComparator.Compare(ReferenceTreeLoader.LoadFromFile(Legacy), binary);
        comparison.TreeDifferences.Should().BeEmpty();
        comparison.HistogramMatches.Should().BeNull();
    }

    [Fact]
    public void MeasuresOnlyPreloadedComparisonAndKeepsAcceptanceUnverified()
    {
        const string label = "rc-m4-legacy-fixture-1-test-0-1";
        var row = ReferenceTreeComparator.MeasureFiles(label, Legacy, Legacy, new FixtureClock());
        row.Label.Should().Be(label);
        row.LoadMs.Should().Be(13);
        row.CompareMs.Should().Be(2);
        row.Result.TreeMatches.Should().BeTrue();
        row.ValidForAcceptance.Should().BeFalse();
        row.ValidityReason.Should().Contain("unverified");
        Action badLabel = () => ReferenceTreeComparator.MeasureFiles("rc-m4-", Legacy, Legacy, new FixtureClock());
        badLabel.Should().Throw<ArgumentException>();
    }

    [Fact]
    public void RecordsMismatchAndRejectsInvalidNameBytesInFiles()
    {
        var file = Path.GetTempFileName();
        try
        {
            var bytes = File.ReadAllBytes(Legacy);
            var name = bytes.AsSpan().IndexOf("App.Cache"u8);
            bytes[name] = (byte)'B';
            File.WriteAllBytes(file, bytes);
            var row = ReferenceTreeComparator.MeasureFiles("rc-m4-changed-fixture-1-test-0-1", Legacy, file, new FixtureClock());
            row.Result.TreeMatches.Should().BeFalse();
            row.ValidForAcceptance.Should().BeFalse();
            row.ValidityReason.Should().Contain("differ");

            bytes[name] = 0xff;
            File.WriteAllBytes(file, bytes);
            Action compare = () => ReferenceTreeComparator.CompareFiles(file, file);
            compare.Should().Throw<DecoderFallbackException>();
        }
        finally
        {
            File.Delete(file);
        }
    }

    [Fact]
    public void ReadsDeepBinarySubtreeAndResumesItsSibling()
    {
        using var stream = new MemoryStream();
        stream.Write([.. "DDRT"u8, 1, 1, 1, 1, (byte)'A', 0, 0, 1, 0, 0, 2]);
        for (var i = 0; i < 300; i++)
        {
            stream.Write([0, 1, 0, 1]);
        }

        stream.Write([0, 2, 0, 0, 0, 3, 0, 0]);
        stream.Position = 0;
        var tree = ReferenceTreeBinaryLoader.Load(stream);
        var siblings = tree.Roots[0].Children;
        siblings[1].InstanceCount.Should().Be(3);
        var node = siblings[0];
        for (var i = 0; i < 300; i++)
        {
            node = node.Children[0];
        }

        node.InstanceCount.Should().Be(2);
        node.Children.Should().BeEmpty();
        ReferenceTreeComparator.Compare(tree, tree).TreeMatches.Should().BeTrue();
    }

    [Fact]
    public void SeparatesHistogramLossFromTreeParity()
    {
        var result = ReferenceTreeComparator.CompareFiles(Legacy, Legacy, Histogram, Path.Combine(Fixtures, "changed-histogram.json"));
        result.TreeMatches.Should().BeTrue();
        result.HistogramMatches.Should().BeFalse();
        var change = result.HistogramDifferences.Should().ContainSingle().Which;
        change.Path.Should().Contain("Rare");
        change.Expected.Value.Bytes.Should().Be(32);
        change.Actual.Value.Bytes.Should().Be(40);
        var withoutHistograms = ReferenceTreeComparator.CompareFiles(Legacy, Legacy);
        withoutHistograms.HistogramMatches.Should().BeNull();
        withoutHistograms.HistogramDifferences.Should().BeNull();
    }

    [Fact]
    public void RejectsUnpairedHistogramPaths()
    {
        Action expectedOnly = () => ReferenceTreeComparator.CompareFiles(Legacy, Legacy, expectedHistogram: Histogram);
        Action actualOnly = () => ReferenceTreeComparator.CompareFiles(Legacy, Legacy, actualHistogram: Histogram);
        expectedOnly.Should().ThrowExactly<ArgumentException>().WithParameterName("actualHistogram");
        actualOnly.Should().ThrowExactly<ArgumentException>().WithParameterName("expectedHistogram");
    }

    [Theory]
    [InlineData("""[["Hub",1]]""")]
    [InlineData("""[["",1,32]]""")]
    [InlineData("""[[null,1,32]]""")]
    [InlineData("""[["Hub",-1,32]]""")]
    [InlineData("""[["Hub",1,-1]]""")]
    [InlineData("""[["Hub","1",32]]""")]
    [InlineData("""[["Hub",1,0.5]]""")]
    [InlineData("[{}]")]
    [InlineData("{}")]
    public void RejectsMalformedHistogram(string json)
    {
        var file = Path.GetTempFileName();
        try
        {
            File.WriteAllText(file, json);
            Action compare = () => ReferenceTreeComparator.CompareFiles(Legacy, Legacy, Histogram, file);
            compare.Should().Throw<InvalidDataException>();
        }
        finally
        {
            File.Delete(file);
        }
    }

    [Theory]
    [InlineData("missing field", "_first")]
    [InlineData("extra count", "Hub")]
    [InlineData("false hub link", "Other.Cache")]
    [InlineData("lost root", "\"K\"")]
    [InlineData("dropped rare path", "Rare")]
    [InlineData("changed size", "Hub")]
    [InlineData("changed category", "\"K\"")]
    [InlineData("changed namespace", "Other.Cache")]
    public void RejectsPlantedDifferences(string error, string expectedPath)
    {
        var candidate = JsonNode.Parse(File.ReadAllText(Legacy));
        var roots = candidate["r"].AsArray();
        var children = roots[0]["ch"].AsArray();
        switch (error)
        {
            case "missing field":
                roots[0].AsObject().Remove("fn");
                break;
            case "extra count":
                children[0]["ic"] = 257;
                break;
            case "false hub link":
                // Move the edge without changing totals by type.
                children[1]["ch"] = new JsonArray(children[0].DeepClone());
                children.RemoveAt(0);
                break;
            case "lost root":
                roots.RemoveAt(1);
                break;
            case "dropped rare path":
                children[0].AsObject().Remove("ch");
                break;
            case "changed size":
                children[0]["ts"] = 16;
                break;
            case "changed category":
                roots[1]["c"] = "H";
                break;
            case "changed namespace":
                candidate["tt"][3] = "App.Cache";
                break;
            default:
                throw new ArgumentOutOfRangeException(nameof(error));
        }

        using var stream = new MemoryStream(Binary);
        var result = ReferenceTreeComparator.Compare(ReferenceTreeBinaryLoader.Load(stream), ReferenceTreeLoader.Load(candidate.ToJsonString()));
        result.TreeMatches.Should().BeFalse();
        result.TreeDifferences.Should().Contain(d => d.Path.Contains(expectedPath, StringComparison.Ordinal));
    }

    [Fact]
    public void KeepsDuplicateNamesAndTheirSubtreesSeparate()
    {
        const string first = """{"t":1,"ic":1,"ch":[{"t":3,"ic":1}]}""";
        const string second = """{"t":2,"ic":1,"ch":[{"t":4,"ic":1}]}""";
        var reference = Tree(first, second);
        ReferenceTreeComparator.Compare(reference, Tree(second, first)).TreeMatches.Should().BeTrue();
        ReferenceTreeComparator.Compare(reference, Tree("""{"t":1,"ic":1}""", """{"t":2,"ic":1,"ch":[{"t":3,"ic":1},{"t":4,"ic":1}]}""")).TreeMatches.Should().BeFalse();
        ReferenceTreeComparator.Compare(reference, Tree(first, second, second)).TreeMatches.Should().BeFalse();

        static ReferenceTree Tree(params string[] children) =>
            ReferenceTreeLoader.Load($$"""{"v":1,"tt":["A","B","B","C","D"],"r":[{"t":0,"c":"H","ic":1,"ch":[{{string.Join(",", children)}}]}]}""");
    }

    [Fact]
    public void ReadsChildrenOfLastExpandedLevel()
    {
        var child = """{"t":0,"ic":1}""";
        for (var i = 0; i < 127; ++i)
        {
            child = $$"""{"t":0,"ic":1,"ch":[{{child}}]}""";
        }

        var tree = ReferenceTreeLoader.Load($$"""{"v":1,"tt":["A"],"r":[{"t":0,"c":"H","ic":1,"ch":[{{child}}]}]}""");
        var empty = ReferenceTreeLoader.Load("""{"v":1,"r":[]}""");
        ReferenceTreeComparator.Compare(tree, empty).TreeDifferences.Should().HaveCount(129);
    }

    [Theory]
    [InlineData("""{"v":2,"r":[]}""")]
    [InlineData("""{"v":1}""")]
    [InlineData("""{"v":1,"tt":["A"],"r":[{"t":0,"ic":1}]}""")]
    [InlineData("""{"v":1,"tt":["A"],"r":[{"t":0,"ic":1,"c":"X"}]}""")]
    [InlineData("""{"v":1,"tt":["A"],"r":[{"t":1,"ic":1,"c":"S"}]}""")]
    [InlineData("""{"v":1,"tt":["A"],"r":[{"t":0,"ic":-1,"c":"S"}]}""")]
    public void MalformedTreeCannotMatchItself(string json)
    {
        Action compare = () => ReferenceTreeComparator.Compare(ReferenceTreeLoader.Load(json), ReferenceTreeLoader.Load(json));
        compare.Should().Throw<InvalidDataException>();
    }

    [Fact]
    public void RejectsBinaryCategoryOutsideTheV1Range()
    {
        using var invalid = new MemoryStream([.. "DDRT"u8, 1, 1, 1, 1, (byte)'A', 0, 9, 1, 0, 0, 0]);
        Action load = () => ReferenceTreeBinaryLoader.Load(invalid);
        load.Should().Throw<InvalidDataException>();
    }

    [Fact]
    public void RejectsTruncatedOrTrailingData()
    {
        Action json = () => ReferenceTreeLoader.Load("""{"v":1,"r":[""");
        json.Should().Throw<JsonException>();
        using var truncated = new MemoryStream(Binary[..^1]);
        using var trailing = new MemoryStream([.. Binary, 0]);
        Action loadTruncated = () => ReferenceTreeBinaryLoader.Load(truncated);
        Action loadTrailing = () => ReferenceTreeBinaryLoader.Load(trailing);
        loadTruncated.Should().Throw<InvalidDataException>();
        loadTrailing.Should().Throw<InvalidDataException>();
    }

    private sealed class FixtureClock : TimeProvider
    {
        private readonly long[] _ticks = [100, 113, 115];
        private int _index;

        public override long TimestampFrequency => 1000;

        public override long GetTimestamp() => _ticks[_index++];
    }
}
