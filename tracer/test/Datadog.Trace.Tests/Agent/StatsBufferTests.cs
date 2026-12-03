// <copyright file="StatsBufferTests.cs" company="Datadog">
// Unless explicitly stated otherwise all files in this repository are licensed under the Apache 2 License.
// This product includes software developed at Datadog (https://www.datadoghq.com/). Copyright 2017 Datadog, Inc.
// </copyright>

using System.Collections.Generic;
using System.Collections.Specialized;
using System.IO;
using System.Linq;
using Datadog.Trace.Agent;
using Datadog.Trace.Configuration;
using Datadog.Trace.Telemetry;
using Datadog.Trace.TestHelpers.Stats;
using FluentAssertions;
using MessagePack;
using Xunit;

namespace Datadog.Trace.Tests.Agent
{
    public class StatsBufferTests
    {
        private static readonly List<byte[]> EmptyTags = [];

        [Fact]
        public void KeyEquality()
        {
            var key1 = CreateKey("resource1", "service1", "operation1", "type1", 1, false);
            var key2 = CreateKey("resource1", "service1", "operation1", "type1", 1, false);

            key1.Should().Be(key2);
        }

        [Theory]
        [CombinatorialData]
        public void Serialization(bool propagateProcessTags, bool setServiceName)
        {
            const long expectedDuration = 42;

            // For Tracer Settings, the non mutable one.
            var collection = new NameValueCollection
            {
                { ConfigurationKeys.PropagateProcessTags, propagateProcessTags.ToString() },
            };
            IConfigurationSource source = new NameValueConfigurationSource(collection);

            var settings = MutableSettings.CreateForTesting(
                new(source),
                new()
                {
                    { ConfigurationKeys.Environment, "Env" },
                    { ConfigurationKeys.ServiceVersion, "v99.99" },
                    { ConfigurationKeys.ServiceName, setServiceName ? "AServiceName" : null },
                });

            var payload = new ClientStatsPayload(settings)
            {
                HostName = "Hostname",
            };

            var buffer = CreateBuffer(payload);

            var key1 = CreateKey("resource1", "service1", "operation1", "type1", 1, true);
            var key2 = CreateKey("resource2", "service2", "operation2", "type2", 2, false);
            var key3 = CreateKey("resource3", "service3", "operation3", "type3", 2, true);

            var statsBucket1 = new StatsBucket(key1, EmptyTags, EmptyTags) { Duration = 1, Errors = 11, Hits = 111, TopLevelHits = 10 };
            var statsBucket2 = new StatsBucket(key2, EmptyTags, EmptyTags) { Duration = 2, Errors = 22, Hits = 222, TopLevelHits = 20 };
            var statsBucket3 = new StatsBucket(key3, EmptyTags, EmptyTags) { Duration = 3, Errors = 0, Hits = 0, TopLevelHits = 0 };

            buffer.Buckets.Add(key1, statsBucket1);
            buffer.Buckets.Add(key2, statsBucket2);
            buffer.Buckets.Add(key3, statsBucket3);

            var stream = new MemoryStream();
            buffer.Serialize(stream, expectedDuration);
            var result = MessagePackSerializer.Deserialize<MockClientStatsPayload>(stream.ToArray());

            result.Hostname.Should().Be(payload.HostName);
            result.Env.Should().Be(payload.Details.Environment);
            result.Version.Should().Be(payload.Details.Version);
            result.Lang.Should().Be(TracerConstants.Language);
            result.TracerVersion.Should().Be(TracerConstants.SemanticVersion);
            result.RuntimeId.Should().Be(Tracer.RuntimeId);
            result.Sequence.Should().Be(1);
            result.AgentAggregation.Should().BeNull();
            result.Service.Should().Be(payload.Details.DefaultServiceName);
            result.Stats.Should().HaveCount(1);

            if (propagateProcessTags)
            {
                result.ProcessTags.Should().Contain(setServiceName ? "svc.user" : "svc.auto");
                result.ProcessTags.Should().NotContain(setServiceName ? "svc.auto" : "svc.user");
            }
            else
            {
                result.ProcessTags.Should().BeNull();
            }

            var bucket = result.Stats[0];

            bucket.Start.Should().Be(buffer.Start);
            bucket.Duration.Should().Be(expectedDuration);
            bucket.AgentTimeShift.Should().Be(0);
            bucket.Stats.Should().HaveCount(2); // statsBucket3 isn't serialized because it has no hits

            AssertStatsGroup(bucket.Stats.Single(g => g.Name == key1.OperationName), key1, statsBucket1);
            AssertStatsGroup(bucket.Stats.Single(g => g.Name == key2.OperationName), key2, statsBucket2);
        }

        [Fact]
        public void Reset()
        {
            var buffer = CreateBuffer(new ClientStatsPayload(MutableSettings.CreateForTesting(new(), [])));

            var key1 = CreateKey("resource1", "service1", "operation1", "type1", 1, false);
            var key2 = CreateKey("resource2", "service2", "operation2", "type2", 2, false);

            var statsBucket1 = new StatsBucket(key1, EmptyTags, EmptyTags) { Duration = 1, Errors = 11, Hits = 111, TopLevelHits = 10 };
            statsBucket1.AddOkDuration(10);
            statsBucket1.AddErrorDuration(20);
            var statsBucket2 = new StatsBucket(key2, EmptyTags, EmptyTags) { Duration = 2, Errors = 0, Hits = 0, TopLevelHits = 0 };

            buffer.Buckets.Add(key1, statsBucket1);
            buffer.Buckets.Add(key2, statsBucket2);

            // First reset - key1 should be cleared, key2 should be removed (because it has no hits)
            buffer.Reset();

            buffer.Buckets.Should().HaveCount(1);

            var kvp = buffer.Buckets.Single();

            kvp.Key.Should().Be(key1);

            kvp.Value.Duration.Should().Be(0);
            kvp.Value.OkSummary.GetCount().Should().Be(0);
            kvp.Value.ErrorSummary.GetCount().Should().Be(0);
            kvp.Value.Errors.Should().Be(0);
            kvp.Value.Hits.Should().Be(0);
            kvp.Value.TopLevelHits.Should().Be(0);

            // Second reset - key1 should be removed
            buffer.Reset();

            buffer.Buckets.Should().BeEmpty();
        }

        [Fact]
        public void Reset_WithUnallocatedSketches_LeavesSketchesNull()
        {
            var buffer = CreateBuffer(new ClientStatsPayload(MutableSettings.CreateForTesting(new(), [])));

            var key = CreateKey("resource1", "service1", "operation1", "type1", 1, false);
            var statsBucket = new StatsBucket(key, EmptyTags, EmptyTags) { Duration = 10, Errors = 0, Hits = 1, TopLevelHits = 1 };
            statsBucket.AddOkDuration(10);

            buffer.Buckets.Add(key, statsBucket);

            buffer.Reset();

            var retained = buffer.Buckets.Single().Value;
            retained.OkSummary.GetCount().Should().Be(0);
            retained.ErrorSummary.Should().BeNull();
        }

        [Fact]
        public void Serialization_EmptyAndClearedSketches_ProduceIdenticalEmptySketchBytes()
        {
            var payload = new ClientStatsPayload(MutableSettings.CreateForTesting(new(), []));
            var buffer = CreateBuffer(payload);

            var nullErrorKey = CreateKey("ok-only", "svc", "op", "web", 200, false);
            var nullErrorBucket = new StatsBucket(nullErrorKey, EmptyTags, EmptyTags) { Duration = 10, Hits = 1, TopLevelHits = 1 };
            nullErrorBucket.AddOkDuration(10);

            var clearedErrorKey = CreateKey("cleared-error", "svc", "op", "web", 200, false);
            var clearedErrorBucket = new StatsBucket(clearedErrorKey, EmptyTags, EmptyTags) { Duration = 10, Hits = 1, TopLevelHits = 1 };
            clearedErrorBucket.AddErrorDuration(50);
            clearedErrorBucket.Clear();
            clearedErrorBucket.Duration = 10;
            clearedErrorBucket.Hits = 1;
            clearedErrorBucket.TopLevelHits = 1;
            clearedErrorBucket.AddOkDuration(10);

            buffer.Buckets.Add(nullErrorKey, nullErrorBucket);
            buffer.Buckets.Add(clearedErrorKey, clearedErrorBucket);

            using var expectedEmptyStream = new MemoryStream();
            StatsBucket.CreateSketch().Serialize(expectedEmptyStream);
            var expectedEmptyBytes = expectedEmptyStream.ToArray();

            using var stream = new MemoryStream();
            buffer.Serialize(stream, 10_000_000_000);
            var result = MessagePackSerializer.Deserialize<MockClientStatsPayload>(stream.ToArray());

            var groups = result.Stats.Single().Stats;
            var nullErrorGroup = groups.Single(g => g.Resource == "ok-only");
            var clearedErrorGroup = groups.Single(g => g.Resource == "cleared-error");

            nullErrorBucket.ErrorSummary.Should().BeNull();
            nullErrorGroup.ErrorSummary.Should().Equal(expectedEmptyBytes);
            clearedErrorGroup.ErrorSummary.Should().Equal(expectedEmptyBytes);
        }

        [Fact]
        public void DatadogStatsBuffer_AlignsNextStartAndUsesConfiguredDuration()
        {
            const long secondNs = 1_000_000_000;
            var payload = new ClientStatsPayload(MutableSettings.CreateForTesting(new(), []));
            var current = CreateDatadogBuffer(payload, initialTimestampNs: 15 * secondNs);
            var next = CreateDatadogBuffer(payload, initialTimestampNs: 15 * secondNs);

            var nextStart = current.GetNextStart(boundaryNs: 27 * secondNs);
            var duration = current.GetDuration(nextStart, configuredDurationNs: 10 * secondNs);
            next.SetStart(nextStart);

            current.Start.Should().Be(10 * secondNs);
            next.Start.Should().Be(20 * secondNs);
            duration.Should().Be(10 * secondNs);
        }

        [Fact]
        public void OtlpStatsBuffer_UsesContiguousBoundaries()
        {
            const long secondNs = 1_000_000_000;
            var payload = new ClientStatsPayload(MutableSettings.CreateForTesting(new(), []));
            var current = CreateOtlpBuffer(payload, initialTimestampNs: 15 * secondNs);
            var next = CreateOtlpBuffer(payload, initialTimestampNs: 15 * secondNs);

            var nextStart = current.GetNextStart(boundaryNs: 27 * secondNs);
            var duration = current.GetDuration(nextStart, configuredDurationNs: 10 * secondNs);
            next.SetStart(nextStart);

            duration.Should().Be(12 * secondNs);
            next.Start.Should().Be(27 * secondNs);

            nextStart = next.GetNextStart(boundaryNs: 26 * secondNs);
            var backwardsDuration = next.GetDuration(nextStart, configuredDurationNs: 10 * secondNs);
            current.SetStart(nextStart);
            backwardsDuration.Should().Be(1);
            current.Start.Should().Be((27 * secondNs) + 1);
        }

        [Fact]
        public void Reset_ResetsActiveBucketCount()
        {
            var buffer = CreateBuffer(new ClientStatsPayload(MutableSettings.CreateForTesting(new(), [])));

            buffer.ActiveBucketCount.Should().Be(0);

            buffer.IncrementActiveBucketCount();
            buffer.IncrementActiveBucketCount();
            buffer.ActiveBucketCount.Should().Be(2);

            // The whole-key cap counts buckets hit this window; Reset must restart it at zero so retained
            // (zero-hit) buckets don't consume the cap in the next flush window.
            buffer.Reset();

            buffer.ActiveBucketCount.Should().Be(0);
        }

        [Fact]
        public void IncrementSequence()
        {
            var buffer = CreateBuffer(new ClientStatsPayload(MutableSettings.CreateForTesting(new(), [])));

            var key = CreateKey("resource1", "service1", "operation1", "type1", 1, false);
            var statsBucket = new StatsBucket(key, EmptyTags, EmptyTags) { Duration = 1, Errors = 11, Hits = 111, TopLevelHits = 10 };

            buffer.Buckets.Add(key, statsBucket);

            var stream = new MemoryStream();
            buffer.Serialize(stream, 1);
            var result = MessagePackSerializer.Deserialize<MockClientStatsPayload>(stream.ToArray());

            result.Sequence.Should().Be(1);

            stream = new MemoryStream();
            buffer.Serialize(stream, 1);
            result = MessagePackSerializer.Deserialize<MockClientStatsPayload>(stream.ToArray());

            result.Sequence.Should().Be(2);
        }

        [Fact]
        public void Serialization_EmitsEmptyAdditionalMetricTagsWhenEmpty()
        {
            var buffer = CreateBuffer(new ClientStatsPayload(MutableSettings.CreateForTesting(new(), [])));
            var key = CreateKey("resource", "service", "operation", "type", 200, false);
            var bucket = new StatsBucket(key, EmptyTags, EmptyTags) { Duration = 1, Hits = 1, TopLevelHits = 1 };
            buffer.Buckets.Add(key, bucket);

            var stream = new MemoryStream();
            buffer.Serialize(stream, 1);
            var result = MessagePackSerializer.Deserialize<MockClientStatsPayload>(stream.ToArray());

            result.Stats[0].Stats.Single().AdditionalMetricTags.Should().BeEmpty();
        }

        [Fact]
        public void Serialization_PopulatesAdditionalMetricTags()
        {
            var buffer = CreateBuffer(new ClientStatsPayload(MutableSettings.CreateForTesting(new(), [])));
            var key = CreateKey("resource", "service", "operation", "type", 200, false, additionalMetricTagsHash: 12345);
            var additionalTags = new List<byte[]>
            {
                System.Text.Encoding.UTF8.GetBytes("region:us-east-1"),
                System.Text.Encoding.UTF8.GetBytes("tenant:acme"),
            };
            var bucket = new StatsBucket(key, EmptyTags, additionalTags) { Duration = 1, Hits = 1, TopLevelHits = 1 };
            buffer.Buckets.Add(key, bucket);

            var stream = new MemoryStream();
            buffer.Serialize(stream, 1);
            var result = MessagePackSerializer.Deserialize<MockClientStatsPayload>(stream.ToArray());

            result.Stats[0].Stats.Single().AdditionalMetricTags.Should().Equal("region:us-east-1", "tenant:acme");
        }

        [Fact]
        public void Serialization_PopulatesTracerDdTagsFromGlobalTags()
        {
            var settings = MutableSettings.CreateForTesting(
                new(),
                new()
                {
                    { ConfigurationKeys.GlobalTags, "datacenter:us-east-1,tenant_id:acme-corp" },
                });

            var buffer = CreateBuffer(new ClientStatsPayload(settings));
            var key = CreateKey("resource", "service", "operation", "type", 200, false);
            var bucket = new StatsBucket(key, EmptyTags, EmptyTags) { Duration = 1, Hits = 1, TopLevelHits = 1 };
            buffer.Buckets.Add(key, bucket);

            var stream = new MemoryStream();
            buffer.Serialize(stream, 1);
            var result = MessagePackSerializer.Deserialize<MockClientStatsPayload>(stream.ToArray());

            result.TracerDdTags.Should().BeEquivalentTo("datacenter:us-east-1", "tenant_id:acme-corp");
        }

        [Fact]
        public void Serialization_EmitsEmptyTracerDdTagsWhenNoGlobalTags()
        {
            var buffer = CreateBuffer(new ClientStatsPayload(MutableSettings.CreateForTesting(new(), [])));
            var key = CreateKey("resource", "service", "operation", "type", 200, false);
            var bucket = new StatsBucket(key, EmptyTags, EmptyTags) { Duration = 1, Hits = 1, TopLevelHits = 1 };
            buffer.Buckets.Add(key, bucket);

            var stream = new MemoryStream();
            buffer.Serialize(stream, 1);
            var result = MessagePackSerializer.Deserialize<MockClientStatsPayload>(stream.ToArray());

            result.TracerDdTags.Should().NotBeNull().And.BeEmpty();
        }

        [Theory]
        [InlineData(null, 0)]  // NOT_SET (e.g. the whole-key overflow row)
        [InlineData(true, 1)]  // TRUE
        [InlineData(false, 2)] // FALSE
        public void Serialization_EncodesIsTraceRootTrilean(bool? isTraceRoot, int expectedWireValue)
        {
            var buffer = CreateBuffer(new ClientStatsPayload(MutableSettings.CreateForTesting(new(), [])));
            var key = CreateKey("resource", "service", "operation", "type", 200, false, isTraceRoot: isTraceRoot);
            var bucket = new StatsBucket(key, EmptyTags, EmptyTags) { Duration = 1, Hits = 1, TopLevelHits = 1 };
            buffer.Buckets.Add(key, bucket);

            var stream = new MemoryStream();
            buffer.Serialize(stream, 1);
            var result = MessagePackSerializer.Deserialize<MockClientStatsPayload>(stream.ToArray());

            result.Stats[0].Stats.Single().IsTraceRoot.Should().Be(expectedWireValue);
        }

        [Fact]
        public void KeyEquality_NewDimensions()
        {
            // Different SpanKind
            var key1 = CreateKey("r", "s", "o", "t", 0, false, spanKind: "client");
            var key2 = CreateKey("r", "s", "o", "t", 0, false, spanKind: "server");
            key1.Should().NotBe(key2);

            // Different IsTraceRoot
            var key3 = CreateKey("r", "s", "o", "t", 0, false, isTraceRoot: true);
            var key4 = CreateKey("r", "s", "o", "t", 0, false, isTraceRoot: false);
            key3.Should().NotBe(key4);

            // Different HttpMethod
            var key5 = CreateKey("r", "s", "o", "t", 0, false, httpMethod: "GET");
            var key6 = CreateKey("r", "s", "o", "t", 0, false, httpMethod: "POST");
            key5.Should().NotBe(key6);

            // Different HttpEndpoint
            var key7 = CreateKey("r", "s", "o", "t", 0, false, httpEndpoint: "/users/{id}");
            var key8 = CreateKey("r", "s", "o", "t", 0, false, httpEndpoint: "/orders/{id}");
            key7.Should().NotBe(key8);

            // Different GrpcStatusCode
            var key9 = CreateKey("r", "s", "o", "t", 0, false, grpcStatusCode: "0");
            var key10 = CreateKey("r", "s", "o", "t", 0, false, grpcStatusCode: "2");
            key9.Should().NotBe(key10);

            // Different ServiceSource
            var key11 = CreateKey("r", "s", "o", "t", 0, false, serviceSource: "integration");
            var key12 = CreateKey("r", "s", "o", "t", 0, false, serviceSource: "user");
            key11.Should().NotBe(key12);

            // Different PeerTagsHash
            var key13 = CreateKey("r", "s", "o", "t", 0, false, peerTagsHash: 1);
            var key14 = CreateKey("r", "s", "o", "t", 0, false, peerTagsHash: 2);
            key13.Should().NotBe(key14);
        }

        private static StatsBuffer CreateBuffer(ClientStatsPayload payload)
            => CreateDatadogBuffer(payload, initialTimestampNs: 0);

        private static StatsBuffer.DatadogStatsBuffer CreateDatadogBuffer(ClientStatsPayload payload, long initialTimestampNs)
            => new(payload, new StatsCardinalityLimiter(new TracerSettings()), new StatsCardinalityReporter(NullMetricsTelemetryCollector.Instance), initialTimestampNs);

        private static StatsBuffer.OtlpStatsBuffer CreateOtlpBuffer(ClientStatsPayload payload, long initialTimestampNs)
            => new(payload, new StatsCardinalityLimiter(new TracerSettings()), new StatsCardinalityReporter(NullMetricsTelemetryCollector.Instance), initialTimestampNs);

        private static StatsAggregationKey CreateKey(
            string resource,
            string service,
            string operationName,
            string type,
            int httpStatusCode,
            bool isSyntheticsRequest,
            string spanKind = null,
            bool? isTraceRoot = false,
            string httpMethod = null,
            string httpEndpoint = null,
            string grpcStatusCode = "",
            string serviceSource = null,
            ulong peerTagsHash = 0,
            ulong additionalMetricTagsHash = 0)
        {
            return new StatsAggregationKey(
                resource,
                service,
                operationName,
                type,
                httpStatusCode,
                isSyntheticsRequest,
                spanKind ?? string.Empty,
                isError: false,
                isTopLevel: false,
                isTraceRoot,
                httpMethod ?? string.Empty,
                httpEndpoint ?? string.Empty,
                grpcStatusCode,
                serviceSource ?? string.Empty,
                peerTagsHash,
                additionalMetricTagsHash,
                truncatedFields: StatsCardinalityTruncatedFields.None);
        }

        private static void AssertStatsGroup(MockClientGroupedStats group, StatsAggregationKey expectedKey, StatsBucket expectedBucket)
        {
            group.Service.Should().Be(expectedKey.Service);
            group.Name.Should().Be(expectedKey.OperationName);
            group.Resource.Should().Be(expectedKey.Resource);
            group.HttpStatusCode.Should().Be(expectedKey.HttpStatusCode);
            group.Type.Should().Be(expectedKey.Type);
            group.DbType.Should().BeNull();
            // Hits/Errors/TopLevelHits use stochastic rounding from double to long.
            // Test values are whole numbers, so stochastic rounding == truncation.
            group.Hits.Should().Be((long)expectedBucket.Hits);
            group.Errors.Should().Be((long)expectedBucket.Errors);
            group.Duration.Should().Be((long)expectedBucket.Duration);
            group.Synthetics.Should().Be(expectedKey.IsSyntheticsRequest);
            group.TopLevelHits.Should().Be((long)expectedBucket.TopLevelHits);
            group.SpanKind.Should().Be(expectedKey.SpanKind);
            // Trilean: NOT_SET=0, TRUE=1, FALSE=2
            group.IsTraceRoot.Should().Be(expectedKey.IsTraceRoot switch { true => 1, false => 2, _ => 0 });
            group.HttpMethod.Should().Be(expectedKey.HttpMethod);
            group.HttpEndpoint.Should().Be(expectedKey.HttpEndpoint);
            group.GrpcStatusCode.Should().Be(expectedKey.GrpcStatusCode);
            group.ServiceSource.Should().Be(expectedKey.ServiceSource);

            var stream = new MemoryStream();
            (expectedBucket.ErrorSummary ?? StatsBucket.CreateSketch()).Serialize(stream);
            group.ErrorSummary.Should().Equal(stream.ToArray());

            stream = new MemoryStream();
            (expectedBucket.OkSummary ?? StatsBucket.CreateSketch()).Serialize(stream);
            group.OkSummary.Should().Equal(stream.ToArray());
        }
    }
}
