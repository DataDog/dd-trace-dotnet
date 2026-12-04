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

            // Most collections aren't arrays: skip the type checks below, which are slow on .NET Framework.
            if (source is not Array)
            {
                return false;
            }

            // Exact match: array covariance lets "is int[]" match a uint[] or an enum array.
            var runtimeType = source.GetType();
            if (runtimeType == typeof(byte[]))
            {
                return TryWriteElements((byte[])source, jsonWriter, cts, limitInfo, currentDepth, out enumeratedItemCount, out stoppedByTimeout, ref incompleteReasons);
            }

            if (runtimeType == typeof(int[]))
            {
                return TryWriteElements((int[])source, jsonWriter, cts, limitInfo, currentDepth, out enumeratedItemCount, out stoppedByTimeout, ref incompleteReasons);
            }

            if (runtimeType == typeof(long[]))
            {
                return TryWriteElements((long[])source, jsonWriter, cts, limitInfo, currentDepth, out enumeratedItemCount, out stoppedByTimeout, ref incompleteReasons);
            }

            if (runtimeType == typeof(double[]))
            {
                return TryWriteElements((double[])source, jsonWriter, cts, limitInfo, currentDepth, out enumeratedItemCount, out stoppedByTimeout, ref incompleteReasons);
            }

            if (runtimeType == typeof(char[]))
            {
                return TryWriteElements((char[])source, jsonWriter, cts, limitInfo, currentDepth, out enumeratedItemCount, out stoppedByTimeout, ref incompleteReasons);
            }

            if (runtimeType == typeof(bool[]))
            {
                return TryWriteElements((bool[])source, jsonWriter, cts, limitInfo, currentDepth, out enumeratedItemCount, out stoppedByTimeout, ref incompleteReasons);
            }

            if (runtimeType == typeof(float[]))
            {
                return TryWriteElements((float[])source, jsonWriter, cts, limitInfo, currentDepth, out enumeratedItemCount, out stoppedByTimeout, ref incompleteReasons);
            }

            if (runtimeType == typeof(decimal[]))
            {
                return TryWriteElements((decimal[])source, jsonWriter, cts, limitInfo, currentDepth, out enumeratedItemCount, out stoppedByTimeout, ref incompleteReasons);
            }

            if (runtimeType == typeof(short[]))
            {
                return TryWriteElements((short[])source, jsonWriter, cts, limitInfo, currentDepth, out enumeratedItemCount, out stoppedByTimeout, ref incompleteReasons);
            }

            if (runtimeType == typeof(uint[]))
            {
                return TryWriteElements((uint[])source, jsonWriter, cts, limitInfo, currentDepth, out enumeratedItemCount, out stoppedByTimeout, ref incompleteReasons);
            }

            if (runtimeType == typeof(ulong[]))
            {
                return TryWriteElements((ulong[])source, jsonWriter, cts, limitInfo, currentDepth, out enumeratedItemCount, out stoppedByTimeout, ref incompleteReasons);
            }

            if (runtimeType == typeof(ushort[]))
            {
                return TryWriteElements((ushort[])source, jsonWriter, cts, limitInfo, currentDepth, out enumeratedItemCount, out stoppedByTimeout, ref incompleteReasons);
            }

            if (runtimeType == typeof(sbyte[]))
            {
                return TryWriteElements((sbyte[])source, jsonWriter, cts, limitInfo, currentDepth, out enumeratedItemCount, out stoppedByTimeout, ref incompleteReasons);
            }

            if (runtimeType == typeof(IntPtr[]))
            {
                return TryWriteElements((IntPtr[])source, jsonWriter, cts, limitInfo, currentDepth, out enumeratedItemCount, out stoppedByTimeout, ref incompleteReasons);
            }

            if (runtimeType == typeof(UIntPtr[]))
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
            catch (Exception e)
            {
                // Like a failed element in the generic loop: stop, and let the caller still write the reason.
                // For an OperationCanceledException the generic path reports Timeout and RuntimeError and writes a null value.
                Log.Error<string, int, int>(e, "Error serializing {ElementType} array element {Index} Depth={CurrentDepth}", elementTypeName, enumeratedItemCount - 1, currentDepth);
                if (e is OperationCanceledException)
                {
                    DebuggerGuardrailMetrics.MarkCaptureIncomplete(ref incompleteReasons, MetricTags.DebuggerCaptureIncompleteReason.Timeout);
                }

                DebuggerGuardrailMetrics.MarkCaptureIncomplete(ref incompleteReasons, MetricTags.DebuggerCaptureIncompleteReason.RuntimeError);
                stoppedByTimeout = cts.IsCancellationRequested;
            }

            return true;
        }
    }
}
