// <copyright file="ActivityListenerHandler.cs" company="Datadog">
// Unless explicitly stated otherwise all files in this repository are licensed under the Apache 2 License.
// This product includes software developed at Datadog (https://www.datadoghq.com/). Copyright 2017 Datadog, Inc.
// </copyright>

#nullable enable

using System.Collections.Concurrent;
using System.Diagnostics.CodeAnalysis;
using Datadog.Trace.Activity.DuckTypes;
using Datadog.Trace.Activity.Handlers;
using Datadog.Trace.Logging;

namespace Datadog.Trace.Activity
{
    /// <summary>
    /// The entry points the emitted listener delegates call into, which pass each event to an <see cref="IActivityHandler"/>.
    /// <list type="bullet">
    /// <item>ActivityListener path (DiagnosticSource 5.0+): each handler has its own ActivityListener, whose
    /// delegates are bound to that handler, so no lookup is needed.</item>
    /// <item>DiagnosticListener path (DiagnosticSource [4.0.4, 5.0)): a single observer, so the handler is
    /// looked up by source name.</item>
    /// </list>
    /// </summary>
    internal static class ActivityListenerHandler
    {
        // Used in place of a null source name
        internal const string NullSourceName = "(null)";

        private static readonly IDatadogLogger Log = DatadogLogging.GetLoggerFor(typeof(ActivityListenerHandler));

        // DiagnosticListener path only
        private static readonly ConcurrentDictionary<string, IActivityHandler> HandlerBySource = new();

        // ---- ActivityListener path (DiagnosticSource 5.0+) ----
        // These are separate methods rather than overloads, because the delegate builder looks them up by name.

        public static bool OnActivitySourceShouldListenTo<T>(IActivityHandler handler, T source)
            where T : IActivitySource
            => ShouldHandlerListenTo(ActivityHandlersRegister.Handlers, handler, source.Name ?? NullSourceName, source.Version);

        public static ActivitySamplingResult OnSample()
        {
            return ActivitySamplingResult.AllData;
        }

        public static ActivitySamplingResult OnSampleUsingParentId()
        {
            return ActivitySamplingResult.AllData;
        }

        public static void OnActivityStarted<T>(IActivityHandler handler, T activity)
            where T : IActivity5
        {
            var sourceName = activity.Source.Name;
            handler.ActivityStarted(sourceName ?? NullSourceName, activity);
        }

        public static void OnActivityStopped<T>(IActivityHandler handler, T activity)
            where T : IActivity5
        {
            var sourceName = activity.Source.Name;
            handler.ActivityStopped(sourceName ?? NullSourceName, activity, default);
        }

        public static void OnActivityStoppedWithStatus<T>(IActivityHandler handler, T activity)
            where T : IActivity6
        {
            var sourceName = activity.Source.Name;
            handler.ActivityStopped(sourceName ?? NullSourceName, activity, ActivityStatus.From(activity));
        }

        // ---- DiagnosticListener path (DiagnosticSource [4.0.4, 5.0)) ----

        // Sources have no version on this path
        public static bool OnSourceShouldListenTo<T>(T source)
            where T : ISource
            => ShouldListenTo(ActivityHandlersRegister.Handlers, source.Name ?? NullSourceName, version: null);

        // Legacy activities have no Source, so the name is passed in
        public static void OnLegacyActivityWithSourceStarted<T>(string sourceName, T activity)
            where T : IActivity
        {
            if (TryGetHandler(sourceName, out var sName, out var handler))
            {
                handler.LegacyActivityStarted(sName, activity);
            }
            else
            {
                Log.Debug("ActivityListenerHandler: There's no handler to process the ActivityStarted event. [Source={SourceName}]", sName);
            }
        }

        // Legacy activities have no Source, so the name is passed in
        public static void OnLegacyActivityWithSourceStopped<T>(string sourceName, T activity)
            where T : IActivity
        {
            if (TryGetHandler(sourceName, out var sName, out var handler))
            {
                handler.LegacyActivityStopped(sName, activity);
            }
            else
            {
                Log.Warning("ActivityListenerHandler: There's no handler to process the ActivityStopped event.  [Source={SourceName}]", sName);
            }
        }

        // ActivityListener path: a listener only claims the sources its own handler is the first match for, so each
        // source is handled by at most one listener (and none, for disabled sources).
        internal static bool ShouldHandlerListenTo(IActivityHandler[] handlers, IActivityHandler handler, string sourceName, string? version)
        {
            var sourceHandler = ActivityHandlersRegister.GetHandler(handlers, sourceName, version);
            if (ReferenceEquals(sourceHandler, handler))
            {
                Log.Debug("ActivityListenerHandler: {SourceName} will be handled by {Handler}.", sourceName, handler);
                ActivityHandlerCommon.RefreshDefaultIdType();
                return true;
            }

            // Every listener is asked about every source, so only one of them logs disabled sources
            if (sourceHandler is null && handler is DefaultActivityHandler)
            {
                Log.Information("ActivityListenerHandler: The .NET Tracer will not listen to {SourceName}.", sourceName);
            }

            return false;
        }

        // DiagnosticListener path. Sources with the same name always resolve to the same handler, so a repeated name
        // reuses the handler that's already registered.
        internal static bool ShouldListenTo(IActivityHandler[] handlers, string sName, string? version)
        {
            var handler = ActivityHandlersRegister.GetHandler(handlers, sName, version);
            if (handler is null)
            {
                Log.Information("ActivityListenerHandler: The .NET Tracer will not listen to {SourceName}.", sName);
                return false;
            }

            if (HandlerBySource.TryAdd(sName, handler))
            {
                Log.Debug("ActivityListenerHandler: {SourceName} will be handled by {Handler}.", sName, handler);
                ActivityHandlerCommon.RefreshDefaultIdType();
            }

            return true;
        }

        private static bool TryGetHandler(string? sourceName, out string sName, [NotNullWhen(true)] out IActivityHandler? handler)
        {
            sName = sourceName ?? NullSourceName;
            return HandlerBySource.TryGetValue(sName, out handler);
        }
    }
}
