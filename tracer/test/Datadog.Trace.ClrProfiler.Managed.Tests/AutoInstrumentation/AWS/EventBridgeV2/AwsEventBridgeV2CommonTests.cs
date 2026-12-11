// <copyright file="AwsEventBridgeV2CommonTests.cs" company="Datadog">
// Unless explicitly stated otherwise all files in this repository are licensed under the Apache 2 License.
// This product includes software developed at Datadog (https://www.datadoghq.com/). Copyright 2017 Datadog, Inc.
// </copyright>

using System.Collections.Specialized;
using System.Threading.Tasks;
using Datadog.Trace.Agent;
using Datadog.Trace.ClrProfiler.AutoInstrumentation.AWS.EventBridgeV2;
using Datadog.Trace.Configuration;
using Datadog.Trace.Sampling;
using Datadog.Trace.TestHelpers.TestTracer;
using FluentAssertions;
using Moq;
using Xunit;

namespace Datadog.Trace.ClrProfiler.Managed.Tests.AutoInstrumentation.AWS.EventBridgeV2;

public class AwsEventBridgeV2CommonTests
{
    [Theory]
    [InlineData("arn:aws:events:us-east-1:123456789012:event-busv2/my-bus/abc123", "my-bus")]
    [InlineData("arn:aws-cn:events:cn-north-1:123456789012:event-busv2/orders/xyz", "orders")]
    [InlineData("arn:aws:events:us-east-1:123456789012:event-busv2/my-bus", "my-bus")]
    [InlineData("arn:aws:events:us-east-1:123456789012:event-bus/my-bus", null)]
    [InlineData("arn:aws:events:us-east-1:123456789012:event-busv2//abc123", null)]
    [InlineData("arn:aws:events:us-east-1:123456789012", null)]
    [InlineData("my-bus", null)]
    [InlineData("", null)]
    [InlineData(null, null)]
    public void GetEventBusName(string arn, string expected)
    {
        AwsEventBridgeV2Common.GetEventBusName(arn).Should().Be(expected);
    }

    [Theory]
    [InlineData("CreateEventBusRequest", "CreateEventBus")]
    [InlineData("RotateWebhookCredentialsRequest", "RotateWebhookCredentials")]
    [InlineData("SomethingElse", "SomethingElse")]
    public void GetOperationFromRequestTypeName(string typeName, string expected)
    {
        AwsEventBridgeV2Common.GetOperationFromRequestTypeName(typeName).Should().Be(expected);
    }

    [Fact]
    public void OperationNameCacheUsesRequestTypeName()
    {
        AwsEventBridgeV2Common.OperationNameCache<ListEventBusesRequest>.Value.Should().Be("ListEventBuses");
    }

    [Fact]
    public async Task GetCorrectOperationName()
    {
        await using var tracerV0 = GetTracer("v0");
        AwsEventBridgeV2Common.GetOperationName(tracerV0, "PutEvents").Should().Be("eventbridgev2.request");
        AwsEventBridgeV2Common.GetOperationName(tracerV0, "ListEventBuses").Should().Be("eventbridgev2.request");

        await using var tracerV1 = GetTracer("v1");
        AwsEventBridgeV2Common.GetOperationName(tracerV1, "PutEvents").Should().Be("aws.eventbridgev2.send");
        AwsEventBridgeV2Common.GetOperationName(tracerV1, "PutRawEvents").Should().Be("aws.eventbridgev2.send");
        AwsEventBridgeV2Common.GetOperationName(tracerV1, "ListEventBuses").Should().Be("aws.eventbridgev2.request");
    }

    private static ScopedTracer GetTracer(string schemaVersion)
    {
        var collection = new NameValueCollection { { ConfigurationKeys.MetadataSchemaVersion, schemaVersion } };
        IConfigurationSource source = new NameValueConfigurationSource(collection);
        var settings = new TracerSettings(source);
        var writerMock = new Mock<IAgentWriter>();
        var samplerMock = new Mock<ITraceSampler>();

        return TracerHelper.Create(settings, writerMock.Object, samplerMock.Object);
    }

    private sealed class ListEventBusesRequest
    {
    }
}
