// <copyright file="ReturnedHeadersAnalyzerTests.cs" company="Datadog">
// Unless explicitly stated otherwise all files in this repository are licensed under the Apache 2 License.
// This product includes software developed at Datadog (https://www.datadoghq.com/). Copyright 2017 Datadog, Inc.
// </copyright>

using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using Datadog.Trace.Agent;
using Datadog.Trace.Agent.DiscoveryService;
using Datadog.Trace.Configuration;
using Datadog.Trace.Iast;
using Datadog.Trace.Telemetry;
using Datadog.Trace.Telemetry.Metrics;
using Datadog.Trace.TestHelpers;
using Datadog.Trace.TestHelpers.TestTracer;
using Datadog.Trace.Vendors.Newtonsoft.Json.Linq;
using FluentAssertions;
#if !NETFRAMEWORK
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Primitives;
#endif
using Moq;
using Xunit;
#if NETFRAMEWORK
using HeaderCollection = System.Collections.Specialized.NameValueCollection;
#else
using HeaderCollection = Microsoft.AspNetCore.Http.IHeaderDictionary;
#endif
using IastInstance = Datadog.Trace.Iast.Iast;
using Range = Datadog.Trace.Iast.Range;

namespace Datadog.Trace.Security.Unit.Tests.IAST;

[Collection(nameof(SecuritySequentialTests))]
[TracerRestorer]
public class ReturnedHeadersAnalyzerTests
{
    private const string TaintedValue = "tainted-value";

#if !NETFRAMEWORK
    [Theory]
    [InlineData("content-type")]
    [InlineData("x-content-type-options")]
    [InlineData("strict-transport-security")]
    [InlineData("x-forwarded-proto")]
    [InlineData("Location")]
    public async Task GivenAHeaderModifiedWhileRead_WhenAnalyzing_NoErrorIsLogged(string failingHeader)
    {
        var headers = CreateHeaders(failingHeader, new InvalidOperationException());

        var (_, errorLogs) = await RunAsync(_ => Analyze(headers));

        errorLogs.Should().Be(0);
    }

    [Theory]
    [InlineData("https", "x-content-type-options", VulnerabilityTypeUtils.HstsHeaderMissing)]
    [InlineData("https", "strict-transport-security", VulnerabilityTypeUtils.XContentTypeHeaderMissing)]
    [InlineData("https", "x-forwarded-proto", VulnerabilityTypeUtils.XContentTypeHeaderMissing, VulnerabilityTypeUtils.HstsHeaderMissing)]
    [InlineData("https", "x-not-read", VulnerabilityTypeUtils.XContentTypeHeaderMissing, VulnerabilityTypeUtils.HstsHeaderMissing)]
    [InlineData("http", "x-forwarded-proto", VulnerabilityTypeUtils.XContentTypeHeaderMissing)]
    [InlineData("http", "x-not-read", VulnerabilityTypeUtils.XContentTypeHeaderMissing, VulnerabilityTypeUtils.HstsHeaderMissing)]
    public async Task GivenAHeaderModifiedWhileRead_WhenAnalyzing_OnlyChecksWithSuccessfulReadsReportMissingHeaders(string protocol, string failingHeader, params string[] expected)
    {
        var headers = CreateHeaders(failingHeader, new InvalidOperationException());

        // The service name is part of the process-wide deduplication hash
        var serviceName = Guid.NewGuid().ToString();
        var (reported, _) = await RunAsync(_ => ReturnedHeadersAnalyzer.Analyze(headers, IntegrationId.AspNetCore, serviceName, 200, protocol));

        reported.Should().Equal(expected);
    }
#endif

    [Theory]
#if NETFRAMEWORK
    [InlineData(typeof(InvalidOperationException))]
#endif
    [InlineData(typeof(NotSupportedException))]
    [InlineData(typeof(ObjectDisposedException))]
    public async Task GivenAnUnexpectedException_WhenAnalyzing_ItIsLoggedAsError(Type exceptionType)
    {
        var headers = CreateHeaders("Location", (Exception)Activator.CreateInstance(exceptionType, "headers"));

        var (_, errorLogs) = await RunAsync(_ => Analyze(headers));

        errorLogs.Should().Be(1);
    }

#if !NETFRAMEWORK
    [Fact]
    public async Task GivenHeadersModifiedWhileEnumerated_WhenAnalyzing_HeadersAlreadyReadAreReported()
    {
        var headers = new Mock<IHeaderDictionary>();
        headers.Setup(x => x.GetEnumerator()).Returns(EnumerateWhileModifying);

        var (reported, errorLogs) = await RunAsync(
                                        context =>
                                        {
                                            context.GetTaintedObjects().Taint(TaintedValue, [new Range(0, 1, new Source(SourceType.RequestParameterValue, "param", TaintedValue))]);
                                            Analyze(headers.Object);
                                        });

        reported.Should().Equal(VulnerabilityTypeUtils.HeaderInjection);
        errorLogs.Should().Be(0);
    }

    [Fact]
    public async Task GivenDisposedHeadersWhileEnumerated_WhenAnalyzing_ItIsLoggedAsError()
    {
        var enumerator = new Mock<IEnumerator<KeyValuePair<string, StringValues>>>();
        enumerator.Setup(x => x.MoveNext()).Throws(new ObjectDisposedException("headers"));
        var headers = new Mock<IHeaderDictionary>();
        headers.Setup(x => x.GetEnumerator()).Returns(enumerator.Object);

        var (_, errorLogs) = await RunAsync(_ => Analyze(headers.Object));

        errorLogs.Should().Be(1);
    }

    private static IEnumerator<KeyValuePair<string, StringValues>> EnumerateWhileModifying()
    {
        var headers = new Dictionary<string, StringValues> { [$"X-Modified-While-Read-{Guid.NewGuid()}"] = TaintedValue };
        foreach (var header in headers)
        {
            yield return header;
            headers["X-Other"] = "value";
        }
    }
#endif

    // x-forwarded-proto is only read when the protocol is not https
    private static void Analyze(HeaderCollection headers)
        => ReturnedHeadersAnalyzer.Analyze(headers, IntegrationId.AspNetCore, "service", 200, "http");

    private static HeaderCollection CreateHeaders(string failingHeader, Exception exception)
    {
#if NETFRAMEWORK
        return new ThrowingHeaders(failingHeader, exception) { { "content-type", "text/html" }, { "x-forwarded-proto", "https" } };
#else
        var headers = new Mock<IHeaderDictionary>();
        headers.Setup(x => x["content-type"]).Returns("text/html");
        headers.Setup(x => x["x-forwarded-proto"]).Returns("https");
        headers.Setup(x => x[failingHeader]).Throws(exception);
        headers.Setup(x => x.GetEnumerator()).Returns(() => Enumerable.Empty<KeyValuePair<string, StringValues>>().GetEnumerator());
        return headers.Object;
#endif
    }

    private static async Task<(string[] Reported, int ErrorLogs)> RunAsync(Action<IastRequestContext> analyze)
    {
        var previousIast = IastInstance.Instance;
        var settings = previousIast.Settings;
        var previousEnabled = settings.Enabled;
        var previousMetrics = TelemetryFactory.Metrics;

        var errorLogs = 0;
        var threadId = Environment.CurrentManagedThreadId;
        var metrics = new Mock<IMetricsTelemetryCollector>();
        // Background threads share the logger
        metrics.Setup(x => x.RecordCountLogCreated(MetricTags.LogLevel.Error, It.IsAny<int>()))
               .Callback(() => errorLogs += Environment.CurrentManagedThreadId == threadId ? 1 : 0);

        await using var tracer = TracerHelper.Create(agentWriter: Mock.Of<IAgentWriter>(), discoveryService: NullDiscoveryService.Instance);
        try
        {
            // IastModule caches the settings, so the new instance has to share them
            IastInstance.Instance = new IastInstance(settings, NullDiscoveryService.Instance);
            settings.Enabled = true;
            TracerRestorerAttribute.SetTracer(tracer);

            using var scope = (Scope)tracer.StartActive("web.request");
            scope.Span.Type = SpanTypes.Web;
            var traceContext = scope.Span.Context.TraceContext;
            traceContext.EnableIastInRequest();

            TelemetryFactory.SetMetricsForTesting(metrics.Object);
            analyze(traceContext.IastRequestContext);
            traceContext.IastRequestContext.AddIastVulnerabilitiesToSpan(scope.Span);

            // Closing the span with IAST enabled would release a request that the overhead controller never acquired
            settings.Enabled = previousEnabled;

            var json = scope.Span.GetTag(Tags.IastJson);
            var reported = json is null ? [] : JObject.Parse(json)["vulnerabilities"].Select(x => (string)x["type"]).ToArray();
            return (reported, errorLogs);
        }
        finally
        {
            settings.Enabled = previousEnabled;
            IastInstance.Instance = previousIast;
            TelemetryFactory.SetMetricsForTesting(previousMetrics);
        }
    }

#if NETFRAMEWORK
    private sealed class ThrowingHeaders(string failingHeader, Exception exception) : HeaderCollection
    {
        public override string Get(string name) => name == failingHeader ? throw exception : base.Get(name);
    }
#endif
}
