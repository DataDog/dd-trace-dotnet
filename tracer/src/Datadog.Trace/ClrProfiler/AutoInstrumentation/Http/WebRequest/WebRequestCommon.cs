// <copyright file="WebRequestCommon.cs" company="Datadog">
// Unless explicitly stated otherwise all files in this repository are licensed under the Apache 2 License.
// This product includes software developed at Datadog (https://www.datadoghq.com/). Copyright 2017 Datadog, Inc.
// </copyright>

using System;
#if NET6_0_OR_GREATER
using System.Globalization;
#endif
using System.Net;
#if NET6_0_OR_GREATER
using Datadog.Trace.ClrProfiler.AutoInstrumentation.Http.HttpClient;
#endif
using Datadog.Trace.ClrProfiler.CallTarget;
using Datadog.Trace.Configuration;
using Datadog.Trace.Propagators;

namespace Datadog.Trace.ClrProfiler.AutoInstrumentation.Http.WebRequest
{
    internal static class WebRequestCommon
    {
        internal const string NetFrameworkAssembly = "System";
        internal const string NetCoreAssembly = "System.Net.Requests";

        internal const string HttpWebRequestTypeName = "System.Net.HttpWebRequest";
        internal const string WebRequestTypeName = "System.Net.WebRequest";
        internal const string WebResponseTypeName = "System.Net.WebResponse";
        internal const string WebResponseTask = "System.Threading.Tasks.Task`1<" + WebResponseTypeName + ">";

        internal const string Major2 = "2";
        internal const string Major4 = "4";

        internal const string IntegrationName = nameof(Configuration.IntegrationId.WebRequest);
        internal const IntegrationId IntegrationId = Configuration.IntegrationId.WebRequest;

        public static CallTargetState GetRequestStream_OnMethodBegin<TTarget>(TTarget instance)
        {
            TryInjectHeaders(instance);

            return CallTargetState.GetDefault();
        }

#if NET6_0_OR_GREATER
        public static CallTargetState GetRequestStreamV9_OnMethodBegin<TTarget>(TTarget instance)
        {
            if (instance is HttpWebRequest request)
            {
                var isUnbuffered = !request.AllowWriteStreamBuffering;

                // If an earlier unbuffered GetRequestStream/BeginGetRequestStream call already recorded state
                // for this request, do not overwrite its injected headers or cached state (even if
                // AllowWriteStreamBuffering was toggled) — the runtime will reject the duplicate stream call
                // and must not erase the first dispatch's state.
                if (HeadersInjectedCache.HasUnbufferedRequest(request.Headers))
                {
                    return CallTargetState.GetDefault();
                }

                if (TryInjectHeaders(request, isUnbuffered, out var injectedSpanId, out var ownedUnbufferedState)
                 && isUnbuffered
                 && ownedUnbufferedState is not null)
                {
                    TryGetInjectedPropagationHeader(request.Headers, injectedSpanId, out var headerName, out var headerValue);

                    // In .NET 9+, if GetRequestStream or BeginGetRequestStream is called and write stream buffering
                    // is not enabled, it _immediately_ (synchronously on the calling thread) initiates a request
                    // using the underlying HttpClient. Without additional work, we would end up creating two spans:
                    // - 1 for the WebRequest, which covers the "full" request duration
                    // - 1 for the HttpClient request, which covers the "initial" request
                    // Suppress only the matching underlying HttpClient send on this thread for the duration of
                    // this call rather than mutating request.Headers with x-datadog-tracing-enabled=false (which
                    // would either leak on header reuse or pre-send exceptions, or race with BeginGetRequestStream's
                    // async callback if removed in OnMethodEnd).
                    var suppressionScope = HttpMessageHandlerCommon.PushSuppressionScope(
                        request,
                        headerName,
                        headerValue,
                        ownedUnbufferedState);
                    return new CallTargetState(scope: null, state: suppressionScope);
                }
            }

            return CallTargetState.GetDefault();
        }

        public static CallTargetReturn<TReturn> GetRequestStreamV9_OnMethodEnd<TTarget, TReturn>(TTarget instance, TReturn returnValue, Exception exception, in CallTargetState state)
        {
            if (state.State is HttpMessageHandlerCommon.SuppressionScope suppressionScope)
            {
                HttpMessageHandlerCommon.PopSuppressionScope(suppressionScope);

                // Only clear the unbuffered request state created by this call when it threw before dispatching
                // the underlying HttpClient send (e.g. ProtocolViolationException for GET). If a send was
                // already suppressed and then faulted before returning the stream, retain the cached
                // unbuffered state so a subsequent BeginGetResponse/EndGetResponse still emits the
                // WebRequest span with the recorded start time.
                if (exception is not null
                 && !suppressionScope.WasSuppressed
                 && suppressionScope.OwnerState is HeadersInjectedCache.UnbufferedRequestState ownedState
                 && instance is HttpWebRequest request)
                {
                    HeadersInjectedCache.ClearUnbufferedRequest(request.Headers, ownedState);
                }
            }

            return new CallTargetReturn<TReturn>(returnValue);
        }
#endif

        /// <summary>
        /// Try to inject distributed headers. If successfully injected, returns <c>true</c>.
        /// </summary>
        /// <param name="instance">The instance to inject into</param>
        /// <returns>Returns <c>true</c> if injection was performed, and <c>/false</c> otherwise</returns>
        public static bool TryInjectHeaders<TTarget>(TTarget instance)
        {
#if NET6_0_OR_GREATER
            return instance is HttpWebRequest request && TryInjectHeaders(request, isUnbuffered: false, out _, out _);
#else
            return instance is HttpWebRequest request && TryInjectHeaders(request);
#endif
        }

#if NET6_0_OR_GREATER
        private static bool TryInjectHeaders(HttpWebRequest request, bool isUnbuffered, out ulong injectedSpanId, out HeadersInjectedCache.UnbufferedRequestState ownedUnbufferedState)
#else
        private static bool TryInjectHeaders(HttpWebRequest request)
#endif
        {
#if NET6_0_OR_GREATER
            injectedSpanId = 0;
            ownedUnbufferedState = null;
#endif
            if (IsTracingEnabled(request))
            {
                var tracer = Tracer.Instance;

                if (tracer.CurrentTraceSettings.Settings.IsIntegrationEnabled(WebRequestCommon.IntegrationId))
                {
                    var span = ScopeFactory.CreateInactiveOutboundHttpSpan(
                        tracer,
                        request.Method,
                        request.RequestUri,
                        WebRequestCommon.IntegrationId,
                        out _,
                        traceId: TraceId.Zero,
                        spanId: 0,
                        startTime: null,
                        addToTraceContext: false);

                    if (span?.Context != null)
                    {
                        // Add distributed tracing headers to the HTTP request.
                        // The expected sequence of calls is GetRequestStream -> GetResponse. Headers can't be modified after calling GetRequestStream.
                        // At the same time, we don't want to set an active scope now, because it's possible that GetResponse will never be called.
                        // Instead, we generate a spancontext and inject it in the headers. GetResponse will fetch them and create an active scope with the right id.
                        // Additionally, add the request headers to a cache to indicate that distributed tracing headers were
                        // added by us, not the application
                        var context = new PropagationContext(span.Context, Baggage.Current);
                        tracer.TracerManager.SpanContextPropagator.Inject(context, request.Headers.Wrap());
#if NET6_0_OR_GREATER
                        injectedSpanId = span.SpanId;
                        if (isUnbuffered)
                        {
                            HeadersInjectedCache.TrySetUnbufferedRequest(request.Headers, span.StartTime, out ownedUnbufferedState);
                        }
                        else
#endif
                        {
                            HeadersInjectedCache.SetInjectedHeaders(request.Headers);
                        }

                        return true;
                    }
                }
            }

            return false;
        }

        /// <summary>
        /// OnMethodBegin callback
        /// </summary>
        /// <typeparam name="TTarget">Type of the target</typeparam>
        /// <param name="instance">Instance value, aka `this` of the instrumented method.</param>
        /// <returns>Calltarget state value</returns>
        public static CallTargetState GetResponse_OnMethodBegin<TTarget>(TTarget instance)
        {
            if (instance is HttpWebRequest request && IsTracingEnabled(request))
            {
                // Check if any headers were injected by a previous call to GetRequestStream
                // Since it is possible for users to manually propagate headers (which we should
                // overwrite), check our cache which will be populated with header objects
                // that we have injected context into
                PropagationContext cachedContext = default;

                var tracer = Tracer.Instance;

                if (HeadersInjectedCache.TryGetInjectedHeaders(request.Headers))
                {
                    var headers = request.Headers.Wrap();
                    cachedContext = tracer.TracerManager.SpanContextPropagator.Extract(headers).MergeBaggageInto(Baggage.Current);
                }

                var cachedSpanContext = cachedContext.SpanContext;
                int? cachedSamplingPriority = null;

                // If this operation creates the trace, then we need to re-apply the sampling priority
                if (tracer.ActiveScope == null)
                {
                    cachedSamplingPriority = cachedSpanContext?.SamplingPriority;
                }

                DateTimeOffset? cachedStartTime = null;
#if NET6_0_OR_GREATER
                if (HeadersInjectedCache.TryTakeUnbufferedRequestStartTime(request.Headers, out var unbufferedStartTime))
                {
                    cachedStartTime = unbufferedStartTime;
                }
#endif

                Scope scope = null;

                try
                {
                    scope = ScopeFactory.CreateOutboundHttpScope(
                        tracer,
                        request.Method,
                        request.RequestUri,
                        IntegrationId,
                        out _,
                        cachedSpanContext?.TraceId128 ?? TraceId.Zero,
                        cachedSpanContext?.SpanId ?? 0,
                        cachedStartTime);

                    if (scope != null)
                    {
                        if (cachedSamplingPriority is { } samplingPriority)
                        {
                            scope.Span.Context.TraceContext.SetSamplingPriority(samplingPriority);
                        }

                        // add propagation headers to the HTTP request
                        var context = new PropagationContext(scope.Span.Context, Baggage.Current);
                        var headers = request.Headers.Wrap();
                        tracer.TracerManager.SpanContextPropagator.Inject(context, headers);

                        tracer.TracerManager.Telemetry.IntegrationGeneratedSpan(IntegrationId);
                        return new CallTargetState(scope);
                    }
                }
                catch
                {
                    scope?.Dispose();
                    throw;
                }
            }

            return CallTargetState.GetDefault();
        }

        internal static bool IsTracingEnabled(System.Net.WebRequest request)
        {
            // check if tracing is disabled for this request via http header
            string value = request.Headers[HttpHeaderNames.TracingEnabled];
            return !string.Equals(value, "false", StringComparison.OrdinalIgnoreCase);
        }

#if NET6_0_OR_GREATER
        private static bool TryGetInjectedPropagationHeader(WebHeaderCollection headers, ulong spanId, out string headerName, out string headerValue)
        {
            if (headers[HttpHeaderNames.ParentId] is { Length: > 0 } parentId
             && ulong.TryParse(parentId, NumberStyles.None, CultureInfo.InvariantCulture, out var parsedParentId)
             && parsedParentId == spanId)
            {
                headerName = HttpHeaderNames.ParentId;
                headerValue = parentId;
                return true;
            }

            if (headers[W3CTraceContextPropagator.TraceParentHeaderName] is { Length: >= 52 } traceParent
             && traceParent[35] == '-'
             && ulong.TryParse(traceParent.AsSpan(36, 16), NumberStyles.AllowHexSpecifier, CultureInfo.InvariantCulture, out var parsedW3CSpanId)
             && parsedW3CSpanId == spanId)
            {
                headerName = W3CTraceContextPropagator.TraceParentHeaderName;
                headerValue = traceParent;
                return true;
            }

            if (headers[B3MultipleHeaderContextPropagator.SpanId] is { Length: > 0 } b3SpanId
             && ulong.TryParse(b3SpanId, NumberStyles.AllowHexSpecifier, CultureInfo.InvariantCulture, out var parsedB3SpanId)
             && parsedB3SpanId == spanId)
            {
                headerName = B3MultipleHeaderContextPropagator.SpanId;
                headerValue = b3SpanId;
                return true;
            }

            if (headers[B3SingleHeaderContextPropagator.B3] is { Length: >= 33 } b3)
            {
                var dashIndex = b3.IndexOf('-');
                if ((dashIndex == 32 || dashIndex == 16)
                 && b3.Length >= dashIndex + 17
                 && ulong.TryParse(b3.AsSpan(dashIndex + 1, 16), NumberStyles.AllowHexSpecifier, CultureInfo.InvariantCulture, out var parsedB3SingleSpanId)
                 && parsedB3SingleSpanId == spanId)
                {
                    headerName = B3SingleHeaderContextPropagator.B3;
                    headerValue = b3;
                    return true;
                }
            }

            headerName = null;
            headerValue = null;
            return false;
        }
#endif
    }
}
