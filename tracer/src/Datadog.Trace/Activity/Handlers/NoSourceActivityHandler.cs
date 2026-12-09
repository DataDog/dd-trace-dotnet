// <copyright file="NoSourceActivityHandler.cs" company="Datadog">
// Unless explicitly stated otherwise all files in this repository are licensed under the Apache 2 License.
// This product includes software developed at Datadog (https://www.datadoghq.com/). Copyright 2017 Datadog, Inc.
// </copyright>

#nullable enable

using Datadog.Trace.Activity.DuckTypes;

namespace Datadog.Trace.Activity.Handlers;

/// <summary>
/// Handles activities that weren't created by an ActivitySource, e.g. with <c>new Activity(...)</c>, which all share
/// the runtime's empty-named default source. Integrations that create these (e.g. Quartz v3) can only be identified
/// by operation name, so this forwards each activity to the matching <see cref="IActivityHandlerWithOperationName"/>,
/// or to the default handler otherwise.
/// </summary>
internal sealed class NoSourceActivityHandler : IActivityHandler
{
    // The DiagnosticListener path uses this placeholder for listeners with a null name
    private const string NullSourceName = "(null)";

    private static readonly DefaultActivityHandler DefaultHandler = new();

    public bool SampleActivities => true;

    public bool HandlesActivityStopped => true;

    public bool ShouldListenTo(string sourceName, string? version)
        => sourceName.Length == 0 || sourceName == NullSourceName;

    public void ActivityStarted<T>(string sourceName, T activity)
        where T : IActivity5
        => GetHandler(activity.OperationName).ActivityStarted(sourceName, activity);

    public void LegacyActivityStarted<T>(string sourceName, T activity)
        where T : IActivity
        => GetHandler(activity.OperationName).LegacyActivityStarted(sourceName, activity);

    public void ActivityStopped<T>(string sourceName, T activity, in ActivityStatus status)
        where T : IActivity5
        => GetHandler(activity.OperationName).ActivityStopped(sourceName, activity, in status);

    public void LegacyActivityStopped<T>(string sourceName, T activity)
        where T : IActivity
        => GetHandler(activity.OperationName).LegacyActivityStopped(sourceName, activity);

    private static IActivityHandler GetHandler(string? operationName)
    {
        if (operationName is { Length: > 0 })
        {
            foreach (var handler in ActivityHandlersRegister.Handlers)
            {
                if (handler is IActivityHandlerWithOperationName operationNameHandler
                 && operationNameHandler.ShouldListenToOperationName(operationName))
                {
                    return handler;
                }
            }
        }

        return DefaultHandler;
    }
}
