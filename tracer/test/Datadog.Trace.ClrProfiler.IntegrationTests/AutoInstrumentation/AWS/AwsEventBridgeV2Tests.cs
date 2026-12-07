// <copyright file="AwsEventBridgeV2Tests.cs" company="Datadog">
// Unless explicitly stated otherwise all files in this repository are licensed under the Apache 2 License.
// This product includes software developed at Datadog (https://www.datadoghq.com/). Copyright 2017 Datadog, Inc.
// </copyright>

using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using Datadog.Trace.Configuration;
using Datadog.Trace.TestHelpers;
using FluentAssertions;
using Xunit;
using Xunit.Abstractions;

namespace Datadog.Trace.ClrProfiler.IntegrationTests.AWS
{
    public class AwsEventBridgeV2Tests : TracingIntegrationTest
    {
        private static readonly string[] ExpectedOperations = ["CreateEventBus", "PutEvents", "PutRawEvents", "ListEventBuses", "DeleteEventBus"];

        public AwsEventBridgeV2Tests(ITestOutputHelper output)
            : base("AWS.EventBridgeV2", output)
        {
        }

        public static IEnumerable<object[]> GetEnabledConfig()
            => from packageVersionArray in PackageVersions.AwsEventBridgeV2
               from metadataSchemaVersion in new[] { "v0", "v1" }
               select new[] { packageVersionArray[0], metadataSchemaVersion };

        public override Result ValidateIntegrationSpan(MockSpan span, string metadataSchemaVersion)
            => span.IsAwsEventBridgeV2Request(metadataSchemaVersion);

        [SkippableTheory]
        [MemberData(nameof(GetEnabledConfig))]
        [Trait("Category", "EndToEnd")]
        public async Task SubmitsTraces(string packageVersion, string metadataSchemaVersion)
        {
            SkipIfNoAwsCredentials();

            SetEnvironmentVariable("DD_TRACE_SPAN_ATTRIBUTE_SCHEMA", metadataSchemaVersion);
            var isExternalSpan = metadataSchemaVersion == "v0";
            var clientSpanServiceName = isExternalSpan ? $"{EnvironmentHelper.FullSampleName}-aws-eventbridgev2" : EnvironmentHelper.FullSampleName;

            using var telemetry = this.ConfigureTelemetry();
            using var agent = EnvironmentHelper.GetMockAgent();
            using (await RunSampleAndWaitForExit(agent, packageVersion: packageVersion))
            {
#if NETFRAMEWORK
                const int runs = 2;
#else
                const int runs = 1;
#endif
                // manual scope + 5 fixed operations + at least one DescribeEventBus, per run
                var spans = await agent.WaitForSpansAsync(runs * 7);
                var eventBridgeSpans = spans
                                      .Where(s => s.Tags.TryGetValue("aws.service", out var service) && service == "EventBridgeV2")
                                      .ToList();

                ValidateIntegrationSpans(eventBridgeSpans, metadataSchemaVersion, expectedServiceName: clientSpanServiceName, isExternalSpan: isExternalSpan);

                foreach (var operation in ExpectedOperations)
                {
                    eventBridgeSpans.Count(s => s.Resource == $"EventBridgeV2.{operation}").Should().Be(runs, $"each {operation} call should produce exactly one span");
                }

                eventBridgeSpans.Count(s => s.Resource == "EventBridgeV2.DescribeEventBus").Should().BeGreaterOrEqualTo(runs);

                foreach (var span in eventBridgeSpans.Where(s => s.Resource is "EventBridgeV2.PutEvents" or "EventBridgeV2.PutRawEvents"))
                {
                    span.Tags.Should().ContainKey("aws.event_bus.arn");
                    span.Tags.Should().ContainKey("aws.event_bus.name");
                }

                await telemetry.AssertIntegrationEnabledAsync(IntegrationId.AwsEventBridgeV2);
            }
        }

        [SkippableFact]
        [Trait("Category", "EndToEnd")]
        public async Task IntegrationDisabled()
        {
            SkipIfNoAwsCredentials();

            SetEnvironmentVariable($"DD_TRACE_{nameof(IntegrationId.AwsEventBridgeV2)}_ENABLED", "false");

            using var telemetry = this.ConfigureTelemetry();
            var packageVersion = PackageVersions.AwsEventBridgeV2.First()[0] as string;
            using var agent = EnvironmentHelper.GetMockAgent();
            using (await RunSampleAndWaitForExit(agent, packageVersion: packageVersion))
            {
                var spans = await agent.WaitForSpansAsync(1, returnAllOperations: true);

                spans.Should().NotBeEmpty();
                spans.Where(s => s.Tags.TryGetValue("aws.service", out var service) && service == "EventBridgeV2").Should().BeEmpty();
                await telemetry.AssertIntegrationDisabledAsync(IntegrationId.AwsEventBridgeV2);
            }
        }

        // LocalStack does not support EventBridgeV2 yet, so these tests only run against a real AWS account.
        private static void SkipIfNoAwsCredentials()
            => Skip.If(
                string.IsNullOrEmpty(Environment.GetEnvironmentVariable("AWS_ACCESSKEY")),
                "Set AWS_ACCESSKEY, AWS_SECRETKEY and AWS_REGION to run the EventBridgeV2 integration tests.");
    }
}
