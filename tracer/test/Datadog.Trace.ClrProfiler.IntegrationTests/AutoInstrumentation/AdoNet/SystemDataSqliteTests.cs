// <copyright file="SystemDataSqliteTests.cs" company="Datadog">
// Unless explicitly stated otherwise all files in this repository are licensed under the Apache 2 License.
// This product includes software developed at Datadog (https://www.datadoghq.com/). Copyright 2017 Datadog, Inc.
// </copyright>

using System;
using System.Linq;
using System.Runtime.InteropServices;
using System.Text.RegularExpressions;
using System.Threading.Tasks;
using Datadog.Trace.ClrProfiler.IntegrationTests.Helpers;
using Datadog.Trace.Configuration;
using Datadog.Trace.TestHelpers;
using FluentAssertions;
using VerifyXunit;
using Xunit;
using Xunit.Abstractions;

namespace Datadog.Trace.ClrProfiler.IntegrationTests.AdoNet
{
    [UsesVerify]
    public class SystemDataSqliteTests : TracingIntegrationTest
    {
        public SystemDataSqliteTests(ITestOutputHelper output)
            : base("SQLite.Core", output)
        {
            SetServiceVersion("1.0.0");
            UseNativeLibraryAlpineWorkaround();
        }

        public override Result ValidateIntegrationSpan(MockSpan span, string metadataSchemaVersion) => span.IsSqlite(metadataSchemaVersion);

        [SkippableTheory]
        [CombinatorialOrPairwiseData]
        [Trait("Category", "EndToEnd")]
        [Trait("RunOnWindows", "True")]
        public async Task SubmitsTraces(
            [PackageVersionData(nameof(PackageVersions.SystemDataSqlite))] string packageVersion,
            [MetadataSchemaVersionData] string metadataSchemaVersion)
        {
            SkipIfNativeLibraryUnavailable(packageVersion);

            const int expectedSpanCount = 105;
            const string dbType = "sqlite";
            const string expectedOperationName = dbType + ".query";

            SetEnvironmentVariable("DD_TRACE_SPAN_ATTRIBUTE_SCHEMA", metadataSchemaVersion);
            var isExternalSpan = metadataSchemaVersion == "v0";
            var clientSpanServiceName = isExternalSpan ? $"{EnvironmentHelper.FullSampleName}-{dbType}" : EnvironmentHelper.FullSampleName;

            using var telemetry = this.ConfigureTelemetry();
            using var agent = EnvironmentHelper.GetMockAgent();
            using var process = await RunSampleAndWaitForExit(agent, packageVersion: packageVersion);
            var spans = await agent.WaitForSpansAsync(expectedSpanCount, operationName: expectedOperationName);

            Assert.Equal(expectedSpanCount, spans.Count);
            ValidateIntegrationSpans(spans, metadataSchemaVersion, expectedServiceName: clientSpanServiceName, isExternalSpan);
            await telemetry.AssertIntegrationEnabledAsync(IntegrationId.Sqlite);

            var settings = VerifyHelper.GetSpanVerifierSettings();
            settings.AddRegexScrubber(new Regex("SQLite-Test-[a-zA-Z0-9]{32}"), "System-Data-SqlClient-Test-GUID");
            settings.AddSimpleScrubber("out.host: localhost", "out.host: sqlserver");
            settings.AddSimpleScrubber("out.host: (localdb)\\MSSQLLocalDB", "out.host: sqlserver");
            settings.AddSimpleScrubber("out.host: sqledge_arm64", "out.host: sqlserver");
            settings.AddSimpleScrubber("peer.service: localhost", "peer.service: sqlserver");
            settings.AddSimpleScrubber("peer.service: (localdb)\\MSSQLLocalDB", "peer.service: sqlserver");
            settings.AddSimpleScrubber("peer.service: sqledge_arm64", "peer.service: sqlserver");
            settings.AddRegexScrubber(new Regex("dd.instrumentation.time_ms: \\d+.\\d+"), "dd.instrumentation.time_ms: 123.456");

            var fileName = nameof(SystemDataSqliteTests);

            await VerifyHelper.VerifySpans(spans, settings)
                  .DisableRequireUniquePrefix()
                  .UseFileName($"{fileName}.Schema{metadataSchemaVersion.ToUpper()}");
        }

        [SkippableFact]
        [Trait("Category", "EndToEnd")]
        [Trait("RunOnWindows", "True")]
        public async Task IntegrationDisabled()
        {
            const int totalSpanCount = 21;
            const string expectedOperationName = "sqlite.query";

            // Use the newest version, as older ones have no native library on some platforms
            var packageVersion = PackageVersions.SystemDataSqlite.Last()[0] as string;
            SkipIfNativeLibraryUnavailable(packageVersion);

            SetEnvironmentVariable($"DD_TRACE_{nameof(IntegrationId.Sqlite)}_ENABLED", "false");
            using var telemetry = this.ConfigureTelemetry();
            using var agent = EnvironmentHelper.GetMockAgent();
            using var process = await RunSampleAndWaitForExit(agent, packageVersion: packageVersion);
            var spans = await agent.WaitForSpansAsync(totalSpanCount, returnAllOperations: true);

            Assert.NotEmpty(spans);
            spans.Where(s => s.Name.Equals(expectedOperationName)).Should().BeEmpty();
            await telemetry.AssertIntegrationDisabledAsync(IntegrationId.Sqlite);
        }

        private static void SkipIfNativeLibraryUnavailable(string packageVersion)
        {
            // System.Data.SQLite 1.x bundles its own SQLite.Interop.dll, which is only built for
            // win-x86, win-x64, (glibc) linux-x64, and osx-x64. 2.x uses SQLitePCLRaw's e_sqlite3 instead.
            if (StringUtil.IsNullOrEmpty(packageVersion) || new Version(packageVersion).Major >= 2)
            {
                return;
            }

            if (EnvironmentHelper.IsAlpine())
            {
                throw new SkipException($"Skipping as System.Data.SQLite {packageVersion} has no native library for musl (Alpine)");
            }

            if (RuntimeInformation.ProcessArchitecture == Architecture.Arm64)
            {
                throw new SkipException($"Skipping as System.Data.SQLite {packageVersion} has no native library for Arm64");
            }
        }
    }
}
