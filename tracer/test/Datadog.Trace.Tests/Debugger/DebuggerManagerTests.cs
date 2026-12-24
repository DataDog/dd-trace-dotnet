// <copyright file="DebuggerManagerTests.cs" company="Datadog">
// Unless explicitly stated otherwise all files in this repository are licensed under the Apache 2 License.
// This product includes software developed at Datadog (https://www.datadoghq.com/). Copyright 2017 Datadog, Inc.
// </copyright>

#nullable enable

using System;
using System.Collections.Specialized;
using System.Reflection;
using System.Threading;
using System.Threading.Tasks;
using Datadog.Trace.Configuration;
using Datadog.Trace.Configuration.Telemetry;
using Datadog.Trace.Debugger;
using Datadog.Trace.Debugger.Configurations;
using Datadog.Trace.Debugger.ExceptionAutoInstrumentation;
using Datadog.Trace.Debugger.Sink;
using Datadog.Trace.Debugger.Snapshots;
using FluentAssertions;
using Xunit;

namespace Datadog.Trace.Tests.Debugger
{
    [Collection(nameof(RedactionTests))]
    public class DebuggerManagerTests
    {
        [Fact]
        public void DisableSymbolUploaderDisposesUploaderSoItCanBeReenabled()
        {
            var manager = CreateDebuggerManager();
            var uploader = new DebuggerUploaderMock();
            SetSymbolsUploader(manager, uploader);

            InvokeDisableSymbolUploader(manager);

            uploader.Disposed.Should().BeTrue();
            manager.SymbolsUploader.Should().BeNull();
        }

        [Theory]
        [InlineData(true)]
        [InlineData(false)]
        public async Task InitializationFailureDoesNotPublishExceptionReplayOrAllowRemoteReenablement(bool enabledLocally)
        {
            // Agentless uploads without an API key fail Exception Replay initialization.
            var exceptionReplayConfig = new NameValueCollection { { ConfigurationKeys.Debugger.ExceptionReplayAgentlessEnabled, "true" } };
            if (enabledLocally)
            {
                exceptionReplayConfig.Add(ConfigurationKeys.Debugger.ExceptionReplayEnabled, "true");
            }

            var manager = CreateDebuggerManager(
                new ExceptionReplaySettings(new NameValueConfigurationSource(exceptionReplayConfig), NullConfigurationTelemetry.Instance));
            var tracerSettings = TracerSettings.Create(new()
            {
                { ConfigurationKeys.Rcm.RemoteConfigurationEnabled, "true" },
            });
            var debuggerSettings = new DebuggerSettings(
                new NameValueConfigurationSource(new()
                {
                    { ConfigurationKeys.Debugger.DynamicInstrumentationEnabled, "false" },
                    { ConfigurationKeys.Debugger.CodeOriginForSpansEnabled, "false" },
                    { ConfigurationKeys.Debugger.SymbolDatabaseUploadEnabled, "false" },
                }),
                NullConfigurationTelemetry.Instance);

            manager.ExceptionReplaySettings.CanBeEnabled.Should().BeTrue();

            try
            {
                manager.SetExceptionReplayState(
                    debuggerSettings with
                    {
                        DynamicSettings = new ImmutableDynamicDebuggerSettings { ExceptionReplayEnabled = enabledLocally ? null : true },
                    });

                // A failed instance must never be published, even if no remote-config update follows.
                manager.ExceptionReplay.Should().BeNull();
                manager.HasActiveDynamicDebuggerProduct.Should().BeFalse();
                manager.ExceptionReplaySettings.CanBeEnabled.Should().BeFalse();

                // Cover an enable request immediately after failure and another after an explicit disable.
                foreach (var enabled in new[] { true, false, true })
                {
                    await manager.UpdateConfiguration(
                        tracerSettings,
                        debuggerSettings with
                        {
                            DynamicSettings = new ImmutableDynamicDebuggerSettings { ExceptionReplayEnabled = enabled },
                        });

                    manager.ExceptionReplay.Should().BeNull();
                    manager.HasActiveDynamicDebuggerProduct.Should().BeFalse();
                    manager.ExceptionReplaySettings.CanBeEnabled.Should().BeFalse();
                }
            }
            finally
            {
                InvokeShutdownTasks(manager);
                Redaction.Instance.ResetInstance();
            }
        }

        [Fact]
        public async Task UpdateConfigurationWithRemoteConfigurationAvailableDoesNotInitializeSymbolUploaderBeforeSymDbSignal()
        {
            var manager = CreateDebuggerManager();
            var tracerSettings = TracerSettings.Create(new()
            {
                { ConfigurationKeys.Rcm.RemoteConfigurationEnabled, "true" },
            });
            var debuggerSettings = new DebuggerSettings(
                new NameValueConfigurationSource(new()
                {
                    { ConfigurationKeys.Debugger.DynamicInstrumentationEnabled, "false" },
                    { ConfigurationKeys.Debugger.CodeOriginForSpansEnabled, "false" },
                    { ConfigurationKeys.Debugger.SymbolDatabaseUploadEnabled, "true" },
                }),
                NullConfigurationTelemetry.Instance);

            tracerSettings.IsRemoteConfigurationAvailable.Should().BeTrue();

            try
            {
                await manager.UpdateConfiguration(tracerSettings, debuggerSettings);

                manager.SymbolsUploader.Should().BeNull();
            }
            finally
            {
                InvokeShutdownTasks(manager);
            }
        }

        [Fact]
        public async Task UpdateConfigurationDoesNotStartCodeOriginWhenTheNativeTracerVersionDiffers()
        {
            // Code Origin is on by default, so it starts unless the version check stops the update.
            var manager = CreateDebuggerManager(nativeTracerVersion: "None");

            try
            {
                await manager.UpdateConfiguration(TracerSettings.Create(new()));

                manager.CodeOrigin.Should().BeNull();
            }
            finally
            {
                InvokeShutdownTasks(manager);
            }
        }

        [Fact]
        public void SymDbRemoteConfigurationEnableReturnsEarlyWhenUploaderAlreadyExists()
        {
            var manager = CreateDebuggerManager();
            var uploader = new DebuggerUploaderMock();
            SetSymbolsUploader(manager, uploader);
            var tracerSettings = TracerSettings.Create(new()
            {
                { ConfigurationKeys.Rcm.RemoteConfigurationEnabled, "true" },
            });
            var debuggerSettings = new DebuggerSettings(
                new NameValueConfigurationSource(new()
                {
                    { ConfigurationKeys.Debugger.SymbolDatabaseUploadEnabled, "true" },
                }),
                NullConfigurationTelemetry.Instance);

            try
            {
                InvokeOnSymbolDatabaseRemoteConfiguration(manager, tracerSettings, debuggerSettings, uploadSymbols: true);

                manager.SymbolsUploader.Should().BeSameAs(uploader);
                uploader.Started.Should().BeFalse();

                InvokeDisableSymbolUploader(manager);

                uploader.Disposed.Should().BeTrue();
                manager.SymbolsUploader.Should().BeNull();
            }
            finally
            {
                InvokeShutdownTasks(manager);
            }
        }

        [Fact]
        public void SymbolUploaderStartFailureClearsOnlyFailedUploader()
        {
            var manager = CreateDebuggerManager();
            var failedUploader = new DebuggerUploaderMock();
            var replacementUploader = new DebuggerUploaderMock();
            SetSymbolsUploader(manager, failedUploader);

            InvokeHandleSymbolUploaderStartFailure(manager, failedUploader);

            failedUploader.Disposed.Should().BeTrue();
            manager.SymbolsUploader.Should().BeNull();

            SetSymbolsUploader(manager, replacementUploader);
            InvokeHandleSymbolUploaderStartFailure(manager, failedUploader);

            replacementUploader.Disposed.Should().BeFalse();
            manager.SymbolsUploader.Should().BeSameAs(replacementUploader);
        }

        [Fact]
        public void EnsureSnapshotPipelineConfiguredConfiguresRedactionOnce()
        {
            Redaction.Instance.ResetInstance();
            var manager = CreateDebuggerManager();
            var firstSettings = CreateDebuggerSettings(redactedIdentifier: "reviewconfigone");
            var secondSettings = CreateDebuggerSettings(redactedIdentifier: "reviewconfigtwo");

            try
            {
                InvokeEnsureSnapshotPipelineConfigured(manager, firstSettings);
                InvokeEnsureSnapshotPipelineConfigured(manager, secondSettings);

                GetSnapshotPipelineConfigured(manager).Should().Be(1);
                Redaction.Instance.IsRedactedKeyword("reviewconfigone").Should().BeTrue();
                Redaction.Instance.IsRedactedKeyword("reviewconfigtwo").Should().BeFalse();
            }
            finally
            {
                Redaction.Instance.ResetInstance();
            }
        }

        [Fact]
        public void EnsureSnapshotPipelineConfiguredCanRetryAfterFailure()
        {
            Redaction.Instance.ResetInstance();
            var manager = CreateDebuggerManager();
            var settings = CreateDebuggerSettings(redactedIdentifier: "reviewretrytoken");

            try
            {
                var act = () => InvokeEnsureSnapshotPipelineConfigured(manager, null!);

                act.Should().Throw<TargetInvocationException>();
                GetSnapshotPipelineConfigured(manager).Should().Be(0);

                InvokeEnsureSnapshotPipelineConfigured(manager, settings);

                GetSnapshotPipelineConfigured(manager).Should().Be(1);
                Redaction.Instance.IsRedactedKeyword("reviewretrytoken").Should().BeTrue();
            }
            finally
            {
                Redaction.Instance.ResetInstance();
            }
        }

        [Fact]
        public void EnsureSnapshotPipelineConfiguredWaitsForInProgressConfiguration()
        {
            Redaction.Instance.ResetInstance();
            var manager = CreateDebuggerManager();
            var settings = CreateDebuggerSettings(redactedIdentifier: "reviewblockedtoken");
            var syncLock = GetSyncLock(manager);
            using var blocked = new ManualResetEventSlim();
            Exception? threadException = null;

            Monitor.Enter(syncLock);
            try
            {
                var configureThread = new Thread(
                    () =>
                    {
                        try
                        {
                            blocked.Set();
                            InvokeEnsureSnapshotPipelineConfigured(manager, settings);
                        }
                        catch (Exception ex)
                        {
                            threadException = ex;
                        }
                    });
                configureThread.Start();

                blocked.Wait(TimeSpan.FromSeconds(5)).Should().BeTrue();
                configureThread.IsAlive.Should().BeTrue();
                GetSnapshotPipelineConfigured(manager).Should().Be(0);

                Monitor.Exit(syncLock);
                syncLock = null;

                configureThread.Join(TimeSpan.FromSeconds(5)).Should().BeTrue();
                threadException.Should().BeNull();

                GetSnapshotPipelineConfigured(manager).Should().Be(1);
                Redaction.Instance.IsRedactedKeyword("reviewblockedtoken").Should().BeTrue();
            }
            finally
            {
                if (syncLock is not null)
                {
                    Monitor.Exit(syncLock);
                }

                Redaction.Instance.ResetInstance();
            }
        }

        internal static DebuggerManager CreateDebuggerManager(ExceptionReplaySettings? exceptionReplaySettings = null, string nativeTracerVersion = TracerConstants.SemanticVersion)
        {
            var constructor = typeof(DebuggerManager).GetConstructor(
                BindingFlags.Instance | BindingFlags.NonPublic,
                binder: null,
                [typeof(DebuggerSettings), typeof(ExceptionReplaySettings), typeof(string)],
                modifiers: null);
            constructor.Should().NotBeNull();

            var debuggerSettings = new DebuggerSettings(NullConfigurationSource.Instance, NullConfigurationTelemetry.Instance);
            exceptionReplaySettings ??= new ExceptionReplaySettings(NullConfigurationSource.Instance, NullConfigurationTelemetry.Instance);
            return (DebuggerManager)constructor!.Invoke([debuggerSettings, exceptionReplaySettings, nativeTracerVersion]);
        }

        internal static void InvokeShutdownTasks(DebuggerManager manager)
        {
            var method = typeof(DebuggerManager).GetMethod("ShutdownTasks", BindingFlags.Instance | BindingFlags.NonPublic);
            method.Should().NotBeNull();
            method!.Invoke(manager, [null]);
        }

        private static DebuggerSettings CreateDebuggerSettings(string redactedIdentifier)
        {
            return new DebuggerSettings(
                new NameValueConfigurationSource(new()
                {
                    { ConfigurationKeys.Debugger.RedactedIdentifiers, redactedIdentifier },
                }),
                NullConfigurationTelemetry.Instance);
        }

        private static int GetSnapshotPipelineConfigured(DebuggerManager manager)
        {
            var field = typeof(DebuggerManager).GetField("_snapshotPipelineConfigured", BindingFlags.Instance | BindingFlags.NonPublic);
            field.Should().NotBeNull();
            return (int)field!.GetValue(manager)!;
        }

        private static object GetSyncLock(DebuggerManager manager)
        {
            var field = typeof(DebuggerManager).GetField("_syncLock", BindingFlags.Instance | BindingFlags.NonPublic);
            field.Should().NotBeNull();
            return field!.GetValue(manager)!;
        }

        private static void SetSymbolsUploader(DebuggerManager manager, IDebuggerUploader uploader)
        {
            var property = typeof(DebuggerManager).GetProperty(nameof(DebuggerManager.SymbolsUploader), BindingFlags.Instance | BindingFlags.NonPublic);
            property.Should().NotBeNull();
            property!.SetValue(manager, uploader);
        }

        private static void InvokeEnsureSnapshotPipelineConfigured(DebuggerManager manager, DebuggerSettings settings)
        {
            var method = typeof(DebuggerManager).GetMethod("EnsureSnapshotPipelineConfigured", BindingFlags.Instance | BindingFlags.NonPublic);
            method.Should().NotBeNull();
            method!.Invoke(manager, [settings]);
        }

        private static void InvokeDisableSymbolUploader(DebuggerManager manager)
        {
            var method = typeof(DebuggerManager).GetMethod("DisableSymbolUploader", BindingFlags.Instance | BindingFlags.NonPublic);
            method.Should().NotBeNull();
            method!.Invoke(manager, null);
        }

        private static void InvokeOnSymbolDatabaseRemoteConfiguration(DebuggerManager manager, TracerSettings tracerSettings, DebuggerSettings debuggerSettings, bool uploadSymbols)
        {
            var method = typeof(DebuggerManager).GetMethod("OnSymbolDatabaseRemoteConfiguration", BindingFlags.Instance | BindingFlags.NonPublic);
            method.Should().NotBeNull();
            method!.Invoke(manager, [tracerSettings, debuggerSettings, uploadSymbols]);
        }

        private static void InvokeHandleSymbolUploaderStartFailure(DebuggerManager manager, IDebuggerUploader failedUploader)
        {
            var method = typeof(DebuggerManager).GetMethod("HandleSymbolUploaderStartFailure", BindingFlags.Instance | BindingFlags.NonPublic);
            method.Should().NotBeNull();
            method!.Invoke(manager, [failedUploader, null]);
        }

        private class DebuggerUploaderMock : IDebuggerUploader
        {
            public bool Disposed { get; private set; }

            public bool Started { get; private set; }

            public Task StartFlushingAsync()
            {
                Started = true;
                return Task.CompletedTask;
            }

            public void Dispose()
            {
                Disposed = true;
            }
        }
    }
}
