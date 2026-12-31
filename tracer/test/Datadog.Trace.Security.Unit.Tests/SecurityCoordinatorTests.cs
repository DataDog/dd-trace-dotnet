// <copyright file="SecurityCoordinatorTests.cs" company="Datadog">
// Unless explicitly stated otherwise all files in this repository are licensed under the Apache 2 License.
// This product includes software developed at Datadog (https://www.datadoghq.com/). Copyright 2017 Datadog, Inc.
// </copyright>

using System;
using System.Collections;
using System.Collections.Generic;
using System.IO;
using System.Threading.Tasks;
using System.Web;
using Datadog.Trace.AppSec;
using Datadog.Trace.AppSec.Coordinator;
using Datadog.Trace.AppSec.Waf;
using Datadog.Trace.AppSec.Waf.NativeBindings;
using Datadog.Trace.Configuration;
using Datadog.Trace.Security.Unit.Tests.Utils;
using Datadog.Trace.TestHelpers.TestTracer;
using FluentAssertions;
#if NETCOREAPP
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Http.Features;
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.Primitives;
#endif
using Moq;
using Xunit;
using static Datadog.Trace.AppSec.Coordinator.SecurityCoordinator;

namespace Datadog.Trace.Security.Unit.Tests
{
    public class SecurityCoordinatorTests : WafLibraryRequiredTest
    {
#if NETCOREAPP
        private const string CfRayTag = "http.request.headers.cf-ray";

#endif
        [Fact]
        public void DefaultBehavior()
        {
            var target = new AppSec.Security();
            var span = new Span(new SpanContext(1, 1), new System.DateTimeOffset());
            var secCoord = SecurityCoordinator.TryGet(target, span);
            secCoord.Should().BeNull();
        }

#if !NETFRAMEWORK
        [Fact]
        public void GivenSecurityCoordinatorInstance_WhenScanNullQuery_NoException()
        {
            var contextMoq = new Mock<HttpContext>();
            var requestMock = new Mock<HttpRequest>();
            contextMoq.Setup(x => x.Response).Returns(new Mock<HttpResponse>().Object);
            var context = contextMoq.Object;
            requestMock.Setup(x => x.Query).Returns((IQueryCollection)null); // The class DefaultHttpRequest allows setting Query to null.
            var headerMock = new Mock<IHeaderDictionary>();
            headerMock.Setup(x => x.Keys).Returns(new string[0]);
            requestMock.Setup(x => x.Headers).Returns(headerMock.Object); // The class DefaultHttpRequest creates empty header list in the getter if headers are null.
            requestMock.Setup(x => x.HttpContext).Returns(context);
            contextMoq.Setup(x => x.Request).Returns(requestMock.Object);
            CoreHttpContextStore.Instance.Set(context);
            var traceContext = new TraceContext(new EmptyDatadogTracer());
            traceContext.AppSecRequestContext.DisposeAdditiveContext();
            var spanContext = new SpanContext(parent: null, traceContext, serviceName: "My Service Name", traceId: (TraceId)100, spanId: 200);
            var span = new Span(spanContext, DateTimeOffset.Now);
            var security = new AppSec.Security();
            var securityCoordinator = TryGet(security, span);
            securityCoordinator.Value.Scan();
        }
    #endif

#if NETCOREAPP

        [Fact]
        public void GivenAnEndedRequest_WhenRunWaf_ThenResultIsNull()
        {
            CoreHttpContextStore.Instance.Set(new Mock<HttpContext>().Object);
            var traceContext = new TraceContext(new EmptyDatadogTracer());
            traceContext.AppSecRequestContext.DisposeAdditiveContext();
            var spanContext = new SpanContext(parent: null, traceContext, serviceName: "My Service Name", traceId: (TraceId)100, spanId: 200);
            var span = new Span(spanContext, DateTimeOffset.Now);
            var initResult = CreateWaf();
            var waf = initResult.Waf;
            waf.Should().NotBeNull();
            var security = new AppSec.Security(waf: waf);
            var securityCoordinator = TryGet(security, span);
            var result = securityCoordinator.Value.RunWaf(new Dictionary<string, object> { { AddressesConstants.RequestMethod, "GET" } }, runWithEphemeral: true, raspAddress: AddressesConstants.DBStatement);
            result.Should().BeNull();
        }

        [Fact]
        public async Task GivenAWafRunThatFailsToBind_WhenTheRequestEnds_ThenWafRequestsReportsAWafError()
        {
            var contextMoq = new Mock<HttpContext>();
            contextMoq.Setup(x => x.Features).Returns(new Mock<IFeatureCollection>().Object);
            contextMoq.Setup(x => x.Response.StatusCode).Returns(200);
            var traceContext = new TraceContext(new EmptyDatadogTracer());
            var spanContext = new SpanContext(parent: null, traceContext, serviceName: "My Service Name", traceId: (TraceId)100, spanId: 200);
            var span = new Span(spanContext, DateTimeOffset.Now);
            var waf = CreateWaf().Waf;
            waf.Should().NotBeNull();
            var security = new AppSec.Security(waf: waf);
            var securityCoordinator = Get(security, span, new HttpTransport(contextMoq.Object));

            // the encoder throws while binding the addresses, inside the try of RunWaf and before the WAF runs
            var result = securityCoordinator.RunWaf(new Dictionary<string, object> { { AddressesConstants.RequestHeaderNoCookies, new UnreadableHeaders() } });

            result.Should().BeNull();
            var metrics = await WafRequestsTelemetryTests.CloseAsync(traceContext.AppSecRequestContext);
            metrics.Should().ContainSingle(m => m.Name == "waf.requests").Which.Tags.Should().Contain("waf_error:true");
        }

        [Fact]
        public async Task GivenHttpTransportInstanceWithUninitializedContext_WhenRunWaf_ThenResultIsNull()
        {
            var settings = TracerSettings.Create(new Dictionary<string, object>());
            await using var tracer = TracerHelper.Create(settings);
            var rootTestScope = (Scope)tracer.StartActive("test.trace");

            var contextMoq = new Mock<HttpContext>();
            contextMoq.Setup(x => x.Request).Throws(new NullReferenceException("Test exception"));
            var context = contextMoq.Object;
            CoreHttpContextStore.Instance.Set(context);

            using var security = new AppSec.Security();
            var securityCoordinator = TryGet(security, rootTestScope.Span);
            securityCoordinator.HasValue.Should().BeTrue();

            var nativeResult = new DdwafObjectStruct { Type = DDWAF_OBJ_TYPE.DDWAF_OBJ_MAP };
            var totals = default(WafRunTotals);
            var result = new Result(ref nativeResult, WafReturnCode.Match, ref totals);
            securityCoordinator.Value.Reporter.TryReport(result, true);

            rootTestScope.Span.Tags.GetTag(Tags.AppSecBlocked).Should().Be("true");
        }

        [Fact]
        public async Task GivenHttpTransportInstanceWithUninitializedContext_WhenAccessingStatusCode_ThenResultIsNull()
        {
            var settings = TracerSettings.Create(new Dictionary<string, object>());
            await using var tracer = TracerHelper.Create(settings);
            var rootTestScope = (Scope)tracer.StartActive("test.trace");

            var wafContext = new Mock<IContext>();

            var mockedFeatures = new Mock<IFeatureCollection>();
            mockedFeatures.Setup(x => x.Get<IContext>()).Returns(wafContext.Object);

            var contextMoq = new Mock<HttpContext>();
            contextMoq.Setup(x => x.Response.StatusCode).Throws(new NullReferenceException("Test exception"));
            contextMoq.Setup(x => x.Features).Returns(mockedFeatures.Object);

            using var security = new AppSec.Security();
            var securityCoordinator = SecurityCoordinator.Get(security, rootTestScope.Span, new HttpTransport(contextMoq.Object));
            var result = securityCoordinator.RunWaf(new(), runWithEphemeral: true, raspAddress: AddressesConstants.DBStatement);
            result.Should().BeNull();
        }

        [Fact]
        public void GivenSecurityCoordinatorInstanceWithNotDisposedContext_WheRunWaf_ThenResultIsNull()
        {
            var httpContextMock = new Mock<HttpContext>();
            var httpResponseMock = new Mock<HttpResponse>();
            httpResponseMock.Setup(x => x.StatusCode).Returns(200);
            httpContextMock.Setup(x => x.Response).Returns(httpResponseMock.Object);
            var mockRoutingData = new Mock<IRoutingFeature>();
            mockRoutingData.Setup(x => x.RouteData).Returns(new RouteData());
            httpContextMock.Setup(x => x.Features[typeof(IRoutingFeature)]).Returns(mockRoutingData.Object);
            var httpTransport = new HttpTransport(httpContextMock.Object);
            var traceContext = new TraceContext(new EmptyDatadogTracer());
            var spanContext = new SpanContext(parent: null, traceContext, serviceName: "My Service Name", traceId: (TraceId)100, spanId: 200);
            var span = new Span(spanContext, DateTimeOffset.Now);
            var initResult = CreateWaf();
            var waf = initResult.Waf;
            waf.Should().NotBeNull();
            var security = new AppSec.Security(waf: waf);
            var securityCoordinator = Get(security, span, httpTransport);
            var result = securityCoordinator.RunWaf(new Dictionary<string, object> { { AddressesConstants.RequestMethod, "GET" } }, runWithEphemeral: true, raspAddress: AddressesConstants.DBStatement);
            result.Should().NotBeNull();
        }

        [Fact]
        public void GivenTwoHttpContextsOnTheSameTrace_WhenOneIsBlocked_ThenBothAre()
        {
            using var security = new AppSec.Security();
            var span = CreateSpan();
            var first = Get(security, span, new Mock<HttpContext>().Object);
            var second = Get(security, span, new Mock<HttpContext>().Object);
            var result = new Mock<IResult>();
            result.SetupGet(x => x.ShouldBlock).Returns(true);
            second.BlockAttempted.Should().BeFalse();

            first.MarkBlockAndReport(result.Object, blocked: false);

            first.BlockAttempted.Should().BeTrue();
            second.BlockAttempted.Should().BeTrue();
        }

        [Fact]
        public void GivenExternalWafHeadersAlreadyReported_WhenReportingAgain_ThenTheTagIsNotOverwritten()
        {
            using var security = new AppSec.Security();
            var span = CreateSpan();

            Get(security, span, CreateContextWithCfRay("first")).Reporter.TryReport(new Mock<IResult>().Object, blocked: false);
            Get(security, span, CreateContextWithCfRay("second")).Reporter.TryReport(new Mock<IResult>().Object, blocked: false);

            span.GetTag(CfRayTag).Should().Be("first");
        }

        [Fact]
        public void GivenUnreadableRequestHeaders_WhenReportingAgain_ThenExternalWafHeadersAreStillReported()
        {
            using var security = new AppSec.Security();
            var span = CreateSpan();
            var disposedContext = new Mock<HttpContext>();
            disposedContext.Setup(x => x.Request).Throws(new ObjectDisposedException(nameof(HttpContext)));

            Get(security, span, disposedContext.Object).Reporter.TryReport(new Mock<IResult>().Object, blocked: false);
            Get(security, span, CreateContextWithCfRay("first")).Reporter.TryReport(new Mock<IResult>().Object, blocked: false);

            span.GetTag(CfRayTag).Should().Be("first");
        }
#endif

#if NETFRAMEWORK
        [Fact]
        public void GivenSecurityCoordinatorInstanceWithResponseHeadersWritten_WheBlock_ThenBlockExceptionAndNoError()
        {
            var traceContext = new TraceContext(new EmptyDatadogTracer());
            var spanContext = new SpanContext(parent: null, traceContext, serviceName: "My Service Name", traceId: (TraceId)100, spanId: 200);
            var span = new Span(spanContext, new DateTimeOffset());
            TextWriter textWriter = new StringWriter();
            var response = new HttpResponse(textWriter)
            {
                StatusCode = 200
            };

            // set response.HeadersWritten = true by reflection. The setter is internal.
            var headersWrittenProperty = response.GetType().GetProperty("HeadersWritten", System.Reflection.BindingFlags.Public | System.Reflection.BindingFlags.Instance);
            headersWrittenProperty.SetValue(response, true);

            HttpContext.Current = new HttpContext(new HttpRequest("file", "http://localhost/benchmarks", "data=param"), response);
            using var security = new AppSec.Security();
            var securityCoordinator = SecurityCoordinator.TryGet(security, span);
            securityCoordinator.Should().NotBeNull();
            var resultMock = new Mock<IResult>();
            resultMock.SetupGet(x => x.ShouldBlock).Returns(true);
            resultMock.SetupGet(x => x.BlockInfo).Returns(new Dictionary<string, object>());

            try
            {
                securityCoordinator?.ReportAndBlock(resultMock.Object, () => Console.WriteLine("Telemetry reported"));
                Assert.Fail("Expected BlockException");
            }
            catch (BlockException)
            {
                // We cannot change the status code after the response has been written
                response.StatusCode.Should().Be(200);
            }
        }
#endif

#if NETCOREAPP
        private static Span CreateSpan()
        {
            var traceContext = new TraceContext(new EmptyDatadogTracer());
            var spanContext = new SpanContext(parent: null, traceContext, serviceName: "My Service Name", traceId: (TraceId)100, spanId: 200);
            return new Span(spanContext, DateTimeOffset.Now);
        }

        private static HttpContext CreateContextWithCfRay(string value)
        {
            StringValues headerValue = value;
            var headers = new Mock<IHeaderDictionary>();
            headers.Setup(x => x.TryGetValue("CF-ray", out headerValue)).Returns(true);
            var context = new Mock<HttpContext>();
            context.Setup(x => x.Request.Headers).Returns(headers.Object);
            return context.Object;
        }

        private sealed class UnreadableHeaders : IEnumerable<KeyValuePair<string, string>>
        {
            public IEnumerator<KeyValuePair<string, string>> GetEnumerator() => throw new InvalidOperationException("Collection was modified");

            IEnumerator IEnumerable.GetEnumerator() => GetEnumerator();
        }
#endif
    }
}
