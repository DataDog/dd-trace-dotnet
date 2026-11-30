// <copyright file="RemoteConfigurationSettings.cs" company="Datadog">
// Unless explicitly stated otherwise all files in this repository are licensed under the Apache 2 License.
// This product includes software developed at Datadog (https://www.datadoghq.com/). Copyright 2017 Datadog, Inc.
// </copyright>

#nullable enable

using System;
using Datadog.Trace.Configuration;
using Datadog.Trace.Configuration.Telemetry;
#if SHARED_REMOTE_CONFIG
using Datadog.Trace.RemoteConfigurationManagement.Shared;
#endif
using Datadog.Trace.Telemetry;

namespace Datadog.Trace.RemoteConfigurationManagement
{
    internal sealed class RemoteConfigurationSettings
    {
        internal const double DefaultPollIntervalSeconds = 5;

        public RemoteConfigurationSettings(IConfigurationSource? configurationSource, IConfigurationTelemetry telemetry)
        {
            configurationSource ??= NullConfigurationSource.Instance;

            var pollInterval = new ConfigurationBuilder(configurationSource, telemetry)
                              .WithKeys(ConfigurationKeys.Rcm.PollInterval)
                              .AsDouble(DefaultPollIntervalSeconds, pollInterval => pollInterval is > 0 and <= 5);

            PollInterval = TimeSpan.FromSeconds(pollInterval.Value);
#if SHARED_REMOTE_CONFIG
            if (AppContext.GetData(NativeAgentPoller.LibraryPathSetting) is string { Length: > 0 } path)
            {
                NativeLibraryPath = path;
            }
#endif
        }

        public TimeSpan PollInterval { get; }

#if SHARED_REMOTE_CONFIG
        internal string? NativeLibraryPath { get; }
#endif

        public static RemoteConfigurationSettings FromSource(IConfigurationSource source, IConfigurationTelemetry telemetry)
            => new(source, telemetry);

        public static RemoteConfigurationSettings FromDefaultSource()
            => FromSource(GlobalConfigurationSource.Instance, TelemetryFactory.Config);
    }
}
