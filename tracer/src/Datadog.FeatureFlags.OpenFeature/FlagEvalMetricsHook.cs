// <copyright file="FlagEvalMetricsHook.cs" company="Datadog">
// Unless explicitly stated otherwise all files in this repository are licensed under the Apache 2 License.
// This product includes software developed at Datadog (https://www.datadoghq.com/). Copyright 2017 Datadog, Inc.
// </copyright>

#nullable enable

#if NET6_0_OR_GREATER
using System;
using System.Collections.Generic;
using System.Globalization;
using System.Threading;
using System.Threading.Tasks;
using OpenFeature;
using OpenFeature.Constant;
using OpenFeature.Model;

namespace Datadog.FeatureFlags.OpenFeature;

/// <summary>
/// OpenFeature hook that records flag evaluation metrics.
/// Records prerequisite metrics during provider resolution and root metrics in Finally,
/// including root type conversion errors that happen after evaluate() returns.
/// </summary>
internal sealed class FlagEvalMetricsHook : Hook, IDisposable
{
    private readonly FlagEvalMetrics _metrics;

    /// <summary>
    /// Initializes a new instance of the <see cref="FlagEvalMetricsHook"/> class.
    /// </summary>
    public FlagEvalMetricsHook()
    {
        _metrics = new FlagEvalMetrics();
    }

    /// <inheritdoc/>
    public override ValueTask FinallyAsync<T>(
        HookContext<T> context,
        FlagEvaluationDetails<T> details,
        IReadOnlyDictionary<string, object>? hints = null,
        CancellationToken cancellationToken = default)
    {
        try
        {
            var flagKey = context.FlagKey;
            var variant = details.Variant ?? string.Empty;

            var reason = ToTelemetryReason(details.Reason);

            // Extract error type if present
            string? errorType = null;
            if (details.ErrorType != ErrorType.None)
            {
                errorType = ErrorTypeToString(details.ErrorType);
            }

            // Extract allocation key from metadata if present
            var allocationKey = details.FlagMetadata?.GetString(FlagEvalMetrics.MetadataAllocationKey);

            _metrics.Record(flagKey, variant, reason, errorType, allocationKey);
        }
        catch (Exception)
        {
            // Metrics recording should never break flag evaluation.
        }

        return default;
    }

    internal void RecordDependencies(ImmutableMetadata? metadata)
    {
        if (FeatureFlagsSdk.GetResult(metadata)?.DependencyEvaluations is { } dependencies)
        {
            for (var i = 0; i < dependencies.Count; i++)
            {
                try
                {
                    var dependency = dependencies[i];
                    _metrics.Record(
                        dependency.FlagKey,
                        dependency.Variant,
                        ToTelemetryReason((Datadog.Trace.FeatureFlags.EvaluationReason)dependency.Reason),
                        ErrorCodeToString(dependency.ErrorCode),
                        dependency.AllocationKey);
                }
                catch (Exception)
                {
                    // A malformed dependency record must not suppress later dependencies or the root.
                }
            }
        }
    }

    /// <inheritdoc/>
    public void Dispose()
    {
        _metrics.Dispose();
    }

    // OpenFeature reasons are canonical uppercase strings, while the Datadog telemetry
    // convention uses lower_snake_case tags. Cache the standard mappings on this hot path.
    private static string ToTelemetryReason(string? reason) => reason switch
    {
        null or "" => "unknown",
        Reason.TargetingMatch => "targeting_match",
        Reason.Split => "split",
        Reason.Disabled => "disabled",
        Reason.Default => "default",
        Reason.Static => "static",
        Reason.Cached => "cached",
        Reason.Unknown => "unknown",
        Reason.Error => "error",
        _ => reason.ToLower(CultureInfo.InvariantCulture)
    };

    private static string ToTelemetryReason(Datadog.Trace.FeatureFlags.EvaluationReason reason) => reason switch
    {
        Datadog.Trace.FeatureFlags.EvaluationReason.TargetingMatch => "targeting_match",
        Datadog.Trace.FeatureFlags.EvaluationReason.Split => "split",
        Datadog.Trace.FeatureFlags.EvaluationReason.Disabled => "disabled",
        Datadog.Trace.FeatureFlags.EvaluationReason.Default => "default",
        Datadog.Trace.FeatureFlags.EvaluationReason.Static => "static",
        Datadog.Trace.FeatureFlags.EvaluationReason.Cached => "cached",
        Datadog.Trace.FeatureFlags.EvaluationReason.Error => "error",
        _ => "unknown",
    };

    private static string? ErrorCodeToString(string? errorCode) => errorCode switch
    {
        null or "" => null,
        "PROVIDER_NOT_READY" => "provider_not_ready",
        "FLAG_NOT_FOUND" => "flag_not_found",
        "PARSE_ERROR" => "parse_error",
        "TYPE_MISMATCH" => "type_mismatch",
        "TARGETING_KEY_MISSING" => "targeting_key_missing",
        "INVALID_CONTEXT" => "invalid_context",
        "PROVIDER_FATAL" => "provider_fatal",
        _ => "general",
    };

    private static string ErrorTypeToString(ErrorType errorType)
    {
        return errorType switch
        {
            ErrorType.ProviderNotReady => "provider_not_ready",
            ErrorType.FlagNotFound => "flag_not_found",
            ErrorType.ParseError => "parse_error",
            ErrorType.TypeMismatch => "type_mismatch",
            ErrorType.TargetingKeyMissing => "targeting_key_missing",
            ErrorType.InvalidContext => "invalid_context",
            ErrorType.ProviderFatal => "provider_fatal",
            ErrorType.General => "general",
            _ => "general"
        };
    }
}
#endif
