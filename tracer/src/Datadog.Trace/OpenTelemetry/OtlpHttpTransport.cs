// <copyright file="OtlpHttpTransport.cs" company="Datadog">
// Unless explicitly stated otherwise all files in this repository are licensed under the Apache 2 License.
// This product includes software developed at Datadog (https://www.datadoghq.com/). Copyright 2017 Datadog, Inc.
// </copyright>

#nullable enable

using System;
#if NETCOREAPP3_1_OR_GREATER
using System.Collections.Generic;
using System.Net;
using System.Net.Http;
#endif
#if NET6_0_OR_GREATER
using Datadog.Trace.Agent.StreamFactories;
#endif
using Datadog.Trace.Configuration;
using Datadog.Trace.Logging;
using Datadog.Trace.Util;
#if NETCOREAPP3_1_OR_GREATER
using Datadog.Trace.Vendors.OpenTelemetry.Exporter.OpenTelemetryProtocol.Implementation;
using Datadog.Trace.Vendors.OpenTelemetry.Exporter.OpenTelemetryProtocol.Implementation.ExportClient;
#endif

namespace Datadog.Trace.OpenTelemetry;

/// <summary>
/// Shared transport helpers for the OTLP exporters (traces, metrics, and logs),
/// including support for <c>unix://</c> (Unix Domain Socket) endpoints.
/// </summary>
internal static class OtlpHttpTransport
{
#if NETCOREAPP3_1_OR_GREATER
    private static readonly IDatadogLogger Log = DatadogLogging.GetLoggerFor(typeof(OtlpHttpTransport));
#endif

    /// <summary>
    /// Gets a value indicating whether the OTLP endpoint is a <c>unix://</c> Unix Domain Socket endpoint.
    /// </summary>
    public static bool IsUnixDomainSocket(Uri endpoint)
        => endpoint.OriginalString.StartsWith(ExporterSettings.UnixDomainSocketPrefix, StringComparison.OrdinalIgnoreCase);

    /// <summary>
    /// Gets the socket path from a <c>unix:///path/to/socket.sock</c> endpoint.
    /// </summary>
    public static string GetUnixDomainSocketPath(Uri endpoint) => endpoint.PathAndQuery;

    /// <summary>
    /// Gets the URI to use for OTLP requests. <c>HttpClient</c> only accepts http(s) URIs,
    /// so for <c>unix://</c> endpoints (where the socket path is used to open the connection instead)
    /// this returns <c>http://localhost</c>, with the <paramref name="signalPath"/> (e.g. <c>/v1/logs</c>)
    /// appended for the HTTP protocols. gRPC clients append the service path themselves.
    /// Other endpoints are returned unchanged.
    /// </summary>
    public static Uri GetRequestEndpoint(Uri endpoint, OtlpProtocol protocol, string signalPath)
    {
        if (!IsUnixDomainSocket(endpoint))
        {
            return endpoint;
        }

        return protocol switch
        {
            OtlpProtocol.HttpProtobuf or OtlpProtocol.HttpJson => new Uri(UriHelpers.Combine("http://localhost", signalPath)),
            _ => new("http://localhost"),
        };
    }

#if NETCOREAPP3_1_OR_GREATER
    /// <summary>
    /// Gets the URI to use for OTLP requests sent with an <see cref="HttpClient"/> created by <see cref="CreateHttpClient"/>.
    /// See <see cref="GetRequestEndpoint"/>.
    /// </summary>
    public static Uri GetHttpClientRequestEndpoint(Uri endpoint, OtlpProtocol protocol, string signalPath)
#if NET6_0_OR_GREATER
        => GetRequestEndpoint(endpoint, protocol, signalPath);
#else
        // HttpClient can't connect to a Unix Domain Socket on this runtime, so keep the unix:// endpoint
        // so that requests are rejected, instead of sending them to http://localhost over TCP
        => endpoint;
#endif

    /// <summary>
    /// Logs the failed exports that the vendored export clients only log when
    /// <see cref="OpenTelemetryProtocolExporterEventSource.IsEnabled"/> returns <c>true</c>: an unsuccessful
    /// status code, or (for gRPC) a non-transient <see cref="HttpRequestException"/>.
    /// </summary>
    /// <param name="response">The response returned by the export client</param>
    /// <param name="endpoint">The configured OTLP endpoint</param>
    public static void LogFailedHttpRequest(ExportClientResponse? response, Uri endpoint)
    {
        if (GetUnloggedHttpRequestException(response) is { } exception)
        {
            OpenTelemetryProtocolExporterEventSource.Log.HttpRequestFailed(endpoint, response: null, exception);
        }
    }

    internal static HttpRequestException? GetUnloggedHttpRequestException(ExportClientResponse? response)
        => response switch
        {
            // The collector returned an unsuccessful status code (StatusCode is null when the request failed to send)
            ExportClientHttpResponse { Success: false, StatusCode: not null, Exception: HttpRequestException ex } => ex,
            // A non-transient HttpRequestException (transient errors have a Status, and are logged by the client)
            ExportClientGrpcResponse { Success: false, Status: null, Exception: HttpRequestException ex } => ex,
            _ => null,
        };

    /// <summary>
    /// Creates an <see cref="HttpClient"/> for sending OTLP requests to <paramref name="endpoint"/>.
    /// For <c>unix://</c> endpoints, connections are opened to the Unix Domain Socket (on .NET 6+), and requests
    /// should be sent to the URI returned by <see cref="GetHttpClientRequestEndpoint"/>.
    /// Requests made by the client are never traced.
    /// </summary>
    /// <param name="endpoint">The configured OTLP endpoint</param>
    /// <param name="timeout">The client timeout, or <c>null</c> to use the <see cref="HttpClient"/> default</param>
    /// <param name="headers">Headers to add to every request</param>
    public static HttpClient CreateHttpClient(Uri endpoint, TimeSpan? timeout, IEnumerable<KeyValuePair<string, string>> headers)
    {
        var httpClient = new HttpClient(CreateHandler(endpoint));
        if (timeout is { } timeoutValue)
        {
            httpClient.Timeout = timeoutValue;
        }

        foreach (var header in headers)
        {
            httpClient.DefaultRequestHeaders.Add(header.Key, header.Value);
        }

        httpClient.DefaultRequestHeaders.Add(HttpHeaderNames.TracingEnabled, "false");
        return httpClient;
    }

#if NET6_0_OR_GREATER
    internal static SocketsHttpHandler CreateHandler(Uri endpoint)
    {
        var handler = new SocketsHttpHandler
        {
            AutomaticDecompression = DecompressionMethods.GZip | DecompressionMethods.Deflate
        };

        if (IsUnixDomainSocket(endpoint))
        {
            // Connections always go to the socket, so never use a proxy. Otherwise, if HTTP_PROXY applies to
            // localhost, requests are sent in proxy form, and gRPC sends a CONNECT request instead of HTTP/2
            handler.UseProxy = false;
            var socketPath = GetUnixDomainSocketPath(endpoint);
            Log.Information("Creating OTLP HttpClient for Unix Domain Socket: {SocketPath}", socketPath);
            var streamFactory = new UnixDomainSocketStreamFactory(socketPath);
            handler.ConnectCallback = async (_, cancellationToken) => await streamFactory.GetBidirectionalStreamAsync(cancellationToken).ConfigureAwait(false);
        }

        return handler;
    }
#else
    private static HttpClientHandler CreateHandler(Uri endpoint)
    {
        if (IsUnixDomainSocket(endpoint))
        {
            Log.Warning("OTLP export over Unix Domain Sockets requires .NET 6 or later. Requests to {Endpoint} will fail.", UriHelpers.CleanUri(endpoint, removeScheme: false, tryRemoveIds: false));
        }

        return new HttpClientHandler();
    }
#endif
#endif
}
