// <copyright file="FfeProductTests.cs" company="Datadog">
// Unless explicitly stated otherwise all files in this repository are licensed under the Apache 2 License.
// This product includes software developed at Datadog (https://www.datadoghq.com/). Copyright 2017 Datadog, Inc.
// </copyright>

#nullable enable

using System.Collections.Generic;
using System.Text;
using Datadog.Trace.FeatureFlags;
using Datadog.Trace.FeatureFlags.Rcm;
using Datadog.Trace.FeatureFlags.Rcm.Model;
using Datadog.Trace.RemoteConfigurationManagement;
using Datadog.Trace.Vendors.Newtonsoft.Json;
using Datadog.Trace.Vendors.Newtonsoft.Json.Linq;
using FluentAssertions;
using Xunit;

using FeatureFlagsValueType = Datadog.Trace.FeatureFlags.ValueType;

namespace Datadog.Trace.Tests.FeatureFlags;

public class FfeProductTests
{
    [Fact]
    public void UpdateFromRcm_WhenTheSameFileIsModifiedRepeatedly_HoldsOneVersionOfIt()
    {
        var delivered = new List<KeyValuePair<string, ServerConfiguration>>();
        var product = new FfeProduct(configurations => delivered = configurations);
        var path = RemoteConfigurationPath.FromPath($"datadog/2/{RcmProducts.FfeFlags}/test-config/config");

        for (var version = 1; version <= 3; version++)
        {
            product.UpdateFromRcm(ConfigUpdate(path, version), null);
        }

        // Each update replaces the file's previous version. Appending instead grows the list by a
        // full copy of the flags file on every update, for the life of the process.
        delivered.Should().ContainSingle().Which.Key.Should().Be(path.Path);
    }

    [Fact]
    public void UpdateFromRcm_SelectedDocumentReplacesThePreviousDocumentWhole()
    {
        var delivered = new List<KeyValuePair<string, ServerConfiguration>>();
        var product = new FfeProduct(configurations => delivered = configurations);
        var firstPath = RemoteConfigurationPath.FromPath($"datadog/2/{RcmProducts.FfeFlags}/first/config");
        var secondPath = RemoteConfigurationPath.FromPath($"datadog/2/{RcmProducts.FfeFlags}/second/config");
        var first = new ServerConfiguration
        {
            CreatedAt = "first-created-at",
            Format = "first-format",
            Environment = new Datadog.Trace.FeatureFlags.Rcm.Model.Environment { Name = "first-environment" },
            EvaluatorParams = new JObject { ["maxDependencyDepth"] = 1 },
            Flags = new FlagCollection { ["first-flag"] = new Flag { Key = "first-flag", Enabled = true, VariationType = FeatureFlagsValueType.Boolean } },
        };
        var second = new ServerConfiguration
        {
            ObserveFullEvaluationData = true,
            CreatedAt = "second-created-at",
            Flags = new FlagCollection { ["second-flag"] = new Flag { Key = "second-flag", Enabled = true, VariationType = FeatureFlagsValueType.Boolean } },
        };

        product.UpdateFromRcm(ConfigUpdate(firstPath, 1, JsonConvert.SerializeObject(first)), null);
        product.UpdateFromRcm(ConfigUpdate(secondPath, 1, JsonConvert.SerializeObject(second)), null);

        var selected = delivered.Should().ContainSingle().Subject;
        selected.Key.Should().Be(secondPath.Path);
        selected.Value.ObserveFullEvaluationData.Should().BeTrue();
        selected.Value.CreatedAt.Should().Be("second-created-at");
        selected.Value.Format.Should().BeNull();
        selected.Value.Environment.Should().BeNull();
        selected.Value.EvaluatorParamsField.IsPresent.Should().BeFalse();
        selected.Value.Flags.Should().ContainKey("second-flag").And.NotContainKey("first-flag");
    }

    [Fact]
    public void UpdateFromRcm_TransitionsBetweenSelectedDocumentsWithoutAnEmptyState()
    {
        var deliveries = new List<List<KeyValuePair<string, ServerConfiguration>>>();
        var product = new FfeProduct(configurations => deliveries.Add([.. configurations]));
        var firstPath = RemoteConfigurationPath.FromPath($"datadog/2/{RcmProducts.FfeFlags}/first/config");
        var secondPath = RemoteConfigurationPath.FromPath($"datadog/2/{RcmProducts.FfeFlags}/second/config");

        product.UpdateFromRcm(ConfigUpdate(firstPath, 1), null);
        product.UpdateFromRcm(
            ConfigUpdate(secondPath, 1),
            new Dictionary<string, List<RemoteConfigurationPath>> { [RcmProducts.FfeFlags] = [firstPath] });

        deliveries.Should().HaveCount(2);
        deliveries[1].Should().ContainSingle().Which.Key.Should().Be(secondPath.Path);

        // A stale removal for an unselected path must not withdraw the current document.
        product.UpdateFromRcm([], new Dictionary<string, List<RemoteConfigurationPath>> { [RcmProducts.FfeFlags] = [firstPath] });
        deliveries.Should().HaveCount(2);

        product.UpdateFromRcm([], new Dictionary<string, List<RemoteConfigurationPath>> { [RcmProducts.FfeFlags] = [secondPath] });
        deliveries.Should().HaveCount(3);
        deliveries[2].Should().BeEmpty();
    }

    [Fact]
    public void UpdateFromRcm_MalformedReplacementDoesNotDivergeFromDeliveredState()
    {
        var deliveries = new List<List<KeyValuePair<string, ServerConfiguration>>>();
        var product = new FfeProduct(configurations => deliveries.Add([.. configurations]));
        var firstPath = RemoteConfigurationPath.FromPath($"datadog/2/{RcmProducts.FfeFlags}/first/config");
        var secondPath = RemoteConfigurationPath.FromPath($"datadog/2/{RcmProducts.FfeFlags}/second/config");

        product.UpdateFromRcm(ConfigUpdate(firstPath, 1), null);
        var details = product.UpdateFromRcm(
            ConfigUpdate(secondPath, 1, "{"),
            new Dictionary<string, List<RemoteConfigurationPath>> { [RcmProducts.FfeFlags] = [firstPath] });

        // If the failed transition did not notify withdrawal, the product must still
        // remember the configuration that its consumer is serving.
        product.UpdateFromRcm(
            [],
            new Dictionary<string, List<RemoteConfigurationPath>> { [RcmProducts.FfeFlags] = [firstPath] });

        deliveries.Should().HaveCount(2);
        deliveries[1].Should().BeEmpty();
        details.Should().ContainSingle().Which.Should().Match<ApplyDetails>(
            detail => detail.Filename == secondPath.Path
                   && detail.ApplyState == ApplyStates.ERROR
                   && !string.IsNullOrWhiteSpace(detail.Error));
    }

    [Theory]
    [InlineData("2026-11-02T00:00:00+05:00")]
    [InlineData("2026-11-02T00:00:00Z")]
    [InlineData("2026-11-02T00:00:00")]
    public void UpdateFromRcm_KeepsDateLikeStringsAsConfigured(string text)
    {
        // Default Newtonsoft date parsing turns these into dates, in the host's time zone for offsets. The
        // agentless parser keeps them as strings.
        var delivered = new List<KeyValuePair<string, ServerConfiguration>>();
        var product = new FfeProduct(configurations => delivered = configurations);
        var path = RemoteConfigurationPath.FromPath($"datadog/2/{RcmProducts.FfeFlags}/test-config/config");
        var json = """
            {"flags":{"date-flag":{"key":"date-flag","enabled":true,"variationType":"STRING",
              "variations":{"on":{"key":"on","value":"TEXT"}},
              "allocations":[{"key":"alloc","splits":[{"variationKey":"on","shards":[],
                "features":[{"key":"starts","value":"TEXT","destinations":["HOOK"]}]}]}]}}}
            """.Replace("TEXT", text);

        product.UpdateFromRcm(ConfigUpdate(path, 1, json), null);

        var flag = delivered.Should().ContainSingle().Subject.Value.Flags!["date-flag"];
        flag.Variations!["on"].Value.Should().Be(text);
        flag.Allocations![0].Splits![0].Features![0].Value.Should().Be(text);
    }

    [Theory]
    [InlineData("2020-11-02T00:00:00+05:00")]
    [InlineData("2020-11-02T00:00:00.123456Z")]
    public void UpdateFromRcm_KeepsDateLikeStringsInConditionsJsonValuesAndAllocationDates(string text)
    {
        var delivered = new List<KeyValuePair<string, ServerConfiguration>>();
        var product = new FfeProduct(configurations => delivered = configurations);
        var path = RemoteConfigurationPath.FromPath($"datadog/2/{RcmProducts.FfeFlags}/test-config/config");
        var json = """
            {"flags":{"json-flag":{"key":"json-flag","enabled":true,"variationType":"JSON",
              "variations":{"on":{"key":"on","value":{"launch":{"at":"TEXT"}}}},
              "allocations":[{"key":"alloc","startAt":"TEXT",
                "rules":[{"conditions":[{"attribute":"launch","operator":"ONE_OF","value":["TEXT"]}]}],
                "splits":[{"variationKey":"on","shards":[]}]}]}}}
            """.Replace("TEXT", text);

        product.UpdateFromRcm(ConfigUpdate(path, 1, json), null);

        var configuration = delivered.Should().ContainSingle().Subject.Value;
        configuration.Flags!["json-flag"].Allocations![0].StartAt.Should().Be(text);
        var result = new FeatureFlagsEvaluator(null, configuration)
            .Evaluate("json-flag", FeatureFlagsValueType.Json, null, new EvaluationContext("user", new Dictionary<string, object?> { ["launch"] = text }));

        result.Reason.Should().Be(EvaluationReason.TargetingMatch, "the ONE_OF value keeps its configured text");
        var launch = result.Value.Should().BeOfType<Dictionary<string, object?>>().Subject["launch"];
        launch.Should().BeOfType<Dictionary<string, object?>>().Which["at"].Should().Be(text, "a nested date-like string stays a string");
    }

    private static Dictionary<string, List<RemoteConfiguration>> ConfigUpdate(RemoteConfigurationPath path, int version, string? json = null)
    {
        json ??= JsonConvert.SerializeObject(new ServerConfiguration());
        return new Dictionary<string, List<RemoteConfiguration>>
        {
            [RcmProducts.FfeFlags] = [new RemoteConfiguration(path, Encoding.UTF8.GetBytes(json), json.Length, new Dictionary<string, string> { { "sha256", version.ToString() } }, version)]
        };
    }
}
