// <copyright file="IAmazonEventBridgeV2RequestWithEventBusArn.cs" company="Datadog">
// Unless explicitly stated otherwise all files in this repository are licensed under the Apache 2 License.
// This product includes software developed at Datadog (https://www.datadoghq.com/). Copyright 2017 Datadog, Inc.
// </copyright>

#nullable enable

using Datadog.Trace.DuckTyping;

namespace Datadog.Trace.ClrProfiler.AutoInstrumentation.AWS.EventBridgeV2
{
    /// <summary>
    /// Duck type for PutEventsRequest and PutRawEventsRequest
    /// </summary>
    internal interface IAmazonEventBridgeV2RequestWithEventBusArn : IDuckType
    {
        string? EventBusArn { get; }
    }
}
