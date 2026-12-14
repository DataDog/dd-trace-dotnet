// <copyright file="MetricTags.cs" company="Datadog">
// Unless explicitly stated otherwise all files in this repository are licensed under the Apache 2 License.
// This product includes software developed at Datadog (https://www.datadoghq.com/). Copyright 2017 Datadog, Inc.
// </copyright>

#nullable enable
using System.ComponentModel;
using System.Diagnostics.CodeAnalysis;
using Datadog.Trace.SourceGenerators;

namespace Datadog.Trace.Telemetry.Metrics;

[SuppressMessage("StyleCop.CSharp.ReadabilityRules", "SA1134:Attributes should not share line", Justification = "It's easier to read")]
internal static class MetricTags
{
    internal enum FlagEvaluationDropReason
    {
        [Description("reason:pre_queue_overflow")] PreQueueOverflow,
        [Description("reason:queue_overflow")] QueueOverflow,
        [Description("reason:closed")] Closed,
        [Description("reason:degraded_cap")] DegradedCap,
        [Description("reason:payload_limit")] PayloadLimit,
        [Description("reason:serialization_error")] SerializationError,
    }

    internal enum FlagEvaluationDegradeReason
    {
        [Description("reason:cardinality_cap")] CardinalityCap,
        [Description("reason:payload_limit")] PayloadLimit,
    }

    // Ordinals correspond to the bit positions in ContextOmissionReason.
    internal enum FlagEvaluationContextReason
    {
        [Description("reason:max_context_fields")] MaxContextFields,
        [Description("reason:max_key_length")] MaxKeyLength,
        [Description("reason:max_value_length")] MaxValueLength,
        [Description("reason:max_list_elements")] MaxListElements,
        [Description("reason:max_structure_properties")] MaxStructureProperties,
        [Description("reason:max_snapshot_depth")] MaxSnapshotDepth,
        [Description("reason:max_visited_nodes")] MaxVisitedNodes,
        [Description("reason:unsupported_value")] UnsupportedValue,
        [Description("reason:snapshot_error")] SnapshotError,
    }

    internal enum FlagEvaluationTargetingReason
    {
        [Description("reason:invalid")] Invalid,
    }

    internal enum FlagSelectionDroppedReason
    {
        [Description("reason:malformed_selection")] MalformedSelection,
        [Description("reason:too_many_values")] TooManyValues,
        [Description("reason:invalid_key_pattern")] InvalidKeyPattern,
        [Description("reason:invalid_tag")] InvalidTag,
    }

    internal enum FlagSelectionIgnoredReason
    {
        [Description("reason:malformed_selection")] MalformedSelection,
        [Description("reason:too_many_values")] TooManyValues,
        [Description("reason:invalid_key_pattern")] InvalidKeyPattern,
        [Description("reason:invalid_tag")] InvalidTag,
        [Description("reason:tag_load_failed")] TagLoadFailed,
        [Description("reason:unknown")] Unknown,
    }

    internal enum LogLevel
    {
        [Description("level:debug")] Debug,
        [Description("level:info")] Information,
        [Description("level:warn")] Warning,
        [Description("level:error")] Error,
    }

    internal enum InitializationComponent
    {
        [Description("component:total")] Total,
        [Description("component:byref_pinvoke")] ByRefPinvoke,
        [Description("component:calltarget_state_byref_pinvoke")] CallTargetStateByRefPinvoke,
        [Description("component:traceattributes_pinvoke")] TraceAttributesPinvoke,
        [Description("component:managed")] Managed,
        [Description("component:calltarget_defs_pinvoke")] CallTargetDefsPinvoke,
        [Description("component:calltarget_derived_defs_pinvoke")] CallTargetDerivedDefsPinvoke,
        [Description("component:calltarget_interface_defs_pinvoke")] CallTargetInterfaceDefsPinvoke,
        [Description("component:discovery_service")] DiscoveryService,
        [Description("component:rcm")] Rcm,
        [Description("component:dynamic_instrumentation")] DynamicInstrumentation,
        [Description("component:tracemethods_pinvoke")] TraceMethodsPinvoke,
        [Description("component:iast")] Iast,
    }

    internal enum TraceContinuation
    {
        [Description("new_continued:new")] New,
        [Description("new_continued:continued")] Continued,
    }

    internal enum SpanEnqueueReason
    {
        /// <summary>
        /// The span was part of a p0 trace that was kept for sending to the agent
        /// </summary>
        [Description("reason:p0_keep")] P0Keep,

        /// <summary>
        /// The span was selected via single_span_sampling, and otherwise would have been dropped as a p0 span
        /// </summary>
        [Description("reason:single_span_sampling")] SingleSpanSampling,

        /// <summary>
        /// The tracer is not dropping p0 spans, so the span was enqueued 'by default' for sending to the trace-agent
        /// </summary>
        [Description("reason:default")] Default,
    }

    internal enum TraceChunkEnqueueReason
    {
        /// <summary>
        /// The span was part of a p0 trace that was kept for sending to the agent
        /// </summary>
        [Description("reason:p0_keep")] P0Keep,

        /// <summary>
        /// The tracer is not dropping p0 spans, so the span was enqueued 'by default' for sending to the trace-agent
        /// </summary>
        [Description("reason:default")] Default,
    }

    internal enum DropReason
    {
        [Description("reason:p0_drop")] P0Drop,
        [Description("reason:overfull_buffer")] OverfullBuffer,
        [Description("reason:trace_too_large")] TraceTooLarge,
        [Description("reason:serialization_error")] SerializationError,
        [Description("reason:api_error")] ApiError,
        [Description("reason:trace_filter")] TraceFilter,
        [Description("reason:buffer_locked")] BufferLocked,
    }

    internal enum StatusCode
    {
        [Description("status_code:200")] Code200,
        [Description("status_code:201")] Code201,
        [Description("status_code:202")] Code202,
        [Description("status_code:204")] Code204,
        [Description("status_code:2xx")] Code2xx,
        [Description("status_code:301")] Code301,
        [Description("status_code:302")] Code302,
        [Description("status_code:307")] Code307,
        [Description("status_code:308")] Code308,
        [Description("status_code:3xx")] Code3xx,
        [Description("status_code:400")] Code400,
        [Description("status_code:401")] Code401,
        [Description("status_code:403")] Code403,
        [Description("status_code:404")] Code404,
        [Description("status_code:405")] Code405,
        [Description("status_code:4xx")] Code4xx,
        [Description("status_code:500")] Code500,
        [Description("status_code:501")] Code501,
        [Description("status_code:502")] Code502,
        [Description("status_code:503")] Code503,
        [Description("status_code:504")] Code504,
        [Description("status_code:5xx")] Code5xx,
    }

    internal enum ApiError
    {
        [Description("type:timeout")] Timeout,
        [Description("type:network")] NetworkError,
        [Description("type:status_code")] StatusCode,
    }

    internal enum DatadogConfiguration
    {
        [Description("config_datadog:dd_trace_debug")] DebugEnabled,
        [Description("config_datadog:dd_runtime_metrics_enabled")] RuntimeMetricsEnabled,
        [Description("config_datadog:dd_service")] Service,
        [Description("config_datadog:dd_tags")] Tags,
        [Description("config_datadog:dd_trace_enabled")] TraceEnabled,
        [Description("config_datadog:dd_trace_propagation_style")] PropagationStyle,
        [Description("config_datadog:dd_trace_sample_rate")] SampleRate,
        [Description("config_datadog:dd_trace_otel_enabled")] OpenTelemetryEnabled,
        [Description("config_datadog:dd_logs_direct_submission_batch_period_seconds")] LogsDirectSubmissionBatchPeriodSeconds,
        [Description("config_datadog:dd_logs_direct_submission_max_queue_size")] LogsDirectSubmissionMaxQueueSize,
        [Description("config_datadog:dd_logs_direct_submission_max_batch_size")] LogsDirectSubmissionMaxBatchSize,
        [Description("config_datadog:unknown")] Unknown,
    }

    internal enum OpenTelemetryConfiguration
    {
        [Description("config_opentelemetry:otel_log_level")] LogLevel,
        [Description("config_opentelemetry:otel_metrics_exporter")] MetricsExporter,
        [Description("config_opentelemetry:otel_propagators")] Propagators,
        [Description("config_opentelemetry:otel_resource_attributes")] ResourceAttributes,
        [Description("config_opentelemetry:otel_sdk_disabled")] SdkDisabled,
        [Description("config_opentelemetry:otel_service_name")] ServiceName,
        [Description("config_opentelemetry:otel_traces_exporter")] TracesExporter,
        [Description("config_opentelemetry:otel_traces_sampler")] TracesSampler,
        [Description("config_opentelemetry:otel_traces_sampler_arg")] TracesSamplerArg,
        [Description("config_opentelemetry:otel_blrp_schedule_delay")] BlrpScheduleDelay,
        [Description("config_opentelemetry:otel_blrp_max_queue_size")] BlrpMaxQueueSize,
        [Description("config_opentelemetry:otel_blrp_max_export_batch_size")] BlrpMaxExportBatchSize,
        [Description("config_opentelemetry:unknown")] Unknown,
    }

    internal enum PartialFlushReason
    {
        [Description("reason:large_trace")] LargeTrace,
        [Description("reason:single_span_ingestion")] SingleSpanIngestion,
    }

    internal enum ContextHeaderStyle
    {
        [Description("header_style:tracecontext")] TraceContext,
        [Description("header_style:datadog")] Datadog,
        [Description("header_style:b3multi")] B3Multi,
        [Description("header_style:b3single")] B3SingleHeader,
        [Description("header_style:baggage")] Baggage,
    }

    public enum ContextHeaderTruncationReason
    {
        [Description("truncation_reason:baggage_item_count_exceeded")]BaggageItemCountExceeded,
        [Description("truncation_reason:baggage_byte_count_exceeded")]BaggageByteCountExceeded,
        [Description("truncation_reason:baggage_extract_item_exceeded")]BaggageExtractItemExceeded,
        [Description("truncation_reason:baggage_extract_byte_exceeded")]BaggageExtractByteExceeded,
    }

    public enum ContextHeaderMalformed
    {
        [Description("header_style:baggage")] Baggage,
    }

    internal enum TelemetryEndpoint
    {
        [Description("endpoint:agent")] Agent,
        [Description("endpoint:agentless")] Agentless,
    }

    internal enum InstrumentationComponent
    {
        [Description("component_name:calltarget")] CallTarget,
        [Description("component_name:calltarget_derived")] CallTargetDerived,
        [Description("component_name:calltarget_interfaces")] CallTargetInterfaces,
        [Description("component_name:iast")] Iast,
        [Description("component_name:iast_derived")] IastDerived,
        [Description("component_name:iast_aspects")] IastAspects,
    }

    internal enum DebuggerMemoryPressureState
    {
        [Description("state:enter")] Enter,
        [Description("state:exit")] Exit,
    }

    internal enum DebuggerMemoryPressureTrigger
    {
        [Description("trigger:none")] None,
        [Description("trigger:memory")] Memory,
        [Description("trigger:gc")] Gc,
        [Description("trigger:both")] Both,
    }

    internal enum DebuggerMemoryPressureDisabledReason
    {
        [Description("reason:no_signals")] NoSignals,
        [Description("reason:error")] Error,
    }

    internal enum DebuggerMemoryPressureMemoryBucket
    {
        [Description("bucket:lt_70")] LessThan70,
        [Description("bucket:70_80")] From70To80,
        [Description("bucket:80_85")] From80To85,
        [Description("bucket:85_90")] From85To90,
        [Description("bucket:gte_90")] GreaterThanOrEqual90,
    }

    internal enum DebuggerMemoryPressureGcBucket
    {
        [Description("bucket:lt_1")] LessThan1,
        [Description("bucket:1_2")] From1To2,
        [Description("bucket:2_5")] From2To5,
        [Description("bucket:gte_5")] GreaterThanOrEqual5,
    }

    internal enum DebuggerMemoryPressureDurationBucket
    {
        [Description("bucket:lt_1s")] LessThan1Second,
        [Description("bucket:1_5s")] From1To5Seconds,
        [Description("bucket:5_30s")] From5To30Seconds,
        [Description("bucket:gte_30s")] GreaterThanOrEqual30Seconds,
    }

    internal enum DebuggerEventType
    {
        [Description("event_type:snapshot")] Snapshot = 0,
        [Description("event_type:log")] Log = 1,
        [Description("event_type:metric")] Metric = 2,
        [Description("event_type:span")] Span = 3,
    }

    internal enum DebuggerCaptureEventType
    {
        [Description("event_type:snapshot")] Snapshot = 0,
        [Description("event_type:log")] Log = 1,
    }

    internal enum DebuggerEventsSkippedReason
    {
        [Description("reason:rateLimitGlobal")] RateLimitGlobal = 0,
        [Description("reason:rateLimitProbe")] RateLimitProbe = 1,

        /// <summary>
        /// The event was skipped because probe evaluation exceeded its time limit before capture began.
        /// </summary>
        [Description("reason:evaluationTimeout")] EvaluationTimeout = 2,
    }

    internal enum DebuggerEventsDroppedReason
    {
        /// <summary>
        /// The captured event was discarded because the debugger upload queue was full.
        /// </summary>
        [Description("reason:queueFull")] QueueFull = 0,

        /// <summary>
        /// The captured event exceeded the 1 MB intake payload limit and was discarded.
        /// </summary>
        [Description("reason:payloadTooLarge")] PayloadTooLarge = 1,
    }

    internal enum DebuggerCaptureIncompleteReason
    {
        [Description("reason:runtimeError")] RuntimeError = 0,

        /// <summary>
        /// Capture exceeded its time limit, so the partial event was retained.
        /// </summary>
        [Description("reason:timeout")] Timeout = 1,
        [Description("reason:depth")] Depth = 2,
        [Description("reason:fieldCount")] FieldCount = 3,
        [Description("reason:collectionSize")] CollectionSize = 4,
        [Description("reason:stringLength")] StringLength = 5,

        /// <summary>
        /// The event exceeded the 1 MB intake payload limit, so capture was trimmed and the partial event was retained.
        /// </summary>
        [Description("reason:payloadTooLarge")] PayloadTooLarge = 6,
        [Description("reason:other")] Other = 7,
    }

    internal enum IntegrationName
    {
        // manual integration
        [Description("integration_name:datadog")]Manual,
        [Description("integration_name:opentracing")]OpenTracing,
        [Description("integration_name:version_conflict")]VersionConflict,

        // feature flags
        [Description("integration_name:open_feature")] OpenFeature,

        // automatic "custom" integration
        [Description("integration_name:ciapp")]CiAppManual,
        [Description("integration_name:debugger_span_probe")]DebuggerSpanProbe,
        [Description("integration_name:aws_lambda")]AwsLambda,
        [Description("integration_name:msbuild")]Msbuild,

        // automatic "standard" integration
        [Description("integration_name:httpmessagehandler")]HttpMessageHandler,
        [Description("integration_name:httpsocketshandler")]HttpSocketsHandler,
        [Description("integration_name:winhttphandler")]WinHttpHandler,
        [Description("integration_name:curlhandler")]CurlHandler,
        [Description("integration_name:aspnetcore")]AspNetCore,
        [Description("integration_name:adonet")]AdoNet,
        [Description("integration_name:aspnet")]AspNet,
        [Description("integration_name:aspnetmvc")]AspNetMvc,
        [Description("integration_name:aspnetwebapi2")]AspNetWebApi2,
        [Description("integration_name:graphql")]GraphQL,
        [Description("integration_name:hotchocolate")]HotChocolate,
        [Description("integration_name:mongodb")]MongoDb,
        [Description("integration_name:xunit")]XUnit,
        [Description("integration_name:nunit")]NUnit,
        [Description("integration_name:mstestv2")]MsTestV2,
        [Description("integration_name:wcf")]Wcf,
        [Description("integration_name:webrequest")]WebRequest,
        [Description("integration_name:elasticsearchnet")]ElasticsearchNet,
        [Description("integration_name:servicestackredis")]ServiceStackRedis,
        [Description("integration_name:stackexchangeredis")]StackExchangeRedis,
        [Description("integration_name:serviceremoting")]ServiceRemoting,
        [Description("integration_name:rabbitmq")]RabbitMQ,
        [Description("integration_name:msmq")]Msmq,
        [Description("integration_name:kafka")]Kafka,
        [Description("integration_name:cosmosdb")]CosmosDb,
        [Description("integration_name:awss3")]AwsS3,
        [Description("integration_name:awssdk")]AwsSdk,
        [Description("integration_name:awssqs")]AwsSqs,
        [Description("integration_name:awssns")]AwsSns,
        [Description("integration_name:awseventbridge")]AwsEventBridge,
        [Description("integration_name:awsstepfunctions")]AwsStepFunctions,
        [Description("integration_name:ilogger")]ILogger,
        [Description("integration_name:aerospike")]Aerospike,
        [Description("integration_name:azurefunctions")]AzureFunctions,
        [Description("integration_name:couchbase")]Couchbase,
        [Description("integration_name:mysql")]MySql,
        [Description("integration_name:npgsql")]Npgsql,
        [Description("integration_name:oracle")]Oracle,
        [Description("integration_name:sqlclient")]SqlClient,
        [Description("integration_name:sqlite")]Sqlite,
        [Description("integration_name:serilog")]Serilog,
        [Description("integration_name:log4net")]Log4Net,
        [Description("integration_name:nlog")]NLog,
        [Description("integration_name:traceannotations")]TraceAnnotations,
        [Description("integration_name:grpc")]Grpc,
        [Description("integration_name:process")]Process,
        [Description("integration_name:hashalgorithm")]HashAlgorithm,
        [Description("integration_name:symmetricalgorithm")]SymmetricAlgorithm,
        [Description("integration_name:otel")]OpenTelemetry, // Note: The naming of this tag value breaks the convention of using the integration name to use a standardized value
        [Description("integration_name:pathtraversal")]PathTraversal,
        [Description("integration_name:ssrf")]Ssrf,
        [Description("integration_name:ldap")]Ldap,
        [Description("integration_name:hardcodedsecret")]HardcodedSecret,
        [Description("integration_name:awskinesis")]AwsKinesis,
        [Description("integration_name:azureservicebus")]AzureServiceBus,
        [Description("integration_name:azureeventhubs")]AzureEventHubs,
        [Description("integration_name:azureeventgrid")] AzureEventGrid,
        [Description("integration_name:systemrandom")] SystemRandom,
        [Description("integration_name:awsdynamodb")]AwsDynamoDb,
        [Description("integration_name:ibmmq")]IbmMq,
        [Description("integration_name:remoting")]Remoting,
        [Description("integration_name:trustboundaryviolation")] TrustBoundaryViolation,
        [Description("integration_name:unvalidatedredirect")] UnvalidatedRedirect,
        [Description("integration_name:testplatformassemblyresolver")] TestPlatformAssemblyResolver,
        [Description("integration_name:stacktraceleak")] StackTraceLeak,
        [Description("integration_name:xpathinjection")] XpathInjection,
        [Description("integration_name:reflectioninjection")] ReflectionInjection,
        [Description("integration_name:xss")] Xss,
        [Description("integration_name:nhibernate")] NHibernate,
        [Description("integration_name:dotnettest")] DotnetTest,
        [Description("integration_name:selenium")] Selenium,
        [Description("integration_name:directorylistingleak")] DirectoryListingLeak,
        [Description("integration_name:sessiontimeout")] SessionTimeout,
        [Description("integration_name:datadogtracemanual")] DatadogTraceManual,
        [Description("integration_name:emailhtmlinjection")] EmailHtmlInjection,
        [Description("integration_name:protobuf")] Protobuf,
        [Description("integration_name:hangfire")] Hangfire,
        [Description("integration_name:quartz")] Quartz,
        [Description("integration_name:serverlesscompat")] ServerlessCompat
    }

    public enum ActivityIdType
    {
        [Description("id_type:hierarchical")] Hierarchical,
        [Description("id_type:w3c")] W3C,
    }

    public enum ActivityDefaultIdType
    {
        [Description("default_id_type:hierarchical")] Hierarchical,
        [Description("default_id_type:w3c")] W3C,
    }

    public enum ActivityShape
    {
        [Description("activity_shape:activity")] Activity,
        [Description("activity_shape:activity5")] Activity5,
        [Description("activity_shape:activity6")] Activity6,
    }

    public enum ActivityHandling
    {
        [Description("handling:span")] Span,
        [Description("handling:ignored_source")] IgnoredSource,
        [Description("handling:ignored_operation_name")] IgnoredOperationName,
    }

    public enum InstrumentationError
    {
        [Description("error_type:duck_typing")]DuckTyping,
        [Description("error_type:invoker")]Invoker,
        [Description("error_type:execution")]Execution,
        [Description("error_type:missing_member")]MissingMember,
    }

    public enum WafAnalysis
    {
        // One value per request. The value is (int)outcome * 16 + flags, where the outcome is the first
        // block of 16 (Normal, RuleTriggered, Blocked, BlockFailure) and the flags are the bits
        // WafTimeout = 1, RateLimited = 2, InputTruncated = 4 and WafError = 8, so don't reorder them.
        // The generator splits on ; to add multiple tags
        // Note the initial 'waf_version'. This is an optimisation to avoid multiple array allocations
        // It is replaced with the "real" waf_version at runtime
        // CAUTION: waf_version should aways be placed in first position
        [Description("waf_version;event_rules_version;rule_triggered:false;request_blocked:false;waf_timeout:false;block_failure:false;rate_limited:false;input_truncated:false;waf_error:false")] Normal,
        [Description("waf_version;event_rules_version;rule_triggered:false;request_blocked:false;waf_timeout:true;block_failure:false;rate_limited:false;input_truncated:false;waf_error:false")] NormalWafTimeout,
        [Description("waf_version;event_rules_version;rule_triggered:false;request_blocked:false;waf_timeout:false;block_failure:false;rate_limited:true;input_truncated:false;waf_error:false")] NormalRateLimited,
        [Description("waf_version;event_rules_version;rule_triggered:false;request_blocked:false;waf_timeout:true;block_failure:false;rate_limited:true;input_truncated:false;waf_error:false")] NormalWafTimeoutRateLimited,
        [Description("waf_version;event_rules_version;rule_triggered:false;request_blocked:false;waf_timeout:false;block_failure:false;rate_limited:false;input_truncated:true;waf_error:false")] NormalInputTruncated,
        [Description("waf_version;event_rules_version;rule_triggered:false;request_blocked:false;waf_timeout:true;block_failure:false;rate_limited:false;input_truncated:true;waf_error:false")] NormalWafTimeoutInputTruncated,
        [Description("waf_version;event_rules_version;rule_triggered:false;request_blocked:false;waf_timeout:false;block_failure:false;rate_limited:true;input_truncated:true;waf_error:false")] NormalRateLimitedInputTruncated,
        [Description("waf_version;event_rules_version;rule_triggered:false;request_blocked:false;waf_timeout:true;block_failure:false;rate_limited:true;input_truncated:true;waf_error:false")] NormalWafTimeoutRateLimitedInputTruncated,
        [Description("waf_version;event_rules_version;rule_triggered:false;request_blocked:false;waf_timeout:false;block_failure:false;rate_limited:false;input_truncated:false;waf_error:true")] NormalWafError,
        [Description("waf_version;event_rules_version;rule_triggered:false;request_blocked:false;waf_timeout:true;block_failure:false;rate_limited:false;input_truncated:false;waf_error:true")] NormalWafTimeoutWafError,
        [Description("waf_version;event_rules_version;rule_triggered:false;request_blocked:false;waf_timeout:false;block_failure:false;rate_limited:true;input_truncated:false;waf_error:true")] NormalRateLimitedWafError,
        [Description("waf_version;event_rules_version;rule_triggered:false;request_blocked:false;waf_timeout:true;block_failure:false;rate_limited:true;input_truncated:false;waf_error:true")] NormalWafTimeoutRateLimitedWafError,
        [Description("waf_version;event_rules_version;rule_triggered:false;request_blocked:false;waf_timeout:false;block_failure:false;rate_limited:false;input_truncated:true;waf_error:true")] NormalInputTruncatedWafError,
        [Description("waf_version;event_rules_version;rule_triggered:false;request_blocked:false;waf_timeout:true;block_failure:false;rate_limited:false;input_truncated:true;waf_error:true")] NormalWafTimeoutInputTruncatedWafError,
        [Description("waf_version;event_rules_version;rule_triggered:false;request_blocked:false;waf_timeout:false;block_failure:false;rate_limited:true;input_truncated:true;waf_error:true")] NormalRateLimitedInputTruncatedWafError,
        [Description("waf_version;event_rules_version;rule_triggered:false;request_blocked:false;waf_timeout:true;block_failure:false;rate_limited:true;input_truncated:true;waf_error:true")] NormalWafTimeoutRateLimitedInputTruncatedWafError,
        [Description("waf_version;event_rules_version;rule_triggered:true;request_blocked:false;waf_timeout:false;block_failure:false;rate_limited:false;input_truncated:false;waf_error:false")] RuleTriggered,
        [Description("waf_version;event_rules_version;rule_triggered:true;request_blocked:false;waf_timeout:true;block_failure:false;rate_limited:false;input_truncated:false;waf_error:false")] RuleTriggeredWafTimeout,
        [Description("waf_version;event_rules_version;rule_triggered:true;request_blocked:false;waf_timeout:false;block_failure:false;rate_limited:true;input_truncated:false;waf_error:false")] RuleTriggeredRateLimited,
        [Description("waf_version;event_rules_version;rule_triggered:true;request_blocked:false;waf_timeout:true;block_failure:false;rate_limited:true;input_truncated:false;waf_error:false")] RuleTriggeredWafTimeoutRateLimited,
        [Description("waf_version;event_rules_version;rule_triggered:true;request_blocked:false;waf_timeout:false;block_failure:false;rate_limited:false;input_truncated:true;waf_error:false")] RuleTriggeredInputTruncated,
        [Description("waf_version;event_rules_version;rule_triggered:true;request_blocked:false;waf_timeout:true;block_failure:false;rate_limited:false;input_truncated:true;waf_error:false")] RuleTriggeredWafTimeoutInputTruncated,
        [Description("waf_version;event_rules_version;rule_triggered:true;request_blocked:false;waf_timeout:false;block_failure:false;rate_limited:true;input_truncated:true;waf_error:false")] RuleTriggeredRateLimitedInputTruncated,
        [Description("waf_version;event_rules_version;rule_triggered:true;request_blocked:false;waf_timeout:true;block_failure:false;rate_limited:true;input_truncated:true;waf_error:false")] RuleTriggeredWafTimeoutRateLimitedInputTruncated,
        [Description("waf_version;event_rules_version;rule_triggered:true;request_blocked:false;waf_timeout:false;block_failure:false;rate_limited:false;input_truncated:false;waf_error:true")] RuleTriggeredWafError,
        [Description("waf_version;event_rules_version;rule_triggered:true;request_blocked:false;waf_timeout:true;block_failure:false;rate_limited:false;input_truncated:false;waf_error:true")] RuleTriggeredWafTimeoutWafError,
        [Description("waf_version;event_rules_version;rule_triggered:true;request_blocked:false;waf_timeout:false;block_failure:false;rate_limited:true;input_truncated:false;waf_error:true")] RuleTriggeredRateLimitedWafError,
        [Description("waf_version;event_rules_version;rule_triggered:true;request_blocked:false;waf_timeout:true;block_failure:false;rate_limited:true;input_truncated:false;waf_error:true")] RuleTriggeredWafTimeoutRateLimitedWafError,
        [Description("waf_version;event_rules_version;rule_triggered:true;request_blocked:false;waf_timeout:false;block_failure:false;rate_limited:false;input_truncated:true;waf_error:true")] RuleTriggeredInputTruncatedWafError,
        [Description("waf_version;event_rules_version;rule_triggered:true;request_blocked:false;waf_timeout:true;block_failure:false;rate_limited:false;input_truncated:true;waf_error:true")] RuleTriggeredWafTimeoutInputTruncatedWafError,
        [Description("waf_version;event_rules_version;rule_triggered:true;request_blocked:false;waf_timeout:false;block_failure:false;rate_limited:true;input_truncated:true;waf_error:true")] RuleTriggeredRateLimitedInputTruncatedWafError,
        [Description("waf_version;event_rules_version;rule_triggered:true;request_blocked:false;waf_timeout:true;block_failure:false;rate_limited:true;input_truncated:true;waf_error:true")] RuleTriggeredWafTimeoutRateLimitedInputTruncatedWafError,
        [Description("waf_version;event_rules_version;rule_triggered:true;request_blocked:true;waf_timeout:false;block_failure:false;rate_limited:false;input_truncated:false;waf_error:false")] Blocked,
        [Description("waf_version;event_rules_version;rule_triggered:true;request_blocked:true;waf_timeout:true;block_failure:false;rate_limited:false;input_truncated:false;waf_error:false")] BlockedWafTimeout,
        [Description("waf_version;event_rules_version;rule_triggered:true;request_blocked:true;waf_timeout:false;block_failure:false;rate_limited:true;input_truncated:false;waf_error:false")] BlockedRateLimited,
        [Description("waf_version;event_rules_version;rule_triggered:true;request_blocked:true;waf_timeout:true;block_failure:false;rate_limited:true;input_truncated:false;waf_error:false")] BlockedWafTimeoutRateLimited,
        [Description("waf_version;event_rules_version;rule_triggered:true;request_blocked:true;waf_timeout:false;block_failure:false;rate_limited:false;input_truncated:true;waf_error:false")] BlockedInputTruncated,
        [Description("waf_version;event_rules_version;rule_triggered:true;request_blocked:true;waf_timeout:true;block_failure:false;rate_limited:false;input_truncated:true;waf_error:false")] BlockedWafTimeoutInputTruncated,
        [Description("waf_version;event_rules_version;rule_triggered:true;request_blocked:true;waf_timeout:false;block_failure:false;rate_limited:true;input_truncated:true;waf_error:false")] BlockedRateLimitedInputTruncated,
        [Description("waf_version;event_rules_version;rule_triggered:true;request_blocked:true;waf_timeout:true;block_failure:false;rate_limited:true;input_truncated:true;waf_error:false")] BlockedWafTimeoutRateLimitedInputTruncated,
        [Description("waf_version;event_rules_version;rule_triggered:true;request_blocked:true;waf_timeout:false;block_failure:false;rate_limited:false;input_truncated:false;waf_error:true")] BlockedWafError,
        [Description("waf_version;event_rules_version;rule_triggered:true;request_blocked:true;waf_timeout:true;block_failure:false;rate_limited:false;input_truncated:false;waf_error:true")] BlockedWafTimeoutWafError,
        [Description("waf_version;event_rules_version;rule_triggered:true;request_blocked:true;waf_timeout:false;block_failure:false;rate_limited:true;input_truncated:false;waf_error:true")] BlockedRateLimitedWafError,
        [Description("waf_version;event_rules_version;rule_triggered:true;request_blocked:true;waf_timeout:true;block_failure:false;rate_limited:true;input_truncated:false;waf_error:true")] BlockedWafTimeoutRateLimitedWafError,
        [Description("waf_version;event_rules_version;rule_triggered:true;request_blocked:true;waf_timeout:false;block_failure:false;rate_limited:false;input_truncated:true;waf_error:true")] BlockedInputTruncatedWafError,
        [Description("waf_version;event_rules_version;rule_triggered:true;request_blocked:true;waf_timeout:true;block_failure:false;rate_limited:false;input_truncated:true;waf_error:true")] BlockedWafTimeoutInputTruncatedWafError,
        [Description("waf_version;event_rules_version;rule_triggered:true;request_blocked:true;waf_timeout:false;block_failure:false;rate_limited:true;input_truncated:true;waf_error:true")] BlockedRateLimitedInputTruncatedWafError,
        [Description("waf_version;event_rules_version;rule_triggered:true;request_blocked:true;waf_timeout:true;block_failure:false;rate_limited:true;input_truncated:true;waf_error:true")] BlockedWafTimeoutRateLimitedInputTruncatedWafError,
        [Description("waf_version;event_rules_version;rule_triggered:true;request_blocked:false;waf_timeout:false;block_failure:true;rate_limited:false;input_truncated:false;waf_error:false")] BlockFailure,
        [Description("waf_version;event_rules_version;rule_triggered:true;request_blocked:false;waf_timeout:true;block_failure:true;rate_limited:false;input_truncated:false;waf_error:false")] BlockFailureWafTimeout,
        [Description("waf_version;event_rules_version;rule_triggered:true;request_blocked:false;waf_timeout:false;block_failure:true;rate_limited:true;input_truncated:false;waf_error:false")] BlockFailureRateLimited,
        [Description("waf_version;event_rules_version;rule_triggered:true;request_blocked:false;waf_timeout:true;block_failure:true;rate_limited:true;input_truncated:false;waf_error:false")] BlockFailureWafTimeoutRateLimited,
        [Description("waf_version;event_rules_version;rule_triggered:true;request_blocked:false;waf_timeout:false;block_failure:true;rate_limited:false;input_truncated:true;waf_error:false")] BlockFailureInputTruncated,
        [Description("waf_version;event_rules_version;rule_triggered:true;request_blocked:false;waf_timeout:true;block_failure:true;rate_limited:false;input_truncated:true;waf_error:false")] BlockFailureWafTimeoutInputTruncated,
        [Description("waf_version;event_rules_version;rule_triggered:true;request_blocked:false;waf_timeout:false;block_failure:true;rate_limited:true;input_truncated:true;waf_error:false")] BlockFailureRateLimitedInputTruncated,
        [Description("waf_version;event_rules_version;rule_triggered:true;request_blocked:false;waf_timeout:true;block_failure:true;rate_limited:true;input_truncated:true;waf_error:false")] BlockFailureWafTimeoutRateLimitedInputTruncated,
        [Description("waf_version;event_rules_version;rule_triggered:true;request_blocked:false;waf_timeout:false;block_failure:true;rate_limited:false;input_truncated:false;waf_error:true")] BlockFailureWafError,
        [Description("waf_version;event_rules_version;rule_triggered:true;request_blocked:false;waf_timeout:true;block_failure:true;rate_limited:false;input_truncated:false;waf_error:true")] BlockFailureWafTimeoutWafError,
        [Description("waf_version;event_rules_version;rule_triggered:true;request_blocked:false;waf_timeout:false;block_failure:true;rate_limited:true;input_truncated:false;waf_error:true")] BlockFailureRateLimitedWafError,
        [Description("waf_version;event_rules_version;rule_triggered:true;request_blocked:false;waf_timeout:true;block_failure:true;rate_limited:true;input_truncated:false;waf_error:true")] BlockFailureWafTimeoutRateLimitedWafError,
        [Description("waf_version;event_rules_version;rule_triggered:true;request_blocked:false;waf_timeout:false;block_failure:true;rate_limited:false;input_truncated:true;waf_error:true")] BlockFailureInputTruncatedWafError,
        [Description("waf_version;event_rules_version;rule_triggered:true;request_blocked:false;waf_timeout:true;block_failure:true;rate_limited:false;input_truncated:true;waf_error:true")] BlockFailureWafTimeoutInputTruncatedWafError,
        [Description("waf_version;event_rules_version;rule_triggered:true;request_blocked:false;waf_timeout:false;block_failure:true;rate_limited:true;input_truncated:true;waf_error:true")] BlockFailureRateLimitedInputTruncatedWafError,
        [Description("waf_version;event_rules_version;rule_triggered:true;request_blocked:false;waf_timeout:true;block_failure:true;rate_limited:true;input_truncated:true;waf_error:true")] BlockFailureWafTimeoutRateLimitedInputTruncatedWafError,
    }

    public enum WafError
    {
        // CAUTION: waf_version should aways be placed in first position
        [Description("waf_version;event_rules_version;waf_error:-127")] BindingError,
        [Description("waf_version;event_rules_version;waf_error:-3")] Internal,
        [Description("waf_version;event_rules_version;waf_error:-2")] InvalidObject,
        [Description("waf_version;event_rules_version;waf_error:-1")] InvalidArgument,
    }

    public enum WafStatus
    {
        [Description("waf_version;event_rules_version;success:true")] Success,
        [Description("waf_version;event_rules_version;success:false")] Error
    }

    public enum ApiSecFramework
    {
        [Description("framework:aspnet_core")] AspNetCore,
        [Description("framework:aspnet")] AspNet,
        [Description("framework:unknown")] Unknown,
    }

    public enum WafConfigAction
    {
        [Description("waf_version;event_rules_version;action:init")] Init,
        [Description("waf_version;event_rules_version;action:update")] Update
    }

    public enum UserEventSdk
    {
        [Description("event_type:login_success;sdk_version:v1")] UserEventLoginSuccessSdkV1,
        [Description("event_type:login_success;sdk_version:v2")] UserEventLoginSuccessSdkV2,
        [Description("event_type:login_failure;sdk_version:v1")] UserEventFailureSdkV1,
        [Description("event_type:login_failure;sdk_version:v2")] UserEventFailureSdkV2,
        [Description("event_type:custom;sdk_version:v1")] UserEventCustomSdkV1,
    }

    [EnumExtensions]
    public enum RaspRuleType
    {
        [Description("waf_version;event_rules_version;rule_type:lfi")] Lfi = 0,
        [Description("waf_version;event_rules_version;rule_type:ssrf")] Ssrf = 1,
        [Description("waf_version;event_rules_version;rule_type:sql_injection")] SQlI = 2,
        [Description("waf_version;event_rules_version;rule_type:command_injection;rule_variant:shell")] CommandInjectionShell = 3,
        [Description("waf_version;event_rules_version;rule_type:command_injection;rule_variant:exec")] CommandInjectionExec = 4,
    }

    [EnumExtensions]
    public enum RaspRuleTypeMatch
    {
        [Description("waf_version;event_rules_version;block:success;rule_type:lfi")] LfiSuccess = 0,
        [Description("waf_version;event_rules_version;block:success;rule_type:ssrf")] SsrfSuccess = 1,
        [Description("waf_version;event_rules_version;block:success;rule_type:sql_injection")] SQlISuccess = 2,
        [Description("waf_version;event_rules_version;block:success;rule_type:command_injection;rule_variant:shell")] CommandInjectionShellSuccess = 3,
        [Description("waf_version;event_rules_version;block:success;rule_type:command_injection;rule_variant:exec")] CommandInjectionExecSuccess = 4,
        [Description("waf_version;event_rules_version;block:failure;rule_type:lfi")] LfiFailure = 5,
        [Description("waf_version;event_rules_version;block:failure;rule_type:ssrf")] SsrfFailure = 6,
        [Description("waf_version;event_rules_version;block:failure;rule_type:sql_injection")] SQlIFailure = 7,
        [Description("waf_version;event_rules_version;block:failure;rule_type:command_injection;rule_variant:shell")] CommandInjectionShellFailure = 8,
        [Description("waf_version;event_rules_version;block:failure;rule_type:command_injection;rule_variant:exec")] CommandInjectionExecFailure = 9,
        [Description("waf_version;event_rules_version;block:irrelevant;rule_type:lfi")] LfiIrrelevant = 10,
        [Description("waf_version;event_rules_version;block:irrelevant;rule_type:ssrf")] SsrfIrrelevant = 11,
        [Description("waf_version;event_rules_version;block:irrelevant;rule_type:sql_injection")] SQlIIrrelevant = 12,
        [Description("waf_version;event_rules_version;block:irrelevant;rule_type:command_injection;rule_variant:shell")] CommandInjectionShellIrrelevant = 13,
        [Description("waf_version;event_rules_version;block:irrelevant;rule_type:command_injection;rule_variant:exec")] CommandInjectionExecIrrelevant = 14,
    }

    public enum RaspError
    {
        // CAUTION: waf_version should aways be placed in first position
        [Description("waf_version;event_rules_version;waf_error:-127;rule_type:lfi")] LfiBindingError = 0,
        [Description("waf_version;event_rules_version;waf_error:-127;rule_type:ssrf")] SsrfBindingError = 1,
        [Description("waf_version;event_rules_version;waf_error:-127;rule_type:sql_injection")] SQlIBindingError = 2,
        [Description("waf_version;event_rules_version;waf_error:-127;rule_type:command_injection;rule_variant:shell")] CommandInjectionShellBindingError = 3,
        [Description("waf_version;event_rules_version;waf_error:-127;rule_type:command_injection;rule_variant:exec")] CommandInjectionExecBindingError = 4,
        [Description("waf_version;event_rules_version;waf_error:-3;rule_type:lfi")] LfiInternal = 5,
        [Description("waf_version;event_rules_version;waf_error:-3;rule_type:ssrf")] SsrfInternal = 6,
        [Description("waf_version;event_rules_version;waf_error:-3;rule_type:sql_injection")] SQlIInternal = 7,
        [Description("waf_version;event_rules_version;waf_error:-3;rule_type:command_injection;rule_variant:shell")] CommandInjectionShellInternal = 8,
        [Description("waf_version;event_rules_version;waf_error:-3;rule_type:command_injection;rule_variant:exec")] CommandInjectionExecInternal = 9,
        [Description("waf_version;event_rules_version;waf_error:-2;rule_type:lfi")] LfiInvalidObject = 10,
        [Description("waf_version;event_rules_version;waf_error:-2;rule_type:ssrf")] SsrfInvalidObject = 11,
        [Description("waf_version;event_rules_version;waf_error:-2;rule_type:sql_injection")] SQlIInvalidObject = 12,
        [Description("waf_version;event_rules_version;waf_error:-2;rule_type:command_injection;rule_variant:shell")] CommandInjectionShellInvalidObject = 13,
        [Description("waf_version;event_rules_version;waf_error:-2;rule_type:command_injection;rule_variant:exec")] CommandInjectionExecInvalidObject = 14,
        [Description("waf_version;event_rules_version;waf_error:-1;rule_type:lfi")] LfiInvalidArgument = 15,
        [Description("waf_version;event_rules_version;waf_error:-1;rule_type:ssrf")] SsrfInvalidArgument = 16,
        [Description("waf_version;event_rules_version;waf_error:-1;rule_type:sql_injection")] SQlIInvalidArgument = 17,
        [Description("waf_version;event_rules_version;waf_error:-1;rule_type:command_injection;rule_variant:shell")] CommandInjectionShellInvalidArgument = 18,
        [Description("waf_version;event_rules_version;waf_error:-1;rule_type:command_injection;rule_variant:exec")] CommandInjectionExecInvalidArgument = 19,
    }

    /// <summary>
    /// Tags for rasp.rule.skipped. Unlike the other RASP metrics this one carries neither waf_version
    /// nor event_rules_version: the evaluation is skipped before the WAF is reached, so there isn't
    /// necessarily a WAF instance to report a version for.
    /// </summary>
    public enum RaspRuleTypeSkipped
    {
        [Description("reason:after-request;rule_type:lfi")] LfiAfterRequest = 0,
        [Description("reason:after-request;rule_type:ssrf")] SsrfAfterRequest = 1,
        [Description("reason:after-request;rule_type:sql_injection")] SQlIAfterRequest = 2,
        [Description("reason:after-request;rule_type:command_injection;rule_variant:shell")] CommandInjectionShellAfterRequest = 3,
        [Description("reason:after-request;rule_type:command_injection;rule_variant:exec")] CommandInjectionExecAfterRequest = 4,
        [Description("reason:out-of-request;rule_type:lfi")] LfiOutOfRequest = 5,
        [Description("reason:out-of-request;rule_type:ssrf")] SsrfOutOfRequest = 6,
        [Description("reason:out-of-request;rule_type:sql_injection")] SQlIOutOfRequest = 7,
        [Description("reason:out-of-request;rule_type:command_injection;rule_variant:shell")] CommandInjectionShellOutOfRequest = 8,
        [Description("reason:out-of-request;rule_type:command_injection;rule_variant:exec")] CommandInjectionExecOutOfRequest = 9,
    }

    public enum TruncationReason
    {
        // The tag is the bitfield of the telemetry RFC: 1 string too long, 2 list or map too large, 4 object too deep.
        // The values are the flags minus one, as the generator indexes the tags by value.
        [Description("truncation_reason:1")] StringTooLong = 0,
        [Description("truncation_reason:2")] ListOrMapTooLarge = 1,
        [Description("truncation_reason:3")] StringTooLongAndListOrMapTooLarge = 2,
        [Description("truncation_reason:4")] ObjectTooDeep = 3,
        [Description("truncation_reason:5")] StringTooLongAndObjectTooDeep = 4,
        [Description("truncation_reason:6")] ListOrMapTooLargeAndObjectTooDeep = 5,
        [Description("truncation_reason:7")] StringTooLongAndListOrMapTooLargeAndObjectTooDeep = 6,
    }

    [EnumExtensions]
    public enum IastSourceType
    {
        [Description("source_type:http.request.body")] RequestBody = 0,
        [Description("source_type:http.request.path")] RequestPath = 1,
        [Description("source_type:http.request.parameter.name")] RequestParameterName = 2,
        [Description("source_type:http.request.parameter")] RequestParameterValue = 3,
        [Description("source_type:http.request.path.parameter")] RoutedParameterValue = 4,
        [Description("source_type:http.request.header")] RequestHeaderValue = 5,
        [Description("source_type:http.request.header.name")] RequestHeaderName = 6,
        [Description("source_type:http.request.query")] RequestQuery = 7,
        [Description("source_type:http.request.cookie.name")] CookieName = 8,
        [Description("source_type:http.request.cookie.value")] CookieValue = 9,
        [Description("source_type:http.request.matrix.parameter")] MatrixParameter = 10,
        [Description("source_type:http.request.uri")] RequestUri = 11,
        [Description("source_type:grpc.request.body")] GrpcRequestBody = 12,
        [Description("source_type:sql.row.value")] SqlRowValue = 13,
    }

    [EnumExtensions]
    public enum IastVulnerabilityType
    {
        [Description("vulnerability_type:none")] None = 0,
        [Description("vulnerability_type:weak_cipher")] WeakCipher = 1,
        [Description("vulnerability_type:weak_hash")] WeakHash = 2,
        [Description("vulnerability_type:sql_injection")] SqlInjection = 3,
        [Description("vulnerability_type:command_injection")] CommandInjection = 4,
        [Description("vulnerability_type:path_traversal")] PathTraversal = 5,
        [Description("vulnerability_type:ldap_injection")] LdapInjection = 6,
        [Description("vulnerability_type:ssrf")] Ssrf = 7,
        [Description("vulnerability_type:unvalidated_redirect")] UnvalidatedRedirect = 8,
        [Description("vulnerability_type:insecure_cookie")] InsecureCookie = 9,
        [Description("vulnerability_type:no_httponly_cookie")] NoHttpOnlyCookie = 10,
        [Description("vulnerability_type:no_samesite_cookie")] NoSameSiteCookie = 11,
        [Description("vulnerability_type:weak_randomness")] WeakRandomness = 12,
        [Description("vulnerability_type:hardcoded_secret")] HardcodedSecret = 13,
        [Description("vulnerability_type:xcontenttype_header_missing")] XContentTypeHeaderMissing = 14,
        [Description("vulnerability_type:trust_boundary_violation")] TrustBoundaryViolation = 15,
        [Description("vulnerability_type:hsts_header_missing")] HstsHeaderMissing = 16,
        [Description("vulnerability_type:header_injection")] HeaderInjection = 17,
        [Description("vulnerability_type:stacktrace_leak")] StackTraceLeak = 18,
        [Description("vulnerability_type:nosql_mongodb_injection")] NoSqlMongoDbInjection = 19,
        [Description("vulnerability_type:xpath_injection")] XPathInjection = 20,
        [Description("vulnerability_type:reflection_injection")] ReflectionInjection = 21,
        [Description("vulnerability_type:insecure_auth_protocol")] InsecureAuthProtocol = 22,
        [Description("vulnerability_type:xss")] Xss = 23,
        [Description("vulnerability_type:directory_listing_leak")] DirectoryListingLeak = 24,
        [Description("vulnerability_type:session_timeout")] SessionTimeout = 25,
        [Description("vulnerability_type:email_html_injection")] EmailHtmlInjection = 26,
    }

    public enum AuthenticationFrameworkWithEventType
    {
        [Description("framework:aspnetcore_identity;event_type:login_success")] AspNetCoreIdentityLoginSuccess,
        [Description("framework:aspnetcore_identity;event_type:login_failure")] AspNetCoreIdentityLoginFailure,
        [Description("framework:aspnetcore_identity;event_type:signup")] AspNetCoreIdentitySignup,
        [Description("framework:unknown;event_type:signup")] Unknown,
    }

    internal enum Protocol
    {
        [Description("protocol:grpc")] Grpc,
        [Description("protocol:http")] Http,
    }

    internal enum MetricEncoding
    {
        [Description("encoding:protobuf")] Protobuf,
        [Description("encoding:json")] Json,
    }

    // Note that these tags need to remain in sync with StatsCardinalityReporter.StatsdTags.Tags
    // (both order and values)
    [EnumExtensions]
    internal enum CollapsedStatsFields
    {
        [Description("")] None,
        [Description("collapsed:whole_key")] WholeKey,

        [Description("collapsed:resource")] Resource,
        [Description("collapsed:http_endpoint")] HttpEndpoint,
        [Description("collapsed:peer_tags")] PeerTags,
        [Description("collapsed:additional_metric_tags")] AdditionalMetricTags,

        [Description("collapsed:resource;collapsed:http_endpoint")] ResourceAndHttpEndpoint,
        [Description("collapsed:resource;collapsed:peer_tags")] ResourceAndPeerTags,
        [Description("collapsed:resource;collapsed:additional_metric_tags")] ResourceAndAdditionalMetricTags,

        [Description("collapsed:http_endpoint;collapsed:peer_tags")] HttpEndpointAndPeerTags,
        [Description("collapsed:http_endpoint;collapsed:additional_metric_tags")] HttpEndpointAndAdditionalMetricTags,
        [Description("collapsed:peer_tags;collapsed:additional_metric_tags")] PeerTagsAndAdditionalMetricTags,

        [Description("collapsed:resource;collapsed:http_endpoint;collapsed:peer_tags")] ResourceAndHttpEndpointAndPeerTags,
        [Description("collapsed:resource;collapsed:http_endpoint;collapsed:additional_metric_tags")] ResourceAndHttpEndpointAndAdditionalMetricTags,
        [Description("collapsed:resource;collapsed:peer_tags;collapsed:additional_metric_tags")] ResourceAndPeerTagsAndAdditionalMetricTags,
        [Description("collapsed:http_endpoint;collapsed:peer_tags;collapsed:additional_metric_tags")] HttpEndpointAndPeerTagsAndAdditionalMetricTags,

        [Description("collapsed:resource;collapsed:http_endpoint;collapsed:peer_tags;collapsed:additional_metric_tags")] ResourceAndHttpEndpointAndPeerTagsAndAdditionalMetricTags,
    }

    internal enum OversizedStatsFields
    {
        [Description("")] None,
        [Description("oversized:additional_metric_tags")] AdditionalMetricTags,
    }

    public enum CIVisibilityTestFramework
    {
        [Description("test_framework:xunit")] XUnit,
        [Description("test_framework:nunit")] NUnit,
        [Description("test_framework:mstest")] MSTest,
        [Description("test_framework:benchmarkdotnet")] BenchmarkDotNet,
        [Description("test_framework:unknown")] Unknown,
    }

    public enum CIVisibilityTestingEventTypeWithCodeOwnerAndSupportedCiAndBenchmark
    {
        [Description("event_type:test")] Test,
        [Description("event_type:test;is_benchmark")] Test_IsBenchmark,
        [Description("event_type:suite")] Suite,
        [Description("event_type:module")] Module,
        [Description("event_type:session")] Session_NoCodeOwner_IsSupportedCi,
        [Description("event_type:session;is_unsupported_ci")] Session_NoCodeOwner_UnsupportedCi,
        [Description("event_type:session;has_codeowner;is_unsupported_ci")] Session_HasCodeOwner_UnsupportedCi,
        [Description("event_type:session;has_codeowner")] Session_HasCodeOwner_IsSupportedCi,
    }

    public enum CIVisibilityTestingEventTypeWithCodeOwnerAndSupportedCiAndBenchmarkAndEarlyFlakeDetectionAndRum
    {
        [Description("event_type:test")] Test,
        [Description("event_type:test;is_benchmark")] Test_IsBenchmark,
        [Description("event_type:suite")] Suite,
        [Description("event_type:module")] Module,
        // ...
        [Description("event_type:session")] Session_NoCodeOwner_IsSupportedCi_WithoutAgentlessLog,
        [Description("event_type:session;is_unsupported_ci")] Session_NoCodeOwner_UnsupportedCi_WithoutAgentlessLog,
        [Description("event_type:session;has_codeowner;is_unsupported_ci")] Session_HasCodeOwner_UnsupportedCi_WithoutAgentlessLog,
        [Description("event_type:session;has_codeowner")] Session_HasCodeOwner_IsSupportedCi_WithoutAgentlessLog,
        // ...
        [Description("event_type:session;agentless_log_submission_enabled")] Session_NoCodeOwner_IsSupportedCi_WithAgentlessLog,
        [Description("event_type:session;is_unsupported_ci;agentless_log_submission_enabled")] Session_NoCodeOwner_UnsupportedCi_WithAgentlessLog,
        [Description("event_type:session;has_codeowner;is_unsupported_ci;agentless_log_submission_enabled")] Session_HasCodeOwner_UnsupportedCi_WithAgentlessLog,
        [Description("event_type:session;has_codeowner;agentless_log_submission_enabled")] Session_HasCodeOwner_IsSupportedCi_WithAgentlessLog,
        // ...
        [Description("event_type:test;is_new:true")] Test_EFDTestIsNew,
        [Description("event_type:test;is_new:true;early_flake_detection_abort_reason:slow")] Test_EFDTestIsNew_EFDTestAbortSlow,
        [Description("event_type:test;browser_driver:selenium")] Test_BrowserDriverSelenium,
        [Description("event_type:test;is_new:true;browser_driver:selenium")] Test_EFDTestIsNew_BrowserDriverSelenium,
        [Description("event_type:test;is_new:true;early_flake_detection_abort_reason:slow;browser_driver:selenium")] Test_EFDTestIsNew_EFDTestAbortSlow_BrowserDriverSelenium,
        [Description("event_type:test;browser_driver:selenium;is_rum:true")] Test_BrowserDriverSelenium_IsRum,
        [Description("event_type:test;is_new:true;browser_driver:selenium;is_rum:true")] Test_EFDTestIsNew_BrowserDriverSelenium_IsRum,
        [Description("event_type:test;is_new:true;early_flake_detection_abort_reason:slow;browser_driver:selenium;is_rum:true")] Test_EFDTestIsNew_EFDTestAbortSlow_BrowserDriverSelenium_IsRum,
    }

    public enum CIVisibilityTestingEventTypeRetryReason
    {
        [Description("")] None,
        [Description("retry_reason:efd")] EarlyFlakeDetection,
        [Description("retry_reason:atr")] AutomaticTestRetry,
    }

    public enum CIVisibilityTestingEventTypeTestManagementQuarantinedOrDisabled
    {
        [Description("")] None,
        [Description("is_quarantined:true")] IsQuarantined,
        [Description("is_disabled:true")] IsDisabled,
    }

    public enum CIVisibilityTestingEventTypeTestManagementAttemptToFix
    {
        [Description("")] None,
        [Description("is_attempt_to_fix:true")] IsAttemptToFix,
        [Description("is_attempt_to_fix:true;has_failed_all_retries:true")] AttemptToFixHasFailedAllRetries,
    }

    public enum CIVisibilityCoverageLibrary
    {
        [Description("library:custom")] Custom,
        [Description("library:unknown")] Unknown,
    }

    public enum CIVisibilityTestingEventType
    {
        [Description("event_type:test")] Test,
        [Description("event_type:suite")] Suite,
        [Description("event_type:module")] Module,
        [Description("event_type:session")] Session,
    }

    public enum CIVisibilityEndpoints
    {
        [Description("endpoint:test_cycle")] TestCycle,
        [Description("endpoint:code_coverage")] CodeCoverage,
    }

    public enum CIVisibilityEndpointAndCompression
    {
        [Description("endpoint:test_cycle")] TestCycleUncompressed,
        [Description("endpoint:test_cycle;rq_compressed:true")] TestCycleRequestCompressed,
        [Description("endpoint:code_coverage")] CodeCoverageUncompressed,
        [Description("endpoint:code_coverage;rq_compressed:true")] CodeCoverageRequestCompressed,
    }

    public enum CIVisibilityErrorType
    {
        [Description("error_type:timeout")] Timeout,
        [Description("error_type:network")] Network,
        [Description("error_type:status_code")] StatusCode,
        [Description("error_type:status_code_4xx_response")] StatusCode4xx,
        [Description("error_type:status_code_5xx_response")] StatusCode5xx,
        [Description("error_type:status_code_4xx_response;status_code:400")] StatusCode400,
        [Description("error_type:status_code_4xx_response;status_code:401")] StatusCode401,
        [Description("error_type:status_code_4xx_response;status_code:403")] StatusCode403,
        [Description("error_type:status_code_4xx_response;status_code:404")] StatusCode404,
        [Description("error_type:status_code_4xx_response;status_code:408")] StatusCode408,
        [Description("error_type:status_code_4xx_response;status_code:429")] StatusCode429,
    }

    public enum CIVisibilityCommands
    {
        [Description("command:get_repository")] GetRepository,
        [Description("command:get_branch")] GetBranch,
        [Description("command:get_remote")] GetRemote,
        [Description("command:get_head")] GetHead,
        [Description("command:check_shallow")] CheckShallow,
        [Description("command:unshallow")] Unshallow,
        [Description("command:get_local_commits")] GetLocalCommits,
        [Description("command:get_objects")] GetObjects,
        [Description("command:pack_objects")] PackObjects,
        [Description("command:diff")] Diff,
        [Description("command:verify_branch_exists")] VerifyBranchExists,
        [Description("command:get_symbolic_ref")] GetSymbolicRef,
        [Description("command:show_ref")] ShowRef,
        [Description("command:build_candidate_list")] BuildCandidateList,
        [Description("command:merge_base")] MergeBase,
        [Description("command:rev_list")] RevList,
        [Description("command:ls_remote")] LsRemote,
        [Description("command:fetch")] Fetch
    }

    public enum CIVisibilityExitCodes
    {
        [Description("exit_code:missing")] Missing,
        [Description("exit_code:unknown")] Unknown,
        [Description("exit_code:-1")] ECMinus1,
        [Description("exit_code:1")] EC1,
        [Description("exit_code:2")] EC2,
        [Description("exit_code:127")] EC127,
        [Description("exit_code:128")] EC128,
        [Description("exit_code:129")] EC129,
    }

    public enum CIVisibilitySettingsResponse_CoverageFeature
    {
        [Description("coverage_enabled:true")] Enabled,
        [Description("coverage_enabled:false")] Disabled,
    }

    public enum CIVisibilitySettingsResponse_ItrSkippingFeature
    {
        [Description("itrskip_enabled:true")] Enabled,
        [Description("itrskip_enabled:false")] Disabled,
    }

    public enum CIVisibilitySettingsResponse_EarlyFlakeDetectionFeature
    {
        [Description("early_flake_detection_enabled:true")] Enabled,
        [Description("early_flake_detection_enabled:false")] Disabled,
    }

    public enum CIVisibilitySettingsResponse_FlakyTestRetriesFeature
    {
        [Description("flaky_test_retries_enabled:true")] Enabled,
        [Description("flaky_test_retries_enabled:false")] Disabled,
    }

    public enum CIVisibilitySettingsResponse_KnownTestsFeature
    {
        [Description("known_tests_enabled:true")] Enabled,
        [Description("known_tests_enabled:false")] Disabled,
    }

    public enum CIVisibilitySettingsResponse_TestManagementFeature
    {
        [Description("test_management_enabled:true")] Enabled,
        [Description("test_management_enabled:false")] Disabled,
    }

    public enum CIVisibilityDynamicFlakyRetryBuckets
    {
        [Description("")] Default,
        [Description("has_custom_buckets:true")] Custom,
    }

    public enum CIVisibilityRequestCompressed
    {
        [Description("")] Uncompressed,
        [Description("rq_compressed:true")] Compressed,
    }

    public enum CIVisibilityResponseCompressed
    {
        [Description("")] Uncompressed,
        [Description("rs_compressed:true")] Compressed,
    }

    public enum CIVisibilityTestSessionProvider
    {
        [Description("provider:unsupported")] Unsupported,
        [Description("provider:appveyor")] AppVeyor,
        [Description("provider:azp")] AzurePipelines,
        [Description("provider:bitbucket")] BitBucket,
        [Description("provider:bitrise")] Bitrise,
        [Description("provider:buildkite")] BuildKite,
        [Description("provider:circleci")] CircleCI,
        [Description("provider:codefresh")] Codefresh,
        [Description("provider:githubactions")] GithubActions,
        [Description("provider:gitlab")] Gitlab,
        [Description("provider:jenkins")] Jenkins,
        [Description("provider:teamcity")] Teamcity,
        [Description("provider:travisci")] TravisCi,
        [Description("provider:buddyci")] BuddyCi,
        [Description("provider:aws")] AwsCodePipeline,
        [Description("provider:drone")] Drone,
    }

    public enum CIVisibilityTestSessionType
    {
        [Description("")] NotAutoInjected,
        [Description("auto_injected:true")] AutoInjected,
    }

    public enum CIVisibilityTestSessionAgentlessLogSubmission
    {
        [Description("")] NotEnabled,
        [Description("agentless_log_submission_enabled:true")] Enabled,
    }
}
