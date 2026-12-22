// <copyright file="RecycledHttpContextTests.cs" company="Datadog">
// Unless explicitly stated otherwise all files in this repository are licensed under the Apache 2 License.
// This product includes software developed at Datadog (https://www.datadoghq.com/). Copyright 2017 Datadog, Inc.
// </copyright>

#nullable enable
#if NETCOREAPP
using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Datadog.Trace.AppSec;
using Datadog.Trace.AppSec.Coordinator;
using Datadog.Trace.Security.Unit.Tests.Utils;
using Datadog.Trace.Telemetry;
using FluentAssertions;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Http.Features;
using Microsoft.AspNetCore.Routing;
using Moq;
using Xunit;

namespace Datadog.Trace.Security.Unit.Tests;

/// <summary>
/// Reproductions for APPSEC-71596, APPSEC-71703 and APPSEC-71740: the WAF reading the route data of an HttpContext that ASP.NET Core has disposed or recycled.
/// </summary>
[Collection(nameof(SecuritySequentialTests))]
public class RecycledHttpContextTests : WafLibraryRequiredTest
{
    private static readonly Dictionary<string, object> SqlInjectionArgs = new() { { AddressesConstants.DBStatement, "SELECT * FROM users WHERE name = 'John' or '1' = '1'" } };

    public enum RouteDataFailure
    {
        /// <summary>DefaultHttpContext.ThrowContextDisposed (APPSEC-71596, linked issue 86ab4b4a)</summary>
        ContextDisposed,

        /// <summary>FeatureReferences.ThrowContextDisposed (APPSEC-71596)</summary>
        FeatureLookupDisposed,

        /// <summary>FeatureReferences.UpdateCached / DefaultHttpRequest.get_RouteValues (APPSEC-71703, APPSEC-71740, linked issue b67a077e)</summary>
        FeatureLookupUninitialized,
    }

    [Theory]
    [InlineData(RouteDataFailure.ContextDisposed)]
    [InlineData(RouteDataFailure.FeatureLookupDisposed)]
    [InlineData(RouteDataFailure.FeatureLookupUninitialized)]
    public void GivenARecycledContext_WhenTheRouteDataIsRead_ThenNoExceptionEscapes(RouteDataFailure failure)
    {
        var transport = new SecurityCoordinator.HttpTransport(CreateContext(failure));

        var read = () => transport.RouteData;

        read.Should().NotThrow().Which.Should().BeNull();
    }

    // APPSEC-71596 / APPSEC-71740: RunWaf from the request pipeline and from the response start hook
    [Theory]
    [InlineData(RouteDataFailure.ContextDisposed, false)]
    [InlineData(RouteDataFailure.ContextDisposed, true)]
    [InlineData(RouteDataFailure.FeatureLookupDisposed, false)]
    [InlineData(RouteDataFailure.FeatureLookupDisposed, true)]
    [InlineData(RouteDataFailure.FeatureLookupUninitialized, false)]
    [InlineData(RouteDataFailure.FeatureLookupUninitialized, true)]
    public async Task GivenARecycledContext_WhenTheWafRuns_ThenNoWafErrorIsReported(RouteDataFailure failure, bool lastWafCall)
    {
        using var security = new AppSec.Security(waf: CreateWaf().Waf!);
        var span = CreateSpan(out var traceContext);
        var coordinator = SecurityCoordinator.Get(security, span, new SecurityCoordinator.HttpTransport(CreateContext(failure)));

        var metrics = await RecordAsync(() => coordinator.RunWaf(new Dictionary<string, object> { { AddressesConstants.RequestMethod, "GET" } }, lastWafCall));

        metrics.Should().NotContain(m => m.Name == "waf.error");
        var requestMetrics = await WafRequestsTelemetryTests.CloseAsync(traceContext.AppSecRequestContext);
        requestMetrics.Where(m => m.Name == "waf.requests").SelectMany(m => m.Tags).Should().NotContain("waf_error:true");
    }

    // APPSEC-71703: RaspModule.RunWafRasp hands exactly these arguments to RunWaf
    [Theory]
    [InlineData(RouteDataFailure.ContextDisposed)]
    [InlineData(RouteDataFailure.FeatureLookupDisposed)]
    [InlineData(RouteDataFailure.FeatureLookupUninitialized)]
    public async Task GivenARecycledContext_WhenARaspRunHappens_ThenNoRaspErrorIsReported(RouteDataFailure failure)
    {
        using var security = new AppSec.Security(waf: CreateWaf(ruleFile: "rasp-rule-set.json").Waf!);
        var span = CreateSpan(out _);
        var coordinator = SecurityCoordinator.Get(security, span, new SecurityCoordinator.HttpTransport(CreateContext(failure)));

        var metrics = await RecordAsync(() => coordinator.RunWaf(SqlInjectionArgs, runWithEphemeral: true, raspAddress: AddressesConstants.DBStatement));

        metrics.Should().NotContain(m => m.Name == "rasp.error");
    }

    private static HttpContext CreateContext(RouteDataFailure failure)
    {
        // only the route data fails, as when the context is recycled between two reads of the same RunWaf
        var context = new Mock<HttpContext>();
        var response = new Mock<HttpResponse>();
        response.Setup(r => r.StatusCode).Returns(200);
        context.Setup(c => c.Response).Returns(response.Object);
        context.Setup(c => c.Items).Returns(new Dictionary<object, object>());

        if (failure == RouteDataFailure.ContextDisposed)
        {
            context.Setup(c => c.Features).Throws(new ObjectDisposedException(nameof(HttpContext)));
            return context.Object;
        }

        Exception exception = failure == RouteDataFailure.FeatureLookupDisposed ? new ObjectDisposedException(nameof(IFeatureCollection)) : new NullReferenceException();
        var features = new Mock<IFeatureCollection>();
        features.Setup(f => f[typeof(IRoutingFeature)]).Throws(exception);
        features.Setup(f => f.Get<IRoutingFeature>()).Throws(exception);
        context.Setup(c => c.Features).Returns(features.Object);
        return context.Object;
    }

    private static Span CreateSpan(out TraceContext traceContext)
    {
        traceContext = new TraceContext(new EmptyDatadogTracer());
        var spanContext = new SpanContext(parent: null, traceContext, serviceName: "test", traceId: (TraceId)100, spanId: 200);
        return new Span(spanContext, DateTimeOffset.Now);
    }

    private static async Task<List<(string Name, string[] Tags)>> RecordAsync(Action run)
    {
        var collector = new MetricsTelemetryCollector(Timeout.InfiniteTimeSpan);
        var previousMetrics = TelemetryFactory.SetMetricsForTesting(collector);

        try
        {
            run();
        }
        finally
        {
            TelemetryFactory.SetMetricsForTesting(previousMetrics);
        }

        await collector.DisposeAsync();
        return collector.GetMetrics().Metrics?.Select(m => (m.Metric, m.Tags ?? [])).ToList() ?? [];
    }
}
#endif
