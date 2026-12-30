// <copyright file="TraceTagCollectionExtensionsTests.cs" company="Datadog">
// Unless explicitly stated otherwise all files in this repository are licensed under the Apache 2 License.
// This product includes software developed at Datadog (https://www.datadoghq.com/). Copyright 2017 Datadog, Inc.
// </copyright>

#nullable enable

using Datadog.Trace.Tagging;
using FluentAssertions;
using Xunit;

namespace Datadog.Trace.Tests.Tagging;

public class TraceTagCollectionExtensionsTests
{
    // TraceSources is internal, so the theory data uses the raw bitfield value
    // 0x20 is a product bit that TraceSources doesn't define yet (AI Guard in other SDKs)
    public static TheoryData<string?, int> GetTraceSourcesData() => new()
    {
        { null, 0x00 },
        { string.Empty, 0x00 },
        { "zz", 0x00 },
        { "00", 0x00 },
        { "01", 0x01 },
        { "02", 0x02 },
        { "06", 0x06 },
        { "0a", 0x0A },
        { "1F", 0x1F },
        { "20", 0x20 },
        { "100", 0x00 }, // only the low byte is kept
    };

    [Fact]
    public void GetTraceSources_NullCollection_ReturnsNone()
    {
        TraceTagCollection? tags = null;

        tags.GetTraceSources().Should().Be(TraceSources.None);
    }

    [Theory]
    [MemberData(nameof(GetTraceSourcesData))]
    public void GetTraceSources_ParsesBitfield(string? tagValue, int expected)
    {
        var tags = CreateTags(tagValue);

        tags.GetTraceSources().Should().Be((TraceSources)expected);
    }

    [Theory]
    [InlineData("02", true)]
    [InlineData("06", true)]
    [InlineData("04", false)]
    [InlineData("00", false)]
    [InlineData(null, false)]
    public void HasTraceSources_Asm(string? tagValue, bool expected)
    {
        var tags = CreateTags(tagValue);

        tags.HasTraceSources(TraceSources.Asm).Should().Be(expected);
    }

    [Theory]
    [InlineData(null, "02")]
    [InlineData("02", "02")]
    [InlineData("04", "06")]
    [InlineData("20", "22")]
    public void EnableTraceSources_Asm_PreservesExistingBits(string? tagValue, string expected)
    {
        var tags = CreateTags(tagValue);

        tags.EnableTraceSources(TraceSources.Asm);

        tags.GetTag(Tags.Propagated.TraceSource).Should().Be(expected);
    }

    [Fact]
    public void EnableTraceSources_NullCollection_ReturnsNull()
    {
        TraceTagCollection? tags = null;

        tags.EnableTraceSources(TraceSources.Asm).Should().BeNull();
    }

    private static TraceTagCollection CreateTags(string? traceSourceTag)
    {
        var tags = new TraceTagCollection();
        if (traceSourceTag is not null)
        {
            tags.SetTag(Tags.Propagated.TraceSource, traceSourceTag);
        }

        return tags;
    }
}
