// <copyright file="SnapshotUploadApi.cs" company="Datadog">
// Unless explicitly stated otherwise all files in this repository are licensed under the Apache 2 License.
// This product includes software developed at Datadog (https://www.datadoghq.com/). Copyright 2017 Datadog, Inc.
// </copyright>

#nullable enable
using System;
using System.Threading.Tasks;
using Datadog.Trace.Agent;
using Datadog.Trace.Agent.DiscoveryService;
using Datadog.Trace.Configuration;
using Datadog.Trace.Logging;

namespace Datadog.Trace.Debugger.Upload
{
    internal sealed class SnapshotUploadApi : DebuggerUploadApiBase, IBatchUploadApi
    {
        private static readonly IDatadogLogger Log = DatadogLogging.GetLoggerFor<SnapshotUploadApi>();

        internal SnapshotUploadApi(DebuggerAgentTransport transport, IGitMetadataTagsProvider gitMetadataTagsProvider)
            : base(transport, static configuration => configuration.DebuggerUploadEndpoint, gitMetadataTagsProvider)
        {
        }

        private SnapshotUploadApi(
            IApiRequestFactory apiRequestFactory,
            IDiscoveryService? discoveryService,
            IGitMetadataTagsProvider gitMetadataTagsProvider,
            string? staticEndpoint)
            : base(apiRequestFactory, gitMetadataTagsProvider)
        {
            if (!StringUtil.IsNullOrEmpty(staticEndpoint))
            {
                Endpoint = staticEndpoint;
            }
            else if (discoveryService is not null)
            {
                discoveryService.SubscribeToChanges(c =>
                {
                    Endpoint = c.DebuggerUploadEndpoint;
                    Log.Debug("SnapshotUploadApi: Updated endpoint to {Endpoint}", Endpoint);
                });
            }
            else
            {
                Log.Warning("SnapshotUploadApi: No discovery service or static endpoint available. Snapshots will not be uploaded until an endpoint is configured.");
            }
        }

        public static SnapshotUploadApi Create(
            IApiRequestFactory apiRequestFactory,
            IDiscoveryService? discoveryService,
            IGitMetadataTagsProvider gitMetadataTagsProvider,
            string? staticEndpoint)
        {
            return new SnapshotUploadApi(apiRequestFactory, discoveryService, gitMetadataTagsProvider, staticEndpoint);
        }

        public async Task<BatchUploadResult> SendBatchAsync(ArraySegment<byte> data)
        {
            if (BuildTarget() is not { } target || !TryStartPost(target, data, out var post))
            {
                Log.Debug("Failed to upload snapshot: debugger route unavailable");
                return BatchUploadResult.RouteUnavailable;
            }

            Log.Debug("Sending debugger snapshots");
            using var response = await post.ConfigureAwait(false);

            if (response.StatusCode is >= 200 and <= 299)
            {
                Log.Debug<int>("Sent debugger snapshots with status code {StatusCode}", response.StatusCode);
                return BatchUploadResult.Sent;
            }

            var content = await response.ReadAsStringAsync().ConfigureAwait(false);
            Log.Warning<int, string>("Failed to upload snapshot with status code {StatusCode} and message: {ResponseContent}", response.StatusCode, content);
            return BatchUploadResult.Failed;
        }
    }
}
