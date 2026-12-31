// <copyright file="DebuggerSnapshotSerializer.cs" company="Datadog">
// Unless explicitly stated otherwise all files in this repository are licensed under the Apache 2 License.
// This product includes software developed at Datadog (https://www.datadoghq.com/). Copyright 2017 Datadog, Inc.
// </copyright>

using System;
using System.Collections;
using System.Collections.Generic;
using System.Diagnostics.CodeAnalysis;
using System.Linq;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using Datadog.Trace.Debugger.Expressions;
using Datadog.Trace.Debugger.Helpers;
using Datadog.Trace.Logging;
using Datadog.Trace.SourceGenerators;
using Datadog.Trace.Telemetry.Metrics;
using Datadog.Trace.Vendors.Newtonsoft.Json;
using Datadog.Trace.Vendors.Newtonsoft.Json.Utilities;

namespace Datadog.Trace.Debugger.Snapshots
{
    internal static partial class DebuggerSnapshotSerializer
    {
        private static readonly IDatadogLogger Log = DatadogLogging.GetLoggerFor(typeof(DebuggerSnapshotSerializer));

        private static int _maximumSerializationTime = DebuggerSettings.DefaultMaxSerializationTimeInMilliseconds;

        internal static void SetConfig(DebuggerSettings debuggerSettings)
        {
            _maximumSerializationTime = debuggerSettings.MaxSerializationTimeInMilliseconds;
        }

        /// <summary>
        /// Note: implemented recursively. We might want to consider an iterative approach for performance gain (Serialize takes part in the MethodDebuggerInvoker process).
        /// </summary>
        internal static void Serialize(
            object source,
            Type type,
            string name,
            JsonWriter jsonWriter,
            CaptureLimitInfo limitInfo,
            ref uint incompleteReasons)
        {
            using var cts = CreateCancellationTimeout();
            Serialize(source, type, name, jsonWriter, limitInfo, cts, ref incompleteReasons);
        }

        [TestingAndPrivateOnly]
        internal static void Serialize(
            object source,
            Type type,
            string name,
            JsonWriter jsonWriter,
            CaptureLimitInfo limitInfo,
            CancellationTokenSource cts,
            ref uint incompleteReasons)
        {
            var collectionsBeingSerialized = new HashSet<object>(ObjectReferenceEqualityComparer.Instance);
            SerializeInternal(source, type, jsonWriter, cts, currentDepth: 0, name, fieldsOnly: false, isCollectionElement: false, limitInfo, collectionsBeingSerialized, ref incompleteReasons);
        }

        public static void SerializeStaticFields(Type declaringType, Type initializedType, JsonTextWriter jsonWriter, CaptureLimitInfo limitInfo, ref uint incompleteReasons)
        {
            using var cts = CreateCancellationTimeout();
            var collectionsBeingSerialized = new HashSet<object>(ObjectReferenceEqualityComparer.Instance);
            WriteFields(null, declaringType, initializedType, jsonWriter, cts, currentDepth: 0, writeStaticFields: true, limitInfo, collectionsBeingSerialized, ref incompleteReasons);
        }

        private static bool SerializeInternal(
            object source,
            Type type,
            JsonWriter jsonWriter,
            CancellationTokenSource cts,
            int currentDepth,
            string variableName,
            bool fieldsOnly,
            bool isCollectionElement,
            CaptureLimitInfo limitInfo,
            HashSet<object> collectionsBeingSerialized,
            ref uint incompleteReasons)
        {
            var startDepth = jsonWriter.Top;

            try
            {
                if (Redaction.Instance.ShouldRedact(variableName, type, out var redactionReason))
                {
                    WriteRedactedValue(jsonWriter, type, variableName, redactionReason, ref incompleteReasons);
                    return true;
                }

                if (source is UnreachableLocal unreachable)
                {
                    DebuggerGuardrailMetrics.MarkCaptureIncomplete(ref incompleteReasons, MetricTags.DebuggerCaptureIncompleteReason.Other);
                    jsonWriter.WritePropertyName(variableName);
                    jsonWriter.WriteStartObject();
                    jsonWriter.WritePropertyName("type");
                    jsonWriter.WriteValue(type.Name);
                    WriteNotCapturedReason(jsonWriter, unreachable.Reason);
                    jsonWriter.WriteEndObject();
                    return true;
                }

                if (source is not null && source.GetType() is var runtimeType && runtimeType != type)
                {
                    // A member declared as a base type, an interface or object can hold an instance of a redacted type, or of
                    // a type that inherits one. The entry names the runtime type.
                    if (Redaction.Instance.IsRedactedTypeOrInherited(runtimeType))
                    {
                        WriteRedactedValue(jsonWriter, runtimeType, variableName, RedactionReason.Type, ref incompleteReasons);
                        return true;
                    }

                    // Name and walk the runtime type, as locals and arguments do. A boxed T? is a boxed T, so Nullable<T>'s
                    // own fields can't be read from it.
                    if (CanWalkRuntimeType(source, runtimeType) || Nullable.GetUnderlyingType(type) == runtimeType)
                    {
                        type = runtimeType;
                    }
                }

                if (source is IEnumerable enumerable &&
                    TryGetSupportedEnumerableInfo(source, out var enumerableInfo))
                {
                    if (variableName != null)
                    {
                        jsonWriter.WritePropertyName(variableName);
                    }

                    // An object inside a collection stays at the collection's depth, but a nested collection uses one more level.
                    var enumerableDepth = isCollectionElement ? currentDepth + 1 : currentDepth;
                    jsonWriter.WriteStartObject();
                    SerializeEnumerable(source, type, jsonWriter, enumerable, enumerableInfo, enumerableDepth, cts, limitInfo, collectionsBeingSerialized, ref incompleteReasons);
                    jsonWriter.WriteEndObject();

                    return true;
                }

                return SerializeObject(
                    source,
                    type,
                    jsonWriter,
                    cts,
                    currentDepth,
                    variableName,
                    fieldsOnly,
                    limitInfo,
                    collectionsBeingSerialized,
                    ref incompleteReasons);
            }
            catch (Exception e)
            {
                Log.Error(e, "Error serializing object {VariableName} Depth={CurrentDepth} FieldsOnly={FieldsOnly}", variableName, currentDepth, fieldsOnly);
                DebuggerGuardrailMetrics.MarkCaptureIncomplete(ref incompleteReasons, MetricTags.DebuggerCaptureIncompleteReason.RuntimeError);
                CloseOpenContainers(jsonWriter, startDepth);
            }

            return false;
        }

        private static bool SerializeObject(
            object source,
            Type type,
            JsonWriter jsonWriter,
            CancellationTokenSource cts,
            int currentDepth,
            string variableName,
            bool fieldsOnly,
            CaptureLimitInfo limitInfo,
            HashSet<object> collectionsBeingSerialized,
            ref uint incompleteReasons)
        {
            var startDepth = jsonWriter.Top;

            try
            {
                var callToString = Redaction.IsValueSafeToCallToString(source);

                if (!fieldsOnly)
                {
                    WriteTypeAndValue(source, type, callToString, jsonWriter, variableName, limitInfo, ref incompleteReasons);
                }

                if (!callToString)
                {
                    SerializeInstanceFieldsInternal(source, type, jsonWriter, cts, currentDepth, limitInfo, collectionsBeingSerialized, ref incompleteReasons);
                }

                return true;
            }
            catch (OperationCanceledException)
            {
                // Write the reason on this object, not inside whatever the canceled member left open.
                CloseOpenContainers(jsonWriter, startDepth + 1);
                WriteNotCapturedReason(jsonWriter, NotCapturedReason.timeout, ref incompleteReasons);
                return false;
            }
            catch (Exception e)
            {
                Log.Error(e, "Error serializing object {VariableName} Depth={CurrentDepth} FieldsOnly={FieldsOnly}", variableName, currentDepth, fieldsOnly);
                DebuggerGuardrailMetrics.MarkCaptureIncomplete(ref incompleteReasons, MetricTags.DebuggerCaptureIncompleteReason.RuntimeError);
                return false;
            }
            finally
            {
                // Closes this object, and anything a failed write left open inside it.
                CloseOpenContainers(jsonWriter, startDepth);
            }
        }

        // Closes containers above depth and completes a dangling property with null, so a member that fails half-written doesn't break the ones after it.
        private static void CloseOpenContainers(JsonWriter jsonWriter, int depth)
        {
            while (jsonWriter.Top > depth)
            {
                jsonWriter.WriteEnd();
            }

            if (jsonWriter.WriteState == WriteState.Property)
            {
                jsonWriter.WriteNull();
            }
        }

        private static void WriteTypeAndValue(
            object source,
            Type type,
            bool callToString,
            JsonWriter jsonWriter,
            string variableName,
            CaptureLimitInfo limitInfo,
            ref uint incompleteReasons)
        {
            if (variableName != null)
            {
                jsonWriter.WritePropertyName(variableName);
            }

            jsonWriter.WriteStartObject();
            jsonWriter.WritePropertyName("type");
            jsonWriter.WriteValue(type.Name);

            if (source == null)
            {
                jsonWriter.WritePropertyName("isNull");
                jsonWriter.WriteValue("true");
            }
            else if (callToString)
            {
                jsonWriter.WritePropertyName("value");
                WriteStringValue(jsonWriter, source.ToString(), limitInfo, ref incompleteReasons);
            }
        }

        private static void WriteStringValue(JsonWriter jsonWriter, string stringValue, CaptureLimitInfo limitInfo, ref uint incompleteReasons)
        {
            if (stringValue is not null && stringValue.Length > limitInfo.MaxLength)
            {
                DebuggerGuardrailMetrics.MarkCaptureIncomplete(ref incompleteReasons, MetricTags.DebuggerCaptureIncompleteReason.StringLength);
                jsonWriter.WriteValue(stringValue.Substring(0, limitInfo.MaxLength));
                jsonWriter.WritePropertyName("truncated");
                jsonWriter.WriteValue(true);
            }
            else
            {
                jsonWriter.WriteValue(stringValue);
            }
        }

        private static void SerializeInstanceFieldsInternal(
            object source,
            Type type,
            JsonWriter jsonWriter,
            CancellationTokenSource cts,
            int currentDepth,
            CaptureLimitInfo limitInfo,
            HashSet<object> collectionsBeingSerialized,
            ref uint incompleteReasons)
        {
            if (source is null)
            {
                return;
            }

            if (currentDepth >= limitInfo.MaxReferenceDepth)
            {
                WriteNotCapturedReason(jsonWriter, NotCapturedReason.depth, ref incompleteReasons);
                return;
            }

            WriteFields(source, type, initializedType: null, jsonWriter, cts, currentDepth, writeStaticFields: false, limitInfo, collectionsBeingSerialized, ref incompleteReasons);
        }

        // Walking the runtime type must not reach members that the declared type kept out of the snapshot.
        private static bool CanWalkRuntimeType(object source, Type runtimeType)
        {
            // Exception Replay passes `this` inside a ScopeMember, so keep the declared type until DEBUG-6753 passes the instance.
            if (source is ScopeMember)
            {
                return false;
            }

            // An async method's task can be a box that holds its state machine, which the Task selector doesn't apply to.
            if (source is Task || IsCompilerGeneratedName(runtimeType.Name))
            {
                return false;
            }

            // Data keys are redacted only in supported dictionaries, so the runtime type of an entry, an enumerator or another
            // collection isn't walked.
            if (source is DictionaryEntry or IEnumerator ||
                (runtimeType.IsGenericType && runtimeType.GetGenericTypeDefinition() == typeof(KeyValuePair<,>)) ||
                (source is IEnumerable and not string && !Redaction.IsSupportedCollection(runtimeType) && !Redaction.IsSupportedDictionary(runtimeType)))
            {
                return false;
            }

            if (runtimeType.IsGenericType)
            {
                // A pooled box, such as a ValueTask's, takes the state machine it holds as a type argument.
                foreach (var argument in runtimeType.GenericTypeArguments)
                {
                    if (IsCompilerGeneratedName(argument.Name))
                    {
                        return false;
                    }
                }
            }

            return true;
        }

        // The names of compiler-generated types, such as state machines, iterators, closures and anonymous types, start
        // with '<' in C# and contain '$' in VB.
        private static bool IsCompilerGeneratedName(string typeName) => typeName[0] == '<' || typeName.IndexOf('$') >= 0;

        private static void WriteFields(object source, Type type, Type initializedType, JsonWriter jsonWriter, CancellationTokenSource cts, int currentDepth, bool writeStaticFields, CaptureLimitInfo limitInfo, HashSet<object> collectionsBeingSerialized, ref uint incompleteReasons)
        {
            var selector = SnapshotSerializerFieldsAndPropsSelector.CreateDeepClonerFieldsAndPropsSelector(type);
            var fields = selector.GetFieldsAndProps(type, source, cts);
            WriteFieldsInternal(source, initializedType, jsonWriter, cts, currentDepth, fields.Where(f => IsStatic(f) == writeStaticFields), writeStaticFields ? "staticFields" : "fields", limitInfo, collectionsBeingSerialized, ref incompleteReasons);
        }

        private static bool IsStatic(MemberInfo arg) =>
            (arg is FieldInfo fieldInfo && fieldInfo.IsStatic) ||
            (arg is PropertyInfo propertyInfo && propertyInfo.GetMethod.IsStatic);

        private static void WriteFieldsInternal(object source, Type initializedType, JsonWriter jsonWriter, CancellationTokenSource cts, int currentDepth, IEnumerable<MemberInfo> fields, string fieldsObjectName, CaptureLimitInfo limitInfo, HashSet<object> collectionsBeingSerialized, ref uint incompleteReasons)
        {
            int index = 0;
            var isFieldCountReached = false;
            foreach (var field in fields)
            {
                var fieldOrPropertyName = GetAutoPropertyOrFieldName(field.Name);

                if (index >= limitInfo.MaxFieldCount)
                {
                    isFieldCountReached = true;
                    break;
                }

                if (!TryGetValue(field, source, initializedType, out var value, out var type, out var notCapturedReason, out var runtimeError))
                {
                    if (runtimeError)
                    {
                        DebuggerGuardrailMetrics.MarkCaptureIncomplete(ref incompleteReasons, MetricTags.DebuggerCaptureIncompleteReason.RuntimeError);
                    }

                    if (notCapturedReason.HasValue)
                    {
                        WriteNotCapturedMember(jsonWriter, fieldOrPropertyName, type, notCapturedReason.Value, ref index, fieldsObjectName, ref incompleteReasons);
                    }

                    continue;
                }

                if (index == 0)
                {
                    jsonWriter.WritePropertyName(fieldsObjectName);
                    jsonWriter.WriteStartObject();
                }

                index++;
                var serialized = SerializeInternal(
                    value,
                    type,
                    jsonWriter,
                    cts,
                    currentDepth + 1,
                    fieldOrPropertyName,
                    fieldsOnly: false,
                    isCollectionElement: false,
                    limitInfo,
                    collectionsBeingSerialized,
                    ref incompleteReasons);

                if (!serialized)
                {
                    break;
                }
            }

            if (index > 0)
            {
                jsonWriter.WriteEndObject();
            }

            if (isFieldCountReached)
            {
                WriteNotCapturedReason(jsonWriter, NotCapturedReason.fieldCount, ref incompleteReasons);
            }
        }

        private static void WriteNotCapturedMember(JsonWriter jsonWriter, string memberName, Type type, NotCapturedReason notCapturedReason, ref int index, string fieldsObjectName, ref uint incompleteReasons)
        {
            if (index == 0)
            {
                jsonWriter.WritePropertyName(fieldsObjectName);
                jsonWriter.WriteStartObject();
            }

            index++;
            jsonWriter.WritePropertyName(memberName);
            jsonWriter.WriteStartObject();
            jsonWriter.WritePropertyName("type");
            jsonWriter.WriteValue(type.Name);
            WriteNotCapturedReason(jsonWriter, notCapturedReason, ref incompleteReasons);
            jsonWriter.WriteEndObject();
        }

        private static void SerializeEnumerable(
            object source,
            Type type,
            JsonWriter jsonWriter,
            IEnumerable enumerable,
            SupportedEnumerableInfo enumerableInfo,
            int currentDepth,
            CancellationTokenSource cts,
            CaptureLimitInfo limitInfo,
            HashSet<object> collectionsBeingSerialized,
            ref uint incompleteReasons)
        {
            if (currentDepth >= limitInfo.MaxReferenceDepth)
            {
                jsonWriter.WritePropertyName("type");
                jsonWriter.WriteValue(type.Name);
                jsonWriter.WritePropertyName("size");
                jsonWriter.WriteValue(enumerableInfo.Count);
                jsonWriter.WritePropertyName(enumerableInfo.IsDictionary ? "entries" : "elements");
                jsonWriter.WriteStartArray();
                jsonWriter.WriteEndArray();
                WriteNotCapturedReason(jsonWriter, NotCapturedReason.depth, ref incompleteReasons);
                return;
            }

            if (!collectionsBeingSerialized.Add(source))
            {
                jsonWriter.WritePropertyName("type");
                jsonWriter.WriteValue(type.Name);
                jsonWriter.WritePropertyName("size");
                jsonWriter.WriteValue(enumerableInfo.Count);
                jsonWriter.WritePropertyName(enumerableInfo.IsDictionary ? "entries" : "elements");
                jsonWriter.WriteStartArray();
                jsonWriter.WriteEndArray();
                WriteNotCapturedReason(jsonWriter, NotCapturedReason.depth, ref incompleteReasons);
                return;
            }

            IEnumerator enumerator = null;
            var arrayOpened = false;
            NotCapturedReason? notCapturedReason = null;
            try
            {
                var collectionCount = enumerableInfo.Count;
                jsonWriter.WritePropertyName("type");
                jsonWriter.WriteValue(type.Name);
                jsonWriter.WritePropertyName("size");
                jsonWriter.WriteValue(collectionCount);
                jsonWriter.WritePropertyName(enumerableInfo.IsDictionary ? "entries" : "elements");
                jsonWriter.WriteStartArray();
                arrayOpened = true;

                if (TryWritePrimitiveArrayElements(source, jsonWriter, cts, limitInfo, currentDepth, out var writtenCount, out var timedOut, ref incompleteReasons))
                {
                    // finally closes the array and writes the reason.
                    notCapturedReason = GetCollectionNotCapturedReason(enumerableInfo, collectionCount, writtenCount, enumerationCompleted: writtenCount == collectionCount, timedOut, limitInfo);
                    return;
                }

                var enumeratedItemCount = 0;
                var enumerationCompleted = false;
                var stoppedByTimeout = false;
                enumerator = enumerable.GetEnumerator();

                while (!enumerationCompleted && enumeratedItemCount < limitInfo.MaxCollectionSize)
                {
                    if (cts.IsCancellationRequested)
                    {
                        stoppedByTimeout = true;
                        break;
                    }

                    try
                    {
                        if (!enumerator.MoveNext())
                        {
                            enumerationCompleted = true;
                            break;
                        }

                        enumeratedItemCount++;
                    }
                    catch (InvalidOperationException e)
                    {
                        Log.Error(e, "Error serializing enumerable when calling MoveNext. Error={Error}. Depth={CurrentDepth}", e.Message, property1: currentDepth);
                        DebuggerGuardrailMetrics.MarkCaptureIncomplete(ref incompleteReasons, MetricTags.DebuggerCaptureIncompleteReason.RuntimeError);
                        break;
                    }

                    object current = null;
                    try
                    {
                        current = enumerator.Current;
                    }
                    catch (InvalidOperationException e)
                    {
                        Log.Error(e, "Error serializing enumerable when calling Current. Error={Error}. Depth={CurrentDepth}", e.Message, property1: currentDepth);
                        DebuggerGuardrailMetrics.MarkCaptureIncomplete(ref incompleteReasons, MetricTags.DebuggerCaptureIncompleteReason.RuntimeError);
                        break;
                    }

                    if (current == null)
                    {
                        // skipping null element
                        continue;
                    }

                    bool serialized;
                    if (enumerableInfo.IsDictionary)
                    {
                        serialized = SerializeKeyValuePair(current, jsonWriter, cts, currentDepth, limitInfo, collectionsBeingSerialized, ref incompleteReasons);
                    }
                    else
                    {
                        serialized = SerializeInternal(
                            current,
                            current.GetType(),
                            jsonWriter,
                            cts,
                            currentDepth,
                            variableName: null,
                            fieldsOnly: false,
                            isCollectionElement: true,
                            limitInfo,
                            collectionsBeingSerialized,
                            ref incompleteReasons);
                    }

                    if (!serialized)
                    {
                        if (cts.IsCancellationRequested)
                        {
                            stoppedByTimeout = true;
                        }

                        break;
                    }
                }

                // Track the reason but don't write yet if we're still inside the array.
                notCapturedReason = GetCollectionNotCapturedReason(enumerableInfo, collectionCount, enumeratedItemCount, enumerationCompleted, stoppedByTimeout, limitInfo);
            }
            catch (InvalidOperationException e)
            {
                Log.Error(e, "Error serializing enumerable: Enumerator initialization failed. Collection may have been modified.");
                DebuggerGuardrailMetrics.MarkCaptureIncomplete(ref incompleteReasons, MetricTags.DebuggerCaptureIncompleteReason.RuntimeError);
            }
            catch (OperationCanceledException e)
            {
                Log.Error(e, "Error serializing enumerable: Operation was canceled during enumeration.");
                var reason = cts.IsCancellationRequested
                                 ? MetricTags.DebuggerCaptureIncompleteReason.Timeout
                                 : MetricTags.DebuggerCaptureIncompleteReason.RuntimeError;
                DebuggerGuardrailMetrics.MarkCaptureIncomplete(ref incompleteReasons, reason);
            }
            catch (Exception e)
            {
                Log.Error(e, "Error serializing enumerable: {Error} Depth={CurrentDepth}", e.Message, property1: currentDepth);
                DebuggerGuardrailMetrics.MarkCaptureIncomplete(ref incompleteReasons, MetricTags.DebuggerCaptureIncompleteReason.RuntimeError);
            }
            finally
            {
                collectionsBeingSerialized.Remove(source);

                // Always close the array if we opened one, even on error
                // This prevents leaving the JSON writer in an inconsistent state
                if (arrayOpened)
                {
                    jsonWriter.WriteEndArray();
                }

                // Write not captured reason AFTER closing the array (property must be at object level, not array level)
                if (notCapturedReason.HasValue)
                {
                    WriteNotCapturedReason(jsonWriter, notCapturedReason.Value, ref incompleteReasons);
                }

                if (enumerator is IDisposable disposable)
                {
                    disposable.Dispose();
                }
            }
        }

        private static NotCapturedReason? GetCollectionNotCapturedReason(
            SupportedEnumerableInfo enumerableInfo,
            int collectionCount,
            int enumeratedItemCount,
            bool enumerationCompleted,
            bool stoppedByTimeout,
            CaptureLimitInfo limitInfo)
        {
            if (stoppedByTimeout && enumeratedItemCount < collectionCount)
            {
                return NotCapturedReason.timeout;
            }

            if (enumerableInfo.WasTruncated)
            {
                return NotCapturedReason.collectionSize;
            }

            if (!enumerationCompleted &&
                enumeratedItemCount >= limitInfo.MaxCollectionSize &&
                enumeratedItemCount < collectionCount)
            {
                return NotCapturedReason.collectionSize;
            }

            return null;
        }

        private static bool SerializeKeyValuePair(
            object current,
            JsonWriter jsonWriter,
            CancellationTokenSource cts,
            int currentDepth,
            CaptureLimitInfo limitInfo,
            HashSet<object> collectionsBeingSerialized,
            ref uint incompleteReasons)
        {
            var descriptor = GetDictionaryEntryDescriptor(current.GetType());
            jsonWriter.WriteStartArray();

            var key = descriptor.GetKey(current);
            var keyType = key?.GetType() ?? descriptor.KeyType;
            var value = descriptor.GetValue(current);
            var valueType = value?.GetType() ?? descriptor.ValueType;

            bool serializedKey = SerializeInternal(key, keyType, jsonWriter, cts, currentDepth, variableName: null, fieldsOnly: false, isCollectionElement: true, limitInfo, collectionsBeingSerialized, ref incompleteReasons);
            bool serializedValue;
            if (key is string keyName && Redaction.Instance.IsRedactedDataKey(keyName))
            {
                WriteRedactedValue(jsonWriter, valueType, variableName: null, redactionReason: RedactionReason.Identifier, ref incompleteReasons);
                serializedValue = true;
            }
            else
            {
                serializedValue = SerializeInternal(value, valueType, jsonWriter, cts, currentDepth, variableName: null, fieldsOnly: false, isCollectionElement: true, limitInfo, collectionsBeingSerialized, ref incompleteReasons);
            }

            jsonWriter.WriteEndArray();
            return serializedKey && serializedValue;
        }

        private static void WriteRedactedValue(JsonWriter jsonWriter, Type type, string variableName, RedactionReason redactionReason, ref uint incompleteReasons)
        {
            if (variableName != null)
            {
                jsonWriter.WritePropertyName(variableName);
            }

            var notCapturedReason = redactionReason == RedactionReason.Identifier ? NotCapturedReason.redactedIdent : NotCapturedReason.redactedType;

            jsonWriter.WriteStartObject();
            jsonWriter.WritePropertyName("type");
            jsonWriter.WriteValue(type.Name);
            WriteNotCapturedReason(jsonWriter, notCapturedReason, ref incompleteReasons);
            jsonWriter.WriteEndObject();
        }

        private static void WriteNotCapturedReason(JsonWriter writer, NotCapturedReason notCapturedReason, ref uint incompleteReasons)
        {
            switch (notCapturedReason)
            {
                case NotCapturedReason.timeout:
                    DebuggerGuardrailMetrics.MarkCaptureIncomplete(ref incompleteReasons, MetricTags.DebuggerCaptureIncompleteReason.Timeout);
                    break;
                case NotCapturedReason.depth:
                    DebuggerGuardrailMetrics.MarkCaptureIncomplete(ref incompleteReasons, MetricTags.DebuggerCaptureIncompleteReason.Depth);
                    break;
                case NotCapturedReason.fieldCount:
                    DebuggerGuardrailMetrics.MarkCaptureIncomplete(ref incompleteReasons, MetricTags.DebuggerCaptureIncompleteReason.FieldCount);
                    break;
                case NotCapturedReason.collectionSize:
                    DebuggerGuardrailMetrics.MarkCaptureIncomplete(ref incompleteReasons, MetricTags.DebuggerCaptureIncompleteReason.CollectionSize);
                    break;
                case NotCapturedReason.customerCode:
                    // Skipped to avoid running customer code, so the capture really is incomplete.
                    DebuggerGuardrailMetrics.MarkCaptureIncomplete(ref incompleteReasons, MetricTags.DebuggerCaptureIncompleteReason.Other);
                    break;

                // Redaction and static members skipped to avoid running a type initializer are intended behaviour, not an incomplete capture.
                case NotCapturedReason.redactedIdent:
                case NotCapturedReason.redactedType:
                case NotCapturedReason.typeInitializer:
                    break;
                default:
                    DebuggerGuardrailMetrics.MarkCaptureIncomplete(ref incompleteReasons, MetricTags.DebuggerCaptureIncompleteReason.Other);
                    break;
            }

            WriteNotCapturedReason(writer, Enum.GetName(typeof(NotCapturedReason), notCapturedReason));
        }

        private static void WriteNotCapturedReason(JsonWriter writer, string notCapturedReason)
        {
            writer.WritePropertyName("notCapturedReason");
            writer.WriteValue(notCapturedReason);
        }

        private static string GetAutoPropertyOrFieldName(string fieldName)
        {
            const string prefix = "<";
            const string suffix = ">k__BackingField";
            var match = Regex.Match(fieldName, $"{prefix}(.+?){suffix}");
            return match.Success ? match.Groups[1].Value : fieldName;
        }

        internal static bool TryGetValue(MemberInfo fieldOrProp, object source, out object value, [NotNullWhen(true)] out Type type)
        {
            return TryGetValue(fieldOrProp, source, initializedType: null, out value, out type, out _, out _);
        }

        private static bool TryGetValue(MemberInfo fieldOrProp, object source, Type initializedType, out object value, [NotNullWhen(true)] out Type type, out NotCapturedReason? notCapturedReason, out bool runtimeError)
        {
            value = null;
            type = null;
            notCapturedReason = null;
            runtimeError = false;
            try
            {
                switch (fieldOrProp)
                {
                    case FieldInfo field:
                        {
                            if (field.FieldType.ContainsGenericParameters ||
                                field.DeclaringType?.ContainsGenericParameters == true ||
                                field.ReflectedType?.ContainsGenericParameters == true ||
                                field.FieldType.IsGenericTypeDefinition ||
                                field is System.Reflection.Emit.FieldBuilder)
                            {
                                return false;
                            }

                            if (field.IsStatic && field.DeclaringType is { IsGenericType: true, IsConstructedGenericType: false })
                            {
                                return false;
                            }

                            type = field.FieldType;

                            if (field.IsStatic)
                            {
                                if (field.IsLiteral)
                                {
                                    value = StaticMemberSafety.GetRawConstantValue(field);
                                    return true;
                                }

                                if (StaticMemberSafety.CanReadStaticMember(field, initializedType))
                                {
                                    value = field.GetValue(null);
                                    return true;
                                }

                                notCapturedReason = NotCapturedReason.typeInitializer;
                                return false;
                            }

                            if (field.DeclaringType == null || (source != null && !field.DeclaringType.IsInstanceOfType(source)))
                            {
                                return false;
                            }

                            if (source != null)
                            {
                                value = field.GetValue(source);
                                return true;
                            }

                            break;
                        }

                    case PropertyInfo property:
                        {
                            if (property.PropertyType.ContainsGenericParameters ||
                                property.DeclaringType?.ContainsGenericParameters == true ||
                                property.ReflectedType?.ContainsGenericParameters == true ||
                                property.PropertyType.IsGenericTypeDefinition)
                            {
                                return false;
                            }

                            var getMethod = property.GetGetMethod(true);
                            if (getMethod == null || getMethod is System.Reflection.Emit.MethodBuilder)
                            {
                                return false;
                            }

                            type = property.PropertyType;

                            if (getMethod.IsStatic)
                            {
                                if (StaticMemberSafety.CanReadStaticMember(property))
                                {
                                    value = property.GetValue(null);
                                    return true;
                                }

                                notCapturedReason = NotCapturedReason.typeInitializer;
                                return false;
                            }

                            if (property.DeclaringType == null || (source != null && !property.DeclaringType.IsInstanceOfType(source)))
                            {
                                return false;
                            }

                            // Exception's overridable getters, such as Message, can run customer overrides or call customer code.
                            // On .NET Framework, InnerException is virtual too, but final, because it implements _Exception.
                            if (getMethod.IsVirtual && !getMethod.IsFinal && property.DeclaringType == typeof(Exception) && source is Exception exception && !Redaction.CanCallExceptionGetter(exception, getMethod))
                            {
                                notCapturedReason = NotCapturedReason.customerCode;
                                return false;
                            }

                            if (source != null)
                            {
                                value = property.GetValue(source);
                                return true;
                            }

                            break;
                        }

                    default:
                        {
                            Log.Error(nameof(DebuggerSnapshotSerializer) + "." + nameof(TryGetValue) + ": Can't get value of {Member} from {Source}. Unsupported member info.", GetMemberInfo(fieldOrProp), source?.GetType().FullName);
                            break;
                        }
                }
            }
            catch (Exception e)
            {
                runtimeError = true;
                Log.Error(e, nameof(DebuggerSnapshotSerializer) + "." + nameof(TryGetValue) + ": Can't get value of {Member} from {Source}", GetMemberInfo(fieldOrProp), source?.GetType().FullName);
            }

            return false;

            string GetMemberInfo(MemberInfo memberInfo)
            {
                try
                {
                    if (memberInfo is FieldInfo field)
                    {
                        return $"Type: {field.FieldType.FullName}, Name: {field.Name}, Attributes: {field.Attributes.ToString()}";
                    }

                    if (memberInfo is PropertyInfo property)
                    {
                        return $"Type: {property.PropertyType.FullName}, Name: {property.Name}, Attributes: {property.Attributes.ToString()}";
                    }

                    return $"Type: {memberInfo.MemberType}, Name: {memberInfo.Name}";
                }
                catch
                {
                    return "Unknown";
                }
            }
        }

        private static CancellationTokenSource CreateCancellationTimeout()
        {
            var cts = new CancellationTokenSource();
            if (!System.Diagnostics.Debugger.IsAttached)
            {
                cts.CancelAfter(_maximumSerializationTime);
            }

            return cts;
        }

        private sealed class ObjectReferenceEqualityComparer : IEqualityComparer<object>
        {
            internal static readonly ObjectReferenceEqualityComparer Instance = new();

            public new bool Equals(object x, object y) => ReferenceEquals(x, y);

            public int GetHashCode(object obj) => RuntimeHelpers.GetHashCode(obj);
        }
    }
}
