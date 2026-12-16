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
        private static readonly string[] SourcesNames =
        {
            "Couchbase.DotnetSdk.RequestTracer",
            "Couchbase.DotnetSdk.OpenTelemetryRequestTracer",
            "Grpc.Net.Client",
            "HttpHandlerDiagnosticListener",
            "Microsoft.AspNetCore",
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
        };

        private readonly Tracer? _tracer;
        private readonly IMetricsTelemetryCollector? _metrics;

        public IgnoreActivityHandler()
        {
        }

        [TestingOnly]
        public IgnoreActivityHandler(Tracer tracer, IMetricsTelemetryCollector metrics)
        {
            _tracer = tracer;
            _metrics = metrics;
        }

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

            if ((activity.Parent is not { } parent || parent.StartTimeUtc < span.StartTime.UtcDateTime)
             && activity.SpanId is not null
             && activity.TraceId is not null)
            {
                // If we ignore the activity and there's an existing active span
                // We modify the activity spanId with the one in the span
                // The reason for that is in case this ignored activity is used
                // for propagation then the current active span will appear as parentId
                // in the context propagation, and we will keep the entire trace.

                // TraceId (always 32 chars long even when using 64-bit ids)
                activity.TraceId = span.Context.RawTraceId;

                // SpanId (always 16 chars long)
                activity.RawParentSpanId = span.Context.RawSpanId;

                // We clear internal Ids to force recalculation.
                activity.RawId = null;
                activity.RawParentId = null;
            }
        }

        public bool ShouldListenTo(string sourceName, string? version)
        {
            foreach (var ignoreSourceName in SourcesNames)
            {
                if (sourceName == ignoreSourceName)
                {
                    return true;
                }
            }

            return false;
        }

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

        private void StartIgnoredActivity<T>(T activity)
            where T : IActivity
        {
            ActivityHandlerCommon.RecordActivityCreated(_metrics ?? TelemetryFactory.Metrics, activity, MetricTags.ActivityHandling.IgnoredSource);

            // Propagate Trace and Parent Span ids
            IgnoreActivity(activity, (Span?)(_tracer ?? Tracer.Instance).ActiveScope?.Span);
        }
    }
}
