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
using System.Linq;
using System.Net;
using System.Net.Http;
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
    [InlineData(true, false)]
    [InlineData(true, true)]
    [InlineData(false, false)]
    [InlineData(false, true)]
    public async Task UnbufferedRequestStream_GetResponseOnCallbackThread_CreatesWebRequestSpanAndSuppressesHttpClient(
        bool useBeginGetRequestStream,
        bool useGetResponseAsync)
    {
        var writer = new CapturingAgentWriter();
        await using var tracer = TracerHelper.Create(agentWriter: writer);
        TracerRestorerAttribute.SetTracer(tracer);
        using var parent = tracer.StartActiveInternal("parent");

        var request = CreateHttpWebRequest(allowWriteStreamBuffering: false);

        if (useBeginGetRequestStream)
        {
            HttpWebRequest_BeginGetRequestStreamV9_Integration.OnMethodBegin(request, callback: null!, state: null!);
        }
        else
        {
            HttpWebRequest_GetRequestStreamV9_Integration.OnMethodBegin(request);
        }

        // Propagation headers and HttpClient suppression header must be present on request.Headers
        // before BeginGetRequestStream/GetRequestStream copies them into HttpRequestMessage.
        request.Headers[HttpHeaderNames.TraceId].Should().NotBeNullOrEmpty();
        request.Headers[HttpHeaderNames.ParentId].Should().NotBeNullOrEmpty();
        request.Headers[HttpHeaderNames.TracingEnabled].Should().Be("false");
        HeadersInjectedCache.IsUnbufferedRequest(request.Headers).Should().BeTrue();

        // Simulate the underlying HttpClient receiving a copy of request.Headers.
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

        var injectedContext = tracer.TracerManager.SpanContextPropagator.Extract(request.Headers.Wrap()).SpanContext;
        injectedContext.Should().NotBeNull();

        // Simulate BeginGetRequestStream's async callback immediately invoking GetResponse/GetResponseAsync
        // on a thread-pool thread (no OnMethodEnd cleanup required).
        var (getResponseTraceId, getResponseSpanId) = await Task.Run(() =>
        {
            var getResponseState = useGetResponseAsync
                ? WebRequest_GetResponseAsync_Integration.OnMethodBegin(request)
                : HttpWebRequest_GetResponse_Integration.OnMethodBegin(request);
            getResponseState.Scope.Should().NotBeNull();

            var span = getResponseState.Scope!.Span;
            var result = (span.TraceId128, span.SpanId);
            getResponseState.Scope.Dispose();
            return result;
        });

        getResponseTraceId.Should().Be(injectedContext!.TraceId128);
        getResponseSpanId.Should().Be(injectedContext.SpanId);
    }

    [Theory]
    [InlineData(true, false)]
    [InlineData(false, false)]
    [InlineData(true, true)]
    public async Task UnbufferedRequestStream_EndGetResponse_CreatesWebRequestSpanWithRecordedStartTime(
        bool useBeginGetRequestStream,
        bool flipAllowWriteStreamBufferingBeforeEndGetResponse)
    {
        var writer = new CapturingAgentWriter();
        await using var tracer = TracerHelper.Create(agentWriter: writer);
        TracerRestorerAttribute.SetTracer(tracer);

        var request = CreateHttpWebRequest(allowWriteStreamBuffering: false);
        var beforeStart = TraceClock.Instance.UtcNow;

        using (tracer.StartActiveInternal("parent"))
        {
            if (useBeginGetRequestStream)
            {
                HttpWebRequest_BeginGetRequestStreamV9_Integration.OnMethodBegin(request, callback: null!, state: null!);
            }
            else
            {
                HttpWebRequest_GetRequestStreamV9_Integration.OnMethodBegin(request);
            }

            HeadersInjectedCache.TryGetUnbufferedRequestStartTime(request.Headers, out var recordedStartTime)
                .Should()
                .BeTrue();
            recordedStartTime.Should().BeOnOrAfter(beforeStart);

            if (flipAllowWriteStreamBufferingBeforeEndGetResponse)
            {
                request.AllowWriteStreamBuffering = true;
            }

            var injectedContext = tracer.TracerManager.SpanContextPropagator.Extract(request.Headers.Wrap()).SpanContext;
            injectedContext.Should().NotBeNull();

            // Simulate EndGetResponse running on a thread-pool callback thread.
            await Task.Run(() =>
            {
                HttpWebRequest_EndGetResponseV9_Integration.OnMethodEnd<HttpWebRequest, WebResponse>(
                    request,
                    returnValue: null,
                    exception: null,
                    CallTargetState.GetDefault());
            });
        }

        var httpSpans = writer.Spans.Where(s => s.Type == SpanTypes.Http).ToList();
        var span = httpSpans.Should().ContainSingle().Subject;
        span.GetTag(Tags.InstrumentationName).Should().Be(nameof(IntegrationId.WebRequest));
        HeadersInjectedCache.TryGetUnbufferedRequestStartTime(request.Headers, out var expectedStartTime).Should().BeTrue();
        span.StartTime.Should().Be(expectedStartTime);

        var extracted = tracer.TracerManager.SpanContextPropagator.Extract(request.Headers.Wrap()).SpanContext!;
        span.TraceId128.Should().Be(extracted.TraceId128);
        span.SpanId.Should().Be(extracted.SpanId);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task BufferedRequestStream_DoesNotSuppressHttpClientAndEndGetResponseDoesNotEmitDuplicateSpan(bool useBeginGetRequestStream)
    {
        var writer = new CapturingAgentWriter();
        await using var tracer = TracerHelper.Create(agentWriter: writer);
        TracerRestorerAttribute.SetTracer(tracer);

        var request = CreateHttpWebRequest(allowWriteStreamBuffering: true);

        using (tracer.StartActiveInternal("parent"))
        {
            if (useBeginGetRequestStream)
            {
                HttpWebRequest_BeginGetRequestStreamV9_Integration.OnMethodBegin(request, callback: null!, state: null!);
            }
            else
            {
                HttpWebRequest_GetRequestStreamV9_Integration.OnMethodBegin(request);
            }

            request.Headers[HttpHeaderNames.TracingEnabled].Should().BeNull();
            HeadersInjectedCache.TryGetInjectedHeaders(request.Headers).Should().BeTrue();
            HeadersInjectedCache.IsUnbufferedRequest(request.Headers).Should().BeFalse();

            HttpWebRequest_EndGetResponseV9_Integration.OnMethodEnd<HttpWebRequest, WebResponse>(
                request,
                returnValue: null,
                exception: null,
                CallTargetState.GetDefault());
        }

        writer.Spans.Where(s => s.Type == SpanTypes.Http).Should().BeEmpty();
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
    [InlineData(true, false)]
    [InlineData(false, false)]
    [InlineData(true, true)]
    [InlineData(false, true)]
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
            if (useBeginGetRequestStream)
            {
                HttpWebRequest_BeginGetRequestStreamV9_Integration.OnMethodBegin(request, callback: null!, state: null!);
            }
            else
            {
                HttpWebRequest_GetRequestStreamV9_Integration.OnMethodBegin(request);
            }

            request.Headers[HttpHeaderNames.TraceId].Should().BeNull();
            request.Headers[HttpHeaderNames.ParentId].Should().BeNull();
            HeadersInjectedCache.TryGetInjectedHeaders(request.Headers).Should().BeFalse();
            HeadersInjectedCache.IsUnbufferedRequest(request.Headers).Should().BeFalse();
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

        HttpWebRequest_BeginGetRequestStreamV9_Integration.OnMethodBegin(request, callback: null!, state: null!);

        request.Headers[HttpHeaderNames.TracingEnabled].Should().BeNull();
        request.Headers[HttpHeaderNames.TraceId].Should().BeNull();
        HeadersInjectedCache.TryGetInjectedHeaders(request.Headers).Should().BeFalse();
        HeadersInjectedCache.IsUnbufferedRequest(request.Headers).Should().BeFalse();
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
        var message = new HttpRequestMessage(HttpMethod.Post, request.RequestUri);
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
