// <copyright file="TracerSettings.cs" company="Datadog">
// Unless explicitly stated otherwise all files in this repository are licensed under the Apache 2 License.
// This product includes software developed at Datadog (https://www.datadoghq.com/). Copyright 2017 Datadog, Inc.
// </copyright>

#nullable enable

using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.Linq;
using Datadog.Trace.Agent;
using Datadog.Trace.AppSec;
using Datadog.Trace.ClrProfiler;
using Datadog.Trace.ClrProfiler.ServerlessInstrumentation;
using Datadog.Trace.Configuration.ConfigurationSources.Telemetry;
using Datadog.Trace.Configuration.Telemetry;
using Datadog.Trace.DataStreamsMonitoring.TransactionTracking;
using Datadog.Trace.FeatureFlags;
using Datadog.Trace.Logging;
using Datadog.Trace.Logging.DirectSubmission;
using Datadog.Trace.OtelThreadContext;
using Datadog.Trace.PlatformHelpers;
using Datadog.Trace.Propagators;
using Datadog.Trace.Sampling;
using Datadog.Trace.Serverless;
using Datadog.Trace.SourceGenerators;
using Datadog.Trace.Telemetry;
using Datadog.Trace.Telemetry.Metrics;
using Datadog.Trace.Util;

namespace Datadog.Trace.Configuration
{
    /// <summary>
    /// Contains Tracer settings.
    /// </summary>
    public partial record TracerSettings
    {
        private static readonly IDatadogLogger Log = DatadogLogging.GetLoggerFor<TracerSettings>();
        private static readonly HashSet<string> DefaultExperimentalFeatures = ["DD_TAGS", ConfigurationKeys.StatsAdditionalTags];

        private readonly Lazy<string> _fallbackApplicationName;

        [TestingOnly]
        internal TracerSettings()
            : this(null, new ConfigurationTelemetry(), new OverrideErrorLog())
        {
        }

        [TestingOnly]
        internal TracerSettings(IConfigurationSource? source, IConfigurationTelemetry? telemetry = null)
        : this(source, telemetry ?? new ConfigurationTelemetry(), new OverrideErrorLog())
        {
        }

        /// <summary>
        /// Initializes a new instance of the <see cref="TracerSettings"/> class.
        /// The "main" constructor for <see cref="TracerSettings"/> that should be used internally in the library.
        /// </summary>
        /// <param name="source">The configuration source. If <c>null</c> is provided, uses <see cref="NullConfigurationSource"/> </param>
        /// <param name="telemetry">The telemetry collection instance. Typically you should create a new <see cref="ConfigurationTelemetry"/> </param>
        /// <param name="errorLog">Used to record cases where telemetry is overridden </param>
        internal TracerSettings(IConfigurationSource? source, IConfigurationTelemetry telemetry, OverrideErrorLog errorLog)
        {
            var commaSeparator = Separators.Comma;
            source ??= NullConfigurationSource.Instance;
            ErrorLog = errorLog;
            var config = new ConfigurationBuilder(source, telemetry);

            ExperimentalFeaturesEnabled = config
                    .WithKeys(ConfigurationKeys.ExperimentalFeaturesEnabled)
                    .AsString()?.Trim() switch
                    {
                        null or "none" => new HashSet<string>(),
                        "all" => DefaultExperimentalFeatures,
#if NET6_0_OR_GREATER
                        string s => new HashSet<string>(s.Split(commaSeparator, StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)),
#else
                        string s => new HashSet<string>(s.Split(commaSeparator, StringSplitOptions.RemoveEmptyEntries).Select(x => x.Trim())),
#endif
                    };

            PropagateProcessTags = config
                                       .WithKeys(ConfigurationKeys.PropagateProcessTags)
                                       .AsBool(true);

            GCPFunctionSettings = new ImmutableGCPFunctionSettings(source, telemetry);
            IsRunningInGCPFunctions = GCPFunctionSettings.IsGCPFunction;

            var untrackedConfig = new ConfigurationBuilder(source, NullConfigurationTelemetry.Instance);

            // We don't want/need to record this value, so explicitly use null telemetry
            IsRunningInCiVisibility = untrackedConfig
                                     .WithKeys(ConfigurationKeys.CIVisibility.IsRunningInCiVisMode)
                                     .AsBool(false);

            LambdaMetadata = LambdaMetadata.Create();

            if (ImmutableAzureAppServiceSettings.IsRunningInAzureAppServices(source, telemetry))
            {
                AzureAppServiceMetadata = new ImmutableAzureAppServiceSettings(source, telemetry);
            }

            GitMetadataEnabled = config
                                .WithKeys(ConfigurationKeys.GitMetadataEnabled)
                                .AsBool(defaultValue: true);

            ApmTracingEnabled = config
                                      .WithKeys(ConfigurationKeys.ApmTracingEnabled)
                                      .AsBool(defaultValue: true);

            var otelSdkDisabledResult = GetOtelSdkDisabled(in config);
            var otelSdkDisabled = otelSdkDisabledResult.ConfigurationResult is { IsValid: true, Result: true };

            // DD_SDK_MODE=otel changes the defaults of the settings that enable OpenTelemetry mode. Explicit values still win.
            SdkMode = GetSdkMode(in config, out var invalidSdkMode);
            if (invalidSdkMode)
            {
                Log.Warning(
                    "{ConfigurationKey} is set to an invalid value. Valid values are 'datadog' and 'otel'. Using 'datadog' instead.",
                    ConfigurationKeys.SdkMode);
            }

            var otelSdkMode = SdkMode == SdkModeValues.Otel;

            // OTEL_SDK_DISABLED=true turns off OpenTelemetry mode for every signal, so DD_SDK_MODE=otel doesn't enable them either
            var otelSdkModeSignalDefaults = otelSdkMode && !otelSdkDisabled;

            // Unlike other OTEL_* settings, OTEL_SDK_DISABLED=true takes precedence over its Datadog equivalent.
            // Otherwise it's unset or invalid, so OverrideWith only uses it to report a hidden or invalid value.
            var activityListenerEnabled = config
                                         .WithKeys(ConfigurationKeys.FeatureFlags.OpenTelemetryEnabled)
                                         .AsBoolResult();
            IsActivityListenerEnabled = otelSdkDisabled
                                            ? DisableIfOtelSdkDisabled(activityListenerEnabled.ConfigurationResult is { IsValid: true, Result: true }, ConfigurationKeys.FeatureFlags.OpenTelemetryEnabled)
                                            : activityListenerEnabled.OverrideWith(in otelSdkDisabledResult, ErrorLog, defaultValue: false);

            if (otelSdkModeSignalDefaults)
            {
                IsActivityListenerEnabled = WithSdkModeDefault(in activityListenerEnabled, otelSdkMode: true);
            }

            PeerServiceTagsEnabled = config
               .WithKeys(ConfigurationKeys.PeerServiceDefaultsEnabled)
               .AsBool(defaultValue: false);
            RemoveClientServiceNamesEnabled = config
               .WithKeys(ConfigurationKeys.RemoveClientServiceNamesEnabled)
               .AsBool(defaultValue: false);
            SpanPointersEnabled = config
               .WithKeys(ConfigurationKeys.SpanPointersEnabled)
               .AsBool(defaultValue: true);
            AwsLambdaStripContextEnabled = config
               .WithKeys(ConfigurationKeys.Aws.LambdaStripContextEnabled)
               .AsBool(defaultValue: false);

            PeerServiceNameMappings = TrimConfigKeysValues(config.WithKeys(ConfigurationKeys.PeerServiceNameMappings));

            MetadataSchemaVersion = config
                                   .WithKeys(ConfigurationKeys.MetadataSchemaVersion)
                                   .GetAs(
                                        defaultValue: new DefaultResult<SchemaVersion>(SchemaVersion.V0, "V0"),
                                        converter: x => x switch
                                        {
                                            "v1" or "V1" => SchemaVersion.V1,
                                            "v0" or "V0" => SchemaVersion.V0,
                                            _ => ParsingResult<SchemaVersion>.Failure(),
                                        },
                                        validator: null);

            StatsComputationInterval = config.WithKeys(ConfigurationKeys.StatsComputationInterval).AsInt32(defaultValue: 10);

            var otelMetricsExporter = config
               .WithKeys(ConfigurationKeys.OpenTelemetry.MetricsExporter);

            OtelMetricsExporterEnabled = string.Equals(otelMetricsExporter.AsString(defaultValue: "otlp"), "otlp", StringComparison.OrdinalIgnoreCase);

            var otelExporterResult = otelMetricsExporter
               .AsBoolResult(
                    null,
                    value => value switch
                    {
                        not null when string.Equals(value, "none", StringComparison.OrdinalIgnoreCase) => ParsingResult<bool>.Success(result: false),
                        not null when string.Equals(value, "otlp", StringComparison.OrdinalIgnoreCase) => ParsingResult<bool>.Success(result: true),
                        _ => ParsingResult<bool>.Failure()
                    });

            var runtimeMetricsEnabledResult = config
                                             .WithKeys(ConfigurationKeys.RuntimeMetricsEnabled)
                                             .AsBoolResult();

            if (runtimeMetricsEnabledResult.ConfigurationResult.IsPresent && otelExporterResult.ConfigurationResult.IsPresent)
            {
                ErrorLog.LogDuplicateConfiguration(ConfigurationKeys.RuntimeMetricsEnabled, ConfigurationKeys.OpenTelemetry.MetricsExporter);
            }
            else if (otelExporterResult.ConfigurationResult is { IsPresent: true, IsValid: false })
            {
                ErrorLog.LogInvalidConfiguration(ConfigurationKeys.OpenTelemetry.MetricsExporter);
            }

#if NET6_0_OR_GREATER
            var defaultRuntimeMetrics = true;
#else
            var defaultRuntimeMetrics = false;
#endif

            if (runtimeMetricsEnabledResult.ConfigurationResult is { IsPresent: true, IsValid: true })
            {
                RuntimeMetricsEnabled = runtimeMetricsEnabledResult.WithDefault(defaultRuntimeMetrics);
            }
            else if (otelExporterResult.ConfigurationResult is { IsPresent: true, IsValid: true, Result: false })
            {
                // OTEL_METRICS_EXPORTER=none explicitly disables metrics export, which takes precedence
                // over the .NET 6+ default and disables runtime metrics.
                RuntimeMetricsEnabled = false;
            }
            else
            {
                RuntimeMetricsEnabled = runtimeMetricsEnabledResult.WithDefault(defaultRuntimeMetrics);
            }

            if (otelSdkDisabled)
            {
                // OTEL_SDK_DISABLED=true disables runtime metrics, even when DD_RUNTIME_METRICS_ENABLED=true.
                // Only warn when they were enabled explicitly, not by the .NET 6+ default.
                RuntimeMetricsEnabled = DisableIfOtelSdkDisabled(
                    runtimeMetricsEnabledResult.ConfigurationResult is { IsValid: true, Result: true },
                    ConfigurationKeys.RuntimeMetricsEnabled);
            }

            var runtimeMetricsDiagnosticsMetricsApiEnabledResult = config
                                                                  .WithKeys(ConfigurationKeys.RuntimeMetricsDiagnosticsMetricsApiEnabled)
                                                                  .AsBoolResult();

#if NET6_0_OR_GREATER
            // On .NET 8+, default to Diagnostics for all users (full metric coverage including ASP.NET Core meters).
            // On .NET 6/7, default to Diagnostics only when runtime metrics were not explicitly configured,
            // to avoid EventPipe crash/leak issues (dotnet/runtime#103480, dotnet/runtime#111368).
            // Explicit DD_RUNTIME_METRICS_ENABLED=true users on .NET 6/7 keep EventListener
            // to preserve ASP.NET Core EventCounter metrics not available via Diagnostics on < .NET 8.
            var diagnosticsDefault = !runtimeMetricsEnabledResult.ConfigurationResult.IsValid || FrameworkDescription.Instance.RuntimeVersion.Major >= 8;
            RuntimeMetricsDiagnosticsMetricsApiEnabled = runtimeMetricsDiagnosticsMetricsApiEnabledResult.WithDefault(diagnosticsDefault);
#else
            // System.Diagnostics.Metrics is not available before .NET 6, keep disabled by default
            RuntimeMetricsDiagnosticsMetricsApiEnabled = runtimeMetricsDiagnosticsMetricsApiEnabledResult.WithDefault(false);

            if (RuntimeMetricsEnabled && RuntimeMetricsDiagnosticsMetricsApiEnabled)
            {
                Log.Warning(
                    $"{ConfigurationKeys.RuntimeMetricsDiagnosticsMetricsApiEnabled} was enabled, but System.Diagnostics.Metrics is only available on .NET 6+. Using standard runtime metrics collector.");
                telemetry.Record(ConfigurationKeys.RuntimeMetricsDiagnosticsMetricsApiEnabled, false, ConfigurationOrigins.Calculated);

                RuntimeMetricsDiagnosticsMetricsApiEnabled = false;
            }
#endif

            OtelMetricExportIntervalMs = config
                            .WithKeys(ConfigurationKeys.OpenTelemetry.MetricExportIntervalMs)
                            .AsInt32(defaultValue: 10_000, validator: x => x > 0).Value;

            OtelMetricExportTimeoutMs = config
                            .WithKeys(ConfigurationKeys.OpenTelemetry.MetricExportTimeoutMs)
                            .AsInt32(defaultValue: 7_500);

            OtlpMetricsTimeoutMs = config
                            .WithKeys(ConfigurationKeys.OpenTelemetry.ExporterOtlpMetricsTimeoutMs)
                            .AsInt32(defaultValue: 10_000);

            OtlpMetricsTemporalityPreference = config
                            .WithKeys(ConfigurationKeys.OpenTelemetry.ExporterOtlpMetricsTemporalityPreference)
                            .GetAs(
                                   defaultValue: new(OtlpTemporalityPreference.Delta, "delta"),
                                   converter: x => x switch
                                   {
                                       not null when string.Equals(x, "cumulative", StringComparison.OrdinalIgnoreCase) => OtlpTemporalityPreference.Cumulative,
                                       not null when string.Equals(x, "delta", StringComparison.OrdinalIgnoreCase) => OtlpTemporalityPreference.Delta,
                                       not null when string.Equals(x, "lowmemory", StringComparison.OrdinalIgnoreCase) => OtlpTemporalityPreference.LowMemory,
                                       _ => ParsingResult<OtlpTemporalityPreference>.Failure(),
                                   },
                                   validator: null);

            OtlpLogsHeaders = config
                            .WithKeys(ConfigurationKeys.OpenTelemetry.ExporterOtlpLogsHeaders)
                            .AsRedactedDictionaryResult(separator: '=')
                            .WithDefault(new DefaultResult<IDictionary<string, string>>(new Dictionary<string, string>(), "[]"))
                            .Where(kvp => !string.IsNullOrWhiteSpace(kvp.Key))
                            .ToDictionary(kvp => kvp.Key.Trim(), kvp => Uri.UnescapeDataString(kvp.Value?.Trim() ?? string.Empty));

            OtlpLogsTimeoutMs = config
                            .WithKeys(ConfigurationKeys.OpenTelemetry.ExporterOtlpLogsTimeoutMs)
                            .AsInt32(defaultValue: 10_000);

            var otelLogsExporter = config
                    .WithKeys(ConfigurationKeys.OpenTelemetry.LogsExporter);

            var otelLogsExporterResult = otelLogsExporter
               .AsBoolResult(
                    null,
                    value => value switch
                    {
                        not null when string.Equals(value, "none", StringComparison.OrdinalIgnoreCase) => ParsingResult<bool>.Success(result: false),
                        not null when string.Equals(value, "otlp", StringComparison.OrdinalIgnoreCase) => ParsingResult<bool>.Success(result: true),
                        _ => ParsingResult<bool>.Failure()
                    });

            // Per OpenTelemetry spec, OTEL_LOGS_EXPORTER defaults to "otlp" if not set
            OtelLogsExporterEnabled = otelLogsExporterResult.ConfigurationResult switch
            {
                { IsPresent: true, IsValid: true, Result: true } => true,
                { IsPresent: true, IsValid: true, Result: false } => false,
                _ => true // Default to otlp per spec
            };

            if (otelLogsExporterResult.ConfigurationResult is { IsPresent: true, IsValid: false })
            {
                ErrorLog.LogInvalidConfiguration(ConfigurationKeys.OpenTelemetry.LogsExporter);
            }

            OpenTelemetryLogsEnabled = WithSdkModeDefault(
                config.WithKeys(ConfigurationKeys.FeatureFlags.OpenTelemetryLogsEnabled).AsBoolResult(),
                otelSdkModeSignalDefaults);

            OpenTelemetryLogsEnabled = DisableIfOtelSdkDisabled(OpenTelemetryLogsEnabled, ConfigurationKeys.FeatureFlags.OpenTelemetryLogsEnabled) && OtelLogsExporterEnabled;

            // We should also be writing telemetry for OTEL_LOGS_EXPORTER similar to OTEL_METRICS_EXPORTER, but we don't have a corresponding Datadog config
            // When we do, we can insert that here
            CustomSamplingRulesFormat = config.WithKeys(ConfigurationKeys.CustomSamplingRulesFormat)
                                              .GetAs(
                                                   defaultValue: new DefaultResult<string>(SamplingRulesFormat.Glob, "glob"),
                                                   converter: value =>
                                                   {
                                                       // We intentionally report invalid values as "valid" in the converter,
                                                       // because we don't want to automatically fall back to the
                                                       // default value.
                                                       if (!SamplingRulesFormat.IsValid(value, out var normalizedFormat))
                                                       {
                                                           Log.Warning(
                                                               "{ConfigurationKey} configuration of {ConfigurationValue} is invalid. Ignoring all trace sampling rules.",
                                                               ConfigurationKeys.CustomSamplingRulesFormat,
                                                               value);
                                                       }

                                                       return normalizedFormat;
                                                   },
                                                   validator: null);

            // record final value of CustomSamplingRulesFormat in telemetry
            telemetry.Record(
                    key: ConfigurationKeys.CustomSamplingRulesFormat,
                    value: CustomSamplingRulesFormat,
                    recordValue: true,
                    origin: ConfigurationOrigins.Calculated);

            SpanSamplingRules = config.WithKeys(ConfigurationKeys.SpanSamplingRules).AsString();

            TraceBufferSize = config
                             .WithKeys(ConfigurationKeys.BufferSize)
                             .AsInt32(defaultValue: 1024 * 1024 * 10); // 10MB

            // If Lambda/GCP we don't want to have a flush interval. Some serverless integrations
            // manually calls flush and waits for the result before ending execution.
            // This can artificially increase the execution time of functions.
            var defaultTraceBatchInterval = IsRunningInServerless ? 0 : 100;
            TraceBatchInterval = config
                                .WithKeys(ConfigurationKeys.SerializationBatchInterval)
                                .AsInt32(defaultTraceBatchInterval);

            // Parse the OpenTelemetry semantics mode early because it affects the RouteTemplateResourceNamesEnabled and SingleSpanAspNetCoreEnabled settings.
            OtelSemanticsEnabled = WithSdkModeDefault(
                config.WithKeys(ConfigurationKeys.OpenTelemetry.OtelSemanticsEnabled).AsBoolResult(),
                otelSdkMode);

            RouteTemplateResourceNamesEnabled = config
                                               .WithKeys(ConfigurationKeys.FeatureFlags.RouteTemplateResourceNamesEnabled)
                                               .AsBool(defaultValue: true);

            SingleSpanAspNetCoreEnabled = config
                                         .WithKeys(ConfigurationKeys.FeatureFlags.SingleSpanAspNetCoreEnabled)
                                         .AsBool(defaultValue: false);

            if (OtelSemanticsEnabled && !RouteTemplateResourceNamesEnabled)
            {
                // OpenTelemetry semantics require that the server span has a low-cardinality name based only
                // on HTTP request method and the route/template, so ensure resource names are based on the route template
                RouteTemplateResourceNamesEnabled = true;
                telemetry.Record(ConfigurationKeys.FeatureFlags.RouteTemplateResourceNamesEnabled, true, ConfigurationOrigins.Calculated);
            }

#if NET6_0_OR_GREATER
            if (OtelSemanticsEnabled && !SingleSpanAspNetCoreEnabled)
            {
                // OpenTelemetry semantics require emitting only a single web server span per request,
                // in line with the single-span ASP.NET Core observer logic we've previously written
                // which emits a single root span per request with no aspnet_core_mvc.request child span.
                SingleSpanAspNetCoreEnabled = true;
                telemetry.Record(ConfigurationKeys.FeatureFlags.SingleSpanAspNetCoreEnabled, true, ConfigurationOrigins.Calculated);
            }
#else
            // single span aspnetcore is only supported in .NET 6+, so override for telemetry purposes
            if (SingleSpanAspNetCoreEnabled)
            {
                SingleSpanAspNetCoreEnabled = false;
                Log.Warning(
                    $"{ConfigurationKeys.FeatureFlags.SingleSpanAspNetCoreEnabled} is set to true, but is only supported in .NET 6+. Using false instead.");
                telemetry.Record(ConfigurationKeys.FeatureFlags.SingleSpanAspNetCoreEnabled, false, ConfigurationOrigins.Calculated);
            }
#endif

            ExpandRouteTemplatesEnabled = config
                                         .WithKeys(ConfigurationKeys.ExpandRouteTemplatesEnabled)
                                         .AsBool(defaultValue: !(RouteTemplateResourceNamesEnabled || SingleSpanAspNetCoreEnabled)); // disabled by default if route template resource names or single-span enabled
            if (OtelSemanticsEnabled && ExpandRouteTemplatesEnabled)
            {
                // OpenTelemetry semantics require that the server span has a low-cardinality name based only
                // on HTTP request method and the route/template, so force-disable the expansion of route template variables
                ExpandRouteTemplatesEnabled = false;
                telemetry.Record(ConfigurationKeys.ExpandRouteTemplatesEnabled, false, ConfigurationOrigins.Calculated);
            }

            AzureServiceBusBatchLinksEnabled = config
                                             .WithKeys(ConfigurationKeys.AzureServiceBusBatchLinksEnabled)
                                             .AsBool(defaultValue: true);

            AzureEventHubsBatchLinksEnabled = config
                                             .WithKeys(ConfigurationKeys.AzureEventHubsBatchLinksEnabled)
                                             .AsBool(defaultValue: true);

            AzureEventGridBatchLinksEnabled = config
                                             .WithKeys(ConfigurationKeys.AzureEventGridBatchLinksEnabled)
                                             .AsBool(defaultValue: true);

            AzureMessagingSamplingInheritanceEnabled = config
                                                       .WithKeys(ConfigurationKeys.AzureMessagingSamplingInheritanceEnabled)
                                                       .AsBool(defaultValue: true);

            AgentFeaturePollingEnabled = config
                                        .WithKeys(ConfigurationKeys.AgentFeaturePollingEnabled)
                                        .AsBool(defaultValue: true);

            DelayWcfInstrumentationEnabled = config
                                            .WithKeys(ConfigurationKeys.FeatureFlags.DelayWcfInstrumentationEnabled)
                                            .AsBool(defaultValue: true);

            WcfWebHttpResourceNamesEnabled = config
                                            .WithKeys(ConfigurationKeys.FeatureFlags.WcfWebHttpResourceNamesEnabled)
                                            .AsBool(defaultValue: true);

            WcfObfuscationEnabled = config
                                   .WithKeys(ConfigurationKeys.FeatureFlags.WcfObfuscationEnabled)
                                   .AsBool(defaultValue: true);

            InferredProxySpansEnabled = config
                                      .WithKeys(ConfigurationKeys.FeatureFlags.InferredProxySpansEnabled)
                                      .AsBool(defaultValue: false);

            ObfuscationQueryStringRegex = config
                                         .WithKeys(ConfigurationKeys.ObfuscationQueryStringRegex)
                                         .AsString(defaultValue: TracerSettingsConstants.DefaultObfuscationQueryStringRegex);

            QueryStringReportingEnabled = config
                                         .WithKeys(ConfigurationKeys.QueryStringReportingEnabled)
                                         .AsBool(defaultValue: true);

            QueryStringReportingSize = config
                                      .WithKeys(ConfigurationKeys.QueryStringReportingSize)
                                      .AsInt32(defaultValue: 5000); // 5000 being the tag value length limit

            ObfuscationQueryStringRegexTimeout = config
                                                .WithKeys(ConfigurationKeys.ObfuscationQueryStringRegexTimeout)
                                                .AsDouble(200, val1 => val1 is > 0).Value;

            Func<string[], bool> injectionValidator = styles => styles is { Length: > 0 };
            Func<string, ParsingResult<string[]>> otelConverter =
                style => TrimSplitString(style, commaSeparator)
                        .Select(
                             s => string.Equals(s, "b3", StringComparison.OrdinalIgnoreCase)
                                      ? ContextPropagationHeaderStyle.B3SingleHeader // OTEL's "b3" maps to "b3 single header"
                                      : s)
                        .ToArray();

            var getDefaultPropagationHeaders = () => new DefaultResult<string[]>(
                [ContextPropagationHeaderStyle.Datadog, ContextPropagationHeaderStyle.W3CTraceContext, ContextPropagationHeaderStyle.W3CBaggage],
                $"{ContextPropagationHeaderStyle.Datadog},{ContextPropagationHeaderStyle.W3CTraceContext},{ContextPropagationHeaderStyle.W3CBaggage}");

            // Same otel config is used for both injection and extraction
            var otelPropagation = NormalizeOtelPropagators(
                config.WithKeys(ConfigurationKeys.OpenTelemetry.Propagators)
                      .GetAsClassResult(
                           validator: styles => styles.Any(IsSupportedOtelPropagator),
                           converter: otelConverter),
                ErrorLog);

            PropagationStyleInject = config
               .WithKeys(ConfigurationKeys.PropagationStyleInject)
               .GetAsClassResult(
                    validator: injectionValidator, // invalid individual values are rejected later
                    converter: style => TrimSplitString(style, commaSeparator))
               .OverrideWith(in otelPropagation, ErrorLog, getDefaultPropagationHeaders);

            PropagationStyleExtract = config
                                     .WithKeys(ConfigurationKeys.PropagationStyleExtract)
                                     .GetAsClassResult(
                                          validator: injectionValidator, // invalid individual values are rejected later
                                          converter: style => TrimSplitString(style, commaSeparator))
                                     .OverrideWith(in otelPropagation, ErrorLog, getDefaultPropagationHeaders);

            PropagationExtractFirstOnly = config
                                         .WithKeys(ConfigurationKeys.PropagationExtractFirstOnly)
                                         .AsBool(false);

            PropagationBehaviorExtract = config
                                         .WithKeys(ConfigurationKeys.PropagationBehaviorExtract)
                                         .GetAs(
                                             defaultValue: new(ExtractBehavior.Continue, "continue"),
                                             converter: x => StringUtil.ToLowerInvariant(x) switch
                                             {
                                                 "continue" => ExtractBehavior.Continue,
                                                 "restart" => ExtractBehavior.Restart,
                                                 "ignore" => ExtractBehavior.Ignore,
                                                 _ => ParsingResult<ExtractBehavior>.Failure(),
                                             },
                                             validator: null);

            BaggageMaximumItems = config
                                 .WithKeys(ConfigurationKeys.BaggageMaximumItems)
                                 .AsInt32(defaultValue: W3CBaggagePropagator.DefaultMaximumBaggageItems);

            BaggageMaximumBytes = config
                                 .WithKeys(ConfigurationKeys.BaggageMaximumBytes)
                                 .AsInt32(defaultValue: W3CBaggagePropagator.DefaultMaximumBaggageBytes);

            BaggageTagKeys = new HashSet<string>(
                            config
                            .WithKeys(ConfigurationKeys.BaggageTagKeys)
                            .AsString(defaultValue: "user.id,session.id,account.id")
                            ?.Split([','], StringSplitOptions.RemoveEmptyEntries) ?? []);

            LogSubmissionSettings = new DirectLogSubmissionSettings(source, telemetry, OpenTelemetryLogsEnabled);

            TraceMethods = config
                          .WithKeys(ConfigurationKeys.TraceMethods)
                          .AsString(string.Empty);

            OutgoingTagPropagationHeaderMaxLength = config
                                                   .WithKeys(ConfigurationKeys.TagPropagation.HeaderMaxLength)
                                                   .AsInt32(
                                                        Tagging.TagPropagation.OutgoingTagPropagationHeaderMaxLength,
                                                        x => x is >= 0 and <= Tagging.TagPropagation.OutgoingTagPropagationHeaderMaxLength)
                                                   .Value;

            IpHeader = config
                      .WithKeys(ConfigurationKeys.IpHeader)
                      .AsString();

            IpHeaderEnabled = config
                             .WithKeys(ConfigurationKeys.IpHeaderEnabled)
                             .AsBool(false);

            // DSM is now enabled by default in non-serverless environments
            IsDataStreamsMonitoringEnabled = config
                                            .WithKeys(ConfigurationKeys.DataStreamsMonitoring.Enabled)
                                            .AsBool(
                                                  !AwsInfo.Instance.IsAwsLambda &&
                                                  !AzureInfo.Instance.IsAzureAppService &&
                                                  !AzureInfo.Instance.IsAzureFunction &&
                                                  !GcpInfo.Instance.IsCloudFunction);

            IsDataStreamsMonitoringInDefaultState = config
                                                    .WithKeys(ConfigurationKeys.DataStreamsMonitoring.Enabled)
                                                    .AsBool() == null;

            DataStreamsTransactionExtractors = config
                                                  .WithKeys(ConfigurationKeys.DataStreamsMonitoring.TransactionExtractors)
                                                  .GetAs(
                                                       defaultValue: new DefaultResult<List<DataStreamsTransactionExtractor>>([], "[]"),
                                                       converter: json => ParsingResult<List<DataStreamsTransactionExtractor>>.Success(DataStreamsTransactionExtractor.ParseList(json)),
                                                       validator: null);

            // no legacy headers if we are in "enbaled by default" state
            IsDataStreamsLegacyHeadersEnabled = config
                                               .WithKeys(ConfigurationKeys.DataStreamsMonitoring.LegacyHeadersEnabled)
                                               .AsBool(!IsDataStreamsMonitoringInDefaultState);

            IsRareSamplerEnabled = config
                                  .WithKeys(ConfigurationKeys.RareSamplerEnabled)
                                  .AsBool(false);

            StatsComputationEnabled = config
                                     .WithKeys(ConfigurationKeys.StatsComputationEnabled)
                                     .AsBool(false); // default is false, but user config can be overridden below

            if (StatsComputationEnabled && !ApmTracingEnabled)
            {
                // if APM is not enabled, disable stats computation (override user config)
                telemetry.Record(ConfigurationKeys.StatsComputationEnabled, value: false, ConfigurationOrigins.Calculated);
                StatsComputationEnabled = false;
            }

            if (!ExperimentalFeaturesEnabled.Contains(ConfigurationKeys.StatsAdditionalTags))
            {
                StatsAdditionalTags = [];
            }
            else
            {
                // Deduplicate and sort up front so the aggregator receives a frozen, normalized list
                // and so the configured-key cap drops a deterministic (alphabetical) set.
                var statsAdditionalTags = config
                                         .WithKeys(ConfigurationKeys.StatsAdditionalTags)
                                         .AsString();
                if (StringUtil.IsNullOrWhiteSpace(statsAdditionalTags))
                {
                    StatsAdditionalTags = [];
                }
                else
                {
                    HashSet<string>? entries = null;
                    const int maxStatsAdditionalTagKeys = 4; // backend stats pipeline only supports a few primary tag dimensions

                    // split the string value to find the tags
                    foreach (var splitValue in statsAdditionalTags.SplitIntoSpans(','))
                    {
                        var span = splitValue.AsSpan().Trim();
                        if (span.IsEmpty)
                        {
                            continue;
                        }

                        entries ??= [];
                        entries.Add(span.ToString());
                    }

                    if (entries is { Count: > 0 })
                    {
                        // If we have more than maxStatsAdditionalTagKeys, we need to drop the remaining
                        List<string>? dropped = null;
                        var entryCount = Math.Min(entries.Count, maxStatsAdditionalTagKeys);
                        var tags = new string[entryCount];
                        var i = 0;

                        // We order by the tags here, to ensure the stats aggregation key stats are consistent
                        foreach (var entry in entries.OrderBy(static x => x, StringComparer.Ordinal))
                        {
                            if (i >= maxStatsAdditionalTagKeys)
                            {
                                dropped ??= [];
                                dropped.Add(entry);
                            }
                            else
                            {
                                tags[i] = entry;
                                i++;
                            }
                        }

                        StatsAdditionalTags = tags;
                        if (dropped is not null)
                        {
                            Log.Warning<int, string>(
                                "DD_TRACE_STATS_ADDITIONAL_TAGS exceeds the maximum of {Max} keys. The following keys were dropped: {Dropped}",
                                maxStatsAdditionalTagKeys,
                                string.Join(',', dropped));
                        }
                    }
                    else
                    {
                        StatsAdditionalTags = [];
                    }
                }
            }

            StatsAdditionalTagsCardinalityLimit = config
                                                 .WithKeys(ConfigurationKeys.StatsAdditionalTagsCardinalityLimit)
                                                 .AsInt32(defaultValue: 100, validator: x => x > 0).Value;

            StatsResourceCardinalityLimit = config
                                           .WithKeys(ConfigurationKeys.StatsResourceCardinalityLimit)
                                           .AsInt32(defaultValue: 1024, validator: x => x > 0).Value;

            StatsHttpEndpointCardinalityLimit = config
                                               .WithKeys(ConfigurationKeys.StatsHttpEndpointCardinalityLimit)
                                               .AsInt32(defaultValue: 512, validator: x => x > 0).Value;

            StatsPeerTagsCardinalityLimit = config
                                           .WithKeys(ConfigurationKeys.StatsPeerTagsCardinalityLimit)
                                           .AsInt32(defaultValue: 512, validator: x => x > 0).Value;

            StatsComputationBucketsCardinalityLimit = config
                                                     .WithKeys(ConfigurationKeys.StatsComputationBucketsCardinalityLimit)
                                                     .AsInt32(defaultValue: 2048, validator: x => x > 0).Value;

            var urlSubstringSkips = config
                                   .WithKeys(ConfigurationKeys.HttpClientExcludedUrlSubstrings)
                                   .AsString(GetDefaultHttpClientExclusions());

            if (IsRunningInCiVisibility)
            {
                // always add the additional exclude in ci vis
                const string fakeSessionEndpoint = "/session/FakeSessionIdForPollingPurposes";
                urlSubstringSkips = string.IsNullOrEmpty(urlSubstringSkips)
                                        ? fakeSessionEndpoint
                                        : $"{urlSubstringSkips},{fakeSessionEndpoint}";
                telemetry.Record(ConfigurationKeys.HttpClientExcludedUrlSubstrings, urlSubstringSkips, recordValue: true, ConfigurationOrigins.Calculated);
            }

            HttpClientExcludedUrlSubstrings = !string.IsNullOrEmpty(urlSubstringSkips)
                                                  ? TrimSplitString(StringUtil.ToUpperInvariant(urlSubstringSkips), commaSeparator)
                                                  : [];

            var dbmPropagationMode = config
                                    .WithKeys(ConfigurationKeys.DbmPropagationMode)
                                    .GetAs(
                                         defaultValue: new(new(DbmPropagationLevel.Disabled), nameof(DbmPropagationLevel.Disabled)),
                                         converter: x => ToDbmPropagationInput(x) ?? ParsingResult<DbmPropagationResult>.Failure(),
                                         validator: null);
            DbmPropagationMode = dbmPropagationMode.EffectiveLevel;

            DbmInjectSqlBasehash = config
                .WithKeys(ConfigurationKeys.DbmInjectSqlBasehash)
                .AsBool(false);

            if (dbmPropagationMode.ForceInjectBaseHash && !DbmInjectSqlBasehash)
            {
                // dynamic_service overrides the DbmInjectSqlBaseHash setting
                DbmInjectSqlBasehash = true;
                telemetry.Record(ConfigurationKeys.DbmInjectSqlBasehash, true, ConfigurationOrigins.Calculated);
            }

            RemoteConfigurationEnabled = config.WithKeys(ConfigurationKeys.Rcm.RemoteConfigurationEnabled).AsBool(true);

            TraceId128BitGenerationEnabled = config
                                            .WithKeys(ConfigurationKeys.FeatureFlags.TraceId128BitGenerationEnabled)
                                            .AsBool(true);
            TraceId128BitLoggingEnabled = config
                                         .WithKeys(ConfigurationKeys.FeatureFlags.TraceId128BitLoggingEnabled)
                                         .AsBool(TraceId128BitGenerationEnabled);

            CommandsCollectionEnabled = config
                                       .WithKeys(ConfigurationKeys.FeatureFlags.CommandsCollectionEnabled)
                                       .AsBool(false);

            BypassHttpRequestUrlCachingEnabled = config.WithKeys(ConfigurationKeys.FeatureFlags.BypassHttpRequestUrlCachingEnabled)
                                                       .AsBool(false);

            InjectContextIntoStoredProceduresEnabled = config.WithKeys(ConfigurationKeys.FeatureFlags.InjectContextIntoStoredProceduresEnabled)
                                                       .AsBool(false);

            var defaultDisabledAdoNetCommandTypes = new string[] { "InterceptableDbCommand", "ProfiledDbCommand" };
            var userDisabledAdoNetCommandTypes = config.WithKeys(ConfigurationKeys.DisabledAdoNetCommandTypes).AsString();

            DisabledAdoNetCommandTypes = new HashSet<string>(defaultDisabledAdoNetCommandTypes, StringComparer.OrdinalIgnoreCase);

            if (!string.IsNullOrEmpty(userDisabledAdoNetCommandTypes))
            {
                var userSplit = TrimSplitString(userDisabledAdoNetCommandTypes, commaSeparator);
                DisabledAdoNetCommandTypes.UnionWith(userSplit);
            }

            IsSpanEnrichmentEnabled = config.WithKeys(ConfigurationKeys.FeatureFlags.SpanEnrichmentEnabled)
                                                       .AsBool(false);

            if (source is CompositeConfigurationSource compositeSource)
            {
                foreach (var nestedSource in compositeSource)
                {
                    if (nestedSource is JsonConfigurationSource { JsonConfigurationFilePath: { } jsonFilePath }
                     && !string.IsNullOrEmpty(jsonFilePath))
                    {
                        JsonConfigurationFilePaths.Add(jsonFilePath);
                    }
                }
            }

            OpenTelemetryMetricsEnabled = DisableIfOtelSdkDisabled(
                WithSdkModeDefault(config.WithKeys(ConfigurationKeys.FeatureFlags.OpenTelemetryMetricsEnabled).AsBoolResult(), otelSdkModeSignalDefaults),
                ConfigurationKeys.FeatureFlags.OpenTelemetryMetricsEnabled);

            var enabledMeters = config.WithKeys(ConfigurationKeys.FeatureFlags.OpenTelemetryMeterNames).AsString();
            OpenTelemetryMeterNames = !string.IsNullOrEmpty(enabledMeters)
                ? new HashSet<string>(TrimSplitString(enabledMeters, commaSeparator), StringComparer.Ordinal)
                : new HashSet<string>(StringComparer.Ordinal);

            OpenTelemetryMetricsCardinalityLimit = config
                                    .WithKeys(ConfigurationKeys.FeatureFlags.OpenTelemetryMetricsCardinalityLimit)
                                    .AsInt32(2000, value => value > 0).Value;

            OtlpRuntimeMetricsEnabled = OtlpMetricsExportEnabled && RuntimeMetricsEnabled;

            // OTEL_TRACES_SPAN_METRICS_ENABLED is a tri-state: explicit true/false overrides auto-detection.
            // When unset, span metrics are auto-enabled iff OTEL_TRACES_EXPORTER=otlp AND DD_METRICS_OTEL_ENABLED=true.
            // OpenTelemetry semantics mode and DD_SDK_MODE=otel make OTLP the default traces exporter.
            var otelTracesExporter = config.WithKeys(ConfigurationKeys.OpenTelemetry.TracesExporter).AsString()
                                  ?? (OtelSemanticsEnabled || otelSdkMode ? "otlp" : null);
            var explicitSpanMetrics = config.WithKeys(ConfigurationKeys.OpenTelemetry.TracesSpanMetricsEnabled).AsBool();
            OtelTracesSpanMetricsEnabled = DisableIfOtelSdkDisabled(
                explicitSpanMetrics ?? (string.Equals(otelTracesExporter, "otlp", StringComparison.OrdinalIgnoreCase) && OpenTelemetryMetricsEnabled),
                ConfigurationKeys.OpenTelemetry.TracesSpanMetricsEnabled);

            // Serverless and Azure App Service are excluded because the out-of-process reader can't run there.
            // DD_APPSEC_ENABLED is read untracked: SecuritySettings already records it, and a second record duplicates it in telemetry.
            var otelThreadContextEnabledByDefault =
                OtelThreadContextPublisher.IsPlatformSupported(FrameworkDescription.Instance)
             && !IsRunningInServerless
             && !IsRunningInAzureAppService
             && SecuritySettings.ReadAppsecEnabled(untrackedConfig, out _);
            OtelThreadContextEnabled = config
                .WithKeys(ConfigurationKeys.OpenTelemetry.OtelThreadContextEnabled)
                .AsBool(defaultValue: otelThreadContextEnabledByDefault);

            if (OtelSemanticsEnabled)
            {
                // OpenTelemetry semantics mode already fully replaces Datadog attribute naming and values,
                // so the V1 schema's Datadog-only attributes (e.g. peer.service) must not be layered on top.
                if (MetadataSchemaVersion != SchemaVersion.V0)
                {
                    Log.Warning(
                        $"{ConfigurationKeys.MetadataSchemaVersion} is set to a version other than v0, but {ConfigurationKeys.OpenTelemetry.OtelSemanticsEnabled} is enabled. Using v0 instead.");
                    MetadataSchemaVersion = SchemaVersion.V0;
                    telemetry.Record(ConfigurationKeys.MetadataSchemaVersion, "v0", recordValue: true, ConfigurationOrigins.Calculated);
                }

                if (PeerServiceTagsEnabled)
                {
                    Log.Warning(
                        $"{ConfigurationKeys.PeerServiceDefaultsEnabled} is set to true, but {ConfigurationKeys.OpenTelemetry.OtelSemanticsEnabled} is enabled. Using false instead.");
                    PeerServiceTagsEnabled = false;
                    telemetry.Record(ConfigurationKeys.PeerServiceDefaultsEnabled, false, ConfigurationOrigins.Calculated);
                }
            }

            var disabledActivitySources = config.WithKeys(ConfigurationKeys.DisabledActivitySources).AsString();

            DisabledActivitySources = !string.IsNullOrEmpty(disabledActivitySources) ? TrimSplitString(disabledActivitySources, commaSeparator) : [];

            // we "enrich" with these values which aren't _strictly_ configuration, but which we want to track as we tracked them in v1
            telemetry.Record(ConfigTelemetryData.NativeTracerVersion, Instrumentation.GetNativeTracerVersion(), recordValue: true, ConfigurationOrigins.Default);
            telemetry.Record(ConfigTelemetryData.FullTrustAppDomain, value: AppDomain.CurrentDomain.IsFullyTrusted, ConfigurationOrigins.Default);
            telemetry.Record(ConfigTelemetryData.ManagedTracerTfm, value: ConfigTelemetryData.ManagedTracerTfmValue, recordValue: true, ConfigurationOrigins.Default);

            // these are SSI variables that would be useful for correlation purposes
            telemetry.Record(ConfigTelemetryData.SsiInjectionEnabled, value: EnvironmentHelpers.GetEnvironmentVariable(ConfigurationKeys.SsiDeployed), recordValue: true, ConfigurationOrigins.EnvVars);
            telemetry.Record(ConfigTelemetryData.SsiAllowUnsupportedRuntimesEnabled, value: EnvironmentHelpers.GetEnvironmentVariable(ConfigurationKeys.InjectForce), recordValue: true, ConfigurationOrigins.EnvVars);

            var installType = EnvironmentHelpers.GetEnvironmentVariable(ConfigurationKeys.Telemetry.InstrumentationInstallType);

            var instrumentationSource = installType switch
            {
                "dd_dotnet_launcher" => "cmd_line",
                "dd_trace_tool" => "cmd_line",
                "dotnet_msi" => "env_var",
                "windows_fleet_installer" => "ssi", // windows SSI on IIS
                _ when !string.IsNullOrEmpty(EnvironmentHelpers.GetEnvironmentVariable(ConfigurationKeys.SsiDeployed)) => "ssi", // "normal" ssi
                _ => "manual" // everything else
            };

            telemetry.Record(ConfigTelemetryData.InstrumentationSource, instrumentationSource, recordValue: true, ConfigurationOrigins.Calculated);
#if NET6_0_OR_GREATER
            var trimState = TrimmingDetector.DetectedTrimmingState;
            var invalidTrimming = trimState == TrimmingDetector.TrimState.TrimmedAppMissingTrimmingFile;
            var isTrimmed = invalidTrimming || trimState == TrimmingDetector.TrimState.TrimmedAppUsingTrimmingFile;

            telemetry.Record(ConfigTelemetryData.TrimmedAppDetected, isTrimmed, ConfigurationOrigins.Calculated);
            telemetry.Record(ConfigTelemetryData.TrimmedAppMissingTrimmingFile, invalidTrimming, ConfigurationOrigins.Calculated);
#endif

            if (AzureAppServiceMetadata is not null)
            {
                telemetry.Record(ConfigTelemetryData.AasConfigurationError, AzureAppServiceMetadata.IsUnsafeToTrace, ConfigurationOrigins.Default);
                telemetry.Record(ConfigTelemetryData.CloudHosting, "Azure", recordValue: true, ConfigurationOrigins.Default);
                telemetry.Record(ConfigTelemetryData.AasAppType, AzureAppServiceMetadata.SiteType, recordValue: true, ConfigurationOrigins.Default);
            }

            PartialFlushEnabled = config.WithKeys(ConfigurationKeys.PartialFlushEnabled).AsBool(false);
            PartialFlushMinSpans = config
                                  .WithKeys(ConfigurationKeys.PartialFlushMinSpans)
                                  .AsInt32(500, value => value > 0).Value;

            GraphQLErrorExtensions = TrimSplitString(
                config.WithKeys(ConfigurationKeys.GraphQLErrorExtensions).AsString(),
                commaSeparator);

            // We create a lazy here because this is kind of expensive, and we want to avoid calling it if we can
            _fallbackApplicationName = new(() => ApplicationNameHelpers.GetFallbackApplicationName(this));

            Manager = new(source, this, telemetry, errorLog);

            // The environment is deliberately not passed in: it can be changed in code after
            // startup, so the delivery source subscribes to the manager and applies the current
            // value per request instead of capturing one here.
            FeatureFlags = new FeatureFlagsSettings(source, telemetry);

            // OTLP span metrics require OTLP trace export (see TracerManagerFactory.GetAgentWriter).
            // Force to false otherwise, even if explicitly requested.
            if (OtelTracesSpanMetricsEnabled && !Manager.InitialExporterSettings.IsOtlpTraceExport)
            {
                if (explicitSpanMetrics == true)
                {
                    Log.Warning(
                        "{ConfigurationKey} is set to true, but traces are not being exported using OTLP encoding (OTEL_TRACES_EXPORTER={OtelTracesExporter}). OTLP span metrics require OTLP trace export, so this setting has been disabled.",
                        ConfigurationKeys.OpenTelemetry.TracesSpanMetricsEnabled,
                        otelTracesExporter);
                }

                OtelTracesSpanMetricsEnabled = false;
                telemetry.Record(ConfigurationKeys.OpenTelemetry.TracesSpanMetricsEnabled, false, ConfigurationOrigins.Calculated);
            }

            // DD_TRACE_ENABLED=true still turns tracing back on (see MutableSettings), but this combination is a misconfiguration.
            // The mode still sets the defaults of the trace exporter and semantics.
            if (otelSdkMode
             && otelSdkDisabled
             && config.WithKeys(ConfigurationKeys.TraceEnabled).AsBoolResult().ConfigurationResult is { IsValid: true, Result: true })
            {
                Log.Warning(
                    "Misconfiguration: {SdkModeKey}=otel, {OtelSdkDisabledKey}=true and {TraceEnabledKey}=true are set together. Tracing is enabled, but the OpenTelemetry tracing API, metrics and logs are disabled. Traces are exported {TraceExport}, with {Semantics} semantics.",
                    [
                        ConfigurationKeys.SdkMode,
                        ConfigurationKeys.OpenTelemetry.SdkDisabled,
                        ConfigurationKeys.TraceEnabled,
                        Manager.InitialExporterSettings.IsOtlpTraceExport ? "over OTLP" : "with the Datadog protocol",
                        OtelSemanticsEnabled ? "OpenTelemetry" : "Datadog",
                    ]);
            }

            // OTEL_SDK_DISABLED=true turns off OpenTelemetry mode for every signal,
            // so it takes precedence over the DD_* and OTEL_* settings that enable it.
            bool DisableIfOtelSdkDisabled(bool enabled, string key)
            {
                if (!otelSdkDisabled)
                {
                    return enabled;
                }

                if (enabled)
                {
                    Log.Warning(
                        "{ConfigurationKey} is enabled, but {OtelSdkDisabledKey} is set to true. Using false instead.",
                        key,
                        ConfigurationKeys.OpenTelemetry.SdkDisabled);
                }

                telemetry.Record(key, false, ConfigurationOrigins.Calculated);
                return false;
            }
        }

        internal bool IsRunningInCiVisibility { get; }

        internal HashSet<string> ExperimentalFeaturesEnabled { get; }

        internal bool PropagateProcessTags { get; }

        internal OverrideErrorLog ErrorLog { get; }

        internal string FallbackApplicationName => _fallbackApplicationName.Value;

        /// <summary>
        /// Gets a value indicating whether we should tag every telemetry event with git metadata.
        /// Default value is <c>true</c> (enabled).
        /// </summary>
        /// <seealso cref="ConfigurationKeys.GitMetadataEnabled"/>
        internal bool GitMetadataEnabled { get; }

        /// <summary>
        /// Gets a value indicating whether APM traces are enabled.
        /// Default is <c>true</c>.
        /// </summary>
        /// <seealso cref="ConfigurationKeys.ApmTracingEnabled"/>
        internal bool ApmTracingEnabled { get; }

        /// <summary>
        /// Gets a value indicating whether OpenTelemetry Metrics are enabled.
        /// </summary>
        /// <seealso cref="ConfigurationKeys.FeatureFlags.OpenTelemetryMetricsEnabled"/>
        internal bool OpenTelemetryMetricsEnabled { get; }

        /// <summary>
        /// Gets a value indicating whether the OTLP metrics pipeline is enabled on this target framework.
        /// </summary>
        internal bool OtlpMetricsExportEnabled =>
#if NET6_0_OR_GREATER
            OpenTelemetryMetricsEnabled && OtelMetricsExporterEnabled;
#else
            false;
#endif

        /// Gets the names of enabled Meters.
        /// <seealso cref="ConfigurationKeys.FeatureFlags.OpenTelemetryMeterNames"/>
        internal HashSet<string> OpenTelemetryMeterNames { get; }

        /// <summary>
        /// Gets the maximum number of distinct attribute sets (metric points) tracked per metric stream
        /// for the experimental OpenTelemetry Metrics API support. Measurements beyond this limit are
        /// aggregated into a single overflow metric point.
        /// </summary>
        /// <seealso cref="ConfigurationKeys.FeatureFlags.OpenTelemetryMetricsCardinalityLimit"/>
        internal int OpenTelemetryMetricsCardinalityLimit { get; }

        /// <summary>
        /// Gets a value indicating whether the OpenTelemetry metrics exporter is enabled.
        /// This is derived from <see cref="ConfigurationKeys.OpenTelemetry.MetricsExporter"/> config where 'otlp' enables the exporter
        /// and 'none' disables it and runtime metrics if related DD env var is not set.
        /// Default is enabled (true).
        /// </summary>
        internal bool OtelMetricsExporterEnabled { get; }

        /// <summary>
        /// Gets the OpenTelemetry metric export interval (in milliseconds) between export attempts.
        /// Default is 10000ms (10s) for Datadog - deviates from OTel spec default of 60000ms (60s).
        /// </summary>
        /// <seealso cref="ConfigurationKeys.OpenTelemetry.MetricExportIntervalMs"/>
        internal int OtelMetricExportIntervalMs { get; }

        /// <summary>
        /// Gets the OpenTelemetry metric export timeout (in milliseconds) for collection and export.
        /// Default is 7500ms (7.5s) for Datadog - deviates from OTel spec default of 30000ms (30s).
        /// </summary>
        /// <seealso cref="ConfigurationKeys.OpenTelemetry.MetricExportTimeoutMs"/>
        internal int OtelMetricExportTimeoutMs { get; }

        /// <summary>
        /// Gets the OTLP request timeout (in milliseconds).
        /// Default is 10000ms (10s).
        /// </summary>
        /// <seealso cref="ConfigurationKeys.OpenTelemetry.ExporterOtlpMetricsTimeoutMs"/>
        /// <seealso cref="ConfigurationKeys.OpenTelemetry.ExporterOtlpTimeoutMs"/>
        internal int OtlpMetricsTimeoutMs { get; }

        /// <summary>
        /// Gets the OTLP metrics temporality preference.
        /// Default is 'delta' for Datadog - deviates from OTel spec default of 'cumulative'.
        /// </summary>
        /// <seealso cref="ConfigurationKeys.OpenTelemetry.ExporterOtlpMetricsTemporalityPreference"/>
        internal OtlpTemporalityPreference OtlpMetricsTemporalityPreference { get; }

       /// <summary>
        /// Gets a value indicating whether the OpenTelemetry metrics exporter is enabled.
        /// This is derived from <see cref="ConfigurationKeys.OpenTelemetry.LogsExporter"/> config where 'otlp' enables the exporter
        /// and 'none' disables it and runtime metrics if related DD env var is not set.
        /// Default is enabled (true).
        /// </summary>
        internal bool OtelLogsExporterEnabled { get; }

        /// <summary>
        /// Gets a value indicating whether Datadog's OTLP logs feature is enabled.
        /// This is set via DD_LOGS_OTEL_ENABLED (parallel to DD_METRICS_OTEL_ENABLED).
        /// Default is disabled (false).
        /// </summary>
        /// <seealso cref="ConfigurationKeys.FeatureFlags.OpenTelemetryLogsEnabled"/>
        internal bool OpenTelemetryLogsEnabled { get; }

        /// <summary>
        /// Gets a value indicating whether the OTLP logs pipeline is enabled on this target framework.
        /// </summary>
        internal bool OtlpLogsExportEnabled =>
#if NETCOREAPP3_1_OR_GREATER
            OpenTelemetryLogsEnabled;
#else
            false;
#endif

        /// <summary>
        /// Gets the OTLP headers for logs export with fallback behavior.
        /// Parsed from comma-separated key-value pairs (api-key=key,other=value).
        /// </summary>
        /// <seealso cref="ConfigurationKeys.OpenTelemetry.ExporterOtlpLogsHeaders"/>
        /// <seealso cref="ConfigurationKeys.OpenTelemetry.ExporterOtlpHeaders"/>
        internal IReadOnlyDictionary<string, string> OtlpLogsHeaders { get; }

        /// <summary>
        /// Gets the OTLP request timeout (in milliseconds) for logs.
        /// Default is 10000ms (10s).
        /// </summary>
        /// <seealso cref="ConfigurationKeys.OpenTelemetry.ExporterOtlpLogsTimeoutMs"/>
        /// <seealso cref="ConfigurationKeys.OpenTelemetry.ExporterOtlpTimeoutMs"/>
        internal int OtlpLogsTimeoutMs { get; }

        /// <summary>
        /// Gets the names of disabled ActivitySources.
        /// </summary>
        /// <seealso cref="ConfigurationKeys.DisabledActivitySources"/>
        internal string[] DisabledActivitySources { get; }

        /// <summary>
        /// Gets a value indicating the format for custom trace sampling rules ("regex" or "glob").
        /// If the value is not recognized, trace sampling rules are disabled.
        /// </summary>
        /// <seealso cref="ConfigurationKeys.CustomSamplingRulesFormat"/>
        internal string CustomSamplingRulesFormat { get; }

        /// <summary>
        /// Gets a value indicating span sampling rules.
        /// </summary>
        /// <seealso cref="ConfigurationKeys.SpanSamplingRules"/>
        internal string? SpanSamplingRules { get; }

        /// <summary>
        /// Gets a custom request header configured to read the ip from. For backward compatibility, it fallbacks on DD_APPSEC_IPHEADER
        /// </summary>
        internal string? IpHeader { get; }

        /// <summary>
        /// Gets a value indicating whether the ip header should not be collected. The default is false.
        /// </summary>
        internal bool IpHeaderEnabled { get; }

        /// <summary>
        /// Gets a value indicating whether stats are computed on the tracer side
        /// </summary>
        public bool StatsComputationEnabled { get; }

        /// <summary>
        /// Gets the span tag keys to extract and include as additional aggregation dimensions
        /// for client-side stats. Deduplicated, sorted, and capped at 4 keys.
        /// Empty unless the feature is enabled via <see cref="ExperimentalFeaturesEnabled"/>.
        /// </summary>
        /// <seealso cref="ConfigurationKeys.StatsAdditionalTags"/>
        internal string[] StatsAdditionalTags { get; }

        /// <summary>
        /// Gets the maximum number of distinct stat entries with additional tags admitted
        /// into each flush bucket.
        /// </summary>
        /// <seealso cref="ConfigurationKeys.StatsAdditionalTagsCardinalityLimit"/>
        internal int StatsAdditionalTagsCardinalityLimit { get; }

        /// <summary>
        /// Gets the maximum number of distinct resource values admitted into client-side stats
        /// per flush interval. Values beyond the cap are collapsed to "tracer_blocked_value".
        /// </summary>
        /// <seealso cref="ConfigurationKeys.StatsResourceCardinalityLimit"/>
        internal int StatsResourceCardinalityLimit { get; }

        /// <summary>
        /// Gets the maximum number of distinct http.endpoint values admitted into client-side stats
        /// per flush interval. Values beyond the cap are collapsed to "tracer_blocked_value".
        /// </summary>
        /// <seealso cref="ConfigurationKeys.StatsHttpEndpointCardinalityLimit"/>
        internal int StatsHttpEndpointCardinalityLimit { get; }

        /// <summary>
        /// Gets the maximum number of distinct peer-tag combinations admitted into client-side stats
        /// per flush interval. Combinations beyond the cap are collapsed to "tracer_blocked_value".
        /// </summary>
        /// <seealso cref="ConfigurationKeys.StatsPeerTagsCardinalityLimit"/>
        internal int StatsPeerTagsCardinalityLimit { get; }

        /// <summary>
        /// Gets the hard upper bound on the number of distinct client-side stats buckets per flush
        /// interval. New buckets beyond the cap collapse into a single "tracer_blocked_value" overflow bucket.
        /// </summary>
        /// <seealso cref="ConfigurationKeys.StatsComputationBucketsCardinalityLimit"/>
        internal int StatsComputationBucketsCardinalityLimit { get; }

        /// <summary>
        /// Gets a value indicating whether to enable span linking for individual messages
        /// when using Azure Service Bus batch operations.
        /// </summary>
        /// <seealso cref="ConfigurationKeys.AzureServiceBusBatchLinksEnabled"/>
        public bool AzureServiceBusBatchLinksEnabled { get; }

        /// <summary>
        /// Gets a value indicating whether span links should be created for Azure EventHubs batch operations.
        /// When enabled, TryAdd spans are created and linked to the send span.
        /// When disabled, TryAdd spans are not created.
        /// </summary>
        /// <seealso cref="ConfigurationKeys.AzureEventHubsBatchLinksEnabled"/>
        public bool AzureEventHubsBatchLinksEnabled { get; }

        /// <summary>
        /// Gets a value indicating whether span links should be created for Azure Event Grid batch operations.
        /// </summary>
        /// <seealso cref="ConfigurationKeys.AzureEventGridBatchLinksEnabled"/>
        public bool AzureEventGridBatchLinksEnabled { get; }

        /// <summary>
        /// Gets a value indicating whether new Azure messaging receive traces inherit sampling decisions from linked producers.
        /// </summary>
        /// <seealso cref="ConfigurationKeys.AzureMessagingSamplingInheritanceEnabled"/>
        internal bool AzureMessagingSamplingInheritanceEnabled { get; }

        /// <summary>
        /// Gets a value indicating whether the agent discovery service is enabled.
        /// When disabled, the tracer will not query the agent for available endpoints.
        /// This is useful in environments where the discovery endpoint is not available (e.g., Azure Functions with Rust agent).
        /// Default value is true (discovery service enabled).
        /// </summary>
        /// <seealso cref="ConfigurationKeys.AgentFeaturePollingEnabled"/>
        public bool AgentFeaturePollingEnabled { get; }

        /// <summary>
        /// Gets a value indicating whether to enable the updated WCF instrumentation that delays execution
        /// until later in the WCF pipeline when the WCF server exception handling is established.
        /// </summary>
        internal bool DelayWcfInstrumentationEnabled { get; }

        /// <summary>
        /// Gets a value indicating whether to enable improved template-based resource names
        /// when using WCF Web HTTP.
        /// </summary>
        internal bool WcfWebHttpResourceNamesEnabled { get; }

        /// <summary>
        /// Gets a value indicating whether to obfuscate the <c>LocalPath</c> of a WCF request that goes
        /// into the <c>resourceName</c> of a span.
        /// </summary>
        /// <seealso cref="ConfigurationKeys.FeatureFlags.WcfObfuscationEnabled"/>
        internal bool WcfObfuscationEnabled { get; }

        /// <summary>
        /// Gets a value indicating whether to generate an inferred span based on extracted headers from a proxy service.
        /// </summary>
        /// <seeaslo cref="ConfigurationKeys.FeatureFlags.InferredProxySpansEnabled"/>
        internal bool InferredProxySpansEnabled { get; }

        /// <summary>
        /// Gets a value indicating the regex to apply to obfuscate http query strings.
        /// Warning: This regex cause crashes under netcoreapp2.1 / linux / arm64, DON'T use default value on manual instrumentation
        /// </summary>
        internal string ObfuscationQueryStringRegex { get; }

        /// <summary>
        /// Gets a value indicating whether or not http.url should contain the query string, enabled by default
        /// </summary>
        internal bool QueryStringReportingEnabled { get; }

        /// <summary>
        /// Gets a value limiting the size of the querystring to report and obfuscate
        /// Default value is 5000, 0 means that we don't limit the size.
        /// </summary>
        internal int QueryStringReportingSize { get; }

        /// <summary>
        /// Gets a value indicating a timeout in milliseconds to the execution of the query string obfuscation regex
        /// Default value is 200ms
        /// </summary>
        internal double ObfuscationQueryStringRegexTimeout { get; }

        /// <summary>
        /// Gets the time interval (in seconds) for sending stats
        /// </summary>
        internal int StatsComputationInterval { get; }

        /// <summary>
        /// Gets the maximum length of an outgoing propagation header's value ("x-datadog-tags")
        /// when injecting it into downstream service calls.
        /// </summary>
        /// <seealso cref="ConfigurationKeys.TagPropagation.HeaderMaxLength"/>
        /// <remarks>
        /// This value is not used when extracting an incoming propagation header from an upstream service.
        /// </remarks>
        internal int OutgoingTagPropagationHeaderMaxLength { get; }

        /// <summary>
        /// Gets a value indicating the injection propagation style.
        /// </summary>
        internal string[] PropagationStyleInject { get; }

        /// <summary>
        /// Gets a value indicating the extraction propagation style.
        /// </summary>
        internal string[] PropagationStyleExtract { get; }

        /// <summary>
        /// Gets a value indicating whether the propagation should only try
        /// extract the first header.
        /// </summary>
        internal bool PropagationExtractFirstOnly { get; }

        /// <summary>
        /// Gets a value indicating the behavior when extracting propagation headers.
        /// </summary>
        internal ExtractBehavior PropagationBehaviorExtract { get; }

        /// <summary>
        /// Gets the maximum number of items that can be
        /// injected into the baggage header when propagating to a downstream service.
        /// Default value is 64 items.
        /// </summary>
        /// <seealso cref="ConfigurationKeys.BaggageMaximumItems"/>
        internal int BaggageMaximumItems { get; }

        /// <summary>
        /// Gets the maximum number of bytes that can be
        /// injected into the baggage header when propagating to a downstream service.
        /// Default value is 8192 bytes.
        /// </summary>
        /// <seealso cref="ConfigurationKeys.BaggageMaximumBytes"/>
        internal int BaggageMaximumBytes { get; }

        /// <summary>
        /// Gets the configuration for which baggage keys are converted into span tags.
        /// Default value is "user.id,session.id,account.id".
        /// </summary>
        /// <seealso cref="ConfigurationKeys.BaggageTagKeys"/>
        internal HashSet<string> BaggageTagKeys { get; }

        /// <summary>
        /// Gets a value indicating whether runtime metrics
        /// are enabled and sent to DogStatsd.
        /// </summary>
        internal bool RuntimeMetricsEnabled { get; }

        /// <summary>
        /// Gets a value indicating whether the experimental runtime metrics collector which uses the
        /// <a href="https://learn.microsoft.com/en-us/dotnet/core/diagnostics/metrics">System.Diagnostics.Metrics</a> API.
        /// This collector can only be enabled when using .NET 6+, and will only include ASP.NET Core metrics
        /// when using .NET 8+.
        /// </summary>
        /// <seealso cref="ConfigurationKeys.RuntimeMetricsDiagnosticsMetricsApiEnabled"/>
        internal bool RuntimeMetricsDiagnosticsMetricsApiEnabled { get; }

        /// <summary>
        /// Gets a value indicating whether runtime metrics should be collected in OTEL format and exported via OTLP.
        /// True when runtime metrics are enabled AND (DD_METRICS_OTEL_ENABLED=true AND OTEL_METRICS_EXPORTER=otlp).
        /// When true, OTLP takes precedence over DogStatsD for runtime metrics.
        /// </summary>
        internal bool OtlpRuntimeMetricsEnabled { get; }

        /// <summary>
        /// Gets a value indicating whether OTLP span metrics export is enabled.
        /// Derived from the tri-state OTEL_TRACES_SPAN_METRICS_ENABLED:
        /// explicit true/false overrides auto-detection; when unset, enabled iff
        /// OTEL_TRACES_EXPORTER=otlp and DD_METRICS_OTEL_ENABLED=true.
        /// </summary>
        /// <seealso cref="ConfigurationKeys.OpenTelemetry.TracesSpanMetricsEnabled"/>
        internal bool OtelTracesSpanMetricsEnabled { get; }

        /// <summary>
        /// Gets a value indicating whether OpenTelemetry semantics mode is enabled.
        /// When enabled, traces and OTLP span metrics data points will only emit OTel semantic-convention attributes,
        /// suppressing Datadog-specific attributes. It also makes OTLP the default traces exporter
        /// when <see cref="ConfigurationKeys.OpenTelemetry.TracesExporter"/> is not set.
        /// Default is <c>false</c>.
        /// </summary>
        /// <seealso cref="ConfigurationKeys.OpenTelemetry.OtelSemanticsEnabled"/>
        internal bool OtelSemanticsEnabled { get; }

        /// <summary>
        /// Gets the mode the SDK runs in: <see cref="SdkModeValues.Datadog"/> (the default) or <see cref="SdkModeValues.Otel"/>.
        /// The OpenTelemetry mode only changes the defaults of the settings that enable it: see <see cref="WithSdkModeDefault"/>.
        /// </summary>
        /// <seealso cref="ConfigurationKeys.SdkMode"/>
        internal string SdkMode { get; }

        /// <summary>
        /// Gets a value indicating whether the active trace and span identifiers of each thread are published
        /// using the OpenTelemetry thread context protocol (OTEP 4947).
        /// Only supported on Linux x64 and arm64. Defaults to <c>true</c> when <see cref="ConfigurationKeys.AppSec.Enabled"/>
        /// is enabled on a supported platform outside serverless and Azure App Service, <c>false</c> otherwise.
        /// </summary>
        /// <seealso cref="ConfigurationKeys.OpenTelemetry.OtelThreadContextEnabled"/>
        internal bool OtelThreadContextEnabled { get; }

        /// <summary>
        /// Gets the comma separated list of url patterns to skip tracing.
        /// </summary>
        /// <seealso cref="ConfigurationKeys.HttpClientExcludedUrlSubstrings"/>
        internal string[] HttpClientExcludedUrlSubstrings { get; }

        /// <summary>
        /// Gets configuration values for changing peer service names based on configuration
        /// </summary>
        internal IReadOnlyDictionary<string, string>? PeerServiceNameMappings { get; }

        /// <summary>
        /// Gets a value indicating the size in bytes of the trace buffer
        /// </summary>
        internal int TraceBufferSize { get; }

        /// <summary>
        /// Gets a value indicating the batch interval for the serialization queue, in milliseconds.
        /// Set to 0 to disable.
        /// </summary>
        internal int TraceBatchInterval { get; }

        /// <summary>
        /// Gets a value indicating whether the feature flag to enable the updated ASP.NET resource names is enabled
        /// </summary>
        /// <seealso cref="ConfigurationKeys.FeatureFlags.RouteTemplateResourceNamesEnabled"/>
        internal bool RouteTemplateResourceNamesEnabled { get; }

        /// <summary>
        /// Gets a value indicating whether resource names for ASP.NET and ASP.NET Core spans should be expanded. Only applies
        /// when <see cref="RouteTemplateResourceNamesEnabled"/> or <see cref="SingleSpanAspNetCoreEnabled"/> are <code>true</code>.
        /// </summary>
        internal bool ExpandRouteTemplatesEnabled { get; }

        /// <summary>
        /// Gets a value indicating whether single-span ASP.NET Core instrumentation should be used.
        /// </summary>
        /// <seealso cref="ConfigurationKeys.FeatureFlags.SingleSpanAspNetCoreEnabled"/>
        internal bool SingleSpanAspNetCoreEnabled { get; }

        /// <summary>
        /// Gets the direct log submission settings.
        /// </summary>
        internal DirectLogSubmissionSettings LogSubmissionSettings { get; }

        /// <summary>
        /// Gets a value indicating the trace methods configuration.
        /// </summary>
        internal string TraceMethods { get; }

        /// <summary>
        /// Gets a value indicating whether the activity listener is enabled or not.
        /// </summary>
        internal bool IsActivityListenerEnabled { get; }

        /// <summary>
        /// Gets a value indicating whether data streams monitoring is enabled or not.
        /// </summary>
        internal bool IsDataStreamsMonitoringEnabled { get; }

        /// <summary>
        /// Gets a value indicating whether data streams configuration is present or not (set to true or false).
        /// </summary>
        internal bool IsDataStreamsMonitoringInDefaultState { get; }

        /// <summary>
        /// Gets a raw value for DSM extractors
        /// </summary>
        internal List<DataStreamsTransactionExtractor> DataStreamsTransactionExtractors { get; }

        /// <summary>
        /// Gets a value indicating whether data streams schema extraction is enabled or not.
        /// </summary>
        internal bool IsDataStreamsSchemaExtractionEnabled => IsDataStreamsMonitoringEnabled && !IsDataStreamsMonitoringInDefaultState;

        /// <summary>
        /// Gets a value indicating whether to inject legacy binary headers for Data Streams.
        /// </summary>
        internal bool IsDataStreamsLegacyHeadersEnabled { get; }

        /// <summary>
        /// Gets a value indicating whether the rare sampler is enabled or not.
        /// </summary>
        internal bool IsRareSamplerEnabled { get; }

        /// <summary>
        /// Gets a value indicating whether the tracer is running in AzureAppServices (AAS).
        /// </summary>
        internal bool IsRunningInAzureAppService => AzureAppServiceMetadata is not null;

        /// <summary>
        /// Gets a value indicating whether the tracer is running in Azure Functions.
        /// </summary>
        internal bool IsRunningInAzureFunctions => AzureAppServiceMetadata?.IsFunctionsApp ?? false;

        /// <summary>
        /// Gets a value indicating whether the tracer is running in Google Cloud Functions
        /// </summary>
        internal bool IsRunningInGCPFunctions { get; }

        /// <summary>
        /// Gets a value indicating whether the tracer is running in AWS Lambda, Azure Functions or Google Cloud Functions.
        /// </summary>
        internal bool IsRunningInServerless => LambdaMetadata.IsRunningInLambda || IsRunningInAzureFunctions || IsRunningInGCPFunctions;

        /// <summary>
        /// Gets the AWS Lambda settings, including whether we're currently running in Lambda
        /// </summary>
        internal LambdaMetadata LambdaMetadata { get; }

        /// <summary>
        /// Gets a value indicating whether the tracer should propagate service data in db queries
        /// </summary>
        internal DbmPropagationLevel DbmPropagationMode { get; }

        /// <summary>
        /// Gets a value indicating whether the tracer should inject Base Hash in SQL Comments.
        /// Default value is false (disabled).
        /// </summary>
        internal bool DbmInjectSqlBasehash { get; }

        /// <summary>
        /// Gets a value indicating whether the tracer will generate 128-bit trace ids
        /// instead of 64-bits trace ids.
        /// </summary>
        internal bool TraceId128BitGenerationEnabled { get; }

        /// <summary>
        /// Gets a value indicating whether the tracer will inject 128-bit trace ids into logs, if available,
        /// instead of 64-bit trace ids. Note that a 128-bit trace id may be received from an upstream service
        /// even if we are not generating them.
        /// </summary>
        internal bool TraceId128BitLoggingEnabled { get; }

        /// <summary>
        /// Gets a value indicating whether the tracer will send the shell commands of
        /// the "command_execution" integration to the agent.
        /// </summary>
        internal bool CommandsCollectionEnabled { get; }

        /// <summary>
        /// Gets a value indicating whether the tracer will bypass .NET Framework's
        /// HttpRequestUrl caching when HttpRequest.Url is accessed.
        /// </summary>
        internal bool BypassHttpRequestUrlCachingEnabled { get; }

        /// <summary>
        /// Gets a value indicating whether the tracer will inject context into
        /// StoredProcedure commands for Microsoft SQL Server.
        /// Requires the <see cref="DbmPropagationMode"/> to be set to either <see cref="DbmPropagationLevel.Service"/> or <see cref="DbmPropagationLevel.Full"/>.
        /// </summary>
        internal bool InjectContextIntoStoredProceduresEnabled { get; }

        /// <summary>
        /// Gets the AAS settings
        /// </summary>
        internal ImmutableAzureAppServiceSettings? AzureAppServiceMetadata { get; }

        /// <summary>
        /// Gets the GCP Function settings
        /// </summary>
        internal ImmutableGCPFunctionSettings? GCPFunctionSettings { get; }

        /// <summary>
        /// Gets a value indicating whether to calculate the peer.service tag from predefined precursor attributes when using the v0 schema.
        /// </summary>
        internal bool PeerServiceTagsEnabled { get; }

        /// <summary>
        /// Gets a value indicating whether to remove the service names when using the v0 schema.
        /// </summary>
        internal bool RemoveClientServiceNamesEnabled { get; }

        /// <summary>
        /// Gets a value indicating whether to add span pointers on AWS requests.
        /// </summary>
        internal bool SpanPointersEnabled { get; }

        /// <summary>
        /// Gets a value indicating whether the _datadog trace context injected into AWS Lambda
        /// event payloads is removed before the customer handler reads them.
        /// </summary>
        /// <seealso cref="ConfigurationKeys.Aws.LambdaStripContextEnabled"/>
        internal bool AwsLambdaStripContextEnabled { get; }

        /// <summary>
        /// Gets the metadata schema version
        /// </summary>
        internal SchemaVersion MetadataSchemaVersion { get; }

        /// <summary>
        /// Gets a value indicating whether remote configuration has been explicitly disabled.
        /// </summary>
        internal bool RemoteConfigurationEnabled { get; }

        /// <summary>
        /// Gets the disabled ADO.NET Command Types that won't have spans generated for them.
        /// </summary>
        internal HashSet<string> DisabledAdoNetCommandTypes { get; }

        /// <summary>
        /// Gets a value indicating whether APM span enrichment is enabled; see <see cref="FeatureFlags"/>.
        /// </summary>
        internal bool IsSpanEnrichmentEnabled { get; }

        /// <summary>
        /// Gets the Feature Flags settings, which select where flag configuration is delivered from.
        /// </summary>
        internal FeatureFlagsSettings FeatureFlags { get; }

        /// <summary>
        /// Gets a value indicating whether partial flush is enabled
        /// </summary>
        public bool PartialFlushEnabled { get; }

        /// <summary>
        /// Gets the minimum number of closed spans in a trace before it's partially flushed
        /// </summary>
        public int PartialFlushMinSpans { get; }

        internal SettingsManager Manager { get; }

        internal List<string> JsonConfigurationFilePaths { get; } = new();

        /// <summary>
        /// Gets which GraphQL error extensions to capture.
        /// A comma-separated list of extension keys to capture. Empty or not present means no extensions are captured.        /// </summary>
        /// <seealso cref="ConfigurationKeys.GraphQLErrorExtensions"/>
        internal string[] GraphQLErrorExtensions { get; }

        /// <summary>
        /// Gets a value indicating whether remote configuration is potentially available.
        /// RCM requires the "full" Go agent (not just the trace agent, and not the Rust agents),
        /// so is not available in some scenarios. It may also be explicitly disabled.
        /// </summary>
        // NOTE: when we clean this up, see also EnvironmentHelpers.IsServerlessEnvironment()
        internal bool IsRemoteConfigurationAvailable =>
            RemoteConfigurationEnabled &&
            !IsRunningInAzureAppService &&
            !IsRunningInAzureFunctions &&
            !IsRunningInGCPFunctions &&
            !LambdaMetadata.IsRunningInLambda;

        internal static TracerSettings FromDefaultSourcesInternal()
            => new(GlobalConfigurationSource.Instance, TelemetryFactory.Config, new());

        /// <summary>
        /// Reads <see cref="ConfigurationKeys.OpenTelemetry.SdkDisabled"/>. Only "true" (case-insensitive) is valid:
        /// "false", unset, empty and other values leave the DD_* settings in charge.
        /// Every reader uses this, so they all resolve the same value across composite sources.
        /// </summary>
        internal static ConfigurationBuilder.StructConfigurationResultWithKey<bool> GetOtelSdkDisabled(in ConfigurationBuilder config)
            => config
              .WithKeys(ConfigurationKeys.OpenTelemetry.SdkDisabled)
              .AsBoolResult(
                   value => string.Equals(value, "true", StringComparison.OrdinalIgnoreCase)
                                ? ParsingResult<bool>.Success(result: true)
                                : ParsingResult<bool>.Failure());

        internal static bool IsOtelSdkDisabled(in ConfigurationBuilder config)
            => GetOtelSdkDisabled(in config).ConfigurationResult is { IsValid: true, Result: true };

        /// <summary>
        /// Reads <see cref="ConfigurationKeys.SdkMode"/>: "otel" or "datadog", case-insensitive, with surrounding whitespace ignored.
        /// Unset and empty values give "datadog". Other values are recorded as invalid in telemetry, and "datadog" is used instead.
        /// Every reader uses this, so they all resolve the same value across composite sources.
        /// </summary>
        internal static string GetSdkMode(in ConfigurationBuilder config, out bool isInvalid)
        {
            var result = config.WithKeys(ConfigurationKeys.SdkMode).AsStringResult(ParseSdkMode);
            isInvalid = result.ConfigurationResult is { IsPresent: true, IsValid: false };
            return result.WithDefault(new DefaultResult<string>(SdkModeValues.Datadog, SdkModeValues.Datadog));
        }

        private static ParsingResult<string> ParseSdkMode(string value)
        {
            var sdkMode = value.Trim();
            if (string.Equals(sdkMode, SdkModeValues.Otel, StringComparison.OrdinalIgnoreCase))
            {
                return ParsingResult<string>.Success(SdkModeValues.Otel);
            }

            if (sdkMode.Length == 0 || string.Equals(sdkMode, SdkModeValues.Datadog, StringComparison.OrdinalIgnoreCase))
            {
                return ParsingResult<string>.Success(SdkModeValues.Datadog);
            }

            return ParsingResult<string>.Failure();
        }

        /// <summary>
        /// Resolves a setting that <see cref="ConfigurationKeys.SdkMode"/> enables by default. A valid explicit value wins.
        /// Otherwise, the value is <c>true</c> in OpenTelemetry mode, recorded with the calculated origin,
        /// and <c>false</c> in Datadog mode.
        /// </summary>
        internal static bool WithSdkModeDefault(in ConfigurationBuilder.StructConfigurationResultWithKey<bool> result, bool otelSdkMode)
        {
            if (!otelSdkMode || result.ConfigurationResult is { IsValid: true })
            {
                return result.WithDefault(false);
            }

            result.Telemetry.Record(result.Key, true, ConfigurationOrigins.Calculated);
            return true;
        }

        internal static ReadOnlyDictionary<string, string>? TrimConfigKeysValues(ConfigurationBuilder.HasKeys key)
        {
            var mappings = key.AsDictionary()
              ?.Where(kvp => !string.IsNullOrWhiteSpace(kvp.Key) && !string.IsNullOrWhiteSpace(kvp.Value))
               .ToDictionary(kvp => kvp.Key.Trim(), kvp => kvp.Value.Trim());
            return mappings is not null ? new(mappings) : null;
        }

        internal static string[] TrimSplitString(string? textValues, char[] separators)
        {
            if (string.IsNullOrWhiteSpace(textValues))
            {
                return Array.Empty<string>();
            }

            var values = textValues!.Split(separators);
            var list = new List<string>(values.Length);

            foreach (var value in values)
            {
                if (!string.IsNullOrWhiteSpace(value))
                {
                    var trimmedValue = value.Trim();
                    if (!list.Contains(trimmedValue))
                    {
                        list.Add(trimmedValue);
                    }
                }
            }

            return list.ToArray();
        }

        internal string GetDefaultHttpClientExclusions()
        {
            if (IsRunningInAzureAppService)
            {
                return ImmutableAzureAppServiceSettings.DefaultHttpClientExclusions;
            }

            if (LambdaMetadata.IsRunningInLambda)
            {
                return LambdaMetadata.DefaultHttpClientExclusions;
            }

            return string.Empty;
        }

        private static DbmPropagationResult? ToDbmPropagationInput(string inputValue)
        {
            inputValue = inputValue.Trim(); // we know inputValue isn't null (and have tests for it)
            if (inputValue.Equals("disabled", StringComparison.OrdinalIgnoreCase))
            {
                return new(DbmPropagationLevel.Disabled);
            }
            else if (inputValue.Equals("service", StringComparison.OrdinalIgnoreCase))
            {
                return new(DbmPropagationLevel.Service);
            }
            else if (inputValue.Equals("dynamic_service", StringComparison.OrdinalIgnoreCase))
            {
                return new(DbmPropagationLevel.Service, forceInjectBaseHash: true);
            }
            else if (inputValue.Equals("full", StringComparison.OrdinalIgnoreCase))
            {
                return new(DbmPropagationLevel.Full);
            }
            else
            {
                Log.Warning("Wrong setting '{PropagationInput}' for DD_DBM_PROPAGATION_MODE supported values include: disabled, service, dynamic_service or full", inputValue);
                return null;
            }
        }

        private static ConfigurationBuilder.ClassConfigurationResultWithKey<string[]> NormalizeOtelPropagators(
            in ConfigurationBuilder.ClassConfigurationResultWithKey<string[]> original,
            OverrideErrorLog errorLog)
        {
            var result = original.ConfigurationResult;

            // Normalize only the selected source; the converter runs once per source.
            if (result is { IsValid: true, Result: { } styles })
            {
                var propagatorsBySupport = styles.ToLookup(IsSupportedOtelPropagator);
                if (!propagatorsBySupport.Contains(false))
                {
                    return original;
                }

                errorLog.LogUnsupportedValues(original.Key, [..propagatorsBySupport[false]]);
                result = ConfigurationResult<string[]>.Valid(
                    [..propagatorsBySupport[true]],
                    result.TelemetryOverride);
            }
            else if (result.IsPresent)
            {
                // Report once before sharing the result between injection and extraction.
                errorLog.LogInvalidConfiguration(original.Key);
                result = ConfigurationResult<string[]>.NotFound();
            }
            else
            {
                return original;
            }

            return new(original.Telemetry, original.Key, original.RecordValue, result);
        }

        private static bool IsSupportedOtelPropagator(string propagator)
            => SpanContextPropagatorFactory.GetPropagator(propagator) is not null
            || string.Equals(propagator, "none", StringComparison.OrdinalIgnoreCase);

        private static ParsingResult<OtlpProtocol> UnsupportedOtlpProtocol(string inputValue)
        {
            Log.Warning("Unsupported OTLP protocol '{Protocol}'. Supported values are 'grpc', 'http/protobuf' and 'http/json'. Using default: http/protobuf", inputValue);
            return ParsingResult<OtlpProtocol>.Failure();
        }

        private readonly struct DbmPropagationResult(DbmPropagationLevel level, bool forceInjectBaseHash = false)
        {
            public readonly DbmPropagationLevel EffectiveLevel = level;
            public readonly bool ForceInjectBaseHash = forceInjectBaseHash;
        }
    }
}
