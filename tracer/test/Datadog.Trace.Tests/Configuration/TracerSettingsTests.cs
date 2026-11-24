// <copyright file="TracerSettingsTests.cs" company="Datadog">
// Unless explicitly stated otherwise all files in this repository are licensed under the Apache 2 License.
// This product includes software developed at Datadog (https://www.datadoghq.com/). Copyright 2017 Datadog, Inc.
// </copyright>

using System;
using System.Collections.Generic;
using System.Collections.Specialized;
using System.Linq;
using System.Reflection;
using Datadog.Trace.Configuration;
using Datadog.Trace.Configuration.ConfigurationSources.Telemetry;
using Datadog.Trace.Configuration.Telemetry;
using Datadog.Trace.Logging;
using Datadog.Trace.Propagators;
using Datadog.Trace.Sampling;
using Datadog.Trace.Tagging;
using Datadog.Trace.Telemetry;
using Datadog.Trace.Telemetry.Metrics;
using Datadog.Trace.TestHelpers;
using FluentAssertions;
using FluentAssertions.Execution;
using Moq;
using Xunit;

namespace Datadog.Trace.Tests.Configuration
{
    public class TracerSettingsTests : SettingsTestsBase
    {
        [Theory]
        [InlineData("http://localhost:7777/agent?querystring", "http://127.0.0.1:7777/agent?querystring")]
        [InlineData("http://datadog:7777/agent?querystring", "http://datadog:7777/agent?querystring")]
        public void ReplaceLocalhost(string original, string expected)
        {
            var settings = new NameValueCollection
            {
                { ConfigurationKeys.AgentUri, original }
            };

            var tracerSettings = new TracerSettings(new NameValueConfigurationSource(settings));

            Assert.Equal(expected, tracerSettings.Manager.InitialExporterSettings.AgentUri.ToString());
        }

        [Theory]
        [InlineData("a,b,c,d,,f", new[] { "a", "b", "c", "d", "f" })]
        [InlineData(" a, b ,c, ,,f ", new[] { "a", "b", "c", "f" })]
        [InlineData("a,b, c ,d,      e      ,f  ", new[] { "a", "b", "c", "d", "e", "f" })]
        [InlineData("a,b,c,d,e,f", new[] { "a", "b", "c", "d", "e", "f" })]
        [InlineData("", new string[0])]
        public void ParseStringArraySplit(string input, string[] expected)
        {
            var separators = new[] { ',' };
            var result = TracerSettings.TrimSplitString(input, separators);

            result.Should().BeEquivalentTo(expected);
        }

        [Theory]
        [InlineData("404 -401, 419,344_ 23-302, 201,_5633-55, 409-411", "401,402,403,404,419,201,409,410,411")]
        [InlineData("-33, 500-503,113#53,500-502-200,456_2, 590-590", "500,501,502,503,590")]
        [InlineData("800", "")]
        [InlineData("599-605,700-800", "599")]
        [InlineData("400-403, 500-501-234, s342, 500-503", "400,401,402,403,500,501,502,503")]
        public void ParseHttpCodes(string original, string expected)
        {
            bool[] errorStatusCodesArray = MutableSettings.ParseHttpCodesToArray(original);
            string[] expectedKeysArray = expected.Split(new[] { ',' }, System.StringSplitOptions.RemoveEmptyEntries);

            foreach (var value in expectedKeysArray)
            {
                Assert.True(errorStatusCodesArray[int.Parse(value)]);
            }
        }

        [Fact]
        public void Constructor_HandlesNullSource()
        {
            var tracerSettings = new TracerSettings(null);
            tracerSettings.Should().NotBeNull();
        }

        [Fact]
        public void Constructor_HandlesEmptySource()
        {
            var tracerSettings = new TracerSettings(new NameValueConfigurationSource(new()));
            tracerSettings.Should().NotBeNull();
        }

        [Theory]
        [MemberData(nameof(BooleanTestCases), true)]
        public void GitMetadataEnabled(string value, bool expected)
        {
            var source = CreateConfigurationSource((ConfigurationKeys.GitMetadataEnabled, value));
            var settings = new TracerSettings(source);

            settings.GitMetadataEnabled.Should().Be(expected);
        }

        [Theory]
        [InlineData("v1", SchemaVersion.V1)]
        [InlineData("V1", SchemaVersion.V1)]
        [InlineData("", SchemaVersion.V0)]
        [InlineData(null, SchemaVersion.V0)]
        [InlineData("v1 ", SchemaVersion.V0)]
        public void MetadataSchemaVersion(string value, object expected)
        {
            var source = CreateConfigurationSource((ConfigurationKeys.MetadataSchemaVersion, value));
            var settings = new TracerSettings(source);

            settings.MetadataSchemaVersion.Should().Be((SchemaVersion)expected);
        }

        [Theory]
        [InlineData("v1", true, SchemaVersion.V0)]
        [InlineData("V1", true, SchemaVersion.V0)]
        [InlineData("v0", true, SchemaVersion.V0)]
        [InlineData(null, true, SchemaVersion.V0)]
        [InlineData("v1", false, SchemaVersion.V1)]
        [InlineData(null, false, SchemaVersion.V0)]
        public void MetadataSchemaVersion_IsForcedToV0WhenOtelSemanticsEnabled(string schemaVersion, bool otelSemanticsEnabled, object expected)
        {
            var source = CreateConfigurationSource(
                (ConfigurationKeys.MetadataSchemaVersion, schemaVersion),
                (ConfigurationKeys.OpenTelemetry.OtelSemanticsEnabled, otelSemanticsEnabled ? "true" : "false"));
            var settings = new TracerSettings(source);

            settings.MetadataSchemaVersion.Should().Be((SchemaVersion)expected);
        }

        [Theory]
        [InlineData("false", "true", false)]
        [InlineData("true", "false", true)]
        [InlineData("true", null, true)]
        public void OtelThreadContextEnabled_ExplicitValueWinsOverAppSec(string otelThreadContextEnabled, string appSecEnabled, bool expected)
        {
            var source = CreateConfigurationSource(
                (ConfigurationKeys.OpenTelemetry.OtelThreadContextEnabled, otelThreadContextEnabled),
                (ConfigurationKeys.AppSec.Enabled, appSecEnabled));
            var settings = new TracerSettings(source);

            settings.OtelThreadContextEnabled.Should().Be(expected);
        }

        [SkippableTheory]
        [InlineData(null, false)]
        [InlineData("false", false)]
        [InlineData("true", true)]
        [InlineData("invalid", false)]
        public void OtelThreadContextEnabled_DefaultsToAppSecEnabledOnLinux(string appSecEnabled, bool expected)
        {
            SkipOn.AllExcept(SkipOn.PlatformValue.Linux);

            var source = CreateConfigurationSource((ConfigurationKeys.AppSec.Enabled, appSecEnabled));
            var settings = new TracerSettings(source);

            settings.OtelThreadContextEnabled.Should().Be(expected);
        }

        [SkippableFact]
        public void OtelThreadContextEnabled_IsNotEnabledByAppSecOnWindows()
        {
            SkipOn.AllExcept(SkipOn.PlatformValue.Windows);

            var source = CreateConfigurationSource((ConfigurationKeys.AppSec.Enabled, "true"));
            var settings = new TracerSettings(source);

            settings.OtelThreadContextEnabled.Should().BeFalse();
        }

        [SkippableTheory]
        [InlineData("azure-functions", null, false)]
        [InlineData("azure-functions", "true", true)]
        [InlineData("azure-app-service", null, false)]
        [InlineData("azure-app-service", "true", true)]
        [InlineData("gcp-functions", null, false)]
        [InlineData("gcp-functions", "true", true)]
        public void OtelThreadContextEnabled_IsNotEnabledByAppSecInServerlessOrAzureAppService(string environment, string otelThreadContextEnabled, bool expected)
        {
            SkipOn.AllExcept(SkipOn.PlatformValue.Linux);

            (string Key, string Value)[] environmentKeys = environment switch
            {
                "azure-functions" =>
                [
                    (PlatformKeys.AzureAppService.SiteNameKey, "site"),
                    (PlatformKeys.AzureFunctions.FunctionsWorkerRuntime, "dotnet-isolated"),
                    (PlatformKeys.AzureFunctions.FunctionsExtensionVersion, "~4"),
                ],
                "azure-app-service" => [(PlatformKeys.AzureAppService.SiteNameKey, "site")],
                "gcp-functions" =>
                [
                    (PlatformKeys.GcpFunction.FunctionNameKey, "function"),
                    (PlatformKeys.GcpFunction.FunctionTargetKey, "target"),
                ],
                _ => throw new ArgumentOutOfRangeException(nameof(environment)),
            };
            var source = CreateConfigurationSource(
            [
                (ConfigurationKeys.OpenTelemetry.OtelThreadContextEnabled, otelThreadContextEnabled),
                (ConfigurationKeys.AppSec.Enabled, "true"),
                .. environmentKeys,
            ]);
            var settings = new TracerSettings(source);

            settings.OtelThreadContextEnabled.Should().Be(expected);
        }

#if NET6_0_OR_GREATER
        [Theory]
        [InlineData(null, true, true)]
        [InlineData("false", true, true)]
        [InlineData("true", true, true)]
        [InlineData(null, false, false)]
        [InlineData("true", false, true)]
        [InlineData("false", false, false)]
        public void SingleSpanAspNetCoreEnabled_IsForcedToTrueWhenOtelSemanticsEnabled(string singleSpanAspNetCoreEnabled, bool otelSemanticsEnabled, bool expected)
        {
            var source = CreateConfigurationSource(
                (ConfigurationKeys.FeatureFlags.SingleSpanAspNetCoreEnabled, singleSpanAspNetCoreEnabled),
                (ConfigurationKeys.OpenTelemetry.OtelSemanticsEnabled, otelSemanticsEnabled ? "true" : "false"));
            var settings = new TracerSettings(source);

            settings.SingleSpanAspNetCoreEnabled.Should().Be(expected);
        }
#endif

        [Theory]
        [InlineData(null, true, true)]
        [InlineData("false", true, true)]
        [InlineData("true", true, true)]
        [InlineData(null, false, true)]
        [InlineData("true", false, true)]
        [InlineData("false", false, false)]
        public void RouteTemplateResourceNamesEnabled_IsForcedToTrueWhenOtelSemanticsEnabled(string routeTemplateResourceNamesEnabled, bool otelSemanticsEnabled, bool expected)
        {
            var source = CreateConfigurationSource(
                (ConfigurationKeys.FeatureFlags.RouteTemplateResourceNamesEnabled, routeTemplateResourceNamesEnabled),
                (ConfigurationKeys.OpenTelemetry.OtelSemanticsEnabled, otelSemanticsEnabled ? "true" : "false"));
            var settings = new TracerSettings(source);

            settings.RouteTemplateResourceNamesEnabled.Should().Be(expected);
        }

        [Theory]
        [InlineData("key1:value1,key2:value2", new[] { "key1:value1", "key2:value2" })]
        [InlineData("key1 :value1,invalid,key2: value2", new[] { "key1:value1", "key2:value2" })]
        [InlineData("invalid", new string[0])]
        [InlineData(null, null)]
        [InlineData("", new string[0])]
        public void PeerServiceNameMappings(string value, string[] expected)
        {
            var source = CreateConfigurationSource((ConfigurationKeys.PeerServiceNameMappings, value));
            var settings = new TracerSettings(source);

            settings.PeerServiceNameMappings.Should().BeEquivalentTo(expected?.ToDictionary(v => v.Split(':').First(), v => v.Split(':').Last()));
        }

        [Theory]
        [MemberData(nameof(BooleanTestCases), false)]
        public void StatsComputationEnabled(string value, bool expected)
        {
            var source = CreateConfigurationSource((ConfigurationKeys.StatsComputationEnabled, value));
            var settings = new TracerSettings(source);

            settings.StatsComputationEnabled.Should().Be(expected);
        }

        [Theory]
        [MemberData(nameof(BooleanTestCases), false)]
        public void AwsLambdaStripContextEnabled(string value, bool expected)
        {
            var source = CreateConfigurationSource((ConfigurationKeys.Aws.LambdaStripContextEnabled, value));
            var settings = new TracerSettings(source);

            settings.AwsLambdaStripContextEnabled.Should().Be(expected);
        }

        [Theory]
        [MemberData(nameof(Int32TestCases), 10)]
        public void StatsComputationInterval(string value, int expected)
        {
            var source = CreateConfigurationSource((ConfigurationKeys.StatsComputationInterval, value));
            var settings = new TracerSettings(source);

            settings.StatsComputationInterval.Should().Be(expected);
        }

        [Fact]
        public void StatsAdditionalTags_EmptyWhenExperimentalFeatureNotEnabled()
        {
            var source = CreateConfigurationSource((ConfigurationKeys.StatsAdditionalTags, "region,tenant_id"));
            var settings = new TracerSettings(source);

            settings.StatsAdditionalTags.Should().BeEmpty();
        }

        [Fact]
        public void StatsAdditionalTags_DeduplicatesAndSorts()
        {
            var source = CreateConfigurationSource(
                (ConfigurationKeys.ExperimentalFeaturesEnabled, ConfigurationKeys.StatsAdditionalTags),
                (ConfigurationKeys.StatsAdditionalTags, "tenant, region , tenant ,, region"));
            var settings = new TracerSettings(source);

            settings.StatsAdditionalTags.Should().Equal("region", "tenant");
        }

        [Fact]
        public void StatsAdditionalTags_EnabledByExperimentalFeaturesAll()
        {
            var source = CreateConfigurationSource(
                (ConfigurationKeys.ExperimentalFeaturesEnabled, "all"),
                (ConfigurationKeys.StatsAdditionalTags, "region"));
            var settings = new TracerSettings(source);

            settings.StatsAdditionalTags.Should().Equal("region");
        }

        [Fact]
        public void StatsAdditionalTags_CapsToFourKeysKeepingAlphabeticallyFirst()
        {
            var source = CreateConfigurationSource(
                (ConfigurationKeys.ExperimentalFeaturesEnabled, ConfigurationKeys.StatsAdditionalTags),
                (ConfigurationKeys.StatsAdditionalTags, "h,g,f,e,d,c,b,a"));
            var settings = new TracerSettings(source);

            // dedup+sort then keep the first 4 alphabetically; "e" through "h" are dropped
            settings.StatsAdditionalTags.Should().Equal("a", "b", "c", "d");
        }

        [Fact]
        public void StatsAdditionalTagsCardinalityLimit_DefaultsTo100WhenNotSet()
        {
            var source = CreateConfigurationSource();
            var settings = new TracerSettings(source);

            settings.StatsAdditionalTagsCardinalityLimit.Should().Be(100);
        }

        [Theory]
        [InlineData("50", 50)]
        [InlineData("1", 1)]
        [InlineData("0", 100)]
        [InlineData("-5", 100)]
        [InlineData("not-a-number", 100)]
        public void StatsAdditionalTagsCardinalityLimit_ValidatesAndFallsBack(string value, int expected)
        {
            var source = CreateConfigurationSource((ConfigurationKeys.StatsAdditionalTagsCardinalityLimit, value));
            var settings = new TracerSettings(source);

            settings.StatsAdditionalTagsCardinalityLimit.Should().Be(expected);
        }

        [Fact]
        public void StatsCardinalityLimits_DefaultWhenNotSet()
        {
            var source = CreateConfigurationSource();
            var settings = new TracerSettings(source);

            settings.StatsResourceCardinalityLimit.Should().Be(1024);
            settings.StatsHttpEndpointCardinalityLimit.Should().Be(512);
            settings.StatsPeerTagsCardinalityLimit.Should().Be(512);
            settings.StatsComputationBucketsCardinalityLimit.Should().Be(2048);
        }

        [Theory]
        [InlineData("50", 50)]
        [InlineData("1", 1)]
        [InlineData("0", null)]
        [InlineData("-5", null)]
        [InlineData("not-a-number", null)]
        public void StatsCardinalityLimits_ValidateAndFallBack(string value, int? expectedOverride)
        {
            var source = CreateConfigurationSource(
                (ConfigurationKeys.StatsResourceCardinalityLimit, value),
                (ConfigurationKeys.StatsHttpEndpointCardinalityLimit, value),
                (ConfigurationKeys.StatsPeerTagsCardinalityLimit, value),
                (ConfigurationKeys.StatsComputationBucketsCardinalityLimit, value));
            var settings = new TracerSettings(source);

            settings.StatsResourceCardinalityLimit.Should().Be(expectedOverride ?? 1024);
            settings.StatsHttpEndpointCardinalityLimit.Should().Be(expectedOverride ?? 512);
            settings.StatsPeerTagsCardinalityLimit.Should().Be(expectedOverride ?? 512);
            settings.StatsComputationBucketsCardinalityLimit.Should().Be(expectedOverride ?? 2048);
        }

        [Theory]
        [InlineData("true", "none", true)]
        [InlineData("true", "otlp", true)]
        [InlineData("true", "random", true)]
        [InlineData("true", null, true)]
        [InlineData("false", "none", false)]
        [InlineData("false", "otlp", false)]
        [InlineData("false", "random", false)]
        [InlineData("false", null, false)]
        [InlineData("A", "none", false)]
        [InlineData("", "none", false)]
        [InlineData(null, "none", false)] // OTEL_METRICS_EXPORTER=none always disables, regardless of runtime
        // Runtime metrics are enabled by default on .NET 6+
#if NET6_0_OR_GREATER
        [InlineData(null, "random", true)]
        [InlineData(null, "otlp", true)]
        [InlineData(null, null, true)]
        [InlineData("", "otlp", true)]
        [InlineData("A", "otlp", true)]
        [InlineData("", null, true)]
#else
        [InlineData(null, "random", false)]
        [InlineData(null, "otlp", false)]
        [InlineData(null, null, false)]
        [InlineData("", "otlp", false)]
        [InlineData("A", "otlp", false)]
        [InlineData("", null, false)]
#endif
        public void RuntimeMetricsEnabled(string value, string otelValue, bool expected)
        {
            var source = CreateConfigurationSource(
                (ConfigurationKeys.RuntimeMetricsEnabled, value),
                (ConfigurationKeys.OpenTelemetry.MetricsExporter, otelValue));

            var errorLog = new OverrideErrorLog();
            var settings = new TracerSettings(source, NullConfigurationTelemetry.Instance, errorLog);

            settings.RuntimeMetricsEnabled.Should().Be(expected);
            Count? metric = (value, otelValue) switch
            {
                (null, "otlp") => null,
                (null, "random") => Count.OpenTelemetryConfigInvalid,
                (not null, not null) => Count.OpenTelemetryConfigHiddenByDatadogConfig,
                _ => null,
            };

            errorLog.ShouldHaveExpectedOtelMetric(metric, ConfigurationKeys.OpenTelemetry.MetricsExporter.ToLowerInvariant(), ConfigurationKeys.RuntimeMetricsEnabled.ToLowerInvariant());
        }

        [Theory]
        // OTEL_SDK_DISABLED=true disables runtime metrics, even when DD_RUNTIME_METRICS_ENABLED=true
        [InlineData(null)]
        [InlineData("")]
        [InlineData("invalid")]
        [InlineData("true")]
        [InlineData("1")]
        [InlineData("false")]
        public void RuntimeMetricsEnabledWithOtelSdkDisabled(string value)
        {
            var source = CreateConfigurationSource(
                (ConfigurationKeys.OpenTelemetry.SdkDisabled, "true"),
                (ConfigurationKeys.RuntimeMetricsEnabled, value),
                (ConfigurationKeys.FeatureFlags.OpenTelemetryMetricsEnabled, "true"));
            var telemetry = new ConfigurationTelemetry();
            var settings = new TracerSettings(source, telemetry, new OverrideErrorLog());

            using var scope = new AssertionScope();
            settings.RuntimeMetricsEnabled.Should().BeFalse();
            settings.OtlpRuntimeMetricsEnabled.Should().BeFalse();
            telemetry.GetQueueForTesting()
                     .Should()
                     .Contain(e => e.Key == ConfigurationKeys.RuntimeMetricsEnabled && e.Origin == ConfigurationOrigins.Calculated && e.BoolValue == false);
        }

#if NET6_0_OR_GREATER
        [Fact]
        public void RuntimeMetrics_DefaultsToDiagnosticsOnNet6Plus_WhenNotExplicitlySet()
        {
            var source = CreateConfigurationSource();
            var settings = new TracerSettings(source);

            settings.RuntimeMetricsEnabled.Should().BeTrue();
            settings.RuntimeMetricsDiagnosticsMetricsApiEnabled.Should().BeTrue();
        }

        [Fact]
        public void RuntimeMetrics_InvalidValue_TreatedAsUnset_DefaultsToDiagnostics()
        {
            // An invalid value like "blah" should be treated the same as unset:
            // on .NET 6+ runtime metrics default to enabled with Diagnostics listener.
            var source = CreateConfigurationSource(
                (ConfigurationKeys.RuntimeMetricsEnabled, "blah"));
            var settings = new TracerSettings(source);

            settings.RuntimeMetricsEnabled.Should().BeTrue();
            settings.RuntimeMetricsDiagnosticsMetricsApiEnabled.Should().BeTrue();
        }

        [Theory]
        [InlineData("true", "true", true)]
        [InlineData("true", "false", false)]
        public void RuntimeMetrics_ExplicitEnable_RespectsExplicitDiagnosticsFlag(string runtimeMetrics, string diagnosticsApi, bool expectedDiagnostics)
        {
            var source = CreateConfigurationSource(
                (ConfigurationKeys.RuntimeMetricsEnabled, runtimeMetrics),
                (ConfigurationKeys.RuntimeMetricsDiagnosticsMetricsApiEnabled, diagnosticsApi));
            var settings = new TracerSettings(source);

            settings.RuntimeMetricsEnabled.Should().BeTrue();
            settings.RuntimeMetricsDiagnosticsMetricsApiEnabled.Should().Be(expectedDiagnostics);
        }

#if NET8_0_OR_GREATER
        [Fact]
        public void RuntimeMetrics_ExplicitEnable_DefaultsToDiagnosticsOnNet8Plus()
        {
            var source = CreateConfigurationSource(
                (ConfigurationKeys.RuntimeMetricsEnabled, "true"));
            var settings = new TracerSettings(source);

            settings.RuntimeMetricsEnabled.Should().BeTrue();
            settings.RuntimeMetricsDiagnosticsMetricsApiEnabled.Should().BeTrue();
        }
#else
        [Fact]
        public void RuntimeMetrics_ExplicitEnable_DefaultsToEventListenerOnNet6And7()
        {
            var source = CreateConfigurationSource(
                (ConfigurationKeys.RuntimeMetricsEnabled, "true"));
            var settings = new TracerSettings(source);

            settings.RuntimeMetricsEnabled.Should().BeTrue();
            settings.RuntimeMetricsDiagnosticsMetricsApiEnabled.Should().BeFalse();
        }
#endif

#endif

        [Fact]
        public void RuntimeMetrics_ExplicitDisable_OverridesDefault()
        {
            var source = CreateConfigurationSource(
                (ConfigurationKeys.RuntimeMetricsEnabled, "false"));
            var settings = new TracerSettings(source);

            settings.RuntimeMetricsEnabled.Should().BeFalse();
        }

        [Theory]
        [InlineData("glob", SamplingRulesFormat.Glob)]     // exact match
        [InlineData("Glob", SamplingRulesFormat.Glob)]     // case-insensitive
        [InlineData(" glob ", SamplingRulesFormat.Glob)]   // trim whitespace
        [InlineData("regex", SamplingRulesFormat.Regex)]   // exact match
        [InlineData("RegEx", SamplingRulesFormat.Regex)]   // case-insensitive
        [InlineData(" regex ", SamplingRulesFormat.Regex)] // trim whitespace
        [InlineData("none", SamplingRulesFormat.Unknown)]  // invalid
        [InlineData("1", SamplingRulesFormat.Unknown)]     // invalid
        [InlineData("", SamplingRulesFormat.Unknown)]      // empty is invalid
        [InlineData("  ", SamplingRulesFormat.Unknown)]    // whitespace is invalid
        [InlineData(null, SamplingRulesFormat.Glob)]       // null defaults to glob
        public void CustomSamplingRulesFormat(string value, string expected)
        {
            var source = CreateConfigurationSource((ConfigurationKeys.CustomSamplingRulesFormat, value));
            var telemetry = new ConfigurationTelemetry();
            var settings = new TracerSettings(source, telemetry, new());

            // verify setting
            settings.CustomSamplingRulesFormat.Should().Be(expected);

            // verify telemetry
            var entries = telemetry.GetQueueForTesting()
                                   .Where(e => e is { Key: ConfigurationKeys.CustomSamplingRulesFormat })
                                   .OrderByDescending(e => e.SeqId)
                                   .ToList();

            // verify that we have 2 entries for this setting, one from code/default
            // and one calculated (the actual value we're using)
            entries.Should().HaveCount(2);

            // verify that the entry with the highest SeqId has the actual value we're using
            entries[0].StringValue.Should().Be(expected);

            foreach (var entry in entries)
            {
                switch (entry.Origin)
                {
                    case ConfigurationOrigins.Default:
                        // setting not specified, so the default value is used
                        entry.StringValue.Should().Be(SamplingRulesFormat.Glob);
                        break;
                    case ConfigurationOrigins.Code:
                        // original setting
                        entry.StringValue.Should().Be(value);
                        break;
                    case ConfigurationOrigins.Calculated:
                        // the actual setting used after normalization
                        entry.StringValue.Should().Be(expected);
                        break;
                    default:
                        throw new Exception($"Unexpected origin: {entry.Origin}");
                }
            }
        }

        [Theory]
        [MemberData(nameof(StringTestCases))]
        public void SpanSamplingRules(string value, string expected)
        {
            var source = CreateConfigurationSource((ConfigurationKeys.SpanSamplingRules, value));
            var settings = new TracerSettings(source);

            settings.SpanSamplingRules.Should().Be(expected);
        }

        [Theory]
        [MemberData(nameof(Int32TestCases), 1024 * 1024 * 10)]
        public void TraceBufferSize(string value, int expected)
        {
            var source = CreateConfigurationSource((ConfigurationKeys.BufferSize, value));
            var settings = new TracerSettings(source);

            settings.TraceBufferSize.Should().Be(expected);
        }

        [Theory]
        [MemberData(nameof(Int32TestCases), 100)]
        public void TraceBatchInterval(string value, int expected)
        {
            var source = CreateConfigurationSource((ConfigurationKeys.SerializationBatchInterval, value));
            var settings = new TracerSettings(source);

            settings.TraceBatchInterval.Should().Be(expected);
        }

        [Theory]
        [MemberData(nameof(BooleanTestCases), true)]
        public void RouteTemplateResourceNamesEnabled(string value, bool expected)
        {
            var source = CreateConfigurationSource((ConfigurationKeys.FeatureFlags.RouteTemplateResourceNamesEnabled, value));
            var settings = new TracerSettings(source);

            settings.RouteTemplateResourceNamesEnabled.Should().Be(expected);
        }

        [Theory]
        [InlineData("1", "1", true)]
        [InlineData("true", "1", true)]
        [InlineData("0", "1", false)]
        [InlineData("false", "1", false)]
        [InlineData("invalid", "1", false)]
        [InlineData("invalid", "0", true)]
        [InlineData("", "0", true)]
        [InlineData(null, "0", true)]
        [InlineData(null, null, false)]
        public void ExpandRouteTemplatesEnabled(string value, string fallbackValue, bool expected)
        {
            var source = CreateConfigurationSource(
                (ConfigurationKeys.ExpandRouteTemplatesEnabled, value),
                (ConfigurationKeys.FeatureFlags.RouteTemplateResourceNamesEnabled, fallbackValue));
            var settings = new TracerSettings(source);

            settings.ExpandRouteTemplatesEnabled.Should().Be(expected);
        }

        [Theory]
        [MemberData(nameof(BooleanTestCases), true)]
        public void DelayWcfInstrumentationEnabled(string value, bool expected)
        {
            var source = CreateConfigurationSource((ConfigurationKeys.FeatureFlags.DelayWcfInstrumentationEnabled, value));
            var settings = new TracerSettings(source);

            settings.DelayWcfInstrumentationEnabled.Should().Be(expected);
        }

        [Theory]
        [MemberData(nameof(BooleanTestCases), true)]
        public void WcfWebHttpResourceNamesEnabled(string value, bool expected)
        {
            var source = CreateConfigurationSource((ConfigurationKeys.FeatureFlags.WcfWebHttpResourceNamesEnabled, value));
            var settings = new TracerSettings(source);

            settings.WcfWebHttpResourceNamesEnabled.Should().Be(expected);
        }

        [Theory]
        [MemberData(nameof(BooleanTestCases), true)]
        public void WcfObfuscationEnabled(string value, bool expected)
        {
            var source = CreateConfigurationSource((ConfigurationKeys.FeatureFlags.WcfObfuscationEnabled, value));
            var settings = new TracerSettings(source);

            settings.WcfObfuscationEnabled.Should().Be(expected);
        }

        [Theory]
        [MemberData(nameof(StringTestCases), TracerSettingsConstants.DefaultObfuscationQueryStringRegex, Strings.AllowEmpty)]
        public void ObfuscationQueryStringRegex(string value, string expected)
        {
            var source = CreateConfigurationSource((ConfigurationKeys.ObfuscationQueryStringRegex, value));
            var settings = new TracerSettings(source);

            settings.ObfuscationQueryStringRegex.Should().Be(expected);
        }

        [Theory]
        [MemberData(nameof(BooleanTestCases), true)]
        public void QueryStringReportingEnabled(string value, bool expected)
        {
            var source = CreateConfigurationSource((ConfigurationKeys.QueryStringReportingEnabled, value));
            var settings = new TracerSettings(source);

            settings.QueryStringReportingEnabled.Should().Be(expected);
        }

        [Theory]
        [MemberData(nameof(Int32TestCases), 5000)]
        public void QueryStringReportingSize(string value, int expected)
        {
            var source = CreateConfigurationSource((ConfigurationKeys.QueryStringReportingSize, value));
            var settings = new TracerSettings(source);

            settings.QueryStringReportingSize.Should().Be(expected);
        }

        [Theory]
        [InlineData("1.5", 1.5d)]
        [InlineData("-1", 200)]
        [InlineData("", 200)]
        [InlineData(null, 200)]
        [InlineData("invalid", 200)]
        public void ObfuscationQueryStringRegexTimeout(string value, double expected)
        {
            var source = CreateConfigurationSource((ConfigurationKeys.ObfuscationQueryStringRegexTimeout, value));
            var settings = new TracerSettings(source);

            settings.ObfuscationQueryStringRegexTimeout.Should().Be(expected);
        }

        [Theory]
        [InlineData("1", "0", "otel_ignored", true)]
        [InlineData("0", "0", null, false)]
        [InlineData("true", "1", null, true)]
        [InlineData("false", "1", null, false)]
        [InlineData(null, "1", "otel_ignored", true)]
        [InlineData(null, "true", null, true)]
        [InlineData(null, "0", null, false)]
        [InlineData(null, "false", "otel_ignored", false)]
        [InlineData(null, null, "true", false)]
        [InlineData(null, null, "uses_default_value", false)]
        [InlineData("", "", null, false)]
        // OTEL_SDK_DISABLED=true takes precedence over DD_TRACE_OTEL_ENABLED
        [InlineData("1", "0", "true", false)]
        [InlineData("true", null, "TRUE", false)]
        [InlineData(null, "1", "True", false)]
        [InlineData("1", null, "false", true)]
        public void IsActivityListenerEnabled(string value, string fallbackValue, string otelValue, bool expected)
        {
            const string fallbackKey = "DD_TRACE_ACTIVITY_LISTENER_ENABLED";
            const string otelKey = ConfigurationKeys.OpenTelemetry.SdkDisabled;

            var source = CreateConfigurationSource((ConfigurationKeys.FeatureFlags.OpenTelemetryEnabled, value), (fallbackKey, fallbackValue), (otelKey, otelValue));
            var errorLog = new OverrideErrorLog();
            var settings = new TracerSettings(source, NullConfigurationTelemetry.Instance, errorLog);

            settings.IsActivityListenerEnabled.Should().Be(expected);
            Count? metric = (value ?? fallbackValue, otelValue?.ToLower()) switch
            {
                (_, "true") => null,
                (null, _) => Count.OpenTelemetryConfigInvalid,
                (not null, not null) => Count.OpenTelemetryConfigHiddenByDatadogConfig,
                _ => null,
            };

            errorLog.ShouldHaveExpectedOtelMetric(metric, ConfigurationKeys.OpenTelemetry.SdkDisabled.ToLowerInvariant(), ConfigurationKeys.FeatureFlags.OpenTelemetryEnabled.ToLowerInvariant());
        }

        [Theory]
        [InlineData("true", true)]
        [InlineData("TRUE", true)]
        [InlineData("True", true)]
        [InlineData("false", false)]
        [InlineData("", false)]
        [InlineData(null, false)]
        [InlineData("1", false)]
        public void OtelSdkDisabled_DisablesOpenTelemetryMode(string otelSdkDisabled, bool expectedDisabled)
        {
            // Every signal is opted in through its own setting, as an operator auto-install would do
            var source = CreateConfigurationSource(
                (ConfigurationKeys.OpenTelemetry.SdkDisabled, otelSdkDisabled),
                (ConfigurationKeys.FeatureFlags.OpenTelemetryEnabled, "true"),
                (ConfigurationKeys.FeatureFlags.OpenTelemetryMetricsEnabled, "true"),
                (ConfigurationKeys.FeatureFlags.OpenTelemetryLogsEnabled, "true"),
                (ConfigurationKeys.OpenTelemetry.TracesExporter, "otlp"),
                (ConfigurationKeys.OpenTelemetry.TracesSpanMetricsEnabled, "true"),
                (ConfigurationKeys.OpenTelemetry.ExporterOtlpTracesProtocol, "http/protobuf"));
            var telemetry = new ConfigurationTelemetry();
            var settings = new TracerSettings(source, telemetry, new OverrideErrorLog());

            var expectedEnabled = !expectedDisabled;
            using var scope = new AssertionScope();
            settings.IsActivityListenerEnabled.Should().Be(expectedEnabled);
            settings.OpenTelemetryMetricsEnabled.Should().Be(expectedEnabled);
            settings.OpenTelemetryLogsEnabled.Should().Be(expectedEnabled);
            settings.OtelTracesSpanMetricsEnabled.Should().Be(expectedEnabled);
            // The exporter doesn't depend on OTEL_SDK_DISABLED: no OTLP traces are sent because tracing is disabled
            settings.Manager.InitialExporterSettings.IsOtlpTraceExport.Should().BeTrue();
            settings.Manager.InitialMutableSettings.TraceEnabled.Should().Be(expectedEnabled);
#if NET6_0_OR_GREATER
            settings.OtlpMetricsExportEnabled.Should().Be(expectedEnabled);
            settings.RuntimeMetricsEnabled.Should().Be(expectedEnabled);
#endif
#if NETCOREAPP3_1_OR_GREATER
            settings.OtlpLogsExportEnabled.Should().Be(expectedEnabled);
#endif

            // Telemetry reports the effective value of each setting turned off by OTEL_SDK_DISABLED
            string[] disabledKeys =
            [
                ConfigurationKeys.FeatureFlags.OpenTelemetryEnabled,
                ConfigurationKeys.FeatureFlags.OpenTelemetryMetricsEnabled,
                ConfigurationKeys.FeatureFlags.OpenTelemetryLogsEnabled,
                ConfigurationKeys.OpenTelemetry.TracesSpanMetricsEnabled,
                ConfigurationKeys.TraceEnabled,
                ConfigurationKeys.RuntimeMetricsEnabled,
            ];

            var entries = telemetry.GetQueueForTesting().ToList();
            foreach (var key in disabledKeys)
            {
                entries.Any(e => e.Key == key && e is { Origin: ConfigurationOrigins.Calculated, BoolValue: false })
                       .Should()
                       .Be(expectedDisabled, $"{key} should only be recorded as disabled when OTEL_SDK_DISABLED=true");
            }
        }

        [Theory]
        [InlineData("otel", true)]
        [InlineData("OTEL", true)]
        [InlineData(" Otel ", true)]
        [InlineData("datadog", false)]
        [InlineData("", false)]
        [InlineData(null, false)]
        [InlineData("invalid", false)]
        public void SdkMode_EnablesOpenTelemetryModeByDefault(string sdkMode, bool expectedOtelMode)
        {
            var source = CreateConfigurationSource((ConfigurationKeys.SdkMode, sdkMode));
            var telemetry = new ConfigurationTelemetry();
            var settings = new TracerSettings(source, telemetry, new OverrideErrorLog());

            using var scope = new AssertionScope();
            settings.SdkMode.Should().Be(expectedOtelMode ? SdkModeValues.Otel : SdkModeValues.Datadog);
            settings.IsActivityListenerEnabled.Should().Be(expectedOtelMode);
            settings.OtelSemanticsEnabled.Should().Be(expectedOtelMode);
            settings.Manager.InitialExporterSettings.IsOtlpTraceExport.Should().Be(expectedOtelMode);

            // Telemetry reports the defaults derived from DD_SDK_MODE=otel with the calculated origin
            List<string> derivedKeys =
            [
                ConfigurationKeys.FeatureFlags.OpenTelemetryEnabled,
                ConfigurationKeys.OpenTelemetry.OtelSemanticsEnabled,
            ];

            // DD_SDK_MODE=otel only enables OTLP metrics and logs where they're available
#if NET6_0_OR_GREATER
            settings.OpenTelemetryMetricsEnabled.Should().Be(expectedOtelMode);
            derivedKeys.Add(ConfigurationKeys.FeatureFlags.OpenTelemetryMetricsEnabled);
#else
            settings.OpenTelemetryMetricsEnabled.Should().BeFalse();
#endif
#if NETCOREAPP3_1_OR_GREATER
            settings.OpenTelemetryLogsEnabled.Should().Be(expectedOtelMode);
            derivedKeys.Add(ConfigurationKeys.FeatureFlags.OpenTelemetryLogsEnabled);
#else
            settings.OpenTelemetryLogsEnabled.Should().BeFalse();
#endif

            var entries = telemetry.GetQueueForTesting().ToList();
            foreach (var key in derivedKeys)
            {
                entries.Any(e => e.Key == key && e is { Origin: ConfigurationOrigins.Calculated, BoolValue: true })
                       .Should()
                       .Be(expectedOtelMode, $"{key} should only be recorded as calculated when DD_SDK_MODE=otel");
            }

            entries.Any(e => e.Key == ConfigurationKeys.OpenTelemetry.TracesExporter && e is { Origin: ConfigurationOrigins.Calculated, StringValue: "otlp" })
                   .Should()
                   .Be(expectedOtelMode);
        }

        [Fact]
        public void SdkMode_InvalidValueIsRecordedAsDatadogInTelemetry()
        {
            var source = CreateConfigurationSource((ConfigurationKeys.SdkMode, "invalid"));
            var telemetry = new ConfigurationTelemetry();
            _ = new TracerSettings(source, telemetry, new OverrideErrorLog());

            var entry = telemetry.GetQueueForTesting()
                                 .Where(e => e.Key == ConfigurationKeys.SdkMode)
                                 .OrderByDescending(e => e.SeqId)
                                 .First();
            entry.StringValue.Should().Be(SdkModeValues.Datadog);
            entry.Origin.Should().Be(ConfigurationOrigins.Default);
        }

        [Fact]
        public void SdkMode_ExplicitSettingsTakePrecedence()
        {
            var source = CreateConfigurationSource(
                (ConfigurationKeys.SdkMode, "otel"),
                (ConfigurationKeys.FeatureFlags.OpenTelemetryEnabled, "false"),
                (ConfigurationKeys.OpenTelemetry.OtelSemanticsEnabled, "false"),
                (ConfigurationKeys.FeatureFlags.OpenTelemetryMetricsEnabled, "false"),
                (ConfigurationKeys.FeatureFlags.OpenTelemetryLogsEnabled, "false"));
            var settings = new TracerSettings(source);

            using var scope = new AssertionScope();
            settings.SdkMode.Should().Be(SdkModeValues.Otel);
            settings.IsActivityListenerEnabled.Should().BeFalse();
            settings.OtelSemanticsEnabled.Should().BeFalse();
            settings.OpenTelemetryMetricsEnabled.Should().BeFalse();
            settings.OpenTelemetryLogsEnabled.Should().BeFalse();
            // OTEL_TRACES_EXPORTER isn't set, so DD_SDK_MODE=otel still makes OTLP the traces exporter
            settings.Manager.InitialExporterSettings.IsOtlpTraceExport.Should().BeTrue();
        }

        [Theory]
        [InlineData(null, false)]
        [InlineData("true", true)]
        public void SdkMode_OtelSdkDisabledTakesPrecedence(string traceEnabled, bool expectedTraceEnabled)
        {
            var source = CreateConfigurationSource(
                (ConfigurationKeys.SdkMode, "otel"),
                (ConfigurationKeys.OpenTelemetry.SdkDisabled, "true"),
                (ConfigurationKeys.TraceEnabled, traceEnabled));
            var telemetry = new ConfigurationTelemetry();
            var settings = new TracerSettings(source, telemetry, new OverrideErrorLog());

            // OTEL_SDK_DISABLED=true turns off OpenTelemetry mode, so DD_SDK_MODE=otel changes no default:
            // tracing, when DD_TRACE_ENABLED re-enables it, uses the Datadog protocol and semantic conventions
            using var scope = new AssertionScope();
            settings.SdkMode.Should().Be(SdkModeValues.Otel);
            settings.IsActivityListenerEnabled.Should().BeFalse();
            settings.OtelSemanticsEnabled.Should().BeFalse();
            settings.OpenTelemetryMetricsEnabled.Should().BeFalse();
            settings.OpenTelemetryLogsEnabled.Should().BeFalse();
            settings.Manager.InitialExporterSettings.IsOtlpTraceExport.Should().BeFalse();
            settings.Manager.InitialMutableSettings.TraceEnabled.Should().Be(expectedTraceEnabled);

            string[] sdkModeKeys =
            [
                ConfigurationKeys.FeatureFlags.OpenTelemetryEnabled,
                ConfigurationKeys.OpenTelemetry.OtelSemanticsEnabled,
                ConfigurationKeys.FeatureFlags.OpenTelemetryMetricsEnabled,
                ConfigurationKeys.FeatureFlags.OpenTelemetryLogsEnabled,
                ConfigurationKeys.OpenTelemetry.TracesExporter,
            ];
            telemetry.GetQueueForTesting()
                     .Any(e => sdkModeKeys.Contains(e.Key) && e.Origin == ConfigurationOrigins.Calculated && (e.BoolValue == true || e.StringValue == "otlp"))
                     .Should()
                     .BeFalse("DD_SDK_MODE=otel shouldn't derive any default when OTEL_SDK_DISABLED=true");
        }

        [Fact]
        public void OtelSdkDisabled_ResolvesTheSameValueAcrossCompositeSources()
        {
            // The composite source skips the invalid OTEL_SDK_DISABLED in the first source and falls back to "true" in the second.
            // It keeps the invalid DD_TRACE_ENABLED, which doesn't override OTEL_SDK_DISABLED.
            var source = new CompositeConfigurationSource(
            [
                CreateConfigurationSource(
                    (ConfigurationKeys.OpenTelemetry.SdkDisabled, "invalid"),
                    (ConfigurationKeys.TraceEnabled, "invalid")),
                CreateConfigurationSource((ConfigurationKeys.OpenTelemetry.SdkDisabled, "true")),
            ]);

            var settings = new TracerSettings(source);

            // Both TracerSettings and MutableSettings resolve OTEL_SDK_DISABLED=true
            using var scope = new AssertionScope();
            settings.IsActivityListenerEnabled.Should().BeFalse();
            settings.Manager.InitialMutableSettings.TraceEnabled.Should().BeFalse();
        }

        [Theory]
        [InlineData("test1,, ,test2", "test3,, ,test4", "test5,, ,test6", null, new[] { "test1", "test2" })]
        [InlineData("", "test3,, ,test4", "test5,, ,test6", null, new[] { "Datadog", "tracecontext", "baggage" })]
        [InlineData(null, "test3,, ,test4", "test5,, ,test6", null, new[] { "test3", "test4" })]
        [InlineData(null, null, "test5,, ,test6", null, new[] { "test5", "test6" })]
        [InlineData(null, null, null, "tracecontext,datadog", new[] { "tracecontext", "datadog" })]
        [InlineData(null, null, null, "tracecontext", new[] { "tracecontext" })]
        [InlineData(null, null, null, "tracecontext,b3,b3multi", new[] { "tracecontext", "b3 single header", "b3multi" })]
        [InlineData(null, null, null, null, new[] { "Datadog", "tracecontext", "baggage" })]
        [InlineData(null, null, null, ",", new[] { "Datadog", "tracecontext", "baggage" })]
        [InlineData(null, null, null, "jaeger", new[] { "Datadog", "tracecontext", "baggage" })]
        [InlineData(null, null, null, "tracecontext,baggage,jaeger,xray", new[] { "tracecontext", "baggage" })]
        [InlineData(null, null, null, "b3,ottrace", new[] { "b3 single header" })]
        [InlineData(null, null, null, "TRACEContext,B3MULTI", new[] { "TRACEContext", "B3MULTI" })]
        [InlineData(null, null, null, "none", new[] { "none" })]
        [InlineData(null, null, null, "  b3 , , XRay , ", new[] { "b3 single header" })]
        [InlineData(null, null, null, "typo", new[] { "Datadog", "tracecontext", "baggage" })]
        [InlineData(null, null, null, " , ", new[] { "Datadog", "tracecontext", "baggage" })]
        [InlineData(null, null, null, "NONE,typo", new[] { "NONE" })]
        [InlineData(null, null, "tracecontext", "typo", new[] { "tracecontext" })]
        [InlineData(null, null, "tracecontext", "tracecontext,jaeger", new[] { "tracecontext" })]
        public void PropagationStyleInject(string value, string legacyValue, string fallbackValue, string otelValue, string[] expected)
        {
            const string legacyKey = "DD_PROPAGATION_STYLE_INJECT";
            const string otelKey = ConfigurationKeys.OpenTelemetry.Propagators;

            foreach (var isActivityListenerEnabled in new[] { true, false })
            {
                var source = CreateConfigurationSource(
                    (ConfigurationKeys.PropagationStyleInject, value),
                    (legacyKey, legacyValue),
                    ("DD_TRACE_PROPAGATION_STYLE", fallbackValue),
                    (otelKey, otelValue),
                    (ConfigurationKeys.FeatureFlags.OpenTelemetryEnabled, isActivityListenerEnabled ? "1" : "0"));

                var errorLog = new OverrideErrorLog();
                var settings = new TracerSettings(source, NullConfigurationTelemetry.Instance, errorLog);

                settings.PropagationStyleInject.Should().BeEquivalentTo(expected);

                errorLog.ShouldHaveExpectedOtelMetric(GetExpectedOtelPropagationMetrics(value ?? legacyValue ?? fallbackValue, otelValue));
            }
        }

        [Theory]
        [InlineData("test1,, ,test2", "test3,, ,test4", "test5,, ,test6", null, new[] { "test1", "test2" })]
        [InlineData("", "test3,, ,test4", "test5,, ,test6", null, new[] { "Datadog", "tracecontext", "baggage" })]
        [InlineData(null, "test3,, ,test4", "test5,, ,test6", null, new[] { "test3", "test4" })]
        [InlineData(null, null, "test5,, ,test6", null, new[] { "test5", "test6" })]
        [InlineData(null, null, null, "tracecontext,datadog", new[] { "tracecontext", "datadog" })]
        [InlineData(null, null, null, "tracecontext", new[] { "tracecontext" })]
        [InlineData(null, null, null, "tracecontext,b3,b3multi", new[] { "tracecontext", "b3 single header", "b3multi" })]
        [InlineData(null, null, null, null, new[] { "Datadog", "tracecontext", "baggage" })]
        [InlineData(null, null, null, ",", new[] { "Datadog", "tracecontext", "baggage" })]
        [InlineData(null, null, null, "jaeger", new[] { "Datadog", "tracecontext", "baggage" })]
        [InlineData(null, null, null, "tracecontext,baggage,jaeger,xray", new[] { "tracecontext", "baggage" })]
        [InlineData(null, null, null, "b3,ottrace", new[] { "b3 single header" })]
        [InlineData(null, null, null, "TRACEContext,B3MULTI", new[] { "TRACEContext", "B3MULTI" })]
        [InlineData(null, null, null, "none", new[] { "none" })]
        [InlineData(null, null, null, "  b3 , , XRay , ", new[] { "b3 single header" })]
        [InlineData(null, null, null, "typo", new[] { "Datadog", "tracecontext", "baggage" })]
        [InlineData(null, null, null, " , ", new[] { "Datadog", "tracecontext", "baggage" })]
        [InlineData(null, null, null, "NONE,typo", new[] { "NONE" })]
        [InlineData(null, null, "tracecontext", "typo", new[] { "tracecontext" })]
        [InlineData(null, null, "tracecontext", "tracecontext,jaeger", new[] { "tracecontext" })]
        public void PropagationStyleExtract(string value, string legacyValue, string fallbackValue, string otelValue, string[] expected)
        {
            const string legacyKey = "DD_PROPAGATION_STYLE_EXTRACT";
            const string otelKey = ConfigurationKeys.OpenTelemetry.Propagators;

            foreach (var isActivityListenerEnabled in new[] { true, false })
            {
                var source = CreateConfigurationSource(
                    (ConfigurationKeys.PropagationStyleExtract, value),
                    (legacyKey, legacyValue),
                    ("DD_TRACE_PROPAGATION_STYLE", fallbackValue),
                    (otelKey, otelValue),
                    (ConfigurationKeys.FeatureFlags.OpenTelemetryEnabled, isActivityListenerEnabled ? "1" : "0"));

                var errorLog = new OverrideErrorLog();
                var settings = new TracerSettings(source, NullConfigurationTelemetry.Instance, errorLog);

                settings.PropagationStyleExtract.Should().BeEquivalentTo(expected);

                errorLog.ShouldHaveExpectedOtelMetric(GetExpectedOtelPropagationMetrics(value ?? legacyValue ?? fallbackValue, otelValue));
            }
        }

        [Theory]
        // Values with no supported propagator are reported as invalid instead
        [InlineData(null, "not-a-propagator", null)]
        [InlineData(null, "jaeger,ottrace", null)]
        [InlineData(null, "tracecontext,baggage,Jaeger,b3,XRay", "Jaeger,XRay")]
        [InlineData(null, "tracecontext,none", null)]
        [InlineData(null, "tracecontext,baggage", null)]
        [InlineData("tracecontext", "tracecontext,jaeger", "jaeger")]
        public void PropagationStyleUnsupportedOtelPropagatorsWarning(string fallbackValue, string otelValue, string expectedWarningValue)
        {
            var source = CreateConfigurationSource(
                ("DD_TRACE_PROPAGATION_STYLE", fallbackValue),
                (ConfigurationKeys.OpenTelemetry.Propagators, otelValue));

            ShouldWarnAboutUnsupportedOtelPropagators(source, expectedWarningValue);
        }

        [Fact]
        public void PropagationStyleUnsupportedOtelPropagatorsWarningUsesSelectedSource()
        {
            // The highest-priority source has no supported propagator, so the lower-priority one is used
            var source = new CompositeConfigurationSource
            {
                new NameValueConfigurationSource(new() { { ConfigurationKeys.OpenTelemetry.Propagators, "jaeger" } }),
                new NameValueConfigurationSource(new() { { ConfigurationKeys.OpenTelemetry.Propagators, "tracecontext,xray" } }),
            };

            var settings = ShouldWarnAboutUnsupportedOtelPropagators(source, "xray");

            settings.PropagationStyleInject.Should().BeEquivalentTo("tracecontext");
            settings.PropagationStyleExtract.Should().BeEquivalentTo("tracecontext");
        }

        [Theory]
        [InlineData("jaeger")]
        [InlineData("jaeger,xray")]
        public void PropagationStyleInvalidOtelPropagatorsWarnOnceThroughCompositeSource(string otelValue)
        {
            var source = new CompositeConfigurationSource
            {
                new NameValueConfigurationSource(new() { { ConfigurationKeys.OpenTelemetry.Propagators, otelValue } }),
            };
            var errorLog = new OverrideErrorLog();
            var settings = new TracerSettings(source, NullConfigurationTelemetry.Instance, errorLog);

            settings.PropagationStyleInject.Should().BeEquivalentTo("Datadog", "tracecontext", "baggage");
            settings.PropagationStyleExtract.Should().BeEquivalentTo("Datadog", "tracecontext", "baggage");

            var log = new Mock<IDatadogLogger>();
            errorLog.Clone().ProcessAndClearActions(log.Object, new MetricsTelemetryCollector());
            log.Verify(
                l => l.Warning(
                    "OpenTelemetry configuration {OpenTelemetryConfiguration} is invalid.",
                    ConfigurationKeys.OpenTelemetry.Propagators,
                    It.IsAny<int>(),
                    It.IsAny<string>()),
                Times.Once());
            errorLog.ShouldHaveExpectedOtelMetric(
                Count.OpenTelemetryConfigInvalid,
                ConfigurationKeys.OpenTelemetry.Propagators.ToLowerInvariant(),
                "dd_trace_propagation_style");
        }

        [Theory]
        [MemberData(nameof(StringTestCases), "", Strings.AllowEmpty)]
        public void TraceMethods(string value, string expected)
        {
            var source = CreateConfigurationSource((ConfigurationKeys.TraceMethods, value));
            var settings = new TracerSettings(source);

            settings.TraceMethods.Should().Be(expected);
        }

        [Theory]
        [InlineData("", TagPropagation.OutgoingTagPropagationHeaderMaxLength)]
        [InlineData(null, TagPropagation.OutgoingTagPropagationHeaderMaxLength)]
        [InlineData("invalid", TagPropagation.OutgoingTagPropagationHeaderMaxLength)]
        [InlineData("512", 512)]
        [InlineData("513", TagPropagation.OutgoingTagPropagationHeaderMaxLength)]
        [InlineData("0", 0)]
        [InlineData("-1", TagPropagation.OutgoingTagPropagationHeaderMaxLength)]
        public void OutgoingTagPropagationHeaderMaxLength(string value, int expected)
        {
            var source = CreateConfigurationSource((ConfigurationKeys.TagPropagation.HeaderMaxLength, value));
            var settings = new TracerSettings(source);

            settings.OutgoingTagPropagationHeaderMaxLength.Should().Be(expected);
        }

        [Theory]
        [InlineData("test1", "test2", "test1")]
        [InlineData(null, "test2", "test2")]
        [InlineData("", "test2", "")]
        [InlineData(null, null, null)]
        public void IpHeader(string value, string fallbackValue, string expected)
        {
            var source = CreateConfigurationSource(
                (ConfigurationKeys.IpHeader, value),
                (ConfigurationKeys.AppSec.CustomIpHeader, fallbackValue));
            var settings = new TracerSettings(source);

            settings.IpHeader.Should().Be(expected);
        }

        [Theory]
        [MemberData(nameof(BooleanTestCases), false)]
        public void IpHeaderEnabled(string value, bool expected)
        {
            var source = CreateConfigurationSource((ConfigurationKeys.IpHeaderEnabled, value));
            var settings = new TracerSettings(source);

            settings.IpHeaderEnabled.Should().Be(expected);
        }

        [Theory]
        [MemberData(nameof(BooleanTestCases), true)]
        public void IsDataStreamsMonitoringEnabled(string value, bool expected)
        {
            var source = CreateConfigurationSource((ConfigurationKeys.DataStreamsMonitoring.Enabled, value));
            var settings = new TracerSettings(source);

            settings.IsDataStreamsMonitoringEnabled.Should().Be(expected);
        }

        [Theory]
        [MemberData(nameof(BooleanTestCases), false)]
        public void IsDataStreamsLegacyHeadersEnabled(string value, bool expected)
        {
            var source = CreateConfigurationSource((ConfigurationKeys.DataStreamsMonitoring.LegacyHeadersEnabled, value));
            var settings = new TracerSettings(source);

            settings.IsDataStreamsLegacyHeadersEnabled.Should().Be(expected);
        }

        [Theory]
        [MemberData(nameof(BooleanTestCases), false)]
        public void IsDataStreamsLegacyEncodingBehaviorEnabled(string value, bool expected)
        {
            var source = CreateConfigurationSource((ConfigurationKeys.DataStreamsMonitoring.LegacyEncodingBehaviorEnabled, value));
            var settings = new TracerSettings(source);

            settings.IsDataStreamsLegacyEncodingBehaviorEnabled.Should().Be(expected);
        }

        [Theory]
        [InlineData("1", true)]
        [InlineData("0", false)]
        [InlineData(null, false)]
        public void IsDataStreamsSchemaExtractionEnabled(string dataStreamsEnabled, bool expected)
        {
            var source = CreateConfigurationSource((ConfigurationKeys.DataStreamsMonitoring.Enabled, dataStreamsEnabled));
            var settings = new TracerSettings(source);

            settings.IsDataStreamsSchemaExtractionEnabled.Should().Be(expected);
        }

        [Theory]
        [MemberData(nameof(BooleanTestCases), false)]
        public void IsRareSamplerEnabled(string value, bool expected)
        {
            var source = CreateConfigurationSource((ConfigurationKeys.RareSamplerEnabled, value));
            var settings = new TracerSettings(source);

            settings.IsRareSamplerEnabled.Should().Be(expected);
        }

        [Theory]
        [InlineData("value", true)]
        [InlineData("", false)]
        [InlineData(null, false)]
        public void IsRunningInAzureAppService(string value, bool expected)
        {
            var source = CreateConfigurationSource((PlatformKeys.AzureAppService.SiteNameKey, value));
            var settings = new TracerSettings(source);

            settings.IsRunningInAzureAppService.Should().Be(expected);
        }

        [Theory]
        [InlineData("value", true)]
        [InlineData("", false)]
        [InlineData(null, false)]
        public void IsRunningInAzureFunctions(string value, bool expected)
        {
            var source = CreateConfigurationSource(
                (PlatformKeys.AzureAppService.SiteNameKey, value),
                (PlatformKeys.AzureFunctions.FunctionsWorkerRuntime, value),
                (PlatformKeys.AzureFunctions.FunctionsExtensionVersion, value));

            var settings = new TracerSettings(source);

            settings.IsRunningInAzureFunctions.Should().Be(expected);
        }

        // The HttpClientExcludedUrlSubstrings tests rely on Lambda.Create() which uses environment variables
        // See TracerSettingsServerlessTests for tests which rely on environment variables

        [Theory]
        [InlineData("", DbmPropagationLevel.Disabled, false)]              // empty string defaults to disabled
        [InlineData(null, DbmPropagationLevel.Disabled, false)]            // null defaults to disabled
        [InlineData("      ", DbmPropagationLevel.Disabled, false)]        // whitespace defaults to disabled
        [InlineData("invalid", DbmPropagationLevel.Disabled, false)]       // invalid input
        [InlineData("full", DbmPropagationLevel.Full, false)]                              // exact match
        [InlineData("service", DbmPropagationLevel.Service, false)]                      // exact match
        [InlineData("dynamic_service", DbmPropagationLevel.Service, true)]       // exact match
        [InlineData("disabled", DbmPropagationLevel.Disabled, false)]                    // exact match
        [InlineData("Disabled", DbmPropagationLevel.Disabled, false)]                    // case insenstive
        [InlineData("SERVICE", DbmPropagationLevel.Service, false)]                      // case insensitive
        [InlineData("FuLl", DbmPropagationLevel.Full, false)]                            // case insensitive
        [InlineData("DYNAMIC_SERVICE", DbmPropagationLevel.Service, true)]       // case insensitive
        [InlineData("Dynamic_Service", DbmPropagationLevel.Service, true)]       // case insensitive
        [InlineData(" service", DbmPropagationLevel.Service, false)]                     // trim whitespace
        [InlineData("service ", DbmPropagationLevel.Service, false)]                     // trim whitespace
        [InlineData("full   ", DbmPropagationLevel.Full, false)]                         // trim whitespace
        [InlineData("     disabled", DbmPropagationLevel.Disabled, false)]               // trim whitespace
        [InlineData(" dynamic_service ", DbmPropagationLevel.Service, true)]     // trim whitespace
        [InlineData("s e r v i c e", DbmPropagationLevel.Disabled, false)]               // invalid input
        public void DbmPropagationMode(string value, object expected, bool injectBaseHash)
        {
            var source = CreateConfigurationSource((ConfigurationKeys.DbmPropagationMode, value));
            var settings = new TracerSettings(source);

            settings.DbmPropagationMode.Should().Be((DbmPropagationLevel)expected);
            settings.DbmInjectSqlBasehash.Should().Be(injectBaseHash);
        }

        [Theory]
        [MemberData(nameof(BooleanTestCases), true)]
        public void TraceId128BitGenerationEnabled(string value, bool expected)
        {
            var source = CreateConfigurationSource((ConfigurationKeys.FeatureFlags.TraceId128BitGenerationEnabled, value));
            var settings = new TracerSettings(source);

            settings.TraceId128BitGenerationEnabled.Should().Be(expected);

            // Additional behavior: Ensure that TraceId128BitLoggingEnabled is configured to the same value as TraceId128BitGenerationEnabled
            settings.TraceId128BitLoggingEnabled.Should().Be(expected);
        }

        [Theory]
        [MemberData(nameof(BooleanTestCases), true)]
        public void TraceId128BitLoggingEnabled(string value, bool expected)
        {
            var source = CreateConfigurationSource((ConfigurationKeys.FeatureFlags.TraceId128BitLoggingEnabled, value));
            var settings = new TracerSettings(source);

            settings.TraceId128BitLoggingEnabled.Should().Be(expected);
        }

        [Theory]
        [PairwiseData]
        public void IsRemoteConfigurationAvailable_AzureAppService(bool? overrideValue, bool isRunningInAas)
        {
            var configPairs = new List<(string, string)>();

            if (overrideValue != null)
            {
                configPairs.Add((ConfigurationKeys.Rcm.RemoteConfigurationEnabled, overrideValue.Value ? "1" : "0"));
            }

            if (isRunningInAas)
            {
                configPairs.Add((PlatformKeys.AzureAppService.SiteNameKey, "site-name"));
            }

            var settings = new TracerSettings(CreateConfigurationSource(configPairs.ToArray()));

            // Default is "rcm is enabled" and "we're not in AAS"
            var expected = (overrideValue ?? true) && !isRunningInAas;
            settings.IsRemoteConfigurationAvailable.Should().Be(expected);
        }

        [Fact]
        public void RecordsTelemetryAboutTfm()
        {
            var telemetry = new ConfigurationTelemetry();
            var tracerSettings = new TracerSettings(NullConfigurationSource.Instance, telemetry);
            var data = telemetry.GetIncrementalData();
            var value = data
                       .GroupBy(x => x.Name)
                       .Should()
                       .ContainSingle(x => x.Key == ConfigTelemetryData.ManagedTracerTfm)
                       .Which
                       .OrderByDescending(x => x.SeqId)
                       .First();

#if NET6_0_OR_GREATER
            var expected = "net6.0";
#elif NETCOREAPP3_1_OR_GREATER
            var expected = "netcoreapp3.1";
#elif NETCOREAPP2_1_OR_GREATER || NETSTANDARD2_0
            var expected = "netstandard2.0";
#elif NETFRAMEWORK
            var expected = "net461";
#else
            #error Unexpected TFM
#endif
            value.Value.Should().Be(expected);
        }

        [Theory]
        // null, empty, whitespace
        [InlineData(null, true, true, "")]
        [InlineData("", true, true, "")]
        [InlineData("  ", true, true, "")]
        // no normalization
        [InlineData("my-tag", true, true, "my-tag")]
        [InlineData("my.tag", true, true, "my.tag")]
        [InlineData("my tag", true, true, "my tag")]
        [InlineData("my/!*&tag", true, true, "my/!*&tag")]
        [InlineData("1my-tag", true, false, null)]
        // opt-in to previous behavior: normalize, but keep spaces
        [InlineData("my-tag", false, true, "my-tag")]
        [InlineData("my.tag", false, true, "my_tag")]
        [InlineData("my tag", false, true, "my tag")]
        [InlineData("my:/!*&tag", false, true, "my:/___tag")]
        [InlineData("1my-tag", false, false, null)]
        public void InitializeHeaderTag(string tagName, bool headerTagsNormalizationFixEnabled, bool expectedValid, string expectedTagName)
        {
            MutableSettings.InitializeHeaderTag(tagName, headerTagsNormalizationFixEnabled, out var finalTagName)
                          .Should()
                          .Be(expectedValid);

            finalTagName.Should().Be(expectedTagName);
        }

        [Fact]
        public void OnlyHasReadOnlyProperties()
        {
            const BindingFlags flags = BindingFlags.Instance | BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.FlattenHierarchy;

            var type = typeof(TracerSettings);

            using var scope = new AssertionScope();

            var properties = type.GetProperties(flags);
            foreach (var propertyInfo in properties)
            {
                if (propertyInfo.CanWrite)
                {
                    propertyInfo.SetMethod!.ReturnParameter!.GetRequiredCustomModifiers()
                                .Should()
                                .ContainSingle(m => m.FullName == "System.Runtime.CompilerServices.IsExternalInit", $"{propertyInfo.Name} should be read only or init only");
                }
            }

            var fields = type.GetFields(flags);
            foreach (var field in fields)
            {
                field.IsInitOnly.Should().BeTrue($"{field.Name} should be read only");
            }
        }

        [Fact]
        public void RecordsDisabledSettingsInTelemetry()
        {
            var source = new NameValueConfigurationSource(new()
            {
                { "DD_TRACE_FOO_ENABLED", "true" },
                { "DD_TRACE_FOO_ANALYTICS_ENABLED", "true" },
                { "DD_TRACE_FOO_ANALYTICS_SAMPLE_RATE", "0.2" },
                { "DD_TRACE_BAR_ENABLED", "false" },
                { "DD_TRACE_BAR_ANALYTICS_ENABLED", "false" },
                { "DD_BAZ_ENABLED", "false" },
                { "DD_BAZ_ANALYTICS_ENABLED", "false" },
                { "DD_BAZ_ANALYTICS_SAMPLE_RATE", "0.6" },
                { "DD_TRACE_Kafka_ENABLED", "true" },
                { "DD_TRACE_Kafka_ANALYTICS_ENABLED", "true" },
                { "DD_TRACE_Kafka_ANALYTICS_SAMPLE_RATE", "0.2" },
                { "DD_TRACE_GraphQL_ENABLED", "false" },
                { "DD_TRACE_GraphQL_ANALYTICS_ENABLED", "false" },
                { "DD_Wcf_ENABLED", "false" },
                { "DD_Wcf_ANALYTICS_ENABLED", "false" },
                { "DD_Wcf_ANALYTICS_SAMPLE_RATE", "0.2" },
                { "DD_Msmq_ENABLED", "true" },
                { "DD_TRACE_stackexchangeredis_ENABLED", "false" },
                { ConfigurationKeys.DisabledIntegrations, "foobar;MongoDb;Msmq" },
            });

            var expected = new[] { "MongoDb", "Msmq", "GraphQL", "Wcf", "StackExchangeRedis" };

            var telemetry = new ConfigurationTelemetry();
            _ = new TracerSettings(source, telemetry, new());

            var config = telemetry
                        .Should()
                        .BeOfType<ConfigurationTelemetry>()
                        .Subject;

            var entry = config.GetQueueForTesting()
                              .Where(x => x.Key == ConfigurationKeys.DisabledIntegrations)
                              .OrderByDescending(x => x.SeqId)
                              .Should()
                              .HaveCountGreaterThan(0)
                              .And.Subject.First();

            entry.Key.Should().Be(ConfigurationKeys.DisabledIntegrations);
            entry.StringValue.Should().NotBeNullOrEmpty();
            entry.StringValue!.Split(';')
                  .Should()
                  .Contain(expected);
        }

        [Theory]
        [MemberData(nameof(BooleanTestCases), false)]
        public void InferredProxySpansEnabled(string value, bool expected)
        {
            var source = CreateConfigurationSource((ConfigurationKeys.FeatureFlags.InferredProxySpansEnabled, value));
            var settings = new TracerSettings(source);

            settings.InferredProxySpansEnabled.Should().Be(expected);
        }

        [Theory]
        [InlineData("", new string[0])]
        [InlineData("code,status,path,line", new[] { "code", "status", "path", "line" })]
        [InlineData("trailing_comma,code,status,", new[] { "trailing_comma", "code", "status" })]
        [InlineData(",leading_comma,code,status", new[] { "leading_comma", "code", "status" })]
        [InlineData(", with_whitespace  ,code,status,path", new[] { "with_whitespace", "code", "status", "path" })]
        [InlineData("code,code,status ,path,path", new[] { "code", "status", "path" })] // Test deduplication
        public void GraphQlErrorExtensions(string value, string[] expected)
        {
            var source = CreateConfigurationSource((ConfigurationKeys.GraphQLErrorExtensions, value));
            var settings = new TracerSettings(source);

            settings.GraphQLErrorExtensions.Should().BeEquivalentTo(expected);
        }

        [Theory]
        [MemberData(nameof(BooleanTestCases), false)]
        public void OpenTelemetryMetricsEnabled(string value, bool expected)
        {
            var source = CreateConfigurationSource((ConfigurationKeys.FeatureFlags.OpenTelemetryMetricsEnabled, value));
            var settings = new TracerSettings(source);

            settings.OpenTelemetryMetricsEnabled.Should().Be(expected);
        }

        [Theory]
        [InlineData(null, "otlp", true)]
        [InlineData("otlp", "otlp", true)]
        [InlineData("none", "none", false)]
        [InlineData("console", "console", false)]
        [InlineData("invalid", "invalid", false)]
        [InlineData("prometheus", "prometheus", false)]
        public void OtelMetricsExporterEnabled(string value, string expected, bool enabled)
        {
            var source = CreateConfigurationSource((ConfigurationKeys.OpenTelemetry.MetricsExporter, value));
            var telemetry = new ConfigurationTelemetry();
            var settings = new TracerSettings(source, telemetry, new());

            var entries = telemetry.GetQueueForTesting()
                                   .Where(e => e is { Key: ConfigurationKeys.OpenTelemetry.MetricsExporter })
                                   .OrderByDescending(e => e.SeqId)
                                   .ToList();

            entries[0].StringValue.Should().Be(expected);
            settings.OtelMetricsExporterEnabled.Should().Be(enabled);
        }

        [Theory]
        [InlineData("otlp", true, true)] // OTLP export: explicit true is honored
        [InlineData(null, true, false)] // non-OTLP export: explicit true is forced back to false
        [InlineData(null, false, false)] // non-OTLP export: explicit false stays false
        public void OtelTracesSpanMetricsEnabled_ForcedFalseWhenNotOtlpTraceExport(string tracesExporter, bool explicitValue, bool expected)
        {
            var source = CreateConfigurationSource(
                (ConfigurationKeys.OpenTelemetry.TracesExporter, tracesExporter),
                (ConfigurationKeys.OpenTelemetry.TracesSpanMetricsEnabled, explicitValue.ToString()));
            var telemetry = new ConfigurationTelemetry();
            var settings = new TracerSettings(source, telemetry, new());

            settings.OtelTracesSpanMetricsEnabled.Should().Be(expected);

            var entries = telemetry.GetQueueForTesting()
                                   .Where(e => e is { Key: ConfigurationKeys.OpenTelemetry.TracesSpanMetricsEnabled })
                                   .OrderByDescending(e => e.SeqId)
                                   .ToList();

            // the originally-configured value, before the override is applied
            entries.Should().ContainSingle(e => e.Origin == ConfigurationOrigins.Code)
                   .Which.BoolValue.Should().Be(explicitValue);

            var forcedFalse = explicitValue && !expected;
            entries.Any(e => e.Origin == ConfigurationOrigins.Calculated && e.BoolValue == false).Should().Be(forcedFalse);
        }

        [Theory]
        [CombinatorialData]
        public void OtelTracesSpanMetricsEnabled_DisabledByDefault([CombinatorialValues(null, "none", "otlp")] string tracesExporter, bool otelSemanticsEnabled)
        {
            var source = CreateConfigurationSource(
                (ConfigurationKeys.OpenTelemetry.TracesExporter, tracesExporter),
                (ConfigurationKeys.FeatureFlags.OpenTelemetryMetricsEnabled, "true"),
                (ConfigurationKeys.OpenTelemetry.OtelSemanticsEnabled, otelSemanticsEnabled ? "true" : "false"));
            var settings = new TracerSettings(source);

            settings.OtelTracesSpanMetricsEnabled.Should().BeFalse();
        }

        [Theory]
        [InlineData(null, 10000)]
        [InlineData("5000", 5000)]  // User custom value
        [InlineData("60000", 60000)]  // OTel spec default
        public void OtelMetricExportIntervalCustomValues(string value, int expected)
        {
            var source = CreateConfigurationSource((ConfigurationKeys.OpenTelemetry.MetricExportIntervalMs, value));
            var settings = new TracerSettings(source);
            settings.OtelMetricExportIntervalMs.Should().Be(expected);
        }

        [Theory]
        [InlineData(null, 2000)]   // Default
        [InlineData("5000", 5000)] // User custom value
        [InlineData("1", 1)]
        [InlineData("0", 2000)]    // Invalid (not > 0) falls back to default
        [InlineData("-100", 2000)] // Invalid (not > 0) falls back to default
        [InlineData("not-a-number", 2000)] // Invalid falls back to default
        public void OpenTelemetryMetricsCardinalityLimit(string value, int expected)
        {
            var source = CreateConfigurationSource((ConfigurationKeys.FeatureFlags.OpenTelemetryMetricsCardinalityLimit, value));
            var settings = new TracerSettings(source);
            settings.OpenTelemetryMetricsCardinalityLimit.Should().Be(expected);
        }

        [Theory]
        [InlineData(null, 7500)]
        [InlineData("3000", 3000)]  // User custom value
        [InlineData("30000", 30000)]  // OTel spec default
        public void OtelMetricExportTimeoutCustomValues(string value, int expected)
        {
            var source = CreateConfigurationSource((ConfigurationKeys.OpenTelemetry.MetricExportTimeoutMs, value));
            var settings = new TracerSettings(source);

            settings.OtelMetricExportTimeoutMs.Should().Be(expected);
        }

        [Theory]
        [InlineData("DELTA", OtlpTemporalityPreference.Delta)]
        [InlineData("cumulative", OtlpTemporalityPreference.Cumulative)]
        [InlineData("loWmemOry", OtlpTemporalityPreference.LowMemory)]
        [InlineData(null, OtlpTemporalityPreference.Delta)]
        [InlineData("bad-value", OtlpTemporalityPreference.Delta)]
        public void OtlpMetricsTemporalityPreference(string value, object expected)
        {
            var source = CreateConfigurationSource((ConfigurationKeys.OpenTelemetry.ExporterOtlpMetricsTemporalityPreference, value));
            var settings = new TracerSettings(source);

            settings.OtlpMetricsTemporalityPreference.Should().Be((OtlpTemporalityPreference)expected);
        }

        [Theory]
        [MemberData(nameof(BooleanTestCases), false)]
        public void PartialFlushEnabled(string value, bool expected)
        {
            var source = CreateConfigurationSource(("DD_TRACE_PARTIAL_FLUSH_ENABLED", value));
            var settings = new TracerSettings(source);
            settings.PartialFlushEnabled.Should().Be(expected);
        }

        [Theory]
        [InlineData("", 500)]
        [InlineData("200", 200)]
        [InlineData("1", 1)]
        [InlineData("0", 500)]
        [InlineData("-200", 500)]
        public void PartialFlushMinSpans(string value, int expected)
        {
            var source = CreateConfigurationSource(("DD_TRACE_PARTIAL_FLUSH_MIN_SPANS", value));
            var settings = new TracerSettings(source);
            settings.PartialFlushMinSpans.Should().Be(expected);
        }

        [Theory]
        [InlineData("api-key=secret,auth=token", null, new[] { "api-key=secret", "auth=token" })]
        [InlineData(null, "key1 = value1 , key2 = value2 ", new[] { "key1=value1", "key2=value2" })]
        [InlineData("valid=value,invalid-no-equals,another=valid", "fallback-key=fallback-value", new[] { "valid=value", "another=valid" })]
        public void OtlpLogsHeadersParsing(string primaryValue, string fallbackValue, string[] expected)
        {
            var source = CreateConfigurationSource(
                (ConfigurationKeys.OpenTelemetry.ExporterOtlpLogsHeaders, primaryValue),
                (ConfigurationKeys.OpenTelemetry.ExporterOtlpHeaders, fallbackValue));
            var settings = new TracerSettings(source);

            settings.OtlpLogsHeaders.Should().BeEquivalentTo(expected.ToDictionary(v => v.Split('=').First(), v => v.Split('=').Last()));
        }

        [Theory]
        [InlineData(null, 10000)]
        [InlineData("5000", 5000)]  // User custom value
        [InlineData("30000", 30000)]  // OTel spec default
        public void OtlpLogsTimeoutMs(string logsTimeout, int expected)
        {
            var source = CreateConfigurationSource((ConfigurationKeys.OpenTelemetry.ExporterOtlpLogsTimeoutMs, logsTimeout));
            var settings = new TracerSettings(source);

            settings.OtlpLogsTimeoutMs.Should().Be(expected);
        }

        [Theory]
        [InlineData("5000", null, 5000)]   // Logs-specific value takes precedence
        [InlineData(null, "15000", 15000)] // Falls back to general timeout
        [InlineData(null, null, 10000)]    // Uses default
        public void OtlpLogsTimeoutMsFallback(string logsTimeout, string generalTimeout, int expected)
        {
            var source = CreateConfigurationSource(
                (ConfigurationKeys.OpenTelemetry.ExporterOtlpLogsTimeoutMs, logsTimeout),
                (ConfigurationKeys.OpenTelemetry.ExporterOtlpTimeoutMs, generalTimeout));
            var settings = new TracerSettings(source);

            settings.OtlpLogsTimeoutMs.Should().Be(expected);
        }

        [Theory]
        [MemberData(nameof(BooleanTestCases), true)]
        public void ProcessTagsEnabled(string value, bool expected)
        {
            var source = CreateConfigurationSource((ConfigurationKeys.PropagateProcessTags, value));
            var settings = new TracerSettings(source);

            settings.PropagateProcessTags.Should().Be(expected);
        }

        [Theory]
        [InlineData(null, new string[0])]
        [InlineData("none", new string[0])]
        [InlineData("DD_TAGS", new[] { "DD_TAGS" })]
        [InlineData("DD_TAGS,OTHER_FEATURE", new[] { "DD_TAGS", "OTHER_FEATURE" })]
        [InlineData(" DD_TAGS , OTHER_FEATURE ", new[] { "DD_TAGS", "OTHER_FEATURE" })]
        [InlineData("DD_TAGS, OTHER_FEATURE", new[] { "DD_TAGS", "OTHER_FEATURE" })]
        [InlineData("DD_TAGS ,OTHER_FEATURE", new[] { "DD_TAGS", "OTHER_FEATURE" })]
        public void ExperimentalFeaturesEnabled_ParsesAndTrimsEntries(string value, string[] expected)
        {
            var source = CreateConfigurationSource((ConfigurationKeys.ExperimentalFeaturesEnabled, value));
            var settings = new TracerSettings(source);

            settings.ExperimentalFeaturesEnabled.Should().BeEquivalentTo(expected);
        }

        private static IEnumerable<(Count? Metric, string OtelSetting, string DdSetting)> GetExpectedOtelPropagationMetrics(string ddValue, string otelValue)
        {
            var otelSetting = ConfigurationKeys.OpenTelemetry.Propagators.ToLowerInvariant();
            var ddSetting = "DD_TRACE_PROPAGATION_STYLE".ToLowerInvariant();

            if (otelValue is null)
            {
                yield break;
            }

            var propagators = otelValue.Split(',')
                                       .Select(s => s.Trim())
                                       .Where(s => s.Length > 0)
                                       .ToArray();
            var hasSupportedPropagator = propagators.Any(IsSupportedOtelPropagator);

            if (ddValue is not null && hasSupportedPropagator)
            {
                yield return (Count.OpenTelemetryConfigHiddenByDatadogConfig, otelSetting, ddSetting);
            }

            if (propagators.Length == 0 || !propagators.All(IsSupportedOtelPropagator))
            {
                yield return (Count.OpenTelemetryConfigInvalid, otelSetting, ddSetting);
            }

            static bool IsSupportedOtelPropagator(string propagator)
                => SpanContextPropagatorFactory.GetPropagator(propagator) is not null
                || string.Equals(propagator, "none", StringComparison.OrdinalIgnoreCase);
        }

        private static TracerSettings ShouldWarnAboutUnsupportedOtelPropagators(IConfigurationSource source, string expectedWarningValue)
        {
            var errorLog = new OverrideErrorLog();
            var settings = new TracerSettings(source, NullConfigurationTelemetry.Instance, errorLog);

            var log = new Mock<IDatadogLogger>();
            errorLog.ProcessAndClearActions(log.Object, new MetricsTelemetryCollector());

            log.Verify(
                l => l.Warning(
                    It.Is<string>(s => s.Contains("unsupported values")),
                    ConfigurationKeys.OpenTelemetry.Propagators,
                    It.Is<string>(v => expectedWarningValue == null || v == expectedWarningValue),
                    It.IsAny<int>(),
                    It.IsAny<string>()),
                expectedWarningValue is null ? Times.Never() : Times.Once());

            return settings;
        }
    }
}
