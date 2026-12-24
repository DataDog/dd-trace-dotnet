// <copyright file="OtlpHttpTransportTests.cs" company="Datadog">
// Unless explicitly stated otherwise all files in this repository are licensed under the Apache 2 License.
// This product includes software developed at Datadog (https://www.datadoghq.com/). Copyright 2017 Datadog, Inc.
// </copyright>

#if NETCOREAPP3_1_OR_GREATER

using System;
using System.Collections.Generic;
using Datadog.Trace.Configuration;
using Datadog.Trace.OpenTelemetry;
using FluentAssertions;
using Xunit;

namespace Datadog.Trace.Tests.OpenTelemetry;

public class OtlpHttpTransportTests
{
    [Theory]
    [InlineData("unix:///var/run/datadog/otlp.sock", true)]
    [InlineData("UNIX:///var/run/datadog/otlp.sock", true)]
    [InlineData("http://localhost:4318/v1/logs", false)]
    [InlineData("https://collector:4317", false)]
    public void IsUnixDomainSocket(string endpoint, bool expected)
    {
        OtlpHttpTransport.IsUnixDomainSocket(new Uri(endpoint)).Should().Be(expected);
    }

    [Fact]
    public void GetUnixDomainSocketPath_ReturnsPath()
    {
        OtlpHttpTransport.GetUnixDomainSocketPath(new Uri("unix:///var/run/datadog/otlp.sock")).Should().Be("/var/run/datadog/otlp.sock");
    }

    [Theory]
    [InlineData("unix:///var/run/datadog/otlp.sock", nameof(OtlpProtocol.HttpProtobuf), "/v1/metrics", "http://localhost/v1/metrics")]
    [InlineData("unix:///var/run/datadog/otlp.sock", nameof(OtlpProtocol.HttpJson), "/v1/logs", "http://localhost/v1/logs")]
    [InlineData("unix:///var/run/datadog/otlp.sock", nameof(OtlpProtocol.Grpc), "/v1/logs", "http://localhost/")]
    [InlineData("http://collector:4318/v1/metrics", nameof(OtlpProtocol.HttpProtobuf), "/v1/metrics", "http://collector:4318/v1/metrics")]
    [InlineData("http://collector:4317", nameof(OtlpProtocol.Grpc), "/v1/logs", "http://collector:4317/")]
    public void GetRequestEndpoint_ReturnsHttpUri(string endpoint, string protocol, string signalPath, string expected)
    {
        OtlpHttpTransport.GetRequestEndpoint(new Uri(endpoint), (OtlpProtocol)Enum.Parse(typeof(OtlpProtocol), protocol), signalPath)
                         .ToString()
                         .Should()
                         .Be(expected);
    }

    [Theory]
    [InlineData("unix:///var/run/datadog/otlp.sock", nameof(OtlpProtocol.HttpProtobuf), "/v1/metrics")]
    [InlineData("unix:///var/run/datadog/otlp.sock", nameof(OtlpProtocol.Grpc), "/v1/logs")]
    [InlineData("http://collector:4318/v1/metrics", nameof(OtlpProtocol.HttpProtobuf), "/v1/metrics")]
    [InlineData("http://collector:4317", nameof(OtlpProtocol.Grpc), "/v1/logs")]
    public void GetHttpClientRequestEndpoint_OnlyRewritesUnixEndpointsWhenHttpClientSupportsThem(string endpoint, string protocol, string signalPath)
    {
        var endpointUri = new Uri(endpoint);
        var otlpProtocol = (OtlpProtocol)Enum.Parse(typeof(OtlpProtocol), protocol);

#if NET6_0_OR_GREATER
        var expected = OtlpHttpTransport.GetRequestEndpoint(endpointUri, otlpProtocol, signalPath);
#else
        // The tracer's netcoreapp3.1 build (which is also used on .NET 5) can't connect HttpClient to a Unix Domain Socket,
        // so the endpoint must not be rewritten to http://localhost
        var expected = endpointUri;
#endif

        OtlpHttpTransport.GetHttpClientRequestEndpoint(endpointUri, otlpProtocol, signalPath).Should().Be(expected);
    }

#if NET6_0_OR_GREATER
    [Theory]
    [InlineData("unix:///var/run/datadog/otlp.sock", false)]
    [InlineData("http://localhost:4318", true)]
    public void CreateHandler_DisablesProxyOnlyForUnixDomainSockets(string endpoint, bool expectedUseProxy)
    {
        using var handler = OtlpHttpTransport.CreateHandler(new Uri(endpoint));

        handler.UseProxy.Should().Be(expectedUseProxy);
    }
#endif

    [Theory]
    [InlineData("http://localhost:4318")]
    [InlineData("unix:///var/run/datadog/otlp.sock")]
    public void CreateHttpClient_SetsTracingDisabledHeader(string endpoint)
    {
        using var client = OtlpHttpTransport.CreateHttpClient(new Uri(endpoint), timeout: null, headers: []);

        client.DefaultRequestHeaders.TryGetValues(HttpHeaderNames.TracingEnabled, out var values).Should().BeTrue();
        values.Should().ContainSingle().Which.Should().Be("false");
    }

    [Fact]
    public void CreateHttpClient_IncludesCustomHeadersAndTimeout()
    {
        var customHeaders = new Dictionary<string, string> { ["X-My-Header"] = "my-value" };

        using var client = OtlpHttpTransport.CreateHttpClient(new Uri("http://localhost:4318"), TimeSpan.FromSeconds(5), customHeaders);

        client.Timeout.Should().Be(TimeSpan.FromSeconds(5));
        client.DefaultRequestHeaders.TryGetValues("X-My-Header", out var values).Should().BeTrue();
        values.Should().ContainSingle().Which.Should().Be("my-value");
    }
}

#endif
