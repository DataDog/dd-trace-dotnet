// <copyright file="FeatureFlagsEvaluator.cs" company="Datadog">
// Unless explicitly stated otherwise all files in this repository are licensed under the Apache 2 License.
// This product includes software developed at Datadog (https://www.datadoghq.com/). Copyright 2017 Datadog, Inc.
// </copyright>

#nullable enable

using System;
using System.Collections;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;
using Datadog.Trace.FeatureFlags.Rcm.Model;
using Datadog.Trace.Logging;
using Datadog.Trace.SourceGenerators;
using Datadog.Trace.Util;
using Datadog.Trace.Vendors.Newtonsoft.Json;
using Datadog.Trace.Vendors.Newtonsoft.Json.Linq;

namespace Datadog.Trace.FeatureFlags
{
    internal sealed class FeatureFlagsEvaluator
    {
        internal const string MetadataAllocationKey = FeatureFlagMetadataKeys.AllocationKey;
        internal const string MetadataErrorCode = "errorCode";

        internal const string MetadataSplitSerialId = FeatureFlagMetadataKeys.SplitSerialId;
        internal const string MetadataDoLog = FeatureFlagMetadataKeys.DoLog;

        internal const string FeatureDestinationHook = "HOOK";
        internal const string FeatureDestinationExposure = "EXPOSURE";
        internal const string FeatureDestinationEvaluation = "EVALUATION";

        // A newer configuration can name destinations this SDK does not know; warn once per name,
        // not per evaluation, and stop after this many distinct names.
        private const int MaxWarnedDestinations = 64;

        private static readonly ConcurrentDictionary<string, byte> WarnedDestinations = new(StringComparer.Ordinal);

        internal static readonly IDatadogLogger Log = DatadogLogging.GetLoggerFor(typeof(FeatureFlagsEvaluator));

        private static int _warnedDestinationCount;

        private readonly ReportExposureDelegate? _onExposureEvent;
        private readonly ServerConfiguration? _config;
        private readonly bool _spanEnrichmentEnabled;

        public FeatureFlagsEvaluator(ReportExposureDelegate? onExposureEvent, ServerConfiguration? config, bool spanEnrichmentEnabled = false)
        {
            _onExposureEvent = onExposureEvent;
            _config = config;
            _spanEnrichmentEnabled = spanEnrichmentEnabled;
            if (_config is null)
            {
                Log.Debug("Creating Evaluator without config");
            }
            else
            {
                Log.Debug<int>("Creating Evaluator with {Flags} flags", _config.Flags?.Count ?? 0);
            }
        }

        private delegate bool NumberEquality(double a, double b);

        [TestingAndPrivateOnly]
        internal static int WarnedDestinationCount => Volatile.Read(ref _warnedDestinationCount);

        [TestingAndPrivateOnly]
        internal static int WarnedDestinationEntries => WarnedDestinations.Count;

        /// <summary>
        /// Gets the configuration this evaluator resolves against, which diagnostics use to identify it.
        /// </summary>
        internal ServerConfiguration? Configuration => _config;

        public Evaluation Evaluate(string flagKey, ValueType resultType, object? defaultValue, EvaluationContext? context)
            => Evaluate(flagKey, resultType, defaultValue, context, deferExposure: false);

        // With deferExposure, the exposure stays pending on the returned DeferredExposureMetadata, for the
        // caller to commit after the evaluation.
        internal Evaluation Evaluate(string flagKey, ValueType resultType, object? defaultValue, EvaluationContext? context, bool deferExposure = false, bool experimentationOptOutImmediate = false)
        {
            // Capture before evaluating: even an exception after a configuration update keeps this consent.
            var consent = _config?.ObserveFullEvaluationData == true ? "true" : "false";
            try
            {
                var config = _config;
                if (config == null)
                {
                    return new Evaluation(
                        flagKey,
                        defaultValue,
                        EvaluationReason.Error,
                        error: "PROVIDER_NOT_READY",
                        metadata: new Dictionary<string, string>
                        {
                            ["errorCode"] = "PROVIDER_NOT_READY",
                            [FeatureFlagMetadataKeys.ObserveFullEvaluationData] = consent
                        });
                }

                var excludeExperiments = false;
                if (experimentationOptOutImmediate && !ExperimentationOptOut.TryExclude(context?.Attributes, out excludeExperiments))
                {
                    return new Evaluation(
                        flagKey,
                        defaultValue,
                        EvaluationReason.Error,
                        error: "INVALID_CONTEXT",
                        metadata: new Dictionary<string, string>
                        {
                            ["errorCode"] = "INVALID_CONTEXT",
                            [FeatureFlagMetadataKeys.ObserveFullEvaluationData] = consent
                        });
                }

                Flag? flag = null;
                var lookupResult = config.Flags?.Find(flagKey, out flag) ?? FlagLookupResult.NotFound;
                if (lookupResult == FlagLookupResult.NotFound)
                {
                    return new Evaluation(
                        flagKey,
                        defaultValue,
                        EvaluationReason.Error,
                        error: "FLAG_NOT_FOUND",
                        metadata: new Dictionary<string, string>
                        {
                            ["errorCode"] = "FLAG_NOT_FOUND",
                            [FeatureFlagMetadataKeys.ObserveFullEvaluationData] = consent
                        });
                }

                if (lookupResult == FlagLookupResult.Invalid || flag is null)
                {
                    return new Evaluation(
                        flagKey,
                        defaultValue,
                        EvaluationReason.Error,
                        error: "PARSE_ERROR",
                        metadata: new Dictionary<string, string>
                        {
                            ["errorCode"] = "PARSE_ERROR",
                            [FeatureFlagMetadataKeys.ObserveFullEvaluationData] = consent
                        });
                }

                if (flag.Enabled != true)
                {
                    return new Evaluation(
                        flagKey,
                        defaultValue,
                        EvaluationReason.Disabled,
                        metadata: new Dictionary<string, string>
                        {
                            [FeatureFlagMetadataKeys.ObserveFullEvaluationData] = consent
                        });
                }

                if (flag.VariationType != resultType)
                {
                    return new Evaluation(
                        flagKey,
                        defaultValue,
                        EvaluationReason.Error,
                        error: "TYPE_MISMATCH",
                        metadata: new Dictionary<string, string>
                        {
                            ["errorCode"] = "TYPE_MISMATCH",
                            [FeatureFlagMetadataKeys.ObserveFullEvaluationData] = consent
                        });
                }

                if (flag.Allocations is null or { Count: 0 })
                {
                    return new Evaluation(
                        flagKey,
                        defaultValue,
                        EvaluationReason.Default,
                        metadata: new Dictionary<string, string>
                        {
                            [FeatureFlagMetadataKeys.ObserveFullEvaluationData] = consent
                        });
                }

                var now = DateTime.UtcNow;
                var targetingKey = context?.TargetingKey;

                foreach (var allocation in flag.Allocations)
                {
                    if (excludeExperiments && allocation.DoLog != false)
                    {
                        continue;
                    }

                    if (!IsAllocationActive(allocation, now))
                    {
                        continue;
                    }

                    // Track whether this allocation has targeting rules
                    var hadRules = allocation.Rules is { Count: > 0 };
                    if (hadRules)
                    {
                        if (!EvaluateRules(allocation.Rules!, context))
                        {
                            continue;
                        }
                    }

                    if (allocation.Splits is { Count: > 0 })
                    {
                        foreach (var split in allocation.Splits)
                        {
                            if (StringUtil.IsNullOrEmpty(split.VariationKey))
                            {
                                throw new FormatException($"Empty variation key in allocation {allocation.Key}");
                            }

                            var allShardsMatch = true;
                            var hadShards = split.Shards is { Count: > 0 };
                            if (hadShards)
                            {
                                foreach (var shard in split.Shards!)
                                {
                                    if (!MatchesShard(shard, targetingKey))
                                    {
                                        allShardsMatch = false;
                                        break;
                                    }
                                }
                            }

                            if (allShardsMatch)
                            {
                                // Determine reason based on how the flag was resolved.
                                // - TargetingMatch: Allocation had targeting rules that matched
                                // - Default: A temporal allocation with one unsharded split matched
                                // - Split: Resolved via percentage split without targeting rules
                                // - Static: No rules, no shards - simple static value
                                var isTemporalDefault = !hadRules &&
                                                        !hadShards &&
                                                        allocation.Splits.Count == 1 &&
                                                        (!StringUtil.IsNullOrEmpty(allocation.StartAt) ||
                                                         !StringUtil.IsNullOrEmpty(allocation.EndAt));
                                var reason = hadRules ? EvaluationReason.TargetingMatch
                                           : isTemporalDefault ? EvaluationReason.Default
                                           : hadShards ? EvaluationReason.Split
                                           : EvaluationReason.Static;

                                return ResolveVariant(flagKey, resultType, defaultValue, flag, split, allocation, reason, now, context, consent, deferExposure);
                            }
                        }
                    }
                }

                // No allocation / split matched – use default
                return new Evaluation(
                    flagKey,
                    defaultValue,
                    EvaluationReason.Default,
                    metadata: new Dictionary<string, string>
                    {
                        [FeatureFlagMetadataKeys.ObserveFullEvaluationData] = consent
                    });
            }
            catch (FormatException ex)
            {
                return new Evaluation(
                    flagKey,
                    defaultValue,
                    EvaluationReason.Error,
                    error: "PARSE_ERROR",
                    metadata: new Dictionary<string, string>
                    {
                        ["errorCode"] = "PARSE_ERROR",
                        ["message"] = ex.Message,
                        [FeatureFlagMetadataKeys.ObserveFullEvaluationData] = consent
                    });
            }
            catch (MissingTargetingKeyException)
            {
                return new Evaluation(
                    flagKey,
                    defaultValue,
                    EvaluationReason.Error,
                    error: "TARGETING_KEY_MISSING",
                    metadata: new Dictionary<string, string>
                    {
                        ["errorCode"] = "TARGETING_KEY_MISSING",
                        [FeatureFlagMetadataKeys.ObserveFullEvaluationData] = consent
                    });
            }
            catch (Exception ex)
            {
                return new Evaluation(
                    flagKey,
                    defaultValue,
                    EvaluationReason.Error,
                    error: ex.Message,
                    metadata: new Dictionary<string, string>
                    {
                        ["errorCode"] = "GENERAL",
                        ["message"] = ex.Message,
                        [FeatureFlagMetadataKeys.ObserveFullEvaluationData] = consent
                    });
            }
        }

        private static bool IsAllocationActive(Allocation allocation, DateTime now)
        {
            var startDate = ParseDate(allocation.StartAt);
            if (startDate.HasValue && now < startDate.Value)
            {
                return false;
            }

            var endDate = ParseDate(allocation.EndAt);
            if (endDate.HasValue && now >= endDate.Value)
            {
                return false;
            }

            return true;
        }

        private static bool EvaluateRules(List<Rule> rules, EvaluationContext? context)
        {
            foreach (var rule in rules)
            {
                if (rule.Conditions is null || rule.Conditions.Count == 0)
                {
                    continue;
                }

                var allConditionsMatch = true;
                foreach (var condition in rule.Conditions)
                {
                    if (!EvaluateCondition(condition, context))
                    {
                        allConditionsMatch = false;
                        break;
                    }
                }

                if (allConditionsMatch)
                {
                    return true;
                }
            }

            return false;
        }

        private static bool EvaluateCondition(ConditionConfiguration condition, EvaluationContext? context)
        {
            if (condition.Operator is null)
            {
                throw new FormatException("Condition operator can not be null");
            }

            if (condition.Operator == ConditionOperator.IS_NULL)
            {
                var value = ResolveAttribute(condition.Attribute, context);
                var isNull = value == null;
                var expectedNull = condition.Value is bool b ? b : throw new FormatException("Bool value expected");
                return isNull == expectedNull;
            }

            var attributeValue = ResolveAttribute(condition.Attribute, context);
            if (attributeValue == null)
            {
                return false;
            }

            switch (condition.Operator)
            {
                case ConditionOperator.MATCHES:
                    return condition.MatchesRegex(attributeValue);
                case ConditionOperator.NOT_MATCHES:
                    return !condition.MatchesRegex(attributeValue);
                case ConditionOperator.ONE_OF:
                    return IsOneOf(attributeValue, condition);
                case ConditionOperator.NOT_ONE_OF:
                    return !IsOneOf(attributeValue, condition);
                case ConditionOperator.GTE:
                    return CompareNumber(attributeValue, condition.Value, (a, b) => a >= b);
                case ConditionOperator.GT:
                    return CompareNumber(attributeValue, condition.Value, (a, b) => a > b);
                case ConditionOperator.LTE:
                    return CompareNumber(attributeValue, condition.Value, (a, b) => a <= b);
                case ConditionOperator.LT:
                    return CompareNumber(attributeValue, condition.Value, (a, b) => a < b);
                case ConditionOperator.SEMVER_EQ:
                    return CompareSemanticVersion(attributeValue, condition.Value, result => result == 0);
                case ConditionOperator.SEMVER_NEQ:
                    return CompareSemanticVersion(attributeValue, condition.Value, result => result != 0);
                case ConditionOperator.SEMVER_LT:
                    return CompareSemanticVersion(attributeValue, condition.Value, result => result < 0);
                case ConditionOperator.SEMVER_LTE:
                    return CompareSemanticVersion(attributeValue, condition.Value, result => result <= 0);
                case ConditionOperator.SEMVER_GT:
                    return CompareSemanticVersion(attributeValue, condition.Value, result => result > 0);
                case ConditionOperator.SEMVER_GTE:
                    return CompareSemanticVersion(attributeValue, condition.Value, result => result >= 0);
                default:
                    throw new FormatException($"Unknown condition operator {condition.Operator.ToString()}");
            }
        }

        private static bool IsOneOf(object attributeValue, ConditionConfiguration condition)
        {
            if (condition.Membership is { } membership && membership.TryMatch(attributeValue, out var matched))
            {
                return matched;
            }

            return ScanOneOf(attributeValue, condition.Value);
        }

        [TestingAndPrivateOnly]
        internal static bool ScanOneOf(object attributeValue, object? conditionValue)
        {
            if (conditionValue is not IEnumerable enumerable)
            {
                throw new FormatException($"Condition value is not an array {Convert.ToString(conditionValue ?? "<NULL>")}");
            }

            foreach (var value in enumerable)
            {
                if (CompareString(attributeValue, value))
                {
                    return true;
                }
            }

            return false;
        }

        internal static bool CompareString(object a, object? b)
        {
            if (b is null)
            {
                return false;
            }

            if (Equals(a, b))
            {
                return true;
            }

            if (a is string aTxt && b is string bTxt)
            {
                return aTxt.Equals(bTxt);
            }

            return string.Equals(ScanText(a), ScanText(b), StringComparison.Ordinal);
        }

        // The text that ONE_OF compares, in the current culture.
        internal static string? ScanText(object obj)
        {
            if (obj is bool boolObj)
            {
                return boolObj switch
                {
                    true => "true",
                    _ => "false",
                };
            }

            return Convert.ToString(obj);
        }

        private static bool CompareNumber(object attributeValue, object? conditionValue, NumberEquality comparator)
        {
            if (conditionValue is null)
            {
                throw new FormatException("Condition value must not be null");
            }

            var a = ParseDouble(attributeValue);
            var b = ParseDouble(conditionValue);
            return comparator(a, b);
        }

        private static bool CompareSemanticVersion(object attributeValue, object? conditionValue, Func<int, bool> comparator)
        {
            return attributeValue is string attributeText
                && conditionValue is string conditionText
                && SemanticVersion.TryParse(attributeText, out var attributeVersion)
                && SemanticVersion.TryParse(conditionText, out var conditionVersion)
                && comparator(attributeVersion.CompareTo(conditionVersion));
        }

        private static bool MatchesShard(Shard shard, string? targetingKey)
        {
            if (shard.Ranges is null)
            {
                return false;
            }

            var assignedShard = GetShard(shard.Salt ?? string.Empty, targetingKey, shard.TotalShards);
            foreach (var range in shard.Ranges)
            {
                if (assignedShard >= range.Start && assignedShard < range.End)
                {
                    return true;
                }
            }

            return false;
        }

        [TestingAndPrivateOnly]
        internal static int GetShard(string salt, string? targetingKey, int totalShards)
        {
            if (targetingKey is null)
            {
                throw new MissingTargetingKeyException();
            }

            var hashKey = $"{salt}-{targetingKey}";
#if NETCOREAPP
            // MD5 always produces a 16 byte hash
            Span<byte> hashBytes = stackalloc byte[16];
            Md5Helper.ComputeMd5Hash(hashKey, hashBytes);
#else
            var hashBytes = Md5Helper.ComputeMd5Hash(hashKey);
#endif
            var intFromHash = (long)BinaryPrimitives.ReadUInt32BigEndian(hashBytes);
            return (int)(intFromHash % totalShards);
        }

        internal static DateTime? ParseDate(string? dateString)
        {
            if (dateString == null)
            {
                return null;
            }

            // Using Parse instead of ParseExact to support RFC 3339 dates with
            // variable fractional second precision (0-9 digits). ParseExact would
            // require ~10 format strings. Since dates come from our controlled backend,
            // accepting broader date formats is acceptable.
            return DateTime.Parse(dateString, CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind);
        }

        private static object? ResolveAttribute(string? name, EvaluationContext? context)
        {
            if (name == null || context is null)
            {
                return null;
            }

            // Special case "id": if not present, use targeting key
            if (name == "id" && !context.Attributes.ContainsKey(name))
            {
                return context.TargetingKey;
            }

            return context.GetAttribute(name);
        }

        internal static object? MapValue(ValueType target, object? value)
        {
            if (value is null)
            {
                return default!;
            }

            if (target == ValueType.String)
            {
                return Convert.ToString(value, CultureInfo.InvariantCulture);
            }

            if (target == ValueType.Boolean)
            {
                if (value is IConvertible)
                {
                    if (value is IFormattable && value is not bool)
                    {
                        return (ParseDouble(value) != 0);
                    }

                    return Convert.ToBoolean(value);
                }

                return bool.Parse(value.ToString()!);
            }

            if (target == ValueType.Integer)
            {
                var number = ParseInteger(value);
                return (int)number;
            }

            if (target == ValueType.Numeric)
            {
                var number = ParseDouble(value);
                return (double)number;
            }

            // We return a BCL based representation of the object (basic types, object[] for JTokenType.Array and Dictionary<string, object> for JTokenType.Object
            if (target == ValueType.Json)
            {
                if (value is JObject json)
                {
                    return ConvertToken(json);
                }

                return value;
            }

            throw new ArgumentException($"Type not supported: {target}", nameof(target));

            static object? ConvertToken(JToken token) => token.Type switch
            {
                JTokenType.Object => ConvertObject((JObject)token),
                JTokenType.Array => ConvertArray((JArray)token),
                JTokenType.Integer => (long)token,
                JTokenType.Float => (double)token,
                JTokenType.String => token.ToString(),
                JTokenType.Boolean => (bool)token,
                JTokenType.Null => null,
                _ => ConvertObject(null)
            };

            static Dictionary<string, object?> ConvertObject(JObject? obj)
            {
                var dict = new Dictionary<string, object?>();
                if (obj is not null)
                {
                    foreach (var property in obj.Properties())
                    {
                        dict.Add(property.Name, ConvertToken(property.Value));
                    }
                }

                return dict;
            }

            static object?[] ConvertArray(JArray array)
            {
                return array.Select(ConvertToken).ToArray();
            }
        }

        private static double ParseDouble(object value)
        {
            if (value is string txt)
            {
                return double.Parse(txt, CultureInfo.InvariantCulture);
            }
            else if (value is IConvertible)
            {
                return Convert.ToDouble(value, CultureInfo.InvariantCulture);
            }

            return double.Parse(Convert.ToString(value)!, CultureInfo.InvariantCulture);
        }

        private static double ParseInteger(object value)
        {
            if (value is string txt)
            {
                return int.Parse(txt, CultureInfo.InvariantCulture);
            }
            else if (value is IConvertible)
            {
                return Convert.ToInt32(value, CultureInfo.InvariantCulture);
            }

            return int.Parse(Convert.ToString(value)!, CultureInfo.InvariantCulture);
        }

        internal static string? AllocationKey(Evaluation evaluation)
        {
            if (evaluation.FlagMetadata == null)
            {
                return null;
            }

            return evaluation.FlagMetadata.TryGetValue(MetadataAllocationKey, out var key) ? key : null;
        }

        /// <summary>
        /// Returns the structured error code, which is always one of a fixed set, unlike
        /// <see cref="Evaluation.Error"/>, which can carry an exception message.
        /// </summary>
        internal static string? ErrorCode(Evaluation evaluation)
        {
            if (evaluation.FlagMetadata == null)
            {
                return null;
            }

            return evaluation.FlagMetadata.TryGetValue(MetadataErrorCode, out var code) ? code : null;
        }

        internal static IDictionary<string, object?> FlattenContext(EvaluationContext? context)
        {
            var result = new Dictionary<string, object?>();
            if (context is not null)
            {
                var seen = new HashSet<object>();
                var keys = context.Attributes.Keys;
                foreach (var key in keys)
                {
                    var stack = new Stack<FlattenEntry>();
                    stack.Push(new FlattenEntry(key, context.GetAttribute(key), 1));

                    while (stack.Count > 0)
                    {
                        var entry = stack.Pop();
                        var value = entry.Value;

                        // For now only return first level entries
                        if (entry.Level > 1)
                        {
                            continue;
                        }

                        if (value == null || seen.Add(value))
                        {
                            if (value == null)
                            {
                                result[entry.Key] = null;
                            }
                            else if (value is IList list)
                            {
                                for (var i = 0; i < list.Count; i++)
                                {
                                    stack.Push(new FlattenEntry(StringUtil.Invariant($"{entry.Key}[{i}]"), list[i], entry.Level + 1));
                                }
                            }
                            else if (value is IDictionary dict)
                            {
                                foreach (var pairKey in dict.Keys)
                                {
                                    stack.Push(new FlattenEntry($"{entry.Key}.{pairKey}", dict[pairKey!], entry.Level + 1));
                                }
                            }
                            else
                            {
                                // Do not overwrite existing keys
                                if (!result.ContainsKey(entry.Key))
                                {
                                    result[entry.Key] = value;
                                }
                            }
                        }
                    }
                }
            }

            return result;
        }

        /// <summary>
        /// Writes one metadata entry per (feature, destination) of the selected split, under the
        /// destination's prefix. On a repeated key the first valid feature wins for every
        /// destination. Returns the EXPOSURE-destination features for the exposure event.
        /// </summary>
        private static Dictionary<string, object>? AddFeatureMetadata(Dictionary<string, string> metadata, List<Feature>? features)
        {
            if (features is null or { Count: 0 })
            {
                return null;
            }

            Dictionary<string, object>? exposureFeatures = null;
            HashSet<string>? seenKeys = null;
            StringBuilder? types = null;

            foreach (var feature in features)
            {
                seenKeys ??= new HashSet<string>(StringComparer.Ordinal);
                if (!seenKeys.Add(feature.Key))
                {
                    continue;
                }

                var value = NormalizeFeatureValue(feature.Value);
                var written = false;
                foreach (var destination in feature.Destinations)
                {
                    string? prefix;
                    if (destination == FeatureDestinationHook)
                    {
                        prefix = FeatureFlagMetadataKeys.FeaturePrefix;
                    }
                    else if (destination == FeatureDestinationExposure)
                    {
                        prefix = FeatureFlagMetadataKeys.ExposureFeaturePrefix;
                    }
                    else if (destination == FeatureDestinationEvaluation)
                    {
                        prefix = FeatureFlagMetadataKeys.EvaluationFeaturePrefix;
                    }
                    else
                    {
                        WarnUnknownDestination(destination);
                        continue;
                    }

                    metadata[prefix + feature.Key] = FeatureMetadataValue(value);
                    written = true;
                    if (prefix == FeatureFlagMetadataKeys.ExposureFeaturePrefix)
                    {
                        exposureFeatures ??= new Dictionary<string, object>();
                        exposureFeatures[feature.Key] = value;
                    }
                }

                if (written && value is bool or double)
                {
                    types ??= new StringBuilder();
                    types.Append(feature.Key.Length.ToString(CultureInfo.InvariantCulture)).Append(':').Append(feature.Key).Append(value is bool ? 'b' : 'n');
                }
            }

            if (types is not null)
            {
                metadata[FeatureFlagMetadataKeys.FeatureTypes] = types.ToString();
            }

            return exposureFeatures;

            static void WarnUnknownDestination(string destination)
            {
                // Not ConcurrentDictionary.Count: it takes every lock.
                if (WarnedDestinations.ContainsKey(destination) || Volatile.Read(ref _warnedDestinationCount) >= MaxWarnedDestinations)
                {
                    return;
                }

                if (WarnedDestinations.TryAdd(destination, 0))
                {
                    Interlocked.Increment(ref _warnedDestinationCount);
                    Log.Warning<string>("Ignoring unknown feature flag split feature destination {Destination}", destination);
                }
            }
        }

        // The contract allows a string, a double or a boolean; other number representations collapse
        // to double so every consumer sees one numeric type.
        private static object NormalizeFeatureValue(object value)
        {
            return value switch
            {
                bool or string or double => value,
                IConvertible convertible => Convert.ToDouble(convertible, CultureInfo.InvariantCulture),
                _ => value,
            };
        }

        private static string FeatureMetadataValue(object value)
        {
            return value switch
            {
                bool b => b ? "true" : "false",
#if NETCOREAPP3_0_OR_GREATER
                double d => d.ToString("R", CultureInfo.InvariantCulture),
#else
                // "R" can fail to round-trip before .NET Core 3.0; "G17" always does.
                double d => d.ToString("G17", CultureInfo.InvariantCulture),
#endif
                _ => (string)value,
            };
        }

        private Evaluation ResolveVariant(
            string flagKey,
            ValueType resultType,
            object? defaultValue,
            Flag flag,
            Split split,
            Allocation allocation,
            EvaluationReason reason,
            DateTime evalTime,
            EvaluationContext? context,
            string consent,
            bool deferExposure)
        {
            var variationKey = split.VariationKey!;

            if (StringUtil.IsNullOrEmpty(flag.Key))
            {
                return ParseError($"Variant not found for: {variationKey}");
            }

            if (StringUtil.IsNullOrEmpty(allocation.Key))
            {
                return ParseError($"Allocation key is null for {flagKey}");
            }

            if (flag.Variations is null || !flag.Variations.TryGetValue(variationKey, out var variant) || variant == null)
            {
                return ParseError($"Variant not found for: {variationKey}");
            }

            var mappedValue = MapValue(resultType, variant.Value);
            var doLog = allocation.DoLog.HasValue && allocation.DoLog.Value;
            var metadata = deferExposure && doLog ? new DeferredExposureMetadata() : new Dictionary<string, string>();
            metadata[MetadataAllocationKey] = allocation.Key;
            metadata[FeatureFlagMetadataKeys.ObserveFullEvaluationData] = consent;

            // The serial id and doLog feed both APM span enrichment and the exposure hooks, so emit
            // them whenever either consumer can run, not only when span enrichment is enabled.
            // __dd_split_serial_id is omitted when the split carries none.
            if (_spanEnrichmentEnabled || doLog)
            {
                metadata[MetadataDoLog] = doLog ? "true" : "false";

                if (split.SerialId.HasValue)
                {
                    metadata[MetadataSplitSerialId] = split.SerialId.Value.ToString(CultureInfo.InvariantCulture);
                }
            }

            var exposureFeatures = AddFeatureMetadata(metadata, split.Features);

            var evaluation = new Evaluation(
                flagKey,
                mappedValue,
                reason,
                variant: variant.Key,
                metadata: metadata);

            if (doLog && CreateExposure(flagKey, evaluation, evalTime, context, split, exposureFeatures) is { } exposure)
            {
                if (metadata is DeferredExposureMetadata deferred)
                {
                    // The commit after the evaluation gives the verdict.
                    deferred.SetPendingExposure(in exposure);
                }
                else
                {
                    // The single deduplication verdict for this evaluation: the same call that records
                    // the subject and sends the exposure returns whether the subject was already
                    // exposed. A failed evaluation never gets here, so it records nothing. Nothing
                    // recorded (for example after shutdown) means no verdict at all.
                    var recorded = _onExposureEvent?.Invoke(in exposure) ?? Exposure.ExposureRecordResult.NotRecorded;
                    if (recorded != Exposure.ExposureRecordResult.NotRecorded)
                    {
                        metadata[FeatureFlagMetadataKeys.ExposureCacheHit] = recorded == Exposure.ExposureRecordResult.Repeat ? "true" : "false";
                    }
                }
            }
            else if (!doLog)
            {
                Log.Debug<string, string>("Feature Flags: exposure not recorded for {FlagKey}: allocation {AllocationKey} has exposure logging disabled", flagKey, allocation.Key);
            }

            return evaluation;

            Evaluation ParseError(string error)
            {
                return new Evaluation(
                    flagKey,
                    defaultValue,
                    EvaluationReason.Error,
                    error: error,
                    metadata: new Dictionary<string, string>
                    {
                        ["errorCode"] = "PARSE_ERROR",
                        ["message"] = error,
                        [FeatureFlagMetadataKeys.ObserveFullEvaluationData] = consent
                    });
            }
        }

        private Exposure.Model.ExposureEvent? CreateExposure(
            string flagKey,
            Evaluation evaluation,
            DateTime evalTime,
            EvaluationContext? context,
            Split split,
            Dictionary<string, object>? features)
        {
            var allocationKey = AllocationKey(evaluation);
            var variantKey = evaluation.Variant;

            if (allocationKey == null || variantKey == null)
            {
                Log.Debug<string>("Feature Flags: exposure not recorded for {FlagKey}: allocation key or variant key is missing", flagKey);
                return null;
            }

            return new Exposure.Model.ExposureEvent(
                new DateTimeOffset(evalTime).ToUnixTimeMilliseconds(),
                new Exposure.Model.Allocation(allocationKey),
                new Exposure.Model.Flag(flagKey),
                new Exposure.Model.Variant(variantKey),
                new Exposure.Model.Subject(context?.TargetingKey ?? string.Empty, FlattenContext(context)),
                split.SerialId,
                features);
        }

        private record struct FlattenEntry(string Key, object? Value, int Level)
        {
        }

        private sealed class MissingTargetingKeyException : Exception
        {
        }

#pragma warning disable SA1201 // Elements should appear in the correct order
        internal delegate Exposure.ExposureRecordResult ReportExposureDelegate(in Exposure.Model.ExposureEvent ev);
#pragma warning restore SA1201 // Elements should appear in the correct order
    }
}
