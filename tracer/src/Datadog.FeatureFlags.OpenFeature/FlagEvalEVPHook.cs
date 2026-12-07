// <copyright file="FlagEvalEVPHook.cs" company="Datadog">
// Unless explicitly stated otherwise all files in this repository are licensed under the Apache 2 License.
// This product includes software developed at Datadog (https://www.datadoghq.com/). Copyright 2017 Datadog, Inc.
// </copyright>

#nullable enable

using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using Datadog.Trace.FeatureFlags;
using Datadog.Trace.FeatureFlags.FlagEvaluation;
using OpenFeature;
using OpenFeature.Constant;
using OpenFeature.Model;

namespace Datadog.FeatureFlags.OpenFeature;

internal sealed class FlagEvalEVPHook : Hook
{
    // DateTimeOffset.MaxValue expressed as whole Unix milliseconds.
    private const double MaxUnixTimeMilliseconds = 253402300799999d;

    private readonly Func<bool> _canEnqueue;
    private readonly Action<string, string?, string?, string?, long, string?, IReadOnlyDictionary<string, object?>?, int> _enqueue;
    private readonly Func<bool> _canEnqueueWithFeatures;
    private readonly Action<string, string?, string?, string?, long, string?, IReadOnlyDictionary<string, object?>?, IReadOnlyDictionary<string, object?>?, int> _enqueueWithFeatures;
    private readonly Action _recordError;
    private readonly CaptureSnapshot _capture;

    internal FlagEvalEVPHook()
        : this(FeatureFlagsSdk.CanEnqueueEVP, FeatureFlagsSdk.EnqueueEVP, FeatureFlagsSdk.RecordEVPHookError, FlagEvaluationContextSnapshot.Capture, FeatureFlagsSdk.CanEnqueueEVPWithFeatures, FeatureFlagsSdk.EnqueueEVPWithFeatures)
    {
    }

    internal FlagEvalEVPHook(
        Func<bool> canEnqueue,
        Action<string, string?, string?, string?, long, string?, IReadOnlyDictionary<string, object?>?, int> enqueue,
        Action recordError,
        CaptureSnapshot capture,
        Func<bool> canEnqueueWithFeatures,
        Action<string, string?, string?, string?, long, string?, IReadOnlyDictionary<string, object?>?, IReadOnlyDictionary<string, object?>?, int> enqueueWithFeatures)
    {
        _canEnqueue = canEnqueue;
        _enqueue = enqueue;
        _canEnqueueWithFeatures = canEnqueueWithFeatures;
        _enqueueWithFeatures = enqueueWithFeatures;
        _recordError = recordError;
        _capture = capture;
    }

    internal delegate IReadOnlyDictionary<string, object?> CaptureSnapshot(EvaluationContext? context, out int omissionReasons);

    public override ValueTask FinallyAsync<T>(HookContext<T> context, FlagEvaluationDetails<T> details, IReadOnlyDictionary<string, object>? hints = null, CancellationToken cancellationToken = default)
    {
        try
        {
            if (!_canEnqueue())
            {
                return default;
            }

            var metadata = details.FlagMetadata;
            var consent = metadata?.GetBool(FeatureFlagMetadataKeys.ObserveFullEvaluationData) == true;
            var allocationKey = metadata?.GetString(FeatureFlagMetadataKeys.AllocationKey);
            var timestamp = metadata?.GetDouble(FeatureFlagMetadataKeys.EvaluationTimestampMs);
            // Missing metadata is possible when OpenFeature terminates before provider resolution.
            var evalTimeMs = timestamp is >= 0 and <= MaxUnixTimeMilliseconds && timestamp == Math.Truncate(timestamp.Value)
                                 ? (long)timestamp.Value
                                 : DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
            var errorCode = ToErrorCode(details.ErrorType);
            if (errorCode is null)
            {
                // Some evaluator failures carry descriptive messages that the provider does not
                // map to an enum. Use only their stable metadata code, never the message.
                errorCode = ToMetadataErrorCode(metadata?.GetString("errorCode"));
            }

            var targetingKey = context.EvaluationContext?.TargetingKey;
            IReadOnlyDictionary<string, object?>? attributes = null;
            var omissionReasons = 0;
            if (consent)
            {
                try
                {
                    attributes = _capture(context.EvaluationContext, out omissionReasons);
                }
                catch (Exception)
                {
                    omissionReasons = (int)ContextOmissionReason.SnapshotError;
                }
            }

            var flags = omissionReasons | (consent ? FlagEvaluationBridge.ObserveFullEvaluationData : 0);
            if (FeatureFlagsSdk.GetExtendedEvaluationDetails(metadata) is { } extended)
            {
                for (var i = 0; i < extended.ParentEvaluations.Count; i++)
                {
                    var parent = extended.ParentEvaluations[i];
                    Enqueue(
                        parent.FlagKey,
                        parent.Variant,
                        parent.AllocationKey,
                        targetingKey,
                        evalTimeMs,
                        ToMetadataErrorCode(parent.ErrorCode),
                        attributes,
                        FeatureFlagsSdk.GetRoutedFeatures(parent.Features, parent.Features?.EvaluationEvent),
                        flags);
                }
            }

            // OpenFeature uses an empty variant for SDK-generated errors that return the caller's
            // default. Preserve genuine empty variants from successful or provider-attributed results.
            var variant = metadata is null && details.ErrorType != ErrorType.None && details.Variant == string.Empty
                              ? null
                              : details.Variant;
            Enqueue(context.FlagKey, variant, allocationKey, targetingKey, evalTimeMs, errorCode, attributes, FeatureFlagsSdk.GetEvaluationFeatures(metadata), flags);
        }
        catch (Exception)
        {
            RecordError();
        }

        return default;
    }

    // Keep this allowlist aligned with FlagEvaluationPrivacy.ErrorCodeForOutput in Datadog.Trace.
    // The provider and tracer validate independently across their assembly boundary.
    private static string? ToMetadataErrorCode(string? code) => code switch
    {
        null or "" => null,
        "FLAG_NOT_FOUND" or "INVALID_CONTEXT" or "PARSE_ERROR" or "PROVIDER_FATAL" or
        "PROVIDER_NOT_READY" or "TARGETING_KEY_MISSING" or "TYPE_MISMATCH" or "GENERAL" => code,
        _ => "GENERAL",
    };

    private static string? ToErrorCode(ErrorType error) => error switch
    {
        ErrorType.None => null,
        ErrorType.FlagNotFound => "FLAG_NOT_FOUND",
        ErrorType.InvalidContext => "INVALID_CONTEXT",
        ErrorType.ParseError => "PARSE_ERROR",
        ErrorType.ProviderFatal => "PROVIDER_FATAL",
        ErrorType.ProviderNotReady => "PROVIDER_NOT_READY",
        ErrorType.TargetingKeyMissing => "TARGETING_KEY_MISSING",
        ErrorType.TypeMismatch => "TYPE_MISMATCH",
        _ => "GENERAL",
    };

    private void Enqueue(
        string flagKey,
        string? variant,
        string? allocationKey,
        string? targetingKey,
        long evalTimeMs,
        string? errorCode,
        IReadOnlyDictionary<string, object?>? attributes,
        IReadOnlyDictionary<string, object?>? features,
        int flags)
    {
        if (features is not null && _canEnqueueWithFeatures())
        {
            _enqueueWithFeatures(flagKey, variant, allocationKey, targetingKey, evalTimeMs, errorCode, attributes, features, flags);
        }
        else
        {
            _enqueue(flagKey, variant, allocationKey, targetingKey, evalTimeMs, errorCode, attributes, flags);
        }
    }

    private void RecordError()
    {
        try
        {
            _recordError();
        }
        catch (Exception)
        {
            // Telemetry failures must not change the customer's evaluation.
        }
    }
}
