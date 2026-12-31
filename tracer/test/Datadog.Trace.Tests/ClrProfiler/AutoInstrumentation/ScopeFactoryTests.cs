// <copyright file="ScopeFactoryTests.cs" company="Datadog">
// Unless explicitly stated otherwise all files in this repository are licensed under the Apache 2 License.
// This product includes software developed at Datadog (https://www.datadoghq.com/). Copyright 2017 Datadog, Inc.
// </copyright>

using System;
using System.Collections.Generic;
using System.Collections.Specialized;
using System.Globalization;
using System.Linq;
using System.Threading.Tasks;
using Datadog.Trace.Agent;
using Datadog.Trace.ClrProfiler;
using Datadog.Trace.Configuration;
using Datadog.Trace.Headers;
using Datadog.Trace.Processors;
using Datadog.Trace.Propagators;
using Datadog.Trace.Tagging;
using Datadog.Trace.TestHelpers.TestTracer;
using FluentAssertions;
using Xunit;

namespace Datadog.Trace.Tests.ClrProfiler;

public class ScopeFactoryTests
{
    private static readonly Uri RequestUri = new("http://localhost:8080/api/users?q=1");

    [Fact]
    public async Task CreateOutboundHttpScope_WithDatadogSemantics_UsesDatadogNamesAndValues()
    {
        await using var tracer = CreateTracer(otelSemanticsEnabled: false);
        using var parent = StartParentScope(tracer);

        using var scope = ScopeFactory.CreateOutboundHttpScope(tracer, "GET", RequestUri, IntegrationId.HttpMessageHandler, out var tags);

        scope.Span.ResourceName.Should().Be("GET localhost:8080/api/users");
        scope.Span.Type.Should().Be(SpanTypes.Http);

        tags.HttpMethod.Should().Be("GET");
        tags.HttpUrl.Should().Be("http://localhost:8080/api/users?q=1");
        tags.Host.Should().Be("localhost");

        // OpenTelemetry-only concepts are not populated
        tags.ServerPort.Should().BeNull();
        tags.HttpRequestMethodOriginal.Should().BeNull();

        var serializedTags = GetSerializedTags(scope.Span);
        serializedTags.Should().Contain(
        [
            new KeyValuePair<string, string>(Tags.HttpMethod, "GET"),
            new KeyValuePair<string, string>(Tags.HttpUrl, "http://localhost:8080/api/users?q=1"),
            new KeyValuePair<string, string>(Tags.OutHost, "localhost"),
        ]);
        serializedTags.Keys.Should().NotContain([Tags.HttpRequestMethod, Tags.UrlFull, Tags.ServerAddress, Tags.ServerPort]);
    }

    [Fact]
    public async Task CreateOutboundHttpScope_WithOpenTelemetrySemantics_UsesOpenTelemetryNamesAndValues()
    {
        await using var tracer = CreateTracer(otelSemanticsEnabled: true);
        using var parent = StartParentScope(tracer);

        using var scope = ScopeFactory.CreateOutboundHttpScope(tracer, "GET", RequestUri, IntegrationId.HttpMessageHandler, out var tags);

        // there is no low-cardinality target available for HTTP client spans, so the name is just the method
        scope.Span.ResourceName.Should().Be("GET");
        scope.Span.Type.Should().Be(SpanTypes.Http);

        tags.HttpMethod.Should().Be("GET");
        tags.HttpUrl.Should().Be("http://localhost:8080/api/users?q=1");
        tags.Host.Should().Be("localhost");
        tags.ServerPort.Should().Be(8080);
        tags.HttpRequestMethodOriginal.Should().BeNull();

        var serializedTags = GetSerializedTags(scope.Span);
        serializedTags.Should().Contain(
        [
            new KeyValuePair<string, string>(Tags.HttpRequestMethod, "GET"),
            new KeyValuePair<string, string>(Tags.UrlFull, "http://localhost:8080/api/users?q=1"),
            new KeyValuePair<string, string>(Tags.ServerAddress, "localhost"),
            new KeyValuePair<string, string>(Tags.ServerPort, "8080"),
        ]);
        serializedTags.Keys.Should().NotContain([Tags.HttpMethod, Tags.HttpUrl, Tags.OutHost, Tags.HttpRequestMethodOriginal]);
    }

    [Fact]
    public async Task CreateOutboundHttpScope_WithOpenTelemetrySemantics_UsesTheDefaultPortWhenNotSpecified()
    {
        await using var tracer = CreateTracer(otelSemanticsEnabled: true);
        using var parent = StartParentScope(tracer);

        using var scope = ScopeFactory.CreateOutboundHttpScope(tracer, "GET", new Uri("https://example.com/api"), IntegrationId.HttpMessageHandler, out var tags);

        tags.ServerPort.Should().Be(443);
        tags.HttpUrl.Should().Be("https://example.com/api");
    }

    [Theory]
    // known methods are reported in their canonical form, with the original value when it differs in a case-insensitive comparison
    [InlineData("GET", "GET", null, "GET")]
    [InlineData("get", "GET", null, "GET")]
    [InlineData("Patch", "PATCH", null, "PATCH")]

    // unknown methods are reported as _OTHER, and the span is named HTTP
    [InlineData("FOO", "_OTHER", "FOO", "HTTP")]
    [InlineData(null, "_OTHER", null, "HTTP")]
    public async Task CreateOutboundHttpScope_WithOpenTelemetrySemantics_NormalizesTheRequestMethod(
        string httpMethod, string expectedMethod, string expectedOriginalMethod, string expectedSpanName)
    {
        await using var tracer = CreateTracer(otelSemanticsEnabled: true);
        using var parent = StartParentScope(tracer);

        using var scope = ScopeFactory.CreateOutboundHttpScope(tracer, httpMethod, RequestUri, IntegrationId.HttpMessageHandler, out var tags);

        scope.Span.ResourceName.Should().Be(expectedSpanName);
        tags.HttpMethod.Should().Be(expectedMethod);
        tags.HttpRequestMethodOriginal.Should().Be(expectedOriginalMethod);
    }

    [Fact]
    public async Task CreateOutboundHttpScope_WithOpenTelemetrySemantics_RedactsCredentialsInTheUrl()
    {
        await using var tracer = CreateTracer(otelSemanticsEnabled: true);
        using var parent = StartParentScope(tracer);

        using var scope = ScopeFactory.CreateOutboundHttpScope(tracer, "GET", new Uri("http://user:pass@localhost/api"), IntegrationId.HttpMessageHandler, out var tags);

        tags.HttpUrl.Should().Be("http://REDACTED:REDACTED@localhost/api");
    }

    // DD_TRACE_OTEL_SEMANTICS_ENABLED forces the effective metadata schema version to v0 (see
    // TracerSettings), because OpenTelemetry semantics already fully replace Datadog attribute naming
    // and values, so the V1 schema's Datadog-only attributes (e.g. peer.service) must not coexist with them.
    [Theory]
    [InlineData("v1", true)]
    [InlineData("v1", false)]
    [InlineData("v1", null)]
    [InlineData("v0", true)]
    [InlineData("v0", false)]
    [InlineData("v0", null)]
    [InlineData(null, null)]
    public async Task CreateOutboundHttpScope_WithOpenTelemetrySemantics_NeverUsesV1SchemaTags(string requestedSchemaVersion, bool? peerServiceDefaultsEnabled)
    {
        await using var tracer = CreateTracer(otelSemanticsEnabled: true, schemaVersion: requestedSchemaVersion, peerServiceDefaultsEnabled: peerServiceDefaultsEnabled);
        using var parent = StartParentScope(tracer);

        using var scope = ScopeFactory.CreateOutboundHttpScope(tracer, "GET", RequestUri, IntegrationId.HttpMessageHandler, out var tags);

        tags.Should().BeOfType<HttpTags>();
        tags.GetTag(Tags.PeerService).Should().BeNull();
        tags.GetTag(Tags.PeerServiceSource).Should().BeNull();
    }

    [Fact]
    public async Task CreateOutboundHttpContext_ReservesContextWithoutAddingSpanToTraceContext()
    {
        var writer = new RecordingAgentWriter();
        await using var tracer = CreateTracer(otelSemanticsEnabled: false, serviceName: "my-service", agentWriter: writer);
        Span parentSpan;

        using (var parent = StartParentScope(tracer))
        {
            parentSpan = parent.Span;
            var context = ScopeFactory.CreateOutboundHttpContext(tracer, RequestUri, IntegrationId.WebRequest);

            context.Should().NotBeNull();
            context.TraceId128.Should().Be(parentSpan.Context.TraceId128);
            context.SpanId.Should().NotBe(0UL).And.NotBe(parentSpan.SpanId);
            context.ParentId.Should().Be(parentSpan.SpanId);
            context.ServiceName.Should().Be("my-service-http-client");
            tracer.InternalActiveScope.Should().BeSameAs(parent);
        }

        writer.Traces.Should().ContainSingle();
        writer.Traces[0].Should().ContainSingle().Which.Should().BeSameAs(parentSpan);
    }

    [Fact]
    public async Task CreateOutboundHttpContext_WhenIntegrationDisabled_ReturnsNull()
    {
        await using var tracer = CreateTracer(
            otelSemanticsEnabled: false,
            disabledIntegrations: nameof(IntegrationId.WebRequest));
        using var parent = StartParentScope(tracer);

        ScopeFactory.CreateOutboundHttpContext(tracer, RequestUri, IntegrationId.WebRequest).Should().BeNull();
    }

    [Fact]
    public async Task CreateOutboundHttpContext_WhenUrlExcluded_ReturnsNull()
    {
        await using var tracer = CreateTracer(
            otelSemanticsEnabled: false,
            httpClientExcludedUrlSubstrings: "/api/users");
        using var parent = StartParentScope(tracer);

        ScopeFactory.CreateOutboundHttpContext(tracer, RequestUri, IntegrationId.WebRequest).Should().BeNull();
    }

    [Fact]
    public async Task CreateOutboundHttpContext_WhenActiveHttpScopeExists_ReturnsNull()
    {
        await using var tracer = CreateTracer(otelSemanticsEnabled: false);
        using var parent = StartParentScope(tracer);
        using var httpScope = ScopeFactory.CreateOutboundHttpScope(tracer, "GET", RequestUri, IntegrationId.HttpMessageHandler, out _);

        httpScope.Should().NotBeNull();
        ScopeFactory.CreateOutboundHttpContext(tracer, RequestUri, IntegrationId.WebRequest).Should().BeNull();
    }

    [Theory]
    [InlineData("manual.drop:true", SamplingPriorityValues.UserReject, "-1")]
    [InlineData("manual.keep:true", SamplingPriorityValues.UserKeep, "2")]
    public async Task CreateReservedSpanContext_AppliesGlobalManualSamplingTagOnRootReservation(
        string globalTag,
        int expectedSamplingPriority,
        string expectedHeaderValue)
    {
        await using var tracer = CreateTracer(otelSemanticsEnabled: false, globalTags: globalTag);

        var reservedContext = tracer.CreateReservedSpanContext(serviceName: "my-service-http-client");

        reservedContext.Should().NotBeNull();
        reservedContext.TraceContext.SamplingPriority.Should().Be(expectedSamplingPriority);

        var headers = new NameValueHeadersCollection(new NameValueCollection());
        tracer.TracerManager.SpanContextPropagator.Inject(new PropagationContext(reservedContext, Baggage.Current), headers);
        headers.GetValues(HttpHeaderNames.SamplingPriority).Should().ContainSingle().Which.Should().Be(expectedHeaderValue);

        var extracted = tracer.TracerManager.SpanContextPropagator.Extract(headers).SpanContext;
        extracted.Should().NotBeNull();
        extracted.SamplingPriority.Should().Be(expectedSamplingPriority);

        var span = tracer.StartSpan(
            "http.request",
            traceId: extracted.TraceId128,
            spanId: extracted.SpanId);
        using var scope = tracer.ActivateSpan(span);

        span.Context.TraceId128.Should().Be(reservedContext.TraceId128);
        span.SpanId.Should().Be(reservedContext.SpanId);
        span.Context.TraceContext.SamplingPriority.Should().Be(expectedSamplingPriority);
    }

    [Theory]
    [InlineData("manual.drop:true", SamplingPriorityValues.UserReject, "-1")]
    [InlineData("manual.keep:true", SamplingPriorityValues.UserKeep, "2")]
    public async Task CreateOutboundHttpContext_AppliesGlobalManualSamplingTag(
        string globalTag,
        int expectedSamplingPriority,
        string expectedHeaderValue)
    {
        await using var tracer = CreateTracer(otelSemanticsEnabled: false, globalTags: globalTag);
        var parentContext = new SpanContext(parent: null, traceContext: new TraceContext(tracer), serviceName: "parent");
        var parentSpan = new Span(parentContext, start: null);
        using var parent = tracer.ActivateSpan(parentSpan, finishOnClose: false);

        parentSpan.Context.TraceContext.SamplingPriority.Should().BeNull();

        var reservedContext = ScopeFactory.CreateOutboundHttpContext(tracer, RequestUri, IntegrationId.WebRequest);

        reservedContext.Should().NotBeNull();
        reservedContext.TraceContext.SamplingPriority.Should().Be(expectedSamplingPriority);

        var headers = new NameValueHeadersCollection(new NameValueCollection());
        tracer.TracerManager.SpanContextPropagator.Inject(new PropagationContext(reservedContext, Baggage.Current), headers);
        headers.GetValues(HttpHeaderNames.SamplingPriority).Should().ContainSingle().Which.Should().Be(expectedHeaderValue);

        var extracted = tracer.TracerManager.SpanContextPropagator.Extract(headers).SpanContext;
        extracted.Should().NotBeNull();

        using var httpScope = ScopeFactory.CreateOutboundHttpScope(
            tracer,
            "GET",
            RequestUri,
            IntegrationId.WebRequest,
            out _,
            traceId: extracted.TraceId128,
            spanId: extracted.SpanId);

        httpScope.Should().NotBeNull();
        httpScope.Span.Context.TraceId128.Should().Be(reservedContext.TraceId128);
        httpScope.Span.SpanId.Should().Be(reservedContext.SpanId);
        httpScope.Span.Context.TraceContext.SamplingPriority.Should().Be(expectedSamplingPriority);
    }

    private static Scope StartParentScope(Tracer tracer)
    {
        // Azure Functions support installs a PlatformStrategy.ShouldSkipClientSpan callback that
        // skips parentless client spans. It is a mutable static, so another test in this assembly
        // may already have installed it: always create the client span inside an active scope.
        return tracer.StartActiveInternal("parent");
    }

    private static ScopedTracer CreateTracer(
        bool otelSemanticsEnabled,
        string schemaVersion = null,
        bool? peerServiceDefaultsEnabled = null,
        string serviceName = null,
        string disabledIntegrations = null,
        string httpClientExcludedUrlSubstrings = null,
        string globalTags = null,
        IAgentWriter agentWriter = null)
    {
        var collection = new NameValueCollection
        {
            { ConfigurationKeys.OpenTelemetry.OtelSemanticsEnabled, otelSemanticsEnabled ? "true" : "false" },
        };

        if (schemaVersion is not null)
        {
            collection.Add(ConfigurationKeys.MetadataSchemaVersion, schemaVersion);
        }

        if (peerServiceDefaultsEnabled is not null)
        {
            collection.Add(ConfigurationKeys.PeerServiceDefaultsEnabled, peerServiceDefaultsEnabled.Value ? "true" : "false");
        }

        if (serviceName is not null)
        {
            collection.Add(ConfigurationKeys.ServiceName, serviceName);
        }

        if (disabledIntegrations is not null)
        {
            collection.Add(ConfigurationKeys.DisabledIntegrations, disabledIntegrations);
        }

        if (httpClientExcludedUrlSubstrings is not null)
        {
            collection.Add(ConfigurationKeys.HttpClientExcludedUrlSubstrings, httpClientExcludedUrlSubstrings);
        }

        if (globalTags is not null)
        {
            collection.Add(ConfigurationKeys.GlobalTags, globalTags);
        }

        var settings = new TracerSettings(new NameValueConfigurationSource(collection));
        return agentWriter is null
                   ? TracerHelper.CreateWithFakeAgent(settings)
                   : TracerHelper.Create(settings, agentWriter: agentWriter);
    }

    private static Dictionary<string, string> GetSerializedTags(Span span)
    {
        var result = new Dictionary<string, string>();
        var processor = new TagCollectorProcessor(result);
        span.Tags.EnumerateTags(ref processor, span.OpenTelemetrySemanticsEnabled);
        return result;
    }

    private readonly struct TagCollectorProcessor : IItemProcessor<string>, IItemProcessor<int>
    {
        private readonly Dictionary<string, string> _items;

        public TagCollectorProcessor(Dictionary<string, string> items)
        {
            _items = items;
        }

        public void Process(TagItem<string> item)
        {
            _items[item.Key] = item.Value;
        }

        public void Process(TagItem<int> item)
        {
            _items[item.Key] = item.Value.ToString(CultureInfo.InvariantCulture);
        }
    }

    private sealed class RecordingAgentWriter : IAgentWriter
    {
        public List<Span[]> Traces { get; } = [];

        public void WriteTrace(in SpanCollection trace)
        {
            var spans = new Span[trace.Count];
            for (var i = 0; i < trace.Count; i++)
            {
                spans[i] = trace[i];
            }

            Traces.Add(spans);
        }

        public Task<bool> Ping() => Task.FromResult(true);

        public Task FlushTracesAsync() => Task.CompletedTask;

        public Task FlushAndCloseAsync() => Task.CompletedTask;
    }
}
