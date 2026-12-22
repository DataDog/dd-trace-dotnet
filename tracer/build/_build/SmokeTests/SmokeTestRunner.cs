using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Formats.Tar;
using System.IO;
using System.Linq;
using System.Net.Http;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Docker.DotNet;
using Docker.DotNet.Models;
using Nuke.Common.IO;
using static Nuke.Common.IO.FileSystemTasks;
using Logger = Serilog.Log;
using static SmokeTests.Helpers;

namespace SmokeTests;

public static partial class SmokeTestRunner
{
    const string TestAgentAlias = "test-agent";

    // ──────────────────────────────────────────────────────────────
    // Smoke test orchestration
    // ──────────────────────────────────────────────────────────────

    public static async Task RunSmokeTestAsync(
        SmokeTestCategory category,
        string scenarioName,
        AbsolutePath tracerDir,
        AbsolutePath artifactsDir,
        AbsolutePath buildDataDir,
        string toolVersion,
        string dotnetSdkVersion)
    {
        var scenario = SmokeTestScenarios.GetScenario(category, scenarioName);

        var imageDigests = new SmokeTestImageDigests(tracerDir);
        var builder = new Builder(imageDigests);
        var imageTags = await builder.BuildImageAsync(scenario, tracerDir, artifactsDir, toolVersion, dotnetSdkVersion);

        // Ensure output directories exist
        // debugSnapshotsDir: mounted as /debug_snapshots in the test-agent container,
        // also where we write dumped traces/stats/requests from the host
        var debugSnapshotsDir = buildDataDir / "snapshots";
        var logsDir = buildDataDir / "logs";
        var dumpsDir = buildDataDir / "dumps";
        EnsureCleanDirectory(debugSnapshotsDir);
        EnsureCleanDirectory(logsDir);
        EnsureCleanDirectory(dumpsDir);

        // Make bind-mounted directories world-writable so non-root containers
        // (e.g. chiseled images) can write logs and dumps
        if (!RuntimeInformation.IsOSPlatform(OSPlatform.Windows))
        {
            const UnixFileMode worldRwx =
                UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute |
                UnixFileMode.GroupRead | UnixFileMode.GroupWrite | UnixFileMode.GroupExecute |
                UnixFileMode.OtherRead | UnixFileMode.OtherWrite | UnixFileMode.OtherExecute;
            File.SetUnixFileMode(debugSnapshotsDir, worldRwx);
            File.SetUnixFileMode(logsDir, worldRwx);
            File.SetUnixFileMode(dumpsDir, worldRwx);
        }

        foreach (var imageTag in imageTags)
        {
            await RunSmokeTestAsync(scenario, tracerDir, imageTag, debugSnapshotsDir, logsDir, dumpsDir);
        }
    }

    static async Task RunSmokeTestAsync(
        SmokeTestScenario scenario,
        AbsolutePath tracerDir,
        string imageTag,
        AbsolutePath debugSnapshotsDir,
        AbsolutePath logsDir,
        AbsolutePath dumpsDir)
    {
        LogSection($"Running smoke test: {imageTag}");

        var networkName = $"smoke-test-{Guid.NewGuid():N}";
        string testAgentContainerId = null;
        string smokeTestContainerId = null;
        string crashTestContainerId = null;
        DockerService.DockerEnvironment environment = null;

        try
        {
            // 1. Create a dedicated Docker network
            await DockerService.CreateNetwork(networkName);

            // 2. Detect environment (container vs host) for path translation & networking
            //    Must happen before creating containers, because bind mount paths need
            //    translating when running inside a container (Docker-in-Docker).
            environment = await DockerService.DetectEnvironmentAsync(networkName);

            // 3. Pull/build + start test-agent container
            LogSection("Starting test agent");
            var sourceSnapshotsDir = tracerDir / "build" / "smoke_test_snapshots";
            var testAgentImage = await Builder.BuildTestAgentImageAsync(scenario, tracerDir);
            // 4/5. Start the test-agent and wait for it to be healthy, recreating it if it never becomes ready.
            //      Capture the container id via callback so the finally block can still clean it up if this throws.
            using var httpClient = await StartTestAgentAsync(
                environment,
                BuildTestAgentContainerParams(
                    testAgentImage: testAgentImage,
                    networkName: networkName,
                    snapshotsDir: environment.ToHostPath(sourceSnapshotsDir),
                    debugSnapshotsDir: environment.ToHostPath(debugSnapshotsDir),
                    snapshotIgnoredAttrs: scenario.SnapshotIgnoredAttrs,
                    isWindowsScenario: scenario.IsWindows),
                id => testAgentContainerId = id);

            // 6. Start a trace session
            var sessionToken = Guid.NewGuid().ToString();
            Logger.Information("Starting trace session {Token}...", sessionToken);
            await RetryAsync(
                "Start trace session",
                async () =>
                {
                    var startResponse = await httpClient.GetAsync(
                        $"/test/session/start?test_session_token={sessionToken}");
                    startResponse.EnsureSuccessStatusCode();
                },
                RetryDelays);

            // 7. Start the smoke test app container, wait for exit
            LogSection("Running smoke test app");
            smokeTestContainerId = await DockerService.CreateAndStartContainerWithRetryAsync(
                "smoke-test", BuildSmokeTestAppContainerParams(
                    imageTag: imageTag,
                    networkName: networkName,
                    logsDir: environment.ToHostPath(logsDir),
                    dumpsDir: environment.ToHostPath(dumpsDir),
                    isWindowsScenario: scenario.IsWindows,
                    scenario.GetEnvironment(isCrashTest: false)));

            if (await DockerService.WaitForContainerAsync("Smoke test", smokeTestContainerId) is var statusCode and not 0)
            {
                throw new InvalidOperationException($"Smoke test container exited with code {statusCode}");
            }

            // 8. Dump traces/stats/requests from test-agent
            LogSection("Verifying results");
            await DumpSessionDataAsync(httpClient, sessionToken, "smoke_test", debugSnapshotsDir);

            // 9. Verify snapshots
            await VerifySnapshots(scenario, httpClient, sessionToken);

            // 9b. When the scenario enables the Continuous Profiler, it must have sent a profile
            await VerifyProfileReceived(scenario, httpClient, sessionToken);

            // 10. Run crash test
            if (scenario.RunCrashTest)
            {
                // Investigation only: repeat the crash test on the x64 Alpine .NET 9/10/11 rows
                var iterations = IsRepeatedCrashTestScenario(scenario) ? CrashTestRepeatCount : 1;
                var failures = 0;
                for (var i = 1; i <= iterations; i++)
                {
                    try
                    {
                        // Capture the container id via callback (not the return value) so that if the
                        // crash test throws (e.g. the wait times out), the finally block can still dump
                        // its logs and clean it up. Otherwise the container leaks and keeps the network
                        // alive, masking the real failure behind a "network has active endpoints" warning.
                        await RunCrashTestAsync(
                            imageTag, networkName,
                            environment.ToHostPath(logsDir),
                            environment.ToHostPath(dumpsDir),
                            scenario.GetEnvironment(isCrashTest: true),
                            id => crashTestContainerId = id);
                    }
                    catch (Exception ex) when (iterations > 1 && ex is InvalidOperationException or OperationCanceledException)
                    {
                        failures++;
                        Logger.Error(ex, "Crash test iteration {Iteration}/{Count} failed", i, iterations);
                        await DumpContainerLogsAsync("crash-test", crashTestContainerId);
                    }

                    if (i < iterations)
                    {
                        await DockerService.RemoveContainerAsync(crashTestContainerId);
                        crashTestContainerId = null;
                    }
                }

                if (iterations > 1)
                {
                    Logger.Information("Crash test repeated {Count} times: {Failures} failures", iterations, failures);
                    if (failures > 0)
                    {
                        throw new InvalidOperationException($"Crash test failed {failures} times out of {iterations}");
                    }
                }
            }
        }
        finally
        {
            // Dump container logs before cleanup for debugging
            LogSection("Container logs");
            await DumpContainerLogsAsync("smoke-test", smokeTestContainerId);
            await DumpContainerLogsAsync("crash-test", crashTestContainerId);
            await DumpContainerLogsAsync(TestAgentAlias, testAgentContainerId);

            // Cleanup: remove containers, disconnect ourselves from the network, then remove it
            LogSection("Cleanup");
            // The order of containerIds is important here, pass them in "reverse" dependency order
            await DockerService.Cleanup(environment, networkName, smokeTestContainerId, crashTestContainerId, testAgentContainerId);
        }
    }

    static CreateContainerParameters BuildTestAgentContainerParams(
        string testAgentImage,
        string networkName,
        string snapshotsDir,
        string debugSnapshotsDir,
        string snapshotIgnoredAttrs,
        bool isWindowsScenario)
    {
        return new CreateContainerParameters
        {
            Image = testAgentImage,
            Env = new List<string>
            {
                "ENABLED_CHECKS=trace_count_header,meta_tracer_version_header,trace_content_length",
                "SNAPSHOT_CI=1",
                $"SNAPSHOT_IGNORED_ATTRS={snapshotIgnoredAttrs}",
            },
            ExposedPorts = new Dictionary<string, EmptyStruct>
            {
                ["8126/tcp"] = default,
            },
            HostConfig = new HostConfig
            {
                PortBindings = new Dictionary<string, IList<PortBinding>>
                {
                    ["8126/tcp"] = new List<PortBinding> { new() { HostPort = "0" } },
                },
                Binds = isWindowsScenario
                    ? new List<string>
                    {
                        $"{snapshotsDir}:c:/snapshots:ro",
                        $"{debugSnapshotsDir}:c:/debug_snapshots",
                    }
                    : new List<string>
                    {
                        $"{snapshotsDir}:/snapshots:ro",
                        $"{debugSnapshotsDir}:/debug_snapshots",
                    },
            },
            NetworkingConfig = new NetworkingConfig
            {
                EndpointsConfig = new Dictionary<string, EndpointSettings>
                {
                    [networkName] = new EndpointSettings
                    {
                        Aliases = new List<string> {TestAgentAlias},
                    },
                },
            },
        };
    }

    static CreateContainerParameters BuildSmokeTestAppContainerParams(
        string imageTag,
        string networkName,
        string logsDir,
        string dumpsDir,
        bool isWindowsScenario,
        Dictionary<string, string> environment)
    {
        var env = new List<string>
        {
            $"DD_TRACE_AGENT_URL=http://{TestAgentAlias}:8126",
            $"dockerTag={imageTag}",
        };

        if (isWindowsScenario)
        {
            AddIfNotConfigured("COMPlus_DbgEnableMiniDump", "1");
            AddIfNotConfigured("COMPlus_DbgMiniDumpType", "4");
            AddIfNotConfigured("DOTNET_DbgMiniDumpName", @"C:\dumps\coredump.%t.%p.dmp");
        }

        env.AddRange(environment.Select(kvp => $"{kvp.Key}={kvp.Value}"));

        return new CreateContainerParameters
        {
            Image = imageTag,
            Env = env,
            HostConfig = new HostConfig
            {
                // No Init or SYS_PTRACE on Windows (Linux-only features)
                Init = !isWindowsScenario,
                CapAdd = isWindowsScenario ? null : new List<string> { "SYS_PTRACE" },
                Binds = isWindowsScenario
                    ? new List<string>
                    {
                        $"{logsDir}:c:/logs",
                        $"{dumpsDir}:c:/dumps",
                    }
                    : new List<string>
                    {
                        $"{logsDir}:/var/log/datadog/dotnet",
                        $"{dumpsDir}:/dumps",
                    }
            },
            NetworkingConfig = new NetworkingConfig
            {
                EndpointsConfig = new Dictionary<string, EndpointSettings>
                {
                    [networkName] = new(),
                },
            },
        };

        void AddIfNotConfigured(string key, string value)
        {
            if (!environment.ContainsKey(key))
            {
                env.Add($"{key}={value}");
            }
        }
    }

    // ──────────────────────────────────────────────────────────────
    // Test agent helpers
    // ──────────────────────────────────────────────────────────────

    /// <summary>
    /// Starts the test-agent container and waits for it to accept requests. The test-agent occasionally
    /// never starts listening (connection refused for the whole timeout, with no container logs), so
    /// when that happens we remove the container and start a fresh one.
    /// Returns an <see cref="HttpClient"/> for the ready test-agent.
    /// </summary>
    static async Task<HttpClient> StartTestAgentAsync(
        DockerService.DockerEnvironment environment,
        CreateContainerParameters createParams,
        Action<string> onContainerStarted)
    {
        const int maxAttempts = 3;
        for (var attempt = 1; ; attempt++)
        {
            var containerId = await DockerService.CreateAndStartContainerWithRetryAsync(TestAgentAlias, createParams);
            onContainerStarted(containerId);

            HttpClient httpClient = null;
            try
            {
                // Determine how to reach the test-agent's HTTP API (the mapped host port changes per container)
                var baseUrl = await DockerService.GetContainerUrlAsync(environment, containerId, TestAgentAlias, 8126);
                Logger.Information("Test agent reachable at {Url}", baseUrl);

                httpClient = new HttpClient { BaseAddress = new Uri(baseUrl) };
                await WaitForTestAgentAsync(httpClient);
                return httpClient;
            }
            catch (Exception ex)
            {
                httpClient?.Dispose();
                await DockerService.LogContainerStateAsync(TestAgentAlias, containerId);

                if (attempt >= maxAttempts)
                {
                    Logger.Error(ex, "Test agent did not become ready after {Total} attempts", maxAttempts);
                    throw;
                }

                Logger.Warning(
                    ex,
                    "Test agent did not become ready (attempt {Attempt}/{Total}), recreating container...",
                    attempt,
                    maxAttempts);
                await DumpContainerLogsAsync(TestAgentAlias, containerId);

                // If the old container is still attached to the network, a new one would share its
                // DNS alias, so give up instead (and keep tracking it so the caller cleans it up)
                if (!await DockerService.RemoveContainerAsync(containerId))
                {
                    throw;
                }

                onContainerStarted(null);
            }
        }
    }

    static async Task WaitForTestAgentAsync(HttpClient httpClient)
    {
        Logger.Information("Waiting for test agent to be ready...");

        var timeout = TimeSpan.FromSeconds(60);
        using var timeoutCts = new CancellationTokenSource(timeout);
        var ct = timeoutCts.Token;
        var attempt = 0;

        try
        {
            while (true)
            {
                try
                {
                    var response = await httpClient.GetAsync("/", ct);
                    Logger.Information("Test agent is ready (status: {Status})", response.StatusCode);
                    return;
                }
                catch (Exception ex) when (!ct.IsCancellationRequested)
                {
                    attempt++;
                    Logger.Warning(
                        "Test agent readiness check failed (attempt {Attempt}): {ErrorMessage}",
                        attempt,
                        ex.Message);

                    await Task.Delay(500, ct);
                }
            }
        }
        catch (OperationCanceledException)
        {
            throw new TimeoutException($"Test agent did not become ready within {timeout.TotalSeconds} seconds");
        }
    }

    static async Task DumpSessionDataAsync(
        HttpClient httpClient,
        string sessionToken,
        string snapshotPrefix,
        AbsolutePath snapshotsDir)
    {
        Logger.Information("Dumping session data...");

        var endpoints = new (string Name, string Path)[]
        {
            ("traces", $"/test/session/traces?test_session_token={sessionToken}"),
            ("stats", $"/test/session/stats?test_session_token={sessionToken}"),
            ("requests", $"/test/session/requests?test_session_token={sessionToken}"),
        };

        foreach (var (name, path) in endpoints)
        {
            Logger.Information("Dumping {Name}...", name);

            var content = await RetryAsync(
                $"Dump {name}",
                async () =>
                {
                    var response = await httpClient.GetAsync(path);
                    return await response.Content.ReadAsStringAsync();
                },
                RetryDelays);

            var outputFile = snapshotsDir / $"{snapshotPrefix}_{name}.json";
            await File.WriteAllTextAsync(outputFile, content);
            Logger.Information("Saved {Name} to {File}", name, outputFile);
        }
    }

    static async Task VerifySnapshots(SmokeTestScenario scenario, HttpClient httpClient, string sessionToken)
    {
        if (scenario.IsNoop)
        {
            Logger.Information("No-op scenario, skipping verification");
            return;
        }

        Logger.Information("Verifying snapshot {File}...", scenario.SnapshotFile);

        // Windows containers mount snapshots at c:/snapshots, Linux at /snapshots
        var snapshotPathPrefix = scenario.IsWindows ? "c:/snapshots" : "/snapshots";

        // Retry the HTTP call itself (transport errors), but not a successful response indicating a real snapshot mismatch
        var verifyResponse = await RetryAsync(
            $"Verify snapshot {scenario.SnapshotFile}",
            () => httpClient.GetAsync(
                $"/test/session/snapshot?test_session_token={sessionToken}&file={snapshotPathPrefix}/{scenario.SnapshotFile}"),
            RetryDelays);

        var verifyBody = await verifyResponse.Content.ReadAsStringAsync();
        if (!verifyResponse.IsSuccessStatusCode)
        {
            Logger.Error("Snapshot verification failed ({Status}):\n{Body}", verifyResponse.StatusCode, verifyBody);
            throw new InvalidOperationException(
                $"Snapshot verification failed: {verifyResponse.StatusCode}\n{verifyBody}");
        }

        Logger.Information("Snapshot verification passed");
    }

    static async Task VerifyProfileReceived(SmokeTestScenario scenario, HttpClient httpClient, string sessionToken)
    {
        if (scenario.IsNoop || !scenario.IsProfilingEnabled)
        {
            Logger.Information("No-op scenario or profiling disabled, skipping profile verification");
            return;
        }

        Logger.Information("Verifying that the test agent received a profile...");

        var body = await RetryAsync(
            "Get session requests",
            async () =>
            {
                var response = await httpClient.GetAsync($"/test/session/requests?test_session_token={sessionToken}");
                response.EnsureSuccessStatusCode();
                return await response.Content.ReadAsStringAsync();
            },
            RetryDelays);

        using var requests = JsonDocument.Parse(body);
        var profiles = requests.RootElement
                               .EnumerateArray()
                               .Count(x => x.TryGetProperty("url", out var url)
                                        && url.GetString() is { } value
                                        && value.Contains("/profiling/v1/input", StringComparison.Ordinal));

        if (profiles == 0)
        {
            throw new InvalidOperationException(
                "The test agent received no profile (/profiling/v1/input): the Continuous Profiler did not start or could not export. "
              + "See the smoke-test container logs and the profiler logs in the logs artifact.");
        }

        Logger.Information("The test agent received {Count} profile(s)", profiles);
    }

    static async Task RunCrashTestAsync(
        string imageTag,
        string networkName,
        string logsDir,
        string dumpsDir,
        Dictionary<string, string> environmentVariables,
        Action<string> onContainerStarted)
    {
        LogSection("Running crash test");
        using var crashCts = new CancellationTokenSource(TimeSpan.FromMinutes(4));
        var ct = crashCts.Token;

        var containerParams = BuildSmokeTestAppContainerParams(
            imageTag: imageTag,
            networkName: networkName,
            logsDir: logsDir,
            dumpsDir: dumpsDir,
            isWindowsScenario: false, // We don't yet support windows crash-tests
            environmentVariables);
        var stopwatch = Stopwatch.StartNew();
        var containerId = await DockerService.CreateAndStartContainerWithRetryAsync(
            "crash-test", containerParams, ct);

        // Register the container id immediately so the caller can clean it up / dump its logs
        // even if the wait below times out and throws.
        onContainerStarted(containerId);

        // Wait for the container to exit (non-zero exit is expected)
        long statusCode;
        try
        {
            statusCode = await DockerService.WaitForContainerAsync("Crash test", containerId, ct);
        }
        catch (OperationCanceledException)
        {
            Logger.Error("Crash test failed (mode D): timed out after {Duration}", stopwatch.Elapsed);
            await DockerService.LogContainerStateAsync("Crash test", containerId);
            throw;
        }

        Logger.Information("Crash test container ran for {Duration}", stopwatch.Elapsed);
        await DockerService.LogContainerStateAsync("Crash test", containerId);
        if (statusCode == 0)
        {
            Logger.Error("Crash test failed (mode D): container exited with code 0");
            throw new InvalidOperationException($"Crash test container unexpectedly exited with code {statusCode}");
        }

        // Read container logs to check for the crash detection message
        var logs = await DockerService.ReadContainerLogsAsync(containerId, ct);

        const string expectedMessage = "The crash may have been caused by automatic instrumentation";
        if (logs.Contains(expectedMessage))
        {
            Logger.Information("Crash test passed: found evidence of crash detection");
        }
        else
        {
            Logger.Error("Crash test failed (mode {Mode}): did not find expected message in logs:\n{Logs}", GetCrashTestFailureMode(logs), logs);
            throw new InvalidOperationException(
                $"Crash test failed: did not find '{expectedMessage}' in container logs");
        }
    }

    const int CrashTestRepeatCount = 100;

    static bool IsRepeatedCrashTestScenario(SmokeTestScenario scenario)
        => RuntimeInformation.OSArchitecture == Architecture.X64
           && (scenario.RuntimeTag.StartsWith("11.0-alpine3.24")
               || scenario.RuntimeTag.StartsWith("10.0-alpine3.22")
               || scenario.RuntimeTag.StartsWith("9.0-alpine3.24"));

    // A: dd-dotnet did not run, B: dd-dotnet stopped with an error,
    // C: the crash was not found suspicious, E: anything else (D, timeout or exit code 0, is handled by the caller)
    static string GetCrashTestFailureMode(string logs)
    {
        if (logs.Contains("The crash is not suspicious"))
        {
            return "C";
        }

        if (logs.Contains("Datadog - Some errors occurred"))
        {
            return "B";
        }

        var ddDotnetStarted = logs.Contains("dd-dotnet invoked with command-line");
        if (!ddDotnetStarted && !logs.Contains("Datadog -"))
        {
            return "A";
        }

        return ddDotnetStarted && !logs.Contains("dd-dotnet exited normally") ? "B" : "E";
    }


    static async Task DumpContainerLogsAsync(string name, string containerId)
    {
        if (containerId is null)
        {
            return;
        }

        try
        {
            var logs = await DockerService.ReadContainerLogsAsync(containerId, CancellationToken.None);
            if (!string.IsNullOrWhiteSpace(logs))
            {
                Logger.Information("=== Logs from {Name} ({Id}) ===\n{Logs}", name, containerId[..12], logs);
            }
            else
            {
                Logger.Information("=== No logs from {Name} ({Id}) ===", name, containerId[..12]);
            }
        }
        catch (Exception ex)
        {
            Logger.Warning(ex, "Failed to read logs from {Name} ({Id})", name, containerId[..12]);
        }
    }
}
