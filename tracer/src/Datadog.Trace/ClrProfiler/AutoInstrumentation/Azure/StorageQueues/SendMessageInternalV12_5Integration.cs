// <copyright file="SendMessageInternalV12_5Integration.cs" company="Datadog">
// Unless explicitly stated otherwise all files in this repository are licensed under the Apache 2 License.
// This product includes software developed at Datadog (https://www.datadoghq.com/). Copyright 2017 Datadog, Inc.
// </copyright>

#nullable enable

using System;
using System.ComponentModel;
using System.Threading;
using Datadog.Trace.ClrProfiler.CallTarget;
using Datadog.Trace.Configuration;
using Datadog.Trace.DuckTyping;

namespace Datadog.Trace.ClrProfiler.AutoInstrumentation.Azure.StorageQueues;

/// <summary>
/// Azure.Storage.Queues QueueClient.SendMessageInternal calltarget instrumentation for 12.5 and 12.6.
/// </summary>
[InstrumentMethod(
    AssemblyName = "Azure.Storage.Queues",
    TypeName = "Azure.Storage.Queues.QueueClient",
    MethodName = "SendMessageInternal",
    ReturnTypeName = "System.Threading.Tasks.Task`1[Azure.Response`1[Azure.Storage.Queues.Models.SendReceipt]]",
    ParameterTypeNames = new[] { "System.BinaryData", "System.Nullable`1[System.TimeSpan]", "System.Nullable`1[System.TimeSpan]", ClrNames.Bool, ClrNames.CancellationToken },
    MinimumVersion = "12.5.0",
    MaximumVersion = "12.6.*",
    IntegrationName = AzureStorageQueuesCommon.IntegrationName)]
[Browsable(false)]
[EditorBrowsable(EditorBrowsableState.Never)]
public sealed class SendMessageInternalV12_5Integration
{
    internal static CallTargetState OnMethodBegin<TTarget, TMessage>(
        TTarget instance,
        TMessage message,
        TimeSpan? visibilityTimeout,
        TimeSpan? timeToLive,
        bool async,
        CancellationToken cancellationToken)
        where TTarget : IQueueClient, IDuckType
        => SendMessageInternalIntegration.OnMethodBegin(instance, message, visibilityTimeout, timeToLive, async, cancellationToken, operationName: null);

    internal static CallTargetReturn<TReturn?> OnMethodEnd<TTarget, TReturn>(TTarget instance, TReturn? returnValue, Exception? exception, in CallTargetState state)
        => SendMessageInternalIntegration.OnMethodEnd(instance, returnValue, exception, in state);

    internal static TResponse OnAsyncMethodEnd<TTarget, TResponse>(TTarget instance, TResponse response, Exception? exception, in CallTargetState state)
        => SendMessageInternalIntegration.OnAsyncMethodEnd(instance, response, exception, in state);
}
