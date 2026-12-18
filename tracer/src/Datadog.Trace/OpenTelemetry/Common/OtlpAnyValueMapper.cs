// <copyright file="OtlpAnyValueMapper.cs" company="Datadog">
// Unless explicitly stated otherwise all files in this repository are licensed under the Apache 2 License.
// This product includes software developed at Datadog (https://www.datadoghq.com/). Copyright 2017 Datadog, Inc.
// </copyright>

using System;
using System.Globalization;

#nullable enable

namespace Datadog.Trace.OpenTelemetry.Common
{
    /// <summary>
    /// Single source of truth for mapping a boxed .NET attribute value onto an OTLP
    /// AnyValue oneof case. Shared by the trace and metrics protobuf serializers so the
    /// same attribute encodes identically no matter which signal carries it.
    /// </summary>
    /// <remarks>
    /// Dispatch matches the OpenTelemetry .NET SDK's TagWriter.TryWriteTag so that every supported
    /// primitive maps to the AnyValue oneof field the ProtobufOtlpTagWriter would have emitted.
    /// See https://github.com/open-telemetry/opentelemetry-dotnet/blob/main/src/Shared/TagWriter/TagWriter.cs
    /// and https://github.com/open-telemetry/opentelemetry-dotnet/blob/main/src/OpenTelemetry.Exporter.OpenTelemetryProtocol/Implementation/Serializer/ProtobufOtlpTagWriter.cs.
    /// </remarks>
    internal static class OtlpAnyValueMapper
    {
        /// <summary>
        /// Routes <paramref name="value"/> to the matching <paramref name="sink"/> method.
        /// A null value writes nothing at all, which is how an unset AnyValue is encoded.
        /// </summary>
        /// <typeparam name="TSink">The sink implementation, constrained to a struct so the calls are devirtualized.</typeparam>
        /// <param name="sink">The sink that performs the actual protobuf writes.</param>
        /// <param name="value">The boxed attribute value.</param>
        /// <param name="expandArrays">
        /// False when called per element from an array sink, which routes byte[] / Array to the
        /// stringify default and caps recursion depth at 1, matching WriteToArrayTypeChecked.
        /// </param>
        public static void Write<TSink>(ref TSink sink, object? value, bool expandArrays = true)
            where TSink : struct, IOtlpAnyValueSink
        {
            // All integers are emitted as a protobuf int64 wire type. Unsigned integers that fit
            // widen to long without changing value; signed integers sign-extend to 64 bits, and the
            // sink does the unchecked cast to ulong that preserves the bits.
            // Example: -5 sign-extends to 0xFFFFFFFFFFFFFFFB, which decodes back to -5 as a protobuf int64.
            switch (value)
            {
                case null:
                    return; // empty AnyValue
                case char c:
                    sink.WriteChar(c);
                    return;
                case string s:
                    sink.WriteString(s);
                    return;
                case bool b:
                    sink.WriteBool(b);
                    return;
                case byte u8:
                    sink.WriteInt(u8);
                    return;
                case sbyte i8:
                    sink.WriteInt(i8);
                    return;
                case short i16:
                    sink.WriteInt(i16);
                    return;
                case ushort u16:
                    sink.WriteInt(u16);
                    return;
                case int i32:
                    sink.WriteInt(i32);
                    return;
                case uint u32:
                    sink.WriteInt(u32);
                    return;
                case long i64:
                    sink.WriteInt(i64);
                    return;
                case float f32:
                    sink.WriteDouble(f32);
                    return;
                case double f64:
                    sink.WriteDouble(f64);
                    return;
                case byte[] bytesValue when expandArrays:
                    sink.WriteBytes(bytesValue);
                    return;
                case Array array when expandArrays:
                    sink.WriteArray(array);
                    return;
                default:
                    // ulong, decimal, nint, nuint and unknown types stringify here — plus Array / byte[]
                    // when expandArrays is false. Matches OpenTelemetry's TagWriter.
                    var stringValue = Convert.ToString(value, CultureInfo.InvariantCulture);
                    if (stringValue is not null)
                    {
                        sink.WriteString(stringValue);
                    }

                    return;
            }
        }
    }
}
