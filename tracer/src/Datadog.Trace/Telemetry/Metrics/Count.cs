// <copyright file="Count.cs" company="Datadog">
// Unless explicitly stated otherwise all files in this repository are licensed under the Apache 2 License.
// This product includes software developed at Datadog (https://www.datadoghq.com/). Copyright 2017 Datadog, Inc.
// </copyright>

#nullable enable

using System.Diagnostics.CodeAnalysis;
using Datadog.Trace.SourceGenerators;
using static Datadog.Trace.Telemetry.Metrics.MetricTags;
using NS = Datadog.Trace.Telemetry.MetricNamespaceConstants;

namespace Datadog.Trace.Telemetry.Metrics;

[SuppressMessage("StyleCop.CSharp.ReadabilityRules", "SA1134:Attributes should not share line", Justification = "It's easier to read")]
[SuppressMessage("StyleCop.CSharp.ReadabilityRules", "SA1124:Do not use regions", Justification = "It's easier to read")]
[TelemetryMetricType(TelemetryMetricType.Count)]
internal enum Count
{
#region General Namespace

    /// <summary>
    /// The number of logs created with a given log level. Useful for calculating impact for other features (automatic sending of logs). Levels should be one of `level:debug`, `level:info`, `level:warn`, `level:error`, `level:critical`
    /// </summary>
    [TelemetryMetric<MetricTags.LogLevel>("logs_created", isCommon: true, NS.General)] LogCreated,
#endregion
#region Tracers Namespace

    /// <summary>
    /// The number of spans created by the tracer, tagged by automatic integration name (e.g. `integration_name:kafka`, `integration_name:rabbitmq`) or manual API (`integration_name:datadog`, `integration_name:otel` or `integration_name:opentracing`)
    /// </summary>
    [TelemetryMetric<MetricTags.IntegrationName>("spans_created")] SpanCreated,

    /// <summary>
    /// The number of spans finished, optionally (if implementation allows) tagged by automatic integration name (e.g. `integration_name:kafka`, `integration_name:rabbitmq`) or manual API (`integration_name:datadog`, `integration_name:otel` or `integration_name:opentracing`)
    /// </summary>
    [TelemetryMetric("spans_finished")] SpanFinished,

    /// <summary>
    /// The number of spans enqueued for serialization/flushing. Tagged by one of `reason:p0_keep` (the span was part of a p0 trace that was kept for sending to the agent), `reason:single_span_sampling` (the span was selected via single_span_sampling, and otherwise would have been dropped as a p0 span), or `reason:default` - The tracer is not dropping p0 spans, so the span was enqueued 'by default' for sending to the trace-agent)
    /// </summary>
    [TelemetryMetric<MetricTags.SpanEnqueueReason>("spans_enqueued_for_serialization")] SpanEnqueuedForSerialization,

    /// <summary>
    /// The number of spans dropped and the reason for being dropped, for example `reason:p0_drop` (the span was part of a p0 trace that was dropped by the tracer), `reason:overfull_buffer` (the local buffer was full, and the span had to be dropped), `reason:serialization_error` (there was an error serializing the span and it had to be dropped)
    /// </summary>
    [TelemetryMetric<MetricTags.DropReason>("spans_dropped")] SpanDropped,

    /// <summary>
    /// The number of trace segments (local traces) created, tagged with new/continued depending on whether this is a new trace (no distributed context information) or continued (has distributed context).
    /// </summary>
    [TelemetryMetric<MetricTags.TraceContinuation>("trace_segments_created")] TraceSegmentCreated,

    /// <summary>
    /// "The number of trace chunks kept for serialization. Excludes single-span sampling spans. Tagged by one of `reason:p0_keep` (the trace was a p0 trace that was kept for sending to the agent) or `reason:default` - The tracer is not dropping p0 spans, so the span was enqueued 'by default' for sending to the trace-agent)
    /// </summary>
    [TelemetryMetric<MetricTags.TraceChunkEnqueueReason>("trace_chunks_enqueued_for_serialization")] TraceChunkEnqueued,

    /// <summary>
    /// The number of trace chunks dropped prior to serialization, tagged by reason. Includes traces which are dropped due to errors, overfull buffers, as well as due to sampling decision. For example `reason:p0_drop` (the span a p0 trace that was droped by the tracer), `reason:overfull_buffer` (the local buffer was full, and the trace chunk had to be dropped), `reason:serialization_error` (there was an error serializing the trace and it had to be dropped
    /// </summary>
    [TelemetryMetric<MetricTags.DropReason>("trace_chunks_dropped")] TraceChunkDropped,

    /// <summary>
    /// The number of trace chunks attempted to be sent to the backend, regardless of response",
    /// </summary>
    [TelemetryMetric("trace_chunks_sent")] TraceChunkSent,

    /// <summary>
    /// The number of trace segments (local traces) closed. In non partial flush scenarios, trace_segments_closed == trace_chunks_enqueued",
    /// </summary>
    [TelemetryMetric("trace_segments_closed")] TraceSegmentsClosed,

    /// <summary>
    /// The number of requests sent to the trace endpoint in the agent, regardless of success
    /// </summary>
    [TelemetryMetric("trace_api.requests")] TraceApiRequests,

    /// <summary>
    /// The number of responses received from the trace endpoint, tagged with status code.
    /// </summary>
    [TelemetryMetric<MetricTags.StatusCode>("trace_api.responses")] TraceApiResponses,

    /// <summary>
    /// The number of requests sent to the trace endpoint in the agent that errored, tagged by the error type (e.g. `type:timeout`, `type:network`, `type:status_code`)
    /// </summary>
    [TelemetryMetric<MetricTags.ApiError>("trace_api.errors")] TraceApiErrors,

    /// <summary>
    /// The number of times a partial flush (where a span is flushed separately from its local root span) is triggered, tagged by the reason the flush was triggered (`reason:large_trace`, `reason:single_span_ingestion`)
    /// </summary>
    [TelemetryMetric<MetricTags.PartialFlushReason>("trace_partial_flush.count")] TracePartialFlush,

    /// <summary>
    /// The number of times distributed context is injected into an outgoing span, tagged by header style (`header_style:tracecontext`, `header_style:datadog`, `header_style:b3multi`, `header_style:b3single`)
    /// </summary>
    [TelemetryMetric<MetricTags.ContextHeaderStyle>("context_header_style.injected")] ContextHeaderStyleInjected,

    /// <summary>
    /// The number of times distributed context is successfully extracted from an outgoing span, tagged by header style (`header_style:tracecontext`, `header_style:datadog`, `header_style:b3multi`, `header_style:b3single`)
    /// </summary>
    [TelemetryMetric<MetricTags.ContextHeaderStyle>("context_header_style.extracted")] ContextHeaderStyleExtracted,

    /// <summary>
    /// The number of times a context propagation header is truncated, tagged by the reason for truncation (`truncation_reason:baggage_item_count_exceeded`, `truncation_reason:baggage_byte_count_exceeded`, `truncation_reason:baggage_extract_item_exceeded`, `truncation_reason:baggage_extract_byte_exceeded`)
    /// </summary>
    [TelemetryMetric<MetricTags.ContextHeaderTruncationReason>("context_header.truncated")] ContextHeaderTruncated,

    /// <summary>
    /// The number of times a context propagation header is dropped because it is malformed, tagged by the header style (`header_style:baggage`)
    /// </summary>
    [TelemetryMetric<MetricTags.ContextHeaderMalformed>("context_header_style.malformed")] ContextHeaderMalformed,

    /// <summary>
    /// The number of requests sent to the stats endopint in the agent, regardless of success
    /// </summary>
    [TelemetryMetric("stats_api.requests")] StatsApiRequests,

    /// <summary>
    /// The number of responses received from the endpoint, tagged with status code, e.g. `status_code:200`, `status_code:404`. May also use `status_code:5xx` for example as a catch-all for 2xx, 3xx, 4xx, 5xx responses
    /// </summary>
    [TelemetryMetric<MetricTags.StatusCode>("stats_api.responses")] StatsApiResponses,

    /// <summary>
    /// The number of requests sent to the api endpoint in the agent that errored, tagged by the error type (e.g. `type:timeout`, `type:network`, `type:status_code`)
    /// </summary>
    [TelemetryMetric<MetricTags.ApiError>("stats_api.errors")] StatsApiErrors,

    /// <summary>
    /// The number of spans whose client-side stats dimensions were collapsed to the "tracer_blocked_value" sentinel to enforce a cardinality limit.
    /// </summary>
    [TelemetryMetric<MetricTags.CollapsedStatsFields, MetricTags.OversizedStatsFields>("stats_collapsed_spans")] StatsCollapsedSpans,

    /// <summary>
    /// The number of times a Datadog configuration is set while a corresponding OpenTelemetry configuration is set.
    /// </summary>
    [TelemetryMetric<MetricTags.DatadogConfiguration, MetricTags.OpenTelemetryConfiguration>("otel.env.hiding", isCommon: true, NS.Tracer)] OpenTelemetryConfigHiddenByDatadogConfig,

    /// <summary>
    /// The number of times an OpenTelemetry configuration has a mapping to a Datadog configuration but it cannot be mapped correctly.
    /// </summary>
    [TelemetryMetric<MetricTags.DatadogConfiguration, MetricTags.OpenTelemetryConfiguration>("otel.env.invalid", isCommon: true, NS.Tracer)] OpenTelemetryConfigInvalid,

    /// <summary>
    /// The number of OTLP metrics export attempts, tagged by protocol (grpc, http) and encoding (protobuf, json)
    /// </summary>
    [TelemetryMetric<MetricTags.Protocol, MetricTags.MetricEncoding>("otel.metrics_export_attempts", isCommon: true, NS.Tracer)] MetricsExportAttempts,

    /// <summary>
    /// The number of successful OTLP metrics exports, tagged by protocol (grpc, http) and encoding (protobuf, json)
    /// </summary>
    [TelemetryMetric<MetricTags.Protocol, MetricTags.MetricEncoding>("otel.metrics_export_successes", isCommon: true, NS.Tracer)] MetricsExportSuccesses,

    /// <summary>
    /// The number of partial success OTLP metrics exports, tagged by protocol (grpc, http) and encoding (protobuf, json)
    /// </summary>
    [TelemetryMetric<MetricTags.Protocol, MetricTags.MetricEncoding>("otel.metrics_export_partial_successes", isCommon: true, NS.Tracer)] MetricsExportPartialSuccesses,

    /// <summary>
    /// The number of failed OTLP metrics exports, tagged by protocol (grpc, http) and encoding (protobuf, json)
    /// </summary>
    [TelemetryMetric<MetricTags.Protocol, MetricTags.MetricEncoding>("otel.metrics_export_failures", isCommon: true, NS.Tracer)] MetricsExportFailures,
#endregion
#region Telemetry Namespace

    /// <summary>
    /// "The number of requests sent to a telemetry endopint, regardless of success, tagged by the endpoint (`endpoint:agent`, `endpoint:agentless`)
    /// </summary>
    [TelemetryMetric<MetricTags.TelemetryEndpoint>("telemetry_api.requests", isCommon: true, NS.Telemetry)] TelemetryApiRequests,

    /// <summary>
    /// The number of responses received from the endpoint, tagged endpoint (`endpoint:agent`, `endpoint:agentless`) and status code e.g. `status_code:200`, `status_code:404`. May also use `status_code:5xx` for example as a catch-all for 2xx, 3xx, 4xx, 5xx responses
    /// </summary>
    [TelemetryMetric<MetricTags.TelemetryEndpoint, MetricTags.StatusCode>("telemetry_api.responses", isCommon: true, NS.Telemetry)] TelemetryApiResponses,

    /// <summary>
    /// The number of requests sent to the api endpoint in the agent that errored, tagged by the error type (e.g. `type:timeout`, `type:network`, `type:status_code`) and Endpoint (`endpoint:agent`, `endpoint:agentless`)
    /// </summary>
    [TelemetryMetric<MetricTags.TelemetryEndpoint, MetricTags.ApiError>("telemetry_api.errors", isCommon: true, NS.Telemetry)] TelemetryApiErrors,
#endregion
#region .NET Namespace

    /// <summary>
    /// The number of version-conflict tracers created
    /// </summary>
    [TelemetryMetric("version_conflict_tracers_created", isCommon: false)] VersionConflictTracerCreated,

    /// <summary>
    /// The number of services in which the customer has installed manual instrumentation that is greater than the automatic instrumentation (and so won't work)
    /// </summary>
    [TelemetryMetric("unsupported_custom_instrumentation_services", isCommon: false)] UnsupportedCustomInstrumentationServices,

    /// <summary>
    /// The number of logs sent to the direct log submission sink, tagged by IntegrationName. Includes only logs that were sent, not filtered logs
    /// </summary>
    [TelemetryMetric<MetricTags.IntegrationName>("direct_log_logs", isCommon: false)] DirectLogLogs,

    /// <summary>
    /// The number of requests sent to the direct log submission endpoint, regardless of success
    /// </summary>
    [TelemetryMetric("direct_log_api.requests", isCommon: false)] DirectLogApiRequests,

    /// <summary>
    /// The number of responses received from the endpoint, tagged with status code
    /// </summary>
    [TelemetryMetric<MetricTags.StatusCode>("direct_log_api.responses", isCommon: false)] DirectLogApiResponses,

    /// <summary>
    /// The number of requests sent to the api endpoint that errored, tagged by the error type (e.g. Timeout, NetworkError, status_code)
    /// </summary>
    [TelemetryMetric<MetricTags.ApiError>("direct_log_api.errors", isCommon: false)] DirectLogApiErrors,

    /// <summary>
    /// The number of Activities observed by the Activity listener, tagged by the ID format of the Activity (`id_type`), the value of `Activity.DefaultIdFormat` as of when the most recent Activity source was first listened to (`default_id_type`), and the duck-type shape used to access it (`activity_shape`), and whether it was converted to a span or ignored by source or operation name (`handling`)
    /// </summary>
    [TelemetryMetric<MetricTags.ActivityIdType, MetricTags.ActivityDefaultIdType, MetricTags.ActivityShape, MetricTags.ActivityHandling>("activity_created", isCommon: false)] ActivityCreated,

#endregion
#region Debugger Namespace

    /// <summary>
    /// The number of Dynamic Instrumentation memory-pressure state transitions, tagged by state and the signal that triggered entry.
    /// </summary>
    [TelemetryMetric<MetricTags.DebuggerMemoryPressureState, MetricTags.DebuggerMemoryPressureTrigger>("memory_pressure.transitions", isCommon: true, NS.Debugger)] DebuggerMemoryPressureTransitions,

    /// <summary>
    /// The number of times the Dynamic Instrumentation memory-pressure monitor disabled itself, tagged by reason.
    /// </summary>
    [TelemetryMetric<MetricTags.DebuggerMemoryPressureDisabledReason>("memory_pressure.disabled", isCommon: true, NS.Debugger)] DebuggerMemoryPressureDisabled,

    /// <summary>
    /// Count of Dynamic Instrumentation memory-pressure transitions, tagged by memory load percentage bucket at the transition.
    /// </summary>
    [TelemetryMetric<MetricTags.DebuggerMemoryPressureState, MetricTags.DebuggerMemoryPressureMemoryBucket>("memory_pressure.memory_usage_pct", isCommon: true, NS.Debugger)] DebuggerMemoryPressureMemoryUsagePct,

    /// <summary>
    /// Count of Dynamic Instrumentation memory-pressure transitions, tagged by GC activity bucket at the transition.
    /// </summary>
    [TelemetryMetric<MetricTags.DebuggerMemoryPressureState, MetricTags.DebuggerMemoryPressureGcBucket>("memory_pressure.gc_activity", isCommon: true, NS.Debugger)] DebuggerMemoryPressureGcActivity,

    /// <summary>
    /// Count of Dynamic Instrumentation high-memory-pressure periods, incremented once on exit and tagged by duration bucket.
    /// </summary>
    [TelemetryMetric<MetricTags.DebuggerMemoryPressureDurationBucket>("memory_pressure.duration", isCommon: true, NS.Debugger)] DebuggerMemoryPressureDuration,

    /// <summary>
    /// The number of debugger events skipped before capture, tagged by reason and event type.
    /// </summary>
    [TelemetryMetric<MetricTags.DebuggerEventsSkippedReason, MetricTags.DebuggerEventType>("events.skipped", isCommon: true, NS.Debugger)] DebuggerEventsSkipped,

    /// <summary>
    /// The number of debugger events dropped after capture, tagged by reason and event type.
    /// </summary>
    [TelemetryMetric<MetricTags.DebuggerEventsDroppedReason, MetricTags.DebuggerCaptureEventType>("events.dropped", isCommon: true, NS.Debugger)] DebuggerEventsDropped,

    /// <summary>
    /// The number of incomplete debugger captures, tagged by event type and reason.
    /// </summary>
    [TelemetryMetric<MetricTags.DebuggerCaptureEventType, MetricTags.DebuggerCaptureIncompleteReason>("capture.incomplete", isCommon: true, NS.Debugger)] DebuggerCaptureIncomplete,
#endregion
#region AppSec Namespace

    /// <summary>
    /// The number of times the waf is initialized
    /// </summary>
    [TelemetryMetric<MetricTags.WafStatus>("waf.init", isCommon: true, NS.ASM)] WafInit,

    /// <summary>
    /// The number of times we reload the rules (startup + Remote Configuration)
    /// </summary>
    [TelemetryMetric<MetricTags.WafStatus>("waf.updates", isCommon: true, NS.ASM)] WafUpdates,

    /// <summary>
    /// The number of errors the waf reported while loading a configuration, at init or on update
    /// </summary>
    [TelemetryMetric<MetricTags.WafConfigAction>("waf.config_errors", isCommon: true, NS.ASM)] WafConfigErrors,

    /// <summary>
    /// Requests analyzed by ddwaf
    /// </summary>
    [TelemetryMetric<MetricTags.WafAnalysis>("waf.requests", isCommon: true, NS.ASM)] WafRequests,

    /// <summary>
    /// Waf inputs that have been truncated
    /// </summary>
    [TelemetryMetric<MetricTags.TruncationReason>("waf.input_truncated", isCommon: true, NS.ASM)] InputTruncated,

    /// <summary>
    /// Number of errors returned by a call to ddwaf_run, tagged by the ddwaf_run return code
    /// </summary>
    [TelemetryMetric<MetricTags.WafError>("waf.error", isCommon: true, NS.ASM)] WafError,

    /// <summary>
    /// Counts the number of times a rule type is evaluated.
    /// </summary>
    [TelemetryMetric<RaspRuleType>("rasp.rule.eval", isCommon: true, NS.ASM)] RaspRuleEval,

    /// <summary>
    /// Counts the number of times a rule type has a match. Note that this can be inferred through the events sent to the backend.
    /// </summary>
    [TelemetryMetric<RaspRuleTypeMatch>("rasp.rule.match", isCommon: true, NS.ASM)] RaspRuleMatch,

    /// <summary>
    /// Counts the number of times a timeout was hit when evaluating a specific rule type.
    /// </summary>
    [TelemetryMetric<RaspRuleType>("rasp.timeout", isCommon: true, NS.ASM)] RaspTimeout,

    /// <summary>
    /// Counts the number of times the WAF returned an error when evaluating a specific rule type.
    /// </summary>
    [TelemetryMetric<MetricTags.RaspError>("rasp.error", isCommon: true, NS.ASM)] RaspError,

    /// <summary>
    /// Counts the number of times the evaluation of a RASP instrumentation had to be skipped
    /// because of the request lifecycle, tagged by the rule type and the reason.
    /// </summary>
    [TelemetryMetric<RaspRuleTypeSkipped>("rasp.rule.skipped", isCommon: true, NS.ASM)] RaspRuleSkipped,

    /// <summary>
    /// Counts the number of times a user id hasn't been found  as part of the login success, login failure or signup event
    /// </summary>
    [TelemetryMetric<AuthenticationFrameworkWithEventType>("instrum.user_auth.missing_user_id", isCommon: true, NS.ASM)] MissingUserId,

    /// <summary>
    /// Counts the number of times a user login (username or email in our case) hasn't been found as part of the login success, login failure or signup event
    /// </summary>
    [TelemetryMetric<AuthenticationFrameworkWithEventType>("instrum.user_auth.missing_user_login", isCommon: true, NS.ASM)] MissingUserLogin,

    /// <summary>
    /// Counts the number of times a user login (username or email in our case) hasn't been found as part of the login success, login failure or signup event
    /// </summary>
    [TelemetryMetric<UserEventSdk>("sdk.event", isCommon: true, NS.ASM)] UserEventSdk,

    /// <summary>
    /// Counts the requests for which API Security could not get the route, so could not consider them for schema extraction
    /// </summary>
    [TelemetryMetric<MetricTags.ApiSecFramework>("api_security.missing_route", isCommon: true, NS.ASM)] ApiSecMissingRoute,

    /// <summary>
    /// Counts the requests sampled by API Security for which at least one schema was extracted
    /// </summary>
    [TelemetryMetric<MetricTags.ApiSecFramework>("api_security.request.schema", isCommon: true, NS.ASM)] ApiSecRequestSchema,

    /// <summary>
    /// Counts the requests sampled by API Security for which no schema was extracted
    /// </summary>
    [TelemetryMetric<MetricTags.ApiSecFramework>("api_security.request.no_schema", isCommon: true, NS.ASM)] ApiSecRequestNoSchema,

#endregion
#region Iast Namespace

    /// <summary>
    /// Counts the number of source methods that have been called
    /// </summary>
    [TelemetryMetric<MetricTags.IastSourceType>("executed.source", isCommon: true, NS.Iast)] IastExecutedSources,

    /// <summary>
    /// Counts the number of proopagation methods that have been called
    /// </summary>
    [TelemetryMetric("executed.propagation", isCommon: true, NS.Iast)] IastExecutedPropagations,

    /// <summary>
    /// Counts the number of sinks that have been called
    /// </summary>
    [TelemetryMetric<MetricTags.IastVulnerabilityType>("executed.sink", isCommon: true, NS.Iast)] IastExecutedSinks,

    /// <summary>
    /// Counts the number of tainted objects after a request
    /// </summary>
    [TelemetryMetric("request.tainted", isCommon: true, NS.Iast)] IastRequestTainted,

    /// <summary>
    /// Counts the number of suppressed vulnerabilities by type
    /// </summary>
    [TelemetryMetric<MetricTags.IastVulnerabilityType>("suppressed.vulnerabilities", isCommon: true, NS.Iast)] IastSuppressedVulnerabilities,
    #endregion

#region Feature Flags (Tracers Namespace)

    /// <summary>Evaluations dropped locally, not aggregate bucket counts.</summary>
    [TelemetryMetric<MetricTags.FlagEvaluationDropReason>("flagevaluation.rows.dropped", isCommon: true)] FlagEvaluationRowsDropped,

    /// <summary>Evaluations whose telemetry was degraded to omit identity and context.</summary>
    [TelemetryMetric<MetricTags.FlagEvaluationDegradeReason>("flagevaluation.rows.degraded", isCommon: true)] FlagEvaluationRowsDegraded,

    /// <summary>Additional payloads created to respect the uncompressed payload limit.</summary>
    [TelemetryMetric("flagevaluation.payload.splits", isCommon: true)] FlagEvaluationPayloadSplits,

    /// <summary>Evaluations with context omissions, counted once per fixed reason.</summary>
    [TelemetryMetric<MetricTags.FlagEvaluationContextReason>("flagevaluation.context.truncated", isCommon: true)] FlagEvaluationContextTruncated,

    /// <summary>Evaluations with an invalid targeting key omitted from telemetry.</summary>
    [TelemetryMetric<MetricTags.FlagEvaluationTargetingReason>("flagevaluation.targeting_key.omitted", isCommon: true)] FlagEvaluationTargetingKeyOmitted,

    /// <summary>Unexpected hook errors isolated from customer evaluations.</summary>
    [TelemetryMetric("flagevaluation.hook.errors", isCommon: true)] FlagEvaluationHookErrors,

    /// <summary>Flag selections the SDK did not send, once per process per reason.</summary>
    [TelemetryMetric<MetricTags.FlagSelectionDroppedReason>("flag_selection.dropped", isCommon: true)] FlagSelectionDropped,

    /// <summary>Flag selections the server ignored, once per process per reason.</summary>
    [TelemetryMetric<MetricTags.FlagSelectionIgnoredReason>("flag_selection.ignored", isCommon: true)] FlagSelectionIgnored,
#endregion
}
