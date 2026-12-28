// <copyright file="OpenTelemetryProtocolExporterEventSource.cs" company="Datadog">
// Unless explicitly stated otherwise all files in this repository are licensed under the Apache 2 License.
// This product includes software developed at Datadog (https://www.datadoghq.com/). Copyright 2017 Datadog, Inc.
// </copyright>

#nullable enable

using System;
using System.Diagnostics.Tracing;
#if NET5_0_OR_GREATER
using System.Net;
#endif
#if NETCOREAPP
using System.Net.Http;
#endif
using Datadog.Trace.Logging;
using Datadog.Trace.Util;
#if NETCOREAPP3_1_OR_GREATER
using Datadog.Trace.Vendors.OpenTelemetry.Exporter.OpenTelemetryProtocol.Implementation.ExportClient.Grpc;
#endif

namespace Datadog.Trace.Vendors.OpenTelemetry.Exporter.OpenTelemetryProtocol.Implementation
{
    /// <summary>
    /// Replacement for the vendored OpenTelemetry EventSource. We don't emit EventSource events;
    /// instead, the events raised by the vendored export clients are written to the Datadog logs
    /// so that export failures (e.g. an unreachable collector) are visible to customers.
    /// </summary>
    internal sealed class OpenTelemetryProtocolExporterEventSource
    {
        private const string TroubleshootingMessage = "If the error isn't transient, please check https://docs.datadoghq.com/tracing/troubleshooting/connection_errors/?code-lang=dotnet for guidance.";
        private static readonly IDatadogLogger DatadogLog = DatadogLogging.GetLoggerFor<OpenTelemetryProtocolExporterEventSource>();

        public static OpenTelemetryProtocolExporterEventSource Log { get; } = new OpenTelemetryProtocolExporterEventSource();

        // The vendored export clients only use this to decide whether to read the response body of a failed
        // request before calling HttpRequestFailed. That read isn't bounded by the export timeout (the HTTP
        // client only reads the response headers within the timeout), so a stalled collector could block the
        // export indefinitely. Instead, the exporters log these failures without the body, using
        // OtlpHttpTransport.LogFailedHttpRequest.
        public bool IsEnabled(EventLevel level, EventKeywords keywords) => false;

        public void FailedToReachCollector(Uri endpoint, Exception ex)
        {
#if NETCOREAPP
            var isNetworkError = ex is HttpRequestException;
#else
            var isNetworkError = false; // the vendored export clients are only used on .NET Core
#endif
            if (isNetworkError)
            {
                // Network errors are expected in some environments, so don't send them to telemetry
                DatadogLog.ErrorSkipTelemetry(ex, "Failed to send OTLP request to {Endpoint}. " + TroubleshootingMessage, Clean(endpoint));
            }
            else
            {
                DatadogLog.Error(ex, "Unexpected error sending OTLP request to {Endpoint}.", Clean(endpoint));
            }
        }

        public void ExportMethodException(Exception ex, bool isRetry = false)
        {
            DatadogLog.Error(ex, "Unexpected error in OTLP export method.");
        }

        public void ReceivedRpcRetryDelay(TimeSpan delay)
        {
        }

        public void ReceivedRpcRetryDelayHasExpiredDeadlineWasReached(TimeSpan delay, TimeSpan deadline)
        {
        }

        public void RetryDelayCancellationRequested()
        {
        }

        public void RetryDelayException(Exception ex)
        {
        }

        public void CouldNotReadGrpcStatusDetails(string grpcStatusDetailsHeader)
        {
            DatadogLog.Debug("Could not read OTLP gRPC status details header {Header}.", grpcStatusDetailsHeader);
        }

        public void ResponseDeserializationFailed(Uri endpoint)
        {
            DatadogLog.Warning("Failed to deserialize the OTLP gRPC response from {Endpoint}.", Clean(endpoint));
        }

        public void ExportSuccess(Uri endpoint, string message)
        {
        }

        public void ExportFailure(Uri endpoint, string message, object status)
        {
#if NETCOREAPP3_1_OR_GREATER
            if (status is Status { StatusCode: StatusCode.InvalidArgument })
            {
                // The collector rejected the payload, which indicates a bug in our serialization
                DatadogLog.Error("OTLP export to {Endpoint} failed: {Message} {Status}", Clean(endpoint), message, status.ToString());
                return;
            }
#endif

            DatadogLog.ErrorSkipTelemetry("OTLP export to {Endpoint} failed: {Message} {Status}", Clean(endpoint), message, status.ToString());
        }

        public void TransientHttpError(Uri endpoint, Exception ex)
        {
            DatadogLog.ErrorSkipTelemetry(ex, "Transient error sending OTLP request to {Endpoint}. " + TroubleshootingMessage, Clean(endpoint));
        }

        // The vendored export clients never call this, because IsEnabled returns false; the exporters
        // call it instead via OtlpHttpTransport.LogFailedHttpRequest, without a response body.
        public void HttpRequestFailed(Uri endpoint, string? response, Exception ex)
        {
#if NET5_0_OR_GREATER
            if (ex is HttpRequestException { StatusCode: HttpStatusCode.BadRequest })
            {
                // A 400 indicates a bug in our payload, so don't skip telemetry
                DatadogLog.Error(ex, "OTLP request to {Endpoint} failed with Bad Request (400).", Clean(endpoint));
                return;
            }
#endif

            DatadogLog.ErrorSkipTelemetry(ex, "OTLP request to {Endpoint} failed.", Clean(endpoint));
        }

        public void OperationUnexpectedlyCanceled(Uri endpoint, Exception ex)
        {
            DatadogLog.ErrorSkipTelemetry(ex, "OTLP request to {Endpoint} was unexpectedly canceled.", Clean(endpoint));
        }

        public void RequestTimedOut(Uri endpoint, Exception ex)
        {
            DatadogLog.ErrorSkipTelemetry(ex, "OTLP request to {Endpoint} timed out. " + TroubleshootingMessage, Clean(endpoint));
        }

        public void GrpcRetryDelayParsingFailed(string? grpcStatusDetailsHeader, Exception ex)
        {
            DatadogLog.Debug(ex, "Failed to parse the OTLP gRPC retry delay from {Header}.", grpcStatusDetailsHeader);
        }

        public void BufferExceededMaxSize(string signalType, int bufferSize)
        {
            DatadogLog.Warning<string, int>("Dropping OTLP {SignalType} payload: serialized size exceeds the maximum buffer size of {BufferSize} bytes.", signalType, bufferSize);
        }

        public void BufferResizeFailedDueToMemory(string signalType)
        {
            DatadogLog.Warning("Dropping OTLP {SignalType} payload: failed to resize the serialization buffer due to insufficient memory.", signalType);
        }

        // Endpoints may contain credentials (e.g. in the query string), so never log them as-is
        private static string Clean(Uri endpoint) => UriHelpers.CleanUri(endpoint, removeScheme: false, tryRemoveIds: false);
    }
}
