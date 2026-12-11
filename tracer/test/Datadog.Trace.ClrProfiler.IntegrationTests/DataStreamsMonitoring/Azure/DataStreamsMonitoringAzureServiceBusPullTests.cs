// <copyright file="DataStreamsMonitoringAzureServiceBusPullTests.cs" company="Datadog">
// Unless explicitly stated otherwise all files in this repository are licensed under the Apache 2 License.
// This product includes software developed at Datadog (https://www.datadoghq.com/). Copyright 2017 Datadog, Inc.
// </copyright>

using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using Datadog.Trace.Configuration;
using Datadog.Trace.TestHelpers;
using Datadog.Trace.TestHelpers.DataStreamsMonitoring;
using FluentAssertions;
using FluentAssertions.Execution;
using VerifyXunit;
using Xunit;
using Xunit.Abstractions;

namespace Datadog.Trace.ClrProfiler.IntegrationTests.Azure;

[UsesVerify]
public class DataStreamsMonitoringAzureServiceBusPullTests : TestHelper
{
    public DataStreamsMonitoringAzureServiceBusPullTests(ITestOutputHelper output)
        : base("DataStreams.AzureServiceBusPull", output)
    {
        SetServiceVersion("1.0.0");
    }

    public static IEnumerable<object[]> GetPackageVersions()
        => from packageVersionArray in new string[] { string.Empty }
           select new[] { packageVersionArray };

    [SkippableTheory]
    [MemberData(nameof(GetPackageVersions))]
    [Trait("Category", "EndToEnd")]
    [Trait("SkipInCI", "True")] // Requires a running Azure Service Bus emulator (or a live namespace via ASB_CONNECTION_STRING): the sample's connection string targets a local emulator.
    public async Task HandleProduceConsumeForwardAndConsume(string packageVersion)
    {
        SetEnvironmentVariable(ConfigurationKeys.DataStreamsMonitoring.Enabled, "1");
        SetEnvironmentVariable("DD_TRACE_OTEL_ENABLED", "true");

        using var assertionScope = new AssertionScope();
        using var agent = EnvironmentHelper.GetMockAgent();
        using (await RunSampleAndWaitForExit(agent, packageVersion: packageVersion))
        {
            agent.SpanFilters.Add(s => s.Tags.TryGetValue("messaging.system", out var value) && value == "servicebus"); // Exclude the Admin requests
            var spans = await agent.WaitForSpansAsync(11);
            spans.Should().HaveCount(11);

            var settings = VerifyHelper.GetSpanVerifierSettings();
            settings.UseParameters(packageVersion);
            settings.AddDataStreamsScrubber();
            await Verifier.Verify(agent.DataStreams.PayloadsToPoints(), settings)
                          .UseFileName($"{nameof(DataStreamsMonitoringAzureServiceBusPullTests)}.{nameof(HandleProduceConsumeForwardAndConsume)}")
                          .DisableRequireUniquePrefix();
        }
    }

    [SkippableTheory]
    [MemberData(nameof(GetPackageVersions))]
    [Trait("Category", "EndToEnd")]
    [Trait("SkipInCI", "True")] // Requires a running Azure Service Bus emulator (or a live namespace via ASB_CONNECTION_STRING): the sample's connection string targets a local emulator.
    public async Task ValidateSpanTags(string packageVersion)
    {
        SetEnvironmentVariable(ConfigurationKeys.DataStreamsMonitoring.Enabled, "1");
        SetEnvironmentVariable("DD_TRACE_OTEL_ENABLED", "true");

        using var assertionScope = new AssertionScope();
        using var agent = EnvironmentHelper.GetMockAgent();
        using (await RunSampleAndWaitForExit(agent, packageVersion: packageVersion))
        {
            agent.SpanFilters.Add(s => s.Tags.TryGetValue("messaging.system", out var value) && value == "servicebus"); // Exclude the Admin requests
            var spans = await agent.WaitForSpansAsync(11);
            spans.Should().HaveCount(11);
            var taggedSpans = spans.Where(s => s.Tags.ContainsKey("pathway.hash"));
            taggedSpans.Should().HaveCount(4); // 2 messages produced, 2 messages consumed
        }
    }
}
