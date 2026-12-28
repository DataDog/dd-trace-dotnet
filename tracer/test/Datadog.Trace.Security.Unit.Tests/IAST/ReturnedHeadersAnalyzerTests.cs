// <copyright file="ReturnedHeadersAnalyzerTests.cs" company="Datadog">
// Unless explicitly stated otherwise all files in this repository are licensed under the Apache 2 License.
// This product includes software developed at Datadog (https://www.datadoghq.com/). Copyright 2017 Datadog, Inc.
// </copyright>

#if !NETFRAMEWORK

using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using System.Threading.Tasks;
using Datadog.Trace.Configuration;
using Datadog.Trace.Iast;
using Datadog.Trace.Logging;
using Datadog.Trace.TestHelpers;
using Datadog.Trace.TestHelpers.TestTracer;
using Datadog.Trace.Vendors.Newtonsoft.Json.Linq;
using Datadog.Trace.Vendors.Serilog;
using Datadog.Trace.Vendors.Serilog.Core;
using Datadog.Trace.Vendors.Serilog.Events;
using FluentAssertions;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Primitives;
using Moq;
using Xunit;
using IastInstance = Datadog.Trace.Iast.Iast;
using Range = Datadog.Trace.Iast.Range;

namespace Datadog.Trace.Security.Unit.Tests.IAST;

[Collection(nameof(SecuritySequentialTests))]
public class ReturnedHeadersAnalyzerTests
{
    private const string TaintedValue = "tainted-value";

    [Theory]
    [InlineData("content-type")]
    [InlineData("x-content-type-options")]
    [InlineData("strict-transport-security")]
    [InlineData("x-forwarded-proto")]
    [InlineData("Location")]
    public async Task GivenAHeaderModifiedWhileRead_WhenAnalyzing_ItIsLoggedAsDebug(string failingHeader)
    {
        var headers = CreateHeaders(failingHeader, new InvalidOperationException());

        var (_, logs) = await RunAsync(_ => Analyze(headers));

        logs.Should().NotBeEmpty().And.OnlyContain(x => x.Level == LogEventLevel.Debug && x.Exception is InvalidOperationException);
    }

    [Theory]
    [InlineData("strict-transport-security")]
    [InlineData("x-forwarded-proto")]
    public async Task GivenAHeaderModifiedWhileRead_WhenAnalyzingHsts_NothingIsReported(string failingHeader)
    {
        var headers = CreateHeaders(failingHeader, new InvalidOperationException());

        // The service name is part of the deduplication hash
        var (reported, _) = await RunAsync(_ => ReturnedHeadersAnalyzer.AnalyzeStrictTransportSecurity(headers, IntegrationId.AspNetCore, failingHeader, 200, "https"));

        reported.Should().BeEmpty();
    }

    [Fact]
    public async Task GivenHeadersModifiedWhileEnumerated_WhenAnalyzing_HeadersAlreadyReadAreReported()
    {
        var headers = new Mock<IHeaderDictionary>();
        headers.Setup(x => x.GetEnumerator()).Returns(EnumerateWhileModifying);

        var (reported, logs) = await RunAsync(
                                   context =>
                                   {
                                       context.GetTaintedObjects().Taint(TaintedValue, [new Range(0, 1, new Source(SourceType.RequestParameterValue, "param", TaintedValue))]);
                                       Analyze(headers.Object);
                                   });

        reported.Should().Equal(VulnerabilityTypeUtils.HeaderInjection);
        logs.Should().ContainSingle().Which.Level.Should().Be(LogEventLevel.Debug);
    }

    [Fact]
    public async Task GivenAnUnexpectedException_WhenAnalyzing_ItIsLoggedAsError()
    {
        var headers = CreateHeaders("Location", new NotSupportedException());

        var (_, logs) = await RunAsync(_ => Analyze(headers));

        logs.Should().ContainSingle().Which.Level.Should().Be(LogEventLevel.Error);
    }

    private static IEnumerator<KeyValuePair<string, StringValues>> EnumerateWhileModifying()
    {
        var headers = new Dictionary<string, StringValues> { ["X-Modified-While-Read"] = TaintedValue };
        foreach (var header in headers)
        {
            yield return header;
            headers["X-Other"] = "value";
        }
    }

    private static void Analyze(IHeaderDictionary headers)
        => ReturnedHeadersAnalyzer.Analyze(headers, IntegrationId.AspNetCore, "service", 200, "https");

    private static IHeaderDictionary CreateHeaders(string failingHeader, Exception exception)
    {
        var headers = new Mock<IHeaderDictionary>();
        headers.Setup(x => x["content-type"]).Returns("text/html");
        headers.Setup(x => x[failingHeader]).Throws(exception);
        headers.Setup(x => x.GetEnumerator()).Returns(() => Enumerable.Empty<KeyValuePair<string, StringValues>>().GetEnumerator());
        return headers.Object;
    }

    private static async Task<(string[] Reported, List<LogEvent> Logs)> RunAsync(Action<IastRequestContext> analyze)
    {
        var settings = IastInstance.Instance.Settings;
        var previousEnabled = settings.Enabled;
        var previousTracer = Tracer.Instance;
        var previousTracerManager = previousTracer.TracerManager;

        var logs = new List<LogEvent>();
        var sink = new Mock<ILogEventSink>();
        // The underlying logger is shared by every class
        sink.Setup(x => x.Emit(It.Is<LogEvent>(e => e.Exception != null && e.Exception.StackTrace.Contains(nameof(ReturnedHeadersAnalyzer) + "."))))
            .Callback<LogEvent>(logs.Add);
        var log = typeof(ReturnedHeadersAnalyzer).GetField("Log", BindingFlags.NonPublic | BindingFlags.Static)!.GetValue(null);
        var innerLogger = typeof(DatadogSerilogLogger).GetField("_logger", BindingFlags.NonPublic | BindingFlags.Instance)!;
        var previousLogger = innerLogger.GetValue(log);

        await using var tracer = TracerHelper.CreateWithFakeAgent();
        try
        {
            settings.Enabled = true;
            TracerRestorerAttribute.SetTracer(tracer);
            innerLogger.SetValue(log, new LoggerConfiguration().MinimumLevel.Verbose().WriteTo.Sink(sink.Object).CreateLogger());

            using var scope = (Scope)tracer.StartActive("web.request");
            scope.Span.Type = SpanTypes.Web;
            var traceContext = scope.Span.Context.TraceContext;
            traceContext.EnableIastInRequest();

            analyze(traceContext.IastRequestContext);
            traceContext.IastRequestContext.AddIastVulnerabilitiesToSpan(scope.Span);

            // Closing the span with IAST enabled would release a request that the overhead controller never acquired
            settings.Enabled = previousEnabled;

            var json = scope.Span.GetTag(Tags.IastJson);
            var reported = json is null ? [] : JObject.Parse(json)["vulnerabilities"]!.Select(x => (string)x["type"]).ToArray();
            return (reported, logs);
        }
        finally
        {
            settings.Enabled = previousEnabled;
            innerLogger.SetValue(log, previousLogger);
            TracerRestorerAttribute.SetTracer(previousTracer, previousTracerManager);
        }
    }
}

#endif
