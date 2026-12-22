// <copyright file="HttpMessageHandlerCommon.cs" company="Datadog">
// Unless explicitly stated otherwise all files in this repository are licensed under the Apache 2 License.
// This product includes software developed at Datadog (https://www.datadoghq.com/). Copyright 2017 Datadog, Inc.
// </copyright>

using System;
using System.Linq;
using System.Threading;
using Datadog.Trace.AppSec.Rasp;
using Datadog.Trace.ClrProfiler.CallTarget;
using Datadog.Trace.Configuration;
using Datadog.Trace.DataStreamsMonitoring;
using Datadog.Trace.DataStreamsMonitoring.TransactionTracking;
using Datadog.Trace.OpenTelemetry;
using Datadog.Trace.Propagators;
using Datadog.Trace.Vendors.dnlib.DotNet;

namespace Datadog.Trace.ClrProfiler.AutoInstrumentation.Http.HttpClient
{
    internal static class HttpMessageHandlerCommon
    {
#if NET6_0_OR_GREATER
        [ThreadStatic]
        private static int _suppressTracingDepth;

        internal static void SuppressTracing()
        {
            _suppressTracingDepth++;
        }

        internal static void RestoreTracing()
        {
            if (_suppressTracingDepth > 0)
            {
                _suppressTracingDepth--;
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
            if (request is not System.Net.Http.HttpRequestMessage requestMessage)
#else
            if (requestMessage.Instance is null)
#endif
            {
                return CallTargetState.GetDefault();
            }

            var tracer = Tracer.Instance;
            var headers = requestMessage.Headers;

            if (IsTracingEnabled(tracer, headers, implementationIntegrationId))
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
                if (responseMessage is System.Net.Http.HttpResponseMessage response)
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
        private static bool IsTracingEnabled(Tracer tracer, System.Net.Http.Headers.HttpRequestHeaders headers, IntegrationId? implementationIntegrationId)
#else
        private static bool IsTracingEnabled(Tracer tracer, IRequestHeaders headers, IntegrationId? implementationIntegrationId)
#endif
        {
#if NET6_0_OR_GREATER
            if (_suppressTracingDepth > 0)
            {
                return false;
            }
#endif

            if (implementationIntegrationId != null && !tracer.CurrentTraceSettings.Settings.IsIntegrationEnabled(implementationIntegrationId.Value))
            {
                return false;
            }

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
    }
}
