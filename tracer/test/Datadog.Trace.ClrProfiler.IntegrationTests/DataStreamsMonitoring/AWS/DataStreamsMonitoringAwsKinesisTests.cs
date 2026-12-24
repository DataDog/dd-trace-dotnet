// <copyright file="DataStreamsMonitoringAwsKinesisTests.cs" company="Datadog">
// Unless explicitly stated otherwise all files in this repository are licensed under the Apache 2 License.
// This product includes software developed at Datadog (https://www.datadoghq.com/). Copyright 2017 Datadog, Inc.
// </copyright>

using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using Datadog.Trace.ClrProfiler.IntegrationTests.Helpers;
using Datadog.Trace.Configuration;
using Datadog.Trace.TestHelpers;
using Datadog.Trace.TestHelpers.AutoInstrumentation.Containers;
using Datadog.Trace.TestHelpers.DataStreamsMonitoring;
using FluentAssertions;
using VerifyXunit;
using Xunit;
using Xunit.Abstractions;

namespace Datadog.Trace.ClrProfiler.IntegrationTests.AWS
{
    [Trait("RequiresDockerDependency", "true")]
    [Trait("DockerGroup", "2")]
    [Collection(LocalStackCollection.Name)]
    [UsesVerify]
    public class DataStreamsMonitoringAwsKinesisTests : TracingIntegrationTest
    {
        private readonly LocalStackFixture _localStackFixture;

        public DataStreamsMonitoringAwsKinesisTests(ITestOutputHelper output, LocalStackFixture localStackFixture)
            : base("AWS.Kinesis", output)
        {
            _localStackFixture = localStackFixture;
            ConfigureContainers(localStackFixture);
        }

        public override Result ValidateIntegrationSpan(MockSpan span, string metadataSchemaVersion) => span.Tags["span.kind"] switch
        {
            SpanKinds.Producer => span.IsAwsKinesisOutbound(),
            _ => throw new ArgumentException($"span.Tags[\"span.kind\"] is not a supported value for the AWS Kinesis integration: {span.Tags["span.kind"]}", nameof(span)),
        };

        [SkippableTheory]
        [CombinatorialOrPairwiseData]
        [Trait("Category", "EndToEnd")]
        public async Task SubmitsDsmMetrics(
            [PackageVersionData(nameof(PackageVersions.AwsKinesis))] string packageVersion,
            [MetadataSchemaVersionData] string metadataSchemaVersion)
        {
            SetEnvironmentVariable(ConfigurationKeys.DataStreamsMonitoring.Enabled, "1");
            SetEnvironmentVariable(ConfigurationKeys.PropagateProcessTags, "0");
            SetEnvironmentVariable("DD_TRACE_SPAN_ATTRIBUTE_SCHEMA", metadataSchemaVersion);
            var isExternalSpan = metadataSchemaVersion == "v0";
            var clientSpanServiceName = isExternalSpan ? $"{EnvironmentHelper.FullSampleName}-aws-kinesis" : EnvironmentHelper.FullSampleName;
            // From AWSSDK v4 on, the sample also puts records by stream ARN, to the same stream
            var hasStreamArn = !string.IsNullOrEmpty(packageVersion) && new Version(packageVersion) >= new Version("4.0.0");

            using var telemetry = this.ConfigureTelemetry();
            using (var agent = EnvironmentHelper.GetMockAgent())
            using (await RunSampleAndWaitForExit(agent, packageVersion: packageVersion))
            {
#if NETFRAMEWORK
                // The stream ARN lookup and two puts by stream ARN, sync and async
                var expectedCount = hasStreamArn ? 18 : 12;
                var frameworkName = "NetFramework";
#else
                var expectedCount = hasStreamArn ? 10 : 7;
                var frameworkName = "NetCore";
#endif
                var spans = await agent.WaitForSpansAsync(expectedCount);
                var kinesisSpans = spans.Where(
                    span => span.Tags.TryGetValue("component", out var component) && component == "aws-sdk");

                kinesisSpans.Should().NotBeEmpty();

                var taggedSpans = kinesisSpans.Where(s => s.Tags.ContainsKey("pathway.hash"));
                taggedSpans.Should().HaveCount(expected: hasStreamArn ? 4 : 2); // two more from v4 on, for the puts by stream ARN

                var dsPoints = await agent.WaitForDataStreamsPointsAsync(statsCount: 2);

                var settings = VerifyHelper.GetSpanVerifierSettings();
                settings.UseFileName($"{nameof(DataStreamsMonitoringAwsKinesisTests)}.{frameworkName}.Schema{metadataSchemaVersion.ToUpper()}");
                settings.AddDataStreamsScrubber();
                settings.AddSimpleScrubber(_localStackFixture.HostAndPort, "localhost:00000");

                await Verifier.Verify(MockDataStreamsPayload.Normalize(dsPoints), settings)
                          .DisableRequireUniquePrefix();

                await telemetry.AssertIntegrationEnabledAsync(IntegrationId.AwsKinesis);
            }
        }
    }
}
