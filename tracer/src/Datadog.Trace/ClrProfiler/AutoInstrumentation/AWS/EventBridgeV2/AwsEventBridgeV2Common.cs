// <copyright file="AwsEventBridgeV2Common.cs" company="Datadog">
// Unless explicitly stated otherwise all files in this repository are licensed under the Apache 2 License.
// This product includes software developed at Datadog (https://www.datadoghq.com/). Copyright 2017 Datadog, Inc.
// </copyright>

#nullable enable

using System;
using Datadog.Trace.Configuration;
using Datadog.Trace.Logging;
using Datadog.Trace.Tagging;
using Datadog.Trace.Util;

namespace Datadog.Trace.ClrProfiler.AutoInstrumentation.AWS.EventBridgeV2
{
    internal static class AwsEventBridgeV2Common
    {
        internal const string AssemblyName = "AWSSDK.EventBridgeV2";
        internal const string ClientTypeName = "Amazon.EventBridgeV2.AmazonEventBridgeV2Client";
        internal const string MinimumVersion = "4.0.0";
        internal const string MaximumVersion = "4.*.*";
        internal const string IntegrationName = nameof(IntegrationId.AwsEventBridgeV2);

        internal const string PutEventsOperation = "PutEvents";
        internal const string PutRawEventsOperation = "PutRawEvents";

        private const string DatadogAwsEventBridgeV2ServiceName = "aws-eventbridgev2";
        private const string EventBridgeV2ServiceName = "EventBridgeV2";
        private const string OperationNameV0 = "eventbridgev2.request";
        private const string OperationNameV1Request = "aws.eventbridgev2.request";
        private const string OperationNameV1Send = "aws.eventbridgev2.send";
        private const string EventBusResourcePrefix = "event-busv2";

        private const IntegrationId IntegrationId = Configuration.IntegrationId.AwsEventBridgeV2;
        private static readonly IDatadogLogger Log = DatadogLogging.GetLoggerFor(typeof(AwsEventBridgeV2Common));
        private static readonly char[] ArnSeparator = { ':' };

        public static Scope? CreateScope(Tracer tracer, string operation, string? eventBusArn, out AwsEventBridgeV2Tags? tags)
        {
            tags = null;

            var perTraceSettings = tracer.CurrentTraceSettings;
            if (!perTraceSettings.Settings.IsIntegrationEnabled(IntegrationId) || !perTraceSettings.Settings.IsIntegrationEnabled(AwsConstants.IntegrationId))
            {
                return null;
            }

            Scope? scope = null;
            try
            {
                tags = new AwsEventBridgeV2Tags();
                var (serviceName, serviceNameSource) = perTraceSettings.GetServiceNameMetadata(DatadogAwsEventBridgeV2ServiceName);
                var operationName = GetOperationName(tracer, operation);
                scope = tracer.StartActiveInternal(operationName, tags: tags, serviceName: serviceName, serviceNameSource: serviceNameSource);
                var span = scope.Span;

                span.Type = SpanTypes.Http;
                span.ResourceName = $"{EventBridgeV2ServiceName}.{operation}";

                tags.Service = EventBridgeV2ServiceName;
                tags.Operation = operation;

                if (!StringUtil.IsNullOrEmpty(eventBusArn))
                {
                    tags.EventBusArn = eventBusArn;
                    tags.EventBusName = GetEventBusName(eventBusArn);
                }

                tags.SetAnalyticsSampleRate(IntegrationId, perTraceSettings.Settings, enabledWithGlobalSetting: false);
                tracer.TracerManager.Telemetry.IntegrationGeneratedSpan(IntegrationId);
            }
            catch (Exception ex)
            {
                Log.Error(ex, "Error creating or populating scope.");
            }

            return scope;
        }

        internal static string GetOperationName(Tracer tracer, string operation)
        {
            if (tracer.CurrentTraceSettings.Schema.Version == SchemaVersion.V0)
            {
                return OperationNameV0;
            }

            return operation is PutEventsOperation or PutRawEventsOperation
                       ? OperationNameV1Send
                       : OperationNameV1Request;
        }

        // arn:<partition>:events:<region>:<account>:event-busv2/<bus-name>/<bus-id>
        internal static string? GetEventBusName(string? eventBusArn)
        {
            if (StringUtil.IsNullOrEmpty(eventBusArn))
            {
                return null;
            }

            var arnParts = eventBusArn.Split(ArnSeparator, 6);
            if (arnParts.Length != 6)
            {
                return null;
            }

            var resourceParts = arnParts[5].Split('/');
            if (resourceParts.Length < 2 || resourceParts[0] != EventBusResourcePrefix || resourceParts[1].Length == 0)
            {
                return null;
            }

            return resourceParts[1];
        }

        internal static string GetOperationFromRequestTypeName(string requestTypeName)
        {
            const string suffix = "Request";
            return requestTypeName.EndsWith(suffix, StringComparison.Ordinal)
                       ? requestTypeName.Substring(0, requestTypeName.Length - suffix.Length)
                       : requestTypeName;
        }

        internal static class OperationNameCache<TRequest>
        {
            internal static readonly string Value = GetOperationFromRequestTypeName(typeof(TRequest).Name);
        }
    }
}
