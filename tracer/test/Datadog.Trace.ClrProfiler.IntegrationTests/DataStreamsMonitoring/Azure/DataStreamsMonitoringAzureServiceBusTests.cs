// <copyright file="DataStreamsMonitoringAzureServiceBusTests.cs" company="Datadog">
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
public class DataStreamsMonitoringAzureServiceBusTests : TestHelper
{
    public DataStreamsMonitoringAzureServiceBusTests(ITestOutputHelper output)
        : base("DataStreams.AzureServiceBus", output)
    {
        SetServiceVersion("1.0.0");
    }

    public static IEnumerable<object[]> GetPackageVersions()
        => from packageVersionArray in new string[] { string.Empty }
           select new string[] { packageVersionArray };

    [SkippableTheory]
    [MemberData(nameof(GetPackageVersions))]
    [Trait("Category", "EndToEnd")]
    [Trait("SkipInCI", "True")] // "This has only been tested on a live Azure Service Bus namespace using a connection string. Unskip this if you'd like to run locally or if you've correctly configured piotr-rojek/devopsifyme-sbemulator in CI"
    public async Task HandleProduceAndConsume(string packageVersion)
    {
        SetEnvironmentVariable(ConfigurationKeys.DataStreamsMonitoring.Enabled, "1");

        // If you want to use a custom connection string, set it here
        // SetEnvironmentVariable("ASB_CONNECTION_STRING", null);

        using var assertionScope = new AssertionScope();
        using var agent = EnvironmentHelper.GetMockAgent();
        using (await RunSampleAndWaitForExit(agent, packageVersion: packageVersion))
        {
            agent.SpanFilters.Add(s => s.Tags.TryGetValue("messaging.system", out var value) && value == "servicebus"); // Exclude the Admin requests
            var spans = await agent.WaitForSpansAsync(23);
            spans.Should().HaveCount(23);

            var settings = VerifyHelper.GetSpanVerifierSettings();
            settings.UseParameters(packageVersion);
            settings.AddDataStreamsScrubber();
            await Verifier.Verify(agent.DataStreams.PayloadsToPoints(), settings)
                          .UseFileName($"{nameof(DataStreamsMonitoringAzureServiceBusTests)}.{nameof(HandleProduceAndConsume)}")
                          .DisableRequireUniquePrefix();
        }
    }

    [SkippableTheory]
    [MemberData(nameof(GetPackageVersions))]
    [Trait("Category", "EndToEnd")]
    [Trait("SkipInCI", "True")] // This has only been tested on a live Azure Service Bus namespace using a connection string. Unskip this if you'd like to run locally or if you've correctly configured piotr-rojek/devopsifyme-sbemulator in CI
    public async Task ValidateSpanTags(string packageVersion)
    {
        SetEnvironmentVariable(ConfigurationKeys.DataStreamsMonitoring.Enabled, "1");

        // If you want to use a custom connection string, set it here
        // SetEnvironmentVariable("ASB_CONNECTION_STRING", null);

        using var assertionScope = new AssertionScope();
        using var agent = EnvironmentHelper.GetMockAgent();
        using (await RunSampleAndWaitForExit(agent, packageVersion: packageVersion))
        {
            agent.SpanFilters.Add(s => s.Tags.TryGetValue("messaging.system", out var value) && value == "servicebus"); // Exclude the Admin requests
            var spans = await agent.WaitForSpansAsync(23);
            spans.Should().HaveCount(23);
            var taggedSpans = spans.Where(s => s.Tags.ContainsKey("pathway.hash"));
            taggedSpans.Should().HaveCount(9); // 4 messages published, 5 messages consumed
        }
    }
}
