// <copyright file="FlagEvaluationModuleTests.cs" company="Datadog">
// Unless explicitly stated otherwise all files in this repository are licensed under the Apache 2 License.
// This product includes software developed at Datadog (https://www.datadoghq.com/). Copyright 2017 Datadog, Inc.
// </copyright>

#nullable enable

using System;
using System.Collections;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Collections.Specialized;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Datadog.Trace.ClrProfiler.AutoInstrumentation.ManualInstrumentation;
using Datadog.Trace.Configuration;
using Datadog.Trace.Configuration.ConfigurationSources;
using Datadog.Trace.Configuration.Telemetry;
using Datadog.Trace.FeatureFlags;
using Datadog.Trace.FeatureFlags.Agentless;
using Datadog.Trace.FeatureFlags.FlagEvaluation;
using Datadog.Trace.FeatureFlags.Rcm.Model;
using Datadog.Trace.Telemetry;
using Datadog.Trace.TestHelpers;
using Datadog.Trace.Vendors.Newtonsoft.Json.Linq;
using FluentAssertions;
using Xunit;
using Xunit.Abstractions;

using FeatureFlagsValueType = Datadog.Trace.FeatureFlags.ValueType;

namespace Datadog.Trace.Tests.FeatureFlags;

[Collection(nameof(WebRequestCollection))]
public class FlagEvaluationModuleTests(ITestOutputHelper output)
{
    private readonly ITestOutputHelper _output = output;

    [Fact]
    public async Task AgentlessActivationAcceptsObservationsBeforeDiscovery()
    {
        var settings = Settings(8126, "agentless");
        var discovery = new FlagEvaluationTestDiscovery();
        var module = FeatureFlagsModule.Create(settings, new MockRcmSubscriptionManager(), _ => new FakeDeliverySource(), discovery)!;
        try
        {
            module.EvaluationWriter.Should().BeNull("events remain lazy until provider adoption");
            module.Activate();
            module.EvaluationWriter.Should().NotBeNull("Agentless delivery can use direct intake without discovering an Agent");
        }
        finally
        {
            await module.DisposeAsync();
        }
    }

    [Fact]
    public async Task ReachedDependencyIsImmediatelyEnqueuedThroughModuleWriter()
    {
        using var agent = MockTracerAgent.Create(_output);
        var received = new ConcurrentQueue<MockTracerAgent.EvpProxyPayload>();
        agent.EventPlatformProxyPayloadReceived += (_, args) => received.Enqueue(args.Value);
        var settings = Settings(agent.Port, "remote_config");
        var module = FeatureFlagsModule.Create(settings, new MockRcmSubscriptionManager(), discoveryService: FlagEvaluationTestDiscovery.Available(settings))!;
        try
        {
            module.Activate();
            var dependency = new Flag
            {
                Key = "dependency",
                Enabled = true,
                VariationType = FeatureFlagsValueType.String,
                Variations = new Dictionary<string, Variant> { ["on"] = new("on", "value") },
                Allocations = [new Allocation { Key = "dependency-allocation", DoLog = false, Splits = [new Split { VariationKey = "on", Shards = [] }] }],
            };
            var root = new Flag
            {
                Key = "root",
                Enabled = true,
                VariationType = FeatureFlagsValueType.String,
                Variations = new Dictionary<string, Variant> { ["selected"] = new("selected", "value") },
                Allocations =
                [
                    new Allocation
                    {
                        Key = "root-allocation",
                        DoLog = false,
                        Rules = [new Rule([new ConditionConfiguration { FlagEvaluation = new FlagEvaluationConfiguration { Key = "dependency" }, Operator = ConditionOperator.ONE_OF, Value = new object?[] { "on" } }])],
                        Splits = [new Split { VariationKey = "selected", Shards = [] }],
                    },
                ],
            };
            var flags = new FlagCollection { ["dependency"] = dependency, ["root"] = root };
            module.ApplyConfiguration(new ServerConfiguration { Flags = flags }).Should().BeTrue();

            module.Evaluate("root", FeatureFlagsValueType.String, "fallback", "subject", null).Variant.Should().Be("selected");
            await module.FlushAsync();

            received.Should().ContainSingle();
            var observations = JObject.Parse(received.Single().BodyInJson)["flagEvaluations"]!;
            observations.Should().ContainSingle();
            observations[0]!["flag"]!["key"]!.Value<string>().Should().Be("dependency");
        }
        finally
        {
            await module.DisposeAsync();
        }
    }

    [Theory]
    [CombinatorialData]
    public async Task DependencyEvaluationFeaturesAreTypedAndSplitAggregationBuckets(bool consent)
    {
        using var agent = MockTracerAgent.Create(_output);
        var received = new ConcurrentQueue<MockTracerAgent.EvpProxyPayload>();
        agent.EventPlatformProxyPayloadReceived += (_, args) => received.Enqueue(args.Value);
        var settings = Settings(agent.Port, "remote_config");
        var module = FeatureFlagsModule.Create(settings, new MockRcmSubscriptionManager(), discoveryService: FlagEvaluationTestDiscovery.Available(settings))!;
        try
        {
            module.Activate();
            Apply("first");
            module.Evaluate("root", FeatureFlagsValueType.String, "fallback", "subject", null).Variant.Should().Be("selected");
            Apply("second");
            module.Evaluate("root", FeatureFlagsValueType.String, "fallback", "subject", null).Variant.Should().Be("selected");
            await module.FlushAsync();

            var observations = received.SelectMany(payload => JObject.Parse(payload.BodyInJson)["flagEvaluations"]!).ToList();
            observations.Should().HaveCount(2, "different evaluation feature maps are different aggregation dimensions");
            observations.Select(row => row!["evaluation_count"]!.Value<int>()).Should().OnlyContain(count => count == 1);
            observations.Select(row => row!["features"]!["label"]!.Value<string>()).Should().BeEquivalentTo("first", "second");
            foreach (var row in observations)
            {
                row!["features"]!["enabled"]!.Type.Should().Be(JTokenType.Boolean);
                row["features"]!["enabled"]!.Value<bool>().Should().BeTrue();
                row["features"]!["weight"]!.Type.Should().Be(JTokenType.Float);
                row["features"]!["weight"]!.Value<double>().Should().Be(2.5);
                row["features"]!["label"]!.Type.Should().Be(JTokenType.String);
            }

            void Apply(string label)
            {
                var dependency = new Flag
                {
                    Key = "dependency",
                    Enabled = true,
                    VariationType = FeatureFlagsValueType.String,
                    Variations = new Dictionary<string, Variant> { ["on"] = new("on", "value") },
                    Allocations =
                    [
                        new Allocation
                        {
                            Key = "dependency-allocation",
                            DoLog = false,
                            Splits =
                            [
                                new Split
                                {
                                    VariationKey = "on",
                                    Shards = [],
                                    Features =
                                    [
                                        new Feature("enabled", true, ["EVALUATION"]),
                                        new Feature("weight", 2.5, ["EVALUATION"]),
                                        new Feature("label", label, ["EVALUATION"]),
                                    ],
                                },
                            ],
                        },
                    ],
                };
                var root = new Flag
                {
                    Key = "root",
                    Enabled = true,
                    VariationType = FeatureFlagsValueType.String,
                    Variations = new Dictionary<string, Variant> { ["selected"] = new("selected", "value") },
                    Allocations =
                    [
                        new Allocation
                        {
                            Key = "root-allocation",
                            DoLog = false,
                            Rules = [new Rule([new ConditionConfiguration { FlagEvaluation = new FlagEvaluationConfiguration { Key = "dependency" }, Operator = ConditionOperator.ONE_OF, Value = new object?[] { "on" } }])],
                            Splits = [new Split { VariationKey = "selected", Shards = [] }],
                        },
                    ],
                };
                module.ApplyConfiguration(new ServerConfiguration
                {
                    ObserveFullEvaluationData = consent,
                    Flags = new FlagCollection { ["dependency"] = dependency, ["root"] = root },
                }).Should().BeTrue();
            }
        }
        finally
        {
            await module.DisposeAsync();
        }
    }

    [Fact]
    public async Task ClosedWriterStillBuildsProviderDependencyBatchWithoutChangingResolution()
    {
        using var agent = MockTracerAgent.Create(_output);
        var settings = Settings(agent.Port, "remote_config");
        var module = FeatureFlagsModule.Create(settings, new MockRcmSubscriptionManager(), discoveryService: FlagEvaluationTestDiscovery.Available(settings))!;
        try
        {
            module.Activate();
            var writer = module.EvaluationWriter!;
            writer.Should().NotBeNull();
            await writer.CloseAsync(TimeSpan.FromSeconds(2));
            writer.HasCapacity().Should().BeFalse();

            var dependency = new Flag
            {
                Key = "dependency",
                Enabled = true,
                VariationType = FeatureFlagsValueType.String,
                Variations = new Dictionary<string, Variant> { ["on"] = new("on", "value") },
                Allocations = [new Allocation { Key = "dependency-allocation", DoLog = false, Splits = [new Split { VariationKey = "on", Shards = [] }] }],
            };
            var root = new Flag
            {
                Key = "root",
                Enabled = true,
                VariationType = FeatureFlagsValueType.String,
                Variations = new Dictionary<string, Variant> { ["selected"] = new("selected", "value") },
                Allocations =
                [
                    new Allocation
                    {
                        Key = "root-allocation",
                        DoLog = false,
                        Rules = [new Rule([new ConditionConfiguration { FlagEvaluation = new FlagEvaluationConfiguration { Key = "dependency" }, Operator = ConditionOperator.ONE_OF, Value = new object?[] { "on" } }])],
                        Splits = [new Split { VariationKey = "selected", Shards = [] }],
                    },
                ],
            };
            module.ApplyConfiguration(new ServerConfiguration
            {
                ObserveFullEvaluationData = true,
                Flags = new FlagCollection { ["dependency"] = dependency, ["root"] = root },
            }).Should().BeTrue();
            var attributes = new ThrowOnEnumerationDictionary();

            var evaluation = module.Evaluate("root", FeatureFlagsValueType.String, "fallback", "subject", attributes, deferExposure: true, reportRootEvaluation: true);

            evaluation.Value.Should().Be("value");
            attributes.WasEnumerated.Should().BeFalse("the stateless parent envelope never contains the customer Evaluation Context");
            evaluation.FlagMetadata.Should().ContainKey(FeatureFlagMetadataKeys.ExtendedEvaluationDetails);
            evaluation.FlagMetadata!.Should().NotContainKey(FeatureFlagMetadataKeys.PendingExposure);
            module.CommitExposure(evaluation.FlagMetadata).Should().Be(ExposureCommitResult.NothingPending);
        }
        finally
        {
            await module.DisposeAsync();
        }
    }

    [Fact]
    public async Task ClosedWriterCountsEveryUncollectedDependencyEvaluation()
    {
        var collector = new MetricsTelemetryCollector(Timeout.InfiniteTimeSpan);
        var writer = new FlagEvaluationWriter(
            _ => Task.CompletedTask,
            new Dictionary<string, string>(),
            metrics: collector);
        await writer.CloseAsync(TimeSpan.FromSeconds(2));
        var module = FeatureFlagsModule.Create(Settings(8126, "remote_config"), new MockRcmSubscriptionManager())!;
        try
        {
            module.SetEvaluationWriterForTesting(writer);
            var flags = new FlagCollection();
            var conditions = new List<ConditionConfiguration>();
            for (var i = 0; i < 3; i++)
            {
                var key = $"dependency-{i}";
                flags[key] = new Flag
                {
                    Key = key,
                    Enabled = true,
                    VariationType = FeatureFlagsValueType.String,
                    Variations = new Dictionary<string, Variant> { ["on"] = new("on", "value") },
                    Allocations = [new Allocation { Key = key + "-allocation", DoLog = false, Splits = [new Split { VariationKey = "on", Shards = [] }] }],
                };
                conditions.Add(
                    new ConditionConfiguration
                    {
                        FlagEvaluation = new FlagEvaluationConfiguration { Key = key },
                        Operator = ConditionOperator.ONE_OF,
                        Value = new object?[] { "on" },
                    });
            }

            flags["root"] = new Flag
            {
                Key = "root",
                Enabled = true,
                VariationType = FeatureFlagsValueType.String,
                Variations = new Dictionary<string, Variant> { ["on"] = new("on", "root-value") },
                Allocations =
                [
                    new Allocation
                    {
                        Key = "root-allocation",
                        DoLog = false,
                        Rules = [new Rule(conditions)],
                        Splits = [new Split { VariationKey = "on", Shards = [] }],
                    },
                ],
            };
            module.ApplyConfiguration(new ServerConfiguration { ObserveFullEvaluationData = true, Flags = flags }).Should().BeTrue();
            var attributes = new ThrowOnEnumerationDictionary();

            module.Evaluate("root", FeatureFlagsValueType.String, "fallback", "subject", attributes).Value.Should().Be("root-value");
            attributes.WasEnumerated.Should().BeFalse("unavailable delivery must not detach an unused dependency telemetry batch");

            collector.AggregateMetrics();
            var dropped = collector.GetMetrics().Metrics!
                                   .Single(metric => metric.Metric == "flagevaluation.rows.dropped"
                                                  && metric.Tags!.Contains("reason:closed"));
            dropped.Points.Sum(point => (double)point.Value).Should().Be(3);
        }
        finally
        {
            module.SetEvaluationWriterForTesting(null);
            await module.DisposeAsync();
            await collector.DisposeAsync();
        }
    }

    [Theory]
    [CombinatorialData]
    public async Task ClosedOrFullWriterSkipsLegacyRootTelemetrySnapshot(bool closed)
    {
        var release = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var entered = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var writer = new FlagEvaluationWriter(
            _ =>
            {
                entered.TrySetResult(true);
                return release.Task;
            },
            new Dictionary<string, string>(),
            queueCap: 1,
            flushInterval: TimeSpan.FromHours(1));
        var settings = Settings(8126, "remote_config");
        var module = FeatureFlagsModule.Create(settings, new MockRcmSubscriptionManager())!;
        try
        {
            if (closed)
            {
                await writer.CloseAsync(TimeSpan.FromSeconds(2));
            }
            else
            {
                writer.TryEnqueue(Observation()).Should().BeTrue();
                _ = writer.FlushAsync();
                (await Task.WhenAny(entered.Task, Task.Delay(TimeSpan.FromSeconds(30))))
                   .Should().BeSameAs(entered.Task);
                writer.TryEnqueue(Observation()).Should().BeTrue("the second observation must fill the bounded queue");
            }

            writer.HasCapacity().Should().BeFalse();
            module.SetEvaluationWriterForTesting(writer);
            var flag = FeatureFlagsHelpers.CreateExposureFlag();
            flag.Allocations![0].DoLog = false;
            module.ApplyConfiguration(new ServerConfiguration
            {
                ObserveFullEvaluationData = true,
                Flags = new FlagCollection { ["flag"] = flag },
            }).Should().BeTrue();
            var attributes = new ThrowOnEnumerationDictionary();

            var evaluation = module.Evaluate("flag", FeatureFlagsValueType.String, "fallback", "subject", attributes, deferExposure: false, reportRootEvaluation: true);

            evaluation.Value.Should().Be("tracked-value");
            attributes.WasEnumerated.Should().BeFalse("closed or saturated delivery must not snapshot root context");
        }
        finally
        {
            module.SetEvaluationWriterForTesting(null);
            release.TrySetResult(true);
            await writer.CloseAsync(TimeSpan.FromSeconds(2));
            await module.DisposeAsync();
        }
    }

    [Fact]
    public async Task LegacySdkRootEvaluationIsEnqueuedThroughAgentWriter()
    {
        using var agent = MockTracerAgent.Create(_output);
        var received = new ConcurrentQueue<MockTracerAgent.EvpProxyPayload>();
        agent.EventPlatformProxyPayloadReceived += (_, args) => received.Enqueue(args.Value);
        var settings = Settings(agent.Port, "remote_config");
        var module = FeatureFlagsModule.Create(settings, new MockRcmSubscriptionManager(), discoveryService: FlagEvaluationTestDiscovery.Available(settings))!;
        try
        {
            module.Activate();
            var flag = new Flag
            {
                Key = "root",
                Enabled = true,
                VariationType = FeatureFlagsValueType.String,
                Variations = new Dictionary<string, Variant> { ["on"] = new("on", "value") },
                Allocations = [new Allocation { Key = "root-allocation", DoLog = false, Splits = [new Split { VariationKey = "on", Shards = [] }] }],
            };
            module.ApplyConfiguration(new ServerConfiguration { Flags = new FlagCollection { ["root"] = flag } }).Should().BeTrue();

            module.Evaluate("root", FeatureFlagsValueType.String, "fallback", "subject", null, deferExposure: false).Variant.Should().Be("on");
            await module.FlushAsync();

            var observation = JObject.Parse(received.Should().ContainSingle().Subject.BodyInJson)["flagEvaluations"]!.Should().ContainSingle().Subject;
            observation["flag"]!["key"]!.Value<string>().Should().Be("root");
            observation["variant"]!["key"]!.Value<string>().Should().Be("on");
            observation["allocation"]!["key"]!.Value<string>().Should().Be("root-allocation");
        }
        finally
        {
            await module.DisposeAsync();
        }
    }

    [Fact]
    public async Task LegacySdkProviderNotReadyEvaluationPreservesErrorCode()
    {
        using var agent = MockTracerAgent.Create(_output);
        var received = new ConcurrentQueue<MockTracerAgent.EvpProxyPayload>();
        agent.EventPlatformProxyPayloadReceived += (_, args) => received.Enqueue(args.Value);
        var settings = Settings(agent.Port, "remote_config");
        var module = FeatureFlagsModule.Create(settings, new MockRcmSubscriptionManager(), discoveryService: FlagEvaluationTestDiscovery.Available(settings))!;
        try
        {
            module.Activate();

            module.Evaluate("root", FeatureFlagsValueType.String, "fallback", "subject", null, deferExposure: false, reportRootEvaluation: true).Error.Should().Be("PROVIDER_NOT_READY");
            await module.FlushAsync();

            var observation = JObject.Parse(received.Should().ContainSingle().Subject.BodyInJson)["flagEvaluations"]!.Should().ContainSingle().Subject;
            observation["flag"]!["key"]!.Value<string>().Should().Be("root");
            observation["error"]!["message"]!.Value<string>().Should().Be("PROVIDER_NOT_READY");
        }
        finally
        {
            await module.DisposeAsync();
        }
    }

    [Theory]
    [CombinatorialData]
    public async Task DependencyErrorTelemetryCannotBeBrokenByContextEnumeration(bool consent)
    {
        using var agent = MockTracerAgent.Create(_output);
        var received = new ConcurrentQueue<MockTracerAgent.EvpProxyPayload>();
        agent.EventPlatformProxyPayloadReceived += (_, args) => received.Enqueue(args.Value);
        var settings = Settings(agent.Port, "remote_config");
        var module = FeatureFlagsModule.Create(settings, new MockRcmSubscriptionManager(), discoveryService: FlagEvaluationTestDiscovery.Available(settings))!;
        try
        {
            module.Activate();
            var root = new Flag
            {
                Key = "root",
                Enabled = true,
                VariationType = FeatureFlagsValueType.String,
                Variations = new Dictionary<string, Variant> { ["selected"] = new("selected", "value") },
                Allocations =
                [
                    new Allocation
                    {
                        Key = "root-allocation",
                        DoLog = false,
                        Rules = [new Rule([new ConditionConfiguration { FlagEvaluation = new FlagEvaluationConfiguration { Key = "missing" }, Operator = ConditionOperator.ONE_OF, Value = new object?[] { "on" } }])],
                        Splits = [new Split { VariationKey = "selected", Shards = [] }],
                    },
                ],
            };
            module.ApplyConfiguration(new ServerConfiguration { ObserveFullEvaluationData = consent, Flags = new FlagCollection { ["root"] = root } }).Should().BeTrue();

            module.Evaluate("root", FeatureFlagsValueType.String, "fallback", "subject", new ThrowOnEnumerationDictionary()).Reason.Should().Be(EvaluationReason.Error);
            await module.FlushAsync();

            var observation = JObject.Parse(received.Should().ContainSingle().Subject.BodyInJson)["flagEvaluations"]!.Should().ContainSingle().Subject;
            observation["flag"]!["key"]!.Value<string>().Should().Be("missing");
            observation["error"]!["message"]!.Value<string>().Should().Be("FLAG_NOT_FOUND");
            observation["context"].Should().BeNull();
        }
        finally
        {
            await module.DisposeAsync();
        }
    }

    [Fact]
    public async Task DependencyBatchRetainsSuccessfulSiblingWhenLaterDependencyFails()
    {
        using var agent = MockTracerAgent.Create(_output);
        var received = new ConcurrentQueue<MockTracerAgent.EvpProxyPayload>();
        agent.EventPlatformProxyPayloadReceived += (_, args) => received.Enqueue(args.Value);
        var settings = Settings(agent.Port, "remote_config");
        var module = FeatureFlagsModule.Create(settings, new MockRcmSubscriptionManager(), discoveryService: FlagEvaluationTestDiscovery.Available(settings))!;
        try
        {
            module.Activate();
            var successful = new Flag
            {
                Key = "successful",
                Enabled = true,
                VariationType = FeatureFlagsValueType.String,
                Variations = new Dictionary<string, Variant> { ["on"] = new("on", "value") },
                Allocations = [new Allocation { Key = "successful-allocation", DoLog = true, Splits = [new Split { VariationKey = "on", Shards = [] }] }],
            };
            var root = new Flag
            {
                Key = "root",
                Enabled = true,
                VariationType = FeatureFlagsValueType.String,
                Variations = new Dictionary<string, Variant> { ["selected"] = new("selected", "value") },
                Allocations =
                [
                    new Allocation
                    {
                        Key = "root-allocation",
                        DoLog = true,
                        Rules =
                        [
                            new Rule(
                            [
                                new ConditionConfiguration { FlagEvaluation = new FlagEvaluationConfiguration { Key = "successful" }, Operator = ConditionOperator.ONE_OF, Value = new object?[] { "on" } },
                                new ConditionConfiguration { FlagEvaluation = new FlagEvaluationConfiguration { Key = "missing" }, Operator = ConditionOperator.ONE_OF, Value = new object?[] { "on" } },
                            ]),
                        ],
                        Splits = [new Split { VariationKey = "selected", Shards = [] }],
                    },
                ],
            };
            module.ApplyConfiguration(new ServerConfiguration { Flags = new FlagCollection { ["successful"] = successful, ["root"] = root } }).Should().BeTrue();

            var result = module.Evaluate("root", FeatureFlagsValueType.String, "fallback", "subject", null, deferExposure: false, reportRootEvaluation: false);
            result.Value.Should().Be("fallback");
            result.Reason.Should().Be(EvaluationReason.Error);
            result.Error.Should().Be("GENERAL");
            module.HasExposureApi.Should().BeFalse("failed graphs must discard all dependency and root exposures");
            await module.FlushAsync();

            var observations = JObject.Parse(received.Should().ContainSingle().Subject.BodyInJson)["flagEvaluations"]!;
            observations.Select(row => row!["flag"]!["key"]!.Value<string>()).Should().BeEquivalentTo(new[] { "successful", "missing" });
            observations.Single(row => row!["flag"]!["key"]!.Value<string>() == "successful")!["error"].Should().BeNull();
            observations.Single(row => row!["flag"]!["key"]!.Value<string>() == "missing")!["error"]!["message"]!.Value<string>().Should().Be("FLAG_NOT_FOUND");
        }
        finally
        {
            await module.DisposeAsync();
        }
    }

    [Theory]
    [InlineData("remote_config", "evp_proxy/v2")]
    public async Task DiscoveryStartsOneWriterAfterActivation(string source, string endpoint)
    {
        using var agent = MockTracerAgent.Create(_output);
        var received = new ConcurrentQueue<MockTracerAgent.EvpProxyPayload>();
        agent.EventPlatformProxyPayloadReceived += (_, args) => received.Enqueue(args.Value);
        var settings = Settings(agent.Port, source);
        var discovery = new FlagEvaluationTestDiscovery();
        var module = FeatureFlagsModule.Create(settings, new MockRcmSubscriptionManager(), _ => new FakeDeliverySource(), discovery)!;
        try
        {
            module.Activate();
            module.EvaluationWriter.Should().BeNull();
            discovery.Publish(settings.Manager.InitialExporterSettings, endpoint: null);
            module.EvaluationWriter.Should().BeNull("an Agent without EVP support cannot deliver these events");

            discovery.Publish(settings.Manager.InitialExporterSettings, endpoint);
            var writer = module.EvaluationWriter!;
            writer.Should().NotBeNull();
            discovery.Publish(settings.Manager.InitialExporterSettings, endpoint);
            module.EvaluationWriter.Should().BeSameAs(writer);
            writer.TryEnqueue(Observation()).Should().BeTrue();
            await module.FlushAsync();
            received.Should().ContainSingle("only observations admitted after discovery are retained");

            await module.DisposeAsync();
            discovery.Publish(settings.Manager.InitialExporterSettings, endpoint);
            module.EvaluationWriter.Should().BeNull("late discovery must not restart a disposed module");
            writer.TryEnqueue(Observation()).Should().BeFalse();
        }
        finally
        {
            await module.DisposeAsync();
        }
    }

    [Fact]
    public async Task ChangingAgentRequiresDiscoveryForThatEndpointButKeepsWriterContext()
    {
        using var original = MockTracerAgent.Create(_output);
        using var updated = MockTracerAgent.Create(_output);
        var received = new ConcurrentQueue<MockTracerAgent.EvpProxyPayload>();
        updated.EventPlatformProxyPayloadReceived += (_, args) => received.Enqueue(args.Value);
        var settings = Settings(original.Port, "remote_config");
        var discovery = FlagEvaluationTestDiscovery.Available(settings);
        var module = FeatureFlagsModule.Create(settings, new MockRcmSubscriptionManager(), discoveryService: discovery)!;
        try
        {
            module.Activate();
            var writer = module.EvaluationWriter!;
            writer.Should().NotBeNull();
            var updatedExporter = UpdateSettings(settings, updated.Port, "new-env");
            module.EvaluationWriter.Should().BeNull("the original Agent's capabilities do not apply at the new address");
            discovery.Publish(settings.Manager.InitialExporterSettings);
            module.EvaluationWriter.Should().BeNull("an in-flight old discovery response must not reopen admission");
            discovery.Publish(updatedExporter);
            module.EvaluationWriter.Should().BeSameAs(writer, "changing the Agent must not relabel the writer's events");
            discovery.Publish(settings.Manager.InitialExporterSettings);
            module.EvaluationWriter.Should().BeSameAs(writer, "late responses from the old Agent must not invalidate the new Agent's discovery");
            writer.TryEnqueue(Observation()).Should().BeTrue();
            await module.FlushAsync();
            JObject.Parse(received.Single().BodyInJson)["context"]!["env"]!.Value<string>().Should().Be("unknown");

            discovery.Publish(updatedExporter, endpoint: null);
            module.EvaluationWriter.Should().BeNull("withdrawn EVP support closes admission");
        }
        finally
        {
            await module.DisposeAsync();
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task DiscoveryForNewAgentCanArriveBeforeSettingsCallback(bool initiallyAvailable)
    {
        using var original = MockTracerAgent.Create(_output);
        using var updated = MockTracerAgent.Create(_output);
        var received = new ConcurrentQueue<MockTracerAgent.EvpProxyPayload>();
        updated.EventPlatformProxyPayloadReceived += (_, args) => received.Enqueue(args.Value);
        var settings = Settings(original.Port, "remote_config");
        var discovery = initiallyAvailable ? FlagEvaluationTestDiscovery.Available(settings) : new FlagEvaluationTestDiscovery();
        // Shared discovery subscribes before this module. Its poll can finish between
        // its settings callback and this module's callback for the same update.
        using var discoverySettings = settings.Manager.SubscribeToChanges(changes =>
        {
            if (changes.UpdatedExporter is { } exporter)
            {
                discovery.Publish(exporter);
            }
        });
        var module = FeatureFlagsModule.Create(settings, new MockRcmSubscriptionManager(), discoveryService: discovery)!;
        try
        {
            module.Activate();
            var originalWriter = module.EvaluationWriter;
            UpdateSettings(settings, updated.Port, "new-env");
            var writer = module.EvaluationWriter!;
            writer.Should().NotBeNull("discovery must work regardless of the order its response and settings callbacks arrive");
            if (initiallyAvailable)
            {
                writer.Should().BeSameAs(originalWriter);
            }

            writer.TryEnqueue(Observation()).Should().BeTrue();
            await module.FlushAsync();
            JObject.Parse(received.Single().BodyInJson)["context"]!["env"]!.Value<string>().Should().Be(initiallyAvailable ? "unknown" : "new-env");
        }
        finally
        {
            await module.DisposeAsync();
        }
    }

    [Fact]
    public async Task ChangingAgentBackDoesNotReuseEarlierDiscovery()
    {
        var settings = Settings(8126, "remote_config");
        var discovery = FlagEvaluationTestDiscovery.Available(settings);
        var module = FeatureFlagsModule.Create(settings, new MockRcmSubscriptionManager(), discoveryService: discovery)!;
        try
        {
            module.Activate();
            module.EvaluationWriter.Should().NotBeNull();
            UpdateSettings(settings, 18126, "other-agent");
            module.EvaluationWriter.Should().BeNull();
            UpdateSettings(settings, 8126, "original-agent");
            module.EvaluationWriter.Should().BeNull("returning to an earlier address still requires discovery for the new settings");
        }
        finally
        {
            await module.DisposeAsync();
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task DelayedDiscoveryFromEarlierVisitCannotChangeCurrentAdmission(bool currentAgentSupportsEvp)
    {
        var settings = Settings(8126, "remote_config");
        var originalExporter = settings.Manager.InitialExporterSettings;
        var discovery = new FlagEvaluationTestDiscovery();
        var staleEndpoint = currentAgentSupportsEvp ? null : "evp_proxy/v2";
        discovery.Publish(originalExporter, staleEndpoint);
        var module = FeatureFlagsModule.Create(settings, new MockRcmSubscriptionManager(), discoveryService: discovery)!;
        try
        {
            module.Activate();
            UpdateSettings(settings, 18126, "other-agent");
            var currentExporter = UpdateSettings(settings, 8126, "original-agent");
            discovery.Publish(currentExporter, currentAgentSupportsEvp ? "evp_proxy/v2" : null);
            (module.EvaluationWriter is not null).Should().Be(currentAgentSupportsEvp);

            // Replay a callback captured during the first visit after the new discovery completed.
            discovery.Publish(originalExporter, staleEndpoint);
            (module.EvaluationWriter is not null).Should().Be(currentAgentSupportsEvp, "the same address does not make an old exporter generation current");
        }
        finally
        {
            await module.DisposeAsync();
        }
    }

    [Theory]
    [InlineData("remote_config")]
    public async Task NoAgentDoesNotStartEvaluationWriterOrDisableConfiguration(string source)
    {
        var delivery = new FakeDeliverySource();
        var rcm = new MockRcmSubscriptionManager();
        var module = FeatureFlagsModule.Create(Settings(8126, source), rcm, _ => delivery)!;
        try
        {
            module.Activate();

            module.EvaluationEventsEnabled.Should().BeTrue("configuration enablement must not latch Agent availability at provider construction");
            module.EvaluationWriter.Should().BeNull("without discovered Agent support, no events should be prepared or queued");
            delivery.Started.Should().Be(source == "agentless" ? 1 : 0);
            rcm.HasAnySubscription.Should().Be(source == "remote_config");
            module.GetExposureApi().Should().NotBeNull("the existing exposure lifecycle is outside this gate");
            var result = module.Evaluate("missing", FeatureFlagsValueType.String, "fallback", "subject", null);
            result.Value.Should().Be("fallback");
            result.Error.Should().Be("PROVIDER_NOT_READY");
            var flag = FeatureFlagsHelpers.CreateExposureFlag();
            flag.Allocations![0].DoLog = false;
            module.ApplyConfiguration(new ServerConfiguration { ObserveFullEvaluationData = true, Flags = new FlagCollection { ["flag"] = flag } }).Should().BeTrue();
            var attributes = new ThrowOnEnumerationDictionary();
            var evaluated = module.Evaluate("flag", FeatureFlagsValueType.String, "fallback", "subject", attributes, deferExposure: false, reportRootEvaluation: true);
            evaluated.Value.Should().Be("tracked-value");
            evaluated.Error.Should().BeNull();
            attributes.WasEnumerated.Should().BeFalse();
            module.EvaluationWriter.Should().BeNull("configuration delivery does not imply an Agent is available for events");
            await module.FlushAsync();
        }
        finally
        {
            await module.DisposeAsync();
        }
    }

    [Theory]
    [InlineData("remote_config")]
    [InlineData("agentless")]
    public async Task EventKillSwitchDoesNotDisableConfigurationOrExposure(string source)
    {
        var values = new NameValueCollection
        {
            [ConfigurationKeys.FeatureFlags.FeatureFlagsConfigurationSource] = source,
            [ConfigurationKeys.FeatureFlags.FlaggingEvaluationCountsEnabled] = "false",
        };
        var delivery = new FakeDeliverySource();
        var rcm = new MockRcmSubscriptionManager();
        var settings = new TracerSettings(new NameValueConfigurationSource(values));
        var module = FeatureFlagsModule.Create(settings, rcm, _ => delivery, FlagEvaluationTestDiscovery.Available(settings))!;
        try
        {
            module.Should().NotBeNull();
            module.EvaluationEventsEnabled.Should().BeFalse();
            module.Activate();
            module.EvaluationWriter.Should().BeNull("disabled events must not allocate a sender or background consumer");
            delivery.Started.Should().Be(source == "agentless" ? 1 : 0);
            rcm.HasAnySubscription.Should().Be(source == "remote_config");
            module.GetExposureApi().Should().NotBeNull("explicit experiment exposures have a separate lifecycle");
            await module.FlushAsync();
        }
        finally
        {
            await module.DisposeAsync();
        }
    }

    [Theory]
    [InlineData("remote_config")]
    [InlineData("agentless")]
    public async Task ActivationOwnsOneWriterIndependentOfConfigurationSource(string source)
    {
        using var agent = MockTracerAgent.Create(_output);
        var received = new ConcurrentQueue<MockTracerAgent.EvpProxyPayload>();
        agent.EventPlatformProxyPayloadReceived += (_, args) => received.Enqueue(args.Value);
        var delivery = new FakeDeliverySource();
        var settings = Settings(agent.Port, source);
        var module = FeatureFlagsModule.Create(settings, new MockRcmSubscriptionManager(), _ => delivery, FlagEvaluationTestDiscovery.Available(settings))!;
        try
        {
            module.EvaluationWriter.Should().BeNull("provider adoption activates the writer, not tracer startup");
            module.EvaluationEventsEnabled.Should().BeTrue("the provider reads the setting before lazy writer activation");
            await Task.WhenAll(Enumerable.Range(0, 8).Select(_ => Task.Run(module.Activate)));
            var writer = module.EvaluationWriter!;
            writer.Should().NotBeNull();
            module.Activate();
            module.EvaluationWriter.Should().BeSameAs(writer);
            delivery.Started.Should().Be(source == "agentless" ? 1 : 0);
            writer.TryEnqueue(Observation()).Should().BeTrue();
            await module.FlushAsync();
            received.Should().ContainSingle();
            var request = received.Single();
            request.PathAndQuery.Should().Be("/evp_proxy/v2/api/v2/flagevaluation");
            request.Headers["DD-API-KEY"].Should().BeNull();
            request.BodyInJson.Should().NotContain("private-subject");

            writer.TryEnqueue(Observation()).Should().BeTrue();
            var close = module.DisposeAsync();
            module.EvaluationWriter.Should().BeNull();
            await close;
            received.Should().HaveCount(2, "shutdown drains the accepted evaluation");
            writer.TryEnqueue(Observation()).Should().BeFalse();
            module.Activate();
            module.EvaluationWriter.Should().BeNull();
            await module.DisposeAsync();
            delivery.Disposed.Should().Be(source == "agentless" ? 1 : 0);
        }
        finally
        {
            await module.DisposeAsync();
        }
    }

    [Theory]
    [InlineData("together")]
    [InlineData("exporter-first")]
    [InlineData("context-first")]
    public async Task WriterCapturesLatestServiceContextAtActivationButKeepsExporterUpdates(string updateOrder)
    {
        using var original = MockTracerAgent.Create(_output);
        using var updated = MockTracerAgent.Create(_output);
        var originalRequests = new ConcurrentQueue<MockTracerAgent.EvpProxyPayload>();
        var updatedRequests = new ConcurrentQueue<MockTracerAgent.EvpProxyPayload>();
        original.EventPlatformProxyPayloadReceived += (_, args) => originalRequests.Enqueue(args.Value);
        updated.EventPlatformProxyPayloadReceived += (_, args) => updatedRequests.Enqueue(args.Value);
        var settings = Settings(original.Port, "remote_config");
        var discovery = FlagEvaluationTestDiscovery.Available(settings);
        var module = FeatureFlagsModule.Create(settings, new MockRcmSubscriptionManager(), discoveryService: discovery)!;
        try
        {
            if (updateOrder == "exporter-first")
            {
                settings.Manager.UpdateManualConfigurationSettings(
                    new ManualInstrumentationConfigurationSource(
                        new Dictionary<string, object?>
                        {
                            [TracerSettingKeyConstants.AgentUriKey] = new Uri($"http://127.0.0.1:{updated.Port}"),
                        },
                        useDefaultSources: true),
                    NullConfigurationTelemetry.Instance);
            }
            else if (updateOrder == "context-first")
            {
                UpdateSettings(settings, original.Port, "before");
            }

            var updatedExporter = UpdateSettings(settings, updated.Port, "before");
            discovery.Publish(updatedExporter);
            module.Activate();
            var writer = module.EvaluationWriter!;
            writer.TryEnqueue(Observation()).Should().BeTrue();
            await module.FlushAsync();
            originalRequests.Should().BeEmpty();
            updatedRequests.Should().ContainSingle();
            var initialContext = JObject.Parse(updatedRequests.Single().BodyInJson)["context"]!;
            initialContext["env"]!.Value<string>().Should().Be("before");
            initialContext["service"]!.Value<string>().Should().Be("updated-service");
            initialContext["version"]!.Value<string>().Should().Be("2");

            var returnedExporter = UpdateSettings(settings, original.Port, "after");
            discovery.Publish(returnedExporter);
            module.EvaluationWriter.Should().BeSameAs(writer);
            writer.TryEnqueue(Observation()).Should().BeTrue();
            await module.FlushAsync();
            originalRequests.Should().ContainSingle();
            var context = JObject.Parse(originalRequests.Single().BodyInJson)["context"]!;
            context["env"]!.Value<string>().Should().Be("before", "service tags are fixed for the writer lifetime even when its Agent address changes");
            context["service"]!.Value<string>().Should().Be("updated-service");
            context["version"]!.Value<string>().Should().Be("2");
            await module.DisposeAsync();
            UpdateSettings(settings, updated.Port, "disposed");
            writer.TryEnqueue(Observation()).Should().BeFalse();
            await module.FlushAsync();
            updatedRequests.Should().ContainSingle();
        }
        finally
        {
            await module.DisposeAsync();
        }
    }

    [Fact]
    public async Task ServiceContextIsFixedBeforeTheFirstEventAndAcrossFlushes()
    {
        using var agent = MockTracerAgent.Create(_output);
        var received = new ConcurrentQueue<MockTracerAgent.EvpProxyPayload>();
        agent.EventPlatformProxyPayloadReceived += (_, args) => received.Enqueue(args.Value);
        var settings = Settings(agent.Port, "remote_config");
        var module = FeatureFlagsModule.Create(settings, new MockRcmSubscriptionManager(), discoveryService: FlagEvaluationTestDiscovery.Available(settings))!;
        try
        {
            module.Activate();
            var writer = module.EvaluationWriter!;
            UpdateSettings(settings, agent.Port, "after-activation").Should().BeSameAs(settings.Manager.InitialExporterSettings);
            module.EvaluationWriter.Should().BeSameAs(writer, "service-only updates do not invalidate Agent discovery");
            writer.TryEnqueue(Observation()).Should().BeTrue();
            UpdateSettings(settings, agent.Port, "while-buffered");
            writer.TryEnqueue(Observation()).Should().BeTrue();
            await module.FlushAsync();
            received.Should().ContainSingle();
            AssertOriginalContext(received.Single(), 2);

            UpdateSettings(settings, agent.Port, "after-flush");
            writer.TryEnqueue(Observation()).Should().BeTrue();
            await module.FlushAsync();
            received.Should().HaveCount(2);
            AssertOriginalContext(received.Last(), 1);
        }
        finally
        {
            await module.DisposeAsync();
        }

        static void AssertOriginalContext(MockTracerAgent.EvpProxyPayload request, int count)
        {
            var payload = JObject.Parse(request.BodyInJson);
            payload["context"]!["service"]!.Value<string>().Should().Be("module-test");
            payload["context"]!["env"]!.Value<string>().Should().Be("unknown");
            payload["context"]!["version"]!.Value<string>().Should().Be("unknown");
            payload["flagEvaluations"]![0]!["evaluation_count"]!.Value<int>().Should().Be(count);
        }
    }

    [Fact]
    public async Task ActivationRacingDisposalDoesNotLeaveAnAvailableWriter()
    {
        for (var i = 0; i < 20; i++)
        {
            var settings = Settings(8126, "remote_config");
            var discovery = FlagEvaluationTestDiscovery.Available(settings);
            var module = FeatureFlagsModule.Create(settings, new MockRcmSubscriptionManager(), discoveryService: discovery)!;
            await Task.WhenAll(Task.Run(module.Activate), Task.Run(module.Dispose), Task.Run(() => discovery.Publish(settings.Manager.InitialExporterSettings)));
            await module.DisposeAsync();
            module.EvaluationWriter.Should().BeNull();
            module.Activate();
            module.EvaluationWriter.Should().BeNull();
        }
    }

    [Fact]
    public async Task FailingConfigurationSourceFactoryDoesNotStartAnotherWriterOnReactivation()
    {
        var settings = Settings(8126, "agentless");
        var module = FeatureFlagsModule.Create(settings, new MockRcmSubscriptionManager(), _ => throw new InvalidOperationException("source-factory-failure"), FlagEvaluationTestDiscovery.Available(settings))!;
        try
        {
            Action activate = module.Activate;
            activate.Should().Throw<InvalidOperationException>();
            var writer = module.EvaluationWriter;
            writer.Should().NotBeNull();
            activate.Should().NotThrow("activation was already claimed, even if configuration-source startup failed");
            module.EvaluationWriter.Should().BeSameAs(writer);
        }
        finally
        {
            await module.DisposeAsync();
        }
    }

    private static ExporterSettings UpdateSettings(TracerSettings settings, int port, string env)
    {
        var exporter = settings.Manager.InitialExporterSettings;
        using var subscription = settings.Manager.SubscribeToChanges(changes => exporter = changes.UpdatedExporter ?? changes.PreviousExporter);
        settings.Manager.UpdateManualConfigurationSettings(
            new ManualInstrumentationConfigurationSource(
                new Dictionary<string, object?>
                {
                    [TracerSettingKeyConstants.AgentUriKey] = new Uri($"http://127.0.0.1:{port}"),
                    [TracerSettingKeyConstants.EnvironmentKey] = env,
                    [TracerSettingKeyConstants.ServiceNameKey] = "updated-service",
                    [TracerSettingKeyConstants.ServiceVersionKey] = "2",
                },
                useDefaultSources: true),
            NullConfigurationTelemetry.Instance);
        return exporter;
    }

    private static TracerSettings Settings(int port, string source) => new(new NameValueConfigurationSource(new NameValueCollection
    {
        [ConfigurationKeys.FeatureFlags.FeatureFlagsConfigurationSource] = source,
        [ConfigurationKeys.AgentUri] = $"http://127.0.0.1:{port}/",
        [ConfigurationKeys.ApiKey] = "config-only-secret",
        [ConfigurationKeys.ServiceName] = "module-test",
    }));

    private static FlagEvalEvent Observation() => new("flag", "variant", null, "private-subject", 1790000000000, null);

    private sealed class ThrowOnEnumerationDictionary : IDictionary<string, object?>
    {
        public bool WasEnumerated { get; private set; }

        public ICollection<string> Keys => [];

        public ICollection<object?> Values => [];

        public int Count => 0;

        public bool IsReadOnly => false;

        public object? this[string key]
        {
            get => null;
            set
            {
            }
        }

        public void Add(string key, object? value)
        {
        }

        public void Add(KeyValuePair<string, object?> item)
        {
        }

        public void Clear()
        {
        }

        public bool Contains(KeyValuePair<string, object?> item) => false;

        public bool ContainsKey(string key) => false;

        public void CopyTo(KeyValuePair<string, object?>[] array, int arrayIndex)
        {
        }

        public IEnumerator<KeyValuePair<string, object?>> GetEnumerator()
        {
            WasEnumerated = true;
            throw new InvalidOperationException("attributes must not be copied without consent");
        }

        public bool Remove(string key) => false;

        public bool Remove(KeyValuePair<string, object?> item) => false;

        public bool TryGetValue(string key, out object? value)
        {
            value = null;
            return false;
        }

        IEnumerator IEnumerable.GetEnumerator() => GetEnumerator();
    }

    private sealed class FakeDeliverySource : IFeatureFlagsDeliverySource
    {
        public int Started { get; private set; }

        public int Disposed { get; private set; }

        public bool OmitsFlagSelection => false;

        public void Start() => Started++;

        public void UpdateFlagSelection(FlagSelection selection)
        {
        }

        public void Dispose() => Disposed++;
    }
}
