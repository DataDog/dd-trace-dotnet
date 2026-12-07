// <copyright file="ExtendedEvaluationDetails.cs" company="Datadog">
// Unless explicitly stated otherwise all files in this repository are licensed under the Apache 2 License.
// This product includes software developed at Datadog (https://www.datadoghq.com/). Copyright 2017 Datadog, Inc.
// </copyright>

#nullable enable

using System;
using System.Collections.Generic;
using System.IO;
using System.Runtime.Serialization;
using System.Runtime.Serialization.Json;
using System.Text;

namespace Datadog.Trace.FeatureFlags;

#pragma warning disable SA1204 // The shared wire model and its codec stay together.
#pragma warning disable SA1402 // The shared wire model is linked into the standalone provider project.

/// <summary>
/// A bounded, versioned envelope carried in ordinary result metadata. It contains evaluator-owned
/// prerequisite results only; the OpenFeature hook supplies the invocation's Evaluation Context.
/// </summary>
[DataContract]
internal sealed class ExtendedEvaluationDetails
{
    internal const int CurrentVersion = 1;

    [DataMember(Name = "v", Order = 0)]
    public int Version { get; set; } = CurrentVersion;

    [DataMember(Name = "p", Order = 1)]
    public List<ParentEvaluationDetails> ParentEvaluations { get; set; } = [];
}

[DataContract]
internal sealed class ParentEvaluationDetails
{
    [DataMember(Name = "k", Order = 0)]
    public string FlagKey { get; set; } = string.Empty;

    [DataMember(Name = "v", Order = 1, EmitDefaultValue = false)]
    public object? Value { get; set; }

    [DataMember(Name = "t", Order = 2, EmitDefaultValue = false)]
    public string? ValueType { get; set; }

    [DataMember(Name = "vr", Order = 3, EmitDefaultValue = false)]
    public string? Variant { get; set; }

    [DataMember(Name = "r", Order = 4)]
    public string Reason { get; set; } = "UNKNOWN";

    [DataMember(Name = "ec", Order = 5, EmitDefaultValue = false)]
    public string? ErrorCode { get; set; }

    [DataMember(Name = "em", Order = 6, EmitDefaultValue = false)]
    public string? SanitizedErrorMessage { get; set; }

    [DataMember(Name = "a", Order = 7, EmitDefaultValue = false)]
    public string? AllocationKey { get; set; }

    [DataMember(Name = "tr", Order = 8, EmitDefaultValue = false)]
    public string? TargetingRuleKey { get; set; }

    [DataMember(Name = "s", Order = 9, EmitDefaultValue = false)]
    public double? SerialId { get; set; }

    [DataMember(Name = "l", Order = 10)]
    public bool DoLog { get; set; }

    [DataMember(Name = "p", Order = 11)]
    public bool IsPresentInAssignment { get; set; }

    [DataMember(Name = "c", Order = 12, EmitDefaultValue = false)]
    public bool? ExposureCacheHit { get; set; }

    [DataMember(Name = "f", Order = 13, EmitDefaultValue = false)]
    public RoutedEvaluationFeatures? Features { get; set; }
}

[DataContract]
internal sealed class RoutedEvaluationFeatures
{
    [DataMember(Name = "v", Order = 0)]
    public List<RoutedFeatureValue> Values { get; set; } = [];

    [DataMember(Name = "h", Order = 1, EmitDefaultValue = false)]
    public List<int>? PublicHook { get; set; }

    [DataMember(Name = "x", Order = 2, EmitDefaultValue = false)]
    public List<int>? ExposureEvent { get; set; }

    [DataMember(Name = "e", Order = 3, EmitDefaultValue = false)]
    public List<int>? EvaluationEvent { get; set; }
}

[DataContract]
internal sealed class RoutedFeatureValue
{
    [DataMember(Name = "k", Order = 0)]
    public string Key { get; set; } = string.Empty;

    [DataMember(Name = "v", Order = 1)]
    public object? Value { get; set; }
}

internal static class ExtendedEvaluationDetailsCodec
{
    private const int MaxBytes = 64 * 1_024;
    private const int MaxParents = 64;
    private static readonly Type[] KnownTypes =
    [
        typeof(Dictionary<string, object?>),
        typeof(object[]),
        typeof(RoutedFeatureValue),
    ];

    internal static string? Encode(ExtendedEvaluationDetails details)
    {
        if (details.Version != ExtendedEvaluationDetails.CurrentVersion
         || details.ParentEvaluations.Count == 0
         || details.ParentEvaluations.Count > MaxParents)
        {
            return null;
        }

        try
        {
            using var stream = new MemoryStream();
            Serializer().WriteObject(stream, details);
            if (stream.Length > MaxBytes)
            {
                return null;
            }

            return Encoding.UTF8.GetString(stream.ToArray());
        }
        catch
        {
            return null;
        }
    }

    internal static ExtendedEvaluationDetails? Decode(string? encoded)
    {
        if (encoded is null || Encoding.UTF8.GetByteCount(encoded) > MaxBytes)
        {
            return null;
        }

        try
        {
            using var stream = new MemoryStream(Encoding.UTF8.GetBytes(encoded));
            var details = Serializer().ReadObject(stream) as ExtendedEvaluationDetails;
            return details is { Version: ExtendedEvaluationDetails.CurrentVersion }
                && details.ParentEvaluations.Count <= MaxParents
                    ? details
                    : null;
        }
        catch
        {
            return null;
        }
    }

    internal static void UpdateExposureCacheVerdicts(
        IDictionary<string, string> metadata,
        IReadOnlyDictionary<string, bool> cacheHits)
    {
        if (!metadata.TryGetValue(FeatureFlagMetadataKeys.ExtendedEvaluationDetails, out var encoded)
         || Decode(encoded) is not { } details)
        {
            return;
        }

        var changed = false;
        foreach (var parent in details.ParentEvaluations)
        {
            if (parent.IsPresentInAssignment && cacheHits.TryGetValue(parent.FlagKey, out var cacheHit))
            {
                parent.ExposureCacheHit = cacheHit;
                changed = true;
            }
        }

        if (changed && Encode(details) is { } updated)
        {
            metadata[FeatureFlagMetadataKeys.ExtendedEvaluationDetails] = updated;
        }
    }

    private static DataContractJsonSerializer Serializer()
        => new(
            typeof(ExtendedEvaluationDetails),
            new DataContractJsonSerializerSettings
            {
                KnownTypes = KnownTypes,
                UseSimpleDictionaryFormat = true,
            });
}

#pragma warning restore SA1402
#pragma warning restore SA1204
