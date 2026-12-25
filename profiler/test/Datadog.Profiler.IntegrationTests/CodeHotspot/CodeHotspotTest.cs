// <copyright file="CodeHotspotTest.cs" company="Datadog">
// Unless explicitly stated otherwise all files in this repository are licensed under the Apache 2 License.
// This product includes software developed at Datadog (https://www.datadoghq.com/). Copyright 2022 Datadog, Inc.
// </copyright>

using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net;
using System.Text.RegularExpressions;
using System.Threading;
using Datadog.Profiler.IntegrationTests.Helpers;
using Datadog.Profiler.IntegrationTests.Helpers.Profiles;
using Datadog.Trace;
using Datadog.Trace.TestHelpers;
using FluentAssertions;
using MessagePack;
using Xunit;
using Xunit.Abstractions;
using ProfilerXunit = Datadog.Profiler.IntegrationTests.Xunit;

namespace Datadog.Profiler.IntegrationTests.CodeHotspot
{
    public class CodeHotspotTest
    {
        private const string ScenarioCodeHotspot = "--scenario 256";
        private const string ScenarioEndpoint = "--scenario 8192";
        private static readonly Regex RuntimeIdPattern = new("runtime-id:(?<runtimeId>[A-Z0-9-]+)", RegexOptions.Compiled | RegexOptions.Multiline | RegexOptions.IgnoreCase);
        private readonly ITestOutputHelper _output;

        public CodeHotspotTest(ITestOutputHelper output)
        {
            _output = output;
        }

        [TestAppFact(TestApplication.BuggyBits)]
        public void CheckTraceContextAreAttachedForWalltimeProfilerHumberOfThreads(TestAppContext app)
        {
            var runner = app.CreateRunner(_output, enableTracer: true, commandLine: ScenarioCodeHotspot + " --with-idle-threads 500");
            // By default, the codehotspot feature is activated

            runner.Environment.SetVariable(EnvironmentVariables.WallTimeProfilerEnabled, "1");
            runner.Environment.SetVariable(EnvironmentVariables.CpuProfilerEnabled, "0");

            using var agent = MockDatadogAgent.CreateHttpAgent(runner.XUnitLogger);

            var profilerRuntimeIds = new List<string>();
            agent.ProfilerRequestReceived += (object sender, EventArgs<HttpListenerContext> ctx) =>
            {
                profilerRuntimeIds.Add(ExtractRuntimeIdFromProfilerRequest(ctx.Value.Request));
            };

            var tracerRuntimeIds = new List<string>();
            agent.TracerRequestReceived += (object sender, EventArgs<HttpListenerContext> ctx) =>
            {
                tracerRuntimeIds.AddRange(ExtractRuntimeIdsFromTracerRequest(ctx.Value.Request));
            };

            runner.Run(agent);

            agent.NbCallsOnProfilingEndpoint.Should().BePositive();

            var profilerRuntimeId = profilerRuntimeIds.Distinct().Should().ContainSingle().Which;
            var tracerRuntimeId = tracerRuntimeIds.Distinct().Should().ContainSingle().Which;

            profilerRuntimeId.Should().NotBeNullOrEmpty();
            tracerRuntimeId.Should().NotBeNullOrEmpty();

            profilerRuntimeId.Should().Be(tracerRuntimeId);

            // We cannot enumerate and check for each pprof files if it contains trace context.
            // The profiler is configured to export/write pprof file every 3s, but
            // depending on the machine or if it's release or debug, the first pprof file
            // may not contains any trace context.
            var tracingContexts = GetTracingContexts(ProfileReader.Read(runner.Environment.PprofDir));
            tracingContexts.Should().NotBeEmpty();
        }

        [TestAppFact(TestApplication.BuggyBits)]
        public void CheckSpanContextAreAttachedForWalltimeProfiler(TestAppContext app)
        {
            var runner = app.CreateRunner(_output, enableTracer: true, commandLine: ScenarioCodeHotspot);
            // By default, the codehotspot feature is activated

            runner.Environment.SetVariable(EnvironmentVariables.WallTimeProfilerEnabled, "1");
            runner.Environment.SetVariable(EnvironmentVariables.CpuProfilerEnabled, "0");

            using var agent = MockDatadogAgent.CreateHttpAgent(runner.XUnitLogger);

            var profilerRuntimeIds = new List<string>();
            agent.ProfilerRequestReceived += (object sender, EventArgs<HttpListenerContext> ctx) =>
            {
                profilerRuntimeIds.Add(ExtractRuntimeIdFromProfilerRequest(ctx.Value.Request));
            };

            var tracerRuntimeIds = new List<string>();
            agent.TracerRequestReceived += (object sender, EventArgs<HttpListenerContext> ctx) =>
            {
                tracerRuntimeIds.AddRange(ExtractRuntimeIdsFromTracerRequest(ctx.Value.Request));
            };

            runner.Run(agent);

            agent.NbCallsOnProfilingEndpoint.Should().BePositive();

            var profilerRuntimeId = profilerRuntimeIds.Distinct().Should().ContainSingle().Which;
            var tracerRuntimeId = tracerRuntimeIds.Distinct().Should().ContainSingle().Which;

            profilerRuntimeId.Should().NotBeNullOrEmpty();
            tracerRuntimeId.Should().NotBeNullOrEmpty();

            profilerRuntimeId.Should().Be(tracerRuntimeId);

            // We cannot enumerate and check for each pprof files if it contains trace context.
            // The profiler is configured to export/write pprof file every 3s, but
            // depending on the machine or if it's release or debug, the first pprof file
            // may not contains any trace context.
            var tracingContexts = GetTracingContexts(ProfileReader.Read(runner.Environment.PprofDir));
            tracingContexts.Should().NotBeEmpty();
        }

        [TestAppFact(TestApplication.BuggyBits, TestFramework.Net6, TestFramework.Net7, TestFramework.Net8, TestFramework.Net9, TestFramework.Net10, TestFramework.Net11)]
        public void CheckProfilingWorksWhenTracingDisabled(TestAppContext app)
        {
            // Production-style configuration: both native loader components (PROFILER and TRACER) are loaded,
            // the managed SDK is loaded and initialized, and the SDK configures the native profiler through
            // Stable Configuration while span generation is disabled.
            // DD_PROFILING_MANAGED_ACTIVATION_ENABLED is deliberately left at its default (enabled):
            // profiling must be activated by the managed layer, not by the native kill switch.
            var runner = app.CreateRunner(_output, enableTracer: true, commandLine: ScenarioCodeHotspot);

            runner.Environment.SetVariable(EnvironmentVariables.WallTimeProfilerEnabled, "1");
            runner.Environment.SetVariable(EnvironmentVariables.CpuProfilerEnabled, "0");
            runner.Environment.SetVariable("DD_TRACE_ENABLED", "0");

            using var agent = MockDatadogAgent.CreateHttpAgent(runner.XUnitLogger);

            var traceRequestCount = 0;
            agent.TracerRequestReceived += (object sender, EventArgs<HttpListenerContext> ctx) =>
            {
                Interlocked.Increment(ref traceRequestCount);
            };

            runner.Run(agent);

            agent.NbCallsOnProfilingEndpoint.Should().BePositive($"Expected at least one profiling request. Log directory: {runner.Environment.LogDir}");
            ProfileReader.Read(runner.Environment.PprofDir).Samples.Should().NotBeEmpty($"Expected exported profiles to contain samples. Pprof directory: {runner.Environment.PprofDir}");
            Volatile.Read(ref traceRequestCount).Should().Be(0, $"Expected no trace requests while tracing is disabled. Pprof directory: {runner.Environment.PprofDir}");

            // The successful handshake with the managed layer is observable evidence that the managed SDK was
            // initialized and that the native profiler accepted its configuration with managed activation enabled.
            AssertProfilingLogsContains(runner.Environment.LogDir, "Managed layer provides Stable Configuration.");
            AssertProfilingLogsNotContains(runner.Environment.LogDir, "Managed layer provides Stable Configuration even when managed activation is disabled.");
        }

        [TestAppFact(TestApplication.BuggyBits)]
        public void CheckSpanContextAreAttachedForCpuProfiler(TestAppContext app)
        {
            var runner = app.CreateRunner(_output, enableTracer: true, commandLine: ScenarioCodeHotspot);
            // By default, the codehotspot feature is activated
            runner.Environment.SetVariable(EnvironmentVariables.WallTimeProfilerEnabled, "0");
            runner.Environment.SetVariable(EnvironmentVariables.CpuProfilerEnabled, "1");
            runner.Environment.SetVariable(EnvironmentVariables.CpuProfilerType, "ManualCpuTime");

            using var agent = MockDatadogAgent.CreateHttpAgent(runner.XUnitLogger);

            var profilerRuntimeIds = new List<string>();
            agent.ProfilerRequestReceived += (object sender, EventArgs<HttpListenerContext> ctx) =>
            {
                profilerRuntimeIds.Add(ExtractRuntimeIdFromProfilerRequest(ctx.Value.Request));
            };

            var tracerRuntimeIds = new List<string>();
            agent.TracerRequestReceived += (object sender, EventArgs<HttpListenerContext> ctx) =>
            {
                tracerRuntimeIds.AddRange(ExtractRuntimeIdsFromTracerRequest(ctx.Value.Request));
            };

            runner.Run(agent);

            agent.NbCallsOnProfilingEndpoint.Should().BePositive();

            var profilerRuntimeId = profilerRuntimeIds.Distinct().Should().ContainSingle().Which;
            var tracerRuntimeId = tracerRuntimeIds.Distinct().Should().ContainSingle().Which;

            profilerRuntimeId.Should().NotBeNullOrEmpty();
            tracerRuntimeId.Should().NotBeNullOrEmpty();

            profilerRuntimeId.Should().Be(tracerRuntimeId);

            var tracingContexts = GetTracingContexts(ProfileReader.Read(runner.Environment.PprofDir));
            tracingContexts.Should().NotBeEmpty();

            // In the first versions of this test, we extracted span ids from Tracer requests and ensured that the ones collected by the
            // profiler was a subset. But this makes the test flacky: not flushed when the application is closing.
        }

        [TestAppFact(TestApplication.BuggyBits)]
        [Trait("Category", "LinuxOnly")]
        public void CheckSpanContextAreAttachedForCpuProfiler_TimerCreate(TestAppContext app)
        {
            var runner = app.CreateRunner(_output, enableTracer: true, commandLine: ScenarioCodeHotspot);
            // By default, the codehotspot feature is activated
            runner.Environment.SetVariable(EnvironmentVariables.WallTimeProfilerEnabled, "0");
            runner.Environment.SetVariable(EnvironmentVariables.CpuProfilerEnabled, "1");
            runner.Environment.SetVariable(EnvironmentVariables.CpuProfilerType, "TimerCreate");

            using var agent = MockDatadogAgent.CreateHttpAgent(runner.XUnitLogger);

            var profilerRuntimeIds = new List<string>();
            agent.ProfilerRequestReceived += (object sender, EventArgs<HttpListenerContext> ctx) =>
            {
                profilerRuntimeIds.Add(ExtractRuntimeIdFromProfilerRequest(ctx.Value.Request));
            };

            var tracerRuntimeIds = new List<string>();
            agent.TracerRequestReceived += (object sender, EventArgs<HttpListenerContext> ctx) =>
            {
                tracerRuntimeIds.AddRange(ExtractRuntimeIdsFromTracerRequest(ctx.Value.Request));
            };

            runner.Run(agent);

            CpuProfilerHelper.SkipIfTimerCreateWasDowngraded(runner.Environment.LogDir);

            agent.NbCallsOnProfilingEndpoint.Should().BePositive();

            var profilerRuntimeId = profilerRuntimeIds.Distinct().Should().ContainSingle().Which;
            var tracerRuntimeId = tracerRuntimeIds.Distinct().Should().ContainSingle().Which;

            profilerRuntimeId.Should().NotBeNullOrEmpty();
            tracerRuntimeId.Should().NotBeNullOrEmpty();

            profilerRuntimeId.Should().Be(tracerRuntimeId);

            var tracingContexts = GetTracingContexts(ProfileReader.Read(runner.Environment.PprofDir));
            tracingContexts.Should().NotBeEmpty();

            // In the first versions of this test, we extracted span ids from Tracer requests and ensured that the ones collected by the
            // profiler was a subset. But this makes the test flacky: not flushed when the application is closing.
        }

        [TestAppFact(TestApplication.BuggyBits)]
        public void NoTraceContextAttachedIfFeatureDeactivated(TestAppContext app)
        {
            var runner = app.CreateRunner(_output, enableTracer: true, commandLine: ScenarioCodeHotspot);
            runner.Environment.SetVariable(EnvironmentVariables.CodeHotSpotsEnable, "0");

            using var run = runner.Run();

            run.UploadCount.Should().BePositive();

            var tracingContexts = GetTracingContexts(run.Profiles);
            tracingContexts.Should().BeEmpty();
        }

        [ProfilerXunit.Flaky("Endpoint association can race with the profiler's shutdown export on slow/32-bit runtimes")]
        [TestAppFact(TestApplication.BuggyBits)]
        public void CheckEndpointsAreAttached(TestAppContext app)
        {
            var runner = app.CreateRunner(_output, enableTracer: true, commandLine: ScenarioEndpoint);
            runner.TestDurationInSeconds = 20;

            // By default, the endpoint profiling feature is activated

            // The "trace endpoint" label is attached to a sample only when (a) the web root span closes (the tracer
            // then calls SetEndpointForTrace) and (b) a sample carries that span's "local root span id", both within
            // the SAME profile generation. Use a purpose-built endpoint that burns CPU for a short bounded interval and
            // returns a small response: it is reliably sampled with a trace context, completes with plenty of margin
            // before shutdown, and avoids the exception storm from the BuggyBits sales endpoint that can crash Alpine
            // CI runs while the default exception profiler is enabled. A single export window (flushed on shutdown)
            // keeps the samples and the endpoints in the same generation.
            runner.Environment.SetVariable("DD_PROFILING_UPLOAD_PERIOD", "600");

            using var run = runner.Run();

            run.UploadCount.Should().BePositive();

            run.Profiles.Samples.DistinctLabelValues("trace endpoint").Should().BeEquivalentTo("GET /products/endpointprofiling");
        }

        [TestAppFact(TestApplication.BuggyBits)]
        public void NoEndpointsAttachedIfFeatureDeactivated(TestAppContext app)
        {
            var runner = app.CreateRunner(_output, enableTracer: true, commandLine: ScenarioEndpoint);
            runner.TestDurationInSeconds = 20;
            runner.Environment.SetVariable(EnvironmentVariables.EndpointProfilerEnabled, "0");

            using var run = runner.Run();

            run.UploadCount.Should().BePositive();

            run.Profiles.Samples.DistinctLabelValues("trace endpoint").Should().BeEmpty();
        }

        private static void AssertProfilingLogsContains(string logDir, string expectedContent)
        {
            var logFile = GetProfilerLogFile(logDir);
            var found = false;
            foreach (var line in File.ReadLines(logFile))
            {
                if (line.Contains(expectedContent))
                {
                    found = true;
                }
            }

            Assert.True(found, $"No log line contains: {expectedContent} (log file: {logFile})");
        }

        private static void AssertProfilingLogsNotContains(string logDir, string unexpectedContent)
        {
            var logFile = GetProfilerLogFile(logDir);
            var found = false;
            foreach (var line in File.ReadLines(logFile))
            {
                if (line.Contains(unexpectedContent))
                {
                    found = true;
                }
            }

            Assert.False(found, $"Log should not contain: {unexpectedContent} (log file: {logFile})");
        }

        private static string GetProfilerLogFile(string logDir)
        {
            return Directory.GetFiles(logDir)
                            .Single(f => Path.GetFileName(f).StartsWith("DD-DotNet-Profiler-Native-"));
        }

        private static HashSet<string> ExtractRuntimeIdsFromTracerRequest(HttpListenerRequest request)
        {
            var traces = MessagePackSerializer.Deserialize<List<List<MockSpan>>>(request.InputStream);

            var runtimeIds = new HashSet<string>();
            foreach (var trace in traces)
            {
                foreach (var span in trace)
                {
                    var currentRuntimeId = string.Empty;
                    if (span.Tags?.TryGetValue(Tags.RuntimeId, out currentRuntimeId) ?? false)
                    {
                        runtimeIds.Add(currentRuntimeId);
                    }
                }
            }

            return runtimeIds;
        }

        private static string ExtractRuntimeIdFromProfilerRequest(HttpListenerRequest request)
        {
            string text;
            using (var reader = new StreamReader(request.InputStream, request.ContentEncoding))
            {
                text = reader.ReadToEnd();
            }

            var match = RuntimeIdPattern.Match(text);
            return match.Groups["runtimeId"].Value;
        }

        private static List<(ulong LocalRootSpanId, ulong SpanId)> GetTracingContexts(ProfileOutput profiles)
        {
            var tracingContext = new List<(ulong LocalRootSpanId, ulong SpanId)>();
            foreach (var labels in profiles.Labels)
            {
                var localRootSpanId = labels.GetValues("local root span id").Select(value => (ulong)long.Parse(value)).LastOrDefault();
                var spanId = labels.GetValues("span id").Select(value => (ulong)long.Parse(value)).LastOrDefault();

                if (spanId != 0 && localRootSpanId != 0)
                {
                    tracingContext.Add((localRootSpanId, spanId));
                }
            }

            return tracingContext;
        }
    }
}
