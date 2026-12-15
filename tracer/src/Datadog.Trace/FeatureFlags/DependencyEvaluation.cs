// <copyright file="DependencyEvaluation.cs" company="Datadog">
// Unless explicitly stated otherwise all files in this repository are licensed under the Apache 2 License.
// This product includes software developed at Datadog (https://www.datadoghq.com/). Copyright 2017 Datadog, Inc.
// </copyright>

#nullable enable

using System;
using System.Collections.Generic;
using Datadog.Trace.Vendors.Newtonsoft.Json.Linq;

namespace Datadog.Trace.FeatureFlags;

internal sealed class DependencyEvaluation(Evaluation evaluation)
{
    public Evaluation Evaluation { get; } = evaluation;

    public static DependencyEvaluation Snapshot(Evaluation evaluation)
    {
        try
        {
            var metadata = evaluation.FlagMetadata is null ? null : new Dictionary<string, string>(evaluation.FlagMetadata);
            var remainingNodes = 2_048;
            var detached = new Evaluation(
                evaluation.FlagKey,
                DetachValue(evaluation.Value, 0, ref remainingNodes),
                evaluation.Reason,
                evaluation.Variant,
                evaluation.Error,
                metadata);
            return new DependencyEvaluation(detached);
        }
        catch
        {
            // Detachment is best effort. Retain the dependency result without potentially unsafe
            // values so instrumentation cannot affect flag resolution.
            var metadata = new Dictionary<string, string>();
            CopyMetadata(FeatureFlagMetadataKeys.ObserveFullEvaluationData);
            CopyMetadata(FeatureFlagsEvaluator.MetadataAllocationKey);
            CopyMetadata(FeatureFlagsEvaluator.MetadataErrorCode);
            var detached = new Evaluation(
                evaluation.FlagKey,
                null,
                evaluation.Reason,
                evaluation.Variant,
                evaluation.Error,
                metadata);
            return new DependencyEvaluation(detached);

            void CopyMetadata(string key)
            {
                try
                {
                    if (evaluation.FlagMetadata?.TryGetValue(key, out var value) == true)
                    {
                        metadata[key] = value;
                    }
                }
                catch
                {
                    // The minimal fallback must remain non-throwing even if a future evaluation
                    // implementation supplies custom metadata.
                }
            }
        }
    }

    private static object? DetachValue(object? value, int depth, ref int remainingNodes)
    {
        if (remainingNodes-- <= 0 || depth >= 16)
        {
            throw new InvalidOperationException("The dependency evaluation value exceeds the detachment limits.");
        }

        return value switch
        {
            null or string or bool or byte or sbyte or short or ushort or int or uint or long or ulong or float or double or decimal => value,
            Dictionary<string, object?> dictionary => DetachDictionary(dictionary, depth, ref remainingNodes),
            object?[] array => DetachArray(array, depth, ref remainingNodes),
            JValue token => DetachValue(token.Value, depth + 1, ref remainingNodes),
            JObject token => DetachObject(token, depth, ref remainingNodes),
            JArray token => DetachArray(token, depth, ref remainingNodes),
            _ => null,
        };
    }

    private static Dictionary<string, object?> DetachObject(JObject value, int depth, ref int remainingNodes)
    {
        if (value.Count > 128)
        {
            throw new InvalidOperationException("The dependency evaluation value exceeds the detachment limits.");
        }

        var detached = new Dictionary<string, object?>();
        foreach (var property in value.Properties())
        {
            if (property.Name.Length > 2_048)
            {
                throw new InvalidOperationException("The dependency evaluation value exceeds the detachment limits.");
            }

            detached[property.Name] = DetachValue(property.Value, depth + 1, ref remainingNodes);
        }

        return detached;
    }

    private static Dictionary<string, object?> DetachDictionary(Dictionary<string, object?> value, int depth, ref int remainingNodes)
    {
        if (value.Count > 128)
        {
            throw new InvalidOperationException("The dependency evaluation value exceeds the detachment limits.");
        }

        var detached = new Dictionary<string, object?>();
        foreach (var property in value)
        {
            if (property.Key.Length > 2_048)
            {
                throw new InvalidOperationException("The dependency evaluation value exceeds the detachment limits.");
            }

            detached[property.Key] = DetachValue(property.Value, depth + 1, ref remainingNodes);
        }

        return detached;
    }

    private static object?[] DetachArray(JArray value, int depth, ref int remainingNodes)
    {
        if (value.Count > 128)
        {
            throw new InvalidOperationException("The dependency evaluation value exceeds the detachment limits.");
        }

        var detached = new object?[value.Count];
        for (var i = 0; i < value.Count; i++)
        {
            detached[i] = DetachValue(value[i], depth + 1, ref remainingNodes);
        }

        return detached;
    }

    private static object?[] DetachArray(object?[] value, int depth, ref int remainingNodes)
    {
        if (value.Length > 128)
        {
            throw new InvalidOperationException("The dependency evaluation value exceeds the detachment limits.");
        }

        var detached = new object?[value.Length];
        for (var i = 0; i < value.Length; i++)
        {
            detached[i] = DetachValue(value[i], depth + 1, ref remainingNodes);
        }

        return detached;
    }
}
