// <copyright file="IServiceBusSender.cs" company="Datadog">
// Unless explicitly stated otherwise all files in this repository are licensed under the Apache 2 License.
// This product includes software developed at Datadog (https://www.datadoghq.com/). Copyright 2017 Datadog, Inc.
// </copyright>

#nullable enable

using System;
using Datadog.Trace.DuckTyping;

namespace Datadog.Trace.ClrProfiler.AutoInstrumentation.Azure.ServiceBus;

internal interface IServiceBusSender : ITransportSender
{
    [DuckField(Name = "_connection")]
    IServiceBusConnection Connection { get; }

    [DuckField(Name = "_innerSender")]
    object InnerSender { get; }
}

internal interface IServiceBusConnection : IDuckType
{
    Uri ServiceEndpoint { get; }
}
