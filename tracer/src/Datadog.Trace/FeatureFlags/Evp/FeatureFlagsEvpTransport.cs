// <copyright file="FeatureFlagsEvpTransport.cs" company="Datadog">
// Unless explicitly stated otherwise all files in this repository are licensed under the Apache 2 License.
// This product includes software developed at Datadog (https://www.datadoghq.com/). Copyright 2017 Datadog, Inc.
// </copyright>

#nullable enable

using System;
using System.Collections.Generic;
using System.Diagnostics.CodeAnalysis;
using System.IO;
using System.Net;
#if NETCOREAPP
using System.Net.Http;
#endif
using System.Net.Sockets;
using System.Threading;
using System.Threading.Tasks;
using Datadog.Trace.Agent;
using Datadog.Trace.Agent.DiscoveryService;
using Datadog.Trace.Agent.Transports;
using Datadog.Trace.Configuration;
using Datadog.Trace.FeatureFlags.Agentless;
using Datadog.Trace.HttpOverStreams;
using Datadog.Trace.Logging;
using Datadog.Trace.SourceGenerators;
using Datadog.Trace.Telemetry;
using Datadog.Trace.Vendors.Newtonsoft.Json;

namespace Datadog.Trace.FeatureFlags.Evp;

/// <summary>
/// Selects and sends to a Feature Flags EVP route without changing the product payload.
/// </summary>
internal sealed class FeatureFlagsEvpTransport : IDisposable
{
    internal const string ExposureIntakePath = "api/v2/exposures";
    internal const string FlagEvaluationIntakePath = "api/v2/flagevaluation";
    internal const string EventPlatformProxyV4 = "evp_proxy/v4";
    internal const string EventPlatformProxyV2 = "evp_proxy/v2";

    private static readonly TimeSpan InitialDiscoveryWait = TimeSpan.FromSeconds(5);
    private static readonly TimeSpan RouteRecoveryCooldown = TimeSpan.FromSeconds(30);
    private readonly FeatureFlagsSource _source;
    private readonly IApiRequestFactory? _directRequestFactory;
    private readonly IDiscoveryService _discoveryService;
    private readonly Action<AgentConfiguration> _discoveryCallback;
    private readonly Action<string>? _warningSink;
    private readonly IDisposable? _settingsSubscription;
    private readonly TimeSpan _initialDiscoveryWait;
    private readonly TimeSpan _routeRecoveryCooldown;
    private readonly Func<DateTimeOffset> _utcNow;
    private readonly bool _discoverySubscribed;
    private readonly object _settingsLock = new();
    private readonly IDatadogLogger _log;

    private LocalEndpoint _localEndpoint;
    private int _directIsSticky;
    private int _disposed;
    private int _unavailableWarningLogged;
    private int _directCredentialWarningLogged;
    private int _localCredentialWarningLogged;

    internal FeatureFlagsEvpTransport(TracerSettings settings, IDiscoveryService discoveryService, Action<string>? warningSink = null)
    {
        _log = DatadogLogging.GetLoggerFor(typeof(FeatureFlagsEvpTransport));
        _source = settings.FeatureFlags.Source;
        var exporter = settings.Manager.InitialExporterSettings;
        _localEndpoint = new(CreateLocalRequestFactory(exporter, _source == FeatureFlagsSource.RemoteConfig), exporter);
        _discoveryService = discoveryService;
        _discoveryCallback = UpdateAgentConfiguration;
        _warningSink = warningSink;
        _initialDiscoveryWait = InitialDiscoveryWait;
        _routeRecoveryCooldown = RouteRecoveryCooldown;
        _utcNow = static () => DateTimeOffset.UtcNow;

        if (_source == FeatureFlagsSource.Agentless)
        {
            _directRequestFactory = CreateDirectRequestFactory(settings.FeatureFlags, out var invalidSite);
            if (invalidSite)
            {
                WarnInvalidSite();
            }

            // The shared discovery service owns its own bounded retry/backoff loop. Event flushes
            // wait for its first result once and then consume later callbacks; they never start an
            // independent /info request on every flush.
            if (discoveryService is NullDiscoveryService)
            {
                _localEndpoint.Discovery.TrySetResult(false);
            }
            else
            {
                _discoveryService.SubscribeToChanges(_discoveryCallback);
                _discoverySubscribed = true;
            }
        }
        else if (_source == FeatureFlagsSource.RemoteConfig)
        {
            // Preserve the historical Remote Config transport: fixed EVP v2, no /info discovery,
            // and no direct credentials.
            _localEndpoint.ProxyEndpoint = EventPlatformProxyV2;
            _localEndpoint.Discovery.TrySetResult(true);
        }

        _settingsSubscription = settings.Manager.SubscribeToChanges(changes =>
        {
            // Replay may describe a later context-only update. Its previous exporter is
            // still the current address, not necessarily InitialExporterSettings.
            var updatedExporter = changes.UpdatedExporter ?? changes.PreviousExporter;
            if (!ReferenceEquals(Volatile.Read(ref _localEndpoint).ExporterSettings, updatedExporter))
            {
                UpdateExporter(updatedExporter);
            }
        });
    }

    [TestingOnly]
    internal FeatureFlagsEvpTransport(
        FeatureFlagsSource source,
        IApiRequestFactory localRequestFactory,
        IApiRequestFactory? directRequestFactory,
        IDiscoveryService discoveryService,
        string? initialLocalProxyEndpoint = null,
        bool initialDiscoveryKnown = true,
        TimeSpan? initialDiscoveryWait = null,
        TimeSpan? routeRecoveryCooldown = null,
        Func<DateTimeOffset>? utcNow = null,
        Action<string>? warningSink = null,
        ExporterSettings? exporterSettings = null,
        IDatadogLogger? logger = null)
    {
        _source = source;
        _localEndpoint = new(localRequestFactory, exporterSettings);
        _log = logger ?? DatadogLogging.GetLoggerFor(typeof(FeatureFlagsEvpTransport));
        _directRequestFactory = source == FeatureFlagsSource.Agentless ? directRequestFactory : null;
        _discoveryService = discoveryService;
        _discoveryCallback = UpdateAgentConfiguration;
        _warningSink = warningSink;
        _initialDiscoveryWait = initialDiscoveryWait ?? InitialDiscoveryWait;
        _routeRecoveryCooldown = routeRecoveryCooldown ?? RouteRecoveryCooldown;
        _utcNow = utcNow ?? (static () => DateTimeOffset.UtcNow);

        if (source == FeatureFlagsSource.RemoteConfig)
        {
            _localEndpoint.ProxyEndpoint = EventPlatformProxyV2;
            _localEndpoint.Discovery.TrySetResult(true);
        }
        else
        {
            _localEndpoint.ProxyEndpoint = initialLocalProxyEndpoint;
            if (initialDiscoveryKnown || discoveryService is NullDiscoveryService)
            {
                _localEndpoint.Discovery.TrySetResult(true);
            }

            if (discoveryService is not NullDiscoveryService)
            {
                _discoveryService.SubscribeToChanges(_discoveryCallback);
                _discoverySubscribed = true;
            }
        }
    }

    private enum NetworkFailure
    {
        None,
        DefinitivePreSend,
        Ambiguous,
    }

    internal static KeyValuePair<string, string>[] GetDirectHeaders(string apiKey) =>
    [
        new(TelemetryConstants.ApiKeyHeader, apiKey),
        new(FeatureFlagsEvpHeaderHelper.EvpOriginHeader, FeatureFlagsEvpHeaderHelper.EvpOrigin),
        new(FeatureFlagsEvpHeaderHelper.EvpOriginVersionHeader, TracerConstants.SemanticVersion),
        new(HttpHeaderNames.TracingEnabled, "false"),
    ];

    [SuppressMessage("Performance", "CA1859:Use concrete types when possible for improved performance", Justification = "Different implementation types are returned for different TFMs")]
    internal static IApiRequestFactory? CreateDirectRequestFactory(FeatureFlagsSettings settings)
        => CreateDirectRequestFactory(settings, out _);

    [SuppressMessage("Performance", "CA1859:Use concrete types when possible for improved performance", Justification = "Different implementation types are returned for different TFMs")]
    private static IApiRequestFactory? CreateDirectRequestFactory(FeatureFlagsSettings settings, out bool invalidSite)
    {
        invalidSite = false;
        if (string.IsNullOrWhiteSpace(settings.ApiKey))
        {
            return null;
        }

        if (!AgentlessEndpoint.TryNormalizeSite(settings.Site, out var site, out _))
        {
            invalidSite = true;
            return null;
        }

        var expectedHost = $"event-platform-intake.{site}";
        if (!Uri.TryCreate($"https://{expectedHost}", UriKind.Absolute, out var endpoint)
         || endpoint.Scheme != Uri.UriSchemeHttps
         || !string.Equals(endpoint.IdnHost, expectedHost, StringComparison.Ordinal))
        {
            invalidSite = true;
            return null;
        }

        var headers = GetDirectHeaders(settings.ApiKey!);
#if NETCOREAPP
        // The default HttpClientHandler honours the runtime's HTTPS_PROXY and NO_PROXY settings.
        // Redirects stay disabled so the API key is sent only to the configured intake host.
        return new HttpClientRequestFactory(endpoint, headers, timeout: TimeSpan.FromSeconds(5), allowAutoRedirect: false);
#else
        // HttpWebRequest uses the platform default proxy and bypass list. Redirects stay disabled
        // so the API key is sent only to the configured intake host.
        return new ApiWebRequestFactory(endpoint, headers, timeout: TimeSpan.FromSeconds(5), allowAutoRedirect: false);
#endif
    }

    [TestingAndPrivateOnly]
    internal static IApiRequestFactory CreateLocalRequestFactory(ExporterSettings exporterSettings, bool allowAutoRedirect = false)
        => AgentTransportStrategy.Get(
            exporterSettings,
            productName: "Feature Flags EVP",
            tcpTimeout: TimeSpan.FromSeconds(5),
            httpHeaderHelper: FeatureFlagsEvpHeaderHelper.Instance,
            allowAutoRedirect: allowAutoRedirect,
            requestTimeout: TimeSpan.FromSeconds(5));

    [TestingAndPrivateOnly]
    internal static bool IsDefinitivePreSendSocketFailure(SocketException exception)
        => exception.SocketErrorCode is SocketError.HostNotFound
                                             or SocketError.TryAgain
                                             or SocketError.ConnectionRefused
                                             or SocketError.NetworkUnreachable
                                             or SocketError.HostUnreachable
                                             or SocketError.AddressNotAvailable
        || exception.ErrorCode == 2 // ENOENT for a missing Unix domain socket
        || exception.ErrorCode == 10061; // WSAECONNREFUSED

    // A 401, 403 or 407 means the API key, the site or a network proxy refused the request. That is
    // customer configuration, so it is not a rejection of the payload.
    private static bool IsCredentialRejection(int statusCode)
        => statusCode is 401 or 403 or 407;

    // These rejections go to error telemetry. Telemetry keeps only the message template, so each
    // rejection cause that we must tell apart has its own text.
    private static bool IsEvaluationRejection(int statusCode)
        => statusCode is >= 400 and < 500 and not (404 or 405 or 408 or 429) && !IsCredentialRejection(statusCode);

    private static NetworkFailure ClassifyNetworkFailure(Exception exception)
    {
        var isNetworkFailure = false;
        for (Exception? current = exception; current is not null; current = current.InnerException)
        {
            switch (current)
            {
                case SocketException socketException:
                    return IsDefinitivePreSendSocketFailure(socketException)
                               ? NetworkFailure.DefinitivePreSend
                               : NetworkFailure.Ambiguous;
                case FileNotFoundException:
                    return NetworkFailure.DefinitivePreSend;
                case WebException webException:
                    switch (webException.Status)
                    {
                        case WebExceptionStatus.ConnectFailure:
                        case WebExceptionStatus.NameResolutionFailure:
                        case WebExceptionStatus.ProxyNameResolutionFailure:
                            return NetworkFailure.DefinitivePreSend;
                        case WebExceptionStatus.ConnectionClosed:
                        case WebExceptionStatus.KeepAliveFailure:
                        case WebExceptionStatus.PipelineFailure:
                        case WebExceptionStatus.ReceiveFailure:
                        case WebExceptionStatus.RequestCanceled:
                        case WebExceptionStatus.SendFailure:
                        case WebExceptionStatus.Timeout:
                            return NetworkFailure.Ambiguous;
                    }

                    isNetworkFailure = true;
                    break;
#if NETCOREAPP
                case HttpRequestException:
#endif
                case IOException:
                case OperationCanceledException:
                case TimeoutException:
                    isNetworkFailure = true;
                    break;
            }
        }

        return isNetworkFailure ? NetworkFailure.Ambiguous : NetworkFailure.None;
    }

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
        {
            return;
        }

        _settingsSubscription?.Dispose();
        lock (_settingsLock)
        {
            _localEndpoint.Discovery.TrySetResult(false);
            if (_discoverySubscribed)
            {
                _discoveryService.RemoveSubscription(_discoveryCallback);
            }
        }
    }

    internal Task SendAsync<T>(T payload, string intakePath, JsonSerializerSettings serializerSettings)
        => SendAsync(intakePath, request => request.PostAsJsonAsync(payload, MultipartCompression.GZip, serializerSettings));

    // The writer has already applied privacy rules, payload limits and gzip compression.
    internal async Task SendFlagEvaluationsAsync(ArraySegment<byte> payload)
    {
        try
        {
            await SendAsync(FlagEvaluationIntakePath, request => request.PostAsync(payload, "application/json", "gzip")).ConfigureAwait(false);
        }
        catch (Exception)
        {
            // Neither exception messages nor response bodies are safe evaluation diagnostics.
            _log.ErrorSkipTelemetry("FeatureFlags flagevaluation send failed; dropping this batch without retry.");
        }
    }

    private void UpdateExporter(ExporterSettings exporter)
    {
        lock (_settingsLock)
        {
            if (_disposed != 0)
            {
                return;
            }

            var replacement = new LocalEndpoint(CreateLocalRequestFactory(exporter, _source == FeatureFlagsSource.RemoteConfig), exporter);
            if (_source == FeatureFlagsSource.RemoteConfig)
            {
                replacement.ProxyEndpoint = EventPlatformProxyV2;
                replacement.Discovery.TrySetResult(true);
            }
            else if (_discoveryService is NullDiscoveryService)
            {
                replacement.Discovery.TrySetResult(false);
            }

            var previous = Interlocked.Exchange(ref _localEndpoint, replacement);
            previous.Discovery.TrySetResult(false);
            if (_discoverySubscribed)
            {
                // The shared discovery callback may precede this settings callback. Subscribe
                // again to consume any result already obtained for the new immutable settings.
                _discoveryService.RemoveSubscription(_discoveryCallback);
                _discoveryService.SubscribeToChanges(_discoveryCallback);
            }
        }
    }

    private async Task SendAsync(string intakePath, Func<IApiRequest, Task<IApiResponse>> sendAsync)
    {
        if (Volatile.Read(ref _disposed) != 0)
        {
            _log.Debug<string>("Feature Flags: {IntakePath} batch dropped: event delivery has stopped", intakePath);
            return;
        }

        if (Volatile.Read(ref _directIsSticky) != 0)
        {
            await SendDirectAsync(intakePath, sendAsync).ConfigureAwait(false);
            return;
        }

        var local = Volatile.Read(ref _localEndpoint);
        var localProxyEndpoint = local.ProxyEndpoint;
        if (localProxyEndpoint is not null)
        {
            await TrySendLocalAsync(intakePath, local, localProxyEndpoint, sendAsync).ConfigureAwait(false);
            return;
        }

        if (_source == FeatureFlagsSource.Agentless)
        {
            // Endpoint replacement wakes waiters on the previous generation. Keep waiting
            // for the replacement's capabilities without extending this batch's deadline.
            var discoveryDeadline = Task.Delay(_initialDiscoveryWait);
            do
            {
                await Task.WhenAny(local.Discovery.Task, discoveryDeadline).ConfigureAwait(false);
                if (Volatile.Read(ref _disposed) != 0)
                {
                    return;
                }

                local = Volatile.Read(ref _localEndpoint);
                if (discoveryDeadline.IsCompleted)
                {
                    local.Discovery.TrySetResult(false);
                    break;
                }
            }
            while (!local.Discovery.Task.IsCompleted);
        }

        // Use the checked factory snapshot, not a newer unvalidated generation.
        localProxyEndpoint = local.ProxyEndpoint;
        if (localProxyEndpoint is not null)
        {
            await TrySendLocalAsync(intakePath, local, localProxyEndpoint, sendAsync).ConfigureAwait(false);
            return;
        }

        if (_source == FeatureFlagsSource.Agentless && _directRequestFactory is not null)
        {
            if (Interlocked.Exchange(ref _directIsSticky, 1) == 0)
            {
                _log.Debug<string>("Feature Flags: no compatible Agent EVP proxy was found; sending events directly to {Host}", _directRequestFactory.GetEndpoint(intakePath).Host);
            }

            await SendDirectAsync(intakePath, sendAsync).ConfigureAwait(false);
            return;
        }

        if (Interlocked.Exchange(ref _unavailableWarningLogged, 1) == 0)
        {
            WarnUnavailable();
        }

        _log.Debug<string>("Feature Flags: {IntakePath} batch dropped: no event delivery route is available", intakePath);
    }

    private void WarnInvalidSite()
    {
        const string Message = "Feature Flags direct event delivery is disabled because DD_SITE is not a valid DNS site suffix";
        if (_warningSink is { } warningSink)
        {
            warningSink(Message);
        }
        else
        {
            _log.Warning("Feature Flags direct event delivery is disabled because DD_SITE is not a valid DNS site suffix");
        }
    }

    private void WarnUnavailable()
    {
        const string Message = "Feature Flags event delivery is unavailable because no compatible local EVP route or direct intake credentials are available";
        if (_warningSink is { } warningSink)
        {
            warningSink(Message);
        }
        else
        {
            _log.Warning("Feature Flags event delivery is unavailable because no compatible local EVP route or direct intake credentials are available");
        }
    }

    private void UpdateAgentConfiguration(AgentConfiguration configuration)
    {
        var local = Volatile.Read(ref _localEndpoint);
        if (local.ExporterSettings is not null && !ReferenceEquals(local.ExporterSettings, configuration.DiscoverySettings))
        {
            return;
        }

        // Agentless event delivery requires the Agent to preserve the logical producer identity.
        // Older Agents can advertise EVP while silently dropping these headers, so use direct
        // intake instead unless /info explicitly advertises both forwarding capabilities.
        var advertisedEndpoint = configuration.EventPlatformProxyEndpoint;
        var endpoint = configuration.EventPlatformProxySupportsEvpOriginHeaders
                    && (string.Equals(advertisedEndpoint, EventPlatformProxyV4, StringComparison.OrdinalIgnoreCase)
                     || string.Equals(advertisedEndpoint, EventPlatformProxyV2, StringComparison.OrdinalIgnoreCase))
                           ? advertisedEndpoint
                           : null;

        local.ProxyEndpoint = endpoint;
        if (endpoint is not null)
        {
            local.UnavailableUntilUtcTicks = 0;
        }

        local.Discovery.TrySetResult(true);
    }

    private async Task TrySendLocalAsync(string intakePath, LocalEndpoint local, string localProxyEndpoint, Func<IApiRequest, Task<IApiResponse>> sendAsync)
    {
        var unavailableUntilUtcTicks = local.UnavailableUntilUtcTicks;
        var isRecoveryProbe = unavailableUntilUtcTicks != 0;
        if (isRecoveryProbe
         && (_utcNow().UtcTicks < unavailableUntilUtcTicks
          || !local.TryStartRecoveryProbe()))
        {
            if (Interlocked.Exchange(ref _unavailableWarningLogged, 1) == 0)
            {
                WarnUnavailable();
            }

            _log.Debug<string>("Feature Flags: {IntakePath} batch dropped: the Agent EVP proxy route is cooling down after a failure", intakePath);
            return;
        }

        try
        {
            await SendLocalAsync(intakePath, local, localProxyEndpoint, sendAsync).ConfigureAwait(false);
        }
        finally
        {
            if (isRecoveryProbe)
            {
                local.FinishRecoveryProbe();
            }
        }
    }

    private async Task SendLocalAsync(string intakePath, LocalEndpoint local, string localProxyEndpoint, Func<IApiRequest, Task<IApiResponse>> sendAsync)
    {
        var endpoint = local.Factory.GetEndpoint($"{localProxyEndpoint}/{intakePath}");

        try
        {
            var request = local.Factory.Create(endpoint);
            using var response = await sendAsync(request).ConfigureAwait(false);
            if (response.StatusCode is >= 200 and < 300)
            {
                local.UnavailableUntilUtcTicks = 0;
                _log.Debug<string, string, int>("Feature Flags: {IntakePath} batch accepted by the Agent EVP proxy ({ProxyEndpoint}) with HTTP {StatusCode}", intakePath, localProxyEndpoint, response.StatusCode);
                return;
            }

            // The Agent contract proves these statuses mean the proxy route did not accept the
            // payload. An upstream 403 is not safe to replay because it may have been forwarded.
            if (response.StatusCode is 404 or 405)
            {
                if (LeaveLocalRoute(local))
                {
                    _log.Debug<int>("Feature Flags: Agent EVP proxy returned HTTP {StatusCode}; replaying the unaccepted batch through direct intake", response.StatusCode);
                    await SendDirectAsync(intakePath, sendAsync).ConfigureAwait(false);
                }
                else
                {
                    LogLocalRejection(intakePath, response.StatusCode);
                }

                return;
            }

            // Other responses may have come from upstream after the Agent accepted the payload.
            // Never replay this batch, but leave the failed route for future Agentless batches.
            LeaveLocalRoute(local);
            LogLocalRejection(intakePath, response.StatusCode);
        }
        catch (Exception ex) when (ClassifyNetworkFailure(ex) is NetworkFailure.DefinitivePreSend)
        {
            if (LeaveLocalRoute(local))
            {
                _log.Debug("Feature Flags: local EVP request failed before sending; replaying the batch through direct intake");
                await SendDirectAsync(intakePath, sendAsync).ConfigureAwait(false);
            }
            else
            {
                if (intakePath == FlagEvaluationIntakePath)
                {
                    LogEvaluationNetworkFailure();
                }
                else
                {
                    _log.ErrorSkipTelemetry(ex, "Feature Flags local EVP request failed before the payload was sent; the batch is dropped without replay");
                }
            }
        }
        catch (Exception ex) when (ClassifyNetworkFailure(ex) is NetworkFailure.Ambiguous)
        {
            // The local relay may have received this payload. Switch only future payloads so the
            // current one can never be duplicated across the local and direct routes.
            LeaveLocalRoute(local);

            if (intakePath == FlagEvaluationIntakePath)
            {
                LogEvaluationNetworkFailure();
            }
            else
            {
                _log.ErrorSkipTelemetry(ex, "Feature Flags local EVP request failed ambiguously; the current event batch will not be replayed");
            }
        }
    }

    private void LogLocalRejection(string intakePath, int statusCode)
    {
        if (IsCredentialRejection(statusCode))
        {
            if (Interlocked.Exchange(ref _localCredentialWarningLogged, 1) == 0)
            {
                _log.Warning<string, int>(
                    "Feature Flags {IntakePath} events sent through the Datadog Agent were rejected with HTTP status code {StatusCode}. Check the API key, the site and any proxy that the Agent uses. Batches sent through the Agent are dropped until this is fixed. See https://docs.datadoghq.com/feature_flags/",
                    intakePath,
                    statusCode);
            }
            else
            {
                _log.Debug<string, int>("Feature Flags: {IntakePath} batch dropped: the Agent EVP proxy returned HTTP {StatusCode}", intakePath, statusCode);
            }
        }
        else if (intakePath != FlagEvaluationIntakePath)
        {
            _log.Warning<int>("Feature Flags local EVP request failed with HTTP status code {StatusCode}; the batch will not be replayed", statusCode);
        }
        else if (IsEvaluationRejection(statusCode))
        {
            switch (statusCode)
            {
                case 400:
                    _log.Error<int>("FeatureFlags flagevaluation Agent request rejected as invalid with HTTP status {StatusCode}; dropping this batch without retry.", statusCode);
                    break;
                case 413:
                    _log.Error<int>("FeatureFlags flagevaluation Agent request rejected as too large with HTTP status {StatusCode}; dropping this batch without retry.", statusCode);
                    break;
                default:
                    _log.Error<int>("FeatureFlags flagevaluation Agent request rejected with HTTP status {StatusCode}; dropping this batch without retry.", statusCode);
                    break;
            }
        }
        else
        {
            _log.ErrorSkipTelemetry<int>("FeatureFlags flagevaluation Agent request failed with HTTP status {StatusCode}; dropping this batch without retry.", statusCode);
        }
    }

    private void LogEvaluationNetworkFailure()
    {
        // Network exceptions may include customer-controlled data. Keep them out of logs.
        _log.ErrorSkipTelemetry("FeatureFlags flagevaluation request failed; see https://docs.datadoghq.com/tracing/troubleshooting/connection_errors/?code-lang=dotnet");
    }

    private bool LeaveLocalRoute(LocalEndpoint local)
    {
        if (_source != FeatureFlagsSource.Agentless)
        {
            return false;
        }

        if (_directRequestFactory is not null)
        {
            Interlocked.Exchange(ref _directIsSticky, 1);
            return true;
        }

        var unavailableUntil = _utcNow().Add(_routeRecoveryCooldown).UtcTicks;
        local.UnavailableUntilUtcTicks = unavailableUntil;
        return false;
    }

    private async Task SendDirectAsync(string intakePath, Func<IApiRequest, Task<IApiResponse>> sendAsync)
    {
        var directFactory = _directRequestFactory;
        // The local send can outlive the bounded shutdown wait. Its continuation must not
        // start a new fallback request after the transport has been disposed.
        if (Volatile.Read(ref _disposed) != 0 || directFactory is null)
        {
            _log.Debug<string>("Feature Flags: {IntakePath} batch dropped: event delivery has stopped", intakePath);
            return;
        }

        var endpoint = directFactory.GetEndpoint(intakePath);
        try
        {
            var request = directFactory.Create(endpoint);
            using var response = await sendAsync(request).ConfigureAwait(false);
            if (response.StatusCode is >= 200 and < 300)
            {
                _log.Debug<string, int>("Feature Flags: {IntakePath} batch accepted by the Datadog intake with HTTP {StatusCode}", intakePath, response.StatusCode);
            }
            else
            {
                LogDirectRejection(intakePath, endpoint, response.StatusCode);
            }
        }
        catch (Exception ex)
        {
            // Direct intake is terminal: never loop a failed direct request back through the Agent.
            if (intakePath == FlagEvaluationIntakePath)
            {
                LogEvaluationNetworkFailure();
            }
            else
            {
                _log.ErrorSkipTelemetry(ex, "Feature Flags direct EVP request failed; delivery is unconfirmed and the batch will not be replayed");
            }
        }
    }

    private void LogDirectRejection(string intakePath, Uri endpoint, int statusCode)
    {
        if (IsCredentialRejection(statusCode))
        {
            if (Interlocked.Exchange(ref _directCredentialWarningLogged, 1) == 0)
            {
                _log.Warning<string, string, int>(
                    "Feature Flags {IntakePath} events were rejected by {Host} with HTTP status code {StatusCode}. Check DD_API_KEY and DD_SITE, and allow outbound HTTPS to this host. Events are dropped until this is fixed. See https://docs.datadoghq.com/feature_flags/",
                    intakePath,
                    endpoint.Host,
                    statusCode);
            }
            else
            {
                _log.Debug<string, int>("Feature Flags: {IntakePath} batch dropped: the Datadog intake returned HTTP {StatusCode}", intakePath, statusCode);
            }

            return;
        }

        const string InvalidMessage = "Feature Flags direct EVP request to {IntakePath} was rejected as invalid with HTTP status code {StatusCode} after 1 attempt; the batch will not be replayed. See https://docs.datadoghq.com/feature_flags/";
        const string TooLargeMessage = "Feature Flags direct EVP request to {IntakePath} was rejected as too large with HTTP status code {StatusCode} after 1 attempt; the batch will not be replayed. See https://docs.datadoghq.com/feature_flags/";
        // Keeps the earlier text and placeholder name, so existing Error Tracking groups stay the same.
        const string FailedMessage = "Feature Flags direct EVP request to {Endpoint} failed with HTTP status code {StatusCode} after 1 attempt; the batch will not be replayed. See https://docs.datadoghq.com/feature_flags/";
        if (statusCode == 400)
        {
            _log.Error<string, int>(InvalidMessage, intakePath, statusCode);
        }
        else if (intakePath == FlagEvaluationIntakePath && statusCode == 413)
        {
            _log.Error<string, int>(TooLargeMessage, intakePath, statusCode);
        }
        else if (intakePath == FlagEvaluationIntakePath && IsEvaluationRejection(statusCode))
        {
            _log.Error<string, int>(FailedMessage, intakePath, statusCode);
        }
        else
        {
            _log.ErrorSkipTelemetry<string, int>(FailedMessage, intakePath, statusCode);
        }
    }

    // Snapshot the factory together with its capabilities: a send can finish on the old Agent,
    // but must never use its capabilities with the replacement Agent's factory.
    private sealed class LocalEndpoint(IApiRequestFactory factory, ExporterSettings? exporterSettings)
    {
        private string? _proxyEndpoint;
        private long _unavailableUntilUtcTicks;
        private int _recoveryProbeInProgress;

        public IApiRequestFactory Factory { get; } = factory;

        public ExporterSettings? ExporterSettings { get; } = exporterSettings;

        public TaskCompletionSource<bool> Discovery { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public long UnavailableUntilUtcTicks
        {
            get => Interlocked.Read(ref _unavailableUntilUtcTicks);
            set => Interlocked.Exchange(ref _unavailableUntilUtcTicks, value);
        }

        public string? ProxyEndpoint
        {
            get => Volatile.Read(ref _proxyEndpoint);
            set => Volatile.Write(ref _proxyEndpoint, value);
        }

        public bool TryStartRecoveryProbe() => Interlocked.CompareExchange(ref _recoveryProbeInProgress, 1, 0) == 0;

        public void FinishRecoveryProbe() => Interlocked.Exchange(ref _recoveryProbeInProgress, 0);
    }
}
