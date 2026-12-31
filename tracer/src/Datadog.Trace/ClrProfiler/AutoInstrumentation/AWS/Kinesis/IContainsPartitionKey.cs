// <copyright file="IContainsPartitionKey.cs" company="Datadog">
// Unless explicitly stated otherwise all files in this repository are licensed under the Apache 2 License.
// This product includes software developed at Datadog (https://www.datadoghq.com/). Copyright 2017 Datadog, Inc.
// </copyright>

#nullable enable

namespace Datadog.Trace.ClrProfiler.AutoInstrumentation.AWS.Kinesis
{
    /// <summary>
    /// PartitionKey interface for duck typing.
    /// </summary>
    internal interface IContainsPartitionKey
    {
        /// <summary>
        /// Gets the Kinesis PartitionKey.
        /// </summary>
        string? PartitionKey { get; }
    }
}
