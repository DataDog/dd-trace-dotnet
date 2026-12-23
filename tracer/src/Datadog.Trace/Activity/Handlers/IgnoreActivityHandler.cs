// <copyright file="IgnoreActivityHandler.cs" company="Datadog">
// Unless explicitly stated otherwise all files in this repository are licensed under the Apache 2 License.
// This product includes software developed at Datadog (https://www.datadoghq.com/). Copyright 2017 Datadog, Inc.
// </copyright>

#nullable enable

using System;
using Datadog.Trace.Activity.DuckTypes;
using Datadog.Trace.SourceGenerators;
using Datadog.Trace.Telemetry;
using Datadog.Trace.Telemetry.Metrics;
using Datadog.Trace.Util;

namespace Datadog.Trace.Activity.Handlers
{
    /// <summary>
    /// Ignore Activity Handler catches existing integrations that also emits activities.
    /// </summary>
    internal sealed class IgnoreActivityHandler : IActivityHandler
    {
        // MySql.Data's ActivitySource
        private const string MySqlDataSourceName = "connector-net";

        // Sources whose activities we still ask to be created (AllData), even though we ignore them.
        // Both libraries fall back to `new Activity(...)` when no listener samples the activity, so not
        // sampling them saves nothing:
        // - Microsoft.AspNetCore: the request activity must keep IsAllDataRequested, because its tags are
        //   copied to the request span (AspNetCoreHttpRequestHandler.CopyAspNetCoreActivityTagsIfRequired).
        // - Grpc.Net.Client: the fallback activity has no source, so it would be routed to the default
        //   handler and create a duplicate span.
        private static readonly string[] SampledSourceNames =
        [
            "Grpc.Net.Client",
            "Microsoft.AspNetCore",
        ];

        // Sources whose activities we never ask to be created (ActivitySamplingResult.None). These libraries
        // only create activities when a listener samples them, so with no other listener they're skipped
        // entirely. If another listener (e.g. the OpenTelemetry SDK) does create one, we still reparent it.
        // Some versions of these sources are still sampled, see IsSampled.
        private static readonly string[] UnsampledSourceNames =
        [
            "Couchbase.DotnetSdk.RequestTracer",
            "Couchbase.DotnetSdk.OpenTelemetryRequestTracer",
            "HttpHandlerDiagnosticListener",
            "Microsoft.EntityFrameworkCore",
            "MongoDB.Driver",
            "MySqlConnector",
            "connector-net",
            "Npgsql",
            "RabbitMQ.Client.Connection", // Added in RabbitMQ.Client 7.3.0
            "RabbitMQ.Client.Publisher",
            "RabbitMQ.Client.Subscriber",
            "System.Net.Http.Desktop",
            "SqlClientDiagnosticListener",
            "Experimental.System.Net.NameResolution",
            "Experimental.System.Net.Http.Connections",
            "Experimental.System.Net.Security",
            "Experimental.System.Net.Sockets",
        ];

        private readonly Tracer? _tracer;
        private readonly IMetricsTelemetryCollector? _metrics;

        /// <summary>
        /// Initializes a new instance of the <see cref="IgnoreActivityHandler"/> class, which handles the ignored
        /// sources whose <see cref="IsSampled"/> result matches <paramref name="sampleActivities"/>.
        /// </summary>
        public IgnoreActivityHandler(bool sampleActivities)
        {
            SampleActivities = sampleActivities;
        }

        [TestingOnly]
        public IgnoreActivityHandler(bool sampleActivities, Tracer tracer, IMetricsTelemetryCollector metrics)
            : this(sampleActivities)
        {
            _tracer = tracer;
            _metrics = metrics;
        }

        public bool SampleActivities { get; }

        // Ignored activities are only reparented when they start
        public bool HandlesActivityStopped => false;

        /// <summary>
        /// Gets a value indicating whether activities from <paramref name="sourceName"/> are ignored, whether or not they're sampled.
        /// </summary>
        public static bool IsIgnoredSource(string sourceName)
            => Contains(SampledSourceNames, sourceName) || Contains(UnsampledSourceNames, sourceName);

        /// <summary>
        /// Gets a value indicating whether we ask for activities from the ignored source <paramref name="sourceName"/>
        /// to be created.
        /// </summary>
        public static bool IsSampled(string sourceName, string? version)
            => Contains(SampledSourceNames, sourceName)
            || (sourceName == MySqlDataSourceName && !IsMySqlDataSafeWithoutSampling(version));

        public static bool ShouldIgnoreByOperationName(string? operationName)
        {
            // We only have two ignored operation names for now, if we get more, we can be more
            // generalized, but this is called twice in hot path creation
            return operationName is not null
                && (operationName.StartsWith("System.Net.Http.", StringComparison.Ordinal)
                 || operationName.StartsWith("Microsoft.AspNetCore.", StringComparison.Ordinal));
        }

        public static void IgnoreActivity<T>(T activity, Span? span)
            where T : IActivity
        {
            if (span is null)
            {
                return;
            }

            if (activity.SpanId is not null && activity.TraceId is not null)
            {
                // If we ignore the activity and there's an existing active span
                // We modify the activity's parent to be the span
                // The reason for that is in case this ignored activity is used
                // for propagation then the current active span will appear as parentId
                // in the context propagation, and we will keep the entire trace.
                // Unlike handled activities, this applies even if the activity has a remote parent.
                ActivityHandlerCommon.TryReparentToSpan(activity, span);
            }
        }

        public bool ShouldListenTo(string sourceName, string? version)
            => IsIgnoredSource(sourceName) && IsSampled(sourceName, version) == SampleActivities;

        public void ActivityStarted<T>(string sourceName, T activity)
            where T : IActivity5
            => StartIgnoredActivity(activity);

        public void LegacyActivityStarted<T>(string sourceName, T activity)
            where T : IActivity
            => StartIgnoredActivity(activity);

        public void ActivityStopped<T>(string sourceName, T activity, in ActivityStatus status)
            where T : IActivity5
        {
            // Do nothing
        }

        public void LegacyActivityStopped<T>(string sourceName, T activity)
            where T : IActivity
        {
            // Do nothing
        }

        // The version is MySql.Data's file version, e.g. "8.4.0" or "9.2.0.0". Keep sampling if it's missing or unparseable.
        // MySql.Data 8.1.0 - 9.1.0 reads Activity.Current.Context after calling StartActivity, without checking
        // for null. When the source has a listener but no listener samples the activity, StartActivity returns
        // null, so MySqlConnection.Open() throws a NullReferenceException. 9.2.0 added the missing null check.
        private static bool IsMySqlDataSafeWithoutSampling(string? version)
            => Version.TryParse(version, out var parsed)
            && (parsed.Major > 9 || parsed is { Major: 9, Minor: >= 2 });

        private static bool Contains(string[] sourceNames, string sourceName)
        {
            foreach (var name in sourceNames)
            {
                if (sourceName == name)
                {
                    return true;
                }
            }

            return false;
        }

        private void StartIgnoredActivity<T>(T activity)
            where T : IActivity
        {
            ActivityHandlerCommon.RecordActivityCreated(_metrics ?? TelemetryFactory.Metrics, activity, MetricTags.ActivityHandling.IgnoredSource);

            // Propagate Trace and Parent Span ids
            IgnoreActivity(activity, (Span?)(_tracer ?? Tracer.Instance).ActiveScope?.Span);
        }
    }
}
