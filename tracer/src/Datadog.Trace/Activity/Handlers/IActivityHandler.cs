// <copyright file="IActivityHandler.cs" company="Datadog">
// Unless explicitly stated otherwise all files in this repository are licensed under the Apache 2 License.
// This product includes software developed at Datadog (https://www.datadoghq.com/). Copyright 2017 Datadog, Inc.
// </copyright>

#nullable enable

using Datadog.Trace.Activity.DuckTypes;

namespace Datadog.Trace.Activity.Handlers
{
    internal interface IActivityHandler
    {
        // ActivityListener path (DiagnosticSource 5.0+). Whether the handler's ActivityListener asks for its
        // sources' Activities to be created (AllData). When false, the listener has no sample callbacks, which
        // the runtime treats as None, but the handler is still notified if another listener creates them.
        bool SampleActivities { get; }

        // ActivityListener path (DiagnosticSource 5.0+). Whether the handler does any work when an Activity
        // stops. When false, the handler's ActivityListener has no ActivityStopped callback.
        bool HandlesActivityStopped { get; }

        bool ShouldListenTo(string sourceName, string? version);

        // ActivityListener path (DiagnosticSource 5.0+)
        void ActivityStarted<T>(string sourceName, T activity)
            where T : IActivity5;

        // DiagnosticListener path (DiagnosticSource [4.0.4, 5.0))
        void LegacyActivityStarted<T>(string sourceName, T activity)
            where T : IActivity;

        // ActivityListener path (DiagnosticSource 5.0+)
        void ActivityStopped<T>(string sourceName, T activity, in ActivityStatus status)
            where T : IActivity5;

        // DiagnosticListener path (DiagnosticSource [4.0.4, 5.0))
        void LegacyActivityStopped<T>(string sourceName, T activity)
            where T : IActivity;
    }
}
