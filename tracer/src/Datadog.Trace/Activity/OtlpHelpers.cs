// <copyright file="OtlpHelpers.cs" company="Datadog">
// Unless explicitly stated otherwise all files in this repository are licensed under the Apache 2 License.
// This product includes software developed at Datadog (https://www.datadoghq.com/). Copyright 2017 Datadog, Inc.
// </copyright>

#nullable enable

using System;
using System.Collections;
using System.Collections.Generic;
using System.Globalization;
using Datadog.Trace.Activity.DuckTypes;
using Datadog.Trace.Activity.Helpers;
using Datadog.Trace.DuckTyping;
using Datadog.Trace.Logging;
using Datadog.Trace.OpenTelemetry.Traces;
using Datadog.Trace.Propagators;
using Datadog.Trace.Tagging;
using Datadog.Trace.Util;
using Datadog.Trace.Util.Json;
using Datadog.Trace.Vendors.Newtonsoft.Json;
using Datadog.Trace.Vendors.Newtonsoft.Json.Linq;

namespace Datadog.Trace.Activity
{
    internal static class OtlpHelpers
    {
        // see https://github.com/open-telemetry/opentelemetry-dotnet/blob/2916b2de80522d4b1cafe353b3fda3fd629ddb00/src/OpenTelemetry.Api/Internal/SemanticConventions.cs#LL109C25-L109C25
        internal const string OpenTelemetryException = "exception";
        internal const string OpenTelemetryErrorType = "exception.type";
        internal const string OpenTelemetryErrorMsg = "exception.message";
        internal const string OpenTelemetryErrorStack = "exception.stacktrace";

        private static readonly IDatadogLogger Log = DatadogLogging.GetLoggerFor(typeof(OtlpHelpers));

        internal static void UpdateSpanFromActivity<TInner>(TInner activity, Span span, in ActivityStatus status, bool openTelemetrySemanticsEnabled)
            where TInner : IActivity5
        {
            AgentConvertSpan(activity, span, in status, openTelemetrySemanticsEnabled);
        }

        /// <summary>
        /// Legacy counterpart of <see cref="UpdateSpanFromActivity{TInner}"/> for DiagnosticSource [4.0.4, 5.0),
        /// whose Activity has no Kind, Source, DisplayName, TagObjects, Events, Links or Status.
        /// </summary>
        internal static void UpdateSpanFromLegacyActivity<TInner>(TInner activity, Span span, bool openTelemetrySemanticsEnabled)
            where TInner : IActivity
        {
            AgentConvertLegacySpan(activity, span, openTelemetrySemanticsEnabled);
        }

        // See trace agent func convertSpan: https://github.com/DataDog/datadog-agent/blob/67c353cff1a6a275d7ce40059aad30fc6a3a0bc1/pkg/trace/api/otlp.go#L459
        private static void AgentConvertSpan<TInner>(TInner activity, Span span, in ActivityStatus status, bool openTelemetrySemanticsEnabled)
            where TInner : IActivity5
        {
            if (BeginConversion(activity, span, openTelemetrySemanticsEnabled) is not { } tags)
            {
                return;
            }

            // TODO: Add resources to spans
            // OpenTelemetry SDK resources are added to the span attributes by the configured exporter when OpenTelemetry.BaseExporter<T>.Export is called (e.g. OpenTelemetry.Exporter.ConsoleActivityExporter.Export)
            // **** Note: The exporter has a ParentProvider field that is populated with the TracerProviderSdk when everything is initially built, so this is technically per instance
            // **** To reliably get this, we might consider addding a Processor to the TracerProviderBuilder, though not sure where to invoke it
            // - service.instance.id
            // - service.name
            // - service.namespace
            // - service.version

            // Copy over tags from Activity to the Datadog Span
            // Activity can hold tags whose value have type object? starting with .NET 5, which maps to IActivity5
            // We use the ActivityTagsHelper instead of enumerating the collections directly to avoid allocating
            if (activity.HasTagObjects())
            {
                var state = new OtelTagsEnumerationState(span, openTelemetrySemanticsEnabled);
                ActivityEnumerationHelper.EnumerateTagObjects(activity, ref state, static (ref s, kvp) =>
                {
                    OtlpHelpers.SetTagObject(s.Span, kvp.Key, kvp.Value, remapOtelKeys: !s.OpenTelemetrySemanticsEnabled);
                    return true;
                });
            }

            ApplyServiceVersionFixup(span);

            // Additional Datadog policy: Set tag "span.kind"
            // Since the ActivityKind can only be one of a fixed set of values, always set the tag as prescribed by Datadog practices
            // even though the tag is not present on normal OTLP spans
            // Note that the "span.kind" is used to help craft an OperationName for the span (if present)
            tags.SpanKind = GetSpanKind(activity.Kind);

            ApplyOperationNameFallback(span, tags);

            // TODO: Add container tags from attributes if the tag isn't already in the span

            ApplyEnvironmentFixup(span);

            // TODO: The .NET OTLP exporter doesn't currently add tracestate, but the DD agent will set it as tag "w3c.tracestate" if detected
            // For now, we can keep this unimplemented so the resulting span matches the .NET OTLP exporter
            // span.SetTag("w3c.tracestate", activity.TraceStateString);

            // Add the library name and library version
            if (!openTelemetrySemanticsEnabled)
            {
                // For .NET Activity .NET 5+ the Source.Name is only set via ActivitySource.StartActivity
                // and not when an Activity object is created manually and having .Start() called on it
                // Read Source once, as each read copies the underlying ActivitySource again
                var source = activity.Source;
                if (!StringUtil.IsNullOrEmpty(source.Name))
                {
                    tags.OtelLibraryName = source.Name;
                }

                if (!StringUtil.IsNullOrEmpty(source.Version))
                {
                    tags.OtelLibraryVersion = source.Version;
                }
            }

            ApplyOtelStatusCode(tags, in status);

            // Set OTEL status description
            // Map the OTEL status to error tags
            // See trace agent func status2Error: https://github.com/DataDog/datadog-agent/blob/67c353cff1a6a275d7ce40059aad30fc6a3a0bc1/pkg/trace/api/otlp.go#L583
            if (status.Code == ActivityStatusCode.Error)
            {
                if (openTelemetrySemanticsEnabled)
                {
                    span.SetStatus(Status.Error, status.Description);
                }
                else
                {
                    AgentStatus2ErrorFromStatus(activity, span, status.Description);
                }
            }
            else if (string.Equals(tags.OtelStatusCode, "STATUS_CODE_ERROR", StringComparison.Ordinal))
            {
                if (openTelemetrySemanticsEnabled)
                {
                    SetErrorFromStatusDescriptionTag(span);
                }
                else
                {
                    AgentStatus2ErrorActivity5(activity, span);
                }
            }
            else if (string.Equals(tags.OtelStatusCode, "STATUS_CODE_OK", StringComparison.Ordinal))
            {
                span.SetStatus(Status.Ok);
            }

            ApplyServiceNameFallback(span);

            // Update Resource with a reasonable default
            if (span.ResourceName is null)
            {
                // TODO: Implement resourceFromTags
                // See: https://github.com/DataDog/datadog-agent/blob/67c353cff1a6a275d7ce40059aad30fc6a3a0bc1/pkg/trace/api/otlp.go#L555

                // Fallback: Use the information provided by Activity
                span.ResourceName = activity.DisplayName;
            }

            // Update Type with a reasonable default
            if (string.IsNullOrWhiteSpace(span.Type))
            {
                span.Type = AgentSpanKind2Type(activity.Kind, span);
            }

            // extract any ActivityLinks and ActivityEvents
            ExtractActivityLinks(span, activity);
            ExtractActivityEvents(span, activity);
        }

        // Legacy counterpart of AgentConvertSpan above, for DiagnosticSource [4.0.4, 5.0) - see UpdateSpanFromLegacyActivity.
        private static void AgentConvertLegacySpan<TInner>(TInner activity, Span span, bool openTelemetrySemanticsEnabled)
            where TInner : IActivity
        {
            if (BeginConversion(activity, span, openTelemetrySemanticsEnabled) is not { } tags)
            {
                return;
            }

            // Copy over tags from Activity to the Datadog Span
            // For runtimes older than .NET 5, Activity can only hold tags whose values have type string
            // We use the ActivityTagsHelper instead of enumerating the collections directly to avoid allocating
            if (activity.HasTags())
            {
                var state = new OtelTagsEnumerationState(span, openTelemetrySemanticsEnabled);
                ActivityEnumerationHelper.EnumerateTags(activity, ref state, static (ref s, kvp) =>
                {
                    OtlpHelpers.SetTagObject(s.Span, kvp.Key, kvp.Value, remapOtelKeys: !s.OpenTelemetrySemanticsEnabled);
                    return true;
                });
            }

            ApplyServiceVersionFixup(span);

            // Note: no "span.kind" tag here - legacy activities have no ActivityKind concept, so
            // tags.SpanKind is left unset and span.Type falls back to SpanTypes.Custom below.

            ApplyOperationNameFallback(span, tags);

            ApplyEnvironmentFixup(span);

            ApplyOtelStatusCode(tags, default);

            // Set OTEL status description
            // Map the OTEL status to error tags. Legacy activities have no Status/StatusDescription,
            // so only the short-form "otel.status_code" tag (set by the OTel API directly) can drive this.
            // See trace agent func status2Error: https://github.com/DataDog/datadog-agent/blob/67c353cff1a6a275d7ce40059aad30fc6a3a0bc1/pkg/trace/api/otlp.go#L583
            if (string.Equals(tags.OtelStatusCode, "STATUS_CODE_ERROR", StringComparison.Ordinal))
            {
                if (openTelemetrySemanticsEnabled)
                {
                    SetErrorFromStatusDescriptionTag(span);
                }
                else
                {
                    AgentStatus2ErrorBasic(activity, span);
                }
            }
            else if (string.Equals(tags.OtelStatusCode, "STATUS_CODE_OK", StringComparison.Ordinal))
            {
                span.SetStatus(Status.Ok);
            }

            ApplyServiceNameFallback(span);

            // Update Resource with a reasonable default
            if (span.ResourceName is null)
            {
                // Fallback: Use the information provided by Activity
                span.ResourceName = activity.OperationName;
            }

            // Update Type with a reasonable default
            if (string.IsNullOrWhiteSpace(span.Type))
            {
                span.Type = SpanTypes.Custom;
            }
        }

        // Shared start of both conversions. Returns null if the span was not created with OTel tags.
        private static OpenTelemetryTags? BeginConversion<TInner>(TInner activity, Span span, bool openTelemetrySemanticsEnabled)
            where TInner : IActivity
        {
            // This code path _should_ only be called from places where the span being closed was created with OTel tags
            // By predicating on that, we can make some performance optimizations and assumptions
            if (span.Tags is not OpenTelemetryTags tags)
            {
                Log.Error("Span converted in OtlpHelpers was unexpectedly of type {TagsType} instead of OpenTelemetryTags. Span tagging may be incorrect.", span.Tags.GetType());
                return null;
            }

            span.ResourceName = null; // Reset the resource name, it will be repopulated via the Datadog trace agent logic
            span.OperationName = null; // Reset the operation name, it will be repopulated

            if (!openTelemetrySemanticsEnabled)
            {
                tags.OtelTraceId = activity.TraceId;
            }

            return tags;
        }

        // OTel semantics: status description comes straight from the otel.status_description tag
        private static void SetErrorFromStatusDescriptionTag(Span span)
        {
            span.SetStatus(Status.Error, span.GetTag("otel.status_description"));
        }

        // Fixup "version" tag
        private static void ApplyServiceVersionFixup(Span span)
        {
            var traceContext = span.Context.TraceContext;
            if (traceContext is not null
             && string.IsNullOrEmpty(traceContext.ServiceVersion)
             && span.GetTag("service.version") is { Length: > 0 } otelServiceVersion)
            {
                traceContext.ServiceVersion = otelServiceVersion;
            }
        }

        // Later: Support config 'span_name_as_resource_name'
        // Later: Support config 'span_name_remappings'
        private static void ApplyOperationNameFallback(Span span, OpenTelemetryTags tags)
        {
            if (string.IsNullOrEmpty(span.OperationName))
            {
                span.OperationName = OperationNameMapper.GetOperationName(tags);
            }
        }

        // Fixup "env" tag
        private static void ApplyEnvironmentFixup(Span span)
        {
            var traceContext = span.Context.TraceContext;
            if (traceContext is not null
             && traceContext.Environment is null
             && (span.GetTag("deployment.environment.name") ?? span.GetTag("deployment.environment")) is { Length: > 0 } otelServiceEnv)
            {
                traceContext.Environment = otelServiceEnv;
            }
        }

        // Set OTEL status code
        // Also handles short-form tag values ("OK"/"ERROR"/"UNSET") originally set by the OTel API
        // (we don't remap these values when when OTel Semantics are enabled)
        private static void ApplyOtelStatusCode(OpenTelemetryTags tags, in ActivityStatus status)
        {
            if (tags.OtelStatusCode is null)
            {
                tags.OtelStatusCode = status.Code switch
                {
                    ActivityStatusCode.Unset => "STATUS_CODE_UNSET",
                    ActivityStatusCode.Ok => "STATUS_CODE_OK",
                    ActivityStatusCode.Error => "STATUS_CODE_ERROR",
                    _ => "STATUS_CODE_UNSET"
                };
            }
            else
            {
                tags.OtelStatusCode = tags.OtelStatusCode switch
                {
                    null => "STATUS_CODE_UNSET",
                    "OK" => "STATUS_CODE_OK",
                    "ERROR" => "STATUS_CODE_ERROR",
                    "UNSET" => "STATUS_CODE_UNSET",
                    string s => s,
                };
            }
        }

        // Update Service with a reasonable default
        private static void ApplyServiceNameFallback(Span span)
        {
            if (span.ServiceName is null)
            {
                span.SetService(
                    span.GetTag("peer.service") switch
                    {
                        string peerService when !string.IsNullOrEmpty(peerService) => peerService,
                        _ => "OTLPResourceNoServiceName",
                    },
                    source: null);
            }
        }

        private static void ExtractActivityLinks<TInner>(Span span, TInner activity5)
            where TInner : IActivity5
        {
            // The underlying storage when there are no link is an empty array, so bail out in this scenario,
            // to avoid the allocations from boxing the enumerator
            if (!activity5.HasLinks())
            {
                return;
            }

            foreach (var link in activity5.Links)
            {
                if (!link.TryDuckCast<IActivityLink>(out var duckLink)
                 || duckLink.Context.TraceId.TraceId is null
                 || duckLink.Context.SpanId.SpanId is null)
                {
                    continue;
                }

                var parsedTraceId = HexString.TryParseTraceId(duckLink.Context.TraceId.TraceId, out var newActivityTraceId);
                var parsedSpanId = HexString.TryParseUInt64(duckLink.Context.SpanId.SpanId, out var newActivitySpanId);

                if (!parsedTraceId || !parsedSpanId)
                {
                    continue;
                }

                var traceParentSample = duckLink.Context.TraceFlags > 0;
                var traceState = W3CTraceContextPropagator.ParseTraceState(duckLink.Context.TraceState);
                var traceTags = TagPropagation.ParseHeader(traceState.PropagatedTags);
                var samplingPriority = traceParentSample switch
                {
                    true when traceState.SamplingPriority != null && SamplingPriorityValues.IsKeep(traceState.SamplingPriority.Value) => traceState.SamplingPriority.Value,
                    true => SamplingPriorityValues.AutoKeep,
                    false when traceState.SamplingPriority != null && SamplingPriorityValues.IsDrop(traceState.SamplingPriority.Value) => traceState.SamplingPriority.Value,
                    false => SamplingPriorityValues.AutoReject
                };

                if (traceParentSample && SamplingPriorityValues.IsDrop(samplingPriority))
                {
                    traceTags.SetTag(Tags.Propagated.DecisionMaker, "-0");
                }
                else if (!traceParentSample && SamplingPriorityValues.IsKeep(samplingPriority))
                {
                    traceTags.RemoveTag(Tags.Propagated.DecisionMaker);
                }

                var spanContext = new SpanContext(
                    newActivityTraceId,
                    newActivitySpanId,
                    samplingPriority: samplingPriority,
                    serviceName: null,
                    origin: traceState.Origin,
                    isRemote: duckLink.Context.IsRemote);

                spanContext.AdditionalW3CTraceState = traceState.AdditionalValues;
                spanContext.LastParentId = traceState.LastParent;
                spanContext.PropagatedTags = traceTags;

                List<KeyValuePair<string, string>>? attributes = null;
                if (duckLink.Tags is not null)
                {
                    foreach (var kvp in duckLink.Tags)
                    {
                        if (!string.IsNullOrEmpty(kvp.Key)
                         && IsAllowedAttributeType(kvp.Value))
                        {
                            if (kvp.Value is Array array)
                            {
                                int index = 0;
                                foreach (var item in array)
                                {
                                    if (item?.ToString() is { } value)
                                    {
                                        attributes ??= new();
                                        attributes.Add(new($"{kvp.Key}.{IntStringCache.ToInvariantString(index)}", value));
                                        index++;
                                    }
                                }
                            }
                            else if (kvp.Value?.ToString() is { } kvpValue)
                            {
                                attributes ??= new();
                                attributes.Add(new(kvp.Key, kvpValue));
                            }
                        }
                    }
                }

                span.AddLink(new SpanLink(spanContext, attributes));
            }
        }

        private static void ExtractActivityEvents<TInner>(Span span, TInner activity5)
            where TInner : IActivity5
        {
            // The underlying storage when there are no link is an empty array, so bail out in this scenario,
            // to avoid the allocations from boxing the enumerator
            if (!activity5.HasEvents())
            {
                return;
            }

            foreach (var activityEvent in activity5.Events)
            {
                if (!activityEvent.TryDuckCast<ActivityEvent>(out var duckEvent))
                {
                    continue;
                }

                List<KeyValuePair<string, object>>? eventAttributes = null;
                foreach (var kvp in duckEvent.Tags)
                {
                    if (!string.IsNullOrEmpty(kvp.Key) && kvp.Value is not null)
                    {
                        eventAttributes ??= new();
                        eventAttributes.Add(new(kvp.Key, kvp.Value));
                    }
                }

                span.AddEvent(new SpanEvent(duckEvent.Name, duckEvent.Timestamp, eventAttributes));
            }
        }

        internal static string GetSpanKind(ActivityKind activityKind) =>
            activityKind switch
            {
                ActivityKind.Server => SpanKinds.Server,
                ActivityKind.Client => SpanKinds.Client,
                ActivityKind.Producer => SpanKinds.Producer,
                ActivityKind.Consumer => SpanKinds.Consumer,
                _ => SpanKinds.Internal,
            };

        /// <summary>
        /// Add the provided Otel <paramref name="key"/> and <paramref name="value"/> on the <paramref name="span"/>.
        /// Depending on the <paramref name="key"/>, this may set a metric, a tag, a tag with a different value
        /// (such as <see cref="Tags.HttpStatusCode"/>, or it may set a standard property such as <see cref="Span.OperationName"/>
        /// </summary>
        /// <param name="span">The span to set the tag on</param>
        /// <param name="key">The OTel tag key</param>
        /// <param name="value">The OTel tag value</param>
        /// <param name="allowUnrolling">When enabled, enumerable values will be set as multiple indexed tags, e.g. (key[0], value0), (key[1], value1) </param>
        /// <param name="setKnownValues">When enabled, the key value can be used to set "standard" properties, such as <see cref="Span.OperationName"/>.
        /// When disabled, tags that would otherwise set these values are ignored. </param>
        /// <param name="remapOtelKeys">When enabled, remaps OpenTelemetry keys that we must special-case. This must be false when observing the OpenTelemetry semantic conventions. </param>
        internal static void SetTagObject(Span span, string key, object? value, bool allowUnrolling = true, bool setKnownValues = true, bool remapOtelKeys = true)
        {
            if (value is null)
            {
                span.SetTag(key, null);
                return;
            }

            switch (value)
            {
                case char c:
                    AgentSetOtlpTag(span, key, c.ToString(), remapOtelKeys: remapOtelKeys);
                    break;
                case string s:
                    AgentSetOtlpTag(span, key, s, remapOtelKeys: remapOtelKeys);
                    break;
                case bool b:
                    AgentSetOtlpTag(span, key, b ? "true" : "false", remapOtelKeys: remapOtelKeys);
                    break;
                case byte b:
                    span.SetMetric(key, b);
                    break;
                case sbyte sb:
                    span.SetMetric(key, sb);
                    break;
                case short sh:
                    span.SetMetric(key, sh);
                    break;
                case ushort us:
                    span.SetMetric(key, us);
                    break;
                case int i: // TODO: Can't get here from OTEL API, test with Activity API
                    // special case where we need to remap "http.response.status_code" and the deprecated "http.status_code"
                    // If we opt-in to using the OTEL semantic conventions, we must not remap any tags.
                    if (remapOtelKeys && (key == "http.response.status_code" || key == "http.status_code"))
                    {
                        if (setKnownValues)
                        {
                            span.SetTag(Tags.HttpStatusCode, i.ToString(CultureInfo.InvariantCulture));
                        }
                    }
                    else
                    {
                        span.SetMetric(key, i);
                    }

                    break;
                case uint ui:
                    span.SetMetric(key, ui);
                    break;
                case long l:
                    span.SetMetric(key, l);
                    break;
                case ulong ul:
                    span.SetMetric(key, ul);
                    break;
                case float f:
                    span.SetMetric(key, f);
                    break;
                case double d:
                    span.SetMetric(key, d);
                    break;
                case IEnumerable enumerable:
                    if (allowUnrolling)
                    {
                        var index = 0;
                        foreach (var element in (enumerable))
                        {
                            // we are only supporting a single level of unrolling
                            SetTagObject(span, $"{key}.{IntStringCache.ToInvariantString(index)}", element, allowUnrolling: false, remapOtelKeys: remapOtelKeys);
                            index++;
                        }

                        if (index == 0)
                        {
                            // indicates that it was an empty array, we need to add the tag
                            AgentSetOtlpTag(span, key, "[]", remapOtelKeys: remapOtelKeys);
                        }
                    }
                    else
                    {
                        // we've already unrolled once, don't do it again for IEnumerable values
                        AgentSetOtlpTag(span, key, JsonHelper.SerializeObject(value), remapOtelKeys: remapOtelKeys);
                    }

                    break;
                default:
                    AgentSetOtlpTag(span, key, value.ToString(), remapOtelKeys: remapOtelKeys);
                    break;
            }
        }

        // See trace agent func setMetaOTLP: https://github.com/DataDog/datadog-agent/blob/67c353cff1a6a275d7ce40059aad30fc6a3a0bc1/pkg/trace/api/otlp.go#L424
        internal static void AgentSetOtlpTag(Span span, string key, string? value, bool setKnownValues = true, bool remapOtelKeys = true)
        {
            if (!remapOtelKeys)
            {
                span.SetTag(key, value);
                return;
            }

            switch (key)
            {
                case "operation.name":
                    if (setKnownValues)
                    {
                        span.OperationName = StringUtil.ToLowerInvariant(value);
                    }

                    break;
                case "service.name":
                    if (setKnownValues)
                    {
                        span.SetService(value, source: null);
                    }

                    break;
                case "resource.name":
                    if (setKnownValues)
                    {
                        span.ResourceName = value;
                    }

                    break;
                case "span.type":
                    if (setKnownValues)
                    {
                        span.Type = value;
                    }

                    break;
                case "analytics.event":
                    if (GoStrConvParseBool(value) is bool b)
                    {
                        span.SetMetric(Tags.Analytics, b ? 1 : 0);
                    }

                    break;
                case "http.response.status_code":
                    if (setKnownValues)
                    {
                        span.SetTag(Tags.HttpStatusCode, value);
                    }

                    break;
                default:
                    span.SetTag(key, value);
                    break;
            }
        }

        // See trace agent func status2Error: https://github.com/DataDog/datadog-agent/blob/67c353cff1a6a275d7ce40059aad30fc6a3a0bc1/pkg/trace/api/otlp.go#L583
        private static void AgentStatus2ErrorFromStatus<TInner>(TInner activity, Span span, string? statusDescription)
            where TInner : IActivity5
        {
            // Promote any error.msg tag already copied from Activity tags before setting Error status
            var existingErrorMsg = span.GetTag(Tags.ErrorMsg);
            span.SetStatus(Status.Error, existingErrorMsg);

            // First iterate through Activity events first and set error.msg, error.type, and error.stack
            ExtractExceptionAttributes(activity, span);

            if (span.Status.Description is null && statusDescription is not null)
            {
                span.SetStatus(Status.Error, statusDescription);
            }
        }

        private static void AgentStatus2ErrorActivity5<TInner>(TInner activity, Span span)
            where TInner : IActivity5
        {
            // Promote any error.msg tag already copied from Activity tags before checking events/fallbacks
            var existingErrorMsg = span.GetTag(Tags.ErrorMsg);
            span.SetStatus(Status.Error, existingErrorMsg);

            ExtractExceptionAttributes(activity, span);
            AgentStatus2ErrorBasic(activity, span);
        }

        private static void AgentStatus2ErrorBasic<TInner>(TInner activity, Span span)
            where TInner : IActivity
        {
            // Preserve any description already set (from copied error.msg tag or exception events)
            if (span.GetTag(Tags.ErrorMsg) is { } existingDescription)
            {
                span.SetStatus(Status.Error, existingDescription);
                return;
            }

            if (span.GetTag("otel.status_description") is string statusDescription)
            {
                span.SetStatus(Status.Error, statusDescription);
            }
            else if (span.GetTag("http.status_code") is string statusCodeString)
            {
                if (span.GetTag("http.status_text") is string httpTextString)
                {
                    span.SetStatus(Status.Error, $"{statusCodeString} {httpTextString}");
                }
                else
                {
                    span.SetStatus(Status.Error, statusCodeString);
                }
            }
            else
            {
                span.SetStatus(Status.Error);
            }
        }

        /// <summary>
        /// Iterates through <c>Activity.Events</c> looking for a <see cref="OpenTelemetryException"/> to copy over
        /// to the <see cref="Span.Tags"/> of <paramref name="span"/>. The span tags will reflect the last exception
        /// event.
        /// </summary>
        /// <param name="activity">The <see cref="IActivity"/> to check for the exception event data.</param>
        /// <param name="span">The <see cref="Span"/> to copy the exception event data to.</param>
        /// <typeparam name="TInner">
        /// The type of <c>Activity</c> - note that only <see cref="IActivity5"/> and up have support for events.
        /// </typeparam>
        /// <remarks>OpenTelemetry creates these attributes via it's <c>Activity.RecordException</c> function.</remarks>
        private static void ExtractExceptionAttributes<TInner>(TInner activity, Span span)
            where TInner : IActivity5
        {
            // OpenTelemetry stores the exception attributes in Activity.Events
            // Activity.Events was only added in .NET 5+, which maps to our IActivity5 & IActivity6
            if (!activity.HasEvents())
            {
                return;
            }

            foreach (var activityEvent in activity.Events)
            {
                if (!activityEvent.TryDuckCast<ActivityEvent>(out var duckEvent))
                {
                    continue;
                }

                if (duckEvent.Name != OpenTelemetryException)
                {
                    continue;
                }

                string? errorType = null;
                string? errorMsg = null;
                string? errorStack = null;

                foreach (var tag in duckEvent.Tags)
                {
                    switch (tag.Key)
                    {
                        case OpenTelemetryErrorType:
                            errorType = tag.Value?.ToString();
                            break;

                        case OpenTelemetryErrorMsg:
                            errorMsg = tag.Value?.ToString();
                            break;

                        case OpenTelemetryErrorStack:
                            errorStack = tag.Value?.ToString();
                            break;
                    }
                }

                // Ensure that all of the error tracking tags are updated (even null values) from the same exception attribute
                SetTagObject(span, Tags.ErrorType, errorType);
                span.SetStatus(Status.Error, errorMsg);
                SetTagObject(span, Tags.ErrorStack, errorStack);
            }
        }

        // See trace agent func spanKind2Type: https://github.com/DataDog/datadog-agent/blob/67c353cff1a6a275d7ce40059aad30fc6a3a0bc1/pkg/trace/api/otlp.go#L621
        internal static string AgentSpanKind2Type(ActivityKind kind, Span span) => kind switch
        {
            ActivityKind.Server => SpanTypes.Web,
            ActivityKind.Client => span.GetTag("db.system") switch
            {
                "redis" or "memcached" => "cache",
                string => "db",
                _ => "http",
            },
            _ => SpanTypes.Custom,
        };

        // This algorithm implements Go function strconv.ParseBool, which the trace agent uses
        // for string->bool conversions
        // See https://pkg.go.dev/strconv#ParseBool
        private static bool? GoStrConvParseBool(string? value)
        {
            if (value is null || value.Length == 0)
            {
                return null;
            }

            if (value.Length == 1)
            {
                if (value[0] == 't' || value[0] == 'T' ||
                    value[0] == '1')
                {
                    return true;
                }

                if (value[0] == 'f' || value[0] == 'F' ||
                    value[0] == '0')
                {
                    return false;
                }

                return null;
            }

            if (value == "TRUE" || value == "true" || value == "True")
            {
                return true;
            }

            if (value == "FALSE" || value == "false" || value == "False")
            {
                return false;
            }

            return null;
        }

        private static bool IsAllowedAttributeType(object? value)
        {
            if (value is null)
            {
                return false;
            }

            if (value is Array array)
            {
                if (array.Length == 0 ||
                    array.Rank > 1)
                {
                    // Newtonsoft doesn't seem to support multidimensional arrays (e.g., [,]), but does support jagged (e.g., [][])
                    return false;
                }

                if (value.GetType() is { } type
                 && type.IsArray
                 && type.GetElementType() == typeof(object))
                {
                    // Arrays may only have a primitive type, not 'object'
                    return false;
                }

                value = array.GetValue(0);

                if (value is null)
                {
                    return false;
                }
            }

            return (value is string or bool ||
                    value is char ||
                    value is sbyte ||
                    value is byte ||
                    value is ushort ||
                    value is short ||
                    value is uint ||
                    value is int ||
                    value is ulong ||
                    value is long ||
                    value is float ||
                    value is double ||
                    value is decimal);
        }
    }
}
