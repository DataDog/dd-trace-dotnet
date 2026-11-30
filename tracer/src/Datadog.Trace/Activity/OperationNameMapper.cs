// <copyright file="OperationNameMapper.cs" company="Datadog">
// Unless explicitly stated otherwise all files in this repository are licensed under the Apache 2 License.
// This product includes software developed at Datadog (https://www.datadoghq.com/). Copyright 2017 Datadog, Inc.
// </copyright>

#nullable enable
using System;
using Datadog.Trace.SourceGenerators;
using Datadog.Trace.Tagging;

namespace Datadog.Trace.Activity
{
    /// <summary>
    /// Helper class to map <see cref="SpanKinds"/> and various tags on an <c>Activity</c> or OpenTelemetry Span to a <see cref="TraceSpan.OperationName"/>.
    /// </summary>
    internal static class OperationNameMapper
    {
        [TestingOnly]
        internal static void MapToOperationName(TraceSpan span)
        {
            if (!string.IsNullOrEmpty(span.OperationName))
            {
                return; // if OperationName has a value it means there was an "operation.name" tag
            }

            if (span.Tags is not OpenTelemetryTags tags)
            {
                // while span.Tags can be something other than OpenTelemetryTags the
                // ActivityHandlerCommon.StartActivity requires its "Tags" type to be
                // OpenTelemetryTags to ensure that for all Activity objects that we
                // process will be able to be mapped correctly.
                return;
            }

            span.OperationName = GetOperationName(tags);
        }

        internal static string GetOperationName(OpenTelemetryTags tags)
        {
            var httpRequestMethod = tags.GetTag("http.request.method");
            if (!string.IsNullOrEmpty(httpRequestMethod))
            {
                if (tags.SpanKind == SpanKinds.Server)
                {
                    // IsHttpServer
                    return "http.server.request";
                }

                if (tags.SpanKind == SpanKinds.Client)
                {
                    // IsHttpClient
                    return "http.client.request";
                }
            }

            if (tags.SpanKind == SpanKinds.Client && tags.GetTag("db.system") is { Length: > 0 } dbSystem)
            {
                // IsDatabase
                return $"{StringUtil.ToLowerInvariant(dbSystem)}.query";
            }

            if (tags.SpanKind is SpanKinds.Client or SpanKinds.Server or SpanKinds.Producer or SpanKinds.Consumer
                && tags.GetTag(Tags.MessagingSystem) is { Length: > 0 } messagingSystem
                && tags.GetTag(Tags.MessagingOperation) is { Length: > 0 } messagingOperation)
            {
                // IsMessaging
                return StringUtil.ToLowerInvariant($"{messagingSystem}.{messagingOperation}");
            }

            var rpcSystem = tags.GetTag(Tags.RpcSystem);
            if (!StringUtil.IsNullOrEmpty(rpcSystem))
            {
                if (tags.SpanKind == SpanKinds.Client && string.Equals(rpcSystem, "aws-api", StringComparison.OrdinalIgnoreCase))
                {
                    // IsAwsClient
                    var service = StringUtil.ToLowerInvariant(tags.GetTag(Tags.RpcService));
                    return !StringUtil.IsNullOrEmpty(service) ? $"aws.{service}.request" : "aws.client.request";
                }

                if (tags.SpanKind == SpanKinds.Client)
                {
                    // IsRpcClient
                    return $"{StringUtil.ToLowerInvariant(rpcSystem)}.client.request";
                }

                if (tags.SpanKind == SpanKinds.Server)
                {
                    // IsRpcServer
                    return $"{StringUtil.ToLowerInvariant(rpcSystem)}.server.request";
                }
            }

            if (tags.SpanKind == SpanKinds.Server && tags.GetTag("faas.trigger") is { Length: > 0 } faasTrigger)
            {
                // IsFaasServer
                return $"{StringUtil.ToLowerInvariant(faasTrigger)}.invoke";
            }

            if (tags.SpanKind == SpanKinds.Client
             && tags.GetTag("faas.invoked_provider") is { Length: > 0 } faasInvokedProvider
             && tags.GetTag("faas.invoked_name") is { Length: > 0 } faasInvokedName)
            {
                // IsFaasClient
                return StringUtil.ToLowerInvariant($"{faasInvokedProvider}.{faasInvokedName}.invoke");
            }

            if (tags.SpanKind == SpanKinds.Server && !StringUtil.IsNullOrEmpty(tags.GetTag("graphql.operation.type")))
            {
                // IsGraphQLServer
                return "graphql.server.request";
            }

            if (tags.SpanKind == SpanKinds.Server)
            {
                // IsGenericServer
                var name = tags.GetTag("network.protocol.name");
                return !StringUtil.IsNullOrEmpty(name) ? $"{StringUtil.ToLowerInvariant(name)}.server.request" : "server.request";
            }

            if (tags.SpanKind == SpanKinds.Client)
            {
                // IsGenericClient
                var name = tags.GetTag("network.protocol.name");
                return !StringUtil.IsNullOrEmpty(name) ? $"{StringUtil.ToLowerInvariant(name)}.client.request" : "client.request";
            }

            // when there is no SpanKind defined (possible on Activity objects without "Kind")
            // fallback to using "internal" for the name.
            return !StringUtil.IsNullOrEmpty(tags.SpanKind) ? StringUtil.ToLowerInvariant(tags.SpanKind) : SpanKinds.Internal;
        }
    }
}
