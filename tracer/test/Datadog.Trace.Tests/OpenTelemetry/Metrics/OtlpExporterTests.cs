// <copyright file="OtlpExporterTests.cs" company="Datadog">
// Unless explicitly stated otherwise all files in this repository are licensed under the Apache 2 License.
// This product includes software developed at Datadog (https://www.datadoghq.com/). Copyright 2017 Datadog, Inc.
// </copyright>

#if NET6_0_OR_GREATER

using System;
using System.Collections.Specialized;
using System.IO;
using System.Threading.Tasks;
using Datadog.Trace.Configuration;
using Datadog.Trace.Configuration.Telemetry;
using Datadog.Trace.OpenTelemetry;
using Datadog.Trace.OpenTelemetry.Metrics;
using Datadog.Trace.TestHelpers;
using FluentAssertions;
using Xunit;
using Xunit.Abstractions;

namespace Datadog.Trace.Tests.OpenTelemetry.Metrics;

public class OtlpExporterTests(ITestOutputHelper output)
{
    [Fact]
    public void CreateHttpClient_TcpEndpoint_SetsTracingDisabledHeader()
    {
        var endpoint = new Uri("http://localhost:4318");

        using var client = OtlpExporter.CreateHttpClient(endpoint);

        client.DefaultRequestHeaders.TryGetValues(HttpHeaderNames.TracingEnabled, out var values).Should().BeTrue();
        values.Should().ContainSingle().Which.Should().Be("false");
    }

    [Fact]
    public void CreateHttpClient_UnixEndpoint_SetsTracingDisabledHeader()
    {
        var endpoint = new Uri("unix:///var/run/datadog/apm.socket");

        using var client = OtlpExporter.CreateHttpClient(endpoint);

        client.DefaultRequestHeaders.TryGetValues(HttpHeaderNames.TracingEnabled, out var values).Should().BeTrue();
        values.Should().ContainSingle().Which.Should().Be("false");
    }

    [Theory]
    [InlineData("unix:///var/run/datadog/otlp.sock", nameof(OtlpProtocol.HttpProtobuf), "http://localhost/v1/metrics")]
    [InlineData("unix:///var/run/datadog/otlp.sock", nameof(OtlpProtocol.HttpJson), "http://localhost/v1/metrics")]
    [InlineData("unix:///var/run/datadog/otlp.sock", nameof(OtlpProtocol.Grpc), "http://localhost/")]
    [InlineData("http://collector:4318/v1/metrics", nameof(OtlpProtocol.HttpProtobuf), "http://collector:4318/v1/metrics")]
    [InlineData("http://collector:4317", nameof(OtlpProtocol.Grpc), "http://collector:4317/")]
    public void GetRequestEndpoint_ReturnsHttpUri(string endpoint, string protocol, string expected)
    {
        OtlpExporter.GetRequestEndpoint(new Uri(endpoint), Enum.Parse<OtlpProtocol>(protocol)).ToString().Should().Be(expected);
    }

    [SkippableFact]
    public async Task ExportAsync_UnixEndpoint_SendsMetricsOverSocket()
    {
        SkipOn.Platform(SkipOn.PlatformValue.Windows);

        using var agent = MockTracerAgent.Create(output, new UnixDomainSocketConfig(Path.Combine(Path.GetTempPath(), Path.GetRandomFileName()), null));
        agent.ShouldDeserializeTraces = false;
        var received = new TaskCompletionSource<MockHttpRequest>(TaskCreationOptions.RunContinuationsAsynchronously);
        agent.RequestReceived += (_, args) => received.TrySetResult(args.Value);

        var source = new NameValueConfigurationSource(new NameValueCollection
        {
            [ConfigurationKeys.OpenTelemetry.ExporterOtlpMetricsEndpoint] = "unix://" + agent.TracesUdsPath,
            [ConfigurationKeys.OpenTelemetry.ExporterOtlpMetricsProtocol] = "http/protobuf",
            [ConfigurationKeys.OpenTelemetry.ExporterOtlpMetricsTimeoutMs] = "5000",
        });
        var settings = new TracerSettings(source);
        var exporterSettings = new ExporterSettings(source, _ => true, NullConfigurationTelemetry.Instance);
        var exporter = new OtlpExporter(settings, exporterSettings);

        try
        {
            var point = new MetricPoint("uds-test", "test", "1.0", [], InstrumentType.Gauge, null, new());
            (await exporter.ExportAsync([point])).Should().Be(ExportResult.Success);
        }
        finally
        {
            exporter.Shutdown();
        }

        var request = await received.Task.WaitAsync(TimeSpan.FromSeconds(10));
        request.PathAndQuery.Should().Be("/v1/metrics");
    }
}

#endif
