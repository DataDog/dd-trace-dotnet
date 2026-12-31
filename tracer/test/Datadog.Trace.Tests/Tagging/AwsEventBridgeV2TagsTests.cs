// <copyright file="AwsEventBridgeV2TagsTests.cs" company="Datadog">
// Unless explicitly stated otherwise all files in this repository are licensed under the Apache 2 License.
// This product includes software developed at Datadog (https://www.datadoghq.com/). Copyright 2017 Datadog, Inc.
// </copyright>

using Datadog.Trace.Tagging;
using FluentAssertions;
using Xunit;

namespace Datadog.Trace.Tests.Tagging;

public class AwsEventBridgeV2TagsTests
{
    [Theory]
    [InlineData("us-east-1", "aws")]
    [InlineData("eu-west-1", "aws")]
    [InlineData("cn-north-1", "aws-cn")]
    [InlineData("cn-northwest-1", "aws-cn")]
    [InlineData("us-gov-west-1", "aws-us-gov")]
    [InlineData("us-gov-east-1", "aws-us-gov")]
    [InlineData("", null)]
    [InlineData(null, null)]
    public void GetPartition(string region, string expected)
    {
        AwsEventBridgeV2Tags.GetPartition(region).Should().Be(expected);
    }

    [Fact]
    public void PartitionFollowsRegion()
    {
        var tags = new AwsEventBridgeV2Tags();
        tags.Partition.Should().BeNull();

        tags.Region = "cn-north-1";
        tags.Partition.Should().Be("aws-cn");
        tags.GetTag(Trace.Tags.AwsPartition).Should().Be("aws-cn");
    }

    [Fact]
    public void SpanKindIsClient()
    {
        new AwsEventBridgeV2Tags().SpanKind.Should().Be(SpanKinds.Client);
    }
}
