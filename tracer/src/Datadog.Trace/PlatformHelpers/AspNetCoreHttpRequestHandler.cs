// <copyright file="AspNetCoreHttpRequestHandler.cs" company="Datadog">
// Unless explicitly stated otherwise all files in this repository are licensed under the Apache 2 License.
// This product includes software developed at Datadog (https://www.datadoghq.com/). Copyright 2017 Datadog, Inc.
// </copyright>

#if !NETFRAMEWORK
using System;
using System.Collections.ObjectModel;
using System.Diagnostics.CodeAnalysis;
using Datadog.Trace.Activity;
using Datadog.Trace.Activity.DuckTypes;
using Datadog.Trace.Activity.Helpers;
using Datadog.Trace.AppSec;
using Datadog.Trace.AppSec.Coordinator;
using Datadog.Trace.ClrProfiler.AutoInstrumentation.Http;
using Datadog.Trace.ClrProfiler.AutoInstrumentation.Proxy;
using Datadog.Trace.Configuration;
using Datadog.Trace.DataStreamsMonitoring;
using Datadog.Trace.DataStreamsMonitoring.TransactionTracking;
using Datadog.Trace.DiagnosticListeners;
using Datadog.Trace.DuckTyping;
using Datadog.Trace.Headers;
using Datadog.Trace.Logging;
using Datadog.Trace.OpenTelemetry;
using Datadog.Trace.Propagators;
using Datadog.Trace.Serverless;
using Datadog.Trace.Tagging;
using Datadog.Trace.Util;
using Datadog.Trace.Util.Http;
using Datadog.Trace.Vendors.Serilog.Events;
using Microsoft.AspNetCore.Http;

namespace Datadog.Trace.PlatformHelpers
{
    internal sealed class AspNetCoreHttpRequestHandler
    {
        internal const string HttpContextTrackingKey = "__Datadog.AspNetCoreHttpRequestHandler.Tracking";
        internal const string HttpContextActiveScopeKey = "__Datadog.AspNetCoreHttpRequestHandler.ActiveScope";

        private readonly IDatadogLogger _log;
        private readonly IntegrationId _integrationId;
        private readonly string _requestInOperationName;

        public AspNetCoreHttpRequestHandler(
            IDatadogLogger log,
            string requestInOperationName,
            IntegrationId integrationInfo)
        {
            _log = log;
            _integrationId = integrationInfo;
            _requestInOperationName = requestInOperationName;
        }

        public string GetDefaultResourceName(HttpRequest request, bool otelSemanticsEnabled = false)
        {
            if (otelSemanticsEnabled)
            {
                // The OpenTelemetry HTTP span specification requires the span name to be "{method} {http.route}",
                // or just "{method}" when no route is available. Instrumentation MUST NOT fall back to the URI path.
                HttpSemanticConventions.GetRequestMethodAttributeValues(request.Method, out string httpRequestMethod, out _);
                return HttpSemanticConventions.GetResourceName(httpRequestMethod);
            }

            string httpMethod = request.Method?.ToUpperInvariant() ?? "UNKNOWN";

            string absolutePath = request.PathBase.HasValue
                                      ? request.PathBase.ToUriComponent() + request.Path.ToUriComponent()
                                      : request.Path.ToUriComponent();

            string resourceUrl = UriHelpers.GetCleanUriPath(absolutePath)
                                           .ToLowerInvariant();

            return $"{httpMethod} {resourceUrl}";
        }

        private PropagationContext ExtractPropagatedContext(Tracer tracer, HttpRequest request)
        {
            try
            {
                // extract propagation details from http headers
                if (request.Headers is { } headers)
                {
                    return tracer.TracerManager.SpanContextPropagator.Extract(new HeadersCollectionAdapter(headers));
                }
            }
            catch (Exception ex)
            {
                _log.Error(ex, "Error extracting propagated HTTP headers.");
            }

            return default;
        }

        private void AddHeaderTagsToSpan(ISpan span, HttpRequest request, Tracer tracer, ReadOnlyDictionary<string, string> headerTagsInternal)
        {
            try
            {
                // extract propagation details from http headers
                if (request.Headers is { } requestHeaders)
                {
                    tracer.TracerManager.SpanContextPropagator.AddHeadersToSpanAsTags(
                        span,
                        new HeadersCollectionAdapter(requestHeaders),
                        headerTagsInternal,
                        defaultTagPrefix: SpanContextPropagator.HttpRequestHeadersTagPrefix);
                }
            }
            catch (Exception ex)
            {
                _log.Error(ex, "Error extracting propagated HTTP headers.");
            }
        }

        public Scope StartAspNetCorePipelineScope(Tracer tracer, Security security, Iast.Iast iast, HttpContext httpContext, string resourceName)
        {
            var tags = tracer.Settings.RouteTemplateResourceNamesEnabled ? new AspNetCoreEndpointTags() : new AspNetCoreTags();
            return StartAspNetCorePipelineScope(tracer, security, iast, httpContext, resourceName, tags, useSingleSpanRequestTracking: false);
        }

#if NET6_0_OR_GREATER
        public Scope StartAspNetCoreSingleSpanPipelineScope(Tracer tracer, Security security, Iast.Iast iast, HttpContext httpContext, string resourceName)
            => StartAspNetCorePipelineScope(tracer, security, iast, httpContext, resourceName, new AspNetCoreSingleSpanTags(), useSingleSpanRequestTracking: true);
#endif

        private Scope StartAspNetCorePipelineScope(Tracer tracer, Security security, Iast.Iast iast, HttpContext httpContext, string resourceName, WebTags tags, bool useSingleSpanRequestTracking)
        {
            var request = httpContext.Request;
            var otelSemanticsEnabled = tracer.Settings.OtelSemanticsEnabled;
            var userAgent = request.Headers[HttpHeaderNames.UserAgent];

            resourceName ??= GetDefaultResourceName(request, otelSemanticsEnabled);
            var extractedContext = ExtractPropagatedContext(tracer, request).MergeBaggageInto(Baggage.Current);
            InferredProxyScopePropagationContext? proxyContext = null;

            if (tracer.Settings.InferredProxySpansEnabled && request.Headers is { } headers)
            {
                proxyContext = InferredProxySpanHelper.ExtractAndCreateInferredProxyScope(tracer, new HeadersCollectionAdapter(headers), extractedContext);
                if (proxyContext != null)
                {
                    extractedContext = proxyContext.Value.Context;
                }
            }

            var scope = tracer.StartActiveInternal(_requestInOperationName, extractedContext.SpanContext, tags: tags, links: extractedContext.Links);

            if (otelSemanticsEnabled)
            {
                HttpSemanticConventions.SetHttpServerRequestValues(
                    scope.Span,
                    tags,
                    resourceName: resourceName,
                    originalMethod: request.Method,
                    userAgent: userAgent,
                    protocol: request.Protocol,
                    scheme: request.Scheme,
                    host: request.Host.Host,
                    port: request.Host.Port,
                    pathBase: request.PathBase.ToUriComponent(),
                    path: request.Path.ToUriComponent(),
                    queryString: RequestDataHelper.GetQueryString(request).Value,
                    queryStringManager: tracer.TracerManager.QueryStringManager);
            }
            else
            {
                var httpMethod = request.Method?.ToUpperInvariant() ?? "UNKNOWN";
                var host = request.Host.Value;
                var url = request.GetUrlForSpan(tracer.TracerManager.QueryStringManager);
                scope.Span.DecorateWebServerSpan(resourceName, httpMethod, host, url, userAgent, tags);
            }

            var dataStreamsManager = tracer.TracerManager.DataStreamsManager;
            if (dataStreamsManager.IsTransactionTrackingEnabled)
            {
                var extractors = dataStreamsManager.GetExtractorsByType(DataStreamsTransactionExtractor.ExtractorType.HttpInHeaders);
                if (extractors != null)
                {
                    foreach (var extractor in extractors)
                    {
                        if (request.Headers.TryGetValue(extractor.Value, out var headerValues))
                        {
                            foreach (var headerValue in headerValues)
                            {
                                scope.Span.TrackTransaction(dataStreamsManager, headerValue, extractor.Name);
                            }
                        }
                    }
                }
            }

            var headerTagsInternal = tracer.CurrentTraceSettings.Settings.HeaderTags;
            if (headerTagsInternal.Count != 0)
            {
                AddHeaderTagsToSpan(scope.Span, request, tracer, headerTagsInternal);
            }

            if (request.Headers is { } requestHeaders)
            {
                var headersAdapter = new HeadersCollectionAdapter(requestHeaders);
                tracer.TracerManager.SpanContextPropagator.AddSecurityTestingHeadersAsTags(scope.Span, headersAdapter);
                if (proxyContext?.Scope?.Span is { } proxySpan)
                {
                    tracer.TracerManager.SpanContextPropagator.AddSecurityTestingHeadersAsTags(proxySpan, headersAdapter);
                }
            }

            tracer.TracerManager.SpanContextPropagator.AddBaggageToSpanAsTags(scope.Span, extractedContext.Baggage, tracer.Settings.BaggageTagKeys);

            var originalPath = request.PathBase.HasValue ? request.PathBase.Add(request.Path) : request.Path;
#if NET6_0_OR_GREATER
            httpContext.Items[HttpContextTrackingKey] = useSingleSpanRequestTracking
                                                         ? new SingleSpanRequestTrackingFeature(originalPath, scope, proxyContext?.Scope)
                                                         : new RequestTrackingFeature(originalPath, scope, proxyContext?.Scope);
#else
            httpContext.Items[HttpContextTrackingKey] = new RequestTrackingFeature(originalPath, scope, proxyContext?.Scope);
#endif

            if (AzureInfo.Instance.IsAzureFunction)
            {
                // Store scope in HttpContext.Items for Azure Functions middleware to retrieve
                httpContext.Items[HttpContextActiveScopeKey] = scope;

                if (_log.IsEnabled(LogEventLevel.Debug) && scope.Span.Context is { } spanContext)
                {
                    _log.Debug(
                        "AspNetCore: Stored scope in HttpContext.Items, {TraceId}-{SpanId}, path: {Path}",
                        spanContext.RawTraceId,
                        spanContext.RawSpanId,
                        request.Path);
                }
            }

            if (tracer.Settings.IpHeaderEnabled || security.AppsecEnabled)
            {
                var peerIp = new Headers.Ip.IpInfo(httpContext.Connection.RemoteIpAddress?.ToString(), httpContext.Connection.RemotePort);
                string GetRequestHeaderFromKey(string key) => request.Headers.TryGetValue(key, out var value) ? value : string.Empty;
                Headers.Ip.RequestIpExtractor.AddIpToTags(peerIp, request.IsHttps, GetRequestHeaderFromKey, tracer.Settings.IpHeader, tags);

                // network.peer.port is only meaningful alongside network.peer.address with a valid port
                if (tracer.Settings.IpHeaderEnabled && otelSemanticsEnabled && peerIp.IpAddress is not null && peerIp.Port > 0)
                {
                    tags.NetworkPeerPort = peerIp.Port;
                }
            }

            if (iast.Settings.Enabled && iast.OverheadController.AcquireRequest())
            {
                // If the overheadController disables the vulnerability detection for this request, we do not initialize the iast context of TraceContext
                scope.Span.Context?.TraceContext?.EnableIastInRequest();
            }

            tags.SetAnalyticsSampleRate(_integrationId, tracer.CurrentTraceSettings.Settings, enabledWithGlobalSetting: true);
            tracer.TracerManager.Telemetry.IntegrationGeneratedSpan(_integrationId);

            return scope;
        }

        public void StopAspNetCorePipelineScope(Tracer tracer, Security security, Scope rootScope, HttpContext httpContext)
            => StopAspNetCorePipelineScope(tracer, security, rootScope, httpContext, proxyScope: (httpContext.Items[HttpContextTrackingKey] as RequestTrackingFeature)?.ProxyScope);

        public void StopAspNetCorePipelineScope(Tracer tracer, Security security, Scope rootScope, HttpContext httpContext, Scope proxyScope)
        {
            if (rootScope != null)
            {
                // We may need to update the resource name if none of the routing/mvc events updated it.
                // If we had an unhandled exception, the status code will already be updated correctly,
                // but if the span was manually marked as an error, we still need to record the status code

                // WARNING: This code assumes that the rootSpan passed in is the aspnetcore.request
                // root span. In "normal" operation, this will be the same span returned by
                // Tracer.Instance.ActiveScope, but if a customer is not disposing a span somewhere,
                // that will not necessarily be true, so make sure you use the RequestTrackingFeature.
                var span = rootScope.Span;
                var isMissingHttpStatusCode = !span.HasHttpStatusCode();

                var settings = tracer.CurrentTraceSettings.Settings;
                if (string.IsNullOrEmpty(span.ResourceName) || isMissingHttpStatusCode)
                {
                    if (string.IsNullOrEmpty(span.ResourceName))
                    {
                        span.ResourceName = GetDefaultResourceName(httpContext.Request, tracer.Settings.OtelSemanticsEnabled);
                    }

                    if (isMissingHttpStatusCode)
                    {
                        span.SetHttpStatusCode(httpContext.Response.StatusCode, isServer: true, settings);
                    }
                }

                // Must run _after_ the status code has been recorded above
                CopyAspNetCoreActivityTagsIfRequired(span, tracer.Settings.OtelSemanticsEnabled);

                span.SetHeaderTags(new HeadersCollectionAdapter(httpContext.Response.Headers), settings.HeaderTags, defaultTagPrefix: SpanContextPropagator.HttpResponseHeadersTagPrefix);

                if (proxyScope?.Span != null)
                {
                    proxyScope.Span.SetHttpStatusCode(httpContext.Response.StatusCode, isServer: true, settings);
                    proxyScope.Span.SetHeaderTags(new HeadersCollectionAdapter(httpContext.Response.Headers), settings.HeaderTags, defaultTagPrefix: SpanContextPropagator.HttpResponseHeadersTagPrefix);
                }

                if (security.AppsecEnabled)
                {
                    var securityCoordinator = SecurityCoordinator.Get(security, span, new SecurityCoordinator.HttpTransport(httpContext));
                    securityCoordinator.CheckResponseAtRequestEnd(httpContext);
                    securityCoordinator.Reporter.AddResponseHeadersToSpan();
                }

                CoreHttpContextStore.Instance.Remove();

                rootScope.Dispose();
                proxyScope?.Dispose();
            }
        }

        public void HandleAspNetCoreException(Tracer tracer, Security security, Span rootSpan, HttpContext httpContext, Exception exception)
            => HandleAspNetCoreException(tracer, security, rootSpan, httpContext, exception, proxyScope: (httpContext.Items[HttpContextTrackingKey] as RequestTrackingFeature)?.ProxyScope);

        public void HandleAspNetCoreException(Tracer tracer, Security security, Span rootSpan, HttpContext httpContext, Exception exception, Scope proxyScope)
        {
            // WARNING: This code assumes that the rootSpan passed in is the aspnetcore.request
            // root span. In "normal" operation, this will be the same span returned by
            // Tracer.Instance.ActiveScope, but if a customer is not disposing a span somewhere,
            // that will not necessarily be true, so make sure you use the RequestTrackingFeature.
            if (rootSpan != null && httpContext is not null && exception is not null)
            {
                var statusCode = 500;

                if (exception.TryDuckCast<AspNetCoreDiagnosticObserver.BadHttpRequestExceptionStruct>(out var badRequestException))
                {
                    statusCode = badRequestException.StatusCode;
                }

                // Generic unhandled exceptions are converted to 500 errors by Kestrel
                rootSpan.SetHttpStatusCode(statusCode: statusCode, isServer: true, tracer.CurrentTraceSettings.Settings);

                if (proxyScope?.Span != null)
                {
                    proxyScope.Span.SetHttpStatusCode(statusCode, isServer: true, tracer.CurrentTraceSettings.Settings);
                }

                if (BlockException.GetBlockException(exception) is null)
                {
                    rootSpan.SetException(exception);
                    if (proxyScope?.Span != null)
                    {
                        proxyScope.Span.SetException(exception);
                    }

                    security.CheckAndBlock(httpContext, rootSpan);
                }
            }
        }

        public void CopyAspNetCoreActivityTagsIfRequired(Span span, bool openTelemetrySemanticsEnabled)
        {
            // Extract data from the Activity if there is one, and it's the one we expect
            // We're using GetCurrentActivityObject rather than GetCurrentActivity because
            // we pick the duck type (IActivity5, else IActivity) ourselves below
            // This will only be non-null if the activity listener is enabled by enabling
            // the OTel integration
            var rawActivity = ActivityListener.GetCurrentActivityObject();
            if (rawActivity is null)
            {
                return;
            }

            AddActivityTags(span, rawActivity, _log, openTelemetrySemanticsEnabled);

            // Extracted to method as not invoked in default config (only when otel enabled)
            static void AddActivityTags(Span span, object rawActivity, IDatadogLogger log, bool openTelemetrySemanticsEnabled)
            {
                // AFAICT this has been static since at least .NET Core 2.1
                // https://github.com/dotnet/aspnetcore/blob/v2.1.33/src/Hosting/Hosting/src/Internal/HostingApplicationDiagnostics.cs#L18C46-L18C88
                // https://github.com/dotnet/aspnetcore/blob/v10.0.1/src/Hosting/Hosting/src/Internal/HostingApplicationDiagnostics.cs#L20
                const string aspnetcoreActivityOperationName = "Microsoft.AspNetCore.Hosting.HttpRequestIn";

                try
                {
                    if (rawActivity.DuckAs<IActivity5>() is { } activity5
                     && string.Equals(activity5.OperationName, aspnetcoreActivityOperationName, StringComparison.Ordinal)
                     && activity5.HasTagObjects())
                    {
                        var state = new OtelTagsEnumerationState(span, openTelemetrySemanticsEnabled);
                        ActivityEnumerationHelper.EnumerateTagObjects(
                            activity5,
                            ref state,
                            static (ref s, kvp) =>
                            {
                                // We don't want to set known values to avoid conflicting scenarios
                                // with the status code, resource name, operation name etc that we set
                                // by default on aspnetcore spans when _not_ using activities.
                                // We also don't want to override any of our standard aspnetcore/web
                                // tags that already have a value.
                                if (ShouldCopyTag(s.Span, kvp.Key))
                                {
                                    OtlpHelpers.SetTagObject(s.Span, kvp.Key, kvp.Value, setKnownValues: false, remapOtelKeys: !s.OpenTelemetrySemanticsEnabled);
                                }

                                return true;
                            });
                    }
                    else if (rawActivity.DuckAs<IActivity>() is { } activity
                          && string.Equals(activity.OperationName, aspnetcoreActivityOperationName, StringComparison.Ordinal)
                          && activity.HasTags())
                    {
                        var state = new OtelTagsEnumerationState(span, openTelemetrySemanticsEnabled);
                        ActivityEnumerationHelper.EnumerateTags(
                            activity,
                            ref state,
                            static (ref s, kvp) =>
                            {
                                // We don't want to set known values to avoid conflicting scenarios
                                // with the status code, resource name, operation name etc that we set
                                // by default on aspnetcore spans when _not_ using activities.
                                // We also don't want to override any of our standard aspnetcore/web
                                // tags that already have a value.
                                if (ShouldCopyTag(s.Span, kvp.Key))
                                {
                                    OtlpHelpers.SetTagObject(s.Span, kvp.Key, kvp.Value, setKnownValues: false, remapOtelKeys: !s.OpenTelemetrySemanticsEnabled);
                                }

                                return true;
                            });
                    }
                }
                catch (Exception ex)
                {
                    log.Error(ex, "Error extracting activity data.");
                }
            }

            // We never let the activity overwrite a tag that we have already given a value to, but
            // we do let its value through when we haven't recorded one ourselves (apart from a few
            // tags that we deliberately don't record, such as the client IP). That means a span
            // looks the same whether the OpenTelemetry attributes were added by the OTel SDK's
            // AddAspNetCoreInstrumentation() or (from .NET 11 onwards) by ASP.NET Core itself, at
            // the cost of some "duplicate" OTel-named tags alongside our Datadog-named ones.
            // Only the tags we might set on aspnetcore root spans are worth checking, so we don't
            // bother with e.g. the aspnetcore.* tags, which the activity never carries.
            static bool ShouldCopyTag(Span span, string tagName)
            {
                switch (tagName)
                {
                    // Read-only on the tag objects used for aspnet_core.request spans, so setting
                    // them can never do anything except log "Attempted to set readonly tag".
                    // We set error.type ourselves, either from the exception or (when using OTel
                    // semantics) from the status code, and we don't want to risk polluting it from the activity.
                    case Tags.HttpRoute:
                    case Tags.SpanKind:
                    case Tags.InstrumentationName:
                    case Tags.ErrorType:
                    // We only record the client IP (and so never the client port) when IP collection is
                    // enabled, and we only record the query string after applying the user's query string
                    // settings and obfuscation. Not having a value is a deliberate choice for these, so we
                    // never take them from the activity (which adds them from .NET 11 onwards).
                    case Tags.HttpClientIp:
                    case Tags.ClientAddress:
                    case Tags.NetworkClientIp:
                    case Tags.NetworkPeerAddress:
                    case Tags.NetworkPeerPort:
                    case Tags.UrlQuery:
                        return false;
                    default:
                        return span.Tags is not WebTags tags || !HasWebTagValue(tags, tagName);
                }

                // Note that the OpenTelemetry names that are aliases of a Datadog name (rather than
                // OTel-only additions) share a single property, so checking it deduplicates the tag in
                // both semantics modes.
                static bool HasWebTagValue(WebTags tags, string tagName)
                    => tagName switch
                    {
                        Tags.HttpUserAgent or Tags.UserAgentOriginal => tags.HttpUserAgent is not null,
                        Tags.HttpMethod or Tags.HttpRequestMethod => tags.HttpMethod is not null,
                        Tags.HttpRequestMethodOriginal => tags.HttpRequestMethodOriginal is not null,
                        Tags.HttpUrl => tags.HttpUrl is not null,
                        Tags.HttpRequestHeadersHost => tags.HttpRequestHeadersHost is not null,
                        Tags.HttpStatusCode or Tags.HttpResponseStatusCode => tags.HttpStatusCode is not null,
                        Tags.UrlScheme => tags.UrlScheme is not null,
                        Tags.UrlPath => tags.UrlPath is not null,
                        Tags.ServerAddress => tags.ServerAddress is not null,
                        Tags.ServerPort => tags.ServerPort is not null,
                        Tags.NetworkProtocolVersion => tags.NetworkProtocolVersion is not null,
                        _ => false,
                    };
            }
        }

        /// <summary>
        /// Holds state that we want to pass between diagnostic source events
        /// </summary>
        internal sealed class RequestTrackingFeature
        {
            public RequestTrackingFeature(PathString originalPath, Scope rootAspNetCoreScope, Scope proxyScope)
            {
                OriginalPath = originalPath;
                RootScope = rootAspNetCoreScope;
                ProxyScope = proxyScope;
            }

            /// <summary>
            /// Gets or sets a value indicating whether the pipeline using endpoint routing
            /// </summary>
            public bool IsUsingEndpointRouting { get; set; }

            /// <summary>
            /// Gets or sets a value indicating whether this is the first pipeline execution
            /// </summary>
            public bool IsFirstPipelineExecution { get; set; } = true;

            /// <summary>
            /// Gets or sets a value indicating the route as calculated by endpoint routing (if available)
            /// </summary>
            public string Route { get; set; }

            /// <summary>
            /// Gets or sets a value indicating the resource name as calculated by the endpoint routing(if available)
            /// </summary>
            public string ResourceName { get; set; }

            /// <summary>
            /// Gets a value indicating the original combined Path and PathBase
            /// </summary>
            public PathString OriginalPath { get; }

            /// <summary>
            /// Gets the root ASP.NET Core Scope
            /// </summary>
            public Scope RootScope { get; }

            /// <summary>
            /// Gets or sets the inferred ASP.NET Core Scope created from headers.
            /// </summary>
            public Scope ProxyScope { get; set; }

            public bool MatchesOriginalPath(HttpRequest request)
            {
                if (!request.PathBase.HasValue)
                {
                    return OriginalPath.Equals(request.Path, StringComparison.OrdinalIgnoreCase);
                }

                return OriginalPath.StartsWithSegments(
                           request.PathBase,
                           StringComparison.OrdinalIgnoreCase,
                           out var remaining)
                    && remaining.Equals(request.Path, StringComparison.OrdinalIgnoreCase);
            }
        }

#if NET6_0_OR_GREATER
        /// <summary>
        /// Holds state that we want to pass between diagnostic source events
        /// </summary>
        internal sealed class SingleSpanRequestTrackingFeature(PathString originalPath, Scope rootScope, [MaybeNull] Scope proxyScope)
        {
            /// <summary>
            /// Gets the root ASP.NET Core Scope
            /// </summary>
            [NotNull]
            public Scope RootScope { get; } = rootScope;

            /// <summary>
            /// Gets the inferred ASP.NET Core Scope created from headers.
            /// </summary>
            [MaybeNull]
            public Scope ProxyScope { get; } = proxyScope;

            /// <summary>
            /// Gets a value indicating the original combined Path and PathBase
            /// </summary>
            public PathString OriginalPath { get; } = originalPath;

            public bool MatchesOriginalPath(HttpRequest request)
            {
                if (!request.PathBase.HasValue)
                {
                    return OriginalPath.Equals(request.Path, StringComparison.OrdinalIgnoreCase);
                }

                return OriginalPath.StartsWithSegments(
                           request.PathBase,
                           StringComparison.OrdinalIgnoreCase)
                    && OriginalPath.Value.AsSpan(request.PathBase.Value.Length)
                                   .Equals(request.Path.Value, StringComparison.OrdinalIgnoreCase);
            }
        }
#endif
    }
}
#endif
