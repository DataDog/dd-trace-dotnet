// <copyright file="OtlpMapperTests.cs" company="Datadog">
// Unless explicitly stated otherwise all files in this repository are licensed under the Apache 2 License.
// This product includes software developed at Datadog (https://www.datadoghq.com/). Copyright 2017 Datadog, Inc.
// </copyright>

#nullable enable

using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using Datadog.Trace.Agent;
using Datadog.Trace.Agent.MessagePack;
using Datadog.Trace.Configuration;
using Datadog.Trace.FeatureFlags;
using Datadog.Trace.OpenTelemetry;
using Datadog.Trace.OpenTelemetry.Common;
using Datadog.Trace.OpenTelemetry.Traces;
using Datadog.Trace.Sampling;
using Datadog.Trace.TestHelpers.TestTracer;
using Datadog.Trace.Tests.Util;
using FluentAssertions;
using Moq;
using Xunit;
using static Datadog.Trace.Tests.OpenTelemetry.Traces.OtlpTraceTestHelpers;

namespace Datadog.Trace.Tests.OpenTelemetry;

public class OtlpMapperTests
{
    [Fact]
    public void EmitResourceAttributes_EmitsServiceName()
    {
        var traceChunk = CreateTraceChunk();
        var attributes = new List<KeyValue>();
        OtlpMapper.EmitResourceAttributesFromTraceChunk(in traceChunk, kv => attributes.Add(kv));

        // Uses underlying StubDatadogTracer, so Tracer.DefaultServiceName is "stub-service"
        attributes.Should().Contain(kv => kv.Key == "service.name" && (string)kv.Value! == "stub-service");
    }

    [Fact]
    public void EmitResourceAttributes_EmitsFallbackServiceName_WhenDefaultServiceNameIsNull()
    {
        var span = CreateSpan();
        var spans = new SpanCollection(new[] { span });
        var traceChunk = new TraceChunkModel(spans, span);
        var attributes = new List<KeyValue>();
        OtlpMapper.EmitResourceAttributesFromTraceChunk(in traceChunk, kv => attributes.Add(kv));

        attributes.Should().Contain(kv => kv.Key == "service.name" && (string)kv.Value! == "unknown_service:dotnet");
    }

    [Fact]
    public void EmitResourceAttributes_EmitsServiceVersion_WhenPresent()
    {
        var traceChunk = CreateTraceChunk(serviceVersion: "1.2.3");
        var attributes = new List<KeyValue>();
        OtlpMapper.EmitResourceAttributesFromTraceChunk(in traceChunk, kv => attributes.Add(kv));

        attributes.Should().Contain(kv => kv.Key == "service.version" && (string)kv.Value! == "1.2.3");
    }

    [Fact]
    public void EmitResourceAttributes_OmitsServiceVersion_WhenNull()
    {
        var traceChunk = CreateTraceChunk();
        var attributes = new List<KeyValue>();
        OtlpMapper.EmitResourceAttributesFromTraceChunk(in traceChunk, kv => attributes.Add(kv));

        attributes.Should().NotContain(kv => kv.Key == "service.version");
    }

    [Fact]
    public void EmitResourceAttributes_EmitsEnvironment_WhenPresent()
    {
        var traceChunk = CreateTraceChunk(environment: "production");
        var attributes = new List<KeyValue>();
        OtlpMapper.EmitResourceAttributesFromTraceChunk(in traceChunk, kv => attributes.Add(kv));

        attributes.Should().Contain(kv => kv.Key == "deployment.environment.name" && (string)kv.Value! == "production");
    }

    [Fact]
    public void EmitResourceAttributes_OmitsEnvironment_WhenNull()
    {
        var traceChunk = CreateTraceChunk();
        var attributes = new List<KeyValue>();
        OtlpMapper.EmitResourceAttributesFromTraceChunk(in traceChunk, kv => attributes.Add(kv));

        attributes.Should().NotContain(kv => kv.Key == "deployment.environment.name");
    }

    [Fact]
    public void EmitResourceAttributes_EmitsTelemetrySdkAttributes()
    {
        var traceChunk = CreateTraceChunk();
        var attributes = new List<KeyValue>();
        OtlpMapper.EmitResourceAttributesFromTraceChunk(in traceChunk, kv => attributes.Add(kv));

        attributes.Should().Contain(kv => kv.Key == "telemetry.sdk.name" && (string)kv.Value! == TracerConstants.TelemetrySdkName);
        attributes.Should().Contain(kv => kv.Key == "telemetry.sdk.language" && (string)kv.Value! == TracerConstants.Language);
        attributes.Should().Contain(kv => kv.Key == "telemetry.sdk.version" && (string)kv.Value! == TracerConstants.SemanticVersion);
    }

    [Fact]
    public async Task EmitResourceAttributes_EmitsGitCommitSha_WhenPresent()
    {
        await using var tracer = CreateTracerWithGitMetadata(commitSha: "abc123", repositoryUrl: "https://github.com/example/repo");
        using var scope = tracer.StartActive("test-operation");
        var span = (Span)scope.Span;
        var traceChunk = new TraceChunkModel(new SpanCollection(new[] { span }));
        var attributes = new List<KeyValue>();
        OtlpMapper.EmitResourceAttributesFromTraceChunk(in traceChunk, kv => attributes.Add(kv));

        attributes.Should().Contain(kv => kv.Key == "git.commit.sha" && (string)kv.Value! == "abc123");
    }

    [Fact]
    public void EmitResourceAttributes_OmitsGitCommitSha_WhenNull()
    {
        var traceChunk = CreateTraceChunk();
        var attributes = new List<KeyValue>();
        OtlpMapper.EmitResourceAttributesFromTraceChunk(in traceChunk, kv => attributes.Add(kv));

        attributes.Should().NotContain(kv => kv.Key == "git.commit.sha");
    }

    [Fact]
    public async Task EmitResourceAttributes_EmitsGitRepositoryUrl_WhenPresent()
    {
        await using var tracer = CreateTracerWithGitMetadata(commitSha: "abc123", repositoryUrl: "https://github.com/example/repo");
        using var scope = tracer.StartActive("test-operation");
        var span = (Span)scope.Span;
        var traceChunk = new TraceChunkModel(new SpanCollection(new[] { span }));
        var attributes = new List<KeyValue>();
        OtlpMapper.EmitResourceAttributesFromTraceChunk(in traceChunk, kv => attributes.Add(kv));

        attributes.Should().Contain(kv => kv.Key == "git.repository_url" && (string)kv.Value! == "https://github.com/example/repo");
    }

    [Fact]
    public void EmitResourceAttributes_OmitsGitRepositoryUrl_WhenNull()
    {
        var traceChunk = CreateTraceChunk();
        var attributes = new List<KeyValue>();
        OtlpMapper.EmitResourceAttributesFromTraceChunk(in traceChunk, kv => attributes.Add(kv));

        attributes.Should().NotContain(kv => kv.Key == "git.repository_url");
    }

    [Fact]
    public void EmitResourceAttributes_EmitsRuntimeId()
    {
        var traceChunk = CreateTraceChunk();
        var attributes = new List<KeyValue>();
        OtlpMapper.EmitResourceAttributesFromTraceChunk(in traceChunk, kv => attributes.Add(kv));

        attributes.Should().Contain(kv => kv.Key == Tags.RuntimeId && (string)kv.Value! == Tracer.RuntimeId);
    }

    [Fact]
    public void EmitResourceAttributes_EmitsOtlpExportMarker()
    {
        var traceChunk = CreateTraceChunk();
        var attributes = new List<KeyValue>();
        OtlpMapper.EmitResourceAttributesFromTraceChunk(in traceChunk, kv => attributes.Add(kv));

        // reaching this mapper means the payload is leaving over OTLP
        attributes.Should().Contain(kv => kv.Key == Tags.SdkOtlpExport && (string)kv.Value! == "true");
    }

    [Theory]
    [InlineData(true, "otel")]
    [InlineData(false, "datadog")]
    public async Task EmitResourceAttributes_EmitsSdkSemantics(bool otelSemanticsEnabled, string expectedValue)
    {
        var configSource = new DictionaryConfigurationSource(new Dictionary<string, string>
        {
            { ConfigurationKeys.OpenTelemetry.OtelSemanticsEnabled, otelSemanticsEnabled ? "true" : "false" },
        });

        await using var tracer = TracerHelper.Create(new TracerSettings(configSource));
        using var scope = tracer.StartActive("test-operation");
        var span = (Span)scope.Span;
        var traceChunk = new TraceChunkModel(new SpanCollection(new[] { span }));
        var attributes = new List<KeyValue>();
        OtlpMapper.EmitResourceAttributesFromTraceChunk(in traceChunk, kv => attributes.Add(kv));

        attributes.Should().Contain(kv => kv.Key == Tags.SdkSemantics && (string)kv.Value! == expectedValue);
    }

    [Fact]
    public void EmitAttributesFromSpan_EmitsDatadogAttributes()
    {
        var span = CreateSpan();

        var attributes = new List<KeyValue>();
        OtlpMapper.EmitAttributesFromSpan(kv => attributes.Add(kv), CreateSpanModel(span), limit: 128);

        attributes.Should().Contain(kv => kv.Key == "service.name" && (string)kv.Value! == span.ServiceName);
        attributes.Should().Contain(kv => kv.Key == "resource.name" && (string)kv.Value! == span.ResourceName);
        attributes.Should().Contain(kv => kv.Key == "operation.name" && (string)kv.Value! == span.OperationName);
        attributes.Should().Contain(kv => kv.Key == "span.type" && (string)kv.Value! == span.Type);
    }

    [Fact]
    public void EmitAttributesFromSpan_DoesNotEmitDatadogAttributes_WhenOpenTelemetrySemanticsEnabled()
    {
        var span = CreateSpan(openTelemetrySemanticsEnabled: true);

        var attributes = new List<KeyValue>();
        OtlpMapper.EmitAttributesFromSpan(kv => attributes.Add(kv), CreateSpanModel(span), limit: 128);

        attributes.Should().NotContain(kv => kv.Key == "service.name");
        attributes.Should().NotContain(kv => kv.Key == "resource.name");
        attributes.Should().NotContain(kv => kv.Key == "operation.name");
        attributes.Should().NotContain(kv => kv.Key == "span.type");
    }

    [Fact]
    public void EmitAttributesFromSpan_EmitsStringTags()
    {
        var span = CreateSpan();
        span.SetTag("http.method", "GET");
        span.SetTag("http.url", "https://example.com");

        var attributes = new List<KeyValue>();
        OtlpMapper.EmitAttributesFromSpan(kv => attributes.Add(kv), CreateSpanModel(span), limit: 128);

        attributes.Should().Contain(kv => kv.Key == "http.method" && (string)kv.Value! == "GET");
        attributes.Should().Contain(kv => kv.Key == "http.url" && (string)kv.Value! == "https://example.com");
    }

    [Fact]
    public void EmitAttributesFromSpan_EmitsDoubleMetrics()
    {
        var span = CreateSpan();
        span.SetMetric("my.metric", 42.5);

        var attributes = new List<KeyValue>();
        OtlpMapper.EmitAttributesFromSpan(kv => attributes.Add(kv), CreateSpanModel(span), limit: 128);

        attributes.Should().Contain(kv => kv.Key == "my.metric" && (double)kv.Value! == 42.5);
    }

    [Fact]
    public void EmitAttributesFromSpan_EmitsLastParentId_WhenSet()
    {
        var span = CreateSpan();
        span.Context.LastParentId = "0000000000000042";

        var attributes = new List<KeyValue>();
        OtlpMapper.EmitAttributesFromSpan(kv => attributes.Add(kv), CreateSpanModel(span), limit: 128);

        attributes.Should().Contain(kv => kv.Key == Tags.LastParentId && (string)kv.Value! == "0000000000000042");
    }

    [Fact]
    public void EmitAttributesFromSpan_OmitsLastParentId_WhenEmpty()
    {
        var span = CreateSpan();

        var attributes = new List<KeyValue>();
        OtlpMapper.EmitAttributesFromSpan(kv => attributes.Add(kv), CreateSpanModel(span), limit: 128);

        attributes.Should().NotContain(kv => kv.Key == Tags.LastParentId);
    }

    [Fact]
    public void EmitAttributesFromSpan_EmitsRuntimeId_ForTopLevelSpan()
    {
        var span = CreateSpan();

        var attributes = new List<KeyValue>();
        OtlpMapper.EmitAttributesFromSpan(kv => attributes.Add(kv), CreateSpanModel(span), limit: 128);

        attributes.Should().Contain(kv => kv.Key == Tags.RuntimeId && (string)kv.Value! == Tracer.RuntimeId);
    }

    [Fact]
    public void EmitAttributesFromSpan_EmitsOrigin_WhenPresent()
    {
        var span = CreateSpan(origin: "synthetics");

        var spans = new SpanCollection(new[] { span });
        var traceChunk = new TraceChunkModel(spans); // Use the main constructor so Origin is populated from TraceContext
        var spanModel = traceChunk.GetSpanModel(0);

        var attributes = new List<KeyValue>();
        OtlpMapper.EmitAttributesFromSpan(kv => attributes.Add(kv), spanModel, limit: 128);

        attributes.Should().Contain(kv => kv.Key == Tags.Origin && (string)kv.Value! == "synthetics");
    }

    [Fact]
    public void EmitAttributesFromSpan_OmitsOrigin_WhenNull()
    {
        var span = CreateSpan();

        var attributes = new List<KeyValue>();
        OtlpMapper.EmitAttributesFromSpan(kv => attributes.Add(kv), CreateSpanModel(span), limit: 128);

        attributes.Should().NotContain(kv => kv.Key == Tags.Origin);
    }

    [Fact]
    public void EmitAttributesFromSpan_ReturnsZeroDropped_WhenUnderLimit()
    {
        var span = CreateSpan();
        span.SetTag("single.tag", "value");

        var attributes = new List<KeyValue>();
        int droppedCount = OtlpMapper.EmitAttributesFromSpan(kv => attributes.Add(kv), CreateSpanModel(span), limit: 128);

        droppedCount.Should().Be(0);
    }

    [Theory]
    [CombinatorialData]
    public async Task SerializeSpans_PreservesSecurityReportBytesOnKeyCollisions(bool useJson, bool otelSemanticsEnabled)
    {
        var settings = new TracerSettings(new DictionaryConfigurationSource(new Dictionary<string, string>
        {
            { "DD_SERVICE", "mapper-test" },
            { "OTEL_TRACES_EXPORTER", "otlp" },
            { "DD_TRACE_OTEL_SEMANTICS_ENABLED", otelSemanticsEnabled ? "true" : "false" },
        }));
        await using var tracer = TracerHelper.CreateWithFakeAgent(settings);
        var reports = new Dictionary<string, byte[]> { ["appsec"] = [0x80], ["iast"] = [0x81, 1, 2], ["_dd.stack"] = [0x81, 3, 4] };
        var span = CreateFinishedSpan(tracer, "reports", s =>
        {
            foreach (var report in reports)
            {
                s.SetTag(report.Key, "span-tag");
                s.SetMetric(report.Key, 42);
                s.SetMetaStruct(report.Key, report.Value);
            }
        });
        var plain = CreateFinishedSpan(tracer, "plain", s => s.SetTag("appsec", "ordinary-tag"));
        var request = Serialize(useJson, new SpanCollection([span, plain]));
        var spans = GetSpans(request["resourceSpans"].Should().ContainSingle().Which);
        var attributes = GetAttributes(spans["reports"]); // ToDictionary rejects duplicate keys.
        foreach (var report in reports)
        {
            ((string?)attributes[report.Key]["bytesValue"]).Should().Be(Convert.ToBase64String(report.Value));
        }

        ((string?)GetAttributes(spans["plain"])["appsec"]["stringValue"]).Should().Be("ordinary-tag");
    }

    [Theory]
    [InlineData(0, 3)]
    [InlineData(1, 2)]
    [InlineData(2, 1)]
    [InlineData(128, 0)]
    public void EmitAttributesFromSpan_ReportKeyCollisionsDoNotConsumeExtraSlots(int limit, int expectedDropped)
    {
        var span = CreateSpan(openTelemetrySemanticsEnabled: true);
        span.SetMetaStruct("custom.report", [0x80]);
        span.Context.TraceContext.Tags.SetTag("custom.report", "trace-tag");
        span.Context.TraceContext.Tags.SetTag("trace.only", "kept");
        span.SetTag("custom.report", "span-tag");
        span.SetMetric("custom.report", 42);
        span.SetTag("span.only", "kept");
        var model = new TraceChunkModel(new SpanCollection([span])).GetSpanModel(0);
        var keys = new List<string>();

        OtlpMapper.EmitAttributesFromSpan(kv => keys.Add(kv.Key), in model, limit).Should().Be(expectedDropped);
        keys.Should().Equal(new[] { "custom.report", "trace.only", "span.only" }.Take(limit));
    }

    [Fact]
    public void EmitAttributesFromSpan_ReturnsDroppedCount_WhenLimitExceeded()
    {
        var span = CreateSpan();
        for (var i = 0; i < 10; i++)
        {
            span.SetTag($"tag.{i}", $"value.{i}");
        }

        var attributes = new List<KeyValue>();
        int droppedCount = OtlpMapper.EmitAttributesFromSpan(kv => attributes.Add(kv), CreateSpanModel(span), limit: 3);

        attributes.Should().HaveCount(3);
        droppedCount.Should().BeGreaterThanOrEqualTo(7);
    }

    [Fact]
    public void EmitAttributesFromSpan_DropsTelemetrySdkAttributes()
    {
        var span = CreateSpan();
        span.SetTag("telemetry.sdk.name", "should-be-dropped");
        span.SetTag("telemetry.sdk.language", "should-be-dropped");
        span.SetTag("telemetry.sdk.version", "should-be-dropped");
        span.SetTag("other.tag", "should-be-kept");

        var attributes = new List<KeyValue>();
        OtlpMapper.EmitAttributesFromSpan(kv => attributes.Add(kv), CreateSpanModel(span), limit: 128);

        // Ensures that telemetry SDK attributes (added by OpenTelemetry) are dropped
        attributes.Should().NotContain(kv => kv.Key == "telemetry.sdk.name");
        attributes.Should().NotContain(kv => kv.Key == "telemetry.sdk.language");
        attributes.Should().NotContain(kv => kv.Key == "telemetry.sdk.version");
        attributes.Should().Contain(kv => kv.Key == "other.tag" && (string)kv.Value! == "should-be-kept");
    }

    [Theory]
    [InlineData("error.msg")]
    [InlineData("error.stack")]
    [InlineData("otel.status_code")]
    [InlineData("otel.status_description")]
    [InlineData("span.kind")]
    [InlineData("service.name")]
    [InlineData("service.version")]
    [InlineData("service.instance.id")]
    [InlineData("component")]
    [InlineData("http-client-handler-type")]
    public void EmitAttributesFromSpan_DoesNotEmitOtelSemanticsRestrictedTag_WhenOpenTelemetrySemanticsEnabled(string tagKey)
    {
        var span = CreateSpan(openTelemetrySemanticsEnabled: true);
        span.SetTag(tagKey, "some-value");

        var attributes = new List<KeyValue>();
        OtlpMapper.EmitAttributesFromSpan(kv => attributes.Add(kv), CreateSpanModel(span), limit: 128);

        attributes.Should().NotContain(kv => kv.Key == tagKey, because: $"'{tagKey}' must not be emitted as a span attribute when OTel trace compatibility is enabled");
    }

    [Theory]
    [InlineData("error.msg")]
    [InlineData("error.stack")]
    [InlineData("otel.library.name")]
    [InlineData("otel.library.version")]
    [InlineData("otel.status_code")]
    [InlineData("otel.status_description")]
    [InlineData("otel.trace_id")]
    [InlineData("span.kind")]
    [InlineData("service.name")]
    [InlineData("service.version")]
    [InlineData("service.instance.id")]
    [InlineData("component")]
    [InlineData("http-client-handler-type")]
    public void EmitAttributesFromSpan_EmitsOtelSemanticsRestrictedTag_WhenOpenTelemetrySemanticsDisabled(string tagKey)
    {
        var span = CreateSpan();
        span.SetTag(tagKey, "some-value");

        var attributes = new List<KeyValue>();
        OtlpMapper.EmitAttributesFromSpan(kv => attributes.Add(kv), CreateSpanModel(span), limit: 128);

        attributes.Should().Contain(kv => kv.Key == tagKey, because: $"'{tagKey}' should be emitted as a span attribute when OTel trace compatibility is disabled");
    }

    [Fact]
    public async Task EmitAttributesFromSpan_EmitsFeatureFlagEnrichment_OnLocalRoot()
    {
        // Regression: ffe_* enrichment is produced at serialization time (not stored on span.Tags),
        // and OTLP export bypasses SpanMessagePackFormatter. Without OtlpMapper emitting these too,
        // OTLP-exported traces would silently drop all feature-flag enrichment.
        var settings = TracerSettings.Create(new() { { ConfigurationKeys.FeatureFlags.SpanEnrichmentEnabled, "true" } });
        await using var tracer = TracerHelper.Create(settings, new Mock<IAgentWriter>().Object, new Mock<ITraceSampler>().Object);

        var scope = (Scope)tracer.StartActive("root-op");
        var span = scope.Span;

        var enrichment = span.Context.TraceContext!.GetOrCreateFeatureFlagEnrichment()!;
        enrichment.AddSerialId(100);
        enrichment.AddSubject("user-123", 100);
        enrichment.AddDefault("my-flag", "fallback-value");
        span.Finish();

        // Main TraceChunkModel constructor so IsLocalRoot is derived from TraceContext.RootSpan.
        var spanModel = new TraceChunkModel(new SpanCollection(new[] { span })).GetSpanModel(0);
        spanModel.IsLocalRoot.Should().BeTrue();

        var attributes = new List<KeyValue>();
        OtlpMapper.EmitAttributesFromSpan(kv => attributes.Add(kv), spanModel, limit: 128);

        attributes.Should().Contain(kv => kv.Key == SpanEnrichmentState.TagFlagsEnc && (string)kv.Value! == "ZA==");
        attributes.Should().Contain(kv => kv.Key == SpanEnrichmentState.TagSubjectsEnc);
        attributes.Should().Contain(kv => kv.Key == SpanEnrichmentState.TagRuntimeDefaults && (string)kv.Value! == "{\"my-flag\":\"fallback-value\"}");
    }

    [Fact]
    public async Task EmitAttributesFromSpan_ReservesEnrichmentSlots_WhenSpanTagsExceedLimit()
    {
        // ffe_* enrichment must be prioritized over arbitrary customer span tags: a heavily-tagged
        // local root that hits the OTLP attribute limit must still carry enrichment (the MessagePack
        // path has no such limit, so dropping it here would diverge). Emitting ffe_* before the span
        // tags reserves their slots. OTEL-semantics mode skips the service/operation/etc. block, so
        // with no origin/last_parent set the three ffe_* attributes are emitted first, deterministically.
        var settings = TracerSettings.Create(new()
        {
            { ConfigurationKeys.FeatureFlags.SpanEnrichmentEnabled, "true" },
            { ConfigurationKeys.OpenTelemetry.OtelSemanticsEnabled, "true" },
        });
        await using var tracer = TracerHelper.Create(settings, new Mock<IAgentWriter>().Object, new Mock<ITraceSampler>().Object);

        var scope = (Scope)tracer.StartActive("root-op");
        var span = scope.Span;
        for (var i = 0; i < 5; i++)
        {
            span.SetTag($"customer.tag.{i}", "v");
        }

        var enrichment = span.Context.TraceContext!.GetOrCreateFeatureFlagEnrichment()!;
        enrichment.AddSerialId(100);
        enrichment.AddSubject("user-123", 100);
        enrichment.AddDefault("my-flag", "fallback-value");
        span.Finish();

        var spanModel = new TraceChunkModel(new SpanCollection(new[] { span })).GetSpanModel(0);

        var attributes = new List<KeyValue>();
        // limit 3 = exactly the three ffe_* slots; every customer tag must then spill.
        var dropped = OtlpMapper.EmitAttributesFromSpan(kv => attributes.Add(kv), spanModel, limit: 3);

        attributes.Should().Contain(kv => kv.Key == SpanEnrichmentState.TagFlagsEnc);
        attributes.Should().Contain(kv => kv.Key == SpanEnrichmentState.TagSubjectsEnc);
        attributes.Should().Contain(kv => kv.Key == SpanEnrichmentState.TagRuntimeDefaults);
        attributes.Should().NotContain(kv => kv.Key.StartsWith("customer.tag."));
        dropped.Should().BeGreaterOrEqualTo(5, "the five customer tags all spill once the three enrichment slots are taken");
    }

    [Theory]
    [InlineData(SamplingPriorityValues.AutoKeep, SamplingMechanism.AgentRate, 0.5, null, Trace.Metrics.SamplingAgentDecision)]
    [InlineData(SamplingPriorityValues.AutoKeep, SamplingMechanism.Default, 1.0, null, null)] // agent rates not received yet: rate but no psr/ksr
    [InlineData(SamplingPriorityValues.UserKeep, SamplingMechanism.LocalTraceSamplingRule, 0.5, 0.75f, Trace.Metrics.SamplingRuleDecision)]
    [InlineData(SamplingPriorityValues.UserKeep, SamplingMechanism.RemoteUserSamplingRule, 0.5, 0.75f, Trace.Metrics.SamplingRuleDecision)]
    [InlineData(SamplingPriorityValues.UserKeep, SamplingMechanism.RemoteAdaptiveSamplingRule, 0.5, 0.75f, Trace.Metrics.SamplingRuleDecision)]
    [InlineData(SamplingPriorityValues.UserKeep, SamplingMechanism.Manual, null, null, null)]
    [InlineData(SamplingPriorityValues.UserKeep, SamplingMechanism.Asm, null, null, null)]
    public void EmitAttributesFromSpan_EmitsSamplingDecision_OnLocalRoot(int samplingPriority, string mechanism, double? rate, float? limiterRate, string? expectedRateKey)
    {
        // rate/limiterRate combinations match what TraceSampler produces: the limiter only applies to
        // user rules that kept the trace, and manual/ASM decisions carry no rates
        var span = CreateSpan();
        span.Context.TraceContext.SetSamplingPriority(samplingPriority, mechanism, rate, limiterRate);

        var spanModel = new TraceChunkModel(new SpanCollection([span])).GetSpanModel(0);
        spanModel.IsLocalRoot.Should().BeTrue();

        var attributes = new List<KeyValue>();
        OtlpMapper.EmitAttributesFromSpan(kv => attributes.Add(kv), spanModel, limit: 128);

        attributes.Should().ContainSingle(kv => kv.Key == Trace.Metrics.SamplingPriority).Which.Value.Should().Be(samplingPriority);
        attributes.Should().ContainSingle(kv => kv.Key == Tags.Propagated.DecisionMaker).Which.Value.Should().Be(mechanism);

        if (limiterRate is { } expectedLimiterRate)
        {
            attributes.Should().ContainSingle(kv => kv.Key == Trace.Metrics.SamplingLimitDecision).Which.Value.Should().Be((double)expectedLimiterRate);
        }
        else
        {
            attributes.Should().NotContain(kv => kv.Key == Trace.Metrics.SamplingLimitDecision);
        }

        if (expectedRateKey is null)
        {
            attributes.Should().NotContain(kv => kv.Key == Trace.Metrics.SamplingAgentDecision || kv.Key == Trace.Metrics.SamplingRuleDecision);
            attributes.Should().NotContain(kv => kv.Key == Tags.Propagated.KnuthSamplingRate);
        }
        else
        {
            attributes.Should().ContainSingle(kv => kv.Key == expectedRateKey).Which.Value.Should().Be(rate);
            attributes.Should().ContainSingle(kv => kv.Key == Tags.Propagated.KnuthSamplingRate).Which.Value.Should().Be("0.5");
        }
    }

    [Fact]
    public void EmitAttributesFromSpan_OmitsSamplingDecision_WhenNoDecision()
    {
        var span = CreateSpan();
        var spanModel = new TraceChunkModel(new SpanCollection([span])).GetSpanModel(0);

        var attributes = new List<KeyValue>();
        OtlpMapper.EmitAttributesFromSpan(kv => attributes.Add(kv), spanModel, limit: 128);

        attributes.Should().NotContain(kv => kv.Key == Trace.Metrics.SamplingPriority || kv.Key == Tags.Propagated.DecisionMaker);
    }

    [Theory]
    [CombinatorialData]
    public void EmitAttributesFromSpan_PlacesTraceTagsLikeMessagePackFormatter(bool childIsFirstInChunk)
    {
        var root = CreateSpan();
        var traceContext = root.Context.TraceContext;
        var child = new Span(new SpanContext(root.Context, traceContext, serviceName: null), DateTimeOffset.UtcNow);
        traceContext.SetSamplingPriority(SamplingPriorityValues.UserKeep, SamplingMechanism.RemoteAdaptiveSamplingRule, rate: 0.1);
        traceContext.Tags.SetTag("_dd.non_propagated", "value");

        Span[] spans = childIsFirstInChunk ? [child, root] : [root, child];
        var chunk = new TraceChunkModel(new SpanCollection(spans));
        var rootModel = chunk.GetSpanModel(childIsFirstInChunk ? 1 : 0);
        var childModel = chunk.GetSpanModel(childIsFirstInChunk ? 0 : 1);
        childModel.IsChunkOrphan.Should().BeFalse();

        var rootAttributes = new List<KeyValue>();
        OtlpMapper.EmitAttributesFromSpan(kv => rootAttributes.Add(kv), rootModel, limit: 128);
        var childAttributes = new List<KeyValue>();
        OtlpMapper.EmitAttributesFromSpan(kv => childAttributes.Add(kv), childModel, limit: 128);

        // local root: priority, sampling rates and non-propagated trace tags
        rootAttributes.Should().Contain(kv => kv.Key == Trace.Metrics.SamplingPriority);
        rootAttributes.Should().Contain(kv => kv.Key == Trace.Metrics.SamplingRuleDecision);
        rootAttributes.Should().Contain(kv => kv.Key == "_dd.non_propagated");
        childAttributes.Should().NotContain(kv => kv.Key == Trace.Metrics.SamplingPriority || kv.Key == Trace.Metrics.SamplingRuleDecision || kv.Key == "_dd.non_propagated");

        // first span in chunk: propagated ("_dd.p.*") trace tags
        var first = childIsFirstInChunk ? childAttributes : rootAttributes;
        var other = childIsFirstInChunk ? rootAttributes : childAttributes;
        first.Should().ContainSingle(kv => kv.Key == Tags.Propagated.DecisionMaker).Which.Value.Should().Be(SamplingMechanism.RemoteAdaptiveSamplingRule);
        other.Should().NotContain(kv => kv.Key == Tags.Propagated.DecisionMaker);
    }

    [Fact]
    public void EmitAttributesFromSpan_OmitsTraceIdUpperTag()
    {
        var span = CreateSpan();
        var traceContext = span.Context.TraceContext;
        traceContext.SetSamplingPriority(SamplingPriorityValues.UserKeep, SamplingMechanism.RemoteUserSamplingRule, rate: 0.5);
        traceContext.Tags.SetTag(Tags.Propagated.TraceIdUpper, "6ad8ee3b00000000");

        var spanModel = new TraceChunkModel(new SpanCollection([span])).GetSpanModel(0);

        var attributes = new List<KeyValue>();
        OtlpMapper.EmitAttributesFromSpan(kv => attributes.Add(kv), spanModel, limit: 128);

        // the upper 64 bits are already part of the 128-bit OTLP traceId
        attributes.Should().NotContain(kv => kv.Key == Tags.Propagated.TraceIdUpper);
        attributes.Should().ContainSingle(kv => kv.Key == Tags.Propagated.DecisionMaker).Which.Value.Should().Be(SamplingMechanism.RemoteUserSamplingRule);
        attributes.Should().ContainSingle(kv => kv.Key == Tags.Propagated.KnuthSamplingRate);
    }

    [Fact]
    public void EmitAttributesFromSpan_ClassifiesPropagatedTraceTagsCaseInsensitively()
    {
        // TagPropagation.ParseHeader accepts "_dd.p." case-insensitively and keeps the original casing
        var root = CreateSpan();
        var traceContext = root.Context.TraceContext;
        var child = new Span(new SpanContext(root.Context, traceContext, serviceName: null), DateTimeOffset.UtcNow);
        traceContext.Tags.SetTag("_DD.P.DM", "-4");
        traceContext.Tags.SetTag("_DD.P.TID", "6ad8ee3b00000000");

        // child first: propagated tags go on the first span in the chunk, not the local root
        var chunk = new TraceChunkModel(new SpanCollection([child, root]));

        var childAttributes = new List<KeyValue>();
        OtlpMapper.EmitAttributesFromSpan(kv => childAttributes.Add(kv), chunk.GetSpanModel(0), limit: 128);
        var rootAttributes = new List<KeyValue>();
        OtlpMapper.EmitAttributesFromSpan(kv => rootAttributes.Add(kv), chunk.GetSpanModel(1), limit: 128);

        childAttributes.Should().ContainSingle(kv => kv.Key == "_DD.P.DM").Which.Value.Should().Be("-4");
        rootAttributes.Should().NotContain(kv => kv.Key == "_DD.P.DM");
        childAttributes.Should().NotContain(kv => kv.Key == "_DD.P.TID");
        rootAttributes.Should().NotContain(kv => kv.Key == "_DD.P.TID");
    }

    [Fact]
    public void EmitAttributesFromSpan_SamplingDecisionIsWrittenBeforeSpanTags()
    {
        // OTel semantics skips the service/operation/etc. block, so the sampling attributes are emitted first
        // and are not the ones dropped when the attribute limit is reached.
        var span = CreateSpan(openTelemetrySemanticsEnabled: true);
        span.SetTag("customer.tag", "v");
        span.Context.TraceContext.SetSamplingPriority(SamplingPriorityValues.UserKeep, SamplingMechanism.Manual);
        var spanModel = new TraceChunkModel(new SpanCollection([span])).GetSpanModel(0);

        // exactly enough slots for the trace tags and "_sampling_priority_v1": the span tag must spill.
        var limit = spanModel.TraceChunk.Tags!.Count + 1;

        var attributes = new List<KeyValue>();
        var dropped = OtlpMapper.EmitAttributesFromSpan(kv => attributes.Add(kv), spanModel, limit);

        attributes.Should().HaveCount(limit);
        attributes.Should().Contain(kv => kv.Key == Tags.Propagated.DecisionMaker);
        attributes.Should().Contain(kv => kv.Key == Trace.Metrics.SamplingPriority);
        attributes.Should().NotContain(kv => kv.Key == "customer.tag");
        dropped.Should().BeGreaterOrEqualTo(1);
    }

    [Fact]
    public void EmitAttributesFromSpan_SamplingPriorityIsKept_WhenTraceTagsExceedLimit()
    {
        var span = CreateSpan(openTelemetrySemanticsEnabled: true);
        var traceContext = span.Context.TraceContext;
        traceContext.SetSamplingPriority(SamplingPriorityValues.UserKeep, SamplingMechanism.Manual);
        for (var i = 0; i < 10; i++)
        {
            traceContext.Tags.SetTag($"_dd.p.custom{i}", "v");
        }

        var spanModel = new TraceChunkModel(new SpanCollection([span])).GetSpanModel(0);

        // fewer slots than trace tags: "_sampling_priority_v1" must still be written
        var attributes = new List<KeyValue>();
        var dropped = OtlpMapper.EmitAttributesFromSpan(kv => attributes.Add(kv), spanModel, limit: 3);

        attributes.Should().HaveCount(3);
        attributes.Should().ContainSingle(kv => kv.Key == Trace.Metrics.SamplingPriority).Which.Value.Should().Be(SamplingPriorityValues.UserKeep);
        dropped.Should().BeGreaterOrEqualTo(8);
    }

    [Fact]
    public void EmitAttributesFromSpan_DatadogSemantics_EmitsErrorMsgFromStatusDescription()
    {
        var span = CreateSpan(openTelemetrySemanticsEnabled: false);
        span.SetStatus(Status.Error, "boom");
        var spanModel = CreateSpanModel(span);

        var attributes = new List<KeyValue>();
        OtlpMapper.EmitAttributesFromSpan(kv => attributes.Add(kv), spanModel, limit: 128);

        attributes.Should().ContainSingle(kv => kv.Key == Trace.Tags.ErrorMsg)
                  .Which.Value.Should().Be("boom");
    }

    [Fact]
    public void EmitAttributesFromSpan_OtelSemantics_OmitsErrorMsgFromStatusDescription()
    {
        var span = CreateSpan(openTelemetrySemanticsEnabled: true);
        span.SetStatus(Status.Error, "boom");
        var spanModel = CreateSpanModel(span);

        var attributes = new List<KeyValue>();
        OtlpMapper.EmitAttributesFromSpan(kv => attributes.Add(kv), spanModel, limit: 128);

        attributes.Should().NotContain(kv => kv.Key == Trace.Tags.ErrorMsg);
    }

    [Fact]
    public void EmitAttributesFromSpan_StatusWithoutDescription_OmitsErrorMsg()
    {
        var span = CreateSpan(openTelemetrySemanticsEnabled: false);
        span.SetStatus(Status.Error);
        var spanModel = CreateSpanModel(span);

        var attributes = new List<KeyValue>();
        OtlpMapper.EmitAttributesFromSpan(kv => attributes.Add(kv), spanModel, limit: 128);

        attributes.Should().NotContain(kv => kv.Key == Trace.Tags.ErrorMsg);
    }

    [Fact]
    public void EmitAttributesFromSpan_NonErrorSpanWithErrorMsgTag_EmitsErrorMsgOnce()
    {
        var ddSpan = CreateSpan(openTelemetrySemanticsEnabled: false);
        ddSpan.SetTag(Trace.Tags.ErrorMsg, "non-error msg");
        ddSpan.SetStatus(Status.Ok);

        var ddAttributes = new List<KeyValue>();
        OtlpMapper.EmitAttributesFromSpan(kv => ddAttributes.Add(kv), CreateSpanModel(ddSpan), limit: 128);

        ddAttributes.Should().ContainSingle(kv => kv.Key == Trace.Tags.ErrorMsg)
                    .Which.Value.Should().Be("non-error msg");

        var otelSpan = CreateSpan(openTelemetrySemanticsEnabled: true);
        otelSpan.SetTag(Trace.Tags.ErrorMsg, "non-error msg");
        otelSpan.SetStatus(Status.Ok);

        var otelAttributes = new List<KeyValue>();
        OtlpMapper.EmitAttributesFromSpan(kv => otelAttributes.Add(kv), CreateSpanModel(otelSpan), limit: 128);

        otelAttributes.Should().NotContain(kv => kv.Key == Trace.Tags.ErrorMsg);
    }

    [Fact]
    public void EmitAttributesFromSpan_DatadogSemantics_WritesErrorMsgBeforeSpanTags()
    {
        var span = CreateSpan(openTelemetrySemanticsEnabled: false);
        span.SetTag(Trace.Tags.ErrorType, "System.InvalidOperationException");
        span.SetTag(Trace.Tags.ErrorStack, "stack trace");
        span.SetTag("custom.tag", "value");
        span.SetStatus(Status.Error, "boom");

        var attributes = new List<KeyValue>();
        OtlpMapper.EmitAttributesFromSpan(kv => attributes.Add(kv), CreateSpanModel(span), limit: 128);

        var errorMsgIndex = attributes.FindIndex(kv => kv.Key == Trace.Tags.ErrorMsg);
        var errorTypeIndex = attributes.FindIndex(kv => kv.Key == Trace.Tags.ErrorType);
        var errorStackIndex = attributes.FindIndex(kv => kv.Key == Trace.Tags.ErrorStack);
        var customTagIndex = attributes.FindIndex(kv => kv.Key == "custom.tag");

        errorMsgIndex.Should().BeGreaterOrEqualTo(0);
        errorMsgIndex.Should().BeLessThan(errorTypeIndex);
        errorMsgIndex.Should().BeLessThan(errorStackIndex);
        errorMsgIndex.Should().BeLessThan(customTagIndex);
    }

    [Fact]
    public void EmitAttributesFromSpan_DatadogSemantics_ErrorMsgRespectsAttributeLimit()
    {
        // Measure baseline attribute count emitted before tagWriter runs (fixed Datadog attributes, runtime-id, etc.)
        var baselineSpan = CreateSpan(openTelemetrySemanticsEnabled: false);
        var baselineAttributes = new List<KeyValue>();
        OtlpMapper.EmitAttributesFromSpan(kv => baselineAttributes.Add(kv), CreateSpanModel(baselineSpan), limit: 128);
        var preTagCount = baselineAttributes.Count;

        // Case 1: Limit has room for error.msg but not for subsequent span tags -> error.msg kept, span tags dropped
        var keptSpan = CreateSpan(openTelemetrySemanticsEnabled: false);
        keptSpan.SetTag(Trace.Tags.ErrorStack, "stack trace");
        keptSpan.SetTag("custom.tag", "value");
        keptSpan.SetStatus(Status.Error, "boom");

        var keptAttributes = new List<KeyValue>();
        var keptDropped = OtlpMapper.EmitAttributesFromSpan(kv => keptAttributes.Add(kv), CreateSpanModel(keptSpan), limit: preTagCount + 1);

        keptAttributes.Should().HaveCount(preTagCount + 1);
        keptAttributes.Should().ContainSingle(kv => kv.Key == Trace.Tags.ErrorMsg).Which.Value.Should().Be("boom");
        keptAttributes.Should().NotContain(kv => kv.Key == Trace.Tags.ErrorStack);
        keptAttributes.Should().NotContain(kv => kv.Key == "custom.tag");
        keptDropped.Should().Be(2);

        // Case 2: Limit already exhausted before tagWriter runs -> error.msg and span tags are all dropped
        var droppedSpan = CreateSpan(openTelemetrySemanticsEnabled: false);
        droppedSpan.SetTag("custom.tag", "value");
        droppedSpan.SetStatus(Status.Error, "boom");

        var droppedAttributes = new List<KeyValue>();
        var totalDropped = OtlpMapper.EmitAttributesFromSpan(kv => droppedAttributes.Add(kv), CreateSpanModel(droppedSpan), limit: preTagCount);

        droppedAttributes.Should().HaveCount(preTagCount);
        droppedAttributes.Should().NotContain(kv => kv.Key == Trace.Tags.ErrorMsg);
        droppedAttributes.Should().NotContain(kv => kv.Key == "custom.tag");
        totalDropped.Should().Be(2);
    }

    private static Span CreateSpan(string? origin = null, bool openTelemetrySemanticsEnabled = false)
    {
        var traceContext = new TraceContext(new StubDatadogTracer());
        traceContext.Origin = origin;
        var spanContext = new SpanContext(parent: null, traceContext, serviceName: null);
        return new Span(spanContext, DateTimeOffset.UtcNow, tags: null, openTelemetrySemanticsEnabled: openTelemetrySemanticsEnabled);
    }

    private static SpanModel CreateSpanModel(Span span)
    {
        var spans = new SpanCollection(new[] { span });
        var traceChunk = new TraceChunkModel(spans, span);
        return traceChunk.GetSpanModel(0);
    }

    private static TraceChunkModel CreateTraceChunk(
        string? serviceVersion = null,
        string? environment = null)
    {
        var span = CreateSpan();
        var traceContext = span.Context.TraceContext;
        if (serviceVersion is not null)
        {
            traceContext.ServiceVersion = serviceVersion;
        }

        if (environment is not null)
        {
            traceContext.Environment = environment;
        }

        return new TraceChunkModel(new SpanCollection(new[] { span }));
    }

    /// <summary>
    /// Creates a <see cref="ScopedTracer"/> with git metadata configured via <c>DD_GIT_COMMIT_SHA</c>
    /// and <c>DD_GIT_REPOSITORY_URL</c> settings.
    /// </summary>
    private static ScopedTracer CreateTracerWithGitMetadata(string commitSha, string repositoryUrl)
    {
        var configSource = new DictionaryConfigurationSource(new Dictionary<string, string>
        {
            { "DD_GIT_COMMIT_SHA", commitSha },
            { "DD_GIT_REPOSITORY_URL", repositoryUrl },
        });
        var settings = new TracerSettings(configSource);
        return TracerHelper.Create(settings);
    }
}
