// <copyright file="OtlpExporterTests.cs" company="Datadog">
// Unless explicitly stated otherwise all files in this repository are licensed under the Apache 2 License.
// This product includes software developed at Datadog (https://www.datadoghq.com/). Copyright 2017 Datadog, Inc.
// </copyright>

#if NET6_0_OR_GREATER

using System;
using System.Collections.Specialized;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Sockets;
using System.Threading.Tasks;
using Datadog.Trace.Configuration;
using Datadog.Trace.Configuration.Telemetry;
using Datadog.Trace.OpenTelemetry;
using Datadog.Trace.OpenTelemetry.Metrics;
using Datadog.Trace.TestHelpers;
using FluentAssertions;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Hosting.Server.Features;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Server.Kestrel.Core;
using Xunit;

namespace Datadog.Trace.Tests.OpenTelemetry.Metrics;

public class OtlpExporterTests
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

    [SkippableTheory]
    [InlineData("http/protobuf", "OTEL_EXPORTER_OTLP_METRICS_ENDPOINT", "/v1/metrics")]
    [InlineData("http/protobuf", "OTEL_EXPORTER_OTLP_ENDPOINT", "/v1/metrics")]
    [InlineData("grpc", "OTEL_EXPORTER_OTLP_METRICS_ENDPOINT", "/opentelemetry.proto.collector.metrics.v1.MetricsService/Export")]
    [InlineData("grpc", "OTEL_EXPORTER_OTLP_ENDPOINT", "/opentelemetry.proto.collector.metrics.v1.MetricsService/Export")]
    public async Task ExportAsync_UnixEndpoint_SendsMetricsOverSocket(string protocol, string endpointKey, string expectedPath)
    {
        SkipOn.Platform(SkipOn.PlatformValue.Windows);

        var socketPath = Path.Combine(Path.GetTempPath(), Path.GetRandomFileName());
        var received = new TaskCompletionSource<(string Path, long BodyLength)>(TaskCreationOptions.RunContinuationsAsynchronously);

        using var host = new WebHostBuilder()
            .UseKestrel(options => options.Listen(
                IPAddress.Loopback,
                0,
                listen => listen.Protocols = protocol == "grpc" ? HttpProtocols.Http2 : HttpProtocols.Http1))
            .Configure(app => app.Run(async context =>
            {
                using var body = new MemoryStream();
                await context.Request.Body.CopyToAsync(body);

                if (protocol == "grpc")
                {
                    context.Response.ContentType = "application/grpc";
                    context.Response.Headers["grpc-status"] = "0";
                }

                received.TrySetResult((context.Request.Path.Value, body.Length));
            }))
            .Build();

        try
        {
            await host.StartAsync();
            var port = new Uri(host.ServerFeatures.Get<IServerAddressesFeature>().Addresses.Single()).Port;

            using var listener = new Socket(AddressFamily.Unix, SocketType.Stream, ProtocolType.Unspecified);
            listener.Bind(new UnixDomainSocketEndPoint(socketPath));
            listener.Listen(1);
            _ = ForwardConnection(listener, port);

            var source = new NameValueConfigurationSource(new NameValueCollection
            {
                [endpointKey] = "unix://" + socketPath,
                ["OTEL_EXPORTER_OTLP_METRICS_PROTOCOL"] = protocol,
                ["OTEL_EXPORTER_OTLP_METRICS_TIMEOUT"] = "5000",
            });
            var exporterSettings = new ExporterSettings(source, _ => false, NullConfigurationTelemetry.Instance);
            var exporter = new OtlpExporter(new TracerSettings(source), exporterSettings);

            try
            {
                var point = new MetricPoint("uds-test", "test", "1.0", [], InstrumentType.Gauge, null, new());
                var result = await exporter.ExportAsync([point]);

                result.Should().Be(ExportResult.Success);
            }
            finally
            {
                exporter.Shutdown();
            }

            var request = await received.Task.WaitAsync(TimeSpan.FromSeconds(10));
            request.Path.Should().Be(expectedPath);
            request.BodyLength.Should().BeGreaterThan(0);
        }
        finally
        {
            await host.StopAsync();
            File.Delete(socketPath);
        }
    }

    // The Kestrel version used in these tests can't listen on Unix sockets, so forward the connection to it over TCP
    private static async Task ForwardConnection(Socket listener, int port)
    {
        using var connection = await listener.AcceptAsync();
        using var server = new TcpClient();
        await server.ConnectAsync(IPAddress.Loopback, port);

        using var clientStream = new NetworkStream(connection);
        using var serverStream = server.GetStream();
        await Task.WhenAny(clientStream.CopyToAsync(serverStream), serverStream.CopyToAsync(clientStream));
    }
}

#endif
