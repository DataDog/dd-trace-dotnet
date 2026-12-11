// <copyright file="FfeProduct.cs" company="Datadog">
// Unless explicitly stated otherwise all files in this repository are licensed under the Apache 2 License.
// This product includes software developed at Datadog (https://www.datadoghq.com/). Copyright 2017 Datadog, Inc.
// </copyright>

#nullable enable
using System;
using System.Collections.Generic;
using Datadog.Trace.AppSec.Rcm.Models.AsmDd;
using Datadog.Trace.FeatureFlags;
using Datadog.Trace.FeatureFlags.Rcm.Model;
using Datadog.Trace.Logging;
using Datadog.Trace.RemoteConfigurationManagement;
using Datadog.Trace.Vendors.Newtonsoft.Json;
using Datadog.Trace.Vendors.Newtonsoft.Json.Linq;

namespace Datadog.Trace.FeatureFlags.Rcm;

internal sealed class FfeProduct
{
    private readonly Action<List<KeyValuePair<string, ServerConfiguration>>> _onNewConfig;
    private readonly IDatadogLogger _log;
    private KeyValuePair<string, ServerConfiguration>? _serverConfiguration;

    public FfeProduct(Action<List<KeyValuePair<string, ServerConfiguration>>> onNewConfig, IDatadogLogger? logger = null)
    {
        _onNewConfig = onNewConfig;
        _log = logger ?? DatadogLogging.GetLoggerFor(typeof(FfeProduct));
    }

    public ApplyDetails[] UpdateFromRcm(Dictionary<string, List<RemoteConfiguration>> configsByProduct, Dictionary<string, List<RemoteConfigurationPath>>? removedConfigsByProduct)
    {
        _log.Debug("FfeProduct::UpdateFromRcm -> Processing new config...");
        List<ApplyDetails> res = new List<ApplyDetails>();
        bool apply = false;

        try
        {
            if (removedConfigsByProduct is not null && removedConfigsByProduct.TryGetValue(RcmProducts.FfeFlags, out var removedConfigs))
            {
                foreach (var removedConfig in removedConfigs)
                {
                    var removed = _serverConfiguration is { } current && current.Key == removedConfig.Path;
                    if (removed)
                    {
                        _serverConfiguration = null;
                    }

                    apply |= removed;
                    if (removed)
                    {
                        _log.Debug<string>("Feature Flags: remote_config configuration file {Path} removed", removedConfig.Path);
                    }
                }
            }

            if (configsByProduct.TryGetValue(RcmProducts.FfeFlags, out var ffeConfigs))
            {
                foreach (var ffeConfig in ffeConfigs)
                {
                    _log.Debug<string, long, long>(
                        "Feature Flags: remote_config configuration file {Path} received (version {Version}, {Length} bytes)",
                        ffeConfig.Path.Path,
                        ffeConfig.Version,
                        ffeConfig.Contents.Length);
                    // Keep date-like strings as text, as the agentless parser does.
                    NamedTypedFile<ServerConfiguration?> serverConfigFile;
                    try
                    {
                        serverConfigFile = new NamedRawFile(ffeConfig.Path, ffeConfig.Contents).Deserialize<ServerConfiguration>(DateParseHandling.None);
                    }
                    catch (Exception ex)
                    {
                        res.Add(ApplyDetails.FromError(ffeConfig.Path.Path, ex.Message));
                        _log.Error<string>(ex, "Error while updating FFE RCM config: remote_config configuration file {Path} could not be deserialized", ffeConfig.Path.Path);
                        continue;
                    }

                    if (serverConfigFile.TypedFile is null)
                    {
                        // Not acknowledged either, so the file is not reported as applied anywhere.
                        _log.Debug<string>("Feature Flags: remote_config configuration file {Path} was rejected: it holds no configuration, so the version of it applied before, if any, stays in use", ffeConfig.Path.Path);
                    }
                    else
                    {
                        // Remote Configuration selects the document for the tracer's capabilities.
                        // Treat it as a complete UFC: a newly selected document replaces the
                        // previous one instead of combining fields or flags across documents.
                        _serverConfiguration = new KeyValuePair<string, ServerConfiguration>(ffeConfig.Path.Path, serverConfigFile.TypedFile);
                        res.Add(ApplyDetails.FromOk(ffeConfig.Path.Path));
                        apply = true;
                    }
                }
            }

            if (apply)
            {
                _onNewConfig?.Invoke(_serverConfiguration is { } current ? [current] : []);
            }
        }
        catch (Exception ex)
        {
            _log.Error(ex, "Error while updating FFE RCM config");
        }

        return [.. res];
    }
}
