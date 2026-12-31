// <copyright file="AspNetCoreDiagnosticObserverTests.cs" company="Datadog">
// Unless explicitly stated otherwise all files in this repository are licensed under the Apache 2 License.
// This product includes software developed at Datadog (https://www.datadoghq.com/). Copyright 2017 Datadog, Inc.
// </copyright>

#if !NETFRAMEWORK
using System;
using System.Collections.Generic;
using System.Collections.Specialized;
using System.Net;
using System.Threading.Tasks;
using Datadog.Trace.Agent;
using Datadog.Trace.Agent.DiscoveryService;
using Datadog.Trace.AppSec;
using Datadog.Trace.Configuration;
using Datadog.Trace.Configuration.Telemetry;
using Datadog.Trace.Debugger;
using Datadog.Trace.Debugger.SpanCodeOrigin;
using Datadog.Trace.DiagnosticListeners;
using Datadog.Trace.Iast.Settings;
using Datadog.Trace.PlatformHelpers;
using Datadog.Trace.RemoteConfigurationManagement;
using Datadog.Trace.Sampling;
using Datadog.Trace.TestHelpers;
using Datadog.Trace.TestHelpers.TestTracer;
using FluentAssertions;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Hosting.Internal;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Http.Features;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Routing.Patterns;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using Moq;
using Xunit;

namespace Datadog.Trace.Tests.DiagnosticListeners
{
    [Collection(nameof(TracerInstanceTestCollection))]
    [TracerRestorer]
    public class AspNetCoreDiagnosticObserverTests
    {
        [Fact]
        public async Task CompleteDiagnosticObserverTest()
        {
            await using var tracer = GetTracer();

            var builder = new WebHostBuilder()
                .UseStartup<Startup>();

            using var testServer = new TestServer(builder);
            var client = testServer.CreateClient();
            var (security, iast) = GetSecurity();
            var spanCodeOrigin = GetSpanCodeOrigin();
            var observers = new List<DiagnosticObserver> { new AspNetCoreDiagnosticObserver(tracer, security, iast, spanCodeOrigin) };
            string retValue = null;

            using (var diagnosticManager = new DiagnosticManager(observers))
            {
                diagnosticManager.Start();
                DiagnosticManager.Instance = diagnosticManager;
                retValue = await client.GetStringAsync("/Home");
                try
                {
                    await client.GetStringAsync("/Home/error");
                }
                catch { }
                DiagnosticManager.Instance = null;
            }

            _ = retValue;
        }

        [Theory]
        [CombinatorialData]
        public async Task HttpRequestIn_PopulateSpan(bool hasResourceBasedSamplingRules)
        {
            await using var tracer = GetTracer(hasResourceBasedSamplingRules);
            var (security, iast) = GetSecurity();
            var spanCodeOrigin = GetSpanCodeOrigin();

            IObserver<KeyValuePair<string, object>> observer = new AspNetCoreDiagnosticObserver(tracer, security, iast, spanCodeOrigin);

            var context = new HostingApplication.Context { HttpContext = GetHttpContext() };

            observer.OnNext(new KeyValuePair<string, object>("Microsoft.AspNetCore.Hosting.HttpRequestIn.Start", context));

            var scope = tracer.ActiveScope;

            Assert.NotNull(scope);

            var span = scope.Span;

            Assert.NotNull(span);

            Assert.Equal("aspnet_core.request", span.OperationName);
            Assert.Equal("aspnet_core", span.GetTag(Tags.InstrumentationName));
            Assert.Equal(SpanTypes.Web, span.Type);
            Assert.Equal(SpanKinds.Server, span.GetTag(Tags.SpanKind));
            Assert.Equal("GET", span.GetTag(Tags.HttpMethod));
            Assert.Equal("localhost", span.GetTag(Tags.HttpRequestHeadersHost));
            Assert.Equal("http://localhost/home/1/action", span.GetTag(Tags.HttpUrl));

            // Resource isn't populated until request end, unless we have resource-based sampling rules
            if (!hasResourceBasedSamplingRules)
            {
                observer.OnNext(new KeyValuePair<string, object>("Microsoft.AspNetCore.Hosting.HttpRequestIn.Stop", context));
            }

            Assert.Equal("GET /home/?/action", span.ResourceName);
        }

        [Theory]
        [CombinatorialData]
        public async Task HttpRequestIn_SetsNetworkProtocolVersionOnlyWithOtelSemantics(bool otelSemanticsEnabled)
        {
            var settings = TracerSettings.Create(new()
            {
                { ConfigurationKeys.OpenTelemetry.OtelSemanticsEnabled, otelSemanticsEnabled ? "1" : "0" },
            });

            await using var tracer = TracerHelper.CreateWithFakeAgent(settings);
            var (security, iast) = GetSecurity();
            var spanCodeOrigin = GetSpanCodeOrigin();

            IObserver<KeyValuePair<string, object>> observer = new AspNetCoreDiagnosticObserver(tracer, security, iast, spanCodeOrigin);

            var httpContext = GetHttpContext();
            httpContext.Request.Protocol = "HTTP/1.1";

            var context = new HostingApplication.Context { HttpContext = httpContext };

            observer.OnNext(new KeyValuePair<string, object>("Microsoft.AspNetCore.Hosting.HttpRequestIn.Start", context));

            tracer.ActiveScope.Span.GetTag(Tags.NetworkProtocolVersion).Should().Be(otelSemanticsEnabled ? "1.1" : null);

            observer.OnNext(new KeyValuePair<string, object>("Microsoft.AspNetCore.Hosting.HttpRequestIn.Stop", context));
        }

        [Theory]
        [CombinatorialData]
        public async Task HttpRequestIn_SetsClientIpAndPeerPortTagsBasedOnSettings(
            bool otelSemanticsEnabled,
            bool ipHeaderEnabled,
            bool hasForwardedHeader,
            bool hasRemoteIp,
            bool hasRemotePort)
        {
            var settings = TracerSettings.Create(new()
            {
                { ConfigurationKeys.OpenTelemetry.OtelSemanticsEnabled, otelSemanticsEnabled ? "1" : "0" },
                { ConfigurationKeys.IpHeaderEnabled, ipHeaderEnabled ? "1" : "0" },
            });

            await using var tracer = TracerHelper.CreateWithFakeAgent(settings);
            var (security, iast) = GetSecurity();
            var spanCodeOrigin = GetSpanCodeOrigin();

            IObserver<KeyValuePair<string, object>> observer = new AspNetCoreDiagnosticObserver(tracer, security, iast, spanCodeOrigin);

            var httpContext = GetHttpContext();
            httpContext.Connection.RemoteIpAddress = hasRemoteIp ? IPAddress.Loopback : null;
            httpContext.Connection.RemotePort = hasRemotePort ? 12345 : 0;

            if (hasForwardedHeader)
            {
                httpContext.Request.Headers.Add("x-forwarded-for", "203.0.113.42");
            }

            var context = new HostingApplication.Context { HttpContext = httpContext };

            observer.OnNext(new KeyValuePair<string, object>("Microsoft.AspNetCore.Hosting.HttpRequestIn.Start", context));

            var span = tracer.ActiveScope.Span;
            var expectedPeerIp = ipHeaderEnabled && hasRemoteIp ? "127.0.0.1" : null;
            var expectedClientIp = ipHeaderEnabled && hasForwardedHeader ? "203.0.113.42" : expectedPeerIp;

            span.GetTag(Tags.HttpClientIp).Should().Be(expectedClientIp);
            span.GetTag(Tags.NetworkClientIp).Should().Be(expectedPeerIp);
            span.GetTag(Tags.NetworkPeerPort).Should().Be(ipHeaderEnabled && otelSemanticsEnabled && hasRemoteIp && hasRemotePort ? "12345" : null);

            observer.OnNext(new KeyValuePair<string, object>("Microsoft.AspNetCore.Hosting.HttpRequestIn.Stop", context));
        }

        [Fact]
        public async Task EndpointMatched_DoesNotMutateTrackingFeature_WhenRouteTemplateResourceNamesAreDisabled()
        {
            var tracerSettings = new TracerSettings(new NameValueConfigurationSource(new NameValueCollection
            {
                { ConfigurationKeys.FeatureFlags.RouteTemplateResourceNamesEnabled, "0" },
            }));
            await using var tracer = TracerHelper.CreateWithFakeAgent(tracerSettings);
            var (security, iast) = GetSecurity();
            var spanCodeOrigin = GetSpanCodeOrigin(enabled: true);

            IObserver<KeyValuePair<string, object>> observer = new AspNetCoreDiagnosticObserver(tracer, security, iast, spanCodeOrigin);

            var httpContext = GetHttpContext();
            var startContext = new HostingApplication.Context { HttpContext = httpContext };

            observer.OnNext(new KeyValuePair<string, object>("Microsoft.AspNetCore.Hosting.HttpRequestIn.Start", startContext));

            var trackingFeature = httpContext.Items[AspNetCoreHttpRequestHandler.HttpContextTrackingKey]
                                             .Should()
                                             .BeOfType<AspNetCoreHttpRequestHandler.RequestTrackingFeature>()
                                             .Subject;

            trackingFeature.IsUsingEndpointRouting.Should().BeFalse();
            trackingFeature.IsFirstPipelineExecution.Should().BeTrue();

            httpContext.Features.Set<IEndpointFeature>(new TestEndpointFeature(CreateRouteEndpoint()));

            observer.OnNext(new KeyValuePair<string, object>(
                "Microsoft.AspNetCore.Routing.EndpointMatched",
                new { HttpContext = httpContext }));

            trackingFeature.IsUsingEndpointRouting.Should().BeFalse();
            trackingFeature.IsFirstPipelineExecution.Should().BeTrue();
        }

        [Fact]
        public async Task EndpointMatched_MutatesTrackingFeature_WhenRouteEndpointCannotBeExtracted()
        {
            await using var tracer = TracerHelper.CreateWithFakeAgent(new TracerSettings());
            var (security, iast) = GetSecurity();
            var spanCodeOrigin = GetSpanCodeOrigin();

            IObserver<KeyValuePair<string, object>> observer = new AspNetCoreDiagnosticObserver(tracer, security, iast, spanCodeOrigin);

            var httpContext = GetHttpContext();
            var startContext = new HostingApplication.Context { HttpContext = httpContext };

            observer.OnNext(new KeyValuePair<string, object>("Microsoft.AspNetCore.Hosting.HttpRequestIn.Start", startContext));

            var trackingFeature = httpContext.Items[AspNetCoreHttpRequestHandler.HttpContextTrackingKey]
                                             .Should()
                                             .BeOfType<AspNetCoreHttpRequestHandler.RequestTrackingFeature>()
                                             .Subject;

            trackingFeature.IsUsingEndpointRouting.Should().BeFalse();
            trackingFeature.IsFirstPipelineExecution.Should().BeTrue();

            httpContext.Features.Set<IEndpointFeature>(new TestEndpointFeature(new Endpoint(TestEndpointDelegate, EndpointMetadataCollection.Empty, "FallbackEndpoint")));

            observer.OnNext(new KeyValuePair<string, object>(
                "Microsoft.AspNetCore.Routing.EndpointMatched",
                new { HttpContext = httpContext }));

            trackingFeature.IsUsingEndpointRouting.Should().BeTrue();
            trackingFeature.IsFirstPipelineExecution.Should().BeFalse();
        }

#if NET6_0_OR_GREATER
        [Fact]
        public void AspNetCoreEndpointCodeOrigin_ExtractsTypeAndMethodFromRequestDelegate()
        {
            // Arrange
            var target = new EndpointHandlerTarget();
            var expectedMethod = typeof(EndpointHandlerTarget).GetMethod(nameof(EndpointHandlerTarget.Handle));
            var routeEndpoint = new RouteEndpoint
            {
                RequestDelegate = new Datadog.Trace.DiagnosticListeners.RequestDelegate
                {
                    Method = expectedMethod,
                    Target = target
                }
            };

            // Act
            var success = AspNetCoreEndpointCodeOrigin.TryGetTypeAndMethod(routeEndpoint, out var type, out var method);

            // Assert
            success.Should().BeTrue();
            type.Should().Be(typeof(EndpointHandlerTarget));
            method.Should().BeSameAs(expectedMethod);
        }

        [Fact]
        public void AspNetCoreEndpointCodeOrigin_ExtractsTypeAndMethodFromRequestDelegateTargetHandler()
        {
            // Arrange
            var handlerTarget = new EndpointHandlerTarget();
            var expectedMethod = typeof(EndpointHandlerTarget).GetMethod(nameof(EndpointHandlerTarget.Handle));
            var routeEndpoint = new RouteEndpoint
            {
                RequestDelegate = new Datadog.Trace.DiagnosticListeners.RequestDelegate
                {
                    Target = new RequestDelegateTarget(handlerTarget.Handle)
                }
            };

            // Act
            var success = AspNetCoreEndpointCodeOrigin.TryGetTypeAndMethod(routeEndpoint, out var type, out var method);

            // Assert
            success.Should().BeTrue();
            type.Should().Be(typeof(EndpointHandlerTarget));
            method.Should().BeSameAs(expectedMethod);
        }

        [Fact]
        public void AspNetCoreEndpointCodeOrigin_ReturnsFalseWhenEndpointHasNoHandler()
        {
            // Arrange
            var routeEndpoint = new RouteEndpoint
            {
                RequestDelegate = new Datadog.Trace.DiagnosticListeners.RequestDelegate()
            };

            // Act
            var success = AspNetCoreEndpointCodeOrigin.TryGetTypeAndMethod(routeEndpoint, out var type, out var method);

            // Assert
            success.Should().BeFalse();
            type.Should().BeNull();
            method.Should().BeNull();
        }

        [Fact]
        public async Task CompleteSingleSpanDiagnosticObserverTest()
        {
            await using var tracer = GetTracer();

            var builder = new WebHostBuilder()
               .UseStartup<Startup>();

            using var testServer = new TestServer(builder);
            var client = testServer.CreateClient();
            var (security, iast) = GetSecurity();
            var spanCodeOrigin = GetSpanCodeOrigin();
            var observers = new List<DiagnosticObserver> { new SingleSpanAspNetCoreDiagnosticObserver(tracer, security, iast, spanCodeOrigin) };
            string retValue = null;

            using (var diagnosticManager = new DiagnosticManager(observers))
            {
                diagnosticManager.Start();
                DiagnosticManager.Instance = diagnosticManager;
                retValue = await client.GetStringAsync("/Home");
                try
                {
                    await client.GetStringAsync("/Home/error");
                }
                catch { }
                DiagnosticManager.Instance = null;
            }

            _ = retValue;
        }

        [Theory]
        [CombinatorialData]
        public async Task HttpRequestIn_SingleSpanPopulateSpan(bool hasResourceBasedSamplingRules)
        {
            await using var tracer = GetTracer(hasResourceBasedSamplingRules);
            var (security, iast) = GetSecurity();
            var spanCodeOrigin = GetSpanCodeOrigin();

            IObserver<KeyValuePair<string, object>> observer = new SingleSpanAspNetCoreDiagnosticObserver(tracer, security, iast, spanCodeOrigin);

            var context = new HostingApplication.Context { HttpContext = GetHttpContext() };

            observer.OnNext(new KeyValuePair<string, object>("Microsoft.AspNetCore.Hosting.HttpRequestIn.Start", context));

            var scope = tracer.ActiveScope;

            Assert.NotNull(scope);

            var span = scope.Span;

            Assert.NotNull(span);

            Assert.Equal("aspnet_core.request", span.OperationName);
            Assert.Equal("aspnet_core", span.GetTag(Tags.InstrumentationName));
            Assert.Equal(SpanTypes.Web, span.Type);
            Assert.Equal(SpanKinds.Server, span.GetTag(Tags.SpanKind));
            Assert.Equal("GET", span.GetTag(Tags.HttpMethod));
            Assert.Equal("localhost", span.GetTag(Tags.HttpRequestHeadersHost));
            Assert.Equal("http://localhost/home/1/action", span.GetTag(Tags.HttpUrl));

            // Resource isn't populated until request end, unless we have resource-based sampling rules
            if (!hasResourceBasedSamplingRules)
            {
                observer.OnNext(new KeyValuePair<string, object>("Microsoft.AspNetCore.Hosting.HttpRequestIn.Stop", context));
            }

            Assert.Equal("GET /home/?/action", span.ResourceName);
        }

        [Theory]
        [CombinatorialData]
        public async Task HttpRequestIn_Stop_ClearsTheHttpContextStore(bool singleSpan)
        {
            await using var tracer = GetTracer();
            var (security, iast) = GetSecurity();
            var spanCodeOrigin = GetSpanCodeOrigin();

            IObserver<KeyValuePair<string, object>> observer = singleSpan
                ? new SingleSpanAspNetCoreDiagnosticObserver(tracer, security, iast, spanCodeOrigin)
                : new AspNetCoreDiagnosticObserver(tracer, security, iast, spanCodeOrigin);

            var context = new HostingApplication.Context { HttpContext = GetHttpContext() };
            CoreHttpContextStore.Instance.Set(context.HttpContext);

            observer.OnNext(new KeyValuePair<string, object>("Microsoft.AspNetCore.Hosting.HttpRequestIn.Stop", context));

            CoreHttpContextStore.Instance.Get().Should().BeNull();
        }
#endif

        private static ScopedTracer GetTracer(bool hasResourceBasedSamplingRules = false)
        {
            TracerSettings settings;
            if (hasResourceBasedSamplingRules)
            {
                settings = TracerSettings.Create(new()
                {
                    { ConfigurationKeys.CustomSamplingRules, """[{"sample_rate":0.0, "service":"*", "resource":"GET /status-code/?"}]""" },
                    { ConfigurationKeys.CustomSamplingRulesFormat, SamplingRulesFormat.Glob },
                });
            }
            else
            {
                settings = new TracerSettings();
            }

            var tracer = TracerHelper.CreateWithFakeAgent(settings);
            tracer.TracerManager.PerTraceSettings.HasResourceBasedSamplingRule.Should().Be(hasResourceBasedSamplingRules);
            return tracer;
        }

        private static (Security Security, Iast.Iast Iast) GetSecurity()
        {
            var settings = new NameValueConfigurationSource(new()
            {
                { ConfigurationKeys.AppSec.Enabled, "0" },
                { ConfigurationKeys.Iast.Enabled, "0" },
            });
            // This still uses a _bunch_ of shared state. Ideally we should pass that in instead of accessing statics
            var security = new Security(
                new SecuritySettings(settings, NullConfigurationTelemetry.Instance),
                rcmSubscriptionManager: Mock.Of<IRcmSubscriptionManager>());
            var iast = new Iast.Iast(new IastSettings(NullConfigurationSource.Instance, NullConfigurationTelemetry.Instance), NullDiscoveryService.Instance);
            return (security, iast);
        }

        private static SpanCodeOrigin GetSpanCodeOrigin(bool enabled = false)
        {
            var settings = new NameValueConfigurationSource(new()
            {
                { ConfigurationKeys.Debugger.CodeOriginForSpansEnabled, enabled ? "1" : "0" },
            });

            var co = new SpanCodeOrigin(new DebuggerSettings(settings, new NullConfigurationTelemetry()));
            return co;
        }

        private static Microsoft.AspNetCore.Routing.RouteEndpoint CreateRouteEndpoint()
            => new(
                TestEndpointDelegate,
                RoutePatternFactory.Parse("/home/{id?}/action"),
                order: 0,
                EndpointMetadataCollection.Empty,
                "HomeController.Index");

        private static Task TestEndpointDelegate(HttpContext context) => Task.CompletedTask;

        private static HttpContext GetHttpContext()
        {
            var httpContext = new DefaultHttpContext();

            httpContext.Request.Headers.Add("hello", "hello");
            httpContext.Request.Headers.Add("world", "world");

            httpContext.Request.Host = new HostString("localhost");
            httpContext.Request.Scheme = "http";
            httpContext.Request.Path = "/home/1/action";
            httpContext.Request.Method = "GET";

            return httpContext;
        }

        private sealed class TestEndpointFeature : IEndpointFeature
        {
            public TestEndpointFeature(Microsoft.AspNetCore.Http.Endpoint endpoint) => Endpoint = endpoint;

            public Microsoft.AspNetCore.Http.Endpoint Endpoint { get; set; }
        }

        private class Startup
        {
            public void ConfigureServices(IServiceCollection services)
            {
                services.AddMvc();
            }

            public void Configure(IApplicationBuilder builder)
            {
                builder.UseMvcWithDefaultRoute();
            }
        }

#if NET6_0_OR_GREATER
        private class EndpointHandlerTarget
        {
            public Task Handle(HttpContext context)
            {
                return Task.CompletedTask;
            }
        }

        private class RequestDelegateTarget
        {
#pragma warning disable SA1401 // Fields should be private
#pragma warning disable SA1307 // Accessible fields should begin with upper-case letter
            public readonly Delegate handler;
#pragma warning restore SA1307 // Accessible fields should begin with upper-case letter
#pragma warning restore SA1401 // Fields should be private

            public RequestDelegateTarget(Delegate handler)
            {
                this.handler = handler;
            }
        }
#endif
    }

    /// <summary>
    /// Simple controller used for the aspnetcore test
    /// </summary>
#pragma warning disable SA1402 // File may only contain a single class
    public class HomeController : Controller
    {
        public async Task<string> Index()
        {
            await Task.Yield();
            return "Hello world";
        }

        public void Error()
        {
            throw new Exception();
        }
    }
}

#endif
