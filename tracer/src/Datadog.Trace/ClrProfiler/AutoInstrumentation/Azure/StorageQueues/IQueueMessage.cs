// <copyright file="IQueueMessage.cs" company="Datadog">
// Unless explicitly stated otherwise all files in this repository are licensed under the Apache 2 License.
// This product includes software developed at Datadog (https://www.datadoghq.com/). Copyright 2017 Datadog, Inc.
// </copyright>

#nullable enable

using System;

namespace Datadog.Trace.ClrProfiler.AutoInstrumentation.Azure.StorageQueues;

internal interface IQueueMessage
{
    string? MessageId { get; }

    string? PopReceipt { get; }

    string? MessageText { get; }

    object? Body { get; }

    DateTimeOffset? InsertedOn { get; }

    long DequeueCount { get; }
}
