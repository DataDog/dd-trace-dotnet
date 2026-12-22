// <copyright file="WebRequestV9IntegrationTests.cs" company="Datadog">
// Unless explicitly stated otherwise all files in this repository are licensed under the Apache 2 License.
// This product includes software developed at Datadog (https://www.datadoghq.com/). Copyright 2017 Datadog, Inc.
// </copyright>

#if NET6_0_OR_GREATER

#nullable enable

using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Collections.Specialized;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Http;
#if NET9_0_OR_GREATER
using System.Reflection;
#endif
using System.Runtime.ExceptionServices;
using System.Threading;
using System.Threading.Tasks;
using Datadog.Trace.Agent;
using Datadog.Trace.ClrProfiler.AutoInstrumentation.Http.HttpClient;
using Datadog.Trace.ClrProfiler.AutoInstrumentation.Http.WebRequest;
using Datadog.Trace.ClrProfiler.CallTarget;
using Datadog.Trace.Configuration;
using Datadog.Trace.ExtensionMethods;
using Datadog.Trace.Propagators;
using Datadog.Trace.TestHelpers;
using Datadog.Trace.TestHelpers.TestTracer;
using FluentAssertions;
using Xunit;

namespace Datadog.Trace.Tests.ClrProfiler.AutoInstrumentation.Http.WebRequest;

[Collection(nameof(TracerInstanceTestCollection))]
[TracerRestorer]
public class WebRequestV9IntegrationTests
{
    private static readonly Uri RequestUri = new("http://localhost:8080/api/test?BeginGetRequestStream_NoBuffering");

    [Theory]
    [CombinatorialData]
    public async Task UnbufferedRequestStream_GetResponseOnCallbackThread_CreatesWebRequestSpanWithStartTimeAndSuppressesHttpClient(
        bool useBeginGetRequestStream,
        bool useGetResponseAsync)
    {
        var writer = new CapturingAgentWriter();
        await using var tracer = TracerHelper.Create(agentWriter: writer);
        TracerRestorerAttribute.SetTracer(tracer);
        using var parent = tracer.StartActiveInternal("parent");

        var request = CreateHttpWebRequest(allowWriteStreamBuffering: false);
        var beforeBegin = TraceClock.Instance.UtcNow;
        var beginState = InvokeGetRequestStreamBegin(request, useBeginGetRequestStream);
        var afterBegin = TraceClock.Instance.UtcNow;

        try
        {
            // Propagation headers must be present, and x-datadog-tracing-enabled must never be added to request.Headers.
            request.Headers[HttpHeaderNames.TraceId].Should().NotBeNullOrEmpty();
            request.Headers[HttpHeaderNames.ParentId].Should().NotBeNullOrEmpty();
            request.Headers[HttpHeaderNames.TracingEnabled].Should().BeNull();

            // Simulate the underlying HttpClient.SendAsync running synchronously on the caller thread.
            // Its span must be suppressed so no duplicate HttpMessageHandler span is emitted.
            using var httpRequestMessage = CreateCopiedHttpRequestMessage(request);
            using var handler = new SocketsHttpHandler();
            var httpClientState = HttpMessageHandlerCommon.OnMethodBegin(
                handler,
                httpRequestMessage,
                CancellationToken.None,
                IntegrationId.HttpMessageHandler,
                IntegrationId.HttpSocketsHandler);
            httpClientState.Scope.Should().BeNull();

            var injectedContext = tracer.TracerManager.SpanContextPropagator.Extract(request.Headers.Wrap()).SpanContext
                .Should()
                .BeOfType<SpanContext>()
                .Subject;

            WaitForClockAdvance(afterBegin);
            var beforeGetResponse = TraceClock.Instance.UtcNow;

            // Simulate BeginGetRequestStream's async callback immediately invoking GetResponse/GetResponseAsync
            // on another thread BEFORE OnMethodEnd runs on the caller thread.
            // Run synchronously on a separate thread without awaiting so InvokeGetRequestStreamBegin and
            // InvokeGetRequestStreamEnd execute on the same caller thread, matching the synchronous CLR call.
            var callerThreadId = Environment.CurrentManagedThreadId;
            var (getResponseTraceId, getResponseSpanId, getResponseStartTime) = RunOnSeparateThread(() =>
            {
                Environment.CurrentManagedThreadId.Should().NotBe(callerThreadId);

                // Unrelated HttpClient calls on the callback thread must not be suppressed.
                using var unrelatedMessage = new HttpRequestMessage(HttpMethod.Get, RequestUri);
                using var unrelatedHandler = new SocketsHttpHandler();
                var unrelatedState = HttpMessageHandlerCommon.OnMethodBegin(
                    unrelatedHandler,
                    unrelatedMessage,
                    CancellationToken.None,
                    IntegrationId.HttpMessageHandler,
                    IntegrationId.HttpSocketsHandler);
                using (unrelatedState.Scope.Should().BeOfType<Scope>().Subject)
                {
                }

                var getResponseState = useGetResponseAsync
                    ? WebRequest_GetResponseAsync_Integration.OnMethodBegin(request)
                    : HttpWebRequest_GetResponse_Integration.OnMethodBegin(request);
                using var scope = getResponseState.Scope.Should().BeOfType<Scope>().Subject;
                return (scope.Span.TraceId128, scope.Span.SpanId, scope.Span.StartTime);
            });

            getResponseTraceId.Should().Be(injectedContext.TraceId128);
            getResponseSpanId.Should().Be(injectedContext.SpanId);
            getResponseStartTime.Should().BeOnOrAfter(beforeBegin).And.BeOnOrBefore(afterBegin);
            getResponseStartTime.Should().BeBefore(beforeGetResponse);

            // EndGetResponse after GetResponse/GetResponseAsync must not emit a duplicate span
            // (even when called without an active HTTP scope, e.g. under ExecutionContext.SuppressFlow).
            HttpWebRequest_EndGetResponseV9_Integration.OnMethodEnd<HttpWebRequest, WebResponse>(
                request,
                returnValue: null,
                exception: null,
                CallTargetState.GetDefault());
        }
        finally
        {
            InvokeGetRequestStreamEnd(request, useBeginGetRequestStream, exception: null, in beginState);
        }

        // HttpMessageHandler tracing on the caller thread must be restored after OnMethodEnd
        // (probe with a message matching the former scope's URI, method, and headers).
        using (var postCallMessage = CreateCopiedHttpRequestMessage(request))
        using (var postCallHandler = new SocketsHttpHandler())
        {
            var postCallState = HttpMessageHandlerCommon.OnMethodBegin(
                postCallHandler,
                postCallMessage,
                CancellationToken.None,
                IntegrationId.HttpMessageHandler,
                IntegrationId.HttpSocketsHandler);
            using var postCallScope = postCallState.Scope.Should().BeOfType<Scope>().Subject;
            postCallScope.Span.GetTag(Tags.InstrumentationName).Should().Be(nameof(IntegrationId.HttpMessageHandler));
        }

        parent.Dispose();
        writer.Spans.Where(s => s.GetTag(Tags.InstrumentationName) == nameof(IntegrationId.WebRequest))
            .Should()
            .ContainSingle();
    }

    [Theory]
    [CombinatorialData]
    public async Task UnbufferedRequestStream_EndGetResponse_CreatesWebRequestSpanWithRecordedStartTime(
        bool useBeginGetRequestStream,
        bool flipAllowWriteStreamBufferingBeforeEndGetResponse)
    {
        var writer = new CapturingAgentWriter();
        await using var tracer = TracerHelper.Create(agentWriter: writer);
        TracerRestorerAttribute.SetTracer(tracer);

        var request = CreateHttpWebRequest(allowWriteStreamBuffering: false);
        var beforeBegin = TraceClock.Instance.UtcNow;
        DateTimeOffset afterBegin;

        using (tracer.StartActiveInternal("parent"))
        {
            var beginState = InvokeGetRequestStreamBegin(request, useBeginGetRequestStream);
            afterBegin = TraceClock.Instance.UtcNow;
            InvokeGetRequestStreamEnd(request, useBeginGetRequestStream, exception: null, in beginState);

            if (flipAllowWriteStreamBufferingBeforeEndGetResponse)
            {
                request.AllowWriteStreamBuffering = true;
            }

            tracer.TracerManager.SpanContextPropagator.Extract(request.Headers.Wrap()).SpanContext.Should().NotBeNull();

            WaitForClockAdvance(afterBegin);
            var beforeEndGetResponse = TraceClock.Instance.UtcNow;

            // Simulate EndGetResponse running on a thread-pool callback thread.
            await Task.Run(() =>
            {
                HttpWebRequest_EndGetResponseV9_Integration.OnMethodEnd<HttpWebRequest, WebResponse>(
                    request,
                    returnValue: null,
                    exception: null,
                    CallTargetState.GetDefault());
            });

            // A second EndGetResponse call on the same request must not emit a duplicate span.
            HttpWebRequest_EndGetResponseV9_Integration.OnMethodEnd<HttpWebRequest, WebResponse>(
                request,
                returnValue: null,
                exception: null,
                CallTargetState.GetDefault());

            var httpSpans = writer.Spans.Where(s => s.Type == SpanTypes.Http).ToList();
            httpSpans.Should().BeEmpty();
            beforeEndGetResponse.Should().BeAfter(afterBegin);
        }

        var finishedHttpSpans = writer.Spans.Where(s => s.Type == SpanTypes.Http).ToList();
        var span = finishedHttpSpans.Should().ContainSingle().Subject;
        span.GetTag(Tags.InstrumentationName).Should().Be(nameof(IntegrationId.WebRequest));
        span.StartTime.Should().BeOnOrAfter(beforeBegin).And.BeOnOrBefore(afterBegin);

        var extracted = tracer.TracerManager.SpanContextPropagator.Extract(request.Headers.Wrap()).SpanContext
            .Should()
            .BeOfType<SpanContext>()
            .Subject;
        span.TraceId128.Should().Be(extracted.TraceId128);
        span.SpanId.Should().Be(extracted.SpanId);
    }

    [Theory]
    [CombinatorialData]
    public async Task UnbufferedRequestStream_CopiedHeadersToSecondRequest_StillTracesWebRequestAndHttpClient(bool useBeginGetRequestStream)
    {
        var writer = new CapturingAgentWriter();
        await using var tracer = TracerHelper.Create(agentWriter: writer);
        TracerRestorerAttribute.SetTracer(tracer);
        using var parent = tracer.StartActiveInternal("parent");

        var firstRequest = CreateHttpWebRequest(allowWriteStreamBuffering: false);
        var beginState = InvokeGetRequestStreamBegin(firstRequest, useBeginGetRequestStream);
        InvokeGetRequestStreamEnd(firstRequest, useBeginGetRequestStream, exception: null, in beginState);

        firstRequest.Headers[HttpHeaderNames.TracingEnabled].Should().BeNull();

        // Application code copying headers from firstRequest to a fresh HttpWebRequest must not inherit
        // a disabled tracing header.
        var secondWebRequest = CreateHttpWebRequest(allowWriteStreamBuffering: true);
        foreach (string key in firstRequest.Headers.Keys)
        {
            var value = firstRequest.Headers[key];
            if (value is not null)
            {
                secondWebRequest.Headers[key] = value;
            }
        }

        WebRequestCommon.IsTracingEnabled(secondWebRequest).Should().BeTrue();
        var webRequestState = HttpWebRequest_GetResponse_Integration.OnMethodBegin(secondWebRequest);
        using (var scope = webRequestState.Scope.Should().BeOfType<Scope>().Subject)
        {
            scope.Span.GetTag(Tags.InstrumentationName).Should().Be(nameof(IntegrationId.WebRequest));
        }

        // Copying headers to a fresh HttpRequestMessage must also keep HttpClient tracing enabled.
        using var secondHttpMessage = CreateCopiedHttpRequestMessage(firstRequest);
        using var handler = new SocketsHttpHandler();
        var httpClientState = HttpMessageHandlerCommon.OnMethodBegin(
            handler,
            secondHttpMessage,
            CancellationToken.None,
            IntegrationId.HttpMessageHandler,
            IntegrationId.HttpSocketsHandler);
        using (var scope = httpClientState.Scope.Should().BeOfType<Scope>().Subject)
        {
            scope.Span.GetTag(Tags.InstrumentationName).Should().Be(nameof(IntegrationId.HttpMessageHandler));
        }
    }

    [Theory]
    [CombinatorialData]
    public async Task UnbufferedRequestStream_PreSendException_RestoresTracingAndClearsUnbufferedState(
        bool useBeginGetRequestStream,
        bool useBeginGetResponseAfterException)
    {
        var writer = new CapturingAgentWriter();
        await using var tracer = TracerHelper.Create(agentWriter: writer);
        TracerRestorerAttribute.SetTracer(tracer);

        var request = CreateHttpWebRequest(allowWriteStreamBuffering: false);
        request.Method = "GET";

        using (tracer.StartActiveInternal("parent"))
        {
            var beginState = InvokeGetRequestStreamBegin(request, useBeginGetRequestStream);
            var afterFailedBegin = TraceClock.Instance.UtcNow;

            InvokeGetRequestStreamEnd(
                request,
                useBeginGetRequestStream,
                exception: new ProtocolViolationException("Cannot send a content-body with this verb-type."),
                in beginState);

            request.Headers[HttpHeaderNames.TracingEnabled].Should().BeNull();
            WebRequestCommon.IsTracingEnabled(request).Should().BeTrue();

            WaitForClockAdvance(afterFailedBegin);
            var beforeRetry = TraceClock.Instance.UtcNow;

            if (useBeginGetResponseAfterException)
            {
                // Subsequent BeginGetResponse delegates tracing to the underlying HttpClient.
                using var httpRequestMessage = CreateCopiedHttpRequestMessage(request);
                using var handler = new SocketsHttpHandler();
                var httpClientState = HttpMessageHandlerCommon.OnMethodBegin(
                    handler,
                    httpRequestMessage,
                    CancellationToken.None,
                    IntegrationId.HttpMessageHandler,
                    IntegrationId.HttpSocketsHandler);
                using (var scope = httpClientState.Scope.Should().BeOfType<Scope>().Subject)
                {
                    scope.Span.GetTag(Tags.InstrumentationName).Should().Be(nameof(IntegrationId.HttpMessageHandler));
                }

                // EndGetResponseV9 must not emit a duplicate WebRequest span because unbuffered state was cleared.
                HttpWebRequest_EndGetResponseV9_Integration.OnMethodEnd<HttpWebRequest, WebResponse>(
                    request,
                    returnValue: null,
                    exception: null,
                    CallTargetState.GetDefault());
            }
            else
            {
                // Subsequent GetResponse creates a fresh WebRequest span (not using the failed GetRequestStream start time).
                var getResponseState = HttpWebRequest_GetResponse_Integration.OnMethodBegin(request);
                using var scope = getResponseState.Scope.Should().BeOfType<Scope>().Subject;
                scope.Span.GetTag(Tags.InstrumentationName).Should().Be(nameof(IntegrationId.WebRequest));
                scope.Span.StartTime.Should().BeOnOrAfter(beforeRetry);
            }
        }

        var expectedIntegration = useBeginGetResponseAfterException
            ? nameof(IntegrationId.HttpMessageHandler)
            : nameof(IntegrationId.WebRequest);
        var httpSpan = writer.Spans.Where(s => s.Type == SpanTypes.Http).Should().ContainSingle().Subject;
        httpSpan.GetTag(Tags.InstrumentationName).Should().Be(expectedIntegration);
    }

    [Theory]
    [CombinatorialData]
    public async Task UnbufferedRequestStream_PostDispatchException_RetainsUnbufferedStateSoEndGetResponseEmitsSpan(bool useBeginGetRequestStream)
    {
        var writer = new CapturingAgentWriter();
        await using var tracer = TracerHelper.Create(agentWriter: writer);
        TracerRestorerAttribute.SetTracer(tracer);

        var request = CreateHttpWebRequest(allowWriteStreamBuffering: false);
        var beforeBegin = TraceClock.Instance.UtcNow;
        DateTimeOffset afterBegin;

        using (tracer.StartActiveInternal("parent"))
        {
            var beginState = InvokeGetRequestStreamBegin(request, useBeginGetRequestStream);
            afterBegin = TraceClock.Instance.UtcNow;

            try
            {
                // Simulate the matching underlying HttpClient send being dispatched and suppressed
                // before GetRequestStream/BeginGetRequestStream throws.
                using var httpRequestMessage = CreateCopiedHttpRequestMessage(request);
                using var handler = new SocketsHttpHandler();
                var httpClientState = HttpMessageHandlerCommon.OnMethodBegin(
                    handler,
                    httpRequestMessage,
                    CancellationToken.None,
                    IntegrationId.HttpMessageHandler,
                    IntegrationId.HttpSocketsHandler);
                httpClientState.Scope.Should().BeNull();
            }
            finally
            {
                InvokeGetRequestStreamEnd(
                    request,
                    useBeginGetRequestStream,
                    exception: new WebException("Connection reset after dispatch."),
                    in beginState);
            }

            // Suppression on the caller thread must be restored even after an exception
            // (probe with a request matching the former scope's URI, method, and headers).
            using (var postErrorMessage = CreateCopiedHttpRequestMessage(request))
            using (var postErrorHandler = new SocketsHttpHandler())
            {
                var postErrorState = HttpMessageHandlerCommon.OnMethodBegin(
                    postErrorHandler,
                    postErrorMessage,
                    CancellationToken.None,
                    IntegrationId.HttpMessageHandler,
                    IntegrationId.HttpSocketsHandler);
                using var postErrorScope = postErrorState.Scope.Should().BeOfType<Scope>().Subject;
                postErrorScope.Span.GetTag(Tags.InstrumentationName).Should().Be(nameof(IntegrationId.HttpMessageHandler));
            }

            WaitForClockAdvance(afterBegin);

            // Because the underlying HttpClient send was already suppressed, the cached unbuffered state
            // must be retained so a subsequent EndGetResponse still emits the WebRequest span.
            HttpWebRequest_EndGetResponseV9_Integration.OnMethodEnd<HttpWebRequest, WebResponse>(
                request,
                returnValue: null,
                exception: new WebException("Connection reset after dispatch."),
                CallTargetState.GetDefault());
        }

        var webRequestSpan = writer.Spans
            .Where(s => s.GetTag(Tags.InstrumentationName) == nameof(IntegrationId.WebRequest))
            .Should()
            .ContainSingle()
            .Subject;
        webRequestSpan.StartTime.Should().BeOnOrAfter(beforeBegin).And.BeOnOrBefore(afterBegin);
        webRequestSpan.Error.Should().BeTrue();

        var extracted = tracer.TracerManager.SpanContextPropagator.Extract(request.Headers.Wrap()).SpanContext
            .Should()
            .BeOfType<SpanContext>()
            .Subject;
        webRequestSpan.TraceId128.Should().Be(extracted.TraceId128);
        webRequestSpan.SpanId.Should().Be(extracted.SpanId);
    }

    [Theory]
    [CombinatorialData]
    public async Task UnbufferedRequestStream_SameThreadUnrelatedHttpClient_IsNotSuppressedWhileMatchingSendIsSuppressed(bool useBeginGetRequestStream)
    {
        var writer = new CapturingAgentWriter();
        await using var tracer = TracerHelper.Create(agentWriter: writer);
        TracerRestorerAttribute.SetTracer(tracer);

        var outerRequest = CreateHttpWebRequest(allowWriteStreamBuffering: false);
        var innerRequest = CreateHttpWebRequest(allowWriteStreamBuffering: false);

        using (tracer.StartActiveInternal("parent"))
        {
            var outerState = InvokeGetRequestStreamBegin(outerRequest, useBeginGetRequestStream);
            try
            {
                // 1. Same-thread unrelated HttpClient request to a different URI (e.g. from an EventListener)
                //    must NOT be suppressed.
                using (var differentUriMessage = new HttpRequestMessage(HttpMethod.Post, new Uri("http://localhost:8080/api/unrelated")))
                using (var handler = new SocketsHttpHandler())
                {
                    var state = HttpMessageHandlerCommon.OnMethodBegin(
                        handler,
                        differentUriMessage,
                        CancellationToken.None,
                        IntegrationId.HttpMessageHandler,
                        IntegrationId.HttpSocketsHandler);
                    using var scope = state.Scope.Should().BeOfType<Scope>().Subject;
                    scope.Span.GetTag(Tags.InstrumentationName).Should().Be(nameof(IntegrationId.HttpMessageHandler));
                }

                // 2. Same-thread unrelated HttpClient request to the EXACT same URI and method, without
                //    the matching injected propagation header, must NOT be suppressed.
                using (var sameUriUnrelatedMessage = new HttpRequestMessage(HttpMethod.Post, RequestUri))
                using (var handler = new SocketsHttpHandler())
                {
                    var state = HttpMessageHandlerCommon.OnMethodBegin(
                        handler,
                        sameUriUnrelatedMessage,
                        CancellationToken.None,
                        IntegrationId.HttpMessageHandler,
                        IntegrationId.HttpSocketsHandler);
                    using var scope = state.Scope.Should().BeOfType<Scope>().Subject;
                    scope.Span.GetTag(Tags.InstrumentationName).Should().Be(nameof(IntegrationId.HttpMessageHandler));
                }

                // 3. Nested/reentrant unbuffered HttpWebRequest on the same thread suppresses its own
                //    matching send without interfering with the outer request's suppression scope.
                var innerState = InvokeGetRequestStreamBegin(innerRequest, useBeginGetRequestStream);
                try
                {
                    using var innerHttpMessage = CreateCopiedHttpRequestMessage(innerRequest);
                    using var innerHandler = new SocketsHttpHandler();
                    var innerHttpState = HttpMessageHandlerCommon.OnMethodBegin(
                        innerHandler,
                        innerHttpMessage,
                        CancellationToken.None,
                        IntegrationId.HttpMessageHandler,
                        IntegrationId.HttpSocketsHandler);
                    innerHttpState.Scope.Should().BeNull();
                }
                finally
                {
                    InvokeGetRequestStreamEnd(innerRequest, useBeginGetRequestStream, exception: null, in innerState);
                }

                // 4. The outer request's own underlying HttpClient send MUST still be suppressed.
                using (var outerHttpMessage = CreateCopiedHttpRequestMessage(outerRequest))
                using (var outerHandler = new SocketsHttpHandler())
                {
                    var outerHttpState = HttpMessageHandlerCommon.OnMethodBegin(
                        outerHandler,
                        outerHttpMessage,
                        CancellationToken.None,
                        IntegrationId.HttpMessageHandler,
                        IntegrationId.HttpSocketsHandler);
                    outerHttpState.Scope.Should().BeNull();
                }
            }
            finally
            {
                InvokeGetRequestStreamEnd(outerRequest, useBeginGetRequestStream, exception: null, in outerState);
            }
        }

        // Only the two unrelated same-thread HttpClient requests should have emitted HttpMessageHandler spans.
        writer.Spans.Where(s => s.GetTag(Tags.InstrumentationName) == nameof(IntegrationId.HttpMessageHandler))
            .Should()
            .HaveCount(2);
    }

    [Theory]
    [CombinatorialData]
    public async Task UnbufferedRequestStream_RejectedSecondStreamCall_PreservesFirstDispatchState(
        bool firstUseBeginGetRequestStream,
        bool secondUseBeginGetRequestStream,
        bool flipAllowWriteStreamBufferingBeforeSecondCall)
    {
        var writer = new CapturingAgentWriter();
        await using var tracer = TracerHelper.Create(agentWriter: writer);
        TracerRestorerAttribute.SetTracer(tracer);

        var request = CreateHttpWebRequest(allowWriteStreamBuffering: false);
        var beforeFirst = TraceClock.Instance.UtcNow;
        DateTimeOffset afterFirst;
        SpanContext firstContext;

        using (tracer.StartActiveInternal("parent"))
        {
            var firstState = InvokeGetRequestStreamBegin(request, firstUseBeginGetRequestStream);
            afterFirst = TraceClock.Instance.UtcNow;
            try
            {
                firstContext = tracer.TracerManager.SpanContextPropagator.Extract(request.Headers.Wrap()).SpanContext
                    .Should()
                    .BeOfType<SpanContext>()
                    .Subject;

                using var httpRequestMessage = CreateCopiedHttpRequestMessage(request);
                using var handler = new SocketsHttpHandler();
                var httpClientState = HttpMessageHandlerCommon.OnMethodBegin(
                    handler,
                    httpRequestMessage,
                    CancellationToken.None,
                    IntegrationId.HttpMessageHandler,
                    IntegrationId.HttpSocketsHandler);
                httpClientState.Scope.Should().BeNull();
            }
            finally
            {
                InvokeGetRequestStreamEnd(request, firstUseBeginGetRequestStream, exception: null, in firstState);
            }

            WaitForClockAdvance(afterFirst);

            if (flipAllowWriteStreamBufferingBeforeSecondCall)
            {
                request.AllowWriteStreamBuffering = true;
            }

            // A second stream call on the same HttpWebRequest is rejected by the runtime before dispatching
            // and must not overwrite the first call's injected headers or clear its cached unbuffered state.
            var secondState = InvokeGetRequestStreamBegin(request, secondUseBeginGetRequestStream);
            InvokeGetRequestStreamEnd(
                request,
                secondUseBeginGetRequestStream,
                exception: new InvalidOperationException("Cannot re-call BeginGetRequestStream/GetRequestStream."),
                in secondState);

            var headersAfterSecond = tracer.TracerManager.SpanContextPropagator.Extract(request.Headers.Wrap()).SpanContext
                .Should()
                .BeOfType<SpanContext>()
                .Subject;
            headersAfterSecond.TraceId128.Should().Be(firstContext.TraceId128);
            headersAfterSecond.SpanId.Should().Be(firstContext.SpanId);

            // The original request's EndGetResponse must still emit the WebRequest span with the first start time.
            HttpWebRequest_EndGetResponseV9_Integration.OnMethodEnd<HttpWebRequest, WebResponse>(
                request,
                returnValue: null,
                exception: null,
                CallTargetState.GetDefault());
        }

        var webRequestSpan = writer.Spans
            .Where(s => s.GetTag(Tags.InstrumentationName) == nameof(IntegrationId.WebRequest))
            .Should()
            .ContainSingle()
            .Subject;
        webRequestSpan.TraceId128.Should().Be(firstContext.TraceId128);
        webRequestSpan.SpanId.Should().Be(firstContext.SpanId);
        webRequestSpan.StartTime.Should().BeOnOrAfter(beforeFirst).And.BeOnOrBefore(afterFirst);
    }

    [Theory]
    [InlineData(ContextPropagationHeaderStyle.Datadog, HttpHeaderNames.ParentId)]
    [InlineData(ContextPropagationHeaderStyle.W3CTraceContext, W3CTraceContextPropagator.TraceParentHeaderName)]
    [InlineData(ContextPropagationHeaderStyle.B3MultipleHeaders, B3MultipleHeaderContextPropagator.SpanId)]
    [InlineData(ContextPropagationHeaderStyle.B3SingleHeader, B3SingleHeaderContextPropagator.B3)]
    public async Task UnbufferedRequestStream_TracePropagationStyles_ScopeSuppressionToMatchingRequest(
        string propagationStyle,
        string expectedHeaderName)
    {
        var settings = new TracerSettings(new NameValueConfigurationSource(new NameValueCollection
        {
            { ConfigurationKeys.PropagationStyleInject, propagationStyle },
        }));

        var writer = new CapturingAgentWriter();
        await using var tracer = TracerHelper.Create(settings, agentWriter: writer);
        TracerRestorerAttribute.SetTracer(tracer);

        var request = CreateHttpWebRequest(allowWriteStreamBuffering: false);

        using (tracer.StartActiveInternal("parent"))
        {
            var beginState = InvokeGetRequestStreamBegin(request, useBeginGetRequestStream: true);
            try
            {
                request.Headers[expectedHeaderName].Should().NotBeNullOrEmpty();

                // Same-URI unrelated HttpClient POST without matching propagation header must NOT be suppressed.
                using (var unrelatedMessage = new HttpRequestMessage(HttpMethod.Post, RequestUri))
                using (var handler = new SocketsHttpHandler())
                {
                    var unrelatedState = HttpMessageHandlerCommon.OnMethodBegin(
                        handler,
                        unrelatedMessage,
                        CancellationToken.None,
                        IntegrationId.HttpMessageHandler,
                        IntegrationId.HttpSocketsHandler);
                    using (unrelatedState.Scope.Should().BeOfType<Scope>().Subject)
                    {
                    }
                }

                // Matching copied HttpRequestMessage MUST be suppressed.
                using (var matchingMessage = CreateCopiedHttpRequestMessage(request))
                using (var handler = new SocketsHttpHandler())
                {
                    var matchingState = HttpMessageHandlerCommon.OnMethodBegin(
                        handler,
                        matchingMessage,
                        CancellationToken.None,
                        IntegrationId.HttpMessageHandler,
                        IntegrationId.HttpSocketsHandler);
                    matchingState.Scope.Should().BeNull();
                }
            }
            finally
            {
                InvokeGetRequestStreamEnd(request, useBeginGetRequestStream: true, exception: null, in beginState);
            }
        }

        writer.Spans.Where(s => s.GetTag(Tags.InstrumentationName) == nameof(IntegrationId.HttpMessageHandler))
            .Should()
            .ContainSingle();
    }

    [Theory]
    [InlineData(ContextPropagationHeaderStyle.W3CBaggage)]
    [InlineData("none")]
    public async Task UnbufferedRequestStream_NoTraceHeaderPropagation_NeverFallsBackToUriAndMethodAlone(string propagationStyle)
    {
        var settings = new TracerSettings(new NameValueConfigurationSource(new NameValueCollection
        {
            { ConfigurationKeys.PropagationStyleInject, propagationStyle },
        }));

        var writer = new CapturingAgentWriter();
        await using var tracer = TracerHelper.Create(settings, agentWriter: writer);
        TracerRestorerAttribute.SetTracer(tracer);

        var request = CreateHttpWebRequest(allowWriteStreamBuffering: false);

        using (tracer.StartActiveInternal("parent"))
        {
            var beginState = InvokeGetRequestStreamBegin(request, useBeginGetRequestStream: true);
            try
            {
                request.Headers[HttpHeaderNames.ParentId].Should().BeNull();
                request.Headers[W3CTraceContextPropagator.TraceParentHeaderName].Should().BeNull();

                // Same-URI, same-method unrelated HttpClient POST must NOT be suppressed even when no trace
                // propagation header was injected.
                using (var unrelatedMessage = new HttpRequestMessage(HttpMethod.Post, RequestUri))
                using (var handler = new SocketsHttpHandler())
                {
                    var unrelatedState = HttpMessageHandlerCommon.OnMethodBegin(
                        handler,
                        unrelatedMessage,
                        CancellationToken.None,
                        IntegrationId.HttpMessageHandler,
                        IntegrationId.HttpSocketsHandler);
                    using var scope = unrelatedState.Scope.Should().BeOfType<Scope>().Subject;
                    scope.Span.GetTag(Tags.InstrumentationName).Should().Be(nameof(IntegrationId.HttpMessageHandler));
                }
            }
            finally
            {
                InvokeGetRequestStreamEnd(request, useBeginGetRequestStream: true, exception: null, in beginState);
            }
        }

        writer.Spans.Where(s => s.GetTag(Tags.InstrumentationName) == nameof(IntegrationId.HttpMessageHandler))
            .Should()
            .ContainSingle();
    }

#if NET9_0_OR_GREATER
    [Theory]
    [InlineData(ContextPropagationHeaderStyle.W3CBaggage)]
    [InlineData("none")]
    public async Task UnbufferedRequestStream_NoTraceHeaderPropagation_MatchesSendRequestMessageByIdentity(string propagationStyle)
    {
        var settings = new TracerSettings(new NameValueConfigurationSource(new NameValueCollection
        {
            { ConfigurationKeys.PropagationStyleInject, propagationStyle },
        }));

        var writer = new CapturingAgentWriter();
        await using var tracer = TracerHelper.Create(settings, agentWriter: writer);
        TracerRestorerAttribute.SetTracer(tracer);

        var request = CreateHttpWebRequest(allowWriteStreamBuffering: false);

        using (tracer.StartActiveInternal("parent"))
        {
            var sendRequestMessageField = typeof(HttpWebRequest)
                .GetField("_sendRequestMessage", BindingFlags.Instance | BindingFlags.NonPublic)
                .Should()
                .BeAssignableTo<FieldInfo>()
                .Subject;

            using var actualSendMessage = CreateCopiedHttpRequestMessage(request);
            using var clonedMessage = CreateCopiedHttpRequestMessage(request);

            var beginState = InvokeGetRequestStreamBegin(request, useBeginGetRequestStream: true);
            try
            {
                // When HttpWebRequest has assigned _sendRequestMessage on .NET 9+, that exact HttpRequestMessage
                // is suppressed by identity while a second HttpRequestMessage with identical URI/method/headers is not.
                sendRequestMessageField.SetValue(request, actualSendMessage);

                using var handler = new SocketsHttpHandler();
                var actualState = HttpMessageHandlerCommon.OnMethodBegin(
                    handler,
                    actualSendMessage,
                    CancellationToken.None,
                    IntegrationId.HttpMessageHandler,
                    IntegrationId.HttpSocketsHandler);
                actualState.Scope.Should().BeNull();

                var clonedState = HttpMessageHandlerCommon.OnMethodBegin(
                    handler,
                    clonedMessage,
                    CancellationToken.None,
                    IntegrationId.HttpMessageHandler,
                    IntegrationId.HttpSocketsHandler);
                using var clonedScope = clonedState.Scope.Should().BeOfType<Scope>().Subject;
                clonedScope.Span.GetTag(Tags.InstrumentationName).Should().Be(nameof(IntegrationId.HttpMessageHandler));
            }
            finally
            {
                InvokeGetRequestStreamEnd(request, useBeginGetRequestStream: true, exception: null, in beginState);
            }

            // After OnMethodEnd pops the scope, the exact same HttpRequestMessage must no longer be suppressed.
            using (var postPopHandler = new SocketsHttpHandler())
            {
                var postPopState = HttpMessageHandlerCommon.OnMethodBegin(
                    postPopHandler,
                    actualSendMessage,
                    CancellationToken.None,
                    IntegrationId.HttpMessageHandler,
                    IntegrationId.HttpSocketsHandler);
                using var postPopScope = postPopState.Scope.Should().BeOfType<Scope>().Subject;
                postPopScope.Span.GetTag(Tags.InstrumentationName).Should().Be(nameof(IntegrationId.HttpMessageHandler));
            }
        }

        writer.Spans.Where(s => s.GetTag(Tags.InstrumentationName) == nameof(IntegrationId.HttpMessageHandler))
            .Should()
            .HaveCount(2);
    }
#endif

    [Theory]
    [CombinatorialData]
    public async Task BufferedRequestStream_DoesNotSuppressHttpClientAndEndGetResponseDoesNotEmitDuplicateSpan(bool useBeginGetRequestStream)
    {
        var writer = new CapturingAgentWriter();
        await using var tracer = TracerHelper.Create(agentWriter: writer);
        TracerRestorerAttribute.SetTracer(tracer);

        var request = CreateHttpWebRequest(allowWriteStreamBuffering: true);

        using (tracer.StartActiveInternal("parent"))
        {
            var beginState = InvokeGetRequestStreamBegin(request, useBeginGetRequestStream);
            try
            {
                request.Headers[HttpHeaderNames.TracingEnabled].Should().BeNull();
                HeadersInjectedCache.TryGetInjectedHeaders(request.Headers).Should().BeTrue();

                using var httpRequestMessage = CreateCopiedHttpRequestMessage(request);
                using var handler = new SocketsHttpHandler();
                var httpClientState = HttpMessageHandlerCommon.OnMethodBegin(
                    handler,
                    httpRequestMessage,
                    CancellationToken.None,
                    IntegrationId.HttpMessageHandler,
                    IntegrationId.HttpSocketsHandler);
                using (httpClientState.Scope.Should().BeOfType<Scope>().Subject)
                {
                }
            }
            finally
            {
                InvokeGetRequestStreamEnd(request, useBeginGetRequestStream, exception: null, in beginState);
            }

            HttpWebRequest_EndGetResponseV9_Integration.OnMethodEnd<HttpWebRequest, WebResponse>(
                request,
                returnValue: null,
                exception: null,
                CallTargetState.GetDefault());
        }

        writer.Spans.Where(s => s.GetTag(Tags.InstrumentationName) == nameof(IntegrationId.WebRequest))
            .Should()
            .BeEmpty();
    }

    [Fact]
    public async Task EndGetResponse_WithoutPriorUnbufferedGetRequestStream_DoesNotEmitDuplicateSpan()
    {
        var writer = new CapturingAgentWriter();
        await using var tracer = TracerHelper.Create(agentWriter: writer);
        TracerRestorerAttribute.SetTracer(tracer);

        var request = CreateHttpWebRequest(allowWriteStreamBuffering: false);

        using (tracer.StartActiveInternal("parent"))
        {
            HttpWebRequest_EndGetResponseV9_Integration.OnMethodEnd<HttpWebRequest, WebResponse>(
                request,
                returnValue: null,
                exception: null,
                CallTargetState.GetDefault());
        }

        writer.Spans.Where(s => s.Type == SpanTypes.Http).Should().BeEmpty();
    }

    [Theory]
    [CombinatorialData]
    public async Task UserSuppliedTracingDisabledHeader_SuppressesAllSpansAndHeaderInjection(
        bool useBeginGetRequestStream,
        bool allowWriteStreamBuffering)
    {
        var writer = new CapturingAgentWriter();
        await using var tracer = TracerHelper.Create(agentWriter: writer);
        TracerRestorerAttribute.SetTracer(tracer);

        var request = CreateHttpWebRequest(allowWriteStreamBuffering);
        request.Headers.Add(HttpHeaderNames.TracingEnabled, "false");

        using (tracer.StartActiveInternal("parent"))
        {
            var beginState = InvokeGetRequestStreamBegin(request, useBeginGetRequestStream);
            InvokeGetRequestStreamEnd(request, useBeginGetRequestStream, exception: null, in beginState);

            request.Headers[HttpHeaderNames.TraceId].Should().BeNull();
            request.Headers[HttpHeaderNames.ParentId].Should().BeNull();
            request.Headers[HttpHeaderNames.TracingEnabled].Should().Be("false");
            HeadersInjectedCache.TryGetInjectedHeaders(request.Headers).Should().BeFalse();
            WebRequestCommon.IsTracingEnabled(request).Should().BeFalse();

            var getResponseState = HttpWebRequest_GetResponse_Integration.OnMethodBegin(request);
            getResponseState.Scope.Should().BeNull();

            HttpWebRequest_EndGetResponseV9_Integration.OnMethodEnd<HttpWebRequest, WebResponse>(
                request,
                returnValue: null,
                exception: null,
                CallTargetState.GetDefault());

            using var httpRequestMessage = CreateCopiedHttpRequestMessage(request);
            using var handler = new SocketsHttpHandler();
            var httpClientState = HttpMessageHandlerCommon.OnMethodBegin(
                handler,
                httpRequestMessage,
                CancellationToken.None,
                IntegrationId.HttpMessageHandler,
                IntegrationId.HttpSocketsHandler);
            httpClientState.Scope.Should().BeNull();
        }

        writer.Spans.Where(s => s.Type == SpanTypes.Http).Should().BeEmpty();
    }

    [Fact]
    public async Task WebRequestIntegrationDisabled_DoesNotSuppressUnderlyingHttpClient()
    {
        var settings = new TracerSettings(new NameValueConfigurationSource(new NameValueCollection
        {
            { ConfigurationKeys.DisabledIntegrations, nameof(IntegrationId.WebRequest) },
        }));

        await using var tracer = TracerHelper.CreateWithFakeAgent(settings);
        TracerRestorerAttribute.SetTracer(tracer);
        using var parent = tracer.StartActiveInternal("parent");

        var request = CreateHttpWebRequest(allowWriteStreamBuffering: false);

        var beginState = HttpWebRequest_BeginGetRequestStreamV9_Integration.OnMethodBegin(request, callback: _ => { }, state: request);
        try
        {
            request.Headers[HttpHeaderNames.TracingEnabled].Should().BeNull();
            request.Headers[HttpHeaderNames.TraceId].Should().BeNull();
            HeadersInjectedCache.TryGetInjectedHeaders(request.Headers).Should().BeFalse();

            using var httpRequestMessage = CreateCopiedHttpRequestMessage(request);
            using var handler = new SocketsHttpHandler();
            var httpClientState = HttpMessageHandlerCommon.OnMethodBegin(
                handler,
                httpRequestMessage,
                CancellationToken.None,
                IntegrationId.HttpMessageHandler,
                IntegrationId.HttpSocketsHandler);
            using var scope = httpClientState.Scope.Should().BeOfType<Scope>().Subject;
            scope.Span.GetTag(Tags.InstrumentationName).Should().Be(nameof(IntegrationId.HttpMessageHandler));
        }
        finally
        {
            HttpWebRequest_BeginGetRequestStreamV9_Integration.OnMethodEnd(request, returnValue: null, exception: null, in beginState);
        }
    }

    private static CallTargetState InvokeGetRequestStreamBegin(HttpWebRequest request, bool useBeginGetRequestStream)
        => useBeginGetRequestStream
            ? HttpWebRequest_BeginGetRequestStreamV9_Integration.OnMethodBegin(request, callback: _ => { }, state: request)
            : HttpWebRequest_GetRequestStreamV9_Integration.OnMethodBegin(request);

    private static void InvokeGetRequestStreamEnd(HttpWebRequest request, bool useBeginGetRequestStream, Exception? exception, in CallTargetState state)
    {
        if (useBeginGetRequestStream)
        {
            HttpWebRequest_BeginGetRequestStreamV9_Integration.OnMethodEnd(request, returnValue: null, exception, in state);
        }
        else
        {
            HttpWebRequest_GetRequestStreamV9_Integration.OnMethodEnd(request, returnValue: (Stream?)null, exception, in state);
        }
    }

    private static T RunOnSeparateThread<T>(Func<T> action)
        where T : struct
    {
        T result = default;
        ExceptionDispatchInfo? exceptionInfo = null;

        var thread = new Thread(() =>
        {
            try
            {
                result = action();
            }
            catch (Exception ex)
            {
                exceptionInfo = ExceptionDispatchInfo.Capture(ex);
            }
        })
        {
            IsBackground = true,
        };

        thread.Start();
        thread.Join();
        exceptionInfo?.Throw();
        return result;
    }

    private static void WaitForClockAdvance(DateTimeOffset previous)
    {
        var spin = default(SpinWait);
        while (TraceClock.Instance.UtcNow <= previous)
        {
            spin.SpinOnce();
        }
    }

    private static HttpWebRequest CreateHttpWebRequest(bool allowWriteStreamBuffering)
    {
        var request = (HttpWebRequest)System.Net.WebRequest.Create(RequestUri);
        request.Method = "POST";
        request.ContentLength = 1;
        request.AllowWriteStreamBuffering = allowWriteStreamBuffering;
        return request;
    }

    private static HttpRequestMessage CreateCopiedHttpRequestMessage(HttpWebRequest request)
    {
        var message = new HttpRequestMessage(new HttpMethod(request.Method), request.RequestUri);
        foreach (string key in request.Headers.Keys)
        {
            var value = request.Headers[key];
            if (value is not null)
            {
                message.Headers.TryAddWithoutValidation(key, value);
            }
        }

        return message;
    }

    private sealed class CapturingAgentWriter : IAgentWriter
    {
        private readonly ConcurrentQueue<Span> _spans = new();

        public IReadOnlyCollection<Span> Spans => _spans;

        public void WriteTrace(in SpanCollection trace)
        {
            for (var i = 0; i < trace.Count; i++)
            {
                _spans.Enqueue(trace[i]);
            }
        }

        public Task<bool> Ping() => Task.FromResult(true);

        public Task FlushTracesAsync() => Task.CompletedTask;

        public Task FlushAndCloseAsync() => Task.CompletedTask;
    }
}
#endif
