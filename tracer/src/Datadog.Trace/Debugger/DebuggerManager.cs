// <copyright file="DebuggerManager.cs" company="Datadog">
// Unless explicitly stated otherwise all files in this repository are licensed under the Apache 2 License.
// This product includes software developed at Datadog (https://www.datadoghq.com/). Copyright 2017 Datadog, Inc.
// </copyright>

using System;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using Datadog.Trace.Agent.DiscoveryService;
using Datadog.Trace.Configuration;
using Datadog.Trace.Debugger.ExceptionAutoInstrumentation;
using Datadog.Trace.Debugger.Helpers;
using Datadog.Trace.Debugger.RateLimiting;
using Datadog.Trace.Debugger.Sink;
using Datadog.Trace.Debugger.Snapshots;
using Datadog.Trace.Debugger.Symbols;
using Datadog.Trace.Logging;
using Datadog.Trace.Processors;
using Datadog.Trace.RemoteConfigurationManagement;
using Datadog.Trace.SourceGenerators;
using Datadog.Trace.Telemetry;
using Datadog.Trace.Util;
using Datadog.Trace.Util.Json;
using Datadog.Trace.Vendors.Newtonsoft.Json;

#nullable enable

namespace Datadog.Trace.Debugger
{
    internal sealed class DebuggerManager
    {
        private static readonly IDatadogLogger Log = DatadogLogging.GetLoggerFor(typeof(DebuggerManager));
        private static readonly TimeSpan DebounceDelay = TimeSpan.FromMilliseconds(250);
        private static readonly TimeSpan EndpointTimeout = TimeSpan.FromMinutes(5);
        internal static readonly Func<string> ServiceNameProvider = static () => Instance.ServiceName;
        internal static readonly Func<string?> ProcessTagsProvider = static () => Instance.ProcessTags;

        private static readonly Lazy<DebuggerManager> _lazyInstance =
            new(
                () => new DebuggerManager(
                    DebuggerSettings.FromDefaultSource(),
                    ExceptionReplaySettings.FromDefaultSource()),
                LazyThreadSafetyMode.ExecutionAndPublication);

        private readonly object _syncLock;
        private readonly TimeSpan _diDebounceDelay;
        private readonly TaskCompletionSource<bool> _processExit;
        private readonly SemaphoreSlim _diInitialization = new(1, 1);
        private readonly object _diActivationLock = new();
        private string _serviceName;
        private int _initialized;
        private bool _startupActivationPending;
        private volatile int _snapshotPipelineConfigured;
        private volatile DynamicInstrumentationActivation? _diActivation;
        private volatile DynamicInstrumentation? _dynamicInstrumentation;
        private int _diState; // 0 = disabled, 1 = initializing, 2 = initialized
        private TracerSettings.SettingsManager? _subscribedSettingsManager;
        private IDisposable? _tracerSettingsSubscription;
        private SymDbRemoteConfig? _symDbRemoteConfig;

        private DebuggerManager(DebuggerSettings debuggerSettings, ExceptionReplaySettings exceptionReplaySettings)
        {
            _initialized = 0;
            DebuggerSettings = debuggerSettings;
            ExceptionReplaySettings = exceptionReplaySettings;
            _serviceName = string.Empty;
            _syncLock = new();
            _diDebounceDelay = DebounceDelay;
            _processExit = new(TaskCreationOptions.RunContinuationsAsynchronously);
        }

        internal static DebuggerManager Instance => _lazyInstance.Value;

        internal DebuggerSettings DebuggerSettings { get; private set; }

        internal ExceptionReplaySettings ExceptionReplaySettings { get; }

        internal DynamicInstrumentation? DynamicInstrumentation
        {
            get
            {
                var instance = _dynamicInstrumentation;
                return instance is { IsDisposed: false, IsInitialized: true } ? instance : null;
            }

            private set => _dynamicInstrumentation = value;
        }

        internal SpanCodeOrigin.SpanCodeOrigin? CodeOrigin { get; private set; }

        internal IDebuggerUploader? SymbolsUploader { get; private set; }

        internal ExceptionReplay? ExceptionReplay { get; private set; }

        // Best-effort hint used by the serialized RC update path to avoid skipping explicit
        // disable updates after an empty payload leaves a debugger product running.
        internal bool HasActiveDynamicDebuggerProduct =>
            DynamicInstrumentation is not null || CodeOrigin is not null || ExceptionReplay is not null || Volatile.Read(ref _diState) == 1;

        internal string ServiceName
        {
            get => Volatile.Read(ref _serviceName);
            private set => Volatile.Write(ref _serviceName, value);
        }

        internal string? ProcessTags
        {
            get => Volatile.Read(ref field);
            private set => Volatile.Write(ref field, value);
        }

        // Decides whether any debugger product should be brought up given the effective settings (env + already-applied dynamic settings).
        // Note: at startup `DynamicSettings` is the default and those branches are no-ops.
        internal static bool ShouldInitialize(TracerSettings tracerSettings, DebuggerSettings debuggerSettings, bool exceptionReplayEnabled)
        {
            return debuggerSettings.DynamicInstrumentationEnabled
                || debuggerSettings.DynamicSettings.DynamicInstrumentationEnabled == true
                || debuggerSettings.CodeOriginForSpansEnabled
                || debuggerSettings.DynamicSettings.CodeOriginEnabled == true
                || exceptionReplayEnabled
                || debuggerSettings.DynamicSettings.ExceptionReplayEnabled == true
                || (debuggerSettings.SymbolDatabaseUploadEnabled && tracerSettings.IsRemoteConfigurationAvailable);
        }

        internal static void Start(TracerManager owner)
        {
            var manager = Instance;
            var settings = manager.DebuggerSettings;
            if (!settings.DynamicInstrumentationEnabled)
            {
                Log.Information("Dynamic Instrumentation is disabled. To enable it, please set DD_DYNAMIC_INSTRUMENTATION_ENABLED environment variable to 'true'.");
            }

            if (!ShouldInitialize(owner.Settings, settings, manager.ExceptionReplaySettings.Enabled))
            {
                Log.Debug("Debugger products are not enabled");
                return;
            }

            if (settings.DynamicInstrumentationEnabled &&
                settings.DynamicSettings.DynamicInstrumentationEnabled != false &&
                manager.DynamicInstrumentation is null)
            {
                Volatile.Write(ref manager._startupActivationPending, true);
            }

            _ = manager.UpdateConfiguration(owner.Settings, owner: owner)
                       .ContinueWith(
                            static t => Log.Error(t.Exception, "Error initializing debugger"),
                            CancellationToken.None,
                            TaskContinuationOptions.OnlyOnFaulted,
                            TaskScheduler.Default);
        }

        internal static void StartRemoteConfigurationHandoff(TracerManager owner)
        {
            if (!_lazyInstance.IsValueCreated)
            {
                return;
            }

            var manager = _lazyInstance.Value;
            var instrumentation = manager.DynamicInstrumentation;
            var prepared = instrumentation?.PrepareRemoteConfigurationHandoff(owner) is true;
            var remoteAvailable = owner.RemoteConfigurationManager.IsEnabled && owner.Settings.IsRemoteConfigurationAvailable;
            var settings = manager.DebuggerSettings;
            // Retirement can finish the old activation before the successor starts.
            var needsStartup = instrumentation is null &&
                               Volatile.Read(ref manager._startupActivationPending) &&
                               (remoteAvailable || !string.IsNullOrEmpty(settings.ProbeFile)) &&
                               manager.NeedsDynamicInstrumentationActivation(owner, settings, settings.DynamicSettings.DynamicInstrumentationEnabled);
            if (!(prepared && remoteAvailable) && !needsStartup)
            {
                return;
            }

            _ = manager.DebouncedUpdateDynamicInstrumentationAsync(owner.Settings, settings, owner)
                       .ContinueWith(
                            static t => Log.Error(t.Exception, "Error transferring Dynamic Instrumentation to the successor"),
                            CancellationToken.None,
                            TaskContinuationOptions.OnlyOnFaulted,
                            TaskScheduler.Default);
        }

        internal static string GetServiceName(MutableSettings mutableSettings)
        {
            try
            {
                return TraceUtil.NormalizeTag(mutableSettings.DefaultServiceName);
            }
            catch (Exception e)
            {
                Log.Error(e, "Could not set `DynamicInstrumentationHelper.ServiceName`.");
                return mutableSettings.DefaultServiceName;
            }
        }

        private async Task<bool> WaitForDebuggerEndpointAsync(IDiscoveryService discoveryService, Task canceled, Task? ownerStop)
        {
            var debuggerEndpointTcs = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            discoveryService.SubscribeToChanges(Callback);

            try
            {
                // Discovery replays its cached result synchronously when the Agent is known.
                if (debuggerEndpointTcs.Task.IsCompleted)
                {
                    return true;
                }

                var timeoutTask = Task.Delay(EndpointTimeout);
                var wait = ownerStop is null
                               ? Task.WhenAny(debuggerEndpointTcs.Task, timeoutTask, _processExit.Task, canceled)
                               : Task.WhenAny(debuggerEndpointTcs.Task, timeoutTask, _processExit.Task, canceled, ownerStop);
                var completedTask = await wait.ConfigureAwait(false);
                if (completedTask == timeoutTask)
                {
                    return false;
                }

                return completedTask == debuggerEndpointTcs.Task;
            }
            catch (Exception ex)
            {
                Log.Error(ex, "Error while waiting for discovery service");
                return false;
            }
            finally
            {
                discoveryService.RemoveSubscription(Callback);
            }

            void Callback(AgentConfiguration x)
            {
                if (!string.IsNullOrEmpty(x.DebuggerEndpoint))
                {
                    debuggerEndpointTcs.TrySetResult(true);
                }
            }
        }

        private void SetGeneralConfig(MutableSettings settings)
        {
            ServiceName = GetServiceName(settings);
            ProcessTags = settings.ProcessTags?.SerializedTags;
        }

        // The snapshot serializer and redaction caches are only used by Dynamic Instrumentation and
        // Exception Replay. SymDB and Code Origin do not capture variable values, so they don't need
        // them. Redaction inputs (RedactedIdentifiers/Types) come from environment configuration and
        // are immutable for the lifetime of DebuggerSettings, so configuring exactly once on first
        // activation is sufficient. A plain CompareExchange guard would publish "configured" before
        // the mutable Redaction state is ready, and a 3-state CAS/spin protocol is unnecessary for
        // this warm startup path. The lock keeps the mutation exactly-once and makes concurrent
        // callers wait until fully configured state is visible.
        private void EnsureSnapshotPipelineConfigured(DebuggerSettings settings)
        {
            if (_snapshotPipelineConfigured != 0)
            {
                return;
            }

            lock (_syncLock)
            {
                if (_snapshotPipelineConfigured != 0)
                {
                    return;
                }

                DebuggerSnapshotSerializer.SetConfig(settings);
                Redaction.Instance.SetConfig(settings.RedactedIdentifiers, settings.RedactedExcludedIdentifiers, settings.RedactedTypes);
                _snapshotPipelineConfigured = 1;
            }
        }

        // Callers are expected to gate on ShouldInitialize / ShouldApplyDynamicDebuggerConfig
        // before invoking this method, so we don't allocate Task/ContinueWith continuations
        // for no-op updates. The two callers today are:
        //   - Start (gates with ShouldInitialize)
        //   - DynamicConfigurationManager.OnConfigurationChanged (gates with ShouldApplyDynamicDebuggerConfig)
        internal Task UpdateConfiguration(TracerSettings tracerSettings, DebuggerSettings? newDebuggerSettings = null, TracerManager? owner = null)
        {
            return UpdateProductsState(tracerSettings, newDebuggerSettings ?? DebuggerSettings, owner);
        }

        internal bool NeedsDynamicInstrumentationActivation(TracerManager owner, DebuggerSettings settings, bool? desired)
            => settings.DynamicInstrumentationCanBeEnabled &&
               (desired ?? settings.DynamicInstrumentationEnabled) &&
               !HasActiveDynamicInstrumentation(owner) &&
               !ReferenceEquals(_diActivation?.Owner, owner);

        private bool HasActiveDynamicInstrumentation(TracerManager? owner)
            => DynamicInstrumentation is { } instrumentation && (owner is null || instrumentation.IsRegisteredFor(owner));

        private Task UpdateProductsState(TracerSettings tracerSettings, DebuggerSettings newDebuggerSettings, TracerManager? owner)
        {
            if (_processExit.Task.IsCompleted)
            {
                return _processExit.Task;
            }

            OneTimeSetup(tracerSettings);
            EnsureTracerSettingsSubscription(tracerSettings);

            SubscribeToSymbolDatabaseRemoteConfigurationIfNeeded(tracerSettings, newDebuggerSettings);

            lock (_syncLock)
            {
                if (_processExit.Task.IsCompleted)
                {
                    return _processExit.Task;
                }

                DebuggerSettings = newDebuggerSettings;
                SetCodeOriginState(newDebuggerSettings);
                SetExceptionReplayState(newDebuggerSettings);
            }

            return DebouncedUpdateDynamicInstrumentationAsync(tracerSettings, newDebuggerSettings, owner);
        }

        private void OneTimeSetup(TracerSettings tracerSettings)
        {
            if (Interlocked.CompareExchange(ref _initialized, 1, 0) != 0)
            {
                return;
            }

            LifetimeManager.Instance.AddShutdownTask(ShutdownTasks);
            if (tracerSettings.Manager.InitialMutableSettings.StartupDiagnosticLogEnabled)
            {
                _ = Task.Run(WriteStartupDebuggerDiagnosticLog);
            }
        }

        private void EnsureTracerSettingsSubscription(TracerSettings tracerSettings)
        {
            if (_processExit.Task.IsCompleted)
            {
                return;
            }

            // If the global manager replaced, UpdateConfiguration can be called with a different instance.
            var settingsManager = tracerSettings.Manager;
            if (settingsManager == _subscribedSettingsManager)
            {
                return;
            }

            lock (_syncLock)
            {
                if (_processExit.Task.IsCompleted)
                {
                    return;
                }

                if (settingsManager == _subscribedSettingsManager)
                {
                    return;
                }

                SafeDisposal.TryDispose(_tracerSettingsSubscription);
                SetGeneralConfig(settingsManager.CurrentMutableSettings);
                _tracerSettingsSubscription = settingsManager.SubscribeToChanges(OnTracerSettingsChanged);
                _subscribedSettingsManager = settingsManager;
            }
        }

        private void OnTracerSettingsChanged(TracerSettings.SettingsManager.SettingChanges changes)
        {
            if (_processExit.Task.IsCompleted)
            {
                return;
            }

            SetGeneralConfig(changes.UpdatedMutable ?? changes.PreviousMutable);

            // Note: `SymbolsUploader` captures the service name on first use (symbol extraction/upload) and then keeps it fixed for its lifetime,
            // to avoid mixing symbols across services. If the service name changes after that point, the correct behavior would be to stop and
            // recreate the uploader, but that is expensive (symbol extraction/upload) and is intentionally deferred until we have an explicit
            // requirement.
        }

        private void SubscribeToSymbolDatabaseRemoteConfigurationIfNeeded(TracerSettings tracerSettings, DebuggerSettings newDebuggerSettings)
        {
            if (_processExit.Task.IsCompleted)
            {
                return;
            }

            if (ExceptionReplaySettings.AgentlessEnabled)
            {
                Log.Information("Exception Replay agentless mode enabled; skipping symbol uploader initialization because it requires the Datadog Agent and Remote Configuration.");
                return;
            }

            if (!newDebuggerSettings.SymbolDatabaseUploadEnabled)
            {
                // explicitly disabled via local env var
                return;
            }

            if (!tracerSettings.IsRemoteConfigurationAvailable)
            {
                Log.Debug("Remote configuration is not available in this environment, so we don't upload symbols.");
                return;
            }

            SymDbRemoteConfig? symDbRemoteConfig = null;
            try
            {
                symDbRemoteConfig = new SymDbRemoteConfig(
                    RcmSubscriptionManager.Instance,
                    uploadSymbols => OnSymbolDatabaseRemoteConfiguration(tracerSettings, newDebuggerSettings, uploadSymbols));

                if (Interlocked.CompareExchange(ref _symDbRemoteConfig, symDbRemoteConfig, null) is not null)
                {
                    return;
                }

                if (_processExit.Task.IsCompleted)
                {
                    return;
                }

                symDbRemoteConfig.Subscribe();

                if (_processExit.Task.IsCompleted)
                {
                    return;
                }

                symDbRemoteConfig = null; // ownership transferred to the field
            }
            catch (Exception ex)
            {
                Log.Error(ex, "Error initializing Symbol Database remote configuration subscription.");
            }
            finally
            {
                if (symDbRemoteConfig is not null)
                {
                    // The try block threw or returned early (shutdown). Dispose the partially-
                    // initialized instance and clear the field if it still references our instance,
                    // so a future call can retry from a clean slate.
                    SafeDisposal.TryDispose(symDbRemoteConfig);
                    Interlocked.CompareExchange(ref _symDbRemoteConfig, null, symDbRemoteConfig);
                }
            }
        }

        private void OnSymbolDatabaseRemoteConfiguration(TracerSettings tracerSettings, DebuggerSettings debuggerSettings, bool uploadSymbols)
        {
            if (uploadSymbols)
            {
                InitializeSymbolUploaderIfNeeded(tracerSettings, debuggerSettings);
            }
            else
            {
                DisableSymbolUploader();
            }
        }

        private void InitializeSymbolUploaderIfNeeded(TracerSettings tracerSettings, DebuggerSettings debuggerSettings)
        {
            IDebuggerUploader? symbolsUploader = null;
            try
            {
                if (_processExit.Task.IsCompleted || SymbolsUploader is not null)
                {
                    return;
                }

                Log.Information("Initializing Symbol Database uploader.");
                var tracerManager = TracerManager.Instance;
                symbolsUploader = DebuggerFactory.CreateSymbolsUploader(tracerManager.DiscoveryService, () => ServiceName, tracerSettings, debuggerSettings, tracerManager.GitMetadataTagsProvider);

                // RCM updates are serialized, but shutdown can run concurrently with this path.
                lock (_syncLock)
                {
                    if (_processExit.Task.IsCompleted || SymbolsUploader is not null)
                    {
                        return;
                    }

                    SymbolsUploader = symbolsUploader;
                }

                var publishedUploader = symbolsUploader!;
                _ = publishedUploader.StartFlushingAsync()
                                     .ContinueWith(
                                          t => HandleSymbolUploaderStartFailure(publishedUploader, t.Exception),
                                          CancellationToken.None,
                                          TaskContinuationOptions.OnlyOnFaulted,
                                          TaskScheduler.Default);

                // Ownership transferred to SymbolsUploader; avoid disposing it in finally.
                symbolsUploader = null;
            }
            catch (Exception ex)
            {
                DisableSymbolUploader();
                Log.Error(ex, "Error initializing Symbol Database.");
            }
            finally
            {
                SafeDisposal.TryDispose(symbolsUploader);
            }
        }

        private void HandleSymbolUploaderStartFailure(IDebuggerUploader failedUploader, Exception? exception)
        {
            IDebuggerUploader? symbolsUploader = null;
            lock (_syncLock)
            {
                if (ReferenceEquals(SymbolsUploader, failedUploader))
                {
                    symbolsUploader = SymbolsUploader;
                    SymbolsUploader = null;
                }
            }

            SafeDisposal.TryDispose(symbolsUploader);
            Log.Error(exception, "Failed to initialize symbol uploader");
        }

        private void DisableSymbolUploader()
        {
            IDebuggerUploader? symbolsUploader;
            lock (_syncLock)
            {
                symbolsUploader = SymbolsUploader;
                SymbolsUploader = null;
            }

            SafeDisposal.TryDispose(symbolsUploader);
        }

        private void SetCodeOriginState(DebuggerSettings debuggerSettings)
        {
            try
            {
                if (_processExit.Task.IsCompleted)
                {
                    return;
                }

                var disabled = !debuggerSettings.CodeOriginForSpansCanBeEnabled || debuggerSettings.DynamicSettings.CodeOriginEnabled == false;
                if (disabled)
                {
                    CodeOrigin = null;
                    if (debuggerSettings.DynamicSettings.CodeOriginEnabled == false)
                    {
                        Log.Information("Code Origin for Spans is disabled by remote enablement. To enable it, re-enable it via Datadog UI");
                    }
                    else
                    {
                        Log.Debug("Code Origin for Spans is disabled");
                    }

                    return;
                }

                if (CodeOrigin != null)
                {
                    Log.Debug("Code Origin for Spans is already initialized");
                    return;
                }

                if (debuggerSettings.CodeOriginForSpansEnabled || debuggerSettings.DynamicSettings.CodeOriginEnabled == true)
                {
                    CodeOrigin = new SpanCodeOrigin.SpanCodeOrigin(debuggerSettings);
                }
            }
            catch (Exception ex)
            {
                Log.Error(ex, "Error initializing Code Origin for Spans.");
            }
        }

        [TestingAndPrivateOnly]
        internal void SetExceptionReplayState(DebuggerSettings debuggerSettings)
        {
            try
            {
                if (_processExit.Task.IsCompleted)
                {
                    return;
                }

                var disabled = !ExceptionReplaySettings.CanBeEnabled || debuggerSettings.DynamicSettings.ExceptionReplayEnabled == false;
                if (disabled)
                {
                    SafeDisposal.TryDispose(ExceptionReplay);
                    ExceptionReplay = null;
                    if (debuggerSettings.DynamicSettings.ExceptionReplayEnabled == false)
                    {
                        Log.Information("Exception Replay is disabled by remote enablement. To enable it, re-enable it via Datadog UI");
                    }
                    else
                    {
                        Log.Debug("Exception Replay is disabled");
                    }

                    return;
                }

                if (ExceptionReplay != null)
                {
                    Log.Debug("Exception Replay is already initialized");
                    return;
                }

                if (ExceptionReplaySettings.Enabled || debuggerSettings.DynamicSettings.ExceptionReplayEnabled == true)
                {
                    EnsureSnapshotPipelineConfigured(debuggerSettings);
                    var exceptionReplay = ExceptionReplay.Create(ExceptionReplaySettings);
                    if (exceptionReplay.Initialize())
                    {
                        ExceptionReplay = exceptionReplay;
                    }
                    else
                    {
                        SafeDisposal.TryDispose(exceptionReplay);
                    }
                }
            }
            catch (Exception ex)
            {
                Log.Error(ex, "Error initializing Exception Replay.");
            }
        }

        private async Task DebouncedUpdateDynamicInstrumentationAsync(TracerSettings tracerSettings, DebuggerSettings debuggerSettings, TracerManager? owner)
        {
            if (_processExit.Task.IsCompleted)
            {
                return;
            }

            if (!tracerSettings.IsRemoteConfigurationAvailable)
            {
                if (debuggerSettings.DynamicInstrumentationEnabled)
                {
                    Log.Warning("Remote configuration is not available in this environment, so Dynamic Instrumentation cannot be enabled.");
                }

                if (string.IsNullOrEmpty(debuggerSettings.ProbeFile))
                {
                    return;
                }
            }

            var requested = debuggerSettings.DynamicSettings.DynamicInstrumentationEnabled ?? debuggerSettings.DynamicInstrumentationEnabled;
            if (requested && !debuggerSettings.DynamicInstrumentationCanBeEnabled)
            {
                Log.Debug("Dynamic Instrumentation can't be enabled because the local environment variable is set to false");
                requested = false;
            }

            DynamicInstrumentationActivation activation;
            lock (_diActivationLock)
            {
                if (_processExit.Task.IsCompleted)
                {
                    return;
                }

                var pending = _diActivation;
                if (!requested)
                {
                    if (Volatile.Read(ref _diState) != 0 || pending is not null)
                    {
                        _diActivation = null;
                        pending?.Cancel();
                        DisableDynamicInstrumentation(debuggerSettings.DynamicSettings.DynamicInstrumentationEnabled == false);
                    }

                    return;
                }

                if (HasActiveDynamicInstrumentation(owner) || (pending is not null && ReferenceEquals(pending.Owner, owner)))
                {
                    return;
                }

                activation = new DynamicInstrumentationActivation(owner);
                _diActivation = activation;
                pending?.Cancel();
                Log.Debug("Previous DI update request exists: {Value}", pending is not null);
            }

            var ownerStop = owner?.RemoteConfigurationManager?.StopRequested;
            try
            {
                Log.Debug("Waiting {Timeout}ms before updating Dynamic Instrumentation", _diDebounceDelay.TotalMilliseconds);
                var delayTask = Task.Delay(_diDebounceDelay);
                var wait = ownerStop is null
                               ? Task.WhenAny(delayTask, activation.Canceled, _processExit.Task)
                               : Task.WhenAny(delayTask, activation.Canceled, _processExit.Task, ownerStop);
                var completed = await wait.ConfigureAwait(false);
                if (completed != delayTask || HasStopped(ownerStop))
                {
                    return; // superseded or shutting down
                }

                if (_diActivation != activation)
                {
                    return;
                }

                await ActivateDynamicInstrumentation(activation, ownerStop).ConfigureAwait(false);
            }
            catch (Exception ex)
            {
                Log.Error(ex, "Error in DI debounce task");
            }
            finally
            {
                lock (_diActivationLock)
                {
                    if (_diActivation == activation)
                    {
                        _diActivation = null;
                    }
                }
            }
        }

        private bool HasStopped(Task? ownerStop) => _processExit.Task.IsCompleted || ownerStop?.IsCompleted == true;

        private void RunForActivation(DynamicInstrumentationActivation activation, Task? ownerStop, Action effect)
        {
            // Match the lock order of Remote Config updates, which already hold the tracer owner's lock.
            if (activation.Owner is { } owner)
            {
                owner.TryRunWhileCurrent(Apply);
            }
            else
            {
                Apply();
            }

            void Apply()
            {
                lock (_diActivationLock)
                {
                    if (!HasStopped(ownerStop) && _diActivation == activation)
                    {
                        effect();
                    }
                }
            }
        }

        private async Task ActivateDynamicInstrumentation(DynamicInstrumentationActivation activation, Task? ownerStop)
        {
            await _diInitialization.WaitAsync().ConfigureAwait(false);
            DynamicInstrumentation? instrumentation = null;
            var initializing = false;
            try
            {
                var tracerManager = activation.Owner ?? TracerManager.Instance;
                var discoveryService = tracerManager.DiscoveryService;
                var replaceRuntime = activation.Owner is { } owner && DynamicInstrumentation is { } active && !active.IsRegisteredFor(owner);
                if (replaceRuntime &&
                    !await WaitForDebuggerEndpointAsync(discoveryService, activation.Canceled, ownerStop).ConfigureAwait(false))
                {
                    return;
                }

                RunForActivation(activation, ownerStop, Create);
                if (instrumentation is null)
                {
                    return;
                }

                if (!replaceRuntime &&
                    !await WaitForDebuggerEndpointAsync(discoveryService, activation.Canceled, ownerStop).ConfigureAwait(false))
                {
                    Log.Information("Debugger endpoint is not available");
                    return;
                }

                var candidate = instrumentation;
                var canInitialize = false;
                RunForActivation(activation, ownerStop, () =>
                {
                    EnsureSnapshotPipelineConfigured(DebuggerSettings);
                    canInitialize = true;
                });
                if (!canInitialize)
                {
                    return;
                }

                // Initialization can apply a ready route synchronously and dispose the previous runtime.
                if (replaceRuntime)
                {
                    candidate.InitializeTakeover(ApplyTakeoverAndCheckForRouteChange);
                }
                else
                {
                    candidate.Initialize(ApplyAndPublish);
                }

                var initialization = candidate.GetInitializationTask();
                var wait = ownerStop is null
                               ? Task.WhenAny(initialization, activation.Canceled, _processExit.Task)
                               : Task.WhenAny(initialization, activation.Canceled, _processExit.Task, ownerStop);
                if (await wait.ConfigureAwait(false) == initialization)
                {
                    await initialization.ConfigureAwait(false);
                    RunForActivation(activation, ownerStop, Publish);
                }

                void ApplyAndPublish(Action effect)
                {
                    RunForActivation(activation, ownerStop, () =>
                    {
                        effect();
                        Publish();
                    });
                }

                bool ApplyTakeoverAndCheckForRouteChange(Action effect)
                {
                    var routeChanged = false;
                    Action? finishRetirement = null;
                    try
                    {
                        RunForActivation(activation, ownerStop, () =>
                        {
                            lock (_syncLock)
                            {
                                routeChanged = !candidate.TryRunWithRemoteConfigRoute(() =>
                                {
                                    if (_dynamicInstrumentation is { } previous)
                                    {
                                        finishRetirement = previous.PrepareProbeRetirement();
                                        _dynamicInstrumentation = null;
                                        tracerManager.Telemetry.ProductChanged(TelemetryProductType.DynamicInstrumentation, enabled: false, error: null);
                                    }

                                    _diState = 1;
                                    initializing = true;
                                    effect();
                                    Publish();
                                });
                            }
                        });
                    }
                    finally
                    {
                        // Removing the old settings callbacks can publish a route change.
                        SafeDisposal.TryExecute(finishRetirement, "disposing the previous Dynamic Instrumentation runtime");
                    }

                    return routeChanged;
                }

                void Create()
                {
                    var settings = DebuggerSettings;
                    if (!settings.DynamicInstrumentationCanBeEnabled || settings.DynamicSettings.DynamicInstrumentationEnabled == false)
                    {
                        DisableDynamicInstrumentation(settings.DynamicSettings.DynamicInstrumentationEnabled == false);
                        return;
                    }

                    if (!replaceRuntime && Interlocked.CompareExchange(ref _diState, 1, 0) != 0)
                    {
                        return;
                    }

                    initializing = !replaceRuntime;
                    EnsureTracerSettingsSubscription(tracerManager.Settings);
                    instrumentation = DebuggerFactory.CreateDynamicInstrumentation(
                        discoveryService,
                        RcmSubscriptionManager.Instance,
                        tracerManager.Settings,
                        () => ServiceName,
                        settings,
                        tracerManager.GitMetadataTagsProvider);
                }

                void Publish()
                {
                    lock (_syncLock)
                    {
                        if (HasStopped(ownerStop) ||
                            _diState != 1 ||
                            _dynamicInstrumentation is { IsDisposed: false } ||
                            instrumentation is not { IsDisposed: false, IsInitialized: true })
                        {
                            return;
                        }

                        _dynamicInstrumentation = instrumentation;
                        instrumentation = null;
                        _diState = 2;
                        Volatile.Write(ref _startupActivationPending, false);
                    }

                    tracerManager.Telemetry.ProductChanged(TelemetryProductType.DynamicInstrumentation, enabled: true, error: null);
                }
            }
            catch (Exception error)
            {
                Log.Error(error, "Failed to initialize Dynamic Instrumentation");
            }
            finally
            {
                try
                {
                    if (instrumentation is { IsInitialized: true } && !_processExit.Task.IsCompleted)
                    {
                        instrumentation.RemoveProbesAndDispose();
                    }
                    else
                    {
                        SafeDisposal.TryDispose(instrumentation);
                    }
                }
                finally
                {
                    if (initializing)
                    {
                        Interlocked.CompareExchange(ref _diState, 0, 1);
                    }

                    _diInitialization.Release();
                }
            }
        }

        private void DisableDynamicInstrumentation(bool dynamicallyDisabled)
        {
            Log.Debug("Disabling Dynamic Instrumentation");
            StopDynamicInstrumentation();

            if (dynamicallyDisabled)
            {
                Log.Information("Dynamic Instrumentation is disabled by remote enablement. To enable it, re-enable it via Datadog UI");
            }
            else
            {
                Log.Debug("Dynamic Instrumentation is disabled. To enable it, please set {DynamicInstrumentationEnabled} environment variable to 'true'.", ConfigurationKeys.Debugger.DynamicInstrumentationEnabled);
            }
        }

        private void StopDynamicInstrumentation()
        {
            bool disabled = false;
            lock (_syncLock)
            {
                if (_dynamicInstrumentation != null)
                {
                    // During process exit we only dispose, reverting the probes would only add ReJIT work
                    if (_processExit.Task.IsCompleted)
                    {
                        SafeDisposal.TryDispose(_dynamicInstrumentation);
                    }
                    else
                    {
                        _dynamicInstrumentation.RemoveProbesAndDispose();
                    }

                    _dynamicInstrumentation = null;
                    disabled = true;
                }

                _diState = 0;
            }

            if (disabled)
            {
                TracerManager.Instance.Telemetry.ProductChanged(TelemetryProductType.DynamicInstrumentation, enabled: false, error: null);
            }
        }

        private void WriteStartupDebuggerDiagnosticLog()
        {
            try
            {
                var stringWriter = new StringWriter();
                var settings = DebuggerSettings;
                using (var writer = new JsonTextWriter(stringWriter) { ArrayPool = JsonArrayPool.Shared })
                {
                    writer.WriteStartObject();
                    writer.WritePropertyName("dynamic_instrumentation_enabled");
                    writer.WriteValue(settings.DynamicInstrumentationEnabled);
                    writer.WritePropertyName("code_origin_for_spans_enabled");
                    writer.WriteValue(settings.CodeOriginForSpansEnabled);
                    writer.WritePropertyName("exception_replay_enabled");
                    writer.WriteValue(ExceptionReplaySettings.Enabled);
                    writer.WritePropertyName("symbol_database_upload_enabled");
                    writer.WriteValue(settings.SymbolDatabaseUploadEnabled);
                    writer.WriteEndObject();
                }

                Log.Information("DATADOG DEBUGGER CONFIGURATION - {Configuration}", stringWriter.ToString());
            }
            catch
            {
                // ignored
            }
        }

        private void ShutdownTasks(Exception? ex)
        {
            lock (_diActivationLock)
            {
                if (!_processExit.TrySetResult(true))
                {
                    return;
                }

                _diActivation = null;
                Volatile.Write(ref _diState, 0);
            }

            DisableSymbolUploader();

            if (ex != null)
            {
                Log.Debug(ex, "Shutdown task for DebuggerManager is running with exception");
            }

            SafeDisposal.New()
                        .Add(_tracerSettingsSubscription)
                        .Add(Volatile.Read(ref _symDbRemoteConfig))
                        .Add(_dynamicInstrumentation)
                        .Add(ExceptionReplay)
                        .Execute(DebuggerGlobalRateLimiter.TryDisposeInstance, "disposing global debugger rate limiter")
                        .DisposeAll();
        }

        private sealed class DynamicInstrumentationActivation(TracerManager? owner)
        {
            private readonly TaskCompletionSource<bool> _canceled = new(TaskCreationOptions.RunContinuationsAsynchronously);

            public TracerManager? Owner { get; } = owner;

            public Task Canceled => _canceled.Task;

            public void Cancel() => _canceled.TrySetResult(true);
        }
    }
}
