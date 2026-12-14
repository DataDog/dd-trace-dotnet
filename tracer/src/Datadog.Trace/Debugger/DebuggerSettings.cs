// <copyright file="DebuggerSettings.cs" company="Datadog">
// Unless explicitly stated otherwise all files in this repository are licensed under the Apache 2 License.
// This product includes software developed at Datadog (https://www.datadoghq.com/). Copyright 2017 Datadog, Inc.
// </copyright>

#nullable enable

using System;
using System.Collections.Generic;
using System.Linq;
using Datadog.Trace.Configuration;
using Datadog.Trace.Configuration.Telemetry;
using Datadog.Trace.Debugger.Configurations;
using Datadog.Trace.Telemetry;
using Datadog.Trace.Util;

namespace Datadog.Trace.Debugger
{
    internal sealed record DebuggerSettings
    {
        public const string DebuggerMetricPrefix = "dynamic.instrumentation.metric.probe";
        public const int DefaultMaxDepthToSerialize = 3;
        public const int DefaultMaxSerializationTimeInMilliseconds = 200;
        public const int DefaultMaxEvaluationTimeInMilliseconds = 50;
        public const int DefaultMaxNumberOfItemsInCollectionToCopy = 100;
        public const int DefaultMaxNumberOfFieldsToCopy = 20;
        public const int DefaultMaxStringLength = 255;
        public const int DefaultMaxProbesPerType = 0;

        private const int MinAllowedEvaluationTimeInMilliseconds = 10;
        private const int MaxAllowedEvaluationTimeInMilliseconds = 1000;
        private const int DefaultUploadBatchSize = 100;
        public const int DefaultSymbolBatchSizeInBytes = 1 * 1024 * 1024; // 1 MB
        private const int DefaultDiagnosticsIntervalSeconds = 60 * 60; // 1 hour
        private const int DefaultUploadFlushIntervalMilliseconds = 0;
        private const double MaxUploadIntervalSeconds = int.MaxValue / 1000.0;
        public const int DefaultCodeOriginExitSpanFrames = 8;

        public DebuggerSettings(IConfigurationSource? source, IConfigurationTelemetry telemetry)
        {
            source ??= NullConfigurationSource.Instance;
            var config = new ConfigurationBuilder(source, telemetry);

            var diEnabledResult = config.WithKeys(ConfigurationKeys.Debugger.DynamicInstrumentationEnabled).AsBoolResult();
            DynamicInstrumentationEnabled = diEnabledResult.WithDefault(false);
            DynamicInstrumentationCanBeEnabled = diEnabledResult.ConfigurationResult is not { IsValid: true, Result: false };

            SymbolDatabaseUploadEnabled = config.WithKeys(ConfigurationKeys.Debugger.SymbolDatabaseUploadEnabled).AsBool(true);

            MaximumDepthOfMembersToCopy = config
                                         .WithKeys(ConfigurationKeys.Debugger.MaxDepthToSerialize)
                                         .AsInt32(DefaultMaxDepthToSerialize, maxDepth => maxDepth > 0)
                                         .Value;

            MaxSerializationTimeInMilliseconds = config
                                                .WithKeys(ConfigurationKeys.Debugger.MaxTimeToSerialize)
                                                .AsInt32(
                                                     DefaultMaxSerializationTimeInMilliseconds,
                                                     serializationTimeThreshold => serializationTimeThreshold > 0)
                                                .Value;

            MaxEvaluationTimeInMilliseconds = config
                                             .WithKeys(ConfigurationKeys.Debugger.EvaluationTimeoutMs)
                                             .AsInt32(
                                                  DefaultMaxEvaluationTimeInMilliseconds,
                                                  evaluationTimeThreshold => evaluationTimeThreshold is >= MinAllowedEvaluationTimeInMilliseconds and <= MaxAllowedEvaluationTimeInMilliseconds)
                                             .Value;

            UploadBatchSize = config
                             .WithKeys(ConfigurationKeys.Debugger.UploadBatchSize)
                             .AsInt32(DefaultUploadBatchSize, batchSize => batchSize > 0)
                             .Value;

            SymbolDatabaseBatchSizeInBytes = config
                                         .WithKeys(ConfigurationKeys.Debugger.SymbolDatabaseBatchSizeInBytes)
                                         .AsInt32(DefaultSymbolBatchSizeInBytes, batchSize => batchSize > 0)
                                         .Value;

            MaxProbesPerType = config
                              .WithKeys(ConfigurationKeys.Debugger.InternalDynamicInstrumentationMaxProbesPerType)
                              .AsInt32(DefaultMaxProbesPerType, maxProbes => maxProbes >= 0)
                              .Value;

            var thirdPartyIncludes = config
                                    .WithKeys(ConfigurationKeys.Debugger.ThirdPartyDetectionIncludes)
                                    .AsString()?
                                    .Split(Separators.Comma, StringSplitOptions.RemoveEmptyEntries) ??
                                     Enumerable.Empty<string>();

            ThirdPartyDetectionIncludes = thirdPartyIncludes.ToImmutableHashSet(StringComparer.OrdinalIgnoreCase);

            var thirdPartyExcludes = config
                                    .WithKeys(ConfigurationKeys.Debugger.ThirdPartyDetectionExcludes)
                                    .AsString()?
                                    .Split(Separators.Comma, StringSplitOptions.RemoveEmptyEntries) ??
                                     Enumerable.Empty<string>();

            ThirdPartyDetectionExcludes = thirdPartyExcludes.ToImmutableHashSet(StringComparer.OrdinalIgnoreCase);

            var symDb3rdPartyIncludeLibraries = config
                                               .WithKeys(ConfigurationKeys.Debugger.SymDbThirdPartyDetectionIncludes)
                                               .AsString()?
                                               .Split(Separators.Comma, StringSplitOptions.RemoveEmptyEntries) ??
                                                Enumerable.Empty<string>();

            SymDbThirdPartyDetectionIncludes = new HashSet<string>([.. symDb3rdPartyIncludeLibraries, .. ThirdPartyDetectionIncludes]).ToImmutableHashSet();

            var symDb3rdPartyExcludeLibraries = config
                                               .WithKeys(ConfigurationKeys.Debugger.SymDbThirdPartyDetectionExcludes)
                                               .AsString()?
                                               .Split(Separators.Comma, StringSplitOptions.RemoveEmptyEntries) ??
                                                Enumerable.Empty<string>();

            SymDbThirdPartyDetectionExcludes = new HashSet<string>([.. symDb3rdPartyExcludeLibraries, .. ThirdPartyDetectionExcludes]).ToImmutableHashSet();

            DiagnosticsIntervalSeconds = config
                                        .WithKeys(ConfigurationKeys.Debugger.DiagnosticsInterval)
                                        .AsInt32(DefaultDiagnosticsIntervalSeconds, interval => interval > 0)
                                        .Value;

            var uploadIntervalSeconds = config
                                       .WithKeys(ConfigurationKeys.Debugger.UploadIntervalSeconds)
                                       .AsDouble(seconds => seconds is >= 0 and <= MaxUploadIntervalSeconds);

            if (uploadIntervalSeconds is { } intervalSeconds)
            {
                // 0 keeps its "dynamic" meaning; any other value is at least 1 ms so a tiny interval is not read as dynamic
                UploadFlushIntervalMilliseconds = intervalSeconds == 0
                                                      ? 0
                                                      : Math.Max(1, (int)Math.Round(intervalSeconds * 1000, MidpointRounding.AwayFromZero));
                telemetry.Record(ConfigurationKeys.Debugger.UploadFlushInterval, UploadFlushIntervalMilliseconds, ConfigurationOrigins.Calculated);
            }
            else
            {
                UploadFlushIntervalMilliseconds = config
                                                 .WithKeys(ConfigurationKeys.Debugger.UploadFlushInterval)
                                                 .AsInt32(DefaultUploadFlushIntervalMilliseconds, flushInterval => flushInterval >= 0)
                                                 .Value;
            }

            var redactedIdentifiers = config
                                 .WithKeys(ConfigurationKeys.Debugger.RedactedIdentifiers)
                                 .AsString()?
                                 .Split(Separators.Comma, StringSplitOptions.RemoveEmptyEntries) ??
                                  Enumerable.Empty<string>();

            RedactedIdentifiers = new HashSet<string>(redactedIdentifiers, StringComparer.OrdinalIgnoreCase);

            RedactedExcludedIdentifiers = new HashSet<string>(
                (config
                .WithKeys(ConfigurationKeys.Debugger.RedactedExcludedIdentifiers)
                .AsString()?
                .Split([','], StringSplitOptions.RemoveEmptyEntries) ??
                 Enumerable.Empty<string>())
               .Union(
                    config
                       .WithKeys(ConfigurationKeys.Debugger.RedactionExcludedIdentifiers)
                       .AsString()?
                       .Split([','], StringSplitOptions.RemoveEmptyEntries) ??
                    Enumerable.Empty<string>()),
                StringComparer.OrdinalIgnoreCase);

            var redactedTypes = config
                                     .WithKeys(ConfigurationKeys.Debugger.RedactedTypes)
                                     .AsString()?
                                     .Split(Separators.Comma, StringSplitOptions.RemoveEmptyEntries) ??
                                      Enumerable.Empty<string>();

            RedactedTypes = new HashSet<string>(redactedTypes, StringComparer.OrdinalIgnoreCase);

            var coEnabledResult = config.WithKeys(ConfigurationKeys.Debugger.CodeOriginForSpansEnabled).AsBoolResult();
            CodeOriginForSpansCanBeEnabled = coEnabledResult.ConfigurationResult is not { IsValid: true, Result: false };
            CodeOriginForSpansEnabled = CodeOriginForSpansCanBeEnabled && (coEnabledResult.WithDefault(true) || DynamicInstrumentationEnabled);

            CodeOriginMaxUserFrames = config
                                         .WithKeys(ConfigurationKeys.Debugger.CodeOriginMaxUserFrames)
                                         .AsInt32(DefaultCodeOriginExitSpanFrames, frames => frames > 0)
                                         .Value;

            SymbolDatabaseCompressionEnabled = config.WithKeys(ConfigurationKeys.Debugger.SymbolDatabaseCompressionEnabled).AsBool(true);

            ProbeFile = config.WithKeys(ConfigurationKeys.Debugger.DynamicInstrumentationProbeFile).AsString() ?? string.Empty;
        }

        internal ImmutableDynamicDebuggerSettings DynamicSettings { get; init; } = new();

        public bool DynamicInstrumentationEnabled { get; }

        public bool DynamicInstrumentationCanBeEnabled { get; }

        public bool SymbolDatabaseUploadEnabled { get; }

        public bool SymbolDatabaseCompressionEnabled { get; }

        public int MaxSerializationTimeInMilliseconds { get; }

        public int MaxEvaluationTimeInMilliseconds { get; }

        public int MaximumDepthOfMembersToCopy { get; }

        public int UploadBatchSize { get; }

        public int SymbolDatabaseBatchSizeInBytes { get; }

        public int MaxProbesPerType { get; }

        public ImmutableHashSet<string> ThirdPartyDetectionIncludes { get; }

        public ImmutableHashSet<string> ThirdPartyDetectionExcludes { get; }

        public ImmutableHashSet<string> SymDbThirdPartyDetectionIncludes { get; }

        public ImmutableHashSet<string> SymDbThirdPartyDetectionExcludes { get; }

        public int DiagnosticsIntervalSeconds { get; }

        public int UploadFlushIntervalMilliseconds { get; }

        public HashSet<string> RedactedIdentifiers { get; }

        public HashSet<string> RedactedExcludedIdentifiers { get; }

        public HashSet<string> RedactedTypes { get; }

        public bool CodeOriginForSpansEnabled { get; }

        public bool CodeOriginForSpansCanBeEnabled { get; }

        public int CodeOriginMaxUserFrames { get; }

        public string ProbeFile { get; }

        public static DebuggerSettings FromSource(IConfigurationSource source, IConfigurationTelemetry telemetry)
        {
            return new DebuggerSettings(source, telemetry);
        }

        public static DebuggerSettings FromDefaultSource()
        {
            return FromSource(GlobalConfigurationSource.Instance, TelemetryFactory.Config);
        }
    }
}
