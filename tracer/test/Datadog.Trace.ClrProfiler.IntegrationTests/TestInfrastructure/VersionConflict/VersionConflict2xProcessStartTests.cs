// <copyright file="VersionConflict2xProcessStartTests.cs" company="Datadog">
// Unless explicitly stated otherwise all files in this repository are licensed under the Apache 2 License.
// This product includes software developed at Datadog (https://www.datadoghq.com/). Copyright 2017 Datadog, Inc.
// </copyright>

using System.IO;
using System.Linq;
using System.Threading.Tasks;
using Datadog.Trace.TestHelpers;
using FluentAssertions;
using Xunit;
using Xunit.Abstractions;

namespace Datadog.Trace.ClrProfiler.IntegrationTests.VersionConflict
{
    /// <summary>
    /// Tests ContainerMetadataTryGetInodeIntegration, which only has an effect when the 2.x tracer runs `stat`,
    /// i.e. on Linux when the container ID isn't available in /proc/self/cgroup (e.g. cgroup v2).
    /// </summary>
    public class VersionConflict2xProcessStartTests : TestHelper
    {
        public VersionConflict2xProcessStartTests(ITestOutputHelper output)
            : base("VersionConflict.2x.ProcessStart", output)
        {
        }

        [SkippableTheory]
        [CombinatorialData]
        public async Task DoesNotTraceStatCommand(bool runtimeMetricsEnabled)
        {
            // With runtime metrics enabled, the 2.x tracer registers as a child tracer before it creates its Api, so tracing
            // the `stat` call re-enters the 2.x tracer initialization, which throws instead of creating a span
            SetEnvironmentVariable("DD_RUNTIME_METRICS_ENABLED", runtimeMetricsEnabled ? "1" : "0");

            using var agent = EnvironmentHelper.GetMockAgent(useStatsD: runtimeMetricsEnabled);
            using var processResult = await RunSampleAndWaitForExit(agent);

            var spans = await agent.WaitForSpansAsync(1);

            // The 2.x tracer sends "cid-<container id>" as the entity ID when it found the container ID, without running `stat`
            var foundContainerId = agent.TraceRequestHeaders
                                        .Where(headers => headers["Datadog-Meta-Tracer-Version"]?.StartsWith("2.") == true)
                                        .Any(headers => headers["Datadog-Entity-ID"]?.StartsWith("cid-") == true);
            if (!EnvironmentTools.IsLinux() || foundContainerId)
            {
                throw new SkipException("The 2.x tracer only runs `stat` on Linux when the container ID isn't available");
            }

            spans.Should().ContainSingle().Which.Name.Should().Be("Manual");

            var logFiles = Directory.GetFiles(LogDirectory, $"dotnet-tracer-managed-*-{processResult.Process.Id}.log");
            logFiles.Should().NotBeEmpty();
            logFiles.SelectMany(File.ReadLines)
                    .Where(line => line.Contains("Error creating or populating execute command scope"))
                    .Should()
                    .BeEmpty();
        }
    }
}
