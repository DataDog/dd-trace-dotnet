// <copyright file="DebuggerSnapshotSerializer.PrimitiveArrays.cs" company="Datadog">
// Unless explicitly stated otherwise all files in this repository are licensed under the Apache 2 License.
// This product includes software developed at Datadog (https://www.datadoghq.com/). Copyright 2017 Datadog, Inc.
// </copyright>

#nullable enable

using System;
using System.Threading;
using Datadog.Trace.Debugger.Expressions;
using Datadog.Trace.SourceGenerators;
using Datadog.Trace.Telemetry.Metrics;
using Datadog.Trace.Vendors.Newtonsoft.Json;

namespace Datadog.Trace.Debugger.Snapshots
{
    internal static partial class DebuggerSnapshotSerializer
    {
        // Cached so each check in TryWritePrimitiveArrayElements is a reference compare; on .NET Framework,
        // "runtimeType == typeof(X[])" is a type lookup and a call. GetType() returns one Type instance per type.
        private static readonly Type ByteArrayType = typeof(byte[]);
        private static readonly Type Int32ArrayType = typeof(int[]);
        private static readonly Type Int64ArrayType = typeof(long[]);
        private static readonly Type DoubleArrayType = typeof(double[]);
        private static readonly Type CharArrayType = typeof(char[]);
        private static readonly Type BooleanArrayType = typeof(bool[]);
        private static readonly Type SingleArrayType = typeof(float[]);
        private static readonly Type DecimalArrayType = typeof(decimal[]);
        private static readonly Type Int16ArrayType = typeof(short[]);
        private static readonly Type UInt32ArrayType = typeof(uint[]);
        private static readonly Type UInt64ArrayType = typeof(ulong[]);
        private static readonly Type UInt16ArrayType = typeof(ushort[]);
        private static readonly Type SByteArrayType = typeof(sbyte[]);
        private static readonly Type IntPtrArrayType = typeof(IntPtr[]);
        private static readonly Type UIntPtrArrayType = typeof(UIntPtr[]);

        [ThreadStatic]
        private static bool _primitiveArrayFastPathDisabled;

        // Test hook: forces the generic enumerator path on this thread.
        [TestingAndPrivateOnly]
        internal static bool PrimitiveArrayFastPathDisabled
        {
            get => _primitiveArrayFastPathDisabled;
            set => _primitiveArrayFastPathDisabled = value;
        }

        /// <summary>
        /// Writes the elements of a primitive or decimal T[] without boxing them or creating an enumerator,
        /// with the same JSON as the generic enumerator loop in <see cref="SerializeEnumerable"/>.
        /// </summary>
        /// <returns>false, having written nothing, when <paramref name="source"/> isn't such an array,
        /// its element type is redacted, or <see cref="PrimitiveArrayFastPathDisabled"/> is set.</returns>
        private static bool TryWritePrimitiveArrayElements(
            object source,
            JsonWriter jsonWriter,
            CancellationTokenSource cts,
            CaptureLimitInfo limitInfo,
            int currentDepth,
            out int enumeratedItemCount,
            out bool stoppedByTimeout,
            ref uint incompleteReasons)
        {
            enumeratedItemCount = 0;
            stoppedByTimeout = false;

            // Most collections aren't arrays: skip the type checks below.
            if (source is not Array)
            {
                return false;
            }

            // Exact match: array covariance lets "is int[]" match a uint[] or an enum array.
            var runtimeType = source.GetType();
            if (ReferenceEquals(runtimeType, ByteArrayType))
            {
                return TryWriteElements((byte[])source, jsonWriter, cts, limitInfo, currentDepth, out enumeratedItemCount, out stoppedByTimeout, ref incompleteReasons);
            }

            if (ReferenceEquals(runtimeType, Int32ArrayType))
            {
                return TryWriteElements((int[])source, jsonWriter, cts, limitInfo, currentDepth, out enumeratedItemCount, out stoppedByTimeout, ref incompleteReasons);
            }

            if (ReferenceEquals(runtimeType, Int64ArrayType))
            {
                return TryWriteElements((long[])source, jsonWriter, cts, limitInfo, currentDepth, out enumeratedItemCount, out stoppedByTimeout, ref incompleteReasons);
            }

            if (ReferenceEquals(runtimeType, DoubleArrayType))
            {
                return TryWriteElements((double[])source, jsonWriter, cts, limitInfo, currentDepth, out enumeratedItemCount, out stoppedByTimeout, ref incompleteReasons);
            }

            if (ReferenceEquals(runtimeType, CharArrayType))
            {
                return TryWriteElements((char[])source, jsonWriter, cts, limitInfo, currentDepth, out enumeratedItemCount, out stoppedByTimeout, ref incompleteReasons);
            }

            if (ReferenceEquals(runtimeType, BooleanArrayType))
            {
                return TryWriteElements((bool[])source, jsonWriter, cts, limitInfo, currentDepth, out enumeratedItemCount, out stoppedByTimeout, ref incompleteReasons);
            }

            if (ReferenceEquals(runtimeType, SingleArrayType))
            {
                return TryWriteElements((float[])source, jsonWriter, cts, limitInfo, currentDepth, out enumeratedItemCount, out stoppedByTimeout, ref incompleteReasons);
            }

            if (ReferenceEquals(runtimeType, DecimalArrayType))
            {
                return TryWriteElements((decimal[])source, jsonWriter, cts, limitInfo, currentDepth, out enumeratedItemCount, out stoppedByTimeout, ref incompleteReasons);
            }

            if (ReferenceEquals(runtimeType, Int16ArrayType))
            {
                return TryWriteElements((short[])source, jsonWriter, cts, limitInfo, currentDepth, out enumeratedItemCount, out stoppedByTimeout, ref incompleteReasons);
            }

            if (ReferenceEquals(runtimeType, UInt32ArrayType))
            {
                return TryWriteElements((uint[])source, jsonWriter, cts, limitInfo, currentDepth, out enumeratedItemCount, out stoppedByTimeout, ref incompleteReasons);
            }

            if (ReferenceEquals(runtimeType, UInt64ArrayType))
            {
                return TryWriteElements((ulong[])source, jsonWriter, cts, limitInfo, currentDepth, out enumeratedItemCount, out stoppedByTimeout, ref incompleteReasons);
            }

            if (ReferenceEquals(runtimeType, UInt16ArrayType))
            {
                return TryWriteElements((ushort[])source, jsonWriter, cts, limitInfo, currentDepth, out enumeratedItemCount, out stoppedByTimeout, ref incompleteReasons);
            }

            if (ReferenceEquals(runtimeType, SByteArrayType))
            {
                return TryWriteElements((sbyte[])source, jsonWriter, cts, limitInfo, currentDepth, out enumeratedItemCount, out stoppedByTimeout, ref incompleteReasons);
            }

            if (ReferenceEquals(runtimeType, IntPtrArrayType))
            {
                return TryWriteElements((IntPtr[])source, jsonWriter, cts, limitInfo, currentDepth, out enumeratedItemCount, out stoppedByTimeout, ref incompleteReasons);
            }

            if (ReferenceEquals(runtimeType, UIntPtrArrayType))
            {
                return TryWriteElements((UIntPtr[])source, jsonWriter, cts, limitInfo, currentDepth, out enumeratedItemCount, out stoppedByTimeout, ref incompleteReasons);
            }

            return false;
        }

        private static bool TryWriteElements<T>(
            T[] array,
            JsonWriter jsonWriter,
            CancellationTokenSource cts,
            CaptureLimitInfo limitInfo,
            int currentDepth,
            out int enumeratedItemCount,
            out bool stoppedByTimeout,
            ref uint incompleteReasons)
            where T : struct
        {
            enumeratedItemCount = 0;
            stoppedByTimeout = false;

            // The generic path checks each element's runtime type, which is T for all of them.
            if (_primitiveArrayFastPathDisabled || Redaction.Instance.IsRedactedType(typeof(T)))
            {
                return false;
            }

            var elementTypeName = typeof(T).Name;
            var count = Math.Min(array.Length, limitInfo.MaxCollectionSize);
            var arrayDepth = jsonWriter.Top;
            try
            {
                while (enumeratedItemCount < count)
                {
                    if (cts.IsCancellationRequested)
                    {
                        stoppedByTimeout = true;
                        break;
                    }

                    var value = array[enumeratedItemCount++];
                    jsonWriter.WriteStartObject();
                    jsonWriter.WritePropertyName("type");
                    jsonWriter.WriteValue(elementTypeName);
                    jsonWriter.WritePropertyName("value");

                    // Constrained call on T, so the element isn't boxed.
                    WriteStringValue(jsonWriter, value.ToString(), limitInfo, ref incompleteReasons);
                    jsonWriter.WriteEndObject();
                }
            }
            catch (OperationCanceledException)
            {
                // Like a canceled element in the generic loop: a null value and the timeout reason on the element, then stop.
                CloseOpenContainers(jsonWriter, arrayDepth + 1);
                WriteNotCapturedReason(jsonWriter, NotCapturedReason.timeout, ref incompleteReasons);
                CloseOpenContainers(jsonWriter, arrayDepth);
                stoppedByTimeout = cts.IsCancellationRequested;
            }
            catch (Exception e)
            {
                // Like a failed element in the generic loop: stop, and let the caller still write the reason.
                Log.Error<string, int, int>(e, "Error serializing {ElementType} array element {Index} Depth={CurrentDepth}", elementTypeName, enumeratedItemCount - 1, currentDepth);
                DebuggerGuardrailMetrics.MarkCaptureIncomplete(ref incompleteReasons, MetricTags.DebuggerCaptureIncompleteReason.RuntimeError);
                stoppedByTimeout = cts.IsCancellationRequested;
            }

            return true;
        }
    }
}
