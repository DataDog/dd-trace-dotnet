// <copyright file="EventBridgeV2CarrierTests.cs" company="Datadog">
// Unless explicitly stated otherwise all files in this repository are licensed under the Apache 2 License.
// This product includes software developed at Datadog (https://www.datadoghq.com/). Copyright 2017 Datadog, Inc.
// </copyright>

#nullable enable

using System.Collections.Specialized;
using System.Globalization;
using System.Threading.Tasks;
using Datadog.Trace.Agent;
using Datadog.Trace.ClrProfiler.AutoInstrumentation.AWS.EventBridgeV2;
using Datadog.Trace.Configuration;
using Datadog.Trace.Propagators;
using Datadog.Trace.Sampling;
using Datadog.Trace.TestHelpers.TestTracer;
using Datadog.Trace.Vendors.Newtonsoft.Json.Linq;
using FluentAssertions;
using Moq;
using Xunit;

namespace Datadog.Trace.ClrProfiler.Managed.Tests.AutoInstrumentation.AWS.EventBridgeV2;

public class EventBridgeV2CarrierTests
{
    private const string EventBusArn = "arn:aws:events:us-east-1:123456789012:event-busv2/my-bus/abc123";

    [Fact]
    public async Task Create_AddsPropagationHeadersStartTimeAndEventBusArn()
    {
        await using var tracer = GetTracer();
        using var scope = tracer.StartActiveInternal("test");

        var carrier = EventBridgeV2Carrier.Create(tracer, GetContext(scope), EventBusArn);

        carrier.Should().ContainKey("x-datadog-trace-id");
        carrier["x-datadog-parent-id"].Should().Be(scope.Span.SpanId.ToString(CultureInfo.InvariantCulture));
        long.Parse(carrier["x-datadog-start-time"], CultureInfo.InvariantCulture).Should().BePositive();
        carrier["x-datadog-eventbus-arn"].Should().Be(EventBusArn);
        carrier.Should().NotContainKey("x-datadog-resource-name");
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    public async Task Create_OmitsEventBusArn_WhenMissing(string? eventBusArn)
    {
        await using var tracer = GetTracer();
        using var scope = tracer.StartActiveInternal("test");

        var carrier = EventBridgeV2Carrier.Create(tracer, GetContext(scope), eventBusArn);

        carrier.Should().NotContainKey("x-datadog-eventbus-arn");
        carrier.Should().ContainKey("x-datadog-start-time");
    }

    [Fact]
    public async Task Create_HonorsPropagationStyleInject()
    {
        await using var tracer = GetTracer(new NameValueCollection { { ConfigurationKeys.PropagationStyleInject, "tracecontext" } });
        using var scope = tracer.StartActiveInternal("test");

        var carrier = EventBridgeV2Carrier.Create(tracer, GetContext(scope), EventBusArn);

        carrier.Should().ContainKey("traceparent");
        carrier.Should().NotContainKey("x-datadog-trace-id");
    }

    [Fact]
    public async Task Serialize_WritesJsonObjectString()
    {
        await using var tracer = GetTracer();
        using var scope = tracer.StartActiveInternal("test");
        var carrier = EventBridgeV2Carrier.Create(tracer, GetContext(scope), EventBusArn);

        var json = JObject.Parse(EventBridgeV2Carrier.Serialize(carrier));

        json.Value<string>("x-datadog-eventbus-arn").Should().Be(EventBusArn);
        json.Count.Should().Be(carrier.Count);
    }

    private static PropagationContext GetContext(Scope scope) => new(scope.Span.Context, baggage: null);

    private static ScopedTracer GetTracer(NameValueCollection? config = null)
    {
        var settings = new TracerSettings(new NameValueConfigurationSource(config ?? new NameValueCollection()));
        return TracerHelper.Create(settings, new Mock<IAgentWriter>().Object, new Mock<ITraceSampler>().Object);
    }
}
