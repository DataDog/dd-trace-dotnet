// <copyright file="RemoteConfigurationApiTests.cs" company="Datadog">
// Unless explicitly stated otherwise all files in this repository are licensed under the Apache 2 License.
// This product includes software developed at Datadog (https://www.datadoghq.com/). Copyright 2017 Datadog, Inc.
// </copyright>

using System;
using System.Collections.Generic;
using System.Text;
using System.Threading.Tasks;
using Datadog.Trace.Agent.Transports;
using Datadog.Trace.RemoteConfigurationManagement;
using Datadog.Trace.RemoteConfigurationManagement.Protocol;
using Datadog.Trace.RemoteConfigurationManagement.Transport;
using Datadog.Trace.TestHelpers.TransportHelpers;
using Datadog.Trace.Tests.Agent;
using Datadog.Trace.Util;
using Datadog.Trace.Vendors.Newtonsoft.Json;
using Datadog.Trace.Vendors.Newtonsoft.Json.Linq;
using FluentAssertions;
using Xunit;

namespace Datadog.Trace.Tests.RemoteConfigurationManagement;

public class RemoteConfigurationApiTests
{
    [Fact]
    public async Task WhenDiscoveryServiceDoesNotTriggerChange_GetConfigsReturnsNull()
    {
        var requestFactory = new TestRequestFactory();
        var discoveryService = new DiscoveryServiceMock();
        var api = RemoteConfigurationApi.Create(requestFactory, discoveryService);

        var result = await api.GetConfigs(GetRequest());

        result.Should().BeNull();
    }

    [Fact]
    public async Task WhenDiscoveryServiceDoesNotIndicateRcmAvailable_GetConfigsReturnsNull()
    {
        var requestFactory = new TestRequestFactory();
        var discoveryService = new DiscoveryServiceMock();
        var api = RemoteConfigurationApi.Create(requestFactory, discoveryService);

        discoveryService.TriggerChange(configurationEndpoint: null);

        var result = await api.GetConfigs(GetRequest());

        result.Should().BeNull();
    }

    [Fact]
    public async Task WhenConfigEndpointAvailable_SendsRequestToGetConfig()
    {
        var requestFactory = new TestRequestFactory();
        var discoveryService = new DiscoveryServiceMock();
        var api = RemoteConfigurationApi.Create(requestFactory, discoveryService);
        discoveryService.TriggerChange();

        var result = await api.GetConfigs(GetRequest());

        requestFactory.RequestsSent.Should()
                      .ContainSingle()
                      .Which.ContentType.Should()
                      .Be(MimeTypes.Json);
    }

    [Theory]
    [InlineData(404, "")]
    [InlineData(404, "Not available")]
    [InlineData(400, "")]
    [InlineData(400, "Not available")]
    [InlineData(401, "")]
    [InlineData(401, "Not available")]
    [InlineData(500, "")]
    [InlineData(500, "Not available")]
    [InlineData(503, "")]
    [InlineData(503, "Not available")]
    // Not bothering testing 3xx responses here
    public async Task WhenEndpointReturnsError_ReturnsNull(int statusCode, string responseContent)
    {
        var requestFactory = new TestRequestFactory(
            url => new TestApiRequest(url, statusCode: statusCode, responseContent: responseContent));
        var discoveryService = new DiscoveryServiceMock();
        var api = RemoteConfigurationApi.Create(requestFactory, discoveryService);
        discoveryService.TriggerChange();

        var result = await api.GetConfigs(GetRequest());

        requestFactory.RequestsSent.Should().ContainSingle();
        result.Should().BeNull();
    }

    [Theory]
    [InlineData(200)]
    [InlineData(204)]
    public async Task WhenEndpointReturnsEmptyContent_ReturnsNull(int statusCode)
    {
        var requestFactory = new TestRequestFactory(
            url => new TestApiRequest(url, statusCode: statusCode, responseContent: string.Empty));
        var discoveryService = new DiscoveryServiceMock();
        var api = RemoteConfigurationApi.Create(requestFactory, discoveryService);
        discoveryService.TriggerChange();

        var result = await api.GetConfigs(GetRequest());

        requestFactory.RequestsSent.Should().ContainSingle();
        result.Should().BeNull();
    }

    [Theory]
    [InlineData("r")]
    [InlineData("remote_configuration")]
    [InlineData("}")]
    public async Task WhenEndpointReturnsInvalidContent_InvalidFirstCharacter_Throws(string responseContent)
    {
        var requestFactory = new TestRequestFactory(
            url => new TestApiRequest(url, responseContent: responseContent));
        var discoveryService = new DiscoveryServiceMock();
        var api = RemoteConfigurationApi.Create(requestFactory, discoveryService);
        discoveryService.TriggerChange();

        await api.Invoking(x => x.GetConfigs(GetRequest()))
                 .Should()
                 .ThrowAsync<RemoteConfigurationDeserializationException>()
                 .WithInnerExceptionExactly<RemoteConfigurationDeserializationException, JsonException>()
                 .WithMessage($"Unexpected character encountered while parsing value: {responseContent[0]}. Path '', line 0, position 0. Original content length {responseContent.Length} and content: '{responseContent}'")
                 .WithInnerExceptionExactly(typeof(JsonReaderException));
    }

    [Theory]
    [InlineData("""{"something": {"that": "is", "almost": "json"}, "Except": Not}""")]
    [InlineData("""{"something": {"that": "is", "almost": "json"}, "Except": "Not" quite}""")]
    [InlineData("""{"close": "but": "no": "cigar"}""")]
    [InlineData("""{"ooooh": "nearly", "made": "it" """)]
    public async Task WhenEndpointReturnsInvalidContent_InvalidLaterValues_Throws(string responseContent)
    {
        var requestFactory = new TestRequestFactory(
            url => new TestApiRequest(url, responseContent: responseContent));
        var discoveryService = new DiscoveryServiceMock();
        var api = RemoteConfigurationApi.Create(requestFactory, discoveryService);
        discoveryService.TriggerChange();

        await api.Invoking(x => x.GetConfigs(GetRequest()))
                 .Should()
                 .ThrowAsync<RemoteConfigurationDeserializationException>()
                 .WithInnerExceptionExactly<RemoteConfigurationDeserializationException, JsonException>()
                 .WithMessage($"* Original content length {responseContent.Length} and content: '{responseContent}'")
                 .WithInnerException(typeof(JsonException));
    }

    [Theory]
    [MemberData(nameof(RcmResponses.TargetsTargetFilesClientConfigs), MemberType = typeof(RcmResponses))]
    public async Task WhenConfigEndpointReturnsValidContent_IncludesAllConfig_ReturnsDeserializedValues(string responseContent)
    {
        var requestFactory = new TestRequestFactory(
            url => new TestApiRequest(url, responseContent: responseContent));
        var discoveryService = new DiscoveryServiceMock();
        var api = RemoteConfigurationApi.Create(requestFactory, discoveryService);
        discoveryService.TriggerChange();

        var result = await api.GetConfigs(GetRequest());

        requestFactory.RequestsSent.Should().ContainSingle();

        // basic check of deserialization
        AssertTargetsDeserialization(result);
        result.TargetFiles.Should().NotBeNullOrEmpty().And.NotContainNulls();
        result.ClientConfigs.Should().NotBeNullOrEmpty().And.NotContainNulls();
    }

    [Theory]
    [MemberData(nameof(RcmResponses.TargetsClientConfigsOnly), MemberType = typeof(RcmResponses))]
    public async Task WhenConfigEndpointReturnsValidContent_IncludesOnlyTargetsAndClientConfigs_ReturnsDeserializedValues(string responseContent)
    {
        var requestFactory = new TestRequestFactory(
            url => new TestApiRequest(url, responseContent: responseContent));
        var discoveryService = new DiscoveryServiceMock();
        var api = RemoteConfigurationApi.Create(requestFactory, discoveryService);
        discoveryService.TriggerChange();

        var result = await api.GetConfigs(GetRequest());

        requestFactory.RequestsSent.Should().ContainSingle();

        AssertTargetsDeserialization(result);
        result.TargetFiles.Should().BeNullOrEmpty();
        result.ClientConfigs.Should().NotBeNullOrEmpty().And.NotContainNulls();
    }

    [Theory]
    [MemberData(nameof(RcmResponses.TargetsOnly), MemberType = typeof(RcmResponses))]
    public async Task WhenConfigEndpointReturnsValidContent_IncludesOnlyTargets_ReturnsDeserializedValues(string responseContent)
    {
        var requestFactory = new TestRequestFactory(
            url => new TestApiRequest(url, responseContent: responseContent));
        var discoveryService = new DiscoveryServiceMock();
        var api = RemoteConfigurationApi.Create(requestFactory, discoveryService);
        discoveryService.TriggerChange();

        var result = await api.GetConfigs(GetRequest());

        requestFactory.RequestsSent.Should().ContainSingle();

        AssertTargetsDeserialization(result);
        result.TargetFiles.Should().BeNullOrEmpty();
        result.ClientConfigs.Should().BeNullOrEmpty();
    }

    [Fact]
    public async Task WhenConfigEndpointReturnsValidContent_HandlesHugeResponse_ReturnsDeserializedValues()
    {
        var responseContent = RcmResponses.HugeConfig();
        var requestFactory = new TestRequestFactory(
            url => new TestApiRequest(url, responseContent: responseContent));
        var discoveryService = new DiscoveryServiceMock();
        var api = RemoteConfigurationApi.Create(requestFactory, discoveryService);
        discoveryService.TriggerChange();

        var result = await api.GetConfigs(GetRequest());

        requestFactory.RequestsSent.Should().ContainSingle();

        AssertTargetsDeserialization(result);
        result.TargetFiles.Should().NotBeNullOrEmpty().And.NotContainNulls();
        result.ClientConfigs.Should().NotBeNullOrEmpty().And.NotContainNulls();
    }

    [Theory]
    [InlineData(0, true)]
    [InlineData(0, false)]
    [InlineData(1, true)]
    [InlineData(1, false)]
    [InlineData(2, true)]
    [InlineData(2, false)]
    public async Task GetConfigs_DeserializesOnlyMatchedTargets(int matchCount, bool targetsFirst)
    {
        const string first = "datadog/2/APM_TRACING/first/config";
        const string second = "datadog/2/APM_TRACING/second/config";
        // The Agent forwards custom metadata for other clients without interpreting its version field.
        const string metadata = """
            {
                "signed": {
                    "version": 2,
                    "custom": { "opaque_backend_state": "next-state" },
                    "targets": {
                        "datadog/2/APM_TRACING/First/config": { "length": 1, "custom": { "v": "other-sdk-metadata" } },
                        "datadog/2/APM_TRACING/first/config": { "length": 2 },
                        "datadog/2/APM_TRACING/second/config": { "length": 3 }
                    }
                }
            }
            """;
        var matches = matchCount switch
        {
            0 => Array.Empty<string>(),
            1 => new[] { first },
            _ => new[] { first, second },
        };
        var response = new JObject { ["client_configs"] = new JArray(matches) };
        var targets = new JProperty("targets", Convert.ToBase64String(Encoding.UTF8.GetBytes(metadata)));
        if (targetsFirst)
        {
            response.AddFirst(targets);
        }
        else
        {
            response.Add(targets);
        }

        var requestFactory = new TestRequestFactory(
            url => new TestApiRequest(url, responseContent: response.ToString(Formatting.None)));
        var discoveryService = new DiscoveryServiceMock();
        var api = RemoteConfigurationApi.Create(requestFactory, discoveryService);
        discoveryService.TriggerChange();

        var result = await api.GetConfigs(GetRequest());

        var signed = result!.Targets!.Signed!;
        signed.Version.Should().Be(2);
        signed.Custom!.OpaqueBackendState.Should().Be("next-state");
        signed.Targets!.Keys.Should().BeEquivalentTo(matches);
        if (matchCount > 0)
        {
            signed.Targets[first].Length.Should().Be(2);
        }

        if (matchCount == 2)
        {
            signed.Targets[second].Length.Should().Be(3);
        }
    }

    [Theory]
    [InlineData("""{"signed":{"targets":{"matched":{"length":"invalid"}}}}""")]
    [InlineData("""{"signed":{"targets":{"unmatched":[}}}""")]
    [InlineData("""{"signed":{"targets":[]}}""")]
    [InlineData("""{"signed":{"targets":{"matched":""")]
    public async Task GetConfigs_InvalidTargets_ReportsDeserializationError(string metadata)
    {
        var targets = Convert.ToBase64String(Encoding.UTF8.GetBytes(metadata));
        var response = $$"""{"targets":"{{targets}}","client_configs":["matched"]}""";
        var requestFactory = new TestRequestFactory(url => new TestApiRequest(url, responseContent: response));
        var discoveryService = new DiscoveryServiceMock();
        var api = RemoteConfigurationApi.Create(requestFactory, discoveryService);
        discoveryService.TriggerChange();

        await api.Invoking(x => x.GetConfigs(GetRequest()))
                 .Should()
                 .ThrowAsync<RemoteConfigurationDeserializationException>()
                 .WithInnerExceptionExactly<RemoteConfigurationDeserializationException, JsonException>()
                 .WithMessage($"* Original content length {response.Length} and content: '{response}'");
    }

    [Fact]
    public async Task GetConfigs_NullTargetsDictionary_PreservesVersion()
    {
        var targets = Convert.ToBase64String(Encoding.UTF8.GetBytes("""{"signed":{"version":2,"targets":null}}"""));
        var response = $$"""{"targets":"{{targets}}","client_configs":[]}""";
        var requestFactory = new TestRequestFactory(url => new TestApiRequest(url, responseContent: response));
        var discoveryService = new DiscoveryServiceMock();
        var api = RemoteConfigurationApi.Create(requestFactory, discoveryService);
        discoveryService.TriggerChange();

        var result = await api.GetConfigs(GetRequest());

        var signed = result!.Targets!.Signed!;
        signed.Version.Should().Be(2);
        signed.Targets.Should().BeNull();
    }

    private static void AssertTargetsDeserialization(GetRcmResponse result)
    {
        result.Should().NotBeNull();
        var targets = result?.Targets;
        targets.Should().NotBeNull();
        targets!.Signed.Should().NotBeNull();
        var signed = targets.Signed;
        signed.Version.Should().BeGreaterThan(0);
        signed.Custom.Should().NotBeNull();
    }

    private static GetRcmRequest GetRequest(string backendClientStage = null)
    {
        // We don't really care about this being "real" data, as long as it has the right shape,
        // but we'll keep it reasonable here for the sake of it
        var tracer = RcmClientTracer.Create(
            runtimeId: Guid.NewGuid().ToString(),
            tracerVersion: TracerConstants.SemanticVersion,
            service: nameof(RemoteConfigurationApiTests),
            env: "RCM Test",
            appVersion: "1.0.0",
            globalTags: ReadOnlyDictionary.Empty,
            processTags: ["a.b:c", "x.y:z"]);

        var state = new RcmClientState
        {
            RootVersion = 1,
            TargetsVersion = 0,
            BackendClientState = backendClientStage
        };

        // make sure we test with something valid at least
        var rcm = new RcmSubscriptionManager();
        rcm.SetCapability(RcmCapabilitiesIndices.ApmTracingTracingEnabled, true);
        var capabilities = rcm.GetCapabilities();

        var client = new RcmClient(Guid.NewGuid().ToString(), state)
        {
            Products = [RcmProducts.TracerFlareInitiated, RcmProducts.TracerFlareRequested],
            ClientTracer = tracer,
            Capabilities = capabilities,
        };

        return new GetRcmRequest(client);
    }
}
