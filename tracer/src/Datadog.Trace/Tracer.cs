// <copyright file="Tracer.cs" company="Datadog">
// Unless explicitly stated otherwise all files in this repository are licensed under the Apache 2 License.
// This product includes software developed at Datadog (https://www.datadoghq.com/). Copyright 2017 Datadog, Inc.
// </copyright>

using System;
using System.Collections.Generic;
using System.Diagnostics.CodeAnalysis;
using System.Threading;
using System.Threading.Tasks;
using Datadog.Trace.Activity;
using Datadog.Trace.Activity.DuckTypes;
using Datadog.Trace.Activity.Handlers;
using Datadog.Trace.Agent;
using Datadog.Trace.Agent.DiscoveryService;
using Datadog.Trace.ClrProfiler;
using Datadog.Trace.Configuration;
using Datadog.Trace.Debugger;
using Datadog.Trace.Debugger.SpanCodeOrigin;
using Datadog.Trace.DogStatsd;
using Datadog.Trace.FeatureFlags;
using Datadog.Trace.Logging.TracerFlare;
using Datadog.Trace.Sampling;
using Datadog.Trace.SourceGenerators;
using Datadog.Trace.Tagging;
using Datadog.Trace.Telemetry;
using Datadog.Trace.Telemetry.Metrics;
using Datadog.Trace.Util;
using Datadog.Trace.Vendors.StatsdClient;

namespace Datadog.Trace
{
    /// <summary>
    /// The tracer is responsible for creating spans and flushing them to the Datadog agent
    /// </summary>
#pragma  warning disable DDSEAL001 // We derive from this in tests
    public class Tracer : IDatadogTracer, IDatadogOpenTracingTracer
#pragma warning restore DDSEAL001
    {
        private static readonly object GlobalInstanceLock = new();

        /// <summary>
        /// The number of Tracer instances that have been created and not yet destroyed.
        /// This is used in the heartbeat metrics to estimate the number of
        /// "live" Tracers that could potentially be sending traces to the Agent.
        /// </summary>
        private static int _liveTracerCount;

        private static Tracer _instance;
        private static volatile bool _globalInstanceInitialized;

        private readonly TracerManager _tracerManager;

        /// <summary>
        /// Initializes a new instance of the <see cref="Tracer"/> class.
        /// For testing only.
        /// Note that this API does NOT replace the global Tracer instance.
        /// The <see cref="TracerManager"/> created will be scoped specifically to this instance.
        /// </summary>
        internal Tracer(TracerSettings settings, IAgentWriter agentWriter, ITraceSampler sampler, IScopeManager scopeManager, IStatsdManager statsd, ITelemetryController telemetry = null, IDiscoveryService discoveryService = null, ServiceRemappingHash serviceRemappingHash = null)
            : this(TracerManagerFactory.Instance.CreateTracerManager(settings, agentWriter, sampler, scopeManager, statsd, runtimeMetrics: null, logSubmissionManager: null, telemetry: telemetry ?? NullTelemetryController.Instance, discoveryService ?? NullDiscoveryService.Instance, dataStreamsManager: null, remoteConfigurationManager: null, dynamicConfigurationManager: null, tracerFlareManager: null, spanEventsManager: null, featureFlags: null, serviceRemappingHash: serviceRemappingHash))
        {
        }

        /// <summary>
        /// Initializes a new instance of the <see cref="Tracer"/> class.
        /// Should only be called DIRECTLY for testing purposes.
        /// If non-null the provided <see cref="TracerManager"/> will be tied to this TracerInstance (for testing purposes only)
        /// If null, the global <see cref="TracerManager"/> will be fetched or created, but will not be modified.
        /// </summary>
        private protected Tracer(TracerManager tracerManager)
        {
            _tracerManager = tracerManager;
            if (tracerManager is null)
            {
                // Ensure the global TracerManager instance has been created
                // to kick start background processes etc
                _ = TracerManager.Instance;
            }

            // update the count of Tracer instances
            Interlocked.Increment(ref _liveTracerCount);
        }

        /// <summary>
        /// Finalizes an instance of the <see cref="Tracer"/> class.
        /// </summary>
#pragma warning disable MA0055 // Do not use finalizer - keeps the live-tracer count reported by the heartbeat gauge accurate
        ~Tracer()
        {
            // update the count of Tracer instances
            Interlocked.Decrement(ref _liveTracerCount);
        }
#pragma warning restore MA0055

        /// <summary>
        /// Gets the global <see cref="Tracer"/> instance.
        /// Used by all automatic instrumentation and recommended
        /// as the entry point for manual instrumentation.
        /// </summary>
        public static Tracer Instance
        {
            get
            {
                if (_globalInstanceInitialized)
                {
                    return _instance;
                }

                Tracer instance;
                lock (GlobalInstanceLock)
                {
                    if (_globalInstanceInitialized)
                    {
                        return _instance;
                    }

                    instance = new Tracer(tracerManager: null); // don't replace settings, use existing
                    _instance = instance;
                    _globalInstanceInitialized = true;

                    // ensure Baggage's AsyncLocal<T> has a value as soon as we can,
                    // since it can only flow down the async call chain, not up
                    _ = Baggage.Current;
                }

                instance.TracerManager.Start();
                return instance;
            }
        }

        /// <summary>
        /// Gets the active scope
        /// </summary>
        public IScope ActiveScope
        {
            get
            {
                return DistributedTracer.Instance.GetActiveScope() ?? InternalActiveScope;
            }
        }

        /// <summary>
        /// Gets the active span context dictionary by consulting DistributedTracer.Instance
        /// </summary>
        [MaybeNull]
        internal IReadOnlyDictionary<string, string> DistributedSpanContext => DistributedTracer.Instance.GetSpanContextRaw() ?? InternalActiveScope?.Span?.Context;

        /// <summary>
        /// Gets the active scope
        /// </summary>
        internal Scope InternalActiveScope => TracerManager.ScopeManager.Active;

        /// <summary>
        /// Gets the tracer's scope manager, which determines which span is currently active, if any.
        /// </summary>
        internal IScopeManager ScopeManager => TracerManager.ScopeManager;

        /// <summary>
        /// Gets the default service name for traces where a service name is not specified.
        /// </summary>
        public string DefaultServiceName => CurrentTraceSettings.Settings.DefaultServiceName;

        /// <summary>
        /// Gets the git metadata provider.
        /// </summary>
        IGitMetadataTagsProvider IDatadogTracer.GitMetadataTagsProvider => TracerManager.GitMetadataTagsProvider;

        /// <summary>
        /// Gets this tracer's settings.
        /// </summary>
        public TracerSettings Settings => TracerManager.Settings;

        /// <summary>
        /// Gets the tracer's settings for the current trace.
        /// </summary>
        PerTraceSettings IDatadogTracer.PerTraceSettings => TracerManager.PerTraceSettings;

        internal static string RuntimeId => DistributedTracer.Instance.GetRuntimeId();

        internal static int LiveTracerCount => _liveTracerCount;

        internal TracerManager TracerManager => _tracerManager ?? TracerManager.Instance;

        internal PerTraceSettings CurrentTraceSettings
        {
            get
            {
                if (InternalActiveScope?.Span?.Context?.TraceContext is { } context)
                {
                    return context.CurrentTraceSettings;
                }

                return TracerManager.PerTraceSettings;
            }
        }

        /// <summary>
        /// Replaces the global Tracer settings used by all <see cref="Tracer"/> instances,
        /// including automatic instrumentation
        /// </summary>
        /// <param name="settings"> A <see cref="TracerSettings"/> instance with the desired settings,
        /// or null to use the default configuration sources. This is used to configure global settings</param>
        internal static void Configure(TracerSettings settings)
        {
            TracerManager.ReplaceGlobalManager(settings, TracerManagerFactory.Instance);
            Tracer.Instance.TracerManager.Start();
        }

        /// <summary>
        /// Sets the global tracer instance without any validation.
        /// Intended use is for unit testing
        /// </summary>
        /// <param name="instance">Tracer instance</param>
        internal static void UnsafeSetTracerInstance(Tracer instance)
        {
            lock (GlobalInstanceLock)
            {
                _instance = instance;
                _globalInstanceInitialized = true;
            }

            instance?.TracerManager.Start();
        }

        /// <summary>
        /// This creates a new span with the given parameters and makes it active.
        /// </summary>
        /// <param name="operationName">The span's operation name</param>
        /// <returns>A scope wrapping the newly created span</returns>
        public IScope StartActive(string operationName)
            => StartActiveInternal(operationName);

        /// <summary>
        /// This creates a new span with the given parameters and makes it active.
        /// </summary>
        /// <param name="operationName">The span's operation name</param>
        /// <param name="settings">Settings for the new <see cref="IScope"/></param>
        /// <returns>A scope wrapping the newly created span</returns>
        public IScope StartActive(string operationName, SpanCreationSettings settings)
            => StartActiveInternal(operationName, settings.Parent, serviceName: null, startTime: settings.StartTime, finishOnClose: settings.FinishOnClose ?? true);

        /// <summary>
        /// Creates a new <see cref="ISpan"/> with the specified parameters.
        /// </summary>
        /// <param name="operationName">The span's operation name</param>
        /// <param name="parent">The span's parent</param>
        /// <param name="serviceName">The span's service name</param>
        /// <param name="startTime">An explicit start time for that span</param>
        /// <param name="ignoreActiveScope">If set the span will not be a child of the currently active span</param>
        /// <returns>The newly created span</returns>
        ISpan IDatadogOpenTracingTracer.StartSpan(string operationName, ISpanContext parent, string serviceName, DateTimeOffset? startTime, bool ignoreActiveScope)
        {
            TelemetryFactory.Metrics.RecordCountSpanCreated(MetricTags.IntegrationName.OpenTracing);
            if (ignoreActiveScope && parent == null)
            {
                // don't set the span's parent,
                // even if there is an active span
                parent = SpanContext.None;
            }

            var span = StartSpan(operationName, tags: null, parent, serviceName: null, startTime: startTime);

            if (serviceName != null)
            {
                // if specified, override the default service name (OpenTracing = manual)
                span.SetService(serviceName, Configuration.Schema.ServiceNameMetadata.Manual);
            }

            return span;
        }

        /// <summary>
        /// Forces the tracer to immediately flush pending traces and feature-flag evaluation events to the agent.
        /// The feature-flag flush waits up to ten seconds; delivery continues in the background if it times out.
        /// To be called when the appdomain or the process is about to be killed in a non-graceful way.
        /// </summary>
        /// <returns>Task used to track the async flush operation</returns>
        public Task FlushAsync()
        {
            var manager = TracerManager;
            var traces = manager.AgentWriter.FlushTracesAsync();
            return manager.FeatureFlags is { } flags ? Task.WhenAll(traces, flags.FlushAsync()) : traces;
        }

        /// <summary>
        /// Writes the specified <see cref="Span"/> collection to the agent writer.
        /// </summary>
        /// <param name="trace">The <see cref="Span"/> collection to write.</param>
        void IDatadogTracer.Write(in SpanCollection trace)
        {
            if (CurrentTraceSettings.Settings.TraceEnabled || Settings.AzureAppServiceMetadata?.CustomTracingEnabled is true)
            {
                TracerManager.WriteTrace(in trace);
            }
        }

        /// <summary>
        /// Make a span the active span and return its new scope.
        /// </summary>
        /// <param name="span">The span to activate.</param>
        /// <param name="finishOnClose">Determines whether closing the returned scope will also finish the span.</param>
        /// <returns>A Scope object wrapping this span.</returns>
        internal Scope ActivateSpan(Span span, bool finishOnClose = true)
        {
            return TracerManager.ScopeManager.Activate(span, finishOnClose);
        }

        internal SpanContext CreateSpanContext(ISpanContext parent = null, string serviceName = null, TraceId traceId = default, ulong spanId = 0, string rawTraceId = null, string rawSpanId = null, string serviceNameSource = null)
        {
            // null parent means use the currently active span
            parent ??= DistributedTracer.Instance.GetSpanContext() ?? TracerManager.ScopeManager.Active?.Span?.Context;
            string lastParentId = null;
            TraceContext traceContext;

            if (parent is SpanContext parentSpanContext)
            {
                // if the parent's TraceContext is not null, parent is a local span
                // and the new span we are creating belongs in the same TraceContext
                traceContext = parentSpanContext.TraceContext;

                if (traceContext == null)
                {
                    var propagatedTags = parentSpanContext.PropagatedTags;
                    var samplingPriority = parentSpanContext.SamplingPriority;

                    // When apm tracing is disabled, only distributed traces with the `_dd.p.ts` tag (with a trace source)
                    // are propagated downstream, however we need 1 trace per minute sent to the backend, so
                    // we unset sampling priority so the rate limiter decides.
                    if (Settings?.ApmTracingEnabled == false)
                    {
                        // If the trace has appsec propagation tag, the default priority is user keep
                        samplingPriority = propagatedTags.HasTraceSources(TraceSources.Asm) ? SamplingPriorityValues.UserKeep : null;
                    }

                    // If parent is SpanContext but its TraceContext is null, then it was extracted from propagation headers.
                    // Create a new TraceContext (this will start a new trace) and initialize
                    // it with the propagated values (sampling priority, origin, tags, W3C trace state, etc).
                    traceContext = new TraceContext(this, propagatedTags);
                    TelemetryFactory.Metrics.RecordCountTraceSegmentCreated(MetricTags.TraceContinuation.Continued);

                    samplingPriority ??= DistributedTracer.Instance.GetSamplingPriority();
                    traceContext.SetSamplingPriority(samplingPriority);
                    traceContext.Origin = parentSpanContext.Origin;
                    traceContext.AdditionalW3CTraceState = parentSpanContext.AdditionalW3CTraceState;
                    traceContext.OtelTraceState = parentSpanContext.OtelTraceState;
                }

                // if the parent is a remote context, set the last parent id that came from the distributed header
                // note that parentSpanContext.LastParent may be null
                if (parentSpanContext.IsRemote)
                {
                    lastParentId = parentSpanContext.LastParentId;
                }
            }
            else
            {
                // if parent is not a SpanContext, it must be either a ReadOnlySpanContext,
                // a user-defined ISpanContext implementation, or null (no parent). we don't have a TraceContext,
                // so create a new one (this will start a new trace).
                traceContext = new TraceContext(this, tags: null);
                TelemetryFactory.Metrics.RecordCountTraceSegmentCreated(MetricTags.TraceContinuation.New);

                // in a version-mismatch scenario, try to get the sampling priority from the "other" tracer
                var samplingPriority = DistributedTracer.Instance.GetSamplingPriority();
                traceContext.SetSamplingPriority(samplingPriority);

                if (traceId == TraceId.Zero &&
                    Activity.ActivityListener.GetCurrentActivity() is { TraceId: { } activityTraceId } activity)
                {
                    bool useActivityTraceId = true;

                    // if the ignore handler _should_ listen to an activity, that activity _should_ be ignored
                    if (activity is Activity.DuckTypes.IActivity5 activity5 && ActivityHandlersRegister.IgnoreHandler.ShouldListenTo(activity5.Source.Name, activity5.Source.Version))
                    {
                        // if the activity was ignored, we don't want to use its traceID as it'd create orphaned spans in the traces
                        useActivityTraceId = false;
                    }

                    if (useActivityTraceId)
                    {
                        // if there's an existing Activity we try to use its TraceId,
                        // but if Activity.IdFormat is not ActivityIdFormat.W3C, it may be null or unparsable
                        rawTraceId = activityTraceId;
                        traceId = HexString.TryParseTraceId(activityTraceId, out var r) ? r : TraceId.Zero;
                    }
                }
            }

            var finalServiceName = serviceName ?? DefaultServiceName;

            if (traceId == TraceId.Zero)
            {
                // generate the trace id here using the 128-bit setting
                // instead of letting the SpanContext generate it in its ctor
                var useAllBits = Settings?.TraceId128BitGenerationEnabled ?? true;
                traceId = RandomIdGenerator.Shared.NextTraceId(useAllBits);
            }

            var context = new SpanContext(parent, traceContext, finalServiceName, traceId: traceId, spanId: spanId, rawTraceId: rawTraceId, rawSpanId: rawSpanId);
            context.LastParentId = lastParentId; // lastParentId is only non-null when parent is extracted from W3C headers
            context.ServiceNameSource = serviceNameSource;
            return context;
        }

        internal SpanContext CreateReservedSpanContext(string serviceName = null, string serviceNameSource = null)
        {
            var spanContext = CreateSpanContext(serviceName: serviceName, serviceNameSource: serviceNameSource);

            if (CurrentTraceSettings.Settings.GlobalTags is { Count: > 0 } globalTags)
            {
                foreach (var entry in globalTags)
                {
                    spanContext.TraceContext.TrySetTag(entry.Key, entry.Value);
                }
            }

            TracerManager.GitMetadataTagsProvider.TryExtractGitMetadata(out _);

            return spanContext;
        }

        /// <remarks>
        /// When calling this method from an integration, ensure you call
        /// <c>Tracer.Instance.TracerManager.Telemetry.IntegrationGenerateSpan</c> so that the integration is recorded,
        /// and the span count metric is incremented. Alternatively, if this is not being called from an
        /// automatic integration, call <c>TelemetryFactory.Metrics.RecordCountSpanCreated()</c> directory instead.
        /// </remarks>
        internal Scope StartActiveInternal(string operationName, ISpanContext parent = null, string serviceName = null, string serviceNameSource = null, DateTimeOffset? startTime = null, bool finishOnClose = true, ITags tags = null, IEnumerable<SpanLink> links = null)
        {
            var span = StartSpan(operationName, tags, parent, serviceName, serviceNameSource, startTime, links: links);

            return TracerManager.ScopeManager.Activate(span, finishOnClose);
        }

        /// <remarks>
        /// When calling this method from an integration, and _not_ discarding the span, ensure you call
        /// <c>Tracer.Instance.TracerManager.Telemetry.IntegrationGenerateSpan</c> so that the integration is recorded,
        /// and the span count metric is incremented. Alternatively, if this is not being called from an
        /// automatic integration, call <c>TelemetryFactory.Metrics.RecordCountSpanCreated()</c> directly instead.
        /// </remarks>
        internal Span StartSpan(string operationName, ITags tags = null, ISpanContext parent = null, string serviceName = null, string serviceNameSource = null, DateTimeOffset? startTime = null, TraceId traceId = default, ulong spanId = 0, string rawTraceId = null, string rawSpanId = null, bool addToTraceContext = true, IEnumerable<SpanLink> links = null)
        {
            ActivityBackingStore activityBackingStore = null;
            if (Settings.ExperimentalFeaturesEnabled.Count > 0
                && Settings.ExperimentalFeaturesEnabled.Contains(ActivityBackingStore.FeatureName))
            {
                var activeParent = parent is null
                    ? DistributedTracer.Instance.GetSpanContext() ?? TracerManager.ScopeManager.Active?.Span?.Context
                    : null;

                if (ActivityBackedFactory.TryStart(
                        operationName,
                        tags,
                        parent,
                        activeParent,
                        startTime,
                        traceId,
                        spanId,
                        Settings.TraceId128BitGenerationEnabled,
                        out var startedStore,
                        out var resolvedParent,
                        out var activityTraceId,
                        out var activitySpanId,
                        out var activityRawTraceId,
                        out var activityRawSpanId))
                {
                    activityBackingStore = startedStore;
                    parent = resolvedParent;
                    traceId = activityTraceId;
                    spanId = activitySpanId;
                    rawTraceId = activityRawTraceId;
                    rawSpanId = activityRawSpanId;
                }
            }

            var spanContext = CreateSpanContext(parent, serviceName, traceId, spanId, rawTraceId, rawSpanId, serviceNameSource);

            return CreateSpan(spanContext, operationName, startTime, tags, links, activityBackingStore, addToTraceContext);
        }

        internal Span StartSpanFromActivity(
            IActivity activity,
            SpanContext parent,
            TraceId traceId,
            ulong spanId,
            string rawTraceId,
            string rawSpanId,
            OpenTelemetryTags tags)
        {
            var spanContext = CreateSpanContext(parent, serviceName: null, traceId, spanId, rawTraceId, rawSpanId, serviceNameSource: null);
            var activityBackingStore = ActivityBackingStore.TryAdopt(activity, spanContext);
            ITags spanTags = activityBackingStore is not null ? tags : (tags ?? new OpenTelemetryTags());

            return CreateSpan(
                spanContext,
                activity.OperationName,
                startTime: (DateTimeOffset)activity.StartTimeUtc,
                tags: spanTags,
                links: null,
                activityBackingStore: activityBackingStore,
                addToTraceContext: true);
        }

        private Span CreateSpan(
            SpanContext spanContext,
            string operationName,
            DateTimeOffset? startTime,
            ITags tags,
            IEnumerable<SpanLink> links,
            ActivityBackingStore activityBackingStore,
            bool addToTraceContext)
        {
            var span = new Span(spanContext, startTime, tags, links, Settings.OtelSemanticsEnabled, activityBackingStore)
            {
                OperationName = operationName,
            };

            // Apply any global tags
            if (CurrentTraceSettings.Settings.GlobalTags is { Count: > 0 } globalTags)
            {
                // if DD_TAGS contained "env", "version", "git.commit.sha", or "git.repository.url",  they were used to set
                // ImmutableTracerSettings.Environment, ImmutableTracerSettings.ServiceVersion, ImmutableTracerSettings.GitCommitSha, and ImmutableTracerSettings.GitRepositoryUrl
                // and removed from Settings.GlobalTags
                if (activityBackingStore is { OwnsActivity: false })
                {
                    foreach (var entry in globalTags)
                    {
                        if (!TraceContext.TrySetTag(spanContext.TraceContext, entry.Key, entry.Value, out _))
                        {
                            activityBackingStore.SetResourceAttribute(entry.Key, entry.Value);
                        }
                    }
                }
                else
                {
                    foreach (var entry in globalTags)
                    {
                        span.SetTag(entry.Key, entry.Value);
                    }
                }
            }

            if (addToTraceContext)
            {
                spanContext.TraceContext.AddSpan(span);
            }

            // Extract the Git metadata. This is done here because we may only be able to do it in the context of a request.
            // However, to reduce memory consumption, we don't actually add the result as tags on the span, and instead
            // write them directly to the <see cref="TraceChunkModel"/>.
            TracerManager.GitMetadataTagsProvider.TryExtractGitMetadata(out _);

            return span;
        }
    }
}
