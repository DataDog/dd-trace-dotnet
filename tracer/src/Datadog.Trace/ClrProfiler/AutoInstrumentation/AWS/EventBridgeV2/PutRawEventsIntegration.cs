// <copyright file="PutRawEventsIntegration.cs" company="Datadog">
// Unless explicitly stated otherwise all files in this repository are licensed under the Apache 2 License.
// This product includes software developed at Datadog (https://www.datadoghq.com/). Copyright 2017 Datadog, Inc.
// </copyright>

#nullable enable

using System;
using System.ComponentModel;
using Datadog.Trace.ClrProfiler.CallTarget;
using Datadog.Trace.DuckTyping;
using Datadog.Trace.Propagators;

namespace Datadog.Trace.ClrProfiler.AutoInstrumentation.AWS.EventBridgeV2;

/// <summary>
/// AWSSDK.EventBridgeV2 PutRawEvents CallTarget instrumentation
/// </summary>
[InstrumentMethod(
    AssemblyName = AwsEventBridgeV2Common.AssemblyName,
    TypeName = AwsEventBridgeV2Common.ClientTypeName,
    MethodName = "PutRawEvents",
    ReturnTypeName = "Amazon.EventBridgeV2.Model.PutRawEventsResponse",
    ParameterTypeNames = ["Amazon.EventBridgeV2.Model.PutRawEventsRequest"],
    MinimumVersion = AwsEventBridgeV2Common.MinimumVersion,
    MaximumVersion = AwsEventBridgeV2Common.MaximumVersion,
    IntegrationName = AwsEventBridgeV2Common.IntegrationName)]
[Browsable(false)]
[EditorBrowsable(EditorBrowsableState.Never)]
public sealed class PutRawEventsIntegration
{
    internal static CallTargetState OnMethodBegin<TTarget, TPutRawEventsRequest>(TTarget instance, TPutRawEventsRequest request)
        where TPutRawEventsRequest : IAmazonEventBridgeV2PutRequest, IDuckType
    {
        if (request.Instance is null)
        {
            return CallTargetState.GetDefault();
        }

        var tracer = Tracer.Instance;
        var scope = AwsEventBridgeV2Common.CreateScope(tracer, AwsEventBridgeV2Common.PutRawEventsOperation, request.EventBusArn, out _);
        if (scope?.Span.Context is { } context)
        {
            ContextPropagation.InjectIntoPutRawEvents(tracer, request, new PropagationContext(context, Baggage.Current));
        }

        return new CallTargetState(scope);
    }

    internal static CallTargetReturn<TResponse> OnMethodEnd<TTarget, TResponse>(TTarget instance, TResponse response, Exception exception, in CallTargetState state)
    {
        state.Scope.DisposeWithException(exception);
        return new CallTargetReturn<TResponse>(response);
    }
}
