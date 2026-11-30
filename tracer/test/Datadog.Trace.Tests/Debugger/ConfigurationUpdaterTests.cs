// <copyright file="ConfigurationUpdaterTests.cs" company="Datadog">
// Unless explicitly stated otherwise all files in this repository are licensed under the Apache 2 License.
// This product includes software developed at Datadog (https://www.datadoghq.com/). Copyright 2017 Datadog, Inc.
// </copyright>

#nullable enable

using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using Datadog.Trace.Configuration;
using Datadog.Trace.Configuration.ConfigurationSources;
using Datadog.Trace.Configuration.Telemetry;
using Datadog.Trace.Debugger.Configurations;
using Datadog.Trace.Debugger.Configurations.Models;
using Datadog.Trace.Debugger.RateLimiting;
using Datadog.Trace.RemoteConfigurationManagement;
using Datadog.Trace.RemoteConfigurationManagement.Protocol;
using FluentAssertions;
using Xunit;
using DebuggerSampling = Datadog.Trace.Debugger.Configurations.Models.Sampling;

namespace Datadog.Trace.Tests.Debugger;

public class ConfigurationUpdaterTests
{
    [Fact]
    public void MergeProbes_FileAndRcm_UnionOfIds()
    {
        var fileProbes = new ProbeConfiguration
        {
            LogProbes = [CreateLogProbe("file-probe-1")]
        };

        var rcmProbes = new ProbeConfiguration
        {
            LogProbes = [CreateLogProbe("rcm-probe-1")]
        };

        var merged = ProbeConfigurationUtils.Merge(fileProbes, rcmProbes);

        merged.LogProbes.Select(p => p.Id).Should().BeEquivalentTo("file-probe-1", "rcm-probe-1");
    }

    [Fact]
    public void MergeProbes_DuplicateIds_RcmWins()
    {
        var fileProbes = new ProbeConfiguration
        {
            LogProbes = [CreateLogProbe("shared-id", "From file", sourceFile: "file.cs")]
        };

        var rcmProbes = new ProbeConfiguration
        {
            LogProbes = [CreateLogProbe("shared-id", "From RCM", sourceFile: "rcm.cs")]
        };

        var merged = ProbeConfigurationUtils.Merge(fileProbes, rcmProbes);

        merged.LogProbes.Should().ContainSingle();
        merged.LogProbes[0].Template.Should().Be("From RCM");
        merged.LogProbes[0].Where.SourceFile.Should().Be("rcm.cs");
    }

    [Fact]
    public void AcceptFile_FiltersByLanguageAndMaxProbeCount()
    {
        var updater = CreateUpdater(maxProbesPerType: 1, out var addedProbes, out _);

        var result = updater.AcceptFile(
            new ProbeConfiguration
            {
                LogProbes =
                [
                    CreateLogProbe("dotnet-probe-1"),
                    CreateLogProbe("dotnet-probe-2"),
                    CreateLogProbe("java-probe", language: "java"),
                ]
            });

        result.Select(r => r.Id).Should().Equal("dotnet-probe-1");
        addedProbes.Should().ContainSingle();
        addedProbes[0].Select(p => p.Id).Should().Equal("dotnet-probe-1");
        GetCurrentConfiguration(updater).LogProbes.Select(p => p.Id).Should().Equal("dotnet-probe-1");
    }

    [Fact]
    public void AcceptAdded_RcmProbeOverridesFileProbeWithSameId()
    {
        var updater = CreateUpdater(out var addedProbes, out var removedProbeIds);
        updater.AcceptFile(
            new ProbeConfiguration
            {
                LogProbes = [CreateLogProbe("shared-id", "From file", sourceFile: "file.cs")]
            });
        addedProbes.Clear();

        var result = updater.AcceptAdded(
            new ProbeConfiguration
            {
                LogProbes = [CreateLogProbe("shared-id", "From RCM", sourceFile: "rcm.cs")]
            });

        result.Select(r => r.Id).Should().Equal("shared-id");
        addedProbes.Should().ContainSingle();
        var addedProbe = addedProbes[0].Should().ContainSingle().Which.Should().BeOfType<LogProbe>().Which;
        addedProbe.Template.Should().Be("From RCM");
        addedProbe.Where.SourceFile.Should().Be("rcm.cs");
        removedProbeIds.Should().BeEmpty();
        GetCurrentConfiguration(updater).LogProbes.Should().ContainSingle().Which.Template.Should().Be("From RCM");
    }

    [Fact]
    public void AcceptAdded_RetiresProbeMissingFromEffectiveConfiguration()
    {
        var updater = CreateUpdater(out var addedProbes, out var removedProbeIds);
        var probe = CreateLogProbe("retiring-probe");
        var retained = CreateLogProbe("retained-probe");
        var installed = updater.AcceptAdded(new ProbeConfiguration { LogProbes = [probe, retained] });
        installed.Select(result => result.Id).Should().Equal(probe.Id, retained.Id);

        var updatedProbe = CreateLogProbe(probe.Id);
        updatedProbe.Tags = ["env:other"];
        var update = new ProbeConfiguration { LogProbes = [updatedProbe] };

        updater.AcceptAdded(update);
        removedProbeIds.Should().Equal(probe.Id);

        updater.AcceptAdded(update);
        removedProbeIds.Should().Equal(probe.Id);
        addedProbes.Should().ContainSingle();
    }

    [Theory]
    [InlineData("unqualified")]
    [InlineData("env:other")]
    [InlineData("version:other")]
    public void AcceptAdded_RejectedProbeDoesNotBlockSibling(string rejectedTag)
    {
        var updater = CreateUpdater(out _, out var removedProbeIds);
        var installed = CreateLogProbe("installed");
        updater.AcceptAdded(new ProbeConfiguration { LogProbes = [installed] });

        var rejected = CreateLogProbe(installed.Id);
        rejected.Tags = ["env:env", "version:version", rejectedTag];
        var sibling = CreateLogProbe("sibling");
        sibling.Tags = ["env:env", "env:env", "version:version", "team:first", "team:second"];

        var result = updater.AcceptAdded(new ProbeConfiguration { LogProbes = [rejected, sibling] });

        removedProbeIds.Should().Equal(installed.Id);
        result.Select(probe => probe.Id).Should().Equal(sibling.Id);
    }

    [Theory]
    [CombinatorialData]
    public void ReconciliationUsesTheOwningTracersCurrentProbeTarget(bool explicitRemoval)
    {
        var settings = new TracerSettings(new DictionaryConfigurationSource(
            new Dictionary<string, string> { ["DD_ENV"] = "startup", ["DD_VERSION"] = "1" })).Manager;
        var updater = ConfigurationUpdater.Create(
            () =>
            {
                var target = settings.CurrentMutableSettings;
                return new(target.Environment, target.ServiceVersion);
            },
            maxProbesPerType: 0);
        var added = new List<string>();
        var removed = new List<string>();
        updater.SetProbeInstrumentationHandlers(
            probes =>
            {
                added.AddRange(probes.Select(probe => probe.Id));
                return [];
            },
            removed.AddRange);
        var startupProbe = CreateLogProbe("startup-probe");
        startupProbe.Tags = ["env:startup", "version:1"];
        var updatedProbe = CreateLogProbe("updated-probe");
        updatedProbe.Tags = ["env:updated", "version:2"];
        var configuration = new ProbeConfiguration { LogProbes = [startupProbe, updatedProbe] };

        updater.AcceptFile(configuration);
        added.Should().Equal(startupProbe.Id);

        var manual = new ManualInstrumentationConfigurationSource(
            new Dictionary<string, object?> { ["DD_ENV"] = "updated", ["DD_VERSION"] = "2" }, useDefaultSources: true);
        settings.UpdateManualConfigurationSettings(manual, new ConfigurationTelemetry()).Should().BeTrue();
        if (explicitRemoval)
        {
            updater.AcceptRemoved([CreateRcmPath(DefinitionPaths.LogProbe, startupProbe.Id)]);
        }
        else
        {
            updater.AcceptFile(configuration);
        }

        added.Should().Equal(startupProbe.Id, updatedProbe.Id);
        removed.Should().Equal(startupProbe.Id);
    }

    [Fact]
    public void AcceptRemoved_RemovesRcmProbeAndSuppressesFileProbeWithSameId()
    {
        var updater = CreateUpdater(out _, out var removedProbeIds);
        var fileConfiguration = new ProbeConfiguration
        {
            LogProbes = [CreateLogProbe("shared-id", "From file", sourceFile: "file.cs")]
        };

        updater.AcceptFile(fileConfiguration);
        updater.AcceptAdded(
            new ProbeConfiguration
            {
                LogProbes = [CreateLogProbe("shared-id", "From RCM", sourceFile: "rcm.cs")]
            });

        updater.AcceptRemoved([CreateRcmPath(DefinitionPaths.LogProbe, "shared-id")]);
        updater.AcceptFile(fileConfiguration);

        removedProbeIds.Should().Equal("shared-id");
        GetCurrentConfiguration(updater).LogProbes.Should().BeEmpty();
    }

    [Fact]
    public void AcceptAdded_AfterRemovalClearsFileProbeSuppression()
    {
        var updater = CreateUpdater(out _, out _);
        var fileConfiguration = new ProbeConfiguration
        {
            LogProbes = [CreateLogProbe("shared-id", "From file", sourceFile: "file.cs")]
        };

        updater.AcceptFile(fileConfiguration);
        updater.AcceptAdded(
            new ProbeConfiguration
            {
                LogProbes = [CreateLogProbe("shared-id", "From RCM", sourceFile: "rcm.cs")]
            });
        updater.AcceptRemoved([CreateRcmPath(DefinitionPaths.LogProbe, "shared-id")]);

        updater.AcceptAdded(
            new ProbeConfiguration
            {
                LogProbes = [CreateLogProbe("shared-id", "From RCM again", sourceFile: "rcm.cs")]
            });

        GetCurrentConfiguration(updater).LogProbes.Should().ContainSingle().Which.Template.Should().Be("From RCM again");
    }

    [Fact]
    public void AcceptAdded_ServiceConfigurationOnly_UpdatesGlobalRateLimiter()
    {
        var globalRateLimiter = new GlobalRateLimiterMock();
        var updater = ConfigurationUpdater.Create(static () => new("env", "version"), 0, globalRateLimiter);

        updater.AcceptAdded(
            new ProbeConfiguration
            {
                ServiceConfiguration = new ServiceConfiguration
                {
                    Sampling = new DebuggerSampling { SnapshotsPerSecond = 42 }
                }
            });

        globalRateLimiter.SetRateCallCount.Should().Be(1);
        globalRateLimiter.LastRate.Should().Be(42);
    }

    [Fact]
    public void AcceptAdded_ServiceConfigurationAndProbe_UpdatesGlobalRateLimiterBeforeAddingProbe()
    {
        var globalRateLimiter = new GlobalRateLimiterMock();
        var updater = ConfigurationUpdater.Create(static () => new("env", "version"), 0, globalRateLimiter);
        double? rateWhenAddingProbe = null;
        updater.SetProbeInstrumentationHandlers(
            probes =>
            {
                rateWhenAddingProbe = globalRateLimiter.LastRate;
                return probes.Select(probe => new ConfigurationUpdater.UpdateResult(probe.Id, null)).ToList();
            },
            _ => { });

        updater.AcceptAdded(
            new ProbeConfiguration
            {
                ServiceConfiguration = new ServiceConfiguration
                {
                    Sampling = new DebuggerSampling { SnapshotsPerSecond = 42 }
                },
                LogProbes = [CreateLogProbe("log-probe")]
            });

        globalRateLimiter.SetRateCallCount.Should().Be(1);
        rateWhenAddingProbe.Should().Be(42);
    }

    [Fact]
    public void AcceptAdded_ProbeOnlyChange_DoesNotResetGlobalRateLimiter()
    {
        var globalRateLimiter = new GlobalRateLimiterMock();
        var updater = ConfigurationUpdater.Create(static () => new("env", "version"), 0, globalRateLimiter);
        updater.AcceptAdded(
            new ProbeConfiguration
            {
                ServiceConfiguration = new ServiceConfiguration
                {
                    Sampling = new DebuggerSampling { SnapshotsPerSecond = 42 }
                }
            });
        globalRateLimiter.ResetCounters();

        updater.AcceptAdded(
            new ProbeConfiguration
            {
                ServiceConfiguration = new ServiceConfiguration
                {
                    Sampling = new DebuggerSampling { SnapshotsPerSecond = 42 }
                },
                LogProbes = [CreateLogProbe("log-probe")]
            });

        globalRateLimiter.SetRateCallCount.Should().Be(0);
        globalRateLimiter.ResetRateCallCount.Should().Be(0);
    }

    [Fact]
    public void AcceptRemoved_ServiceConfiguration_ResetsGlobalRateLimiterToDefaultRate()
    {
        var globalRateLimiter = new GlobalRateLimiterMock();
        var updater = ConfigurationUpdater.Create(static () => new("env", "version"), 0, globalRateLimiter);
        updater.AcceptAdded(
            new ProbeConfiguration
            {
                ServiceConfiguration = new ServiceConfiguration
                {
                    Sampling = new DebuggerSampling { SnapshotsPerSecond = 42 }
                }
            });
        globalRateLimiter.ResetCounters();

        updater.AcceptRemoved([RemoteConfigurationPath.FromPath("datadog/123/LIVE_DEBUGGING/serviceConfig_/config")]);

        globalRateLimiter.SetRateCallCount.Should().Be(1);
        globalRateLimiter.LastRate.Should().BeNull();
    }

    private static ConfigurationUpdater CreateUpdater(
        out List<IReadOnlyList<ProbeDefinition>> addedProbes,
        out List<string> removedProbeIds)
    {
        return CreateUpdater(maxProbesPerType: 0, out addedProbes, out removedProbeIds);
    }

    private static ConfigurationUpdater CreateUpdater(
        int maxProbesPerType,
        out List<IReadOnlyList<ProbeDefinition>> addedProbes,
        out List<string> removedProbeIds)
    {
        addedProbes = [];
        removedProbeIds = [];

        var addedProbesCapture = addedProbes;
        var removedProbeIdsCapture = removedProbeIds;
        var updater = ConfigurationUpdater.Create(static () => new("env", "version"), maxProbesPerType);
        updater.SetProbeInstrumentationHandlers(
            probes =>
            {
                addedProbesCapture.Add(probes);
                return probes.Select(probe => new ConfigurationUpdater.UpdateResult(probe.Id, null)).ToList();
            },
            probeIds => removedProbeIdsCapture.AddRange(probeIds));

        return updater;
    }

    private static LogProbe CreateLogProbe(string id, string? template = null, string sourceFile = "file.cs", string language = "dotnet")
    {
        return new LogProbe
        {
            Id = id,
            Language = language,
            Template = template ?? id,
            Where = new Where { SourceFile = sourceFile, Lines = ["10"] },
        };
    }

    private static RemoteConfigurationPath CreateRcmPath(string probePrefix, string probeId)
    {
        return RemoteConfigurationPath.FromPath($"employee/{RcmProducts.LiveDebugging}/{probePrefix}{probeId}/config");
    }

    private static ProbeConfiguration GetCurrentConfiguration(ConfigurationUpdater updater)
    {
        var field = typeof(ConfigurationUpdater).GetField("_currentConfiguration", BindingFlags.Instance | BindingFlags.NonPublic);
        field.Should().NotBeNull();
        return (ProbeConfiguration)field!.GetValue(updater)!;
    }

    private sealed class GlobalRateLimiterMock : IDebuggerGlobalRateLimiter
    {
        public double? LastRate { get; private set; }

        public int SetRateCallCount { get; private set; }

        public int ResetRateCallCount { get; private set; }

        public bool ShouldSampleSnapshot(string probeId) => true;

        public void CountSnapshot()
        {
        }

        public void Initialize()
        {
        }

        public void SetRate(double? samplesPerSecond)
        {
            SetRateCallCount++;
            LastRate = samplesPerSecond;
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
        }
    }
}
