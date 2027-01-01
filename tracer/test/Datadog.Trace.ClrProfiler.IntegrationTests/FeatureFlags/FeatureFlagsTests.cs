// <copyright file="FeatureFlagsTests.cs" company="Datadog">
// Unless explicitly stated otherwise all files in this repository are licensed under the Apache 2 License.
// This product includes software developed at Datadog (https://www.datadoghq.com/). Copyright 2017 Datadog, Inc.
// </copyright>

using System;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using Datadog.Trace.Configuration;
using Datadog.Trace.FeatureFlags.Rcm.Model;
using Datadog.Trace.RemoteConfigurationManagement;
using Datadog.Trace.TestHelpers;
using Datadog.Trace.Vendors.Newtonsoft.Json;
using FluentAssertions;
using FluentAssertions.Execution;
using Xunit;
using Xunit.Abstractions;

namespace Datadog.Trace.ClrProfiler.IntegrationTests.FeatureFlags;

#if NETFRAMEWORK
// The .NET Framework tests use NGEN which is a global thing, so make sure we don't parallelize
// Include these tests in the ManualInstrumentation batch
[Collection(nameof(ManualInstrumentationTests))]
#endif
public class FeatureFlagsTests : TestHelper
{
    public FeatureFlagsTests(ITestOutputHelper output)
        : base("OpenFeature", output)
    {
    }

    [SkippableTheory]
    [MemberData(nameof(PackageVersions.OpenFeature), MemberType = typeof(PackageVersions))]
    [Trait("RunOnWindows", "True")]
    public async Task FfeEnabled(string packageVersion)
    {
        int eventsReceived = 0;
        using var agent = EnvironmentHelper.GetMockAgent();
        var request1 = agent.SetupRcm(
            Output,
            [
                ((object)new ServerConfiguration
                {
                    Flags = FeatureFlagsHelpers.CreateAllFlags(),
                },
                RcmProducts.FfeFlags,
                nameof(FeatureFlagsTests))
            ]);

        agent.EventPlatformProxyPayloadReceived += (sender, e) =>
        {
            if (e.Value.PathAndQuery.EndsWith("api/v2/exposures"))
            {
                Interlocked.Increment(ref eventsReceived);
                e.Value.Headers["Content-Encoding"].Should().Be("gzip");
                var payload = JsonConvert.DeserializeObject(e.Value.BodyInJson);
                return;
            }
        };

        var output = await RunTest(agent, enabled: true, packageVersion: packageVersion);

        Assert.NotNull(output);
        Assert.Contains("<INSTRUMENTED>", output);
        Assert.Contains("<INITIALIZED: READY>", output);
        Assert.Contains("Eval (nonexistent) : ", output);
        Assert.Contains("Eval (simple-string) : <OK: ", output);
        Assert.Contains("Eval (rule-based-flag) : <OK: ", output);
        Assert.Contains("Eval (numeric-rule-flag) : <OK: ", output);
        Assert.Contains("Eval (time-based-flag) : <OK: ", output);
        Assert.Contains("Eval (exposure-flag) : <OK: ", output);
        Assert.Contains("Exit. OK", output);
        Assert.True(eventsReceived > 0);
    }

    [SkippableFact]
    [Trait("RunOnWindows", "True")]
    public async Task FfeDisabled()
    {
        using var agent = EnvironmentHelper.GetMockAgent();
        var output = await RunTest(agent, enabled: false);
        Assert.NotNull(output);
        Assert.Contains("<INSTRUMENTED>", output);
        Assert.Contains("FeatureFlagsSdk is disabled", output);
    }

    // The provider falls back to reading the environment itself, so only the configuration
    // file case proves that GetExperimentationOptOutMode is rewritten.
    [SkippableTheory]
    [InlineData(false)]
    [InlineData(true)]
    [Trait("RunOnWindows", "True")]
    public async Task ExperimentationOptOutImmediate(bool useConfigurationFile)
    {
        using var agent = EnvironmentHelper.GetMockAgent();
        agent.SetupRcm(
            Output,
            [
                ((object)new ServerConfiguration
                {
                    Flags = FeatureFlagsHelpers.CreateAllFlags(),
                },
                RcmProducts.FfeFlags,
                nameof(FeatureFlagsTests))
            ]);

        var configurationFile = Path.Combine(Path.GetTempPath(), $"ffe-opt-out-{Guid.NewGuid():N}.json");
        try
        {
            if (useConfigurationFile)
            {
                File.WriteAllText(configurationFile, $"{{\"{ConfigurationKeys.FeatureFlags.ExperimentationOptOutMode}\": \"immediate\"}}");
                SetEnvironmentVariable(ConfigurationKeys.ConfigurationFileName, configurationFile);
            }
            else
            {
                SetEnvironmentVariable(ConfigurationKeys.FeatureFlags.ExperimentationOptOutMode, "immediate");
            }

            var output = await RunTest(agent, arguments: "opt-out");

            output.Should().Contain("<INSTRUMENTED>");
            output.Should().Contain("<OPT-OUT: OK>");
        }
        finally
        {
            File.Delete(configurationFile);
        }
    }

    private async Task<string> RunTest(MockTracerAgent agent, bool enabled = true, bool usePublishWithRID = false, string packageVersion = "", string arguments = null)
    {
        SetEnvironmentVariable(ConfigurationKeys.Rcm.PollInterval, "0.5");
        SetEnvironmentVariable("DD_EXPERIMENTAL_FLAGGING_PROVIDER_ENABLED", enabled ? "1" : "0");
        using var telemetry = this.ConfigureTelemetry();
        using var assert = new AssertionScope();
        using var process = await RunSampleAndWaitForExit(agent, arguments: arguments, packageVersion: packageVersion, usePublishWithRID: usePublishWithRID);

        return process.StandardOutput.ToString();
    }
}
