// <copyright file="PutEventsAsyncIntegration.cs" company="Datadog">
// Unless explicitly stated otherwise all files in this repository are licensed under the Apache 2 License.
// This product includes software developed at Datadog (https://www.datadoghq.com/). Copyright 2017 Datadog, Inc.
// </copyright>

#nullable enable

using System;
using System.ComponentModel;
using System.Threading;
using Datadog.Trace.ClrProfiler.CallTarget;
using Datadog.Trace.DuckTyping;
using Datadog.Trace.Propagators;

namespace Datadog.Trace.ClrProfiler.AutoInstrumentation.AWS.EventBridgeV2;

/// <summary>
/// AWSSDK.EventBridgeV2 PutEventsAsync CallTarget instrumentation
/// </summary>
[InstrumentMethod(
    AssemblyName = AwsEventBridgeV2Common.AssemblyName,
    TypeName = AwsEventBridgeV2Common.ClientTypeName,
    MethodName = "PutEventsAsync",
    ReturnTypeName = "System.Threading.Tasks.Task`1[Amazon.EventBridgeV2.Model.PutEventsResponse]",
    ParameterTypeNames = ["Amazon.EventBridgeV2.Model.PutEventsRequest", ClrNames.CancellationToken],
    MinimumVersion = AwsEventBridgeV2Common.MinimumVersion,
    MaximumVersion = AwsEventBridgeV2Common.MaximumVersion,
    IntegrationName = AwsEventBridgeV2Common.IntegrationName)]
[Browsable(false)]
[EditorBrowsable(EditorBrowsableState.Never)]
public sealed class PutEventsAsyncIntegration
{
    internal static CallTargetState OnMethodBegin<TTarget, TPutEventsRequest>(TTarget instance, TPutEventsRequest request, CancellationToken cancellationToken)
        where TPutEventsRequest : IAmazonEventBridgeV2PutRequest, IDuckType
    {
        if (request.Instance is null)
        {
            return CallTargetState.GetDefault();
        }

        var tracer = Tracer.Instance;
        var scope = AwsEventBridgeV2Common.CreateScope(tracer, AwsEventBridgeV2Common.PutEventsOperation, request.EventBusArn, out _);
        if (scope?.Span is { } span)
        {
            ContextPropagation.InjectIntoPutEvents(tracer, request, span, new PropagationContext(span.Context, Baggage.Current));
        }

        return new CallTargetState(scope);
    }

    internal static TResponse OnAsyncMethodEnd<TTarget, TResponse>(TTarget instance, TResponse response, Exception exception, in CallTargetState state)
    {
        state.Scope.DisposeWithException(exception);
        return response;
    }
}
