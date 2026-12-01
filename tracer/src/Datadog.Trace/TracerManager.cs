// <copyright file="TracerManager.cs" company="Datadog">
// Unless explicitly stated otherwise all files in this repository are licensed under the Apache 2 License.
// This product includes software developed at Datadog (https://www.datadoghq.com/). Copyright 2017 Datadog, Inc.
// </copyright>

using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Runtime.CompilerServices;
using System.Threading;
using System.Threading.Tasks;
using Datadog.Trace.Agent;
using Datadog.Trace.Agent.DiscoveryService;
using Datadog.Trace.AppSec;
using Datadog.Trace.ClrProfiler;
using Datadog.Trace.Configuration;
using Datadog.Trace.Configuration.ConfigurationSources.Telemetry;
using Datadog.Trace.Configuration.Schema;
using Datadog.Trace.ContinuousProfiler;
using Datadog.Trace.DataStreamsMonitoring;
using Datadog.Trace.Debugger;
using Datadog.Trace.DogStatsd;
using Datadog.Trace.FeatureFlags;
using Datadog.Trace.LibDatadog.ServiceDiscovery;
using Datadog.Trace.Logging;
using Datadog.Trace.Logging.DirectSubmission;
using Datadog.Trace.Logging.TracerFlare;
using Datadog.Trace.OpenTelemetry;
using Datadog.Trace.PlatformHelpers;
using Datadog.Trace.Processors;
using Datadog.Trace.Propagators;
using Datadog.Trace.RemoteConfigurationManagement;
using Datadog.Trace.RuntimeMetrics;
using Datadog.Trace.Sampling;
using Datadog.Trace.SourceGenerators;
using Datadog.Trace.Telemetry;
using Datadog.Trace.Util;
using Datadog.Trace.Util.Http;
using Datadog.Trace.Util.Json;
using Datadog.Trace.Vendors.Newtonsoft.Json;
using Datadog.Trace.Vendors.Serilog.Events;
using Datadog.Trace.Vendors.StatsdClient;

namespace Datadog.Trace
{
    /// <summary>
    /// This class is responsible for managing the singleton objects associated with a Tracer.
    /// In normal usage, the <see cref="Instance"/> should be the only "live" instance. For testing
    /// purposes, we still need to create instances and keep them separate.
    /// </summary>
    internal class TracerManager
    {
        private static readonly IDatadogLogger Log = DatadogLogging.GetLoggerFor<TracerManager>();

        private static volatile bool _firstInitialization = true;
        private static Timer _heartbeatTimer;

        private static TracerManager _instance;
        private static bool _globalInstanceInitialized;
        private static object _globalInstanceLock = new();

        private readonly IDisposable _settingSubscription;
        private PerTraceSettings _perTraceSettings;
        private volatile bool _isClosing;
        private Task _remoteConfigurationPredecessor;
        private Task _remoteConfigurationExitPredecessor;
        private bool _remoteConfigurationStartScheduled;

        public TracerManager(
            TracerSettings settings,
            IAgentWriter agentWriter,
            IScopeManager scopeManager,
            IStatsdManager statsd,
            RuntimeMetricsWriter runtimeMetricsWriter,
            DirectLogSubmissionManager directLogSubmission,
            ITelemetryController telemetry,
            IDiscoveryService discoveryService,
            DataStreamsManager dataStreamsManager,
            IGitMetadataTagsProvider gitMetadataTagsProvider,
            ITraceSampler traceSampler,
            ISpanSampler spanSampler,
            IRemoteConfigurationManager remoteConfigurationManager,
            IDynamicConfigurationManager dynamicConfigurationManager,
            ITracerFlareManager tracerFlareManager,
            ISpanEventsManager spanEventsManager,
            FeatureFlagsModule featureFlagsModule,
            ServiceRemappingHash serviceRemappingHash,
            ITraceProcessor[] traceProcessors = null)
        {
            Settings = settings;
            AgentWriter = agentWriter;
            ScopeManager = scopeManager;
            Statsd = statsd;
            RuntimeMetrics = runtimeMetricsWriter;
            GitMetadataTagsProvider = gitMetadataTagsProvider;
            DataStreamsManager = dataStreamsManager;
            DirectLogSubmission = directLogSubmission;
            Telemetry = telemetry;
            DiscoveryService = discoveryService;
            TraceProcessors = traceProcessors ?? [];
            QueryStringManager = new(settings.QueryStringReportingEnabled, settings.ObfuscationQueryStringRegexTimeout, settings.QueryStringReportingSize, settings.ObfuscationQueryStringRegex);
            var lstTagProcessors = new List<ITagProcessor>(TraceProcessors.Length);
            foreach (var traceProcessor in TraceProcessors)
            {
                if (traceProcessor?.GetTagProcessor() is { } tagProcessor)
                {
                    lstTagProcessors.Add(tagProcessor);
                }
            }

            TagProcessors = lstTagProcessors.ToArray();

            RemoteConfigurationManager = remoteConfigurationManager;
            DynamicConfigurationManager = dynamicConfigurationManager;
            TracerFlareManager = tracerFlareManager;
            SpanEventsManager = spanEventsManager;
            FeatureFlags = featureFlagsModule;

            ServiceRemappingHash = serviceRemappingHash;

            SpanContextPropagator = SpanContextPropagatorFactory.GetSpanContextPropagator(settings.PropagationStyleInject, settings.PropagationStyleExtract, settings.PropagationExtractFirstOnly, settings.PropagationBehaviorExtract);
            UpdatePerTraceSettings(settings.Manager.InitialMutableSettings);
            _settingSubscription = settings.Manager.SubscribeToChanges(changes =>
            {
                if (changes.UpdatedMutable is { } mutable)
                {
                    UpdatePerTraceSettings(mutable);
                }
            });

            void UpdatePerTraceSettings(MutableSettings mutableSettings)
            {
                var schema = new NamingSchema(settings.MetadataSchemaVersion, settings.PeerServiceTagsEnabled, settings.RemoveClientServiceNamesEnabled, mutableSettings.DefaultServiceName, mutableSettings.ServiceNameMappings, settings.PeerServiceNameMappings);
                Interlocked.Exchange(ref _perTraceSettings, new(traceSampler, spanSampler, schema, mutableSettings));
            }
        }

        /// <summary>
        /// Gets the global <see cref="TracerManager"/> instance used by all <see cref="Tracer"/> instances
        /// </summary>
        public static TracerManager Instance
        {
            get
            {
                return LazyInitializer.EnsureInitialized(
                    ref _instance,
                    ref _globalInstanceInitialized,
                    ref _globalInstanceLock,
                    () => CreateInitializedTracer(settings: null, TracerManagerFactory.Instance));
            }
        }

        public IGitMetadataTagsProvider GitMetadataTagsProvider { get; }

        /// <summary>
        /// Gets this tracer's settings.
        /// </summary>
        public TracerSettings Settings { get; }

        public IAgentWriter AgentWriter { get; }

        /// <summary>
        /// Gets the tracer's scope manager, which determines which span is currently active, if any.
        /// </summary>
        public IScopeManager ScopeManager { get; }

        public DirectLogSubmissionManager DirectLogSubmission { get; }

        /// Gets the global <see cref="QueryStringManager"/> instance.
        public QueryStringManager QueryStringManager { get; }

        public IStatsdManager Statsd { get; }

        public ITraceProcessor[] TraceProcessors { get; }

        public ITagProcessor[] TagProcessors { get; }

        public ITelemetryController Telemetry { get; }

        public IDiscoveryService DiscoveryService { get; }

        public DataStreamsManager DataStreamsManager { get; }

        public IRemoteConfigurationManager RemoteConfigurationManager { get; }

        public IDynamicConfigurationManager DynamicConfigurationManager { get; }

        public ITracerFlareManager TracerFlareManager { get; }

        public RuntimeMetricsWriter RuntimeMetrics { get; }

        public ISpanEventsManager SpanEventsManager { get; }

        public FeatureFlagsModule FeatureFlags { get; }

        public PerTraceSettings PerTraceSettings => Volatile.Read(ref _perTraceSettings);

        public SpanContextPropagator SpanContextPropagator { get; }

        public ServiceRemappingHash ServiceRemappingHash { get; }

        internal bool IsCurrent => !_isClosing && ReferenceEquals(Volatile.Read(ref _instance), this);

        /// <summary>
        /// Replaces the global <see cref="TracerManager"/> settings. This affects all <see cref="Tracer"/> instances
        /// which use the global <see cref="TracerManager"/>
        /// </summary>
        /// <param name="settings">The settings to use </param>
        /// <param name="factory">The factory to use to create the <see cref="TracerManager"/></param>
        public static void ReplaceGlobalManager(TracerSettings settings, TracerManagerFactory factory)
        {
            TracerManager oldManager;
            TracerManager newManager;
            Task remoteConfigurationRetirement = null;
            lock (_globalInstanceLock)
            {
                oldManager = _instance;
                newManager = CreateInitializedTracer(settings, factory);
                if (oldManager is not null)
                {
                    oldManager._isClosing = true;
                    newManager._remoteConfigurationPredecessor = oldManager._remoteConfigurationPredecessor;
                    newManager._remoteConfigurationExitPredecessor = oldManager._remoteConfigurationExitPredecessor;
                    if (oldManager.RemoteConfigurationManager is { } oldConfiguration
                     && !ReferenceEquals(oldConfiguration, newManager.RemoteConfigurationManager)
                     && oldConfiguration.PrepareRetirement(out var drainAtProcessExit) is { } finishRetirement)
                    {
                        remoteConfigurationRetirement = oldManager.RetireRemoteConfiguration(newManager, finishRetirement);
                        newManager._remoteConfigurationPredecessor = remoteConfigurationRetirement;
                        if (drainAtProcessExit)
                        {
                            newManager._remoteConfigurationExitPredecessor = remoteConfigurationRetirement;
                        }
                    }
                }

                _instance = newManager;
                _globalInstanceInitialized = true;
            }

            if (oldManager is not null)
            {
                // Fire and forget
                _ = CleanUpOldTracerManager(oldManager, newManager, remoteConfigurationRetirement);
            }
        }

        /// <summary>
        /// Sets the global tracer instance without any validation or cleanup.
        /// Intended use is for unit testing only
        /// </summary>
        public static void UnsafeReplaceGlobalManager(TracerManager instance)
        {
            lock (_globalInstanceLock)
            {
                _instance = instance;
                _globalInstanceInitialized = true;
            }
        }

        internal static void InitializeDebugger()
        {
            lock (_globalInstanceLock)
            {
                if (Instance is { IsCurrent: true } owner)
                {
                    DebuggerManager.Start(owner);
                }
            }
        }

        internal bool TryRunWhileCurrent(Action update)
        {
            lock (_globalInstanceLock)
            {
                if (!IsCurrent)
                {
                    return false;
                }

                update();
                return true;
            }
        }

        internal bool TryRunWhileCurrent(Func<bool> update)
        {
            lock (_globalInstanceLock)
            {
                return IsCurrent && update();
            }
        }

        /// <summary>
        /// Start internal processes that require Tracer.Instance is already set
        /// </summary>
        internal void Start()
        {
            // Must be idempotent and thread safe
            DirectLogSubmission?.Sink.Start();
            Telemetry?.Start();
            ScheduleRemoteConfigurationStart();

            SpanEventsManager.Start();
        }

        private void StartRemoteConfiguration()
        {
            DebuggerManager.StartRemoteConfigurationHandoff(this);

            if (RemoteConfigurationManager.IsEnabled && Settings.FeatureFlags.Source == FeatureFlagsSource.RemoteConfig)
            {
                FeatureFlags?.SubscribeToRemoteConfiguration();
            }

            DynamicConfigurationManager.Start(this);
            TracerFlareManager.Start();
            RemoteConfigurationManager.Start(this);
        }

        private void ScheduleRemoteConfigurationStart()
        {
            lock (_globalInstanceLock)
            {
                if (_isClosing || _remoteConfigurationStartScheduled)
                {
                    return;
                }

                _remoteConfigurationStartScheduled = true;
                var predecessor = _remoteConfigurationPredecessor;
                if (predecessor is null || predecessor.Status == TaskStatus.RanToCompletion)
                {
                    StartRemoteConfiguration();
                    return;
                }

                _ = Task.Run(async () =>
                {
                    try
                    {
                        await predecessor.ConfigureAwait(false);
                        lock (_globalInstanceLock)
                        {
                            if (!_isClosing)
                            {
                                StartRemoteConfiguration();
                            }
                        }
                    }
                    catch (Exception error)
                    {
                        Log.Error(error, "Error starting remote configuration after replacing the tracer manager");
                    }
                });
            }
        }

        private Task RetireRemoteConfiguration(TracerManager successor, Func<Task> finishRetirement)
        {
            return Task.Run(async () =>
            {
                try
                {
                    // Another replacement can arrive while this instance is waiting for its predecessor.
                    await AwaitRemoteConfigurationAsync(_remoteConfigurationPredecessor, finishRetirement()).ConfigureAwait(false);
                }
                finally
                {
                    DisposeRemoteConfigurationSubscriptions(this, successor);
                    if (Settings.FeatureFlags.Source == FeatureFlagsSource.RemoteConfig && FeatureFlags != successor.FeatureFlags)
                    {
                        FeatureFlags?.Dispose();
                    }
                }
            });
        }

        private async Task ShutdownRemoteConfigurationAsync(Func<Task> finishDrain)
        {
            try
            {
                await AwaitRemoteConfigurationAsync(_remoteConfigurationExitPredecessor, finishDrain?.Invoke() ?? Task.CompletedTask).ConfigureAwait(false);
            }
            catch (Exception error)
            {
                Log.Error(error, "Error stopping remote configuration during tracer shutdown");
            }
            finally
            {
                DisposeRemoteConfigurationSubscriptions(this, null);
            }
        }

        private async Task DisposeFeatureFlagsAfterRemoteConfigurationAsync(Task stopped)
        {
            try
            {
                await stopped.ConfigureAwait(false);
            }
            finally
            {
                await DisposeFeatureFlagsAsync().ConfigureAwait(false);
            }
        }

        private Task DisposeFeatureFlagsAsync()
        {
            Log.Debug("Disposing FeatureFlagsManager");
            return FeatureFlags?.DisposeAsync() ?? Task.CompletedTask;
        }

        /// <summary>
        /// Internal for testing only.
        /// Run all the shutdown tasks for a standalone <see cref="TracerManager"/> instance,
        /// stopping the background processes.
        /// </summary>
        [TestingOnly]
        internal Task ShutdownAsync() => RunShutdownTasksAsync(this, null);

        private static async Task CleanUpOldTracerManager(TracerManager oldManager, TracerManager newManager, Task remoteConfigurationRetirement)
        {
            try
            {
                oldManager._settingSubscription.Dispose();
                var agentWriterReplaced = false;
                if (oldManager.AgentWriter != newManager.AgentWriter && oldManager.AgentWriter is not null)
                {
                    agentWriterReplaced = true;
                    await oldManager.AgentWriter.FlushAndCloseAsync().ConfigureAwait(false);
                }

                var runtimeMetricsWriterReplaced = false;
                if (oldManager.RuntimeMetrics != newManager.RuntimeMetrics)
                {
                    runtimeMetricsWriterReplaced = true;
                    oldManager.RuntimeMetrics?.Dispose();
                }

                var statsdReplaced = false;
                if (oldManager.Statsd != newManager.Statsd)
                {
                    statsdReplaced = true;
                    if (oldManager.Statsd is not null)
                    {
                        await oldManager.Statsd.DisposeAsync().ConfigureAwait(false);
                    }
                }

                var discoveryReplaced = false;
                if (oldManager.DiscoveryService != newManager.DiscoveryService && oldManager.DiscoveryService is not null)
                {
                    discoveryReplaced = true;
                    await oldManager.DiscoveryService.DisposeAsync().ConfigureAwait(false);
                }

                var dataStreamsReplaced = false;
                if (oldManager.DataStreamsManager != newManager.DataStreamsManager && oldManager.DataStreamsManager is not null)
                {
                    dataStreamsReplaced = true;
                    await oldManager.DataStreamsManager.DisposeAsync().ConfigureAwait(false);
                }

                var configurationManagerReplaced = oldManager.RemoteConfigurationManager != newManager.RemoteConfigurationManager && oldManager.RemoteConfigurationManager is not null;
                var dynamicConfigurationManagerReplaced = oldManager.DynamicConfigurationManager != newManager.DynamicConfigurationManager && oldManager.DynamicConfigurationManager is not null;
                var tracerFlareManagerReplaced = oldManager.TracerFlareManager != newManager.TracerFlareManager && oldManager.TracerFlareManager is not null;
                if (remoteConfigurationRetirement is not null)
                {
                    await remoteConfigurationRetirement.ConfigureAwait(false);
                }
                else
                {
                    if (configurationManagerReplaced)
                    {
                        oldManager.RemoteConfigurationManager.Dispose();
                    }

                    DisposeRemoteConfigurationSubscriptions(oldManager, newManager);
                }

                var featureFlagsReplaced = oldManager.FeatureFlags != newManager.FeatureFlags && oldManager.FeatureFlags is not null;
                if (featureFlagsReplaced
                 && (remoteConfigurationRetirement is null || oldManager.Settings.FeatureFlags.Source != FeatureFlagsSource.RemoteConfig))
                {
                    oldManager.FeatureFlags.Dispose();
                }

                Log.Information(
                    exception: null,
                    "Replaced global instances. AgentWriter: {AgentWriterReplaced}, StatsD: {StatsDReplaced}, RuntimeMetricsWriter: {RuntimeMetricsWriterReplaced}, Discovery: {DiscoveryReplaced}, DataStreamsManager: {DataStreamsManagerReplaced}, RemoteConfigurationManager: {ConfigurationManagerReplaced}, DynamicConfigurationManager: {DynamicConfigurationManagerReplaced}, TracerFlareManager {TracerFlareManagerReplaced}, FeatureFlags {FeatureFlagsReplaced}",
                    new object[] { agentWriterReplaced, statsdReplaced, runtimeMetricsWriterReplaced, discoveryReplaced, dataStreamsReplaced, configurationManagerReplaced, dynamicConfigurationManagerReplaced, tracerFlareManagerReplaced, featureFlagsReplaced });
            }
            catch (Exception ex)
            {
                Log.Error(ex, "Error cleaning up old tracer manager");
            }
        }

        private static Task AwaitRemoteConfigurationAsync(Task predecessor, Task stopped)
            => predecessor is { Status: not TaskStatus.RanToCompletion } ? Task.WhenAll(predecessor, stopped) : stopped;

        private static void DisposeRemoteConfigurationSubscriptions(TracerManager oldManager, TracerManager newManager)
        {
            if (oldManager.DynamicConfigurationManager != newManager?.DynamicConfigurationManager)
            {
                Log.Debug("Disposing DynamicConfigurationManager");
                oldManager.DynamicConfigurationManager?.Dispose();
            }

            if (oldManager.TracerFlareManager != newManager?.TracerFlareManager)
            {
                Log.Debug("Disposing TracerFlareManager");
                oldManager.TracerFlareManager?.Dispose();
            }
        }

        private static async Task WriteDiagnosticLog(TracerManager instance, MutableSettings mutableSettings, ExporterSettings exporterSettings)
        {
            try
            {
                if (instance._isClosing)
                {
                    return;
                }

                string agentError = null;
                var instanceSettings = instance.Settings;

                // In AAS, the trace agent is deployed alongside the tracer and managed by the tracer
                // Disable this check as it may hit the trace agent before it is ready to receive requests and give false negatives
                // Also disable if tracing is not enabled (as likely to be in an environment where agent is not available)
                if (mutableSettings.TraceEnabled && !instanceSettings.IsRunningInAzureAppService)
                {
                    try
                    {
                        var success = await instance.AgentWriter.Ping().ConfigureAwait(false);

                        if (!success)
                        {
                            agentError = "An error occurred while sending traces to the agent";
                        }
                    }
                    catch (Exception ex)
                    {
                        agentError = ex.Message;
                    }
                }

                var stringWriter = new StringWriter();

                using (var writer = new JsonTextWriter(stringWriter) { ArrayPool = JsonArrayPool.Shared })
                {
                    void WriteDictionary(IReadOnlyDictionary<string, string> dictionary)
                    {
                        writer.WriteStartArray();

                        if (dictionary is not null)
                        {
                            foreach (var kvp in dictionary)
                            {
                                writer.WriteValue($"{kvp.Key}:{kvp.Value}");
                            }
                        }

                        writer.WriteEndArray();
                    }

                    void WriteOtlpExporterSettings(string signal, Uri endpoint, OtlpProtocol protocol, IEnumerable<KeyValuePair<string, string>> headers)
                    {
                        writer.WritePropertyName($"OTEL_EXPORTER_OTLP_{signal}_ENDPOINT");
                        writer.WriteValue(UriHelpers.CleanUri(endpoint, removeScheme: false, tryRemoveIds: false));

                        writer.WritePropertyName($"OTEL_EXPORTER_OTLP_{signal}_PROTOCOL");
                        writer.WriteValue(ExporterSettings.GetOtlpProtocolName(protocol));

                        writer.WritePropertyName($"OTEL_EXPORTER_OTLP_{signal}_HEADERS");
                        writer.WriteStartObject();
                        foreach (var header in headers)
                        {
                            writer.WritePropertyName(header.Key);
                            writer.WriteValue("<redacted>");
                        }

                        writer.WriteEndObject();
                    }

                    // ReSharper disable MethodHasAsyncOverload
                    writer.WriteStartObject();

                    writer.WritePropertyName("date");
                    writer.WriteValue(DateTime.Now);

                    writer.WritePropertyName("os_name");
                    writer.WriteValue(FrameworkDescription.Instance.OSPlatform);

                    writer.WritePropertyName("os_version");
                    writer.WriteValue(Environment.OSVersion.ToString());

                    writer.WritePropertyName("version");
                    writer.WriteValue(TracerConstants.SemanticVersion);

                    writer.WritePropertyName("native_tracer_version");
                    writer.WriteValue(Instrumentation.GetNativeTracerVersion());

                    writer.WritePropertyName("platform");
                    writer.WriteValue(FrameworkDescription.Instance.ProcessArchitecture);

                    writer.WritePropertyName("lang");
                    writer.WriteValue(FrameworkDescription.Instance.Name);

                    writer.WritePropertyName("lang_version");
                    writer.WriteValue(FrameworkDescription.Instance.ProductVersion);

                    writer.WritePropertyName("env");
                    writer.WriteValue(mutableSettings.Environment);

                    writer.WritePropertyName("enabled");
                    writer.WriteValue(mutableSettings.TraceEnabled);

                    writer.WritePropertyName("service");
                    writer.WriteValue(mutableSettings.DefaultServiceName);

                    writer.WritePropertyName("agent_url");
                    writer.WriteValue(exporterSettings.TraceAgentUriBase);

                    writer.WritePropertyName("agent_transport");
                    writer.WriteValue(exporterSettings.TracesTransport.ToString());

                    writer.WritePropertyName("debug");
                    writer.WriteValue(GlobalSettings.Instance.DebugEnabled);

                    writer.WritePropertyName("health_checks_enabled");
                    writer.WriteValue(mutableSettings.TracerMetricsEnabled);

#pragma warning disable 618 // App analytics is deprecated, but still used
                    writer.WritePropertyName("analytics_enabled");
                    writer.WriteValue(mutableSettings.AnalyticsEnabled);
#pragma warning restore 618

                    writer.WritePropertyName("sample_rate");
                    writer.WriteValue(mutableSettings.GlobalSamplingRate);

                    writer.WritePropertyName("sampling_rules");
                    writer.WriteValue(mutableSettings.CustomSamplingRules);

                    writer.WritePropertyName("tags");
                    WriteDictionary(mutableSettings.GlobalTags);

                    writer.WritePropertyName("log_injection_enabled");
                    writer.WriteValue(mutableSettings.LogsInjectionEnabled);

                    writer.WritePropertyName("runtime_metrics_enabled");
                    writer.WriteValue(instanceSettings.RuntimeMetricsEnabled);

                    writer.WritePropertyName("disabled_integrations");
                    writer.WriteStartArray();

                    // In contrast to 1.x, this only shows _known_ integrations, but
                    // lists them whether they were explicitly disabled with
                    // DD_DISABLED_INTEGRATIONS, DD_TRACE_{0}_ENABLED, DD_{0}_ENABLED,
                    // or manually in code.
                    foreach (var integration in mutableSettings.Integrations.Settings)
                    {
                        if (integration.Enabled == false)
                        {
                            writer.WriteValue(integration.IntegrationName);
                        }
                    }

                    writer.WriteEndArray();

                    writer.WritePropertyName("routetemplate_resourcenames_enabled");
                    writer.WriteValue(instanceSettings.RouteTemplateResourceNamesEnabled);

                    writer.WritePropertyName("routetemplate_expansion_enabled");
                    writer.WriteValue(instanceSettings.ExpandRouteTemplatesEnabled);

                    writer.WritePropertyName("querystring_reporting_enabled");
                    writer.WriteValue(instanceSettings.QueryStringReportingEnabled);

                    writer.WritePropertyName("obfuscation_querystring_regex_timeout");
                    writer.WriteValue(instanceSettings.ObfuscationQueryStringRegexTimeout);

                    writer.WritePropertyName("obfuscation_querystring_size");
                    writer.WriteValue(instanceSettings.QueryStringReportingSize);

                    if (string.Compare(instanceSettings.ObfuscationQueryStringRegex, TracerSettingsConstants.DefaultObfuscationQueryStringRegex, StringComparison.Ordinal) != 0)
                    {
                        writer.WritePropertyName("obfuscation_querystring_regex");
                        writer.WriteValue(instanceSettings.ObfuscationQueryStringRegex);
                    }

                    writer.WritePropertyName("partialflush_enabled");
                    writer.WriteValue(instanceSettings.PartialFlushEnabled);

                    writer.WritePropertyName("partialflush_minspans");
                    writer.WriteValue(instanceSettings.PartialFlushMinSpans);

                    writer.WritePropertyName("runtime_id");
                    writer.WriteValue(Tracer.RuntimeId);

                    writer.WritePropertyName("agent_reachable");
                    writer.WriteValue(agentError == null);

                    writer.WritePropertyName("agent_error");
                    writer.WriteValue(agentError ?? string.Empty);

                    WriteAsmInfo(writer);

                    writer.WritePropertyName("iast_enabled");
                    writer.WriteValue(Datadog.Trace.Iast.Iast.Instance.Settings.Enabled);

                    writer.WritePropertyName("iast_deduplication_enabled");
                    writer.WriteValue(Datadog.Trace.Iast.Iast.Instance.Settings.DeduplicationEnabled);

                    writer.WritePropertyName("iast_weak_hash_algorithms");
                    writer.WriteValue(Datadog.Trace.Iast.Iast.Instance.Settings.WeakHashAlgorithms);

                    writer.WritePropertyName("iast_weak_cipher_algorithms");
                    writer.WriteValue(Datadog.Trace.Iast.Iast.Instance.Settings.WeakCipherAlgorithms);

                    writer.WritePropertyName("direct_logs_submission_enabled_integrations");
                    writer.WriteStartArray();

                    foreach (var integration in instanceSettings.LogSubmissionSettings.EnabledIntegrationNames)
                    {
                        writer.WriteValue(integration);
                    }

                    writer.WriteEndArray();

                    writer.WritePropertyName("direct_logs_submission_enabled");
                    writer.WriteValue(instanceSettings.LogSubmissionSettings.IsEnabled);

                    writer.WritePropertyName("direct_logs_submission_error");
                    writer.WriteValue(string.Join(", ", instanceSettings.LogSubmissionSettings.ValidationErrors));

                    writer.WritePropertyName("exporter_settings_warning");
                    writer.WriteStartArray();

                    foreach (var warning in exporterSettings.ValidationWarnings)
                    {
                        writer.WriteValue(warning);
                    }

                    writer.WriteEndArray();

                    writer.WritePropertyName("dd_trace_methods");
                    writer.WriteValue(instanceSettings.TraceMethods);

                    writer.WritePropertyName("activity_listener_enabled");
                    writer.WriteValue(instanceSettings.IsActivityListenerEnabled);

                    writer.WritePropertyName("DD_TRACE_OTEL_ENABLED");
                    writer.WriteValue(instanceSettings.IsActivityListenerEnabled);

                    writer.WritePropertyName("OTEL_TRACES_EXPORTER");
                    writer.WriteValue(mutableSettings.TraceEnabled && exporterSettings.IsOtlpTraceExport ? "otlp" : "none");

                    writer.WritePropertyName("DD_METRICS_OTEL_ENABLED");
                    writer.WriteValue(instanceSettings.OpenTelemetryMetricsEnabled);

                    writer.WritePropertyName("DD_LOGS_OTEL_ENABLED");
                    writer.WriteValue(instanceSettings.OpenTelemetryLogsEnabled);

                    writer.WritePropertyName("DD_TRACE_OTEL_SEMANTICS_ENABLED");
                    writer.WriteValue(instanceSettings.OtelSemanticsEnabled);

                    writer.WritePropertyName("OTEL_LOG_LEVEL");
                    writer.WriteValue(DatadogLogging.LoggingLevelSwitch.MinimumLevel switch
                    {
                        LogEventLevel.Verbose => "trace",
                        LogEventLevel.Debug => "debug",
                        LogEventLevel.Information => "info",
                        LogEventLevel.Warning => "warn",
                        LogEventLevel.Error => "error",
                        LogEventLevel.Fatal => "fatal",
                        _ => null,
                    });

                    writer.WritePropertyName("OTEL_SERVICE_NAME");
                    writer.WriteValue(mutableSettings.DefaultServiceName);

                    writer.WritePropertyName("OTEL_RESOURCE_ATTRIBUTES");
                    // Restore promoted attributes as the OTLP serializers do to expose the effective resource configuration.
                    var resourceAttributes = mutableSettings.GlobalTags
                                                            .Where(static kvp => !OtlpMapper.IsHandledResourceAttribute(kvp.Key))
                                                            .ToDictionary(kvp => kvp.Key, kvp => kvp.Value);
                    if (!StringUtil.IsNullOrEmpty(mutableSettings.ServiceVersion))
                    {
                        resourceAttributes["service.version"] = mutableSettings.ServiceVersion;
                    }

                    if (!StringUtil.IsNullOrEmpty(mutableSettings.Environment))
                    {
                        resourceAttributes["deployment.environment.name"] = mutableSettings.Environment;
                    }

                    WriteDictionary(resourceAttributes);

                    if (instance.SpanContextPropagator.InjectorNames.SequenceEqual(instance.SpanContextPropagator.ExtractorNames))
                    {
                        writer.WritePropertyName("OTEL_PROPAGATORS");
                        writer.WriteValue(instance.SpanContextPropagator.InjectorNames.Any() ? string.Join(',', instance.SpanContextPropagator.InjectorNames) : "none");
                    }

                    // Custom samplers may ignore the configured global rate; an unset or invalid rate
                    // has no fixed-rate OTel sampler equivalent.
                    // Local or remote custom rules take precedence over the global rate, so report them instead.
                    if (instance.PerTraceSettings.TraceSampler is ManagedTraceSampler managedSampler
                     && managedSampler.GetRules().Any(static rule => rule is CustomSamplingRule))
                    {
                        writer.WritePropertyName("OTEL_TRACES_SAMPLER");
                        writer.WriteValue("datadog_custom_rules");
                    }
                    else if (instance.PerTraceSettings.TraceSampler is ManagedTraceSampler
                          && mutableSettings.EffectiveGlobalSamplingRate is { } sampleRate)
                    {
                        var sampler = sampleRate switch
                        {
                            0 => "parentbased_always_off",
                            1 => "parentbased_always_on",
                            > 0 and < 1 => "parentbased_traceidratio",
                            _ => null,
                        };

                        if (sampler is not null)
                        {
                            writer.WritePropertyName("OTEL_TRACES_SAMPLER");
                            writer.WriteValue(sampler);

                            if (sampler == "parentbased_traceidratio")
                            {
                                writer.WritePropertyName("OTEL_TRACES_SAMPLER_ARG");
                                writer.WriteValue(sampleRate);
                            }
                        }
                    }

                    writer.WritePropertyName("OTEL_LOGS_EXPORTER");
                    writer.WriteValue(instanceSettings.OtelLogsExporterEnabled ? "otlp" : "none");

                    if (exporterSettings.IsOtlpTraceExport)
                    {
                        WriteOtlpExporterSettings("TRACES", exporterSettings.OtlpTracesEndpoint, exporterSettings.OtlpTracesProtocol, exporterSettings.OtlpTracesHeaders);
                    }

                    if (instanceSettings.OtlpMetricsExportEnabled)
                    {
                        WriteOtlpExporterSettings("METRICS", exporterSettings.OtlpMetricsEndpoint, exporterSettings.OtlpMetricsProtocol, exporterSettings.OtlpMetricsHeaders);

                        writer.WritePropertyName("OTEL_METRIC_EXPORT_INTERVAL");
                        writer.WriteValue(instanceSettings.OtelMetricExportIntervalMs);

                        writer.WritePropertyName("OTEL_EXPORTER_OTLP_METRICS_TEMPORALITY_PREFERENCE");
                        writer.WriteValue(StringUtil.ToLowerInvariant(instanceSettings.OtlpMetricsTemporalityPreference.ToString()));
                    }

                    if (instanceSettings.OtlpLogsExportEnabled)
                    {
                        WriteOtlpExporterSettings("LOGS", exporterSettings.OtlpLogsEndpoint, exporterSettings.OtlpLogsProtocol, instanceSettings.OtlpLogsHeaders);

                        writer.WritePropertyName("OTEL_BLRP_SCHEDULE_DELAY");
                        writer.WriteValue(instanceSettings.LogSubmissionSettings.BatchPeriod.TotalMilliseconds);

                        writer.WritePropertyName("OTEL_BLRP_MAX_QUEUE_SIZE");
                        writer.WriteValue(instanceSettings.LogSubmissionSettings.QueueSizeLimit);

                        writer.WritePropertyName("OTEL_BLRP_MAX_EXPORT_BATCH_SIZE");
                        writer.WriteValue(instanceSettings.LogSubmissionSettings.BatchSizeLimit);
                    }

                    writer.WritePropertyName("profiler_enabled");
                    writer.WriteValue(Profiler.Instance.Status.IsProfilerReady);

                    writer.WritePropertyName("code_hotspots_enabled");
                    writer.WriteValue(Profiler.Instance.ContextTracker.IsEnabled);

                    writer.WritePropertyName("wcf_obfuscation_enabled");
                    writer.WriteValue(instanceSettings.WcfObfuscationEnabled);

                    writer.WritePropertyName("bypass_http_request_url_caching_enabled");
                    writer.WriteValue(instanceSettings.BypassHttpRequestUrlCachingEnabled);

                    writer.WritePropertyName("inject_context_into_stored_procedures_enabled");
                    writer.WriteValue(instanceSettings.InjectContextIntoStoredProceduresEnabled);

                    writer.WritePropertyName("data_streams_enabled");
                    writer.WriteValue(instanceSettings.IsDataStreamsMonitoringEnabled);

                    writer.WritePropertyName("data_streams_legacy_headers_enabled");
                    writer.WriteValue(instanceSettings.IsDataStreamsLegacyHeadersEnabled);

                    writer.WritePropertyName("span_sampling_rules");
                    writer.WriteValue(instanceSettings.SpanSamplingRules);

                    writer.WritePropertyName("stats_computation_enabled");
                    writer.WriteValue(instanceSettings.StatsComputationEnabled);

                    writer.WritePropertyName("dbm_propagation_mode");
                    writer.WriteValue(instanceSettings.DbmPropagationMode.ToString());

                    writer.WritePropertyName("remote_configuration_available");
                    writer.WriteValue(instanceSettings.IsRemoteConfigurationAvailable);

                    writer.WritePropertyName("header_tags");
                    WriteDictionary(mutableSettings.HeaderTags);

                    writer.WritePropertyName("service_mapping");
                    WriteDictionary(mutableSettings.ServiceNameMappings);

                    writer.WritePropertyName("trace_propagation_style_extract_first_only");
                    writer.WriteValue(instanceSettings.PropagationExtractFirstOnly);

                    writer.WritePropertyName("tracer_datadog_json_configuration_filepaths");
                    writer.WriteValue(string.Join(';', instanceSettings.JsonConfigurationFilePaths));

                    writer.WritePropertyName("trace_propagation_behavior_extract");
                    writer.WriteValue(instanceSettings.PropagationBehaviorExtract);

                    writer.WritePropertyName("trace_propagation_style_inject");
                    writer.WriteStartArray();

                    foreach (var warning in instanceSettings.PropagationStyleInject)
                    {
                        writer.WriteValue(warning);
                    }

                    writer.WriteEndArray();

                    writer.WritePropertyName("trace_propagation_style_extract");
                    writer.WriteStartArray();

                    foreach (var warning in instanceSettings.PropagationStyleExtract)
                    {
                        writer.WriteValue(warning);
                    }

                    writer.WriteEndArray();

                    writer.WriteEndObject();
                    // ReSharper restore MethodHasAsyncOverload
                }

                Log.Information("DATADOG TRACER CONFIGURATION - {Configuration}", stringWriter.ToString());
                OverrideErrorLog.Instance.ProcessAndClearActions(Log, TelemetryFactory.Metrics); // global errors, only logged once
                instanceSettings.ErrorLog.ProcessAndClearActions(Log, TelemetryFactory.Metrics);
                mutableSettings.ErrorLog.ProcessAndClearActions(Log, TelemetryFactory.Metrics);
            }
            catch (Exception ex)
            {
                Log.Warning(ex, "DATADOG TRACER DIAGNOSTICS - Error fetching configuration");
            }
        }

        private static void WriteAsmInfo(JsonTextWriter writer)
        {
            var security = Security.Instance;
            writer.WritePropertyName("appsec_enabled");
            writer.WriteValue(security.Settings.AppsecEnabled);

            if (security.Settings.ApiSecurityEnabled)
            {
                writer.WritePropertyName("appsec_apisecurity_enabled");
                writer.WriteValue(security.Settings.ApiSecurityEnabled);

                writer.WritePropertyName("appsec_apisecurity_sampling");
                writer.WriteValue(security.Settings.ApiSecuritySampling);
            }

            if (security.Settings.UseUnsafeEncoder)
            {
                writer.WritePropertyName("appsec_use_unsafe_encoder");
                writer.WriteValue(security.Settings.UseUnsafeEncoder);
            }

            writer.WritePropertyName("appsec_trace_rate_limit");
            writer.WriteValue(security.Settings.TraceRateLimit);

            writer.WritePropertyName("appsec_rules_file_path");
            writer.WriteValue(security.Settings.Rules ?? "(default)");

            writer.WritePropertyName("appsec_libddwaf_version");
            writer.WriteValue(security.DdlibWafVersion ?? "(none)");

            writer.WritePropertyName("dd_appsec_rasp_enabled");
            writer.WriteValue(security.Settings.RaspEnabled);

            writer.WritePropertyName("dd_appsec_stack_trace_enabled");
            writer.WriteValue(security.Settings.StackTraceEnabled);

            writer.WritePropertyName("dd_appsec_max_stack_traces");
            writer.WriteValue(security.Settings.MaxStackTraces);

            writer.WritePropertyName("dd_appsec_max_stack_trace_depth");
            writer.WriteValue(security.Settings.MaxStackTraceDepth);

            if (security.WafExportsErrorHappened)
            {
                writer.WritePropertyName("appsec_libddwaf_export_errors");
                writer.WriteValue(security.WafExportsErrorHappened);
            }
        }

        // should only be called inside a global lock, i.e. by TracerManager.Instance or ReplaceGlobalManager
        private static TracerManager CreateInitializedTracer(TracerSettings settings, TracerManagerFactory factory)
        {
            if (_instance is ILockedTracer)
            {
                ThrowHelper.ThrowInvalidOperationException("The current tracer instance cannot be replaced.");
            }

            var newManager = factory.CreateTracerManager(settings, _instance);

            if (_firstInitialization)
            {
                _firstInitialization = false;
                OneTimeSetup(newManager.Settings);
            }

            if (newManager.Settings.Manager is { InitialMutableSettings: { StartupDiagnosticLogEnabled: true } mutable, InitialExporterSettings: { } exporter })
            {
                _ = Task.Run(() => WriteDiagnosticLog(newManager, mutable, exporter));
            }

            newManager.Settings.Manager.SubscribeToChanges(changes =>
            {
                var mutable = changes.UpdatedMutable ?? changes.PreviousMutable;
                if (mutable.StartupDiagnosticLogEnabled)
                {
                    _ = Task.Run(() => WriteDiagnosticLog(newManager, mutable, changes.UpdatedExporter ?? changes.PreviousExporter));
                }
            });

            return newManager;
        }

        private static void OneTimeSetup(TracerSettings tracerSettings)
        {
            // Register callbacks to make sure we flush the traces before exiting
            LifetimeManager.Instance.AddAsyncShutdownTask(RunShutdownTasksAsync);

            // start the heartbeat loop
            _heartbeatTimer = new Timer(HeartbeatCallback, state: null, dueTime: TimeSpan.Zero, period: TimeSpan.FromMinutes(1));

            // Record the service discovery metadata
            ServiceDiscoveryHelper.StoreTracerMetadata(tracerSettings, tracerSettings.Manager.InitialMutableSettings);
        }

        private static Task RunShutdownTasksAsync(Exception ex) => RunShutdownTasksAsync(_instance, _heartbeatTimer);

        private static async Task RunShutdownTasksAsync(TracerManager instance, Timer heartbeatTimer)
        {
            try
            {
                if (heartbeatTimer is not null)
                {
                    Log.Debug("Disposing Heartbeat timer.");
#if NETCOREAPP3_1_OR_GREATER
                    await heartbeatTimer.DisposeAsync().ConfigureAwait(false);
#else
                    heartbeatTimer.Dispose();
#endif
                }

                if (instance is not null)
                {
                    Func<Task> finishDrain;
                    lock (_globalInstanceLock)
                    {
                        instance._isClosing = true;
                        finishDrain = instance.RemoteConfigurationManager?.PrepareShutdownDrain();
                    }

                    var waitForRemoteConfiguration = finishDrain is not null ||
                                                     instance._remoteConfigurationExitPredecessor is { Status: not TaskStatus.RanToCompletion };
                    instance._settingSubscription.Dispose();
                    if (!waitForRemoteConfiguration)
                    {
                        DisposeRemoteConfigurationSubscriptions(instance, null);
                    }

                    Log.Debug("Disposing SpanEventsManager");
                    instance.SpanEventsManager.Dispose();

                    Log.Debug("Disposing AgentWriter.");
                    var flushTracesTask = instance.AgentWriter?.FlushAndCloseAsync() ?? Task.CompletedTask;
                    Log.Debug("Disposing DirectLogSubmission.");
                    var logSubmissionTask = instance.DirectLogSubmission?.DisposeAsync() ?? Task.CompletedTask;
                    Log.Debug("Disposing DiscoveryService.");
                    var discoveryService = instance.DiscoveryService?.DisposeAsync() ?? Task.CompletedTask;
                    Log.Debug("Disposing Data streams.");
                    var dataStreamsTask = instance.DataStreamsManager?.DisposeAsync() ?? Task.CompletedTask;
                    Log.Debug("Disposing RemoteConfigurationManager");
                    var remoteConfigurationTask = Task.CompletedTask;
                    if (waitForRemoteConfiguration)
                    {
                        remoteConfigurationTask = instance.ShutdownRemoteConfigurationAsync(finishDrain);
                    }

                    if (finishDrain is null)
                    {
                        instance.RemoteConfigurationManager?.Dispose();
                    }

                    Task featureFlagsTask;
                    if (waitForRemoteConfiguration && instance.Settings.FeatureFlags.Source == FeatureFlagsSource.RemoteConfig)
                    {
                        featureFlagsTask = instance.DisposeFeatureFlagsAfterRemoteConfigurationAsync(remoteConfigurationTask);
                    }
                    else
                    {
                        featureFlagsTask = instance.DisposeFeatureFlagsAsync();
                    }

                    Log.Debug("Waiting for disposals.");
                    await Task.WhenAll(flushTracesTask, logSubmissionTask, discoveryService, dataStreamsTask, remoteConfigurationTask, featureFlagsTask).ConfigureAwait(false);

                    Log.Debug("Disposing Telemetry");
                    if (instance.Telemetry is { })
                    {
                        await instance.Telemetry.DisposeAsync().ConfigureAwait(false);
                    }

                    Log.Debug("Disposing RuntimeMetrics");
                    instance.RuntimeMetrics?.Dispose();

                    if (instance.Statsd is { } statsd)
                    {
                        Log.Debug("Disposing StatsdManager");
                        await statsd.DisposeAsync().ConfigureAwait(false);
                    }

                    Log.Debug("Finished waiting for disposals.");
                }
            }
            catch (Exception ex)
            {
                Log.Error(ex, "Error flushing traces on shutdown.");
            }
        }

        private static void HeartbeatCallback(object state)
        {
            // use the count of Tracer instances as the heartbeat value
            // to estimate the number of "live" Tracers than can potentially
            // send traces to the Agent
            if (_instance?.PerTraceSettings.Settings.TracerMetricsEnabled == true)
            {
                using var lease = _instance.Statsd.TryGetClientLease();
                lease.Client?.Gauge(TracerMetricNames.Health.Heartbeat, Tracer.LiveTracerCount);
            }
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public void WriteTrace(in SpanCollection trace)
        {
            var chunk = trace;
            foreach (var processor in TraceProcessors)
            {
                if (processor is not null)
                {
                    try
                    {
                        chunk = processor.Process(in chunk);
                    }
                    catch (Exception e)
                    {
                        Log.Error(e, "Error executing trace processor {TraceProcessorType}", processor?.GetType());
                    }
                }
            }

            if (chunk.Count > 0)
            {
                AgentWriter.WriteTrace(in chunk);
            }
        }
    }
}
