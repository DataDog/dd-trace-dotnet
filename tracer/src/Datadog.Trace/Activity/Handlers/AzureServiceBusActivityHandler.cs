// <copyright file="AzureServiceBusActivityHandler.cs" company="Datadog">
// Unless explicitly stated otherwise all files in this repository are licensed under the Apache 2 License.
// This product includes software developed at Datadog (https://www.datadoghq.com/). Copyright 2017 Datadog, Inc.
// </copyright>

#nullable enable

using System;
using Datadog.Trace.Activity.DuckTypes;
using Datadog.Trace.Configuration;
using Datadog.Trace.Tagging;
using Datadog.Trace.Telemetry;

namespace Datadog.Trace.Activity.Handlers
{
    internal sealed class AzureServiceBusActivityHandler : IActivityHandler
    {
        private static readonly DefaultActivityHandler DefaultHandler = new();

        public bool SampleActivities => true;

        public bool HandlesActivityStopped => true;

        public bool ShouldListenTo(string sourceName, string? version)
            => sourceName.StartsWithOrdinal("Azure.Messaging.ServiceBus");

        public void ActivityStarted<T>(string sourceName, T activity)
            where T : IActivity5
        {
            var tracer = Tracer.Instance;
            if (!tracer.CurrentTraceSettings.Settings.IsIntegrationEnabled(IntegrationId.AzureServiceBus))
            {
                DefaultHandler.ActivityStarted(sourceName, activity);
                return;
            }

            var tags = tracer.CurrentTraceSettings.Schema.Client.CreateAzureServiceBusTags();
            ActivityHandlerCommon.ActivityStarted(tracer, TelemetryFactory.Metrics, IntegrationId.AzureServiceBus, sourceName, activity, tags: tags, out _);
        }

        public void LegacyActivityStarted<T>(string sourceName, T activity)
            where T : IActivity
        {
            var tracer = Tracer.Instance;
            if (!tracer.CurrentTraceSettings.Settings.IsIntegrationEnabled(IntegrationId.AzureServiceBus))
            {
                DefaultHandler.LegacyActivityStarted(sourceName, activity);
                return;
            }

            var tags = tracer.CurrentTraceSettings.Schema.Client.CreateAzureServiceBusTags();
            ActivityHandlerCommon.LegacyActivityStarted(tracer, TelemetryFactory.Metrics, IntegrationId.AzureServiceBus, sourceName, activity, tags: tags, out _);
        }

        public void ActivityStopped<T>(string sourceName, T activity, in ActivityStatus status)
            where T : IActivity5
        {
            ActivityHandlerCommon.ActivityStopped(sourceName, activity, in status);
        }

        public void LegacyActivityStopped<T>(string sourceName, T activity)
            where T : IActivity
        {
            ActivityHandlerCommon.LegacyActivityStopped(sourceName, activity);
        }
    }
}
