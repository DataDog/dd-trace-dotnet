// <copyright file="DefaultActivityHandler.cs" company="Datadog">
// Unless explicitly stated otherwise all files in this repository are licensed under the Apache 2 License.
// This product includes software developed at Datadog (https://www.datadoghq.com/). Copyright 2017 Datadog, Inc.
// </copyright>

#nullable enable

using Datadog.Trace.Activity.DuckTypes;
using Datadog.Trace.Configuration;
using Datadog.Trace.Tagging;

namespace Datadog.Trace.Activity.Handlers
{
    /// <summary>
    /// The default handler catches an activity and creates a datadog span from it.
    /// </summary>
    internal sealed class DefaultActivityHandler : IActivityHandler
    {
        public bool SampleActivities => true;

        public bool HandlesActivityStopped => true;

        public bool ShouldListenTo(string sourceName, string? version)
        {
            return true;
        }

        public void ActivityStarted<T>(string sourceName, T activity)
            where T : IActivity5
            => ActivityHandlerCommon.ActivityStarted(IntegrationId.OpenTelemetry, sourceName, activity, tags: null, out _);

        public void LegacyActivityStarted<T>(string sourceName, T activity)
            where T : IActivity
            => ActivityHandlerCommon.LegacyActivityStarted(IntegrationId.OpenTelemetry, sourceName, activity, tags: null, out _);

        public void ActivityStopped<T>(string sourceName, T activity, in ActivityStatus status)
            where T : IActivity5
            => ActivityHandlerCommon.ActivityStopped(sourceName, activity, in status);

        public void LegacyActivityStopped<T>(string sourceName, T activity)
            where T : IActivity
            => ActivityHandlerCommon.LegacyActivityStopped(sourceName, activity);
    }
}
