// <copyright file="AzureFunctionsCommon.cs" company="Datadog">
// Unless explicitly stated otherwise all files in this repository are licensed under the Apache 2 License.
// This product includes software developed at Datadog (https://www.datadoghq.com/). Copyright 2017 Datadog, Inc.
// </copyright>

#if !NETFRAMEWORK

using System;
using System.Collections;
using System.Collections.Generic;
using System.Linq;
using Datadog.Trace.ClrProfiler.AutoInstrumentation.Azure.Shared;
using Datadog.Trace.ClrProfiler.AutoInstrumentation.Proxy;
using Datadog.Trace.ClrProfiler.CallTarget;
using Datadog.Trace.Configuration;
using Datadog.Trace.DuckTyping;
using Datadog.Trace.ExtensionMethods;
using Datadog.Trace.Logging;
using Datadog.Trace.PlatformHelpers;
using Datadog.Trace.Propagators;
using Datadog.Trace.Serverless;
using Datadog.Trace.SourceGenerators;
using Datadog.Trace.Tagging;
using Datadog.Trace.Vendors.Serilog.Events;

#nullable enable

namespace Datadog.Trace.ClrProfiler.AutoInstrumentation.Azure.Functions
{
    internal static class AzureFunctionsCommon
    {
        // Key used by the Azure Functions .NET Worker to store the ASP.NET Core HttpContext in FunctionContext.Items.
        // Defined in Microsoft.Azure.Functions.Worker.Extensions.Http.AspNetCore:
        //   https://github.com/Azure/azure-functions-dotnet-worker/blob/596a94ef97f458d68381678fec6d92585e80d83d/extensions/Worker.Extensions.Http.AspNetCore/src/Constants.cs#L14
        // Set by FunctionsHttpProxyingMiddleware:
        //   https://github.com/Azure/azure-functions-dotnet-worker/blob/596a94ef97f458d68381678fec6d92585e80d83d/extensions/Worker.Extensions.Http.AspNetCore/src/FunctionsMiddleware/FunctionsHttpProxyingMiddleware.cs#L124
        private const string HttpRequestContextKey = "HttpRequestContext";
        private const string SpanType = SpanTypes.Serverless;

        internal const string DurableOrchestrationTrigger = "DurableOrchestration";
        internal const string DurableActivityTrigger = "DurableActivity";
        internal const string DurableEntityTrigger = "DurableEntity";

        public const string IntegrationName = nameof(Configuration.IntegrationId.AzureFunctions);
        public const string OperationName = AzureFunctionsConstants.AzureFunctionName;
        public const string AzureApim = AzureFunctionsConstants.AzureApimName;
        public const string AzureFrontDoor = AzureFunctionsConstants.AzureFrontDoorName;
        public const IntegrationId IntegrationId = Configuration.IntegrationId.AzureFunctions;

        private static readonly IDatadogLogger Log = DatadogLogging.GetLoggerFor(typeof(AzureFunctionsCommon));

        public static CallTargetState OnFunctionExecutionBegin<TTarget, TFunction>(TTarget instance, TFunction instanceParam)
            where TFunction : IFunctionInstance
            => OnFunctionExecutionBegin(instance, instanceParam, AzureInfo.Instance, Tracer.Instance);

        [TestingAndPrivateOnly]
        internal static CallTargetState OnFunctionExecutionBegin<TTarget, TFunction>(TTarget instance, TFunction instanceParam, AzureInfo azureInfo, Tracer tracer)
            where TFunction : IFunctionInstance
        {
            if (!tracer.CurrentTraceSettings.Settings.IsIntegrationEnabled(IntegrationId))
            {
                return CallTargetState.GetDefault();
            }

            if (tracer.Settings.AzureAppServiceMetadata is { IsIsolatedFunctionsApp: true }
             && tracer.InternalActiveScope is null)
            {
                // in a "timer" trigger, or similar. Context won't be propagated to child, so no
                // need to create the scope etc.
                return CallTargetState.GetDefault();
            }

            var scope = CreateScope(tracer, instanceParam, azureInfo);
            return new CallTargetState(scope);
        }

        private static Scope? CreateScope<TFunction>(Tracer tracer, TFunction instanceParam, AzureInfo azureInfo)
            where TFunction : IFunctionInstance
        {
            var isContainerApps = azureInfo.IsAzureContainerApp;
            Scope? scope = null;

            try
            {
                var triggerType = "Unknown";
                var bindingSourceType = instanceParam.BindingSource.GetType();
                var bindingSourceFullName = bindingSourceType.FullName ?? string.Empty;

                switch (instanceParam.Reason)
                {
                    case AzureFunctionsExecutionReason.HostCall:
                        // The root span will be the AspNetCoreDiagnosticObserver
                        // This could be HttpTrigger or EventGridTrigger

                        // Default HttpTrigger binding source: Microsoft.Azure.WebJobs.Host.Executors.BindingSource
                        triggerType = "Http";

                        if (bindingSourceFullName.Contains("Newtonsoft.Json.Linq.JObject"))
                        {
                            // ex: Microsoft.Azure.WebJobs.Host.Triggers.TriggerBindingSource`1[[Newtonsoft.Json.Linq.JObject, Newtonsoft.Json, Version=12.0.0.0, Culture=neutral, PublicKeyToken=30ad4fe6b2a6aeed]]
                            triggerType = "EventGrid";
                        }

                        break;
                    case AzureFunctionsExecutionReason.AutomaticTrigger:
                        // This can apply to anything not triggered by HTTP or manually from the dashboard
                        // e.g., timer, queues ...
                        // Automatic is the catch all for any triggers we don't explicitly handle
                        triggerType = "Automatic";

                        if (bindingSourceFullName.Contains("Timer"))
                        {
                            // ex: Microsoft.Azure.WebJobs.Host.Triggers.TriggerBindingSource`1[[Microsoft.Azure.WebJobs.TimerInfo, Microsoft.Azure.WebJobs.Extensions, Version=4.0.3.0, Culture=neutral, PublicKeyToken=31bf3856ad364e35]]
                            triggerType = "Timer";
                        }
                        else if (bindingSourceFullName.Contains("ServiceBus"))
                        {
                            // ex: Microsoft.Azure.WebJobs.Host.Triggers.TriggerBindingSource`1[[Microsoft.Azure.WebJobs.ServiceBus.ServiceBusTriggerInput, Microsoft.Azure.WebJobs.ServiceBus, Version=4.3.0.0, Culture=neutral, PublicKeyToken=31bf3856ad364e35]]
                            triggerType = "ServiceBus";
                        }
                        else if (bindingSourceFullName.Contains("Blob"))
                        {
                            // ex: Microsoft.Azure.WebJobs.Host.Triggers.TriggerBindingSource`1[[Microsoft.Azure.Storage.Blob.ICloudBlob, Microsoft.Azure.Storage.Blob, Version=11.1.7.0, Culture=neutral, PublicKeyToken=31bf3856ad364e35]]
                            triggerType = "Blob";
                        }
                        else if (bindingSourceFullName.Contains("Microsoft.Azure.DocumentDB.Core"))
                        {
                            // ex: Microsoft.Azure.WebJobs.Host.Triggers.TriggerBindingSource`1[[System.Collections.Generic.IReadOnlyList`1[[Microsoft.Azure.Documents.Document, Microsoft.Azure.DocumentDB.Core, Version=2.13.1.0, Culture=neutral, PublicKeyToken=31bf3856ad364e35]], System.Private.CoreLib, Version=4.0.0.0, Culture=neutral, PublicKeyToken=7cec85d7bea7798e]]
                            triggerType = "Cosmos";
                        }

                        break;
                    case AzureFunctionsExecutionReason.Dashboard:
                        triggerType = "Dashboard";
                        break;
                }

                var functionName = instanceParam.FunctionDescriptor.ShortName;

                // Ignoring null because guaranteed running in AAS
                if (tracer.Settings.AzureAppServiceMetadata is { IsIsolatedFunctionsApp: true }
                 && tracer.InternalActiveScope is { } activeScope)
                {
                    // We don't want to create a new scope here when running isolated functions,
                    // otherwise it is essentially a duplicate of the span created inside the
                    // isolated app. We _do_ want to populate the "root" span here with the appropriate names
                    // and update it to be a "serverless" span.
                    if (GetFunctionMetadataTarget(activeScope) is { } targetSpan)
                    {
                        // The shortname is prefixed with "Functions.", so strip that off
                        var remoteFunctionName = functionName?.StartsWithOrdinal("Functions.") == true
                                                     ? functionName.Substring(10)
                                                     : functionName;
                        AzureFunctionsTags.SetRootSpanTags(
                            targetSpan.Tags,
                            isContainerApps,
                            shortName: remoteFunctionName,
                            fullName: targetSpan.Tags is AzureFunctionsTags t ? t.FullName : null, // can't get anything meaningful here, so leave it as-is
                            bindingSource: bindingSourceType.FullName,
                            triggerType: triggerType);
                        targetSpan.Type = SpanType;
                    }

                    return null;
                }

                if (tracer.InternalActiveScope == null)
                {
                    var tags = new AzureFunctionsTags(isContainerApps)
                    {
                        TriggerType = triggerType,
                        ShortName = functionName,
                        FullName = instanceParam.FunctionDescriptor.FullName,
                        BindingSource = bindingSourceType.FullName
                    };

                    // This is the root scope
                    tags.SetAnalyticsSampleRate(IntegrationId, tracer.CurrentTraceSettings.Settings, enabledWithGlobalSetting: false);
                    scope = tracer.StartActiveInternal(OperationName, tags: tags);
                }
                else
                {
                    scope = tracer.StartActiveInternal(OperationName);

                    // This span is created without tags, so when the root is an inferred proxy span
                    // the metadata has to be copied onto the proxy's nearest descendant instead -
                    // otherwise no span in the trace carries the Azure Functions identity. Only this
                    // branch needs the span type set here; in the branch above `scope` has no parent,
                    // so it is its own root and the unconditional write below already covers it.
                    if (GetFunctionMetadataTarget(scope) is { } targetSpan)
                    {
                        AzureFunctionsTags.SetRootSpanTags(
                            targetSpan.Tags,
                            isContainerApps,
                            shortName: functionName,
                            fullName: instanceParam.FunctionDescriptor.FullName,
                            bindingSource: bindingSourceType.FullName,
                            triggerType: triggerType);

                        targetSpan.Type = SpanType;
                    }
                }

                scope.Span.ResourceName = $"{triggerType} {functionName}";
                scope.Span.Type = SpanType;
                tracer.TracerManager.Telemetry.IntegrationGeneratedSpan(IntegrationId);
            }
            catch (Exception ex)
            {
                Log.Error(ex, "Error creating or populating scope.");
            }

            // always returns the scope, even if it's null because we couldn't create it,
            // or we couldn't populate it completely (some tags is better than no tags)
            return scope;
        }

        public static CallTargetState OnIsolatedFunctionBegin<T>(T functionContext)
            where T : IFunctionContext
            => OnIsolatedFunctionBegin(functionContext, triggerType: null, startTime: null);

        internal static CallTargetState OnIsolatedFunctionBegin<T>(T functionContext, string? triggerType, DateTimeOffset? startTime)
            where T : IFunctionContext
            => OnIsolatedFunctionBegin(functionContext, triggerType, startTime, AzureInfo.Instance, Tracer.Instance);

        [TestingAndPrivateOnly]
        internal static CallTargetState OnIsolatedFunctionBegin<T>(T functionContext, string? triggerType, DateTimeOffset? startTime, AzureInfo azureInfo, Tracer tracer)
            where T : IFunctionContext
        {
            if (!tracer.CurrentTraceSettings.Settings.IsIntegrationEnabled(IntegrationId))
            {
                return CallTargetState.GetDefault();
            }

            // Look up the aspnet_core.request scope once so we can both use it as parent
            // (in CreateIsolatedFunctionScope) and propagate exceptions onto it later
            // (in OnAsyncMethodEnd of the calling integration).
            var aspNetCoreScope = GetAspNetCoreScope(functionContext);

            var scope = CreateIsolatedFunctionScope(tracer, functionContext, aspNetCoreScope, triggerType, startTime, azureInfo);

            if (scope == null && aspNetCoreScope == null)
            {
                return CallTargetState.GetDefault();
            }

            return new CallTargetState(scope, state: aspNetCoreScope);
        }

        private static Scope? CreateIsolatedFunctionScope<T>(Tracer tracer, T functionContext, Scope? aspNetCoreScope, string? triggerType, DateTimeOffset? startTime, AzureInfo azureInfo)
            where T : IFunctionContext
        {
            var isContainerApps = azureInfo.IsAzureContainerApp;
            Scope? scope = null;

            try
            {
                // Try to work out which trigger type it is
                var detectTriggerType = triggerType is null;
                triggerType ??= "Unknown";
                PropagationContext extractedContext = default;

#pragma warning disable CS8605 // Unboxing a possibly null value. This is a lie, that only affects .NET Core 3.1
                foreach (DictionaryEntry entry in functionContext.FunctionDefinition.InputBindings)
#pragma warning restore CS8605 // Unboxing a possibly null value.
                {
                    if (!detectTriggerType)
                    {
                        break;
                    }

                    var binding = entry.Value.DuckCast<BindingMetadata>();
                    if (binding.Direction != BindingDirection.In || binding.BindingType is null)
                    {
                        continue;
                    }

                    var type = binding.BindingType;
                    if (type.Equals("orchestrationTrigger", StringComparison.OrdinalIgnoreCase))
                    {
                        // FunctionsOrchestrator.RunAsync owns orchestration spans because only it exposes IsReplaying.
                        return null;
                    }

                    triggerType = type switch
                    {
                        _ when type.Equals("httpTrigger", StringComparison.OrdinalIgnoreCase) => "Http",             // Microsoft.Azure.Functions.Worker.Extensions.Http
                        _ when type.Equals("timerTrigger", StringComparison.OrdinalIgnoreCase) => "Timer",           // Microsoft.Azure.Functions.Worker.Extensions.Timer
                        _ when type.Equals("serviceBusTrigger", StringComparison.OrdinalIgnoreCase) => "ServiceBus", // Microsoft.Azure.Functions.Worker.Extensions.ServiceBus
                        _ when type.Equals("queue", StringComparison.OrdinalIgnoreCase) => "Queue",                  // Microsoft.Azure.Functions.Worker.Extensions.Queues
                        _ when type.StartsWith("blob", StringComparison.OrdinalIgnoreCase) => "Blob",                // Microsoft.Azure.Functions.Worker.Extensions.Storage.Blobs
                        _ when type.StartsWith("eventHub", StringComparison.OrdinalIgnoreCase) => "EventHub",        // Microsoft.Azure.Functions.Worker.Extensions.EventHubs
                        _ when type.StartsWith("cosmosDb", StringComparison.OrdinalIgnoreCase) => "Cosmos",          // Microsoft.Azure.Functions.Worker.Extensions.CosmosDB
                        _ when type.StartsWith("eventGrid", StringComparison.OrdinalIgnoreCase) => "EventGrid",      // Microsoft.Azure.Functions.Worker.Extensions.EventGrid.CosmosDB
                        _ when type.Equals("activityTrigger", StringComparison.OrdinalIgnoreCase) => DurableActivityTrigger,
                        _ when type.Equals("entityTrigger", StringComparison.OrdinalIgnoreCase) => DurableEntityTrigger,
                        _ => "Automatic",                                                                            // Automatic is the catch all for any triggers we don't explicitly handle
                    };

                    switch (triggerType)
                    {
                        case "Http":
                        {
                            // Detect ASP.NET Core integration by checking for HttpContext in FunctionContext.Items.
                            // In ASP.NET Core mode, HTTP requests are proxied directly (not via gRPC).
                            // The headers in the gRPC message are STALE (contain host's root span context).
                            // The key "HttpRequestContext" is set by FunctionsHttpProxyingMiddleware in the worker.
                            // Only skip gRPC extraction when we successfully retrieved the ASP.NET Core scope bridge,
                            // otherwise fall back to the (stale) gRPC headers to at least keep the spans in the same trace.
                            var isAspNetCoreIntegration = functionContext.Items?.ContainsKey(HttpRequestContextKey) == true;

                            if (isAspNetCoreIntegration && aspNetCoreScope is not null)
                            {
                                // Skip gRPC header extraction in HTTP proxying mode. We already have the
                                // ASP.NET Core scope from the HttpContext.Items bridge and will use it as
                                // the parent below.
                                Log.Debug("Skipping header extraction - HTTP trigger with ASP.NET Core integration detected (HTTP proxying mode)");
                            }
                            else
                            {
                                // Fall back to gRPC message extraction when not using ASP.NET Core integration,
                                // or when proxying is detected but the ASP.NET Core scope bridge is unavailable.
                                extractedContext = ExtractPropagatedContextFromHttp(functionContext, entry.Key as string).MergeBaggageInto(Baggage.Current);

                                if (isAspNetCoreIntegration)
                                {
                                    // ASP.NET Core integration detected but the scope bridge was not available
                                    // (GetAspNetCoreScope returned null). Fall back to gRPC headers: the parent
                                    // will be the host's root span (wrong, but keeps the spans in the same trace).
                                    Log.Debug("HTTP trigger detected ASP.NET Core integration, but no active scope was found. Falling back to gRPC header extraction for trace correlation.");
                                }
                                else
                                {
                                    Log.Debug("Extracted trace context from gRPC message (non-ASP.NET Core mode)");
                                }
                            }

                            break;
                        }

                        case "ServiceBus" when tracer.CurrentTraceSettings.Settings.IsIntegrationEnabled(IntegrationId.AzureServiceBus):
                            extractedContext = ExtractPropagatedContextFromMessaging(functionContext, "UserProperties", "UserPropertiesArray").MergeBaggageInto(Baggage.Current);
                            break;

                        case "EventHub" when tracer.CurrentTraceSettings.Settings.IsIntegrationEnabled(IntegrationId.AzureEventHubs):
                            extractedContext = ExtractPropagatedContextFromMessaging(functionContext, "Properties", "PropertiesArray").MergeBaggageInto(Baggage.Current);
                            break;

                        case "EventGrid" when tracer.CurrentTraceSettings.Settings.IsIntegrationEnabled(IntegrationId.AzureEventGrid):
                        {
                            extractedContext = EventGridFunctionsCommon.CreateReceiveSpanContext(tracer, functionContext, entry.Key as string, Baggage.Current);
                            break;
                        }
                    }

                    break;
                }

                if (triggerType is DurableOrchestrationTrigger or DurableActivityTrigger or DurableEntityTrigger)
                {
                    extractedContext = AzureFunctionsDurablePropagation.ExtractPropagatedContext(functionContext);
                }

                // Read these once into locals: they are needed both for the tags object and for
                // the resource name, and FunctionDefinition is a struct we would otherwise re-read.
                var shortName = functionContext.FunctionDefinition.Name;
                var fullName = functionContext.FunctionDefinition.EntryPoint;

                var tags = new AzureFunctionsTags(isContainerApps)
                {
                    TriggerType = triggerType,
                    ShortName = shortName,
                    FullName = fullName,
                };

                // Use the supplied aspnet_core.request scope (from HttpContext.Items bridge)
                // if available, otherwise fall back to the existing local active scope.
                var activeScope = tracer.InternalActiveScope;

                // Check if the ASP.NET Core scope is already active
                if (aspNetCoreScope != null && activeScope == aspNetCoreScope)
                {
                    // The ASP.NET Core span is already active - don't create a new span,
                    // just update the existing span's tags to make it a "serverless" span.
                    // Don't assign to `scope`: the ASP.NET Core middleware owns this scope's
                    // lifetime, and returning it here would cause OnAsyncMethodEnd to dispose it.
                    // This branch creates no span at all, so skipping the write entirely when an
                    // inferred proxy span is the root would drop the function identity from the
                    // whole trace - GetFunctionMetadataTarget moves it onto the ASP.NET Core span
                    // instead, and returns the root unchanged when there is no proxy.
                    if (GetFunctionMetadataTarget(activeScope) is { } targetSpan)
                    {
                        AzureFunctionsTags.SetRootSpanTags(
                            targetSpan.Tags,
                            isContainerApps,
                            shortName: shortName,
                            fullName: fullName,
                            bindingSource: targetSpan.Tags is AzureFunctionsTags t ? t.BindingSource : null,
                            triggerType: triggerType);

                        targetSpan.Type = SpanType; // "serverless"
                        targetSpan.ResourceName = $"{triggerType} {shortName}";
                    }
                }
                else
                {
                    // Create a new span with the appropriate parent context from:
                    // 1. Extracted from propagation headers (gRPC message from the host process).
                    // 2. ASP.NET Core scope (if available but not active - shouldn't happen).
                    // 3. Existing local span (fallback).
                    ISpanContext? parentSpanContext = extractedContext.SpanContext;
                    if (parentSpanContext is null && extractedContext.Links is not null)
                    {
                        parentSpanContext = SpanContext.None;
                    }

                    parentSpanContext ??= aspNetCoreScope?.Span.Context ?? activeScope?.Span.Context;

                    scope = tracer.StartActiveInternal(OperationName, parent: parentSpanContext, startTime: startTime, tags: tags, links: extractedContext.Links);
                    var span = scope.Span;
                    var rootSpan = scope.Root.Span;

                    if (ReferenceEquals(span, rootSpan))
                    {
                        // this is the local root span
                        tags.SetAnalyticsSampleRate(IntegrationId, tracer.CurrentTraceSettings.Settings, enabledWithGlobalSetting: false);
                    }
                    else
                    {
                        // this is NOT the local root span, so copy some tags to the root span -
                        // or, when the root is an inferred proxy span we must not overwrite, to
                        // the proxy's nearest descendant on this chain.
                        if (GetFunctionMetadataTarget(scope) is { } targetSpan)
                        {
                            AzureFunctionsTags.SetRootSpanTags(
                                targetSpan.Tags,
                                isContainerApps,
                                shortName: shortName,
                                fullName: fullName,
                                bindingSource: targetSpan.Tags is AzureFunctionsTags t ? t.BindingSource : null,
                                triggerType: triggerType);

                            targetSpan.Type = SpanType; // "serverless"
                        }
                    }

                    span.ResourceName = $"{triggerType} {shortName}";
                    span.Type = SpanType;
                }

                tracer.TracerManager.Telemetry.IntegrationGeneratedSpan(IntegrationId);
            }
            catch (Exception ex)
            {
                Log.Error(ex, "Error creating or populating scope.");
            }

            // always returns the scope, even if it's null because we couldn't create it,
            // or we couldn't populate it completely (some tags is better than no tags)
            return scope;
        }

        /// <summary>
        /// Gets the span that the Azure Functions "serverless" metadata (tags, span type, resource
        /// name) should be written to, starting from <paramref name="scope"/>.
        /// </summary>
        /// <remarks>
        /// Normally this is the local root span. When an inferred proxy span is the root we must not
        /// overwrite it, because it represents the proxy rather than the function - but the function
        /// metadata still has to land somewhere, so we walk up to the proxy's nearest descendant on
        /// this scope's chain instead, and return null only when the scope's own span is that proxy
        /// span. Without a proxy the walk reaches the chain root, so the non-proxy behaviour is
        /// unchanged.
        /// <para>
        /// azure.frontdoor and azure.apim are treated identically. Previously the write was skipped
        /// outright for a proxy root, which left no span in the trace carrying the Azure Functions
        /// identity; relocating it fixes that for both. aws.apigateway is not listed because it
        /// cannot front an Azure Function - but note that an unlisted operation name falls through
        /// to the root, so a proxy added to <see cref="InferredProxySpanHelper"/> must be added here
        /// too or its root span will be overwritten.
        /// </para>
        /// </remarks>
        private static TraceSpan? GetFunctionMetadataTarget(Scope scope)
        {
            var rootSpan = scope.Root.Span;
            var rootOperationName = rootSpan.OperationName;

            if (rootOperationName != AzureFrontDoor && rootOperationName != AzureApim)
            {
                return rootSpan;
            }

            if (ReferenceEquals(rootSpan, scope.Span))
            {
                // The proxy span itself is the only candidate, so there is nothing safe to write to.
                return null;
            }

            var candidate = scope;

            while (candidate.Parent is { } parent && !ReferenceEquals(parent.Span, rootSpan))
            {
                candidate = parent;
            }

            return candidate.Span;
        }

        private static Scope? GetAspNetCoreScope<T>(T functionContext)
            where T : IFunctionContext
        {
            // Try to retrieve the aspnet_core.request scope via the HttpContext.Items bridge.
            // This is needed because AsyncLocal context doesn't reliably flow between the worker's
            // ASP.NET Core pipeline and the Azure Functions worker middleware pipeline.
            Scope? parentScope = null;

            try
            {
                if (functionContext.Items is not null &&
                    functionContext.Items.TryGetValue(HttpRequestContextKey, out var httpContextObj) &&
                    httpContextObj is not null &&
                    httpContextObj.TryDuckCast<IHttpContextItems>(out var httpContext) &&
                    httpContext is not null &&
                    httpContext.Items.TryGetValue(AspNetCoreHttpRequestHandler.HttpContextActiveScopeKey, out var scopeObj) &&
                    scopeObj is Scope aspNetCoreScope)
                {
                    parentScope = aspNetCoreScope;

                    if (Log.IsEnabled(LogEventLevel.Debug))
                    {
                        var spanContext = parentScope.Span.Context;

                        Log.Debug(
                            "Azure Functions: retrieved AspNetCore scope from HttpContext.Items {TraceId}-{SpanId}",
                            spanContext.RawTraceId,
                            spanContext.RawSpanId);
                    }
                }
                else
                {
                    Log.Debug("Azure Functions: could not retrieve AspNetCore scope from HttpContext.Items");
                }
            }
            catch (Exception ex)
            {
                Log.Error(ex, "Azure Functions: error retrieving AspNetCore scope from HttpContext.Items");
            }

            return parentScope;
        }

        /// <summary>
        /// Propagates an exception thrown by an isolated worker user function onto the
        /// aspnet_core.request span. The exception is caught internally by the worker's
        /// FunctionExecutionMiddleware, so the ASP.NET Core diagnostic observer never sees it
        /// and the worker's HttpContext.Response.StatusCode remains at the default 200. Mirror
        /// what AspNetCoreHttpRequestHandler.HandleAspNetCoreException does, without the AppSec
        /// side effects (which already ran when the request entered ASP.NET Core).
        /// </summary>
        public static void SetExceptionOnAspNetCoreScope(Scope aspNetCoreScope, Exception exception, Tracer tracer)
        {
            try
            {
                var span = aspNetCoreScope.Span;
                var settings = tracer.CurrentTraceSettings.Settings;

                if (!span.HasHttpStatusCode())
                {
                    span.SetHttpStatusCode(statusCode: 500, isServer: true, settings);
                }

                span.SetException(exception);
            }
            catch (Exception ex)
            {
                Log.Error(ex, "Azure Functions: error propagating user function exception to AspNetCore scope");
            }
        }

        private static PropagationContext ExtractPropagatedContextFromHttp<T>(T functionContext, string? bindingName)
            where T : IFunctionContext
        {
            // Need to try and grab the headers from the context
            // Unfortunately, the parsed object isn't available yet, so we grab it
            // directly from the grpc call instead. This is... interesting. It
            // is effectively doing the equivalent of context.GetHttpRequestDataAsync() which is
            // the suggested approach in the docs.
            if (functionContext.Features is null || string.IsNullOrEmpty(bindingName))
            {
                return default;
            }

            try
            {
                var bindingsFeature = FunctionBindingsCommon.GetBindingsFeature(functionContext);
                if (bindingsFeature is null)
                {
                    return default;
                }

                if (bindingsFeature.Value.InputData is null
                 || !bindingsFeature.Value.InputData.TryGetValue(bindingName!, out var requestDataObject)
                 || requestDataObject is null)
                {
                    return default;
                }

                if (!requestDataObject.TryDuckCast<HttpRequestDataStruct>(out var httpRequest))
                {
                    return default;
                }

                return Tracer.Instance.TracerManager.SpanContextPropagator.Extract(new HttpHeadersCollection(httpRequest.Headers));
            }
            catch (Exception ex)
            {
                Log.Error(ex, "Error extracting propagated HTTP context from Http binding");
                return default;
            }
        }

        internal static PropagationContext ExtractPropagatedContextFromMessaging<T>(T context, string singlePropertyKey, string batchPropertyKey)
            where T : IFunctionContext
        {
            try
            {
                var bindingsFeature = FunctionBindingsCommon.GetBindingsFeature(context);
                if (bindingsFeature == null)
                {
                    return default;
                }

                var triggerMetadata = bindingsFeature.Value.TriggerMetadata;
                var extractedContexts = new List<PropagationContext>();

                // Extract from single message properties
                if (triggerMetadata?.TryGetValue(singlePropertyKey, out var singlePropsObj) == true &&
                    FunctionBindingsCommon.TryParseJson<Dictionary<string, object>>(singlePropsObj, out var singleProps))
                {
                    var singleContext = Shared.AzureMessagingCommon.ExtractContext(singleProps);
                    if (singleContext.SpanContext != null)
                    {
                        extractedContexts.Add(singleContext);
                    }
                }

                // Extract from batch properties array
                if (triggerMetadata?.TryGetValue(batchPropertyKey, out var arrayPropsObj) == true &&
                    FunctionBindingsCommon.TryParseJson<Dictionary<string, object>[]>(arrayPropsObj, out var propsArray))
                {
                    foreach (var props in propsArray)
                    {
                        var batchContext = Shared.AzureMessagingCommon.ExtractContext(props);
                        if (batchContext.SpanContext != null)
                        {
                            extractedContexts.Add(batchContext);
                        }
                    }
                }

                if (extractedContexts.Count == 0)
                {
                    return default;
                }

                bool areAllTheSame = extractedContexts.Count == 1 ||
                                     (extractedContexts.Count > 1 && AreAllSpanContextsIdentical(extractedContexts));

                if (!areAllTheSame)
                {
                    Log.Warning("Multiple different contexts found in messages. Using first context for parentship.");
                }

                return extractedContexts[0];
            }
            catch (Exception ex)
            {
                Log.Error(ex, "Error extracting propagated context from messaging binding");
                return default;
            }
        }

        // Checks if all SpanContexts are identical (ignores baggage)
        private static bool AreAllSpanContextsIdentical(List<PropagationContext> contexts)
        {
            if (contexts.Count <= 1)
            {
                return true;
            }

            var first = contexts[0].SpanContext;
            return contexts.All(ctx =>
                ctx.SpanContext != null &&
                ctx.SpanContext.TraceId128 == first!.TraceId128 &&
                ctx.SpanContext.SpanId == first.SpanId);
        }
    }
}

#endif
