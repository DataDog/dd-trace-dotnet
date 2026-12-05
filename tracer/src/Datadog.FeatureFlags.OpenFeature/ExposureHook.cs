// <copyright file="ExposureHook.cs" company="Datadog">
// Unless explicitly stated otherwise all files in this repository are licensed under the Apache 2 License.
// This product includes software developed at Datadog (https://www.datadoghq.com/). Copyright 2017 Datadog, Inc.
// </copyright>

#nullable enable

using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using Datadog.Trace.FeatureFlags;
using Microsoft.Extensions.Logging;
using OpenFeature;
using OpenFeature.Constant;
using OpenFeature.Model;

namespace Datadog.FeatureFlags.OpenFeature;

/// <summary>
/// An OpenFeature hook that hands each completed flag evaluation to a callback, with the Datadog
/// exposure decision, so an application can record exposures in its own data store.
/// <para>
/// This hook is the supported way to get the exposure decision; the <c>__dd_</c> metadata keys other
/// than <c>__dd_feature.&lt;key&gt;</c> are internal. Register it with
/// <c>OpenFeature.Api.Instance.AddHooks</c> or on a client. Only an API hook also gets evaluations
/// from the experimental synchronous methods.
/// The callback runs for every evaluation, including errors and repeats; use
/// <see cref="ExposureEvaluation.ShouldSend"/> to keep new or changed exposures. When the provider is
/// registered directly and you evaluate through a client, these are the exposures sent to Datadog while
/// <c>DD_FEATURE_FLAGS_EXPOSURES_DATADOG_LOGGING_ENABLED</c> is on, and the same decision with it
/// off. Inside <c>MultiProvider</c>, the exposure is recorded before the client's <c>after</c> hooks,
/// so an evaluation that one of them fails can still be sent.
/// When a successful requested flag depends on other flags, the callback first receives each dependency
/// that selected an exposure-eligible allocation, followed by the requested flag. Dependency callbacks
/// identify the dependency's flag, allocation, and features, but carry the context used to evaluate the
/// requested flag. Failed dependencies and dependencies without an exposure candidate do not produce a
/// callback, and a failed requested graph produces no dependency callbacks.
/// </para>
/// </summary>
public sealed class ExposureHook : Hook
{
    private readonly Action<ExposureEvaluation> _onEvaluation;
    private readonly ILogger? _logger;
    private int _callbackFailed;

    /// <summary> Initializes a new instance of the <see cref="ExposureHook"/> class. </summary>
    /// <param name="onEvaluation">Called for every completed evaluation, on the evaluation thread.</param>
    /// <param name="logger">
    /// Receives a warning for the first callback exception and debug entries for later ones. Without
    /// a logger, only the first goes to <see cref="System.Diagnostics.Trace"/>. They never affect the evaluation.
    /// </param>
    public ExposureHook(Action<ExposureEvaluation> onEvaluation, ILogger? logger = null)
    {
        _onEvaluation = onEvaluation ?? throw new ArgumentNullException(nameof(onEvaluation));
        _logger = logger;
        FeatureFlagsSdk.OnExposureHookCreated();
    }

    /// <inheritdoc/>
    public override ValueTask FinallyAsync<T>(
        HookContext<T> context,
        FlagEvaluationDetails<T> details,
        IReadOnlyDictionary<string, object>? hints = null,
        CancellationToken cancellationToken = default)
    {
        var result = FeatureFlagsSdk.GetResult(details.FlagMetadata);
        var evaluationContext = result?.EvaluatedContext ?? context.EvaluationContext;
        if (details.ErrorType == ErrorType.None
         && result is not null
         && Volatile.Read(ref result.ExposureCommitCompleted) != 0
         && result.DependencyEvaluations is { } dependencies)
        {
            for (var i = 0; i < dependencies.Count; i++)
            {
                if (dependencies[i].Exposure is { } exposure)
                {
                    Invoke(new ExposureEvaluation(exposure, evaluationContext));
                }
            }
        }

        // Report the requested flag as well as any committed dependency candidates.
        Invoke(
            new ExposureEvaluation(
                details.ErrorType == ErrorType.None,
                details.FlagKey,
                details.Variant,
                details.FlagMetadata?.GetString(FeatureFlagMetadataKeys.AllocationKey),
                evaluationContext?.TargetingKey,
                evaluationContext,
                details.FlagMetadata,
                result));

        return default;
    }

    private void Invoke(ExposureEvaluation evaluation)
    {
        try
        {
            _onEvaluation(evaluation);
        }
        catch (Exception ex)
        {
            // The callback is application code; it must never affect the evaluation.
            if (Interlocked.Exchange(ref _callbackFailed, 1) == 0)
            {
                if (_logger is not null)
                {
                    _logger.LogWarning(ex, "Exposure callback failed; later failures are logged at debug level");
                }
                else
                {
                    System.Diagnostics.Trace.TraceWarning($"Exposure callback failed; later failures are not logged without an ILogger: {ex}");
                }
            }
            else
            {
                // Without a logger, skip: formatting every exception would slow each evaluation.
                _logger?.LogDebug(ex, "Exposure callback failed");
            }
        }
    }
}
