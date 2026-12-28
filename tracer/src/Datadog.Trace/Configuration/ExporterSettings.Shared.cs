// <copyright file="ExporterSettings.Shared.cs" company="Datadog">
// Unless explicitly stated otherwise all files in this repository are licensed under the Apache 2 License.
// This product includes software developed at Datadog (https://www.datadoghq.com/). Copyright 2017 Datadog, Inc.
// </copyright>

#nullable enable

using System;
using System.Diagnostics.CodeAnalysis;
using System.IO;
using Datadog.Trace.Agent;
using Datadog.Trace.Configuration.Telemetry;
using Datadog.Trace.Telemetry;
#if NETCOREAPP3_1_OR_GREATER
using System.Net.Sockets;
#endif

namespace Datadog.Trace.Configuration
{
    /// <summary>
    /// Methods of ExporterSettings shared with other projects
    /// </summary>
    public partial class ExporterSettings
    {
        /// <summary>
        /// The default host value for <see cref="AgentUri"/>.
        /// </summary>
        public const string DefaultAgentHost = "localhost";

        /// <summary>
        /// The default port value for <see cref="AgentUri"/>.
        /// </summary>
        public const int DefaultAgentPort = 8126;

        /// <summary>
        /// The default host value for OTLP.
        /// </summary>
        public const string DefaultOtlpHost = "localhost";

        /// <summary>
        /// The default port value for OTLP gRPC protocols.
        /// </summary>
        public const int DefaultOtlpGrpcPort = 4317;

        /// <summary>
        /// The default port value for OTLP HTTP protocols.
        /// </summary>
        public const int DefaultOtlpHttpPort = 4318;

        /// <summary>
        /// The default OTLP protocol of every signal, and of <see cref="ConfigurationKeys.OpenTelemetry.ExporterOtlpProtocol"/>.
        /// </summary>
        internal const OtlpProtocol DefaultOtlpProtocol = OtlpProtocol.HttpProtobuf;

        /// <summary>
        /// Prefix for unix domain sockets.
        /// </summary>
        internal const string UnixDomainSocketPrefix = "unix://";

        /// <summary>
        /// Default traces UDS path.
        /// </summary>
        internal const string DefaultTracesUnixDomainSocket = "/var/run/datadog/apm.socket";

        internal static string? GetOtlpProtocolName(OtlpProtocol protocol)
            => protocol switch
            {
                OtlpProtocol.Grpc => "grpc",
                OtlpProtocol.HttpProtobuf => "http/protobuf",
                OtlpProtocol.HttpJson => "http/json",
                _ => null,
            };

#if NETCOREAPP3_1_OR_GREATER
        /// <summary>
        /// Checks whether the runtime accepts <paramref name="path"/> as a Unix Domain Socket path.
        /// Uses the runtime's own validation so we follow its platform rules (e.g. the maximum
        /// length, which differs between Linux, Windows, and macOS) rather than hard-coding them.
        /// </summary>
        internal static bool IsValidUnixDomainSocketPath(string path)
        {
            try
            {
                _ = new UnixDomainSocketEndPoint(path);
                return true;
            }
            catch (Exception)
            {
                // ArgumentOutOfRangeException is thrown when the path is empty or too long. Treat any other
                // failure (e.g. PlatformNotSupportedException) as unusable too, rather than failing settings creation.
                return false;
            }
        }

#endif
        private static OtlpProtocol? ParseOtlpProtocol(string? protocol)
            => protocol switch
            {
                _ when string.Equals(protocol, "grpc", StringComparison.OrdinalIgnoreCase) => OtlpProtocol.Grpc,
                _ when string.Equals(protocol, "http/protobuf", StringComparison.OrdinalIgnoreCase) => OtlpProtocol.HttpProtobuf,
                _ when string.Equals(protocol, "http/json", StringComparison.OrdinalIgnoreCase) => OtlpProtocol.HttpJson,
                _ => null,
            };

        private static string GetDefaultOtlpBaseUri(OtlpProtocol protocol, string? agentHost)
        {
            var defaultHost = string.IsNullOrEmpty(agentHost) ? DefaultOtlpHost : agentHost;
            var defaultPort = protocol == OtlpProtocol.Grpc ? DefaultOtlpGrpcPort : DefaultOtlpHttpPort;
            return StringUtil.Invariant($"http://{defaultHost}:{defaultPort}");
        }

        private static string AppendOtlpSignalPath(string endpoint, string signal)
        {
            var baseEndpoint = endpoint.TrimEnd('/');
            var signalPath = $"/v1/{signal}";

            // Like the OpenTelemetry .NET SDK, don't append the signal path if the endpoint already ends with it
            return baseEndpoint.EndsWith(signalPath, StringComparison.OrdinalIgnoreCase) ? baseEndpoint : baseEndpoint + signalPath;
        }

#if NETCOREAPP3_1_OR_GREATER
        /// <summary>
        /// Reports that <paramref name="socketPath"/> is not a valid Unix Domain Socket path on this platform, by adding
        /// a validation warning and recording a telemetry error. Callers then skip the configuration and fall back to
        /// the next one in order of precedence, as we do for invalid urls.
        /// </summary>
        private void RejectInvalidUdsPath(string socketPath, string configKey, string? configuredValue, ConfigurationOrigins origin, string usage)
        {
            ValidationWarnings.Add($"The Unix Domain Socket path '{socketPath}' provided in '{configKey}' is not valid on this platform (for example, it is too long). It won't be taken into account to send {usage}.");
            _telemetry.Record(configKey, configuredValue, recordValue: true, origin, TelemetryErrorCode.InvalidUdsPath);
        }
#endif

        private TraceTransportSettings GetTraceTransport(string? agentUri, string? tracesPipeName, string? agentHost, int? agentPort, string? tracesUnixDomainSocketPath)
        {
            var origin = ConfigurationOrigins.Default; // default because only called from constructor

            // Check the parameters in order of precedence
            // For some cases, we allow falling back on another configuration (eg invalid url as the application will need to be restarted to fix it anyway).
            // For other cases (eg a configured unix domain socket path not found), we don't fallback as the problem could be fixed outside the application.
            if (!string.IsNullOrEmpty(agentUri))
            {
                if (TryGetAgentUriAndTransport(agentUri!, ConfigurationKeys.AgentUri, agentUri, origin, out var settings))
                {
                    return settings;
                }
            }

            if (!string.IsNullOrEmpty(tracesPipeName))
            {
                RecordTraceTransport(nameof(TracesTransportType.WindowsNamedPipe), origin);

                // The Uri isn't needed anymore in that case, just populating it for retro compatibility.
                if (!Uri.TryCreate(StringUtil.Invariant($"http://{agentHost ?? DefaultAgentHost}:{agentPort ?? DefaultAgentPort}"), UriKind.Absolute, out var uri))
                {
                    // fallback so AgentUri is always non-null
                    uri = CreateDefaultUri();
                }

                return new TraceTransportSettings(
                    TracesTransportType.WindowsNamedPipe,
                    GetAgentUriReplacingLocalhost(uri, origin),
                    PipeName: tracesPipeName);
            }

            // This property shouldn't have been introduced. We need to remove it as part of 3.0
            // But while it's here, we need to handle it properly
            if (!string.IsNullOrEmpty(tracesUnixDomainSocketPath))
            {
#if NETCOREAPP3_1_OR_GREATER
                if (TryGetAgentUriAndTransport(UnixDomainSocketPrefix + tracesUnixDomainSocketPath, ConfigurationKeys.TracesUnixDomainSocketPath, tracesUnixDomainSocketPath, origin, out var settings))
                {
                    return settings;
                }
#else
                // .NET Core 2.1 and .NET FX don't support Unix Domain Sockets
                ValidationWarnings.Add($"Found UDS configuration {ConfigurationKeys.TracesUnixDomainSocketPath}, but current runtime doesn't support UDS, so ignoring it.");
                _telemetry.Record(
                    ConfigurationKeys.TracesUnixDomainSocketPath,
                    tracesUnixDomainSocketPath,
                    recordValue: true,
                    origin,
                    TelemetryErrorCode.UdsOnUnsupportedPlatform);
#endif
            }

            if ((agentPort != null && agentPort != 0) || agentHost != null)
            {
                // Agent port is set to zero in places like AAS where it's needed to prevent port conflict
                // The agent will fail to start if it can not bind a port, so we need to override 8126 to prevent port conflict
                // Port 0 means it will pick some random available port

                if (TryGetAgentUriAndTransport(agentHost ?? DefaultAgentHost, agentPort ?? DefaultAgentPort, out var settings))
                {
                    return settings;
                }
            }

            // .NET Core 2.1 and .NET FX don't support Unix Domain Sockets, so we don't care if the file already exists
#if NETCOREAPP3_1_OR_GREATER
            if (_fileExists(DefaultTracesUnixDomainSocket))
            {
                // setting the urls as well for retro compatibility in the almost impossible case where someone
                // used this config and accessed the AgentUri property as well (to avoid a potential null ref)
                // Using Get not TryGet because we know this is a valid Uri and ensures _agentUri is always non-null
                return GetAgentUriAndTransport(new Uri(UnixDomainSocketPrefix + DefaultTracesUnixDomainSocket), origin);
            }
#endif

            ValidationWarnings.Add("No transport configuration found, using default values");

            // we know this URL is valid so don't use TrySet, otherwise can't guarantee _agentUri is non null
            return GetAgentUriAndTransport(CreateDefaultUri(), origin);
        }

        private OtlpTransportSettings GetOtlpTracesTransport(string? signalEndpoint, string? generalEndpoint, string? signalProtocol, string? generalProtocol, string? agentHost)
            => GetOtlpTransport("traces", ConfigurationKeys.OpenTelemetry.ExporterOtlpTracesEndpoint, ConfigurationKeys.OpenTelemetry.ExporterOtlpTracesProtocol, signalEndpoint, generalEndpoint, signalProtocol, generalProtocol, agentHost);

        private OtlpTransportSettings GetOtlpMetricsTransport(string? signalEndpoint, string? generalEndpoint, string? signalProtocol, string? generalProtocol, string? agentHost)
            => GetOtlpTransport("metrics", ConfigurationKeys.OpenTelemetry.ExporterOtlpMetricsEndpoint, ConfigurationKeys.OpenTelemetry.ExporterOtlpMetricsProtocol, signalEndpoint, generalEndpoint, signalProtocol, generalProtocol, agentHost);

        private OtlpTransportSettings GetOtlpLogsTransport(string? signalEndpoint, string? generalEndpoint, string? signalProtocol, string? generalProtocol, string? agentHost)
            => GetOtlpTransport("logs", ConfigurationKeys.OpenTelemetry.ExporterOtlpLogsEndpoint, ConfigurationKeys.OpenTelemetry.ExporterOtlpLogsProtocol, signalEndpoint, generalEndpoint, signalProtocol, generalProtocol, agentHost, supportsHttpJson: false); // the logs exporter only serializes protobuf

        private OtlpTransportSettings GetOtlpTransport(string signal, string endpointKey, string protocolKey, string? signalEndpoint, string? generalEndpoint, string? signalProtocol, string? generalProtocol, string? agentHost, bool supportsHttpJson = true)
        {
            var isSignalProtocolSet = !string.IsNullOrEmpty(signalProtocol);
            var configuredProtocol = isSignalProtocolSet ? signalProtocol : generalProtocol;
            var parsedProtocol = ParseOtlpProtocol(configuredProtocol);
            if (parsedProtocol is null && !string.IsNullOrEmpty(configuredProtocol))
            {
                WarnUnsupportedOtlpProtocol(signal, configuredProtocol!, supportsHttpJson);
            }

            var protocol = parsedProtocol ?? DefaultOtlpProtocol;

            if (protocol == OtlpProtocol.HttpJson && !supportsHttpJson)
            {
                // http/protobuf targets the same endpoint as http/json
                ValidationWarnings.Add($"OTLP protocol 'http/json' is not supported for {signal}. Using http/protobuf instead.");
                protocol = OtlpProtocol.HttpProtobuf;
            }

            // A signal protocol used as-is was already recorded when it was read
            if (parsedProtocol is null || !isSignalProtocolSet || protocol != parsedProtocol)
            {
                _telemetry.Record(protocolKey, GetOtlpProtocolName(protocol), recordValue: true, parsedProtocol is null ? ConfigurationOrigins.Default : ConfigurationOrigins.Calculated);
            }

            if (!string.IsNullOrEmpty(signalEndpoint))
            {
                if (TryGetOtlpUri(signal, endpointKey, endpointKey, signalEndpoint!, origin: null, protocol, agentHost, out var settings))
                {
                    return settings;
                }
            }

            if (!string.IsNullOrEmpty(generalEndpoint))
            {
                // gRPC and unix:// endpoints are used as-is (for UDS, the signal path is added per request).
                // For HTTP, v1/{signal} is appended to the base endpoint, keeping any base path.
                var useAsIs = protocol == OtlpProtocol.Grpc || generalEndpoint!.StartsWith(UnixDomainSocketPrefix, StringComparison.OrdinalIgnoreCase);
                var url = useAsIs ? generalEndpoint! : AppendOtlpSignalPath(generalEndpoint!, signal);

                if (TryGetOtlpUri(signal, endpointKey, ConfigurationKeys.OpenTelemetry.ExporterOtlpEndpoint, url, ConfigurationOrigins.Calculated, protocol, agentHost, out var generalSettings))
                {
                    return generalSettings;
                }
            }

            ValidationWarnings.Add($"No OTLP transport configuration found for {signal}, using default values");

            // we know this URL is valid so don't use TrySet, otherwise can't guarantee _agentUri is non null
            return GetOtlpUri(signal, endpointKey, CreateDefaultOtlpUri(protocol, signal, agentHost), ConfigurationOrigins.Default, protocol, agentHost);
        }

        private void WarnUnsupportedOtlpProtocol(string signal, string configuredProtocol, bool supportsHttpJson)
        {
            var supportedValues = supportsHttpJson ? "'grpc', 'http/protobuf' and 'http/json'" : "'grpc' and 'http/protobuf'";
            ValidationWarnings.Add($"Unsupported OTLP protocol '{configuredProtocol}' for {signal}. Supported values are {supportedValues}. Using default: {GetOtlpProtocolName(DefaultOtlpProtocol)}");
        }

        private bool TryGetAgentUriAndTransport(string host, int port, out TraceTransportSettings settings)
        {
            var url = StringUtil.Invariant($"http://{host}:{port}");
            return TryGetAgentUriAndTransport(url, ConfigurationKeys.AgentUri, url, ConfigurationOrigins.Default, out settings); // default because only called from constructor
        }

        private bool TryGetAgentUriAndTransport(string url, string configKey, string? configuredValue, ConfigurationOrigins origin, out TraceTransportSettings settings)
        {
            if (!Uri.TryCreate(url, UriKind.Absolute, out var uri))
            {
                ValidationWarnings.Add($"The Uri: '{url}' is not valid. It won't be taken into account to send traces. Note that only absolute urls are accepted.");
                settings = default;
                return false;
            }

#if NETCOREAPP3_1_OR_GREATER
            if (uri.OriginalString.StartsWith(UnixDomainSocketPrefix, StringComparison.OrdinalIgnoreCase)
             && !IsValidUnixDomainSocketPath(uri.PathAndQuery))
            {
                RejectInvalidUdsPath(uri.PathAndQuery, configKey, configuredValue, origin, "traces");
                settings = default;
                return false;
            }

#endif
            settings = GetAgentUriAndTransport(uri, ConfigurationOrigins.Default); // default because only called from constructor
            return true;
        }

        private TraceTransportSettings GetAgentUriAndTransport(Uri uri, ConfigurationOrigins origin)
        {
            TracesTransportType transport;
            string? udsPath;
            if (uri.OriginalString.StartsWith(UnixDomainSocketPrefix, StringComparison.OrdinalIgnoreCase))
            {
#if NETCOREAPP3_1_OR_GREATER
                transport = TracesTransportType.UnixDomainSocket;
                udsPath = uri.PathAndQuery;

                var absoluteUri = uri.AbsoluteUri.Replace(UnixDomainSocketPrefix, string.Empty);
                bool potentiallyInvalid = false;
                if (!Path.IsPathRooted(absoluteUri))
                {
                    potentiallyInvalid = true;
                    ValidationWarnings.Add($"The provided Uri {uri} contains a relative path which may not work. This is the path to the socket that will be used: {uri.PathAndQuery}");
                }

                // check if the file exists to warn the user.
                if (!_fileExists(uri.PathAndQuery))
                {
                    // We don't fallback in that case as the file could be mounted separately.
                    potentiallyInvalid = true;
                    ValidationWarnings.Add($"The socket provided {uri.PathAndQuery} cannot be found. The tracer will still rely on this socket to send traces.");
                }

                RecordTraceTransport(nameof(TracesTransportType.UnixDomainSocket), origin);
                _telemetry.Record(
                    ConfigurationKeys.TracesUnixDomainSocketPath,
                    TracesUnixDomainSocketPath,
                    recordValue: true,
                    origin,
                    potentiallyInvalid ? TelemetryErrorCode.PotentiallyInvalidUdsPath : null);
#else
                // .NET Core 2.1 and .NET FX don't support Unix Domain Sockets, but it's _explicitly_ being
                // configured here, so warn the user, and switch to using the default transport instead.
                ValidationWarnings.Add($"The provided Uri {uri} represents a Unix Domain Socket (UDS), but the current runtime doesn't support UDS. Falling back to the default TCP transport.");
                _telemetry.Record(
                    ConfigurationKeys.AgentUri,
                    uri.ToString(),
                    recordValue: true,
                    origin,
                    TelemetryErrorCode.UdsOnUnsupportedPlatform);
                return GetAgentUriAndTransport(CreateDefaultUri(), ConfigurationOrigins.Calculated);
#endif
            }
            else
            {
                transport = TracesTransportType.Default;
                udsPath = null;
                RecordTraceTransport(nameof(TracesTransportType.Default), origin);
            }

            var agentUri = GetAgentUriReplacingLocalhost(uri, origin);
            return new(transport, agentUri, UdsPath: udsPath);
        }

        private bool TryGetOtlpUri(string signal, string signalEndpointKey, string configuredKey, string url, ConfigurationOrigins? origin, OtlpProtocol otlpProtocol, string? agentHost, out OtlpTransportSettings settings)
        {
            if (!Uri.TryCreate(url, UriKind.Absolute, out var uri))
            {
                ValidationWarnings.Add($"The Uri: '{url}' is not valid. It won't be taken into account to send OTLP {signal}. Note that only absolute urls are accepted.");
                settings = default;
                return false;
            }

#if NETCOREAPP3_1_OR_GREATER
            // We don't know the origin of the configured value here, so record the error as calculated
            if (uri.OriginalString.StartsWith(UnixDomainSocketPrefix, StringComparison.OrdinalIgnoreCase)
             && !IsValidUnixDomainSocketPath(uri.PathAndQuery))
            {
                RejectInvalidUdsPath(uri.PathAndQuery, configuredKey, url, ConfigurationOrigins.Calculated, $"OTLP {signal}");
                settings = default;
                return false;
            }

#endif
            settings = GetOtlpUri(signal, signalEndpointKey, uri, origin, otlpProtocol, agentHost);
            return true;
        }

        private OtlpTransportSettings GetOtlpUri(string signal, string endpointKey, Uri uri, ConfigurationOrigins? origin, OtlpProtocol otlpProtocol, string? agentHost)
        {
#if !NETCOREAPP3_1_OR_GREATER
            if (uri.OriginalString.StartsWith(UnixDomainSocketPrefix, StringComparison.OrdinalIgnoreCase))
            {
                // .NET Core 2.1 and .NET FX don't support Unix Domain Sockets, but it's _explicitly_ being
                // configured here, so warn the user, and switch to using the default transport instead.
                ValidationWarnings.Add($"The provided Uri {uri} represents a Unix Domain Socket (UDS), but the current runtime doesn't support UDS. Falling back to the default TCP transport.");
                return GetOtlpUri(signal, endpointKey, CreateDefaultOtlpUri(otlpProtocol, signal, agentHost), ConfigurationOrigins.Calculated, otlpProtocol, agentHost);
            }

#endif
            // A null origin means the URI is the configured signal endpoint, already recorded when it was read
            if (origin is { } resolvedOrigin)
            {
                _telemetry.Record(endpointKey, uri.ToString(), recordValue: true, resolvedOrigin);
            }

            return new(uri, OtlpProtocol: otlpProtocol);
        }

        private Uri GetAgentUriReplacingLocalhost(Uri uri, ConfigurationOrigins origin)
        {
            Uri agentUri;
            if (string.Equals(uri.Host, "localhost", StringComparison.OrdinalIgnoreCase))
            {
                // Replace localhost with 127.0.0.1 to avoid DNS resolution.
                // When ipv6 is enabled, localhost is first resolved to ::1, which fails
                // because the trace agent is only bound to ipv4.
                // This causes delays when sending traces.
                var builder = new UriBuilder(uri) { Host = "127.0.0.1" };
                agentUri = builder.Uri;
            }
            else
            {
                agentUri = uri;
            }

            _telemetry.Record(ConfigurationKeys.AgentUri, agentUri.ToString(), recordValue: true, origin);
            return agentUri;
        }

        private Uri CreateDefaultUri() => new Uri($"http://{DefaultAgentHost}:{DefaultAgentPort}");

        private Uri CreateDefaultOtlpUri() => new Uri($"http://{DefaultOtlpHost}:{DefaultAgentPort}");

        private Uri CreateDefaultOtlpUri(OtlpProtocol protocol, string signal, string? agentHost)
        {
            var baseUri = GetDefaultOtlpBaseUri(protocol, agentHost);
            return protocol switch
            {
                OtlpProtocol.Grpc => new Uri(baseUri),
                OtlpProtocol.HttpProtobuf or OtlpProtocol.HttpJson => new Uri($"{baseUri}/v1/{signal}"),
                _ => throw new ArgumentException($"Invalid protocol: {protocol}", nameof(protocol)),
            };
        }

        private readonly record struct TraceTransportSettings(TracesTransportType Transport, Uri AgentUri, string? UdsPath = null, string? PipeName = null);

        private readonly record struct OtlpTransportSettings(Uri OtlpSignalEndpoint, OtlpProtocol OtlpProtocol = OtlpProtocol.HttpProtobuf);
    }
}
