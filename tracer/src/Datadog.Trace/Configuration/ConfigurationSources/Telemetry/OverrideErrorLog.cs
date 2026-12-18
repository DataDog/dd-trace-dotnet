// <copyright file="OverrideErrorLog.cs" company="Datadog">
// Unless explicitly stated otherwise all files in this repository are licensed under the Apache 2 License.
// This product includes software developed at Datadog (https://www.datadoghq.com/). Copyright 2017 Datadog, Inc.
// </copyright>

#nullable enable

using System;
using System.Collections.Generic;
using System.Diagnostics.CodeAnalysis;
using System.Linq;
using System.Threading;
using Datadog.Trace.Logging;
using Datadog.Trace.Telemetry;

namespace Datadog.Trace.Configuration.ConfigurationSources.Telemetry;

/// <summary>
/// Records cases where configuration was overridden by startup telemetry,
/// so they can be written once the tracer has been fully initialized
/// </summary>
internal sealed class OverrideErrorLog : IConfigurationOverrideHandler
{
    private readonly object _lock = new();
    private List<Action<IDatadogLogger, IMetricsTelemetryCollector>>? _actions;

    public static OverrideErrorLog Instance { get; } = new();

    /// <summary>
    /// Enqueue an action to be executed
    /// </summary>
    public void EnqueueAction(Action<IDatadogLogger, IMetricsTelemetryCollector> action)
    {
        lock (_lock)
        {
            _actions ??= new();
            _actions.Add(action);
        }
    }

    public void ProcessAndClearActions(IDatadogLogger log, IMetricsTelemetryCollector metrics)
    {
        List<Action<IDatadogLogger, IMetricsTelemetryCollector>>? actions;

        lock (_lock)
        {
            actions = _actions;
            _actions = null;
        }

        if (actions is not null)
        {
            foreach (var logAction in actions)
            {
                logAction(log, metrics);
            }
        }
    }

    public OverrideErrorLog Clone()
    {
        var clone = new OverrideErrorLog();
        lock (_lock)
        {
            clone._actions = _actions?.ToList();
        }

        return clone;
    }

    public void LogDuplicateConfiguration(string datadogKey, string otelKey)
    {
        EnqueueAction(
            (log, metrics) =>
            {
                log.Warning(
                    "Both Datadog configuration {DatadogConfiguration} and OpenTelemetry configuration {OpenTelemetryConfiguration} are set. The Datadog configuration will be used.",
                    datadogKey,
                    otelKey);
                OpenTelemetryHelpers.GetConfigurationMetricTags(otelKey, out var openTelemetryConfig, out var datadogConfig);
                metrics.RecordCountOpenTelemetryConfigHiddenByDatadogConfig(datadogConfig, openTelemetryConfig);
            });
    }

    public void LogInvalidConfiguration(string otelKey)
    {
        EnqueueAction(
            (log, metrics) =>
            {
                log.Warning("OpenTelemetry configuration {OpenTelemetryConfiguration} is invalid.", otelKey);
                OpenTelemetryHelpers.GetConfigurationMetricTags(otelKey, out var openTelemetryConfig, out var datadogConfig);
                metrics.RecordCountOpenTelemetryConfigInvalid(datadogConfig, openTelemetryConfig);
            });
    }

    public void LogInvalidConfiguration(string otelKey, string problems)
    {
        EnqueueAction(
            (log, metrics) =>
            {
                log.Warning("Invalid {OpenTelemetryConfiguration}, the entire value is discarded: {Problems}", otelKey, problems);
                OpenTelemetryHelpers.GetConfigurationMetricTags(otelKey, out var openTelemetryConfig, out var datadogConfig);
                metrics.RecordCountOpenTelemetryConfigInvalid(datadogConfig, openTelemetryConfig);
            });
    }

    /// <summary>
    /// Creates a handler that behaves like this log, except that an invalid OpenTelemetry value
    /// is reported with the problem description that <paramref name="getProblems"/> returns for the invalid value (when not null)
    /// </summary>
    public IConfigurationOverrideHandler WithInvalidConfigurationProblems(Func<object?, string?> getProblems)
        => new ProblemsOverrideHandler(this, getProblems);

    public void LogUnsupportedConfiguration(string otelKey, string otelValue, string replacementValue)
    {
        EnqueueAction(
            (log, _) =>
            {
                log.Warning(
                    "OpenTelemetry configuration {OpenTelemetryConfiguration}={OpenTelemetryValue} is not supported. {ModifiedValue} will be used instead.",
                    otelKey,
                    otelValue,
                    replacementValue);
            });
    }

    public void LogUnsupportedValues(string otelKey, string[] unsupportedValues)
    {
        EnqueueAction(
            (log, metrics) =>
            {
                log.Warning(
                    "OpenTelemetry configuration {OpenTelemetryConfiguration} contains unsupported values '{UnsupportedValues}', which will be ignored.",
                    otelKey,
                    string.Join(',', unsupportedValues));
                OpenTelemetryHelpers.GetConfigurationMetricTags(otelKey, out var openTelemetryConfig, out var datadogConfig);
                metrics.RecordCountOpenTelemetryConfigInvalid(datadogConfig, openTelemetryConfig);
            });
    }

    bool IConfigurationOverrideHandler.TryHandleOverrides<T>(
        string datadogKey,
        ConfigurationResult<T> datadogConfigResult,
        string otelKey,
        ConfigurationResult<T> otelConfigResult,
        [NotNullWhen(true)] out T? value)
        where T : default
        => TryHandleOverrides(datadogKey, datadogConfigResult, otelKey, otelConfigResult, getInvalidProblems: null, out value);

    private bool TryHandleOverrides<T>(
        string datadogKey,
        ConfigurationResult<T> datadogConfigResult,
        string otelKey,
        ConfigurationResult<T> otelConfigResult,
        Func<object?, string?>? getInvalidProblems,
        [NotNullWhen(true)] out T? value)
    {
        if (datadogConfigResult.IsPresent && otelConfigResult.IsPresent)
        {
            LogDuplicateConfiguration(datadogKey, otelKey);
        }
        else if (otelConfigResult is { IsPresent: true } config)
        {
            if (config is { Result: { } openTelemetryValue, IsValid: true })
            {
                {
                    value = openTelemetryValue;
                    return true;
                }
            }

            var invalidProblems = getInvalidProblems?.Invoke(config.Result);
            if (invalidProblems is null)
            {
                LogInvalidConfiguration(otelKey);
            }
            else
            {
                LogInvalidConfiguration(otelKey, invalidProblems);
            }
        }

        value = default;
        return false;
    }

    private sealed class ProblemsOverrideHandler : IConfigurationOverrideHandler
    {
        private readonly OverrideErrorLog _errorLog;
        private readonly Func<object?, string?> _getProblems;

        public ProblemsOverrideHandler(OverrideErrorLog errorLog, Func<object?, string?> getProblems)
        {
            _errorLog = errorLog;
            _getProblems = getProblems;
        }

        public bool TryHandleOverrides<T>(
            string datadogKey,
            ConfigurationResult<T> datadogConfigResult,
            string otelKey,
            ConfigurationResult<T> otelConfigResult,
            [NotNullWhen(true)] out T? value)
            => _errorLog.TryHandleOverrides(datadogKey, datadogConfigResult, otelKey, otelConfigResult, _getProblems, out value);
    }
}
