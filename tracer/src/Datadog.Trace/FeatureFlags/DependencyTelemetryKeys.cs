// <copyright file="DependencyTelemetryKeys.cs" company="Datadog">
// Unless explicitly stated otherwise all files in this repository are licensed under the Apache 2 License.
// This product includes software developed at Datadog (https://www.datadoghq.com/). Copyright 2017 Datadog, Inc.
// </copyright>

#nullable enable

namespace Datadog.Trace.FeatureFlags
{
    // Private profiler-boundary field names shared by the tracer and OpenFeature provider.
    internal static class DependencyTelemetryKeys
    {
        internal const string FlagKey = "flagKey";
        internal const string Variant = "variant";
        internal const string Reason = "reason";
        internal const string ErrorCode = "errorCode";
        internal const string ErrorMessage = "errorMessage";
        internal const string AllocationKey = "allocationKey";
        internal const string EvaluationTimeMs = "evaluationTimeMs";
        internal const string ObserveFullEvaluationData = "observeFullEvaluationData";
        internal const string TargetingKey = "targetingKey";
        internal const string FlagMetadata = "flagMetadata";
        internal const string ExposureEligible = "exposureEligible";
        internal const string SerialId = "serialId";
        internal const string ExposureCommitted = "exposureCommitted";
        internal const string ExposureCacheHit = "exposureCacheHit";
    }
}
