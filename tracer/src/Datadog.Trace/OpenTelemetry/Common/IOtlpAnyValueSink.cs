// <copyright file="IOtlpAnyValueSink.cs" company="Datadog">
// Unless explicitly stated otherwise all files in this repository are licensed under the Apache 2 License.
// This product includes software developed at Datadog (https://www.datadoghq.com/). Copyright 2017 Datadog, Inc.
// </copyright>

using System;

#nullable enable

namespace Datadog.Trace.OpenTelemetry.Common
{
    /// <summary>
    /// Receives the opentelemetry.proto.common.v1.AnyValue oneof case that
    /// <see cref="OtlpAnyValueMapper"/> selected for a boxed attribute value.
    /// Implementations are structs passed by reference so that the dispatch is
    /// devirtualized and stays allocation-free on the serialization paths.
    /// </summary>
    internal interface IOtlpAnyValueSink
    {
        void WriteString(string value);

        void WriteChar(char value);

        void WriteBool(bool value);

        void WriteInt(long value);

        void WriteDouble(double value);

        void WriteBytes(byte[] value);

        void WriteArray(Array value);
    }
}
