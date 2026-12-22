// <copyright file="HttpMessageHandlerCommon.cs" company="Datadog">
// Unless explicitly stated otherwise all files in this repository are licensed under the Apache 2 License.
// This product includes software developed at Datadog (https://www.datadoghq.com/). Copyright 2017 Datadog, Inc.
// </copyright>

using System;
using System.Linq;
#if NET6_0_OR_GREATER
using System.Net;
#endif
#if NETCOREAPP
using System.Net.Http;
#endif
using System.Threading;
using Datadog.Trace.AppSec.Rasp;
using Datadog.Trace.ClrProfiler.CallTarget;
using Datadog.Trace.Configuration;
using Datadog.Trace.DataStreamsMonitoring;
using Datadog.Trace.DataStreamsMonitoring.TransactionTracking;
#if NET6_0_OR_GREATER
using Datadog.Trace.DuckTyping;
#endif
using Datadog.Trace.OpenTelemetry;
using Datadog.Trace.Propagators;
using Datadog.Trace.Vendors.dnlib.DotNet;

namespace Datadog.Trace.ClrProfiler.AutoInstrumentation.Http.HttpClient
{
    internal static class HttpMessageHandlerCommon
    {
#if NET6_0_OR_GREATER
        private const string RequestStreamContentTypeName = "System.Net.RequestStreamContent";

        [ThreadStatic]
        private static SuppressionScope _currentSuppressionScope;

        internal static SuppressionScope PushSuppressionScope(
            HttpWebRequest request,
            string propagationHeaderName,
            string propagationHeaderValue,
            object ownerState)
        {
            var scope = new SuppressionScope(
                request,
                request.RequestUri,
                request.Method,
                propagationHeaderName,
                propagationHeaderValue,
                ownerState,
                previous: _currentSuppressionScope);
            _currentSuppressionScope = scope;
            return scope;
        }

        internal static void PopSuppressionScope(SuppressionScope scope)
        {
            if (scope is null)
            {
                return;
            }

            if (ReferenceEquals(_currentSuppressionScope, scope))
            {
                _currentSuppressionScope = scope.Previous;
                scope.Previous = null;
                return;
            }

            var current = _currentSuppressionScope;
            while (current is not null)
            {
                if (ReferenceEquals(current.Previous, scope))
                {
                    current.Previous = scope.Previous;
                    scope.Previous = null;
                    return;
                }

                current = current.Previous;
            }
        }
#endif

#if NETCOREAPP
        public static CallTargetState OnMethodBegin<TTarget, TRequest>(TTarget instance, TRequest request, CancellationToken cancellationToken, IntegrationId integrationId, IntegrationId? implementationIntegrationId)
#else
        public static CallTargetState OnMethodBegin<TTarget, TRequest>(TTarget instance, TRequest requestMessage, CancellationToken cancellationToken, IntegrationId integrationId, IntegrationId? implementationIntegrationId)
            where TRequest : IHttpRequestMessage
#endif
        {
#if NETCOREAPP
            if (request is not HttpRequestMessage requestMessage)
#else
            if (requestMessage.Instance is null)
#endif
            {
                return CallTargetState.GetDefault();
            }

            var tracer = Tracer.Instance;
            var headers = requestMessage.Headers;

#if NETCOREAPP
            if (IsTracingEnabled(tracer, requestMessage, implementationIntegrationId))
#else
            if (IsTracingEnabled(tracer, headers, implementationIntegrationId))
#endif
            {
                var scope = ScopeFactory.CreateOutboundHttpScope(
                    tracer,
                    requestMessage.Method.Method,
                    requestMessage.RequestUri,
                    integrationId,
                    out var tags);

                var dataStreamsManager = tracer.TracerManager.DataStreamsManager;
                if (dataStreamsManager.IsTransactionTrackingEnabled)
                {
                    var extractors = dataStreamsManager.GetExtractorsByType(DataStreamsTransactionExtractor.ExtractorType.HttpOutHeaders);
                    if (extractors != null)
                    {
                        foreach (var extractor in extractors)
                        {
                            if (headers.TryGetValues(extractor.Value, out var headerValues))
                            {
                                foreach (var headerValue in headerValues)
                                {
                                    scope?.Span.TrackTransaction(dataStreamsManager, headerValue, extractor.Name);
                                }
                            }
                        }
                    }
                }

                if (scope is not null)
                {
                    tags.HttpClientHandlerType = instance.GetType().FullName;

                    // add propagation headers to the HTTP request
                    var context = new PropagationContext(scope.Span.Context, Baggage.Current);
                    tracer.TracerManager.SpanContextPropagator.Inject(context, new HttpHeadersCollection(headers));

                    tracer.TracerManager.Telemetry.IntegrationGeneratedSpan(implementationIntegrationId ?? integrationId);

                    bool executeOnDownstreamResponse = false;
#if NETCOREAPP
                    if (requestMessage != null)
                    {
                        var rootSpan = tracer.InternalActiveScope?.Root?.Span;
                        try
                        {
                            executeOnDownstreamResponse = RaspModule.OnDownstreamRequest(requestMessage, scope.Span.SpanId, rootSpan);
                        }
                        catch (AppSec.BlockException ex)
                        {
                            RaspModule.CloseDownstreamSubcontext(scope.Span.Context.TraceContext, scope.Span.SpanId);
                            scope.DisposeWithException(ex);
                            throw;
                        }
                    }
#endif

                    return new CallTargetState(scope, executeOnDownstreamResponse);
                }
            }

            return CallTargetState.GetDefault();
        }

#if NETCOREAPP
        public static TResponse OnMethodEnd<TTarget, TResponse>(TTarget instance, TResponse responseMessage, Exception exception, in CallTargetState state)
#else
        public static TResponse OnMethodEnd<TTarget, TResponse>(TTarget instance, TResponse responseMessage, Exception exception, in CallTargetState state)
            where TResponse : IHttpResponseMessage
#endif
        {
            Scope scope = state.Scope;

            if (scope is null)
            {
                return responseMessage;
            }

            try
            {
#if NETCOREAPP
                if (responseMessage is HttpResponseMessage response)
                {
                    var statusCode = (int)response.StatusCode;
                    var protocolVersion = response.Version;
                    if (state.State is true)
                    {
                        RaspModule.OnDownstreamResponse(response, scope.Span.SpanId);
                    }
#else
                if (responseMessage.Instance is not null)
                {
                    var statusCode = responseMessage.StatusCode;
                    var protocolVersion = responseMessage.Version;
#endif
                    scope.Span.SetHttpStatusCode(statusCode, false, Tracer.Instance.CurrentTraceSettings.Settings);
                    HttpSemanticConventions.SetHttpClientResponseValues(scope.Span, protocolVersion);
                }

                if (exception != null)
                {
                    scope.Span.SetException(exception);
                }
            }
            finally
            {
#if NETCOREAPP
                // whether a response came back or not, the subcontext opened for this call ends with it
                if (state.State is true)
                {
                    RaspModule.CloseDownstreamSubcontext(scope.Span.Context.TraceContext, scope.Span.SpanId);
                }
#endif

                scope.Dispose();
            }

            return responseMessage;
        }

#if NETCOREAPP
        private static bool IsTracingEnabled(Tracer tracer, HttpRequestMessage requestMessage, IntegrationId? implementationIntegrationId)
#else
        private static bool IsTracingEnabled(Tracer tracer, IRequestHeaders headers, IntegrationId? implementationIntegrationId)
#endif
        {
#if NET6_0_OR_GREATER
            if (_currentSuppressionScope is not null && TrySuppressCurrentRequest(requestMessage))
            {
                return false;
            }
#endif

            if (implementationIntegrationId != null && !tracer.CurrentTraceSettings.Settings.IsIntegrationEnabled(implementationIntegrationId.Value))
            {
                return false;
            }

#if NETCOREAPP
            var headers = requestMessage.Headers;
#endif

            if (headers.TryGetValues(HttpHeaderNames.TracingEnabled, out var headerValues))
            {
                if (headerValues is string[] arrayValues)
                {
                    for (var i = 0; i < arrayValues.Length; i++)
                    {
                        if (string.Equals(arrayValues[i], "false", StringComparison.OrdinalIgnoreCase))
                        {
                            return false;
                        }
                    }

                    return true;
                }

                if (headerValues != null && headerValues.Any(s => string.Equals(s, "false", StringComparison.OrdinalIgnoreCase)))
                {
                    // tracing is disabled for this request via http header
                    return false;
                }
            }

            return true;
        }

#if NET6_0_OR_GREATER
        private static bool TrySuppressCurrentRequest(HttpRequestMessage requestMessage)
        {
            var scope = _currentSuppressionScope;
            while (scope is not null)
            {
                if (scope.Matches(requestMessage))
                {
                    scope.WasSuppressed = true;
                    return true;
                }

                scope = scope.Previous;
            }

            return false;
        }

        [DuckCopy]
        internal struct HttpWebRequestSendMessageStruct
        {
            [DuckField(Name = "_sendRequestMessage")]
            public HttpRequestMessage SendRequestMessage;
        }

        internal sealed class SuppressionScope
        {
            private readonly HttpWebRequest _request;
            private readonly Uri _requestUri;
            private readonly string _httpMethod;
            private readonly string _propagationHeaderName;
            private readonly string _propagationHeaderValue;

            public SuppressionScope(
                HttpWebRequest request,
                Uri requestUri,
                string httpMethod,
                string propagationHeaderName,
                string propagationHeaderValue,
                object ownerState,
                SuppressionScope previous)
            {
                _request = request;
                _requestUri = requestUri;
                _httpMethod = httpMethod;
                _propagationHeaderName = propagationHeaderName;
                _propagationHeaderValue = propagationHeaderValue;
                OwnerState = ownerState;
                Previous = previous;
            }

            public object OwnerState { get; }

            public SuppressionScope Previous { get; set; }

            public bool WasSuppressed { get; set; }

            public bool Matches(HttpRequestMessage requestMessage)
            {
                // Prefer exact object identity with HttpWebRequest._sendRequestMessage when available
                // on .NET 9+, which distinguishes this send from any unrelated same-thread HttpClient call
                // regardless of propagation header configuration or copied headers.
                if (_request is not null
                 && _request.TryDuckCast<HttpWebRequestSendMessageStruct>(out var sendMessage)
                 && sendMessage.SendRequestMessage is not null)
                {
                    return ReferenceEquals(requestMessage, sendMessage.SendRequestMessage);
                }

                if (!Equals(requestMessage.RequestUri, _requestUri)
                 || !string.Equals(requestMessage.Method?.Method, _httpMethod, StringComparison.OrdinalIgnoreCase))
                {
                    return false;
                }

                if (_propagationHeaderName is not null)
                {
                    if (!requestMessage.Headers.TryGetValues(_propagationHeaderName, out var values))
                    {
                        return false;
                    }

                    if (values is string[] arrayValues)
                    {
                        for (var i = 0; i < arrayValues.Length; i++)
                        {
                            if (string.Equals(arrayValues[i], _propagationHeaderValue, StringComparison.Ordinal))
                            {
                                return true;
                            }
                        }

                        return false;
                    }

                    foreach (var value in values)
                    {
                        if (string.Equals(value, _propagationHeaderValue, StringComparison.Ordinal))
                        {
                            return true;
                        }
                    }

                    return false;
                }

                // Never fall back to URI + method alone (e.g. under baggage-only or disabled trace propagation):
                // require HttpWebRequest's internal RequestStreamContent type as a discriminator.
                return requestMessage.Content?.GetType() is { } contentType
                    && contentType.Assembly == typeof(HttpWebRequest).Assembly
                    && string.Equals(contentType.FullName, RequestStreamContentTypeName, StringComparison.Ordinal);
            }
        }

#endif
    }
}
