// <copyright file="OtlpExporterTests.cs" company="Datadog">
// Unless explicitly stated otherwise all files in this repository are licensed under the Apache 2 License.
// This product includes software developed at Datadog (https://www.datadoghq.com/). Copyright 2017 Datadog, Inc.
// </copyright>

#if NETCOREAPP3_1_OR_GREATER

using System;
using System.Collections.Generic;
using System.Collections.Specialized;
using System.IO;
using System.Net;
using System.Net.Http;
using System.Threading;
using System.Threading.Tasks;
using Datadog.Trace.Configuration;
using Datadog.Trace.Configuration.Telemetry;
using Datadog.Trace.OpenTelemetry;
using Datadog.Trace.OpenTelemetry.Logs;
using Datadog.Trace.TestHelpers;
using FluentAssertions;
using Xunit;
using Xunit.Abstractions;

namespace Datadog.Trace.Tests.OpenTelemetry.Logs;

public class OtlpExporterTests
{
    private const int MaxBufferSize = 3 * 1024 * 1024;
    private readonly ITestOutputHelper _output;

    public OtlpExporterTests(ITestOutputHelper output)
    {
        _output = output;
    }

    [Fact]
    public async Task ExportAsync_PayloadExceedingMaximumSize_IsDroppedWithoutSending()
    {
        var source = new NameValueConfigurationSource(
            new NameValueCollection
            {
                [ConfigurationKeys.OpenTelemetry.ExporterOtlpLogsEndpoint] = "http://127.0.0.1:1/v1/logs",
                [ConfigurationKeys.OpenTelemetry.ExporterOtlpLogsProtocol] = "http/protobuf",
                [ConfigurationKeys.OpenTelemetry.ExporterOtlpLogsTimeoutMs] = "100",
            });
        var handler = new MockHttpMessageHandler();
        var settings = new TracerSettings(source);
        var exporter = new OtlpExporter(settings, settings.Manager.InitialExporterSettings, new HttpClient(handler));
        var logs = new List<LogPoint>
        {
            new() { Message = new string('x', MaxBufferSize), LogLevel = 2, CategoryName = "Test" },
        };

        try
        {
            var result = await exporter.ExportAsync(logs);

            result.Should().Be(ExportResult.Success);
            handler.RequestCount.Should().Be(0);
        }
        finally
        {
            exporter.Shutdown();
        }
    }

#if NET6_0_OR_GREATER
    [SkippableFact]
    public async Task ExportAsync_UnixEndpoint_SendsLogsOverSocket()
    {
        SkipOn.Platform(SkipOn.PlatformValue.Windows);

        using var agent = MockTracerAgent.Create(_output, new UnixDomainSocketConfig(Path.Combine(Path.GetTempPath(), Path.GetRandomFileName()), null));
        agent.ShouldDeserializeTraces = false;
        var received = new TaskCompletionSource<MockHttpRequest>(TaskCreationOptions.RunContinuationsAsynchronously);
        agent.RequestReceived += (_, args) => received.TrySetResult(args.Value);

        var source = new NameValueConfigurationSource(
            new NameValueCollection
            {
                [ConfigurationKeys.OpenTelemetry.ExporterOtlpLogsEndpoint] = "unix://" + agent.TracesUdsPath,
                [ConfigurationKeys.OpenTelemetry.ExporterOtlpLogsProtocol] = "http/protobuf",
                [ConfigurationKeys.OpenTelemetry.ExporterOtlpLogsTimeoutMs] = "5000",
            });
        var settings = new TracerSettings(source);
        var exporterSettings = new ExporterSettings(source, _ => true, NullConfigurationTelemetry.Instance);
        var exporter = new OtlpExporter(settings, exporterSettings);

        try
        {
            var result = await exporter.ExportAsync([new LogPoint { Message = "uds-test", LogLevel = 2, CategoryName = "Test" }]);
            result.Should().Be(ExportResult.Success);
        }
        finally
        {
            exporter.Shutdown();
        }

        var request = await received.Task.WaitAsync(TimeSpan.FromSeconds(30));
        request.PathAndQuery.Should().Be("/v1/logs");
    }
#endif

    private sealed class MockHttpMessageHandler : HttpMessageHandler
    {
        public int RequestCount { get; private set; }

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            RequestCount++;
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK));
        }
    }
}

#endif
