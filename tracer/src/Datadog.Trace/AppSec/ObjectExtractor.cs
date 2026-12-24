// <copyright file="ObjectExtractor.cs" company="Datadog">
// Unless explicitly stated otherwise all files in this repository are licensed under the Apache 2 License.
// This product includes software developed at Datadog (https://www.datadoghq.com/). Copyright 2017 Datadog, Inc.
// </copyright>
#nullable enable
using System;
using System.Collections;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.Globalization;
using System.Linq;
using System.Reflection;
using System.Reflection.Emit;
#if NETFRAMEWORK
using System.Runtime.Serialization;
#endif
#if NETCOREAPP
using System.Text.Json;
#endif
using Datadog.Trace.AppSec.Waf;
using Datadog.Trace.AppSec.WafEncoding;
using Datadog.Trace.Logging;
using Datadog.Trace.Util;
using Datadog.Trace.Vendors.Serilog.Events;

namespace Datadog.Trace.AppSec
{
    internal static class ObjectExtractor
    {
        private static readonly IDatadogLogger Log = DatadogLogging.GetLoggerFor(typeof(ObjectExtractor));
        private static readonly IReadOnlyDictionary<string, object?> EmptyDictionary = new ReadOnlyDictionary<string, object?>(new Dictionary<string, object?>(0));

        private static readonly ConcurrentDictionary<Type, MemberExtractor?[]> TypeToExtractorMap = new();

        // Count of the collections that only expose it through ICollection<T> or IReadOnlyCollection<T>, such as HashSet<T>
        private static readonly ConcurrentDictionary<Type, Func<object, int>?> GenericCountAccessors = new();
        private static readonly Func<Type, Func<object, int>?> GenericCountAccessorFactory = CreateGenericCountAccessor;

        // Cached factory delegate for the default (non-DataContract) extractor.
        private static readonly Func<Type, MemberExtractor?[]> DefaultExtractorFactory = CreateDefaultExtractors;
#if NETFRAMEWORK
        private static readonly ConcurrentDictionary<Type, MemberExtractor?[]> DataContractTypeToExtractorMap = new();

        // Cached factory delegate so the DataContract path can be identified by reference downstream
        // (e.g. to apply DataContractJsonSerializer-specific scalar shapes like DateTimeOffset-as-object).
        private static readonly Func<Type, MemberExtractor?[]> DataContractExtractorFactory = CreateDataContractAwareExtractors;
#endif

        private static readonly HashSet<Type> WafProcessableTypes =
        [
            typeof(float),
            typeof(double),
            typeof(decimal),
            typeof(short),
            typeof(ushort),
            typeof(int),
            typeof(uint),
            typeof(long),
            typeof(bool),
            typeof(byte),
            typeof(ulong)
        ];

        internal static object? Extract(object? body)
            => Extract(body, TypeToExtractorMap, DefaultExtractorFactory, useSimpleDictionaryFormat: true);

#if NETFRAMEWORK
        internal static object? ExtractDataContract(object? body, bool useSimpleDictionaryFormat = false)
            => Extract(body, DataContractTypeToExtractorMap, DataContractExtractorFactory, useSimpleDictionaryFormat);
#endif

        private static object? Extract(
            object? body,
            ConcurrentDictionary<Type, MemberExtractor?[]> extractorCache,
            Func<Type, MemberExtractor?[]> createExtractors,
            bool useSimpleDictionaryFormat = false)
        {
            if (body is null)
            {
                return null;
            }

            var visited = new HashSet<object>();
            var item = ExtractType(body.GetType(), body, 0, visited, extractorCache, createExtractors, useSimpleDictionaryFormat);
            return item;
        }

        private static IReadOnlyDictionary<string, object?> ExtractProperties(
            object body,
            int depth,
            HashSet<object> visited,
            ConcurrentDictionary<Type, MemberExtractor?[]> extractorCache,
            Func<Type, MemberExtractor?[]> createExtractors,
            bool useSimpleDictionaryFormat)
        {
            try
            {
                if (!visited.Add(body))
                {
                    return EmptyDictionary;
                }
            }
            catch
            {
                // Contains and Add call GetHashCode which can throw an exception if has a custom implementation
                // If visited is empty, we could potentially get the exception only when calling Add
                return EmptyDictionary;
            }

            if (Log.IsEnabled(LogEventLevel.Debug))
            {
                Log.Debug("ExtractProperties - body: {Body}", body);
            }

            var bodyType = body.GetType();

            depth++;

            if (!extractorCache.TryGetValue(bodyType, out var memberExtractors))
            {
                memberExtractors = createExtractors(bodyType);

                // this would be expected to fail sometimes, when several threads attempt process the same body
                extractorCache.TryAdd(bodyType, memberExtractors);
            }

            var dictSize = Math.Min(WafConstants.MaxContainerSize, memberExtractors.Length);
            var dict = new Dictionary<string, object?>(dictSize);

            for (var i = 0; i < memberExtractors.Length; i++)
            {
                if (depth >= WafConstants.MaxContainerDepth)
                {
                    return dict;
                }

                if (dict.Count >= WafConstants.MaxContainerSize)
                {
                    var remaining = CountEmittedMembers(memberExtractors, i, body);
                    return remaining > 0 ? new TruncatedDictionary(dict, dict.Count + remaining) : dict;
                }

                var memberExtractor = memberExtractors[i];

                if (memberExtractor is not null)
                {
                    var value = memberExtractor.Accessor.Invoke(body);

                    // [DataMember(EmitDefaultValue = false)] means the serializer omits this member
                    // when its value is null/default — skip it to match the actual response body.
                    if (!memberExtractor.IsEmitted(value))
                    {
                        continue;
                    }

                    if (Log.IsEnabled(LogEventLevel.Debug))
                    {
                        Log.Debug("ExtractProperties - property: {BodyType}.{Name} {Value}", bodyType.FullName, memberExtractor.Name, value);
                    }

                    // Use the runtime type so polymorphic members (declared as object/interface/base)
                    // are extracted correctly, matching what the serializer actually wrote.
                    var item = value is null ? null : ExtractType(value.GetType(), value, depth, visited, extractorCache, createExtractors, useSimpleDictionaryFormat);

                    // Use the indexer rather than Add: DataContract types can resolve two members
                    // to the same name (explicit [DataMember(Name = ...)], shadowed/inherited members),
                    // and Add would throw and abort the whole extraction. Last one wins, matching the serializer.
                    dict[memberExtractor.Name] = item;
                }
            }

            return dict;
        }

        // Only the members the serializer would write count: an object whose remaining members are all
        // omitted, by [DataMember(EmitDefaultValue = false)], isn't truncated
        private static int CountEmittedMembers(MemberExtractor?[] memberExtractors, int start, object body)
        {
            var count = 0;
            for (var i = start; i < memberExtractors.Length; i++)
            {
                // a member that is always emitted counts without reading it; only an EmitDefaultValue = false one, which
                // the serializer reads too to decide whether to omit it, is read
                if (memberExtractors[i] is { } memberExtractor
                    && (memberExtractor.EmitDefaultValue || memberExtractor.IsEmitted(memberExtractor.Accessor.Invoke(body))))
                {
                    count++;
                }
            }

            return count;
        }

        private static MemberExtractor?[] CreateDefaultExtractors(Type bodyType)
        {
            var fields = bodyType.GetFields(BindingFlags.Instance | BindingFlags.NonPublic);
            if (!bodyType.GetTypeInfo().IsAnonymous())
            {
                fields = fields.Where(x => x.IsPrivate && x.Name.EndsWithOrdinal("__BackingField")).ToArray();
            }

            var fieldExtractors = new MemberExtractor[fields.Length];
            for (var i = 0; i < fields.Length; i++)
            {
                var field = fields[i];

                var propertyName = GetPropertyName(field.Name);
                if (StringUtil.IsNullOrEmpty(propertyName))
                {
                    Log.Warning("ExtractProperties - couldn't extract property name from: {FieldName}", field.Name);
                    continue;
                }

                fieldExtractors[i] = new MemberExtractor(propertyName!, field.FieldType, CreateFieldAccessor(bodyType, field));
            }

            return fieldExtractors;
        }

#if NETFRAMEWORK
        private static MemberExtractor?[] CreateDataContractAwareExtractors(Type bodyType)
        {
            return bodyType.HasCustomAttribute<DataContractAttribute>()
                ? CreateDataContractExtractors(bodyType)
                : CreateDataContractDefaultExtractors(bodyType);
        }

        private static MemberExtractor?[] CreateDataContractExtractors(Type bodyType)
        {
            var extractors = new List<MemberExtractor>();

            // GetProperties/GetFields without DeclaredOnly returns inherited public/protected members
            // but silently drops private members from base types — we handle those below.
            foreach (var property in bodyType.GetProperties(BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic))
            {
                if (property.GetIndexParameters().Length > 0
                    || property.HasCustomAttribute<IgnoreDataMemberAttribute>()
                    || property.GetCustomAttribute<DataMemberAttribute>() is not { } dataMember
                    || property.GetGetMethod(nonPublic: true) is not { } getter)
                {
                    continue;
                }

                var name = StringUtil.IsNullOrEmpty(dataMember.Name) ? property.Name : dataMember.Name;
                extractors.Add(new MemberExtractor(name!, property.PropertyType, CreatePropertyAccessor(bodyType, getter, property.PropertyType), dataMember.EmitDefaultValue));
            }

            foreach (var field in bodyType.GetFields(BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic))
            {
                if (field.HasCustomAttribute<IgnoreDataMemberAttribute>()
                    || field.GetCustomAttribute<DataMemberAttribute>() is not { } dataMember)
                {
                    continue;
                }

                var name = StringUtil.IsNullOrEmpty(dataMember.Name) ? GetPropertyName(field.Name) ?? field.Name : dataMember.Name;
                extractors.Add(new MemberExtractor(name!, field.FieldType, CreateFieldAccessor(bodyType, field), dataMember.EmitDefaultValue));
            }

            // DataContractSerializer includes private [DataMember] members from base [DataContract] types.
            // Those are invisible to the non-DeclaredOnly queries above, so walk the hierarchy explicitly.
            for (var type = bodyType.BaseType; type is not null && type != typeof(object); type = type.BaseType)
            {
                if (!type.HasCustomAttribute<DataContractAttribute>())
                {
                    break;
                }

                foreach (var property in type.GetProperties(BindingFlags.Instance | BindingFlags.NonPublic | BindingFlags.DeclaredOnly))
                {
                    var getter = property.GetGetMethod(nonPublic: true);
                    if (getter?.IsPrivate is not true
                        || property.GetIndexParameters().Length > 0
                        || property.HasCustomAttribute<IgnoreDataMemberAttribute>()
                        || property.GetCustomAttribute<DataMemberAttribute>() is not { } dataMember)
                    {
                        continue;
                    }

                    var name = StringUtil.IsNullOrEmpty(dataMember.Name) ? property.Name : dataMember.Name;
                    extractors.Add(new MemberExtractor(name!, property.PropertyType, CreatePropertyAccessor(bodyType, getter, property.PropertyType), dataMember.EmitDefaultValue));
                }

                foreach (var field in type.GetFields(BindingFlags.Instance | BindingFlags.NonPublic | BindingFlags.DeclaredOnly))
                {
                    if (!field.IsPrivate
                        || field.HasCustomAttribute<IgnoreDataMemberAttribute>()
                        || field.GetCustomAttribute<DataMemberAttribute>() is not { } dataMember)
                    {
                        continue;
                    }

                    var name = StringUtil.IsNullOrEmpty(dataMember.Name) ? GetPropertyName(field.Name) ?? field.Name : dataMember.Name;
                    extractors.Add(new MemberExtractor(name!, field.FieldType, CreateFieldAccessor(bodyType, field), dataMember.EmitDefaultValue));
                }
            }

            return extractors.ToArray();
        }

        private static MemberExtractor?[] CreateDataContractDefaultExtractors(Type bodyType)
        {
            // Anonymous types only expose get-only auto-properties, so fall back to the backing-field
            // strategy for them (DataContractJsonSerializer isn't used with anonymous types in practice,
            // but recursion can still encounter them via the default Extract path).
            if (bodyType.GetTypeInfo().IsAnonymous())
            {
                return CreateDefaultExtractors(bodyType);
            }

            // [Serializable] (non-[DataContract]) types use the serialization contract: DataContractJsonSerializer
            // emits ALL instance fields (public + private, including auto-property backing fields with their raw
            // mangled names), honoring [NonSerialized] — not the public POCO contract below.
            if (bodyType.IsSerializable)
            {
                return CreateSerializableContractExtractors(bodyType);
            }

            var extractors = new List<MemberExtractor?>();

            // For non-[DataContract] types, DataContractJsonSerializer serializes public read-write properties,
            // plus get-only *collection* properties (populated via Add) — but not get-only scalar properties.
            // Relying on compiler-generated __BackingFields would miss manually implemented properties, so
            // enumerate the serializer-visible members directly.
            foreach (var property in bodyType.GetProperties(BindingFlags.Instance | BindingFlags.Public))
            {
                if (property.GetIndexParameters().Length > 0
                    || property.HasCustomAttribute<IgnoreDataMemberAttribute>()
                    || property.GetGetMethod() is not { } getter
                    || (property.GetSetMethod() is null && !IsCollectionType(property.PropertyType)))
                {
                    continue;
                }

                // On non-[DataContract] types the serializer ignores [DataMember(Name = ...)] and uses the
                // CLR member name (verified against DataContractJsonSerializer), so do NOT rename here.
                extractors.Add(new MemberExtractor(property.Name, property.PropertyType, CreatePropertyAccessor(bodyType, getter, property.PropertyType)));
            }

            // DataContractJsonSerializer also serializes public read-write fields on non-[DataContract] types,
            // but NOT public readonly (IsInitOnly) fields.
            foreach (var field in bodyType.GetFields(BindingFlags.Instance | BindingFlags.Public))
            {
                if (field.IsInitOnly || field.HasCustomAttribute<IgnoreDataMemberAttribute>())
                {
                    continue;
                }

                extractors.Add(new MemberExtractor(field.Name, field.FieldType, CreateFieldAccessor(bodyType, field)));
            }

            return extractors.ToArray();
        }

        // [Serializable] contract: every instance field (public + private, including base types), keeping the
        // raw field name (e.g. "<Prop>k__BackingField"), honoring [NonSerialized]. Matches what
        // DataContractJsonSerializer writes for a [Serializable] type without [DataContract].
        private static MemberExtractor?[] CreateSerializableContractExtractors(Type bodyType)
        {
            var extractors = new List<MemberExtractor?>();
            for (var type = bodyType; type is not null && type != typeof(object); type = type.BaseType)
            {
                foreach (var field in type.GetFields(BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.DeclaredOnly))
                {
                    if (field.IsNotSerialized)
                    {
                        continue;
                    }

                    extractors.Add(new MemberExtractor(field.Name, field.FieldType, CreateFieldAccessor(bodyType, field)));
                }
            }

            return extractors.ToArray();
        }

        // A collection (as far as DataContractJsonSerializer serialization is concerned): anything enumerable
        // except string (which is scalar). Used to decide whether a get-only property is serialized.
        private static bool IsCollectionType(Type type)
            => type != typeof(string) && typeof(IEnumerable).IsAssignableFrom(type);
#endif

        private static Func<object, object?> CreateFieldAccessor(Type bodyType, FieldInfo field)
        {
            var dynMethod = new DynamicMethod(
                bodyType + "_get_" + field.Name,
                typeof(object),
                [typeof(object)],
                typeof(ObjectExtractor).Module,
                true);
            var ilGen = dynMethod.GetILGenerator();
            ilGen.Emit(OpCodes.Ldarg_0);
            if (bodyType.IsValueType)
            {
                ilGen.Emit(OpCodes.Unbox_Any, bodyType);
            }
            else
            {
                ilGen.Emit(OpCodes.Castclass, bodyType);
            }

            ilGen.Emit(OpCodes.Ldfld, field);
            if (field.FieldType.IsValueType)
            {
                ilGen.Emit(OpCodes.Box, field.FieldType);
            }

            ilGen.Emit(OpCodes.Ret);
            return (Func<object, object?>)dynMethod.CreateDelegate(typeof(Func<object, object?>));
        }

#if NETFRAMEWORK
        private static Func<object, object?> CreatePropertyAccessor(Type bodyType, MethodInfo getter, Type propertyType)
        {
            var dynMethod = new DynamicMethod(
                bodyType + "_get_" + getter.Name,
                typeof(object),
                [typeof(object)],
                typeof(ObjectExtractor).Module,
                true);
            var ilGen = dynMethod.GetILGenerator();
            ilGen.Emit(OpCodes.Ldarg_0);
            if (bodyType.IsValueType)
            {
                ilGen.Emit(OpCodes.Unbox, bodyType);
                ilGen.Emit(OpCodes.Call, getter);
            }
            else
            {
                ilGen.Emit(OpCodes.Castclass, bodyType);
                ilGen.Emit(getter.IsVirtual ? OpCodes.Callvirt : OpCodes.Call, getter);
            }

            if (propertyType.IsValueType)
            {
                ilGen.Emit(OpCodes.Box, propertyType);
            }

            ilGen.Emit(OpCodes.Ret);
            return (Func<object, object?>)dynMethod.CreateDelegate(typeof(Func<object, object?>));
        }
#endif

        private static string? GetPropertyName(string fieldName)
        {
            if (fieldName[0] == '<')
            {
                var end = fieldName.IndexOf('>');

                return fieldName.Substring(1, end - 1);
            }

            return null;
        }

        private static Type? GetGenericDictionaryInterface(Type type)
        {
            if (type.IsGenericType && type.GetGenericTypeDefinition() == typeof(IDictionary<,>))
            {
                return type;
            }

            foreach (var @interface in type.GetInterfaces())
            {
                if (@interface.IsGenericType && @interface.GetGenericTypeDefinition() == typeof(IDictionary<,>))
                {
                    return @interface;
                }
            }

            return null;
        }

        private static object? ExtractType(
            Type itemType,
            object value,
            int depth,
            HashSet<object> visited,
            ConcurrentDictionary<Type, MemberExtractor?[]> extractorCache,
            Func<Type, MemberExtractor?[]> createExtractors,
            bool useSimpleDictionaryFormat)
        {
            if (itemType == typeof(string))
            {
                return value;
            }

#if NETCOREAPP
            // [FromBody] object and [FromBody] JsonElement bind the body to a JsonElement, whose content isn't in its properties
            if (value is JsonElement jsonElement)
            {
                return ExtractJsonElement(jsonElement, depth);
            }

            if (value is JsonDocument jsonDocument)
            {
                return ExtractJsonElement(jsonDocument.RootElement, depth);
            }
#endif

            if (itemType.IsArray || (itemType.IsGenericType && itemType.GetGenericTypeDefinition() == typeof(List<>)))
            {
                return ExtractListOrArray(value, depth, visited, extractorCache, createExtractors, useSimpleDictionaryFormat);
            }

            // Any generic dictionary (Dictionary<,>, SortedDictionary<,>, ConcurrentDictionary<,>,
            // ImmutableDictionary<,>, ...) must be treated as a dictionary, not a plain IEnumerable.
            // DataContractJsonSerializer with UseSimpleDictionaryFormat=false (the default) writes
            // dictionaries as [{Key:k, Value:v}] arrays; with UseSimpleDictionaryFormat=true it writes
            // {k:v} objects. Fast-path the common concrete Dictionary<,> to avoid the GetInterfaces() scan.
            if (itemType.IsGenericType)
            {
                var dictionaryType = itemType.GetGenericTypeDefinition() == typeof(Dictionary<,>)
                    ? itemType
                    : GetGenericDictionaryInterface(itemType);
                if (dictionaryType is not null)
                {
#if NETFRAMEWORK
                    return useSimpleDictionaryFormat
                        ? ExtractDictionary(value, dictionaryType, depth, visited, extractorCache, createExtractors, useSimpleDictionaryFormat)
                        : ExtractDictionaryAsKeyValuePairs(value, dictionaryType, depth, visited, extractorCache, createExtractors, useSimpleDictionaryFormat);
#else
                    return ExtractDictionary(value, dictionaryType, depth, visited, extractorCache, createExtractors, useSimpleDictionaryFormat);
#endif
                }
            }

            // Non-generic types implementing IDictionary<string, object> (e.g. System.Web.Routing.RouteValueDictionary)
            var iDictionaryType = typeof(IDictionary<string, object>);
            if (iDictionaryType.IsAssignableFrom(itemType))
            {
#if NETFRAMEWORK
                return useSimpleDictionaryFormat
                    ? ExtractDictionary(value, iDictionaryType, depth, visited, extractorCache, createExtractors, useSimpleDictionaryFormat)
                    : ExtractDictionaryAsKeyValuePairs(value, iDictionaryType, depth, visited, extractorCache, createExtractors, useSimpleDictionaryFormat);
#else
                return ExtractDictionary(value, iDictionaryType, depth, visited, extractorCache, createExtractors, useSimpleDictionaryFormat);
#endif
            }

            // Old-style non-generic dictionaries (e.g. Hashtable): DataContractJsonSerializer writes them as
            // {k:v} objects with UseSimpleDictionaryFormat=true, and [{Key,Value}] arrays otherwise. Must come
            // before the IEnumerable fallback (IDictionary is also IEnumerable).
            if (value is IDictionary nonGenericDict)
            {
                return ExtractNonGenericDictionary(nonGenericDict, depth, visited, extractorCache, createExtractors, useSimpleDictionaryFormat);
            }

            // DataContractJsonSerializer and other JSON serializers emit Collection<T>, ObservableCollection<T>,
            // HashSet<T>, ISet<T>, IList<T>, and similar collection types as JSON arrays. Strings are handled
            // above; dictionaries are handled above (and they also implement IEnumerable, so this check MUST
            // follow the dictionary branches to avoid mis-routing them).
            if (value is IEnumerable)
            {
                return ExtractListOrArray(value, depth, visited, extractorCache, createExtractors, useSimpleDictionaryFormat);
            }

            if (WafProcessableTypes.Contains(itemType))
            {
                return value;
            }

            if (itemType.IsEnum)
            {
                // JSON serializers (DataContractJsonSerializer, JSON.NET, System.Text.Json) emit enums as
                // their underlying numeric value, not the name. Widen to long/ulong because the WAF encoder
                // only handles int/uint/long/ulong as numerics — smaller types (byte/short/ushort/sbyte)
                // would be silently dropped (encoded as an empty string) by the modern WAF encoder.
                var underlying = Enum.GetUnderlyingType(itemType);
                return underlying == typeof(byte) || underlying == typeof(ushort) || underlying == typeof(uint) || underlying == typeof(ulong)
                    ? (object)Convert.ToUInt64(value, CultureInfo.InvariantCulture)
                    : (object)Convert.ToInt64(value, CultureInfo.InvariantCulture);
            }

#if NETFRAMEWORK
            // DataContractJsonSerializer writes DateTimeOffset as an object {"DateTime": "...", "OffsetMinutes": N},
            // not a scalar string. Mirror that shape on the DataContract path so the API Security schema matches.
            if (itemType == typeof(DateTimeOffset) && ReferenceEquals(createExtractors, DataContractExtractorFactory))
            {
                var dto = (DateTimeOffset)value;
                return new Dictionary<string, object?>(2)
                {
                    ["DateTime"] = dto.UtcDateTime.ToString("o"),
                    ["OffsetMinutes"] = (long)dto.Offset.TotalMinutes,
                };
            }
#endif

            // Uri is emitted as a JSON string by DataContractJsonSerializer (Uri.ToString() is the URI text),
            // so treat it as a scalar rather than recursing into its properties (which would yield an object).
            var unhandledType = itemType == typeof(Guid) || itemType == typeof(Uri) || itemType == typeof(DateTime) || itemType == typeof(DateTimeOffset) || itemType == typeof(TimeSpan) || itemType.IsPrimitive;
#if NET6_0_OR_GREATER
            unhandledType = unhandledType || itemType == typeof(DateOnly) || itemType == typeof(TimeOnly);
#endif
            if (unhandledType)
            {
                return value.ToString();
            }

            var nestedDict = ExtractProperties(value, depth, visited, extractorCache, createExtractors, useSimpleDictionaryFormat);
            return nestedDict;
        }

        private static IReadOnlyDictionary<string, object?> ExtractDictionary(
            object value,
            Type dictType,
            int depth,
            HashSet<object> visited,
            ConcurrentDictionary<Type, MemberExtractor?[]> extractorCache,
            Func<Type, MemberExtractor?[]> createExtractors,
            bool useSimpleDictionaryFormat)
        {
            if (!visited.Add(value))
            {
                return EmptyDictionary;
            }

            depth++;
            if (depth >= WafConstants.MaxContainerDepth)
            {
                return EmptyDictionary;
            }

            var gtkvp = typeof(KeyValuePair<,>);
            var tkvp = gtkvp.MakeGenericType(dictType.GetGenericArguments());
            var keyProp = tkvp.GetProperty("Key");
            var valueProp = tkvp.GetProperty("Value");

            var sourceDict = value as IEnumerable;
            var count = GetCount(value);
            var items = CreateDictionary(count);

            if (sourceDict is not null && keyProp is not null && valueProp is not null)
            {
                var enumerator = sourceDict.GetEnumerator();
                try
                {
                    var read = 0;
                    while (items.Count < WafConstants.MaxContainerSize && enumerator.MoveNext())
                    {
                        read++;
                        var item = enumerator.Current;
                        var dictKey = keyProp.GetValue(item)?.ToString();
                        var dictValue = valueProp.GetValue(item);

                        if (dictKey is not null)
                        {
                            if (dictValue is null)
                            {
                                items.Add(dictKey, null);
                            }
                            else
                            {
                                var extractedvalue = ExtractType(dictValue.GetType(), dictValue, depth, visited, extractorCache, createExtractors, useSimpleDictionaryFormat);
                                items.Add(dictKey, extractedvalue);
                            }
                        }
                    }

                    return CompleteDictionary(items, enumerator, count, read);
                }
                finally
                {
                    (enumerator as IDisposable)?.Dispose();
                }
            }

            return items;
        }

#if NETFRAMEWORK
        // DataContractJsonSerializer with UseSimpleDictionaryFormat=false serializes Dictionary<K,V>
        // as [{Key:k, Value:v}] arrays rather than {k:v} objects. Mirror that structure.
        private static List<object?> ExtractDictionaryAsKeyValuePairs(
            object value,
            Type dictType,
            int depth,
            HashSet<object> visited,
            ConcurrentDictionary<Type, MemberExtractor?[]> extractorCache,
            Func<Type, MemberExtractor?[]> createExtractors,
            bool useSimpleDictionaryFormat)
        {
            if (!visited.Add(value))
            {
                return [];
            }

            // Mirrors ExtractProperties: once the incremented depth reaches the limit, stop recursing
            // into children instead of descending unbounded (which previously risked a stack overflow).
            depth++;
            if (depth >= WafConstants.MaxContainerDepth)
            {
                return [];
            }

            var gtkvp = typeof(KeyValuePair<,>);
            var tkvp = gtkvp.MakeGenericType(dictType.GetGenericArguments());
            var keyProp = tkvp.GetProperty("Key");
            var valueProp = tkvp.GetProperty("Value");

            var sourceDict = value as IEnumerable;
            var count = GetCount(value);
            var items = CreateList(count);

            if (sourceDict is not null && keyProp is not null && valueProp is not null)
            {
                var enumerator = sourceDict.GetEnumerator();
                try
                {
                    while (items.Count < WafConstants.MaxContainerSize && enumerator.MoveNext())
                    {
                        var entry = enumerator.Current;
                        var dictKey = keyProp.GetValue(entry);
                        var dictValue = valueProp.GetValue(entry);

                        var pair = new Dictionary<string, object?>(2)
                        {
                            ["Key"] = dictKey is null ? null : ExtractType(dictKey.GetType(), dictKey, depth, visited, extractorCache, createExtractors, useSimpleDictionaryFormat),
                            ["Value"] = dictValue is null ? null : ExtractType(dictValue.GetType(), dictValue, depth, visited, extractorCache, createExtractors, useSimpleDictionaryFormat),
                        };
                        items.Add(pair);
                    }

                    return CompleteList(items, enumerator, count, items.Count);
                }
                finally
                {
                    (enumerator as IDisposable)?.Dispose();
                }
            }

            return items;
        }
#endif

        // Non-generic IDictionary (e.g. Hashtable): map form ({k:v}) when useSimpleDictionaryFormat is true,
        // key/value entry arrays ([{Key,Value}]) otherwise — mirroring DataContractJsonSerializer.
        private static object ExtractNonGenericDictionary(
            IDictionary source,
            int depth,
            HashSet<object> visited,
            ConcurrentDictionary<Type, MemberExtractor?[]> extractorCache,
            Func<Type, MemberExtractor?[]> createExtractors,
            bool useSimpleDictionaryFormat)
        {
            var count = source.Count;

            // Mirrors ExtractProperties: once the incremented depth reaches the limit, stop recursing
            // into children instead of descending unbounded (which previously risked a stack overflow).
            depth++;
            var depthExceeded = depth >= WafConstants.MaxContainerDepth;

            if (useSimpleDictionaryFormat)
            {
                if (!visited.Add(source) || depthExceeded)
                {
                    return EmptyDictionary;
                }

                var map = CreateDictionary(count);
                var mapEnumerator = source.GetEnumerator();
                var read = 0;
                while (map.Count < WafConstants.MaxContainerSize && mapEnumerator.MoveNext())
                {
                    read++;
                    var entry = mapEnumerator.Entry;
                    var key = entry.Key?.ToString();
                    if (key is null)
                    {
                        continue;
                    }

                    map[key] = entry.Value is null ? null : ExtractType(entry.Value.GetType(), entry.Value, depth, visited, extractorCache, createExtractors, useSimpleDictionaryFormat);
                }

                return CompleteDictionary(map, mapEnumerator, count, read);
            }

            if (!visited.Add(source) || depthExceeded)
            {
                return new List<object?>();
            }

            var items = CreateList(count);
            var enumerator = source.GetEnumerator();
            while (items.Count < WafConstants.MaxContainerSize && enumerator.MoveNext())
            {
                var entry = enumerator.Entry;
                items.Add(new Dictionary<string, object?>(2)
                {
                    ["Key"] = entry.Key is null ? null : ExtractType(entry.Key.GetType(), entry.Key, depth, visited, extractorCache, createExtractors, useSimpleDictionaryFormat),
                    ["Value"] = entry.Value is null ? null : ExtractType(entry.Value.GetType(), entry.Value, depth, visited, extractorCache, createExtractors, useSimpleDictionaryFormat),
                });
            }

            return CompleteList(items, enumerator, count, items.Count);
        }

        private static List<object?> ExtractListOrArray(
            object value,
            int depth,
            HashSet<object> visited,
            ConcurrentDictionary<Type, MemberExtractor?[]> extractorCache,
            Func<Type, MemberExtractor?[]> createExtractors,
            bool useSimpleDictionaryFormat)
        {
            if (value is not IEnumerable source)
            {
                return [];
            }

            // Track the collection instance so self-referential collections terminate with an empty
            // cycle marker instead of recursing until a stack overflow (matches object/dictionary paths).
            if (!visited.Add(value))
            {
                return [];
            }

            depth++;
            if (depth >= WafConstants.MaxContainerDepth)
            {
                return [];
            }

            var count = GetCount(value);
            var items = CreateList(count);

            var enumerator = source.GetEnumerator();
            try
            {
                while (items.Count < WafConstants.MaxContainerSize && enumerator.MoveNext())
                {
                    var item = enumerator.Current;
                    if (item is null)
                    {
                        items.Add(item);
                    }
                    else
                    {
                        var extractedvalue = ExtractType(item.GetType(), item, depth, visited, extractorCache, createExtractors, useSimpleDictionaryFormat);
                        items.Add(extractedvalue);
                    }
                }

                return CompleteList(items, enumerator, count, items.Count);
            }
            finally
            {
                (enumerator as IDisposable)?.Dispose();
            }
        }

#if NETCOREAPP
        // The parser accepts strings and numbers it can't convert, such as a lone escaped surrogate or a number out of the
        // double range: their raw text keeps them visible to the WAF without failing the extraction of the rest of the body
        private static object? ExtractJsonElement(JsonElement element, int depth)
            => element.ValueKind switch
            {
                JsonValueKind.Object => ExtractJsonObject(element, depth),
                JsonValueKind.Array => ExtractJsonArray(element, depth),
                JsonValueKind.String => ExtractJsonString(element),
                JsonValueKind.Number => ExtractJsonNumber(element),
                JsonValueKind.True => true,
                JsonValueKind.False => false,
                _ => null,
            };

        private static string? ExtractJsonString(JsonElement element)
        {
            try
            {
                return element.GetString();
            }
            catch (InvalidOperationException)
            {
                return element.GetRawText();
            }
        }

        private static object ExtractJsonNumber(JsonElement element)
        {
            if (element.TryGetInt64(out var signed))
            {
                return signed;
            }

            if (element.TryGetUInt64(out var unsigned))
            {
                return unsigned;
            }

            return element.TryGetDouble(out var number) && double.IsFinite(number) ? number : element.GetRawText();
        }

        private static object ExtractJsonObject(JsonElement element, int depth)
        {
            depth++;
            if (depth >= WafConstants.MaxContainerDepth)
            {
                return EmptyDictionary;
            }

            // counting the properties only walks the parsed document, unlike a customer collection
            var count = 0;
            foreach (var unused in element.EnumerateObject())
            {
                count++;
            }

            var items = CreateDictionary(count);
            var enumerator = element.EnumerateObject();
            var read = 0;
            while (items.Count < WafConstants.MaxContainerSize && enumerator.MoveNext())
            {
                read++;
                var property = enumerator.Current;
                items[ExtractJsonName(property)] = ExtractJsonElement(property.Value, depth);
            }

            return CompleteDictionary(items, enumerator, count, read);
        }

        private static string ExtractJsonName(JsonProperty property)
        {
            try
            {
                return property.Name;
            }
            catch (InvalidOperationException)
            {
                // the raw text of the property starts with its escaped name, which ends at the first unescaped quote
                var raw = property.ToString();
                var end = 1;
                while (end < raw.Length && raw[end] != '"')
                {
                    end += raw[end] == '\\' ? 2 : 1;
                }

                return raw.Substring(1, Math.Min(end, raw.Length) - 1);
            }
        }

        private static List<object?> ExtractJsonArray(JsonElement element, int depth)
        {
            depth++;
            if (depth >= WafConstants.MaxContainerDepth)
            {
                return [];
            }

            var count = element.GetArrayLength();
            var items = CreateList(count);
            var enumerator = element.EnumerateArray();
            while (items.Count < WafConstants.MaxContainerSize && enumerator.MoveNext())
            {
                items.Add(ExtractJsonElement(enumerator.Current, depth));
            }

            return CompleteList(items, enumerator, count, items.Count);
        }
#endif

        private static int? GetCount(object value)
        {
            if (value is ICollection collection)
            {
                return collection.Count;
            }

            var type = value.GetType();
#if NETCOREAPP3_1_OR_GREATER
            // Caching a collectible type would keep its AssemblyLoadContext from unloading
            if (type.IsCollectible)
            {
                return CreateGenericCountAccessor(type)?.Invoke(value);
            }
#endif
            return GenericCountAccessors.GetOrAdd(type, GenericCountAccessorFactory)?.Invoke(value);
        }

        // A type with generic views of different element types, which can have different counts, has no count known to
        // match its non-generic enumeration
        private static Func<object, int>? CreateGenericCountAccessor(Type type)
        {
            Type? elementType = null;
            PropertyInfo? countProperty = null;
            foreach (var collectionType in type.GetInterfaces())
            {
                if (!collectionType.IsGenericType)
                {
                    continue;
                }

                var definition = collectionType.GetGenericTypeDefinition();
                if (definition != typeof(ICollection<>) && definition != typeof(IReadOnlyCollection<>))
                {
                    continue;
                }

                var viewElementType = collectionType.GetGenericArguments()[0];
                if (elementType is not null && elementType != viewElementType)
                {
                    return null;
                }

                elementType = viewElementType;
                countProperty ??= collectionType.GetProperty(nameof(ICollection.Count));
            }

            return countProperty is null ? null : obj => (int)countProperty.GetValue(obj)!;
        }

        // A source whose count is known over the limit fills a container that can be marked as truncated without copying it
        private static List<object?> CreateList(int? count)
            => count > WafConstants.MaxContainerSize ? new TruncatedList() : new List<object?>(Math.Min(WafConstants.MaxContainerSize, count ?? 0));

        private static Dictionary<string, object?> CreateDictionary(int? count)
            => count > WafConstants.MaxContainerSize ? new TruncatedDictionary() : new Dictionary<string, object?>(Math.Min(WafConstants.MaxContainerSize, count ?? 0));

        // A source with a known count over the limit was given a Truncated container, which is marked in place; one without a
        // count is copied. Same for CompleteDictionary.
        private static List<object?> CompleteList(List<object?> items, IEnumerator enumerator, int? count, int read)
        {
            if (GetCutCount(enumerator, count, read, items.Count) is not { } originalCount)
            {
                return items;
            }

            if (items is TruncatedList truncated)
            {
                truncated.OriginalCount = originalCount;
                return truncated;
            }

            return new TruncatedList(items, originalCount);
        }

        private static Dictionary<string, object?> CompleteDictionary(Dictionary<string, object?> items, IEnumerator enumerator, int? count, int read)
        {
            if (GetCutCount(enumerator, count, read, items.Count) is not { } originalCount)
            {
                return items;
            }

            if (items is TruncatedDictionary truncated)
            {
                truncated.OriginalCount = originalCount;
                return truncated;
            }

            return new TruncatedDictionary(items, originalCount);
        }

        // The original count of a source the extraction cut, null when it stopped with no source entries left. Keys can
        // collapse when they're converted to strings, so a source over the limit isn't cut if all its entries fit. Without
        // a count, the source has entries left if it has another one, which isn't read.
        private static int? GetCutCount(IEnumerator enumerator, int? count, int read, int extracted)
        {
            if (extracted < WafConstants.MaxContainerSize)
            {
                return null;
            }

            if (count is { } sourceCount)
            {
                return read < sourceCount ? sourceCount : null;
            }

            return enumerator.MoveNext() ? WafConstants.MaxContainerSize + 1 : null;
        }

        private sealed class TruncatedList : List<object?>, ITruncatedContainer
        {
            public TruncatedList()
                : base(WafConstants.MaxContainerSize)
            {
            }

            public TruncatedList(List<object?> items, int originalCount)
                : base(items) => OriginalCount = originalCount;

            public int OriginalCount { get; set; }
        }

        // Created for a source over the limit before its keys are converted, so it stays unmarked, with OriginalCount 0,
        // when they collapse under the limit
        private sealed class TruncatedDictionary : Dictionary<string, object?>, ITruncatedContainer
        {
            public TruncatedDictionary()
                : base(WafConstants.MaxContainerSize)
            {
            }

            public TruncatedDictionary(Dictionary<string, object?> items, int originalCount)
                : base(items) => OriginalCount = originalCount;

            public int OriginalCount { get; set; }
        }

        private sealed class MemberExtractor
        {
            // Pre-computed default value for value types when EmitDefaultValue=false,
            // used by IsDefault() to avoid allocating a new instance on every member check.
            private readonly object? _valueTypeDefault;

            public MemberExtractor(string name, Type type, Func<object, object?> accessor, bool emitDefaultValue = true)
            {
                Name = name;
                Type = type;
                Accessor = accessor;
                EmitDefaultValue = emitDefaultValue;
                if (!emitDefaultValue && type.IsValueType)
                {
                    _valueTypeDefault = Activator.CreateInstance(type);
                }
            }

            public string Name { get; }

            public Type Type { get; }

            public Func<object, object?> Accessor { get; }

            public bool EmitDefaultValue { get; }

            public bool IsEmitted(object? value) => EmitDefaultValue || !IsDefault(value);

            private bool IsDefault(object? value)
                => value is null || (_valueTypeDefault is not null && value.Equals(_valueTypeDefault));
        }
    }
}
