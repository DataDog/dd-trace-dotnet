// <copyright file="ApiSecurityTests.cs" company="Datadog">
// Unless explicitly stated otherwise all files in this repository are licensed under the Apache 2 License.
// This product includes software developed at Datadog (https://www.datadoghq.com/). Copyright 2017 Datadog, Inc.
// </copyright>

using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Collections.Specialized;
using System.Linq;
using System.Reflection;
using System.Threading;
using System.Threading.Tasks;
using Datadog.Trace.AppSec;
using Datadog.Trace.AppSec.Coordinator;
using Datadog.Trace.AppSec.Waf;
using Datadog.Trace.Configuration;
using Datadog.Trace.Configuration.Telemetry;
using Datadog.Trace.Security.Unit.Tests.Iast;
using Datadog.Trace.Tagging;
using Datadog.Trace.TestHelpers.TestTracer;
using FluentAssertions;
using Moq;
using Xunit;

namespace Datadog.Trace.Security.Unit.Tests.ApiSec;

public class ApiSecurityTests
{
    [Theory]
    [InlineData(true, true, true, SamplingPriorityValues.UserKeep, true, "route0")]
    [InlineData(true, true, true, SamplingPriorityValues.AutoKeep, true, "route1")]
    [InlineData(true, true, true, SamplingPriorityValues.AutoReject, false, "route2")]
    [InlineData(true, true, false, SamplingPriorityValues.AutoKeep, false, "route3")]
    [InlineData(false, true, false, SamplingPriorityValues.AutoKeep, false, "route4")]
    [InlineData(true, true, true, SamplingPriorityValues.AutoKeep, false, null)]
    [InlineData(true, false, true, SamplingPriorityValues.AutoReject, true, "route2")]
    [InlineData(true, false, false, SamplingPriorityValues.AutoKeep, false, "route3")]
    [InlineData(false, true, true, SamplingPriorityValues.AutoKeep, false, "route6")]
    public async Task ApiSecurityTest(bool enable, bool apmTracingEnabled, bool lastCall, int samplingPriority, bool expectedResult, string route)
    {
        var transport = new Mock<HttpTransportBase>();

        var config = new Dictionary<string, object>
        {
            { Configuration.ConfigurationKeys.AppSec.ApiSecurityEnabled, enable },
            { Configuration.ConfigurationKeys.ApmTracingEnabled, apmTracingEnabled },
        };

        await using var tracer = TracerHelper.Create(TracerSettings.Create(config));

        var apiSec = new ApiSecurity(new SecuritySettings(new CustomSettingsForTests(config), new NullConfigurationTelemetry()));
        var dic = new Dictionary<string, object>();
        var tc = new TraceContext(tracer, new TraceTagCollection());
        tc.SetSamplingPriority(samplingPriority);
        var span = new Span(new SpanContext(SpanContext.None, tc, "Test"), DateTimeOffset.Now);
        span.SetTag(Tags.HttpRoute, route);
        var statusCode = 200;
        transport.SetupGet(t => t.StatusCode).Returns(statusCode);

        span.SetTag(Tags.HttpStatusCode, statusCode.ToString()); // TODO: We may need to test that setting http.response.status_code succeeds too
        span.SetTag(Tags.HttpMethod, "GET");
        var res = apiSec.ShouldAnalyzeSchema(lastCall, span, dic, transport.Object);
        if (res)
        {
            var res2 = apiSec.ShouldAnalyzeSchema(lastCall, span, dic, transport.Object);
            // less than 30 sec for same route, statuscode, method
            res2.Should().Be(false);
        }

        res.Should().Be(expectedResult);
        if (expectedResult)
        {
            dic.Should().ContainKey(AddressesConstants.WafContextProcessor);
        }

        if (enable && lastCall && (!apmTracingEnabled || SamplingPriorityValues.IsKeep(samplingPriority)))
        {
            transport.VerifyGet(t => t.RouteData, route is null ? Times.Never() : Times.AtLeastOnce());
            transport.VerifyGet(t => t.StatusCode, Times.AtLeastOnce);
        }
        else
        {
            transport.VerifyGet(t => t.RouteData, Times.Never);
            transport.VerifyGet(t => t.StatusCode, Times.Never);
        }
    }

    [Fact]
    public async Task GivenARouteDataReadThatBlocks_WhenSampling_ThenTheBlockExceptionPropagates()
    {
        var transport = new Mock<HttpTransportBase>();
        transport.SetupGet(t => t.StatusCode).Returns(200);
        transport.SetupGet(t => t.RouteData).Throws(new BlockException(new Mock<IResult>().Object));

        var config = new Dictionary<string, object> { { Configuration.ConfigurationKeys.AppSec.ApiSecurityEnabled, true } };
        await using var tracer = TracerHelper.Create(TracerSettings.Create(config));
        var apiSec = new ApiSecurity(new SecuritySettings(new CustomSettingsForTests(config), new NullConfigurationTelemetry()));
        var tc = new TraceContext(tracer, new TraceTagCollection());
        tc.SetSamplingPriority(SamplingPriorityValues.AutoKeep);
        var span = new Span(new SpanContext(SpanContext.None, tc, "Test"), DateTimeOffset.Now);
        span.SetTag(Tags.HttpRoute, "route");
        span.SetTag(Tags.HttpMethod, "GET");

        var sample = () => apiSec.ShouldAnalyzeSchema(lastWafCall: true, span, new Dictionary<string, object>(), transport.Object);

        sample.Should().Throw<BlockException>();
    }

    [Fact]
    public async Task ApiSecurityTestMaxRoutes()
    {
        var transport = new Mock<HttpTransportBase>();

        var maxRouteSize = 50;
        var config = new Dictionary<string, object> { { Configuration.ConfigurationKeys.AppSec.ApiSecurityEnabled, true } };
        await using var tracer = TracerHelper.Create(TracerSettings.Create(config));
        var apiSec = new ApiSecurity(new SecuritySettings(new CustomSettingsForTests(config), new NullConfigurationTelemetry()), maxRouteSize);
        var queue = new Queue<int>(maxRouteSize);
        for (var i = 0; i < maxRouteSize + 1; i++)
        {
            var dt = DateTime.UtcNow;
            if (queue.Count == maxRouteSize)
            {
                queue.Dequeue();
            }

            var route = $"route{i}";
            var method = $"GET{i}";
            var statusCode = i;
            transport.SetupGet(t => t.StatusCode).Returns(statusCode);

            var resHash = ApiSecurity.CombineHashes(route, method, statusCode);
            queue.Enqueue(resHash);
            var dic = new Dictionary<string, object>();
            var tc = new TraceContext(tracer, new TraceTagCollection());
            tc.SetSamplingPriority(SamplingPriorityValues.AutoKeep);

            var span = new Span(new SpanContext(SpanContext.None, tc, "Test"), dt);
            span.SetTag(Tags.HttpRoute, route);
            span.SetTag(Tags.HttpStatusCode, statusCode.ToString());
            span.SetTag(Tags.HttpMethod, method);
            var res = apiSec.ShouldAnalyzeSchema(true, span, dic, transport.Object);
            res.Should().BeTrue();
        }

        var innerDic = GetInnerOrderedDictionary(apiSec);
        innerDic.Count.Should().Be(maxRouteSize);
        var oldestElm = queue.First();
        var oldest = innerDic.Keys.Cast<int>().First();
        oldest.Should().Be(oldestElm);
    }

    [Fact]
    public async Task ApiSecurityTestMultiThread()
    {
        var transport = new Mock<HttpTransportBase>();

        var config = new Dictionary<string, object> { { Configuration.ConfigurationKeys.AppSec.ApiSecurityEnabled, true }, { Configuration.ConfigurationKeys.AppSec.ApiSecuritySampleDelay, 120 } };
        await using var tracer = TracerHelper.Create(TracerSettings.Create(config));
        var apiSec = new ApiSecurity(new SecuritySettings(new CustomSettingsForTests(config), new NullConfigurationTelemetry()));
        var dic = new Dictionary<string, object> { { "controller", "test" }, { "action", "test" } };
        transport.SetupGet(t => t.RouteData).Returns(dic);
        var tc = new TraceContext(tracer, new TraceTagCollection());
        tc.SetSamplingPriority(SamplingPriorityValues.AutoKeep);
        var dt = DateTime.UtcNow;

        var span = new Span(new SpanContext(SpanContext.None, tc, "Test"), dt);
        span.SetTag(Tags.HttpRoute, "{controller}/{action}");
        span.SetTag(Tags.HttpStatusCode, "200");
        span.SetTag(Tags.HttpMethod, "GET");
        List<Thread> threads = new();
        ConcurrentQueue<bool> results = new();
        for (var i = 0; i < 20; i++)
        {
            var thread = new Thread(
                o =>
                {
                    results.Enqueue(apiSec.ShouldAnalyzeSchema(true, span, dic, transport.Object));
                });
            threads.Add(thread);
        }

        foreach (var thread in threads)
        {
            thread.Start();
        }

        foreach (var thread in threads)
        {
            thread.Join();
        }

        var innerDic = GetInnerOrderedDictionary(apiSec);
        innerDic.Count.Should().Be(1);
        results.Should().ContainSingle(p => p == true);
    }

    private static OrderedDictionary GetInnerOrderedDictionary(ApiSecurity apiSec)
    {
        var processedRoutes = apiSec.GetType().GetField("_processedRoutes", BindingFlags.Instance | BindingFlags.NonPublic);
        var innerDic = processedRoutes.GetValue(apiSec) as OrderedDictionary;
        return innerDic;
    }
}
