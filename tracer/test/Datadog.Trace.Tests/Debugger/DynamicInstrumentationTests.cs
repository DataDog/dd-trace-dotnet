// <copyright file="DynamicInstrumentationTests.cs" company="Datadog">
// Unless explicitly stated otherwise all files in this repository are licensed under the Apache 2 License.
// This product includes software developed at Datadog (https://www.datadoghq.com/). Copyright 2017 Datadog, Inc.
// </copyright>

using System;
using System.Collections.Generic;
using System.Collections.Specialized;
using System.IO;
using System.Linq;
using System.Numerics;
using System.Reflection;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Datadog.Trace.Agent.DiscoveryService;
using Datadog.Trace.Configuration;
using Datadog.Trace.Configuration.ConfigurationSources;
using Datadog.Trace.Configuration.Telemetry;
using Datadog.Trace.Debugger;
using Datadog.Trace.Debugger.Configurations;
using Datadog.Trace.Debugger.Configurations.Models;
using Datadog.Trace.Debugger.Expressions;
using Datadog.Trace.Debugger.Instrumentation.Collections;
using Datadog.Trace.Debugger.Models;
using Datadog.Trace.Debugger.PInvoke;
using Datadog.Trace.Debugger.ProbeStatuses;
using Datadog.Trace.Debugger.RateLimiting;
using Datadog.Trace.Debugger.Sink;
using Datadog.Trace.Debugger.Snapshots;
using Datadog.Trace.DogStatsd;
using Datadog.Trace.RemoteConfigurationManagement;
using FluentAssertions;
using Newtonsoft.Json.Linq;
using Xunit;
using DebuggerSampling = Datadog.Trace.Debugger.Configurations.Models.Sampling;
using ExpressionProbeInfo = Datadog.Trace.Debugger.Expressions.ProbeInfo;
using ExpressionProbeLocation = Datadog.Trace.Debugger.Expressions.ProbeLocation;

#nullable enable

namespace Datadog.Trace.Tests.Debugger;

public class DynamicInstrumentationTests
{
    [Fact]
    public async Task DynamicInstrumentation_ResetsGlobalRateLimiterWhenRuntimeStarts()
    {
        var settings = DebuggerSettings.FromSource(
            new NameValueConfigurationSource(new() { { ConfigurationKeys.Debugger.DynamicInstrumentationEnabled, "1" } }),
            NullConfigurationTelemetry.Instance);

        var globalRateLimiter = new GlobalRateLimiterMock();

        using var debugger = new DynamicInstrumentation(
            settings,
            new DiscoveryServiceMock(),
            new RcmSubscriptionManagerMock(),
            new LineProbeResolverMock(),
            new SnapshotUploaderMock(),
            new LogUploaderMock(),
            new UploaderMock(),
            new ProbeStatusPollerMock(),
            ConfigurationUpdater.Create(static () => new(string.Empty, string.Empty), 0, globalRateLimiter),
            NoOpStatsd.Instance,
            globalRateLimiter);

        globalRateLimiter.InitializeCallCount.Should().Be(0);
        debugger.Initialize();
        await WaitForInitializationAsync(debugger);
        globalRateLimiter.InitializeCallCount.Should().Be(1);
    }

    [Fact]
    public void DynamicInstrumentation_DoesNotDisposeGlobalRateLimiterOnDispose()
    {
        var settings = DebuggerSettings.FromSource(
            new NameValueConfigurationSource(new() { { ConfigurationKeys.Debugger.DynamicInstrumentationEnabled, "0" }, }),
            NullConfigurationTelemetry.Instance);

        var globalRateLimiter = new GlobalRateLimiterMock();
        var logUploader = new LogUploaderMock();
        var memSource = new CountingMemorySource();
        var memoryPressureMonitor = new MemoryPressureMonitor(MemoryPressureConfig.Default, memSource.TryGetMemoryUsageRatio, memSource.TryGetGen2CollectionCount, null);
        var debugger = new DynamicInstrumentation(
            settings,
            new DiscoveryServiceMock(),
            new RcmSubscriptionManagerMock(),
            new LineProbeResolverMock(),
            new SnapshotUploaderMock(),
            logUploader,
            new UploaderMock(),
            new ProbeStatusPollerMock(),
            ConfigurationUpdater.Create(static () => new(string.Empty, string.Empty), 0, globalRateLimiter),
            NoOpStatsd.Instance,
            globalRateLimiter,
            memoryPressureMonitor);

        debugger.Dispose();

        globalRateLimiter.DisposeCallCount.Should().Be(0);
        logUploader.DisposeCallCount.Should().Be(1);

        // The monitor was disposed by DynamicInstrumentation: a forced refresh after disposal samples nothing.
        memoryPressureMonitor.RefreshIfStale(long.MaxValue / 2);
        memSource.SampleCount.Should().Be(0);
    }

    [Fact]
    public void DynamicInstrumentation_EmitPaths_PreserveIncompleteReasonsWithoutRefreshingMemoryPressure()
    {
        var settings = DebuggerSettings.FromSource(
            new NameValueConfigurationSource(new() { { ConfigurationKeys.Debugger.DynamicInstrumentationEnabled, "0" }, }),
            NullConfigurationTelemetry.Instance);

        var memSource = new CountingMemorySource();
        var memoryPressureMonitor = new MemoryPressureMonitor(MemoryPressureConfig.Default, memSource.TryGetMemoryUsageRatio, memSource.TryGetGen2CollectionCount, null);
        var globalRateLimiter = new GlobalRateLimiterMock();
        var snapshotUploader = new SnapshotUploaderMock();
        var logUploader = new LogUploaderMock();
        var debugger = new DynamicInstrumentation(
            settings,
            new DiscoveryServiceMock(),
            new RcmSubscriptionManagerMock(),
            new LineProbeResolverMock(),
            snapshotUploader,
            logUploader,
            new UploaderMock(),
            new ProbeStatusPollerMock(),
            ConfigurationUpdater.Create(static () => new(string.Empty, string.Empty), 0, globalRateLimiter),
            NoOpStatsd.Instance,
            globalRateLimiter,
            memoryPressureMonitor);
        var captureLimit = new CaptureLimitInfo(1, 1, 1, 1);
        var fullSnapshotProbe = new ExpressionProbeInfo("snapshot-probe", 0, ProbeType.Snapshot, ExpressionProbeLocation.Method, EvaluateAt.Exit, null, string.Empty, false, [], null, captureLimit);
        var logProbe = new ExpressionProbeInfo("log-probe", 0, ProbeType.Log, ExpressionProbeLocation.Method, EvaluateAt.Entry, null, string.Empty, false, [], null, captureLimit);
        var metricProbe = new ExpressionProbeInfo("metric-probe", 0, ProbeType.Metric, ExpressionProbeLocation.Method, EvaluateAt.Entry, MetricKind.COUNT, "metric", false, [], null, captureLimit);

        // Emit paths must not sample memory pressure. Sampling is driven once per probe activity
        // from ProbeProcessor via RefreshMemoryPressureIfStale(), not from each snapshot/log/metric.
        debugger.AddSnapshot(fullSnapshotProbe, "{}", incompleteReasons: 42);
        debugger.AddLog(logProbe, "{}", incompleteReasons: 43);
        debugger.SendMetrics(metricProbe, MetricKind.COUNT, "metric", 1, "metric-probe");
        memSource.SampleCount.Should().Be(0);
        snapshotUploader.IncompleteReasons.Should().Be(42);
        logUploader.IncompleteReasons.Should().Be(43);

        debugger.RefreshMemoryPressureIfStale();
        memSource.SampleCount.Should().Be(1);
    }

    [Fact]
    public async Task DynamicInstrumentation_IgnoresAddedConfigurationAfterDispose()
    {
        var settings = DebuggerSettings.FromSource(
            new NameValueConfigurationSource(new() { { ConfigurationKeys.Debugger.DynamicInstrumentationEnabled, "0" }, }),
            NullConfigurationTelemetry.Instance);

        var globalRateLimiter = new GlobalRateLimiterMock();
        var subscriptionManager = new RcmSubscriptionManagerMock();
        var updater = ConfigurationUpdater.Create(static () => new(string.Empty, string.Empty), 0, globalRateLimiter);
        var debugger = new DynamicInstrumentation(
            settings,
            new DiscoveryServiceMock(),
            subscriptionManager,
            new LineProbeResolverMock(),
            new SnapshotUploaderMock(),
            new LogUploaderMock(),
            new UploaderMock(),
            new ProbeStatusPollerMock(),
            updater,
            NoOpStatsd.Instance,
            globalRateLimiter);

        debugger.Dispose();
        subscriptionManager.LastSubscription.Should().NotBeNull();
        var subscription = subscriptionManager.LastSubscription!;

        await subscription.Invoke(
            new Dictionary<string, List<RemoteConfiguration>>
            {
                ["service-config"] =
                [
                    CreateRemoteConfiguration(
                        "datadog/123/LIVE_DEBUGGING/serviceConfig_/config",
                        """{"service_configuration":{"sampling":{"snapshots_per_second":42}}}""")
                ]
            },
            null);

        globalRateLimiter.SetRateCallCount.Should().Be(0);
    }

    [Fact]
    public async Task DynamicInstrumentation_IgnoresRemovedConfigurationAfterDispose()
    {
        var settings = DebuggerSettings.FromSource(
            new NameValueConfigurationSource(new() { { ConfigurationKeys.Debugger.DynamicInstrumentationEnabled, "0" }, }),
            NullConfigurationTelemetry.Instance);

        var globalRateLimiter = new GlobalRateLimiterMock();
        var subscriptionManager = new RcmSubscriptionManagerMock();
        var updater = ConfigurationUpdater.Create(static () => new(string.Empty, string.Empty), 0, globalRateLimiter);
        var debugger = new DynamicInstrumentation(
            settings,
            new DiscoveryServiceMock(),
            subscriptionManager,
            new LineProbeResolverMock(),
            new SnapshotUploaderMock(),
            new LogUploaderMock(),
            new UploaderMock(),
            new ProbeStatusPollerMock(),
            updater,
            NoOpStatsd.Instance,
            globalRateLimiter);

        updater.AcceptAdded(
            new ProbeConfiguration
            {
                ServiceConfiguration = new ServiceConfiguration
                {
                    Sampling = new DebuggerSampling { SnapshotsPerSecond = 42 }
                }
            });
        globalRateLimiter.ResetCounters();

        debugger.Dispose();
        subscriptionManager.LastSubscription.Should().NotBeNull();
        var subscription = subscriptionManager.LastSubscription!;

        await subscription.Invoke(
            [],
            new Dictionary<string, List<RemoteConfigurationPath>>
            {
                ["service-config"] =
                [
                    RemoteConfigurationPath.FromPath("datadog/123/LIVE_DEBUGGING/serviceConfig_/config")
                ]
            });

        globalRateLimiter.SetRateCallCount.Should().Be(0);
    }

    [Theory]
    [InlineData("1", null, true)]
    [InlineData(null, true, true)]
    [InlineData(null, null, false)]
    [InlineData("0", null, false)]
    [InlineData("0", true, false)]
    [InlineData("1", false, false)]
    public async Task DynamicInstrumentationEnablement_ServicesCalledOnlyWhenEnabled(string? envEnabled, bool? remoteEnabled, bool expectedEnabled)
    {
        var source = new NameValueCollection();
        if (envEnabled is not null)
        {
            source.Add(ConfigurationKeys.Debugger.DynamicInstrumentationEnabled, envEnabled);
        }

        var settings = DebuggerSettings.FromSource(new NameValueConfigurationSource(source), NullConfigurationTelemetry.Instance) with
        {
            DynamicSettings = new ImmutableDynamicDebuggerSettings { DynamicInstrumentationEnabled = remoteEnabled },
        };

        var discoveryService = new DiscoveryServiceMock();
        var rcmSubscriptionManagerMock = new RcmSubscriptionManagerMock();
        var snapshotUploader = new SnapshotUploaderMock();
        var diagnosticsUploader = new UploaderMock();
        var probeStatusPoller = new ProbeStatusPollerMock();
        var globalRateLimiter = new GlobalRateLimiterMock();
        var updater = ConfigurationUpdater.Create(static () => new("env", "version"), 0, globalRateLimiter);

        var debugger = new DynamicInstrumentation(settings, discoveryService, rcmSubscriptionManagerMock, new LineProbeResolverMock(), snapshotUploader, new LogUploaderMock(), diagnosticsUploader, probeStatusPoller, updater, NoOpStatsd.Instance, globalRateLimiter);
        try
        {
            debugger.Initialize();
            await WaitForInitializationAsync(debugger);

            debugger.IsInitialized.Should().Be(expectedEnabled);
            discoveryService.Called.Should().Be(expectedEnabled);
            probeStatusPoller.Called.Should().Be(expectedEnabled);
            snapshotUploader.Called.Should().Be(expectedEnabled);
            diagnosticsUploader.Called.Should().Be(expectedEnabled);
            rcmSubscriptionManagerMock.ProductKeys.Contains(RcmProducts.LiveDebugging).Should().Be(expectedEnabled);
        }
        finally
        {
            debugger.Dispose();
        }
    }

    [Fact]
    public async Task DynamicInstrumentationEnabled_FailedInitializationCanRetry()
    {
        var settings = DebuggerSettings.FromSource(
            new NameValueConfigurationSource(new() { { ConfigurationKeys.Debugger.DynamicInstrumentationEnabled, "1" }, }),
            NullConfigurationTelemetry.Instance);

        var discoveryService = new DiscoveryServiceFailsOnceMock();
        var rcmSubscriptionManagerMock = new RcmSubscriptionManagerMock();
        var lineProbeResolver = new LineProbeResolverMock();
        var snapshotUploader = new SnapshotUploaderMock();
        var logUploader = new LogUploaderMock();
        var diagnosticsUploader = new UploaderMock();
        var probeStatusPoller = new ProbeStatusPollerMock();
        var updater = ConfigurationUpdater.Create(static () => new("env", "version"), 0);

        var debugger = new DynamicInstrumentation(settings, discoveryService, rcmSubscriptionManagerMock, lineProbeResolver, snapshotUploader, logUploader, diagnosticsUploader, probeStatusPoller, updater, NoOpStatsd.Instance);
        try
        {
            debugger.Initialize();
            await debugger.GetInitializationTask();

            debugger.IsInitialized.Should().BeFalse("the first discovery subscription attempt fails");
            discoveryService.SubscribeCount.Should().Be(1);

            debugger.Initialize();
            await debugger.GetInitializationTask();

            discoveryService.SubscribeCount.Should().Be(2);
            debugger.IsInitialized.Should().BeTrue("the failed initialization attempt should not block a later retry");
            probeStatusPoller.Called.Should().BeTrue();
            snapshotUploader.Called.Should().BeTrue();
            diagnosticsUploader.Called.Should().BeTrue();
            rcmSubscriptionManagerMock.ProductKeys.Contains(RcmProducts.LiveDebugging).Should().BeTrue();
        }
        finally
        {
            debugger.Dispose();
        }
    }

    [Theory]
    [CombinatorialData]
    public async Task DeferredDiscoveryStartsOnlyForTheCurrentActivation(bool stillCurrent)
    {
        var settings = DebuggerSettings.FromSource(
            new NameValueConfigurationSource(new() { { ConfigurationKeys.Debugger.DynamicInstrumentationEnabled, "1" } }),
            new ConfigurationTelemetry());
        var discovery = new DiscoveryServiceMock { DeferNotification = true };
        var subscriptions = new RcmSubscriptionManagerMock();
        var snapshots = new SnapshotUploaderMock();
        var poller = new ProbeStatusPollerMock();
        var rateLimiter = new GlobalRateLimiterMock();
        var updater = ConfigurationUpdater.Create(static () => new("env", "version"), 0, rateLimiter);
        using var debugger = new DynamicInstrumentation(settings, discovery, subscriptions, new LineProbeResolverMock(), snapshots, new LogUploaderMock(), new UploaderMock(), poller, updater, NoOpStatsd.Instance, rateLimiter);

        var current = true;
        debugger.Initialize(effect =>
        {
            if (Volatile.Read(ref current))
            {
                effect();
            }
        });
        debugger.IsInitialized.Should().BeFalse();
        Volatile.Write(ref current, stillCurrent);
        discovery.Publish();
        await WaitForInitializationAsync(debugger);

        subscriptions.ProductKeys.Contains(RcmProducts.LiveDebugging).Should().Be(stillCurrent);
        poller.Called.Should().Be(stillCurrent);
        snapshots.Called.Should().Be(stillCurrent);
        debugger.IsInitialized.Should().Be(stillCurrent);
    }

    private static async Task WaitForInitializationAsync(DynamicInstrumentation debugger, int timeoutSeconds = 30)
    {
        var initializationTask = debugger.GetInitializationTask();
        var timeoutTask = Task.Delay(TimeSpan.FromSeconds(timeoutSeconds));

        var completedTask = await Task.WhenAny(initializationTask, timeoutTask);
        completedTask.Should().Be(initializationTask, "Dynamic Instrumentation initialization should complete");
        await initializationTask;
    }

    private static async Task WaitUntilAsync(Func<bool> condition, int timeoutSeconds = 5)
    {
        var timeout = TimeSpan.FromSeconds(timeoutSeconds);
        var startTime = DateTime.UtcNow;

        while (!condition() && DateTime.UtcNow - startTime < timeout)
        {
            await Task.Delay(50);
        }
    }

    private static RemoteConfiguration CreateRemoteConfiguration(string path, string json)
    {
        var content = Encoding.UTF8.GetBytes(json);
        return new RemoteConfiguration(RemoteConfigurationPath.FromPath(path), content, content.Length, [], version: 1);
    }

    public class ProbeFileLoadingTests : IDisposable
    {
        private readonly List<string> _tempFiles = new();
        private readonly List<DynamicInstrumentation> _debuggers = new();

        public void Dispose()
        {
            foreach (var debugger in _debuggers)
            {
                debugger.Dispose();
            }

            // Clean up temp files
            foreach (var file in _tempFiles)
            {
                try
                {
                    if (File.Exists(file))
                    {
                        File.Delete(file);
                    }
                }
                catch
                {
                    // Ignore cleanup errors
                }
            }
        }

        [Fact]
        public async Task ProbeFile_MultipleProbeTypes_LoadsAll()
        {
            var probeJson = @"[
                {
                    ""id"": ""100c9a5c-45ad-49dc-818b-c570d31e11d1"",
                    ""version"": 0,
                    ""language"": ""dotnet"",
                    ""type"": ""LOG_PROBE"",
                    ""where"": { ""sourceFile"": ""MyClass.cs"", ""lines"": [""25""] },
                    ""template"": ""Hello World"",
                    ""segments"": [{ ""str"": ""Hello World"" }],
                    ""captureSnapshot"": true,
                    ""capture"": { ""maxReferenceDepth"": 3 },
                    ""sampling"": { ""snapshotsPerSecond"": 100 }
                },
                {
                    ""id"": ""metric-1"",
                    ""language"": ""dotnet"",
                    ""type"": ""METRIC_PROBE"",
                    ""where"": { ""typeName"": ""MyClass"", ""methodName"": ""MyMethod"" },
                    ""kind"": ""COUNT"",
                    ""metricName"": ""my.metric""
                },
                {
                    ""id"": ""span-1"",
                    ""language"": ""dotnet"",
                    ""type"": ""SPAN_PROBE"",
                    ""where"": { ""typeName"": ""MyClass"", ""methodName"": ""MyMethod"" }
                }
            ]";

            var tempFile = CreateTempProbeFile(probeJson);

            var settings = DebuggerSettings.FromSource(
                new NameValueConfigurationSource(new()
                {
                    { ConfigurationKeys.Debugger.DynamicInstrumentationEnabled, "1" },
                    { ConfigurationKeys.Debugger.DynamicInstrumentationProbeFile, tempFile }
                }),
                NullConfigurationTelemetry.Instance);

            var debugger = CreateDebugger(settings);
            debugger.Initialize();
            await WaitForInitializationAsync(debugger);

            var fileProbes = GetFileProbes(debugger);
            fileProbes.Should().NotBeNull("Probe file should be loaded and applied");
            fileProbes!.LogProbes.Should().HaveCount(1);
            fileProbes.MetricProbes.Should().HaveCount(1);
            fileProbes.SpanProbes.Should().HaveCount(1);
        }

        [Fact]
        public async Task ProbeFile_UsesOneTargetForStartupAndInstallation()
        {
            var probeJson = @"[
                {
                    ""id"": ""applied-file-probe"",
                    ""language"": ""dotnet"",
                    ""type"": ""LOG_PROBE"",
                    ""tags"": [""env:env""],
                    ""where"": { ""sourceFile"": ""MyClass.cs"", ""lines"": [""25""] },
                    ""captureSnapshot"": true
                }
            ]";

            var tempFile = CreateTempProbeFile(probeJson);

            var settings = DebuggerSettings.FromSource(
                new NameValueConfigurationSource(new()
                {
                    { ConfigurationKeys.Debugger.DynamicInstrumentationEnabled, "1" },
                    { ConfigurationKeys.Debugger.DynamicInstrumentationProbeFile, tempFile }
                }),
                NullConfigurationTelemetry.Instance);

            var lineProbeResolver = new LineProbeResolverMock();
            var probeStatusPoller = new ProbeStatusPollerMock();
            var targetReads = 0;
            var debugger = CreateDebugger(
                settings,
                lineProbeResolver: lineProbeResolver,
                probeStatusPoller: probeStatusPoller,
                getProbeTarget: () => new(++targetReads == 1 ? "env" : "updated", "version"));
            debugger.Initialize();

            await debugger.GetInitializationTask();

            lineProbeResolver.Called.Should().BeTrue("file probes should be applied to the owning DynamicInstrumentation instance");
            probeStatusPoller.Called.Should().BeTrue("applying a file probe should update probe statuses");
            GetCurrentConfiguration(debugger).LogProbes.Should().ContainSingle(probe => probe.Id == "applied-file-probe");
        }

        [Theory]
        [InlineData("DD_ENV", "env", true)]
        [InlineData("DD_VERSION", "version", true)]
        [InlineData("DD_ENV", "env", false)]
        [InlineData("DD_VERSION", "version", false)]
        public async Task ProbeFile_OwnerSettingsChangeRefreshesActiveRuntimeOnly(string setting, string tag, bool initiallyActive)
        {
            var tempFile = CreateTempProbeFile(
                $$"""
                [
                    {
                        "id": "initial-target",
                        "language": "dotnet",
                        "type": "LOG_PROBE",
                        "where": { "sourceFile": "OwnerSettingsProbeFixture.cs", "lines": ["25"] },
                        "tags": ["{{tag}}:initial"]
                    },
                    {
                        "id": "updated-target",
                        "language": "dotnet",
                        "type": "LOG_PROBE",
                        "where": { "sourceFile": "OwnerSettingsProbeFixture.cs", "lines": ["26"] },
                        "tags": ["{{tag}}:updated"]
                    }
                ]
                """);
            var tracerSettings = new TracerSettings(new DictionaryConfigurationSource(
                new Dictionary<string, string> { [setting] = initiallyActive ? "initial" : "excluded" }));
            var debuggerSettings = DebuggerSettings.FromSource(
                new NameValueConfigurationSource(new()
                {
                    { ConfigurationKeys.Debugger.DynamicInstrumentationEnabled, "1" },
                    { ConfigurationKeys.Debugger.DynamicInstrumentationProbeFile, tempFile }
                }),
                NullConfigurationTelemetry.Instance);
            var discovery = new DiscoveryServiceMock { DeferNotification = true };
            var debugger = DebuggerFactory.CreateDynamicInstrumentation(
                discovery,
                new RcmSubscriptionManagerMock(),
                tracerSettings,
                () => "probe-file-owner-test",
                debuggerSettings,
                new NullGitMetadataProvider());
            _debuggers.Add(debugger);

            var fileApplied = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            debugger.Initialize(apply =>
            {
                apply();
                fileApplied.TrySetResult(true);
            });

            var completed = await Task.WhenAny(fileApplied.Task, debugger.GetInitializationTask());
            completed.Should().BeSameAs(fileApplied.Task);
            debugger.IsInitialized.Should().Be(initiallyActive);
            GetCurrentConfiguration(debugger).LogProbes.Select(probe => probe.Id)
                                             .Should().Equal(initiallyActive ? ["initial-target"] : []);

            var manual = new ManualInstrumentationConfigurationSource(
                new Dictionary<string, object?> { [setting] = "updated" },
                useDefaultSources: true);
            tracerSettings.Manager.UpdateManualConfigurationSettings(manual, new ConfigurationTelemetry()).Should().BeTrue();

            debugger.IsInitialized.Should().Be(initiallyActive);
            GetCurrentConfiguration(debugger).LogProbes.Select(probe => probe.Id)
                                             .Should().Equal(initiallyActive ? ["updated-target"] : []);

            discovery.Publish();
            await debugger.GetInitializationTask();
            debugger.IsRegisteredForRemoteConfiguration.Should().BeTrue();
            GetCurrentConfiguration(debugger).LogProbes.Select(probe => probe.Id).Should().Equal("updated-target");
        }

        [Fact]
        public async Task ProbeFile_FilteredOutProbe_DoesNotStartRuntimeWithoutRcm()
        {
            var probeJson = @"[
                {
                    ""id"": ""filtered-file-probe"",
                    ""language"": ""java"",
                    ""type"": ""LOG_PROBE"",
                    ""where"": { ""sourceFile"": ""MyClass.cs"", ""lines"": [""25""] },
                    ""captureSnapshot"": true
                }
            ]";

            var tempFile = CreateTempProbeFile(probeJson);

            var settings = DebuggerSettings.FromSource(
                new NameValueConfigurationSource(new()
                {
                    { ConfigurationKeys.Debugger.DynamicInstrumentationEnabled, "1" },
                    { ConfigurationKeys.Debugger.DynamicInstrumentationProbeFile, tempFile }
                }),
                NullConfigurationTelemetry.Instance);

            var lineProbeResolver = new LineProbeResolverMock();
            var probeStatusPoller = new ProbeStatusPollerMock();
            var debugger = CreateDebugger(settings, new DiscoveryServiceWithoutRcmMock(), lineProbeResolver, probeStatusPoller);
            try
            {
                debugger.Initialize();

                await WaitUntilAsync(() => GetFileProbes(debugger) is not null);

                GetCurrentConfiguration(debugger).LogProbes.Should().BeEmpty("non-dotnet file probes should be filtered out before starting the runtime");
                debugger.IsInitialized.Should().BeFalse("a file with no effective probes should not start DI without RCM");
                lineProbeResolver.Called.Should().BeFalse();
                probeStatusPoller.Called.Should().BeFalse();
            }
            finally
            {
                debugger.Dispose();
            }
        }

        [Fact]
        public void UpdateAddedProbeInstrumentations_RetryableLineProbeResolutionFailureReportsErrorStatus()
        {
            var settings = DebuggerSettings.FromSource(
                new NameValueConfigurationSource(new() { { ConfigurationKeys.Debugger.DynamicInstrumentationEnabled, "1" }, }),
                NullConfigurationTelemetry.Instance);
            var lineProbeResolver = new LineProbeResolverMock(
                new LineProbeResolveResult(
                    LiveProbeResolveStatus.Unbound,
                    LineProbeResolveReason.LoadedAssemblySourceFileMismatch,
                    "Source file location for probe did not uniquely match the PDB document path.",
                    ErrorKey: SourceMismatchKey(),
                    ErrorDetails: SourceMismatchDetails(),
                    ReportError: true));
            var probeStatusPoller = new ProbeStatusPollerMock();
            var debugger = CreateDebugger(settings, lineProbeResolver: lineProbeResolver, probeStatusPoller: probeStatusPoller);
            var probe = new LogProbe
            {
                Id = "line-probe-source-mismatch",
                Language = "dotnet",
                Where = new Where { SourceFile = "wrong/path/MyClass.cs", Lines = ["25"] },
                CaptureSnapshot = true
            };

            debugger.UpdateAddedProbeInstrumentations([probe]);

            var status = probeStatusPoller.UpdatedProbeStatuses.Should().ContainSingle().Subject.ProbeStatus;
            status.Status.Should().Be(global::Datadog.Trace.Debugger.Sink.Models.Status.ERROR);
            status.ErrorMessage.Should().Be("Source file location for probe did not uniquely match the PDB document path.");
        }

        [Fact]
        public void UpdateAddedProbeInstrumentations_RetryableLineProbeResolutionFailureBuildsErrorStatusFromKey()
        {
            var settings = DebuggerSettings.FromSource(
                new NameValueConfigurationSource(new() { { ConfigurationKeys.Debugger.DynamicInstrumentationEnabled, "1" }, }),
                NullConfigurationTelemetry.Instance);
            var lineProbeResolver = new LineProbeResolverMock(
                new LineProbeResolveResult(
                    LiveProbeResolveStatus.Unbound,
                    LineProbeResolveReason.LoadedAssemblySourceFileMismatch,
                    ErrorKey: SourceMismatchKey(),
                    ErrorDetails: SourceMismatchDetails(),
                    ReportError: true));
            var probeStatusPoller = new ProbeStatusPollerMock();
            var debugger = CreateDebugger(settings, lineProbeResolver: lineProbeResolver, probeStatusPoller: probeStatusPoller);
            var probe = new LogProbe
            {
                Id = "line-probe-source-mismatch",
                Language = "dotnet",
                Where = new Where { SourceFile = "wrong/path/MyClass.cs", Lines = ["25"] },
                CaptureSnapshot = true
            };

            debugger.UpdateAddedProbeInstrumentations([probe]);

            var status = probeStatusPoller.UpdatedProbeStatuses.Should().ContainSingle().Subject.ProbeStatus;
            status.Status.Should().Be(global::Datadog.Trace.Debugger.Sink.Models.Status.ERROR);
            status.ErrorMessage.Should().Contain("Source file location for probe did not uniquely match the PDB document path");
            status.ErrorMessage.Should().Contain("Fallback failure reason: NoQualifiedSuffixMatch");
        }

        [Fact]
        public void UpdateAddedProbeInstrumentations_RetryableLineProbeResolutionFailureKeepsProbeRetryable()
        {
            var settings = DebuggerSettings.FromSource(
                new NameValueConfigurationSource(new() { { ConfigurationKeys.Debugger.DynamicInstrumentationEnabled, "1" }, }),
                NullConfigurationTelemetry.Instance);
            var lineProbeResolver = new LineProbeResolverMock(
                new LineProbeResolveResult(
                    LiveProbeResolveStatus.Unbound,
                    LineProbeResolveReason.LoadedAssemblySourceFileMismatch,
                    "Source file location for probe did not uniquely match the PDB document path.",
                    ErrorKey: SourceMismatchKey(),
                    ErrorDetails: SourceMismatchDetails(),
                    ReportError: true));
            var probeStatusPoller = new ProbeStatusPollerMock();
            var debugger = CreateDebugger(settings, lineProbeResolver: lineProbeResolver, probeStatusPoller: probeStatusPoller);
            var probe = new LogProbe
            {
                Id = "line-probe-source-mismatch",
                Language = "dotnet",
                Where = new Where { SourceFile = "wrong/path/MyClass.cs", Lines = ["25"] },
                CaptureSnapshot = true
            };

            debugger.UpdateAddedProbeInstrumentations([probe]);

            lineProbeResolver.NextResult = new LineProbeResolveResult(
                LiveProbeResolveStatus.Bound,
                Diagnostics: new LineProbeResolutionDiagnostics(ProbeFile: "wrong/path/MyClass.cs", ProbeLine: 25));
            debugger.GetType()
                    .GetMethod("CheckUnboundProbes", BindingFlags.Instance | BindingFlags.NonPublic)!
                    .Invoke(debugger, [null, new AssemblyLoadEventArgs(typeof(DynamicInstrumentationTests).Assembly)]);

            probeStatusPoller.UpdatedProbeStatuses.Should().HaveCount(2);
            probeStatusPoller.UpdatedProbeStatuses[0].ProbeStatus.Status.Should().Be(global::Datadog.Trace.Debugger.Sink.Models.Status.ERROR);
            probeStatusPoller.UpdatedProbeStatuses[1].ProbeStatus.Should().Be(global::Datadog.Trace.Debugger.PInvoke.ProbeStatus.Default);
        }

        [Fact]
        public void CheckUnboundProbes_RetryableLineProbeResolutionFailureCanTransitionToErrorStatus()
        {
            var settings = DebuggerSettings.FromSource(
                new NameValueConfigurationSource(new() { { ConfigurationKeys.Debugger.DynamicInstrumentationEnabled, "1" }, }),
                NullConfigurationTelemetry.Instance);
            var lineProbeResolver = new LineProbeResolverMock(
                new LineProbeResolveResult(
                    LiveProbeResolveStatus.Unbound,
                    LineProbeResolveReason.AssemblyNotLoadedOrSymbolsUnavailable,
                    "Source file location for probe was not found in any currently loaded assembly."));
            var probeStatusPoller = new ProbeStatusPollerMock();
            var debugger = CreateDebugger(settings, lineProbeResolver: lineProbeResolver, probeStatusPoller: probeStatusPoller);
            var probe = new LogProbe
            {
                Id = "line-probe-source-mismatch",
                Language = "dotnet",
                Where = new Where { SourceFile = "wrong/path/MyClass.cs", Lines = ["25"] },
                CaptureSnapshot = true
            };

            debugger.UpdateAddedProbeInstrumentations([probe]);

            lineProbeResolver.NextResult = new LineProbeResolveResult(
                LiveProbeResolveStatus.Unbound,
                LineProbeResolveReason.LoadedAssemblySourceFileMismatch,
                ErrorKey: SourceMismatchKey(),
                ErrorDetails: SourceMismatchDetails(),
                ReportError: true);
            debugger.GetType()
                    .GetMethod("CheckUnboundProbes", BindingFlags.Instance | BindingFlags.NonPublic)!
                    .Invoke(debugger, [null, new AssemblyLoadEventArgs(typeof(DynamicInstrumentationTests).Assembly)]);

            probeStatusPoller.UpdatedProbeStatuses.Should().HaveCount(2);
            probeStatusPoller.UpdatedProbeStatuses[0].ProbeStatus.Status.Should().Be(global::Datadog.Trace.Debugger.Sink.Models.Status.RECEIVED);
            probeStatusPoller.UpdatedProbeStatuses[1].ProbeStatus.Status.Should().Be(global::Datadog.Trace.Debugger.Sink.Models.Status.ERROR);
            probeStatusPoller.UpdatedProbeStatuses[1].ProbeStatus.ErrorMessage.Should().Contain("Source file location for probe did not uniquely match the PDB document path");
            probeStatusPoller.UpdatedProbeStatuses[1].ProbeStatus.ErrorMessage.Should().Contain("Fallback failure reason: NoQualifiedSuffixMatch");
        }

        [Fact]
        public void CheckUnboundProbes_RetryableLineProbeResolutionFailureDoesNotRepeatSameErrorStatus()
        {
            var settings = DebuggerSettings.FromSource(
                new NameValueConfigurationSource(new() { { ConfigurationKeys.Debugger.DynamicInstrumentationEnabled, "1" }, }),
                NullConfigurationTelemetry.Instance);
            var lineProbeResolver = new LineProbeResolverMock(
                new LineProbeResolveResult(
                    LiveProbeResolveStatus.Unbound,
                    LineProbeResolveReason.AssemblyNotLoadedOrSymbolsUnavailable,
                    "Source file location for probe was not found in any currently loaded assembly."));
            var probeStatusPoller = new ProbeStatusPollerMock();
            var debugger = CreateDebugger(settings, lineProbeResolver: lineProbeResolver, probeStatusPoller: probeStatusPoller);
            var probe = new LogProbe
            {
                Id = "line-probe-source-mismatch",
                Language = "dotnet",
                Where = new Where { SourceFile = "wrong/path/MyClass.cs", Lines = ["25"] },
                CaptureSnapshot = true
            };

            debugger.UpdateAddedProbeInstrumentations([probe]);

            lineProbeResolver.NextResult = new LineProbeResolveResult(
                LiveProbeResolveStatus.Unbound,
                LineProbeResolveReason.LoadedAssemblySourceFileMismatch,
                ErrorKey: SourceMismatchKey(),
                ErrorDetails: SourceMismatchDetails(),
                ReportError: true);
            var checkUnboundProbes = debugger.GetType().GetMethod("CheckUnboundProbes", BindingFlags.Instance | BindingFlags.NonPublic)!;
            checkUnboundProbes.Invoke(debugger, [null, new AssemblyLoadEventArgs(typeof(DynamicInstrumentationTests).Assembly)]);
            checkUnboundProbes.Invoke(debugger, [null, new AssemblyLoadEventArgs(typeof(DynamicInstrumentationTests).Assembly)]);

            probeStatusPoller.UpdatedProbeStatuses.Should().HaveCount(2);
            probeStatusPoller.UpdatedProbeStatuses[0].ProbeStatus.Status.Should().Be(global::Datadog.Trace.Debugger.Sink.Models.Status.RECEIVED);
            probeStatusPoller.UpdatedProbeStatuses[1].ProbeStatus.Status.Should().Be(global::Datadog.Trace.Debugger.Sink.Models.Status.ERROR);
        }

        [Fact]
        public void CheckUnboundProbes_RetryableLineProbeResolutionFailureDoesNotRepeatWhenOnlyCountsChange()
        {
            var settings = DebuggerSettings.FromSource(
                new NameValueConfigurationSource(new() { { ConfigurationKeys.Debugger.DynamicInstrumentationEnabled, "1" }, }),
                NullConfigurationTelemetry.Instance);
            var lineProbeResolver = new LineProbeResolverMock(
                new LineProbeResolveResult(
                    LiveProbeResolveStatus.Unbound,
                    LineProbeResolveReason.AssemblyNotLoadedOrSymbolsUnavailable,
                    "Source file location for probe was not found in any currently loaded assembly."));
            var probeStatusPoller = new ProbeStatusPollerMock();
            var debugger = CreateDebugger(settings, lineProbeResolver: lineProbeResolver, probeStatusPoller: probeStatusPoller);
            var probe = new LogProbe
            {
                Id = "line-probe-source-mismatch",
                Language = "dotnet",
                Where = new Where { SourceFile = "wrong/path/MyClass.cs", Lines = ["25"] },
                CaptureSnapshot = true
            };

            debugger.UpdateAddedProbeInstrumentations([probe]);
            var checkUnboundProbes = debugger.GetType().GetMethod("CheckUnboundProbes", BindingFlags.Instance | BindingFlags.NonPublic)!;

            lineProbeResolver.NextResult = new LineProbeResolveResult(
                LiveProbeResolveStatus.Unbound,
                LineProbeResolveReason.LoadedAssemblySourceFileMismatch,
                ErrorKey: SourceMismatchKey(),
                ErrorDetails: SourceMismatchDetails(bestMatchingTrailingSegments: 1, qualifiedFallbackMatchCount: 0, sameFileNameMatchCount: 1),
                ReportError: true);
            checkUnboundProbes.Invoke(debugger, [null, new AssemblyLoadEventArgs(typeof(DynamicInstrumentationTests).Assembly)]);

            lineProbeResolver.NextResult = new LineProbeResolveResult(
                LiveProbeResolveStatus.Unbound,
                LineProbeResolveReason.LoadedAssemblySourceFileMismatch,
                ErrorKey: SourceMismatchKey(),
                ErrorDetails: SourceMismatchDetails(bestMatchingTrailingSegments: 3, qualifiedFallbackMatchCount: 2, sameFileNameMatchCount: 4),
                ReportError: true);
            checkUnboundProbes.Invoke(debugger, [null, new AssemblyLoadEventArgs(typeof(DynamicInstrumentationTests).Assembly)]);

            probeStatusPoller.UpdatedProbeStatuses.Should().HaveCount(2);
            probeStatusPoller.UpdatedProbeStatuses[0].ProbeStatus.Status.Should().Be(global::Datadog.Trace.Debugger.Sink.Models.Status.RECEIVED);
            probeStatusPoller.UpdatedProbeStatuses[1].ProbeStatus.Status.Should().Be(global::Datadog.Trace.Debugger.Sink.Models.Status.ERROR);
            probeStatusPoller.UpdatedProbeStatuses[1].ProbeStatus.ErrorMessage.Should().Contain("Same file name matches: 1");
        }

        [Fact]
        public void CheckUnboundProbes_RetryableLineProbeResolutionFailureReportsChangedErrorKey()
        {
            var settings = DebuggerSettings.FromSource(
                new NameValueConfigurationSource(new() { { ConfigurationKeys.Debugger.DynamicInstrumentationEnabled, "1" }, }),
                NullConfigurationTelemetry.Instance);
            var lineProbeResolver = new LineProbeResolverMock(
                new LineProbeResolveResult(
                    LiveProbeResolveStatus.Unbound,
                    LineProbeResolveReason.AssemblyNotLoadedOrSymbolsUnavailable,
                    "Source file location for probe was not found in any currently loaded assembly."));
            var probeStatusPoller = new ProbeStatusPollerMock();
            var debugger = CreateDebugger(settings, lineProbeResolver: lineProbeResolver, probeStatusPoller: probeStatusPoller);
            var probe = new LogProbe
            {
                Id = "line-probe-source-mismatch",
                Language = "dotnet",
                Where = new Where { SourceFile = "wrong/path/MyClass.cs", Lines = ["25"] },
                CaptureSnapshot = true
            };

            debugger.UpdateAddedProbeInstrumentations([probe]);
            var checkUnboundProbes = debugger.GetType().GetMethod("CheckUnboundProbes", BindingFlags.Instance | BindingFlags.NonPublic)!;

            lineProbeResolver.NextResult = new LineProbeResolveResult(
                LiveProbeResolveStatus.Unbound,
                LineProbeResolveReason.LoadedAssemblySourceFileMismatch,
                ErrorKey: SourceMismatchKey(),
                ErrorDetails: SourceMismatchDetails(),
                ReportError: true);
            checkUnboundProbes.Invoke(debugger, [null, new AssemblyLoadEventArgs(typeof(DynamicInstrumentationTests).Assembly)]);

            lineProbeResolver.NextResult = new LineProbeResolveResult(
                LiveProbeResolveStatus.Unbound,
                LineProbeResolveReason.LoadedAssemblySourceFileMismatch,
                ErrorKey: SourceMismatchKey(LineProbeFallbackFailureReason.AmbiguousQualifiedMatches),
                ErrorDetails: SourceMismatchDetails(LineProbeFallbackFailureReason.AmbiguousQualifiedMatches, bestMatchingTrailingSegments: 3, qualifiedFallbackMatchCount: 2, sameFileNameMatchCount: 2),
                ReportError: true);
            checkUnboundProbes.Invoke(debugger, [null, new AssemblyLoadEventArgs(typeof(DynamicInstrumentationTests).Assembly)]);

            probeStatusPoller.UpdatedProbeStatuses.Should().HaveCount(3);
            probeStatusPoller.UpdatedProbeStatuses[0].ProbeStatus.Status.Should().Be(global::Datadog.Trace.Debugger.Sink.Models.Status.RECEIVED);
            probeStatusPoller.UpdatedProbeStatuses[1].ProbeStatus.ErrorMessage.Should().Contain("Fallback failure reason: NoQualifiedSuffixMatch");
            probeStatusPoller.UpdatedProbeStatuses[2].ProbeStatus.ErrorMessage.Should().Contain("Fallback failure reason: AmbiguousQualifiedMatches");
        }

        [Fact]
        public void CheckUnboundProbes_TerminalLineProbeResolutionFailureStopsRetrying()
        {
            var settings = DebuggerSettings.FromSource(
                new NameValueConfigurationSource(new() { { ConfigurationKeys.Debugger.DynamicInstrumentationEnabled, "1" }, }),
                NullConfigurationTelemetry.Instance);
            var lineProbeResolver = new LineProbeResolverMock(
                new LineProbeResolveResult(
                    LiveProbeResolveStatus.Unbound,
                    LineProbeResolveReason.AssemblyNotLoadedOrSymbolsUnavailable,
                    "Source file location for probe was not found in any currently loaded assembly."));
            var probeStatusPoller = new ProbeStatusPollerMock();
            var debugger = CreateDebugger(settings, lineProbeResolver: lineProbeResolver, probeStatusPoller: probeStatusPoller);
            var probe = new LogProbe
            {
                Id = "line-probe-missing-pdb",
                Language = "dotnet",
                Where = new Where { SourceFile = "MyClass.cs", Lines = ["25"] },
                CaptureSnapshot = true
            };

            debugger.UpdateAddedProbeInstrumentations([probe]);

            lineProbeResolver.NextResult = new LineProbeResolveResult(
                LiveProbeResolveStatus.Error,
                LineProbeResolveReason.MissingPdb,
                "Failed to read from PDB");
            var checkUnboundProbes = debugger.GetType().GetMethod("CheckUnboundProbes", BindingFlags.Instance | BindingFlags.NonPublic)!;
            checkUnboundProbes.Invoke(debugger, [null, new AssemblyLoadEventArgs(typeof(DynamicInstrumentationTests).Assembly)]);
            checkUnboundProbes.Invoke(debugger, [null, new AssemblyLoadEventArgs(typeof(DynamicInstrumentationTests).Assembly)]);

            lineProbeResolver.CallCount.Should().Be(2);
            probeStatusPoller.UpdatedProbeStatuses.Should().HaveCount(2);
            probeStatusPoller.UpdatedProbeStatuses[0].ProbeStatus.Status.Should().Be(global::Datadog.Trace.Debugger.Sink.Models.Status.RECEIVED);
            probeStatusPoller.UpdatedProbeStatuses[1].ProbeStatus.Status.Should().Be(global::Datadog.Trace.Debugger.Sink.Models.Status.ERROR);
            probeStatusPoller.UpdatedProbeStatuses[1].ProbeStatus.ErrorMessage.Should().Be("Failed to read from PDB");
        }

        [Theory]
        [InlineData(null, false, "non-existent file")]
        [InlineData("{ invalid json }", true, "invalid json")]
        [InlineData("", true, "empty file")]
        [InlineData("[]", true, "empty array")]
        public async Task ProbeFile_InvalidOrMissingProbeFile_InitializationContinues(string? fileContent, bool createFile, string scenario)
        {
            string probeFilePath;

            if (createFile)
            {
                probeFilePath = CreateTempProbeFile(fileContent ?? string.Empty);
            }
            else
            {
                probeFilePath = "/nonexistent/path/probes.json";
            }

            var settings = DebuggerSettings.FromSource(
                new NameValueConfigurationSource(new()
                {
                    { ConfigurationKeys.Debugger.DynamicInstrumentationEnabled, "1" },
                    { ConfigurationKeys.Debugger.DynamicInstrumentationProbeFile, probeFilePath }
                }),
                NullConfigurationTelemetry.Instance);

            var debugger = CreateDebugger(settings);
            debugger.Initialize();
            await WaitForInitializationAsync(debugger);

            debugger.IsInitialized.Should().BeTrue($"Initialization should complete for scenario '{scenario}'");
            GetFileProbes(debugger).Should().BeNull($"No probes should be loaded for scenario '{scenario}'");
        }

        [Fact]
        public async Task ProbeFile_NoProbeFileConfigured_SkipsLoading()
        {
            var settings = DebuggerSettings.FromSource(
                new NameValueConfigurationSource(new()
                {
                    { ConfigurationKeys.Debugger.DynamicInstrumentationEnabled, "1" }
                }),
                NullConfigurationTelemetry.Instance);

            var debugger = CreateDebugger(settings);
            debugger.Initialize();
            await WaitForInitializationAsync(debugger);

            debugger.IsInitialized.Should().BeTrue("Initialization should complete normally");
            GetFileProbes(debugger).Should().BeNull("No probes should be loaded when no file is configured");
        }

        [Fact]
        public async Task ProbeFile_PartiallyValidProbes_LoadsValidOnes()
        {
            var probeJson = @"[
                {
                    ""id"": ""valid-1"",
                    ""language"": ""dotnet"",
                    ""type"": ""LOG_PROBE"",
                    ""where"": { ""sourceFile"": ""test.cs"", ""lines"": [""10""] },
                    ""captureSnapshot"": true
                },
                {
                    ""id"": ""invalid-no-type"",
                    ""where"": { ""sourceFile"": ""test.cs"", ""lines"": [""20""] }
                },
                {
                    ""id"": ""valid-2"",
                    ""language"": ""dotnet"",
                    ""type"": ""LOG_PROBE"",
                    ""where"": { ""sourceFile"": ""test.cs"", ""lines"": [""30""] },
                    ""captureSnapshot"": false
                }
            ]";

            var tempFile = CreateTempProbeFile(probeJson);

            var settings = DebuggerSettings.FromSource(
                new NameValueConfigurationSource(new()
                {
                    { ConfigurationKeys.Debugger.DynamicInstrumentationEnabled, "1" },
                    { ConfigurationKeys.Debugger.DynamicInstrumentationProbeFile, tempFile }
                }),
                NullConfigurationTelemetry.Instance);

            var debugger = CreateDebugger(settings);
            debugger.Initialize();
            await WaitForInitializationAsync(debugger);

            var fileProbes = GetFileProbes(debugger);
            fileProbes.Should().NotBeNull("Valid probes should be loaded");
            fileProbes!.LogProbes.Should().HaveCount(2, "Only valid probes should be loaded");
        }

        [Fact]
        public async Task ProbeFile_DuplicateIdsWithinFile_KeepsFirstOccurrence()
        {
            var probeJson = @"[
                {
                    ""id"": ""duplicate-id"",
                    ""language"": ""dotnet"",
                    ""type"": ""LOG_PROBE"",
                    ""where"": { ""sourceFile"": ""first.cs"", ""lines"": [""10""] },
                    ""template"": ""First occurrence"",
                    ""captureSnapshot"": true
                },
                {
                    ""id"": ""unique-id"",
                    ""language"": ""dotnet"",
                    ""type"": ""LOG_PROBE"",
                    ""where"": { ""sourceFile"": ""unique.cs"", ""lines"": [""20""] },
                    ""captureSnapshot"": true
                },
                {
                    ""id"": ""duplicate-id"",
                    ""language"": ""dotnet"",
                    ""type"": ""LOG_PROBE"",
                    ""where"": { ""sourceFile"": ""second.cs"", ""lines"": [""30""] },
                    ""template"": ""Second occurrence"",
                    ""captureSnapshot"": false
                }
            ]";

            var tempFile = CreateTempProbeFile(probeJson);

            var settings = DebuggerSettings.FromSource(
                new NameValueConfigurationSource(new()
                {
                    { ConfigurationKeys.Debugger.DynamicInstrumentationEnabled, "1" },
                    { ConfigurationKeys.Debugger.DynamicInstrumentationProbeFile, tempFile }
                }),
                NullConfigurationTelemetry.Instance);

            var debugger = CreateDebugger(settings);
            debugger.Initialize();
            await WaitForInitializationAsync(debugger);

            var fileProbes = GetFileProbes(debugger);
            fileProbes.Should().NotBeNull("Probes should be loaded");
            fileProbes!.LogProbes.Should().HaveCount(2, "Duplicate should be removed");

            // Verify the first occurrence is kept
            var duplicateProbe = fileProbes.LogProbes.FirstOrDefault(p => p.Id == "duplicate-id");
            duplicateProbe.Should().NotBeNull();
            duplicateProbe!.Where.SourceFile.Should().Be("first.cs", "First occurrence should be kept");
            duplicateProbe.Template.Should().Be("First occurrence");
        }

        [Fact]
        public async Task ProbeFile_ValidFileWithoutRcm_InitializesWithoutWaitingForRcmTimeout()
        {
            var probeJson = @"[
                {
                    ""id"": ""file-only-id"",
                    ""language"": ""dotnet"",
                    ""type"": ""LOG_PROBE"",
                    ""where"": { ""sourceFile"": ""file-only.cs"", ""lines"": [""10""] },
                    ""captureSnapshot"": true
                }
            ]";

            var tempFile = CreateTempProbeFile(probeJson);

            var settings = DebuggerSettings.FromSource(
                new NameValueConfigurationSource(new()
                {
                    { ConfigurationKeys.Debugger.DynamicInstrumentationEnabled, "1" },
                    { ConfigurationKeys.Debugger.DynamicInstrumentationProbeFile, tempFile }
                }),
                NullConfigurationTelemetry.Instance);

            var debugger = CreateDebugger(settings, new DiscoveryServiceWithoutRcmMock());
            debugger.Initialize();
            await WaitUntilAsync(() => GetFileProbes(debugger) is not null);

            debugger.IsInitialized.Should().BeTrue("file probes should not wait for the RCM availability timeout");
            GetFileProbes(debugger).Should().NotBeNull();
        }

        private static LineProbeResolveErrorKey SourceMismatchKey(LineProbeFallbackFailureReason fallbackFailureReason = LineProbeFallbackFailureReason.NoQualifiedSuffixMatch)
        {
            return new LineProbeResolveErrorKey(
                LineProbeResolveReason.LoadedAssemblySourceFileMismatch,
                fallbackFailureReason);
        }

        private static LineProbeResolveErrorDetails SourceMismatchDetails(
            LineProbeFallbackFailureReason fallbackFailureReason = LineProbeFallbackFailureReason.NoQualifiedSuffixMatch,
            int bestMatchingTrailingSegments = 1,
            int qualifiedFallbackMatchCount = 0,
            int sameFileNameMatchCount = 1)
        {
            return new LineProbeResolveErrorDetails(
                SourceMismatchKey(fallbackFailureReason),
                bestMatchingTrailingSegments,
                qualifiedFallbackMatchCount,
                sameFileNameMatchCount);
        }

        private static ProbeConfiguration? GetFileProbes(DynamicInstrumentation debugger)
        {
            var updater = GetConfigurationUpdater(debugger);
            var field = typeof(ConfigurationUpdater).GetField("_fileConfiguration", BindingFlags.Instance | BindingFlags.NonPublic);
            field.Should().NotBeNull();
            return (ProbeConfiguration?)field!.GetValue(updater);
        }

        private static ConfigurationUpdater GetConfigurationUpdater(DynamicInstrumentation debugger)
        {
            var field = typeof(DynamicInstrumentation).GetField("_configurationUpdater", BindingFlags.Instance | BindingFlags.NonPublic);
            field.Should().NotBeNull();
            return (ConfigurationUpdater)field!.GetValue(debugger)!;
        }

        private static ProbeConfiguration GetCurrentConfiguration(DynamicInstrumentation debugger)
        {
            var updater = GetConfigurationUpdater(debugger);
            var field = typeof(ConfigurationUpdater).GetField("_currentConfiguration", BindingFlags.Instance | BindingFlags.NonPublic);
            field.Should().NotBeNull();
            return (ProbeConfiguration)field!.GetValue(updater)!;
        }

        private string CreateTempProbeFile(string content)
        {
            var tempFile = Path.GetTempFileName();
            _tempFiles.Add(tempFile);
            File.WriteAllText(tempFile, content);
            return tempFile;
        }

        private DynamicInstrumentation CreateDebugger(
            DebuggerSettings settings,
            IDiscoveryService? discoveryService = null,
            LineProbeResolverMock? lineProbeResolver = null,
            ProbeStatusPollerMock? probeStatusPoller = null,
            Func<ConfigurationUpdater.ProbeTarget>? getProbeTarget = null)
        {
            var rcmSubscriptionManagerMock = new RcmSubscriptionManagerMock();
            lineProbeResolver ??= new LineProbeResolverMock();
            var snapshotUploader = new SnapshotUploaderMock();
            var logUploader = new LogUploaderMock();
            var diagnosticsUploader = new UploaderMock();
            probeStatusPoller ??= new ProbeStatusPollerMock();

            var debugger = new DynamicInstrumentation(
                settings,
                discoveryService ?? new DiscoveryServiceMock(),
                rcmSubscriptionManagerMock,
                lineProbeResolver,
                snapshotUploader,
                logUploader,
                diagnosticsUploader,
                probeStatusPoller,
                ConfigurationUpdater.Create(getProbeTarget ?? (static () => new("env", "version")), 0),
                global::Datadog.Trace.DogStatsd.NoOpStatsd.Instance,
                instrumentProbes: (_, _, _, _) => { });
            _debuggers.Add(debugger);
            return debugger;
        }
    }

    public class ProbeMergeUnitTests
    {
        [Fact]
        public void MergeProbes_FileAndRcm_UnionOfIds()
        {
            var fileProbes = new ProbeConfiguration
            {
                LogProbes = [new LogProbe { Id = "file-probe-1" }]
            };

            var rcmProbes = new ProbeConfiguration
            {
                LogProbes = [new LogProbe { Id = "rcm-probe-1" }]
            };

            var merged = ProbeConfigurationUtils.Merge(fileProbes, rcmProbes);

            merged.LogProbes.Select(p => p.Id).Should().BeEquivalentTo("file-probe-1", "rcm-probe-1");
        }

        [Fact]
        public void MergeProbes_DuplicateIds_RcmWins()
        {
            var fileProbes = new ProbeConfiguration
            {
                LogProbes =
                [
                    new LogProbe
                    {
                        Id = "shared-id",
                        Where = new Where { SourceFile = "file.cs", Lines = new[] { "10" } },
                        Template = "From file",
                        CaptureSnapshot = true,
                    }
                ]
            };

            var rcmProbes = new ProbeConfiguration
            {
                LogProbes =
                [
                    new LogProbe
                    {
                        Id = "shared-id",
                        Where = new Where { SourceFile = "rcm.cs", Lines = new[] { "99" } },
                        Template = "From RCM",
                        CaptureSnapshot = false,
                    }
                ]
            };

            var merged = ProbeConfigurationUtils.Merge(fileProbes, rcmProbes);

            merged.LogProbes.Should().HaveCount(1);

            var probe = merged.LogProbes[0];
            probe.Id.Should().Be("shared-id");
            probe.Where.SourceFile.Should().Be("rcm.cs");
            probe.Template.Should().Be("From RCM");
            probe.CaptureSnapshot.Should().BeFalse();
        }

        [Fact]
        public void RcmRemovalSuppressesFileProbeWithSameId()
        {
            var updater = ConfigurationUpdater.Create(static () => new("env", "version"), 0);

            updater.AcceptFile(
                new ProbeConfiguration
                {
                    LogProbes =
                    [
                        new LogProbe
                        {
                            Id = "shared-id",
                            Language = "dotnet",
                            Where = new Where { SourceFile = "file.cs", Lines = new[] { "10" } },
                            Template = "From file",
                        }
                    ]
                });

            updater.AcceptAdded(
                new ProbeConfiguration
                {
                    LogProbes =
                    [
                        new LogProbe
                        {
                            Id = "shared-id",
                            Language = "dotnet",
                            Where = new Where { SourceFile = "rcm.cs", Lines = new[] { "99" } },
                            Template = "From RCM",
                        }
                    ]
                });

            updater.AcceptRemoved([RemoteConfigurationPath.FromPath($"employee/{RcmProducts.LiveDebugging}/logProbe_shared-id/config")]);

            GetCurrentConfiguration(updater).LogProbes.Should().BeEmpty("an RCM removal for a probe ID should suppress the file probe with the same ID");
        }

        private static ProbeConfiguration GetCurrentConfiguration(ConfigurationUpdater updater)
        {
            var field = typeof(ConfigurationUpdater).GetField("_currentConfiguration", BindingFlags.Instance | BindingFlags.NonPublic);
            field.Should().NotBeNull();
            return (ProbeConfiguration)field!.GetValue(updater)!;
        }
    }

    // ShutdownTasks disposes the global debugger rate limiter, so run with the other DebuggerManager tests
    [Collection(nameof(RedactionTests))]
    public class ProbeRemovalOnDisableTests : IDisposable
    {
        private readonly List<string> _probeIds = [];

        public void Dispose()
        {
            // Tests that don't remove their probes leave the processors and samplers in the global registries, so clean them here
            foreach (var probeId in _probeIds)
            {
                ProbeRateLimiter.Instance.ResetRate(probeId);
                ProbeExpressionsProcessor.Instance.Remove(probeId);
            }
        }

        [Theory]
        [InlineData(null, false)] // enabled remotely, then disabled remotely: applied immediately
        [InlineData(null, null)] // enabled remotely, then the remote config is removed: applied immediately
        [InlineData("true", false)] // enabled by the environment variable, then disabled remotely: debounced
        public async Task RemoteDisable_RevertsInstrumentedProbes(string? envEnabled, bool? remoteEnabled)
        {
            var debuggerSettings = CreateDebuggerSettings(envEnabled);
            var nativeRequests = new NativeInstrumentationRecorder();
            var debugger = CreateDebuggerWithInstalledProbes(debuggerSettings, nativeRequests, out var installedProbeIds, out _);
            var manager = CreateDebuggerManagerWithRunningDynamicInstrumentation(debugger);
            var tracerSettings = TracerSettings.Create(new() { { ConfigurationKeys.Rcm.RemoteConfigurationEnabled, "true" } });

            try
            {
                await manager.UpdateConfiguration(
                    tracerSettings,
                    debuggerSettings with { DynamicSettings = new ImmutableDynamicDebuggerSettings { DynamicInstrumentationEnabled = remoteEnabled } });

                manager.DynamicInstrumentation.Should().BeNull();
                debugger.IsDisposed.Should().BeTrue();
                nativeRequests.RevertedProbeIds.Should().BeEquivalentTo(installedProbeIds);
            }
            finally
            {
                DebuggerManagerTests.InvokeShutdownTasks(manager);
            }
        }

        [Fact]
        public void ReEnable_CachedProbeDataUsesTheRegisteredProcessorAndSampler()
        {
            // The instrumented code finds a probe's processor and sampler in ProbeDataCollection, by native index and probe ID.
            // When DI is enabled again the native side usually gives the probe the same index, so disabling must clear the entry.
            const int probeMetadataIndex = 4096;
            var settings = CreateDebuggerSettings("true");
            var probe = new LogProbe { Id = NewProbeId(), Language = "dotnet", Where = new Where { TypeName = "Samples.Target", MethodName = "Method" }, CaptureSnapshot = true };

            try
            {
                var firstInstance = CreateDebugger(settings, new NativeInstrumentationRecorder(), out var firstUpdater);
                firstUpdater.AcceptAdded(new ProbeConfiguration { LogProbes = [probe] });
                ProbeDataCollection.Instance.TryCreateProbeDataIfNotExists(probeMetadataIndex, probe.Id).IsEmpty().Should().BeFalse("the first hit caches the probe data");

                firstInstance.RemoveProbesAndDispose();
                ProbeDataCollection.Instance.Get(probeMetadataIndex).Should().Be(default(ProbeData));

                using var secondInstance = CreateDebugger(settings, new NativeInstrumentationRecorder(), out var secondUpdater);
                secondUpdater.AcceptAdded(new ProbeConfiguration { LogProbes = [probe] });

                var probeData = ProbeDataCollection.Instance.TryCreateProbeDataIfNotExists(probeMetadataIndex, probe.Id);
                probeData.Processor.Should().BeSameAs(ProbeExpressionsProcessor.Instance.Get(probe.Id));
                probeData.Sampler.Should().BeSameAs(ProbeRateLimiter.Instance.GerOrAddSampler(probe.Id), "a disposed sampler never refills its budget");
            }
            finally
            {
                ProbeDataCollection.Instance.Remove(probeMetadataIndex);
            }
        }

        [Fact]
        public void InstalledProcessorUsesOwningTracerMetadata()
        {
            const int probeMetadataIndex = 4097;
            var tracerSettings = TracerSettings.Create(new()
            {
                { ConfigurationKeys.ServiceName, "debugger-owner" },
                { ConfigurationKeys.PropagateProcessTags, "true" },
            });
            var probe = new LogProbe
            {
                Id = NewProbeId(),
                Language = "dotnet",
                Where = new Where { TypeName = "Samples.Target", MethodName = "Method" },
                When = new SnapshotSegment(dsl: "1 == 1", json: """{"eq":[1,1]}""", str: null),
                CaptureSnapshot = true,
            };
            using var debugger = CreateDebugger(CreateDebuggerSettings("true"), new NativeInstrumentationRecorder(), out var updater, tracerSettings.Manager);
            try
            {
                updater.AcceptAdded(new ProbeConfiguration { LogProbes = [probe] });
                var data = ProbeDataCollection.Instance.TryCreateProbeDataIfNotExists(probeMetadataIndex, probe.Id);
                data.Processor.TryBeginProcess(in data, out var snapshotCreator).Should().BeTrue();

                var targetType = typeof(ProbeRemovalOnDisableTests);
                var capture = new CaptureInfo<ProbeRemovalOnDisableTests>(
                    methodMetadataIndex: 0,
                    methodState: MethodState.EntryEnd,
                    value: this,
                    method: targetType.GetMethod(nameof(InstalledProcessorUsesOwningTracerMetadata))!,
                    type: targetType,
                    invocationTargetType: targetType,
                    memberKind: ScopeMemberKind.This);
                var body = ((DebuggerSnapshotCreator)snapshotCreator!).FinalizeMethodSnapshot(probe.Id, 0, ref capture);
                var json = JObject.Parse(body);
                var processTags = tracerSettings.Manager.CurrentMutableSettings.ProcessTags?.SerializedTags;
                processTags.Should().NotBeNullOrEmpty();
                json.Value<string>("service").Should().Be("debugger-owner");
                json.Value<string>("process_tags").Should().Be(processTags);

                debugger.RemoveProbesAndDispose();
                data.Processor.TryBeginProcess(in data, out _).Should().BeFalse();
            }
            finally
            {
                debugger.RemoveProbesAndDispose();
                ProbeDataCollection.Instance.Remove(probeMetadataIndex);
            }
        }

        [Fact]
        public void RemoteRemoval_ProbeAddedAgainWithTheSameIdGetsTheRegisteredProcessorAndSampler()
        {
            // Reusing the same index simulates the native side giving the freed index back to the probe added again
            const int methodIndex = 4100;
            const int overloadIndex = 4101; // a method probe gets one index per instrumented method
            const int otherProbeIndex = 4102;
            var settings = CreateDebuggerSettings("true");
            var probe = new LogProbe { Id = NewProbeId(), Language = "dotnet", Where = new Where { TypeName = "Samples.Target", MethodName = "Method" }, CaptureSnapshot = true };
            var otherProbe = new LogProbe { Id = NewProbeId(), Language = "dotnet", Where = new Where { TypeName = "Samples.Target", MethodName = "Other" }, CaptureSnapshot = true };

            try
            {
                var nativeRequests = new NativeInstrumentationRecorder();
                using var debugger = CreateDebugger(settings, nativeRequests, out var updater);
                updater.AcceptAdded(new ProbeConfiguration { LogProbes = [probe, otherProbe] });
                var removedProbeData = ProbeDataCollection.Instance.TryCreateProbeDataIfNotExists(methodIndex, probe.Id);
                removedProbeData.IsEmpty().Should().BeFalse();
                ProbeDataCollection.Instance.TryCreateProbeDataIfNotExists(overloadIndex, probe.Id).IsEmpty().Should().BeFalse();
                ProbeDataCollection.Instance.TryCreateProbeDataIfNotExists(otherProbeIndex, otherProbe.Id).IsEmpty().Should().BeFalse();

                updater.AcceptRemoved([RemoteConfigurationPath.FromPath($"employee/{RcmProducts.LiveDebugging}/logProbe_{probe.Id}/config")]);

                nativeRequests.RevertedProbeIds.Should().Equal(probe.Id);
                ProbeDataCollection.Instance.Get(methodIndex).Should().Be(default(ProbeData));
                ProbeDataCollection.Instance.Get(overloadIndex).Should().Be(default(ProbeData));
                ProbeDataCollection.Instance.Get(otherProbeIndex).ProbeId.Should().Be(otherProbe.Id);
                ProbeDataCollection.Instance.TryCreateProbeDataIfNotExists(methodIndex, probe.Id).IsEmpty().Should().BeTrue();

                updater.AcceptAdded(new ProbeConfiguration { LogProbes = [probe] });

                var probeData = ProbeDataCollection.Instance.TryCreateProbeDataIfNotExists(methodIndex, probe.Id);
                probeData.Processor.Should().BeSameAs(ProbeExpressionsProcessor.Instance.Get(probe.Id)).And.NotBeSameAs(removedProbeData.Processor);
                probeData.Sampler.Should().BeSameAs(ProbeRateLimiter.Instance.GerOrAddSampler(probe.Id), "a disposed sampler never refills its budget").And.NotBeSameAs(removedProbeData.Sampler);
            }
            finally
            {
                ProbeDataCollection.Instance.Remove(methodIndex);
                ProbeDataCollection.Instance.Remove(overloadIndex);
                ProbeDataCollection.Instance.Remove(otherProbeIndex);
            }
        }

        [Fact]
        public void RemoveProbesAndDispose_RevertsInstrumentedProbesAndIgnoresLaterUpdates()
        {
            var nativeRequests = new NativeInstrumentationRecorder();
            var debugger = CreateDebuggerWithInstalledProbes(CreateDebuggerSettings("true"), nativeRequests, out var installedProbeIds, out var updater);

            debugger.RemoveProbesAndDispose();

            debugger.IsDisposed.Should().BeTrue();
            nativeRequests.RevertedProbeIds.Should().BeEquivalentTo(installedProbeIds);

            // A probe update that arrives after the removal must not instrument anything
            updater.AcceptAdded(new ProbeConfiguration { LogProbes = [new LogProbe { Id = NewProbeId(), Language = "dotnet", Where = new Where { TypeName = "Samples.Target", MethodName = "Other" } }] });
            nativeRequests.InstrumentedProbeIds.Should().BeEquivalentTo(installedProbeIds);
        }

        [Fact]
        public void Shutdown_DoesNotRevertProbes()
        {
            var nativeRequests = new NativeInstrumentationRecorder();
            var debugger = CreateDebuggerWithInstalledProbes(CreateDebuggerSettings("true"), nativeRequests, out _, out _);
            var manager = CreateDebuggerManagerWithRunningDynamicInstrumentation(debugger);

            DebuggerManagerTests.InvokeShutdownTasks(manager);

            debugger.IsDisposed.Should().BeTrue();
            nativeRequests.RevertedProbeIds.Should().BeEmpty("reverting while the process exits would only add ReJIT work");
        }

        [Fact]
        public void DisableDuringShutdown_DoesNotRevertProbes()
        {
            var nativeRequests = new NativeInstrumentationRecorder();
            var debugger = CreateDebuggerWithInstalledProbes(CreateDebuggerSettings("true"), nativeRequests, out _, out _);
            var manager = CreateDebuggerManagerWithRunningDynamicInstrumentation(debugger);

            // A remote disable that runs after process exit has started
            GetField<TaskCompletionSource<bool>>(manager, "_processExit").TrySetResult(true);
            var disable = typeof(DebuggerManager).GetMethod("DisableDynamicInstrumentation", BindingFlags.Instance | BindingFlags.NonPublic);
            disable.Should().NotBeNull();
            disable!.Invoke(manager, [true]);

            debugger.IsDisposed.Should().BeTrue();
            manager.DynamicInstrumentation.Should().BeNull();
            nativeRequests.RevertedProbeIds.Should().BeEmpty();
        }

        private static DebuggerSettings CreateDebuggerSettings(string? envEnabled)
        {
            var source = new NameValueCollection
            {
                { ConfigurationKeys.Debugger.CodeOriginForSpansEnabled, "false" },
                { ConfigurationKeys.Debugger.SymbolDatabaseUploadEnabled, "false" },
            };

            if (envEnabled is not null)
            {
                source.Add(ConfigurationKeys.Debugger.DynamicInstrumentationEnabled, envEnabled);
            }

            return DebuggerSettings.FromSource(new NameValueConfigurationSource(source), NullConfigurationTelemetry.Instance);
        }

        private static DynamicInstrumentation CreateDebugger(DebuggerSettings settings, NativeInstrumentationRecorder nativeRequests, out ConfigurationUpdater updater, TracerSettings.SettingsManager? ownerSettings = null)
        {
            var globalRateLimiter = new GlobalRateLimiterMock();
            updater = ConfigurationUpdater.Create(static () => new("env", "version"), 0, globalRateLimiter);
            return new DynamicInstrumentation(
                settings,
                new DiscoveryServiceMock(),
                new RcmSubscriptionManagerMock(),
                new LineProbeResolverMock(new LineProbeResolveResult(LiveProbeResolveStatus.Bound)),
                new SnapshotUploaderMock(),
                new LogUploaderMock(),
                new UploaderMock(),
                ProbeStatusPoller.Create(DiagnosticsSink.Create(() => "service", settings), settings),
                updater,
                NoOpStatsd.Instance,
                globalRateLimiter,
                instrumentProbes: nativeRequests.Record,
                ownerSettings: ownerSettings);
        }

        private static DebuggerManager CreateDebuggerManagerWithRunningDynamicInstrumentation(DynamicInstrumentation debugger)
        {
            var manager = DebuggerManagerTests.CreateDebuggerManager();

            // Publish the instance the way DebuggerManager does once Dynamic Instrumentation has started.
            SetField(debugger, "_initializationState", 2);
            SetField(manager, "_dynamicInstrumentation", debugger);
            SetField(manager, "_diState", 2);
            manager.DynamicInstrumentation.Should().BeSameAs(debugger);
            return manager;
        }

        private static void SetField(object target, string fieldName, object value)
        {
            var field = target.GetType().GetField(fieldName, BindingFlags.Instance | BindingFlags.NonPublic);
            field.Should().NotBeNull();
            field!.SetValue(target, value);
        }

        private static T GetField<T>(object target, string fieldName)
        {
            var field = target.GetType().GetField(fieldName, BindingFlags.Instance | BindingFlags.NonPublic);
            field.Should().NotBeNull();
            return (T)field!.GetValue(target)!;
        }

        private string NewProbeId()
        {
            var probeId = Guid.NewGuid().ToString();
            _probeIds.Add(probeId);
            return probeId;
        }

        private DynamicInstrumentation CreateDebuggerWithInstalledProbes(DebuggerSettings settings, NativeInstrumentationRecorder nativeRequests, out string[] installedProbeIds, out ConfigurationUpdater updater)
        {
            var debugger = CreateDebugger(settings, nativeRequests, out updater);

            var methodProbe = new LogProbe { Id = NewProbeId(), Language = "dotnet", Where = new Where { TypeName = "Samples.Target", MethodName = "Method" }, CaptureSnapshot = true };
            var lineProbe = new LogProbe { Id = NewProbeId(), Language = "dotnet", Where = new Where { SourceFile = "Target.cs", Lines = ["25"] }, CaptureSnapshot = true };
            var spanProbe = new SpanProbe { Id = NewProbeId(), Language = "dotnet", Where = new Where { TypeName = "Samples.Target", MethodName = "Method" } };

            updater.AcceptAdded(new ProbeConfiguration { LogProbes = [methodProbe, lineProbe], SpanProbes = [spanProbe] });

            installedProbeIds = [methodProbe.Id, lineProbe.Id, spanProbe.Id];
            nativeRequests.InstrumentedProbeIds.Should().BeEquivalentTo(installedProbeIds);
            nativeRequests.RevertedProbeIds.Should().BeEmpty();
            ProbeExpressionsProcessor.Instance.Get(methodProbe.Id).Should().NotBeNull();
            ProbeExpressionsProcessor.Instance.Get(lineProbe.Id).Should().NotBeNull();
            return debugger;
        }
    }

    private sealed class NativeInstrumentationRecorder
    {
        internal List<string> InstrumentedProbeIds { get; } = [];

        internal List<string> RevertedProbeIds { get; } = [];

        internal void Record(NativeMethodProbeDefinition[] methodProbes, NativeLineProbeDefinition[] lineProbes, NativeSpanProbeDefinition[] spanProbes, NativeRemoveProbeRequest[] revertProbes)
        {
            InstrumentedProbeIds.AddRange(methodProbes.Select(p => p.ProbeId));
            InstrumentedProbeIds.AddRange(lineProbes.Select(p => p.ProbeId));
            InstrumentedProbeIds.AddRange(spanProbes.Select(p => p.ProbeId));
            RevertedProbeIds.AddRange(revertProbes.Select(p => p.ProbeId));
        }
    }

    private class DiscoveryServiceMock : IDiscoveryService
    {
        private Action<AgentConfiguration>? _pending;

        public AgentConfiguration? CurrentConfiguration { get; private set; }

        internal bool Called { get; private set; }

        internal bool DeferNotification { get; init; }

        public bool TryRunWithCurrentConfiguration(Func<AgentConfiguration, bool> apply)
            => CurrentConfiguration is { } configuration && apply(configuration);

        public void SubscribeToChanges(Action<AgentConfiguration> callback)
        {
            Called = true;
            if (DeferNotification)
            {
                _pending = callback;
                return;
            }

            Notify(callback);
        }

        public void RemoveSubscription(Action<AgentConfiguration> callback)
        {
            if (_pending == callback)
            {
                _pending = null;
            }
        }

        public void SetCurrentConfigStateHash(string configStateHash)
        {
        }

        public Task DisposeAsync() => Task.CompletedTask;

        internal void Publish()
        {
            var callback = _pending ?? throw new InvalidOperationException("Discovery was not deferred");
            _pending = null;
            Notify(callback);
        }

        private void Notify(Action<AgentConfiguration> callback)
        {
            callback(
                CurrentConfiguration ??= new AgentConfiguration(
                    configurationEndpoint: "configurationEndpoint",
                    debuggerEndpoint: "debuggerEndpoint",
                    debuggerV2Endpoint: "debuggerV2Endpoint",
                    diagnosticsEndpoint: "diagnosticsEndpoint",
                    symbolDbEndpoint: "symbolDbEndpoint",
                    agentVersion: "agentVersion",
                    statsEndpoint: "traceStatsEndpoint",
                    dataStreamsMonitoringEndpoint: "dataStreamsMonitoringEndpoint",
                    eventPlatformProxyEndpoint: "eventPlatformProxyEndpoint",
                    telemetryProxyEndpoint: "telemetryProxyEndpoint",
                    tracerFlareEndpoint: "tracerFlareEndpoint",
                    containerTagsHash: "containerTagsHash",
                    clientDropP0: false,
                    spanMetaStructs: true,
                    spanEvents: true));
        }
    }

    private class DiscoveryServiceFailsOnceMock : IDiscoveryService
    {
        public AgentConfiguration? CurrentConfiguration { get; private set; }

        internal int SubscribeCount { get; private set; }

        public bool TryRunWithCurrentConfiguration(Func<AgentConfiguration, bool> apply)
            => CurrentConfiguration is { } configuration && apply(configuration);

        public void SubscribeToChanges(Action<AgentConfiguration> callback)
        {
            SubscribeCount++;
            if (SubscribeCount == 1)
            {
                throw new InvalidOperationException("Simulated discovery subscription failure");
            }

            callback(
                CurrentConfiguration ??= new AgentConfiguration(
                    configurationEndpoint: "configurationEndpoint",
                    debuggerEndpoint: "debuggerEndpoint",
                    debuggerV2Endpoint: "debuggerV2Endpoint",
                    diagnosticsEndpoint: "diagnosticsEndpoint",
                    symbolDbEndpoint: "symbolDbEndpoint",
                    agentVersion: "agentVersion",
                    statsEndpoint: "traceStatsEndpoint",
                    dataStreamsMonitoringEndpoint: "dataStreamsMonitoringEndpoint",
                    eventPlatformProxyEndpoint: "eventPlatformProxyEndpoint",
                    telemetryProxyEndpoint: "telemetryProxyEndpoint",
                    tracerFlareEndpoint: "tracerFlareEndpoint",
                    containerTagsHash: "containerTagsHash",
                    clientDropP0: false,
                    spanMetaStructs: true,
                    spanEvents: true));
        }

        public void RemoveSubscription(Action<AgentConfiguration> callback)
        {
        }

        public void SetCurrentConfigStateHash(string configStateHash)
        {
        }

        public Task DisposeAsync() => Task.CompletedTask;
    }

    private class DiscoveryServiceWithoutRcmMock : IDiscoveryService
    {
        public AgentConfiguration? CurrentConfiguration { get; private set; }

        internal bool Called { get; private set; }

        public bool TryRunWithCurrentConfiguration(Func<AgentConfiguration, bool> apply)
            => CurrentConfiguration is { } configuration && apply(configuration);

        public void SubscribeToChanges(Action<AgentConfiguration> callback)
        {
            Called = true;
            callback(
                CurrentConfiguration ??= new AgentConfiguration(
                    configurationEndpoint: null,
                    debuggerEndpoint: "debuggerEndpoint",
                    debuggerV2Endpoint: "debuggerV2Endpoint",
                    diagnosticsEndpoint: "diagnosticsEndpoint",
                    symbolDbEndpoint: "symbolDbEndpoint",
                    agentVersion: "agentVersion",
                    statsEndpoint: "traceStatsEndpoint",
                    dataStreamsMonitoringEndpoint: "dataStreamsMonitoringEndpoint",
                    eventPlatformProxyEndpoint: "eventPlatformProxyEndpoint",
                    telemetryProxyEndpoint: "telemetryProxyEndpoint",
                    tracerFlareEndpoint: "tracerFlareEndpoint",
                    containerTagsHash: "containerTagsHash",
                    clientDropP0: false,
                    spanMetaStructs: true,
                    spanEvents: true));
        }

        public void RemoveSubscription(Action<AgentConfiguration> callback)
        {
        }

        public void SetCurrentConfigStateHash(string configStateHash)
        {
        }

        public Task DisposeAsync() => Task.CompletedTask;
    }

    private class RcmSubscriptionManagerMock : IRcmSubscriptionManager
    {
        public bool HasAnySubscription { get; }

        public ICollection<string> ProductKeys { get; } = new List<string>();

        public ISubscription? LastSubscription { get; private set; }

        public void SubscribeToChanges(ISubscription subscription)
        {
            LastSubscription = subscription;
            foreach (var productKey in subscription.ProductKeys)
            {
                ProductKeys.Add(productKey);
            }
        }

        public void Replace(ISubscription oldSubscription, ISubscription newSubscription)
        {
            foreach (var productKey in oldSubscription.ProductKeys)
            {
                ProductKeys.Remove(productKey);
            }

            foreach (var productKey in newSubscription.ProductKeys)
            {
                ProductKeys.Add(productKey);
            }
        }

        public void Unsubscribe(ISubscription subscription)
        {
            LastSubscription = subscription;
            foreach (var productKey in subscription.ProductKeys)
            {
                ProductKeys.Remove(productKey);
            }
        }

        public void SetCapability(BigInteger index, bool available)
        {
            throw new NotImplementedException();
        }

        public ManagedRcmPoll CreateManagedPoller() => static (_, _, _, _) => throw new NotImplementedException();
    }

    private class LineProbeResolverMock : ILineProbeResolver
    {
        private readonly LineProbeResolveResult _result;

        public LineProbeResolverMock()
            : this(new LineProbeResolveResult(LiveProbeResolveStatus.Error, LineProbeResolveReason.MissingPdb, "PDB not available in unit test"))
        {
        }

        public LineProbeResolverMock(LineProbeResolveResult result)
        {
            _result = result;
        }

        internal bool Called { get; private set; }

        internal int CallCount { get; private set; }

        internal LineProbeResolveResult? NextResult { get; set; }

        public LineProbeResolveResult TryResolveLineProbe(ProbeDefinition probe, out LineProbeResolver.BoundLineProbeLocation? location, LineProbeDiagnosticLevel diagnosticLevel = LineProbeDiagnosticLevel.Full)
        {
            Called = true;
            CallCount++;
            var result = NextResult ?? _result;
            if (result.Status == LiveProbeResolveStatus.Bound)
            {
                location = new LineProbeResolver.BoundLineProbeLocation(probe, Guid.NewGuid(), methodToken: 1, bytecodeOffset: 0, lineNumber: 25);
                return result;
            }

            location = null;
            return result;
        }
    }

    private class UploaderMock : IDebuggerUploader
    {
        internal bool Called { get; private set; }

        internal int DisposeCallCount { get; private set; }

        public Task StartFlushingAsync()
        {
            Called = true;
            return Task.CompletedTask;
        }

        public void Dispose()
        {
            DisposeCallCount++;
        }
    }

    private class SnapshotUploaderMock : UploaderMock, ISnapshotUploader
    {
        public uint IncompleteReasons { get; private set; }

        public void Add(string probeId, string snapshot, uint incompleteReasons)
        {
            IncompleteReasons = incompleteReasons;
        }
    }

    private class LogUploaderMock : UploaderMock, ISnapshotUploader
    {
        public uint IncompleteReasons { get; private set; }

        public void Add(string probeId, string snapshot, uint incompleteReasons)
        {
            IncompleteReasons = incompleteReasons;
        }
    }

    private class ProbeStatusPollerMock : IProbeStatusPoller
    {
        private readonly List<FetchProbeStatus> _updatedProbeStatuses = new();

        internal bool Called { get; private set; }

        internal IReadOnlyList<FetchProbeStatus> UpdatedProbeStatuses => _updatedProbeStatuses;

        public void StartPolling()
        {
            Called = true;
        }

        public void AddProbes(FetchProbeStatus[] newProbes)
        {
            Called = true;
        }

        public void RemoveProbes(string[] removeProbes)
        {
            Called = true;
        }

        public void UpdateProbes(string[] probeIds, FetchProbeStatus[] newProbeStatuses)
        {
            Called = true;
            _updatedProbeStatuses.AddRange(newProbeStatuses);
        }

        public void UpdateProbe(string probeId, FetchProbeStatus newProbeStatus)
        {
            Called = true;
            _updatedProbeStatuses.Add(newProbeStatus);
        }

        public string[] GetBoundedProbes()
        {
            Called = true;
            return [];
        }

        public void Dispose()
        {
        }
    }

    private class GlobalRateLimiterMock : IDebuggerGlobalRateLimiter
    {
        internal int InitializeCallCount { get; private set; }

        internal int DisposeCallCount { get; private set; }

        internal int ResetRateCallCount { get; private set; }

        internal int SetRateCallCount { get; private set; }

        public bool ShouldSampleSnapshot(string probeId) => true;

        public void CountSnapshot()
        {
        }

        public void Initialize()
        {
            InitializeCallCount++;
        }

        public void SetRate(double? samplesPerSecond)
        {
            SetRateCallCount++;
        }

        public void ResetRate()
        {
            ResetRateCallCount++;
        }

        public void ResetCounters()
        {
            SetRateCallCount = 0;
            ResetRateCallCount = 0;
        }

        public void Dispose()
        {
            DisposeCallCount++;
        }
    }

    // Counts how many times the real MemoryPressureMonitor sampled memory, so tests can verify the
    // monitor is driven only through the dedicated hook and is disposed by DynamicInstrumentation.
    private sealed class CountingMemorySource
    {
        private int _sampleCount;

        public int SampleCount => Volatile.Read(ref _sampleCount);

        public bool TryGetMemoryUsageRatio(out double ratio)
        {
            Interlocked.Increment(ref _sampleCount);
            ratio = 0.1;
            return true;
        }

        public bool TryGetGen2CollectionCount(out int count)
        {
            count = 0;
            return true;
        }
    }
}
