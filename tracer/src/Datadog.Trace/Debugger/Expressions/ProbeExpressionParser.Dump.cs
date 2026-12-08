// <copyright file="ProbeExpressionParser.Dump.cs" company="Datadog">
// Unless explicitly stated otherwise all files in this repository are licensed under the Apache 2 License.
// This product includes software developed at Datadog (https://www.datadoghq.com/). Copyright 2017 Datadog, Inc.
// </copyright>

using System;
using System.Collections;
using System.Collections.Generic;
using System.Linq;
using System.Linq.Expressions;
using System.Reflection;
using System.Text;
using Datadog.Trace.Debugger.Helpers;
using Datadog.Trace.Debugger.Snapshots;
using Datadog.Trace.Util;
using static Datadog.Trace.Debugger.Expressions.ProbeExpressionParserHelper;

namespace Datadog.Trace.Debugger.Expressions;

internal partial class ProbeExpressionParser<T>
{
    private const string UndefinedValueDump = nameof(Expressions.UndefinedValue);
    private const string RedactedValueDump = "{redacted}";

    // A CoreLib type's own members aren't customer code.
    private static readonly Assembly CoreLibAssembly = typeof(object).Assembly;

    // CoreLib exceptions whose Message formats values that can be customer objects: on .NET Core,
    // ReflectionTypeLoadException reads each loader exception's Message, and SwitchExpressionException formats the
    // unmatched value. .NET Framework has no SwitchExpressionException, so it's looked up by name and can be null.
    private static readonly Type ReflectionTypeLoadExceptionType = typeof(ReflectionTypeLoadException);
    private static readonly Type SwitchExpressionExceptionType = CoreLibAssembly.GetType("System.Runtime.CompilerServices.SwitchExpressionException");

    // Read as a field, so a Message override never runs.
    private static readonly FieldInfo ExceptionMessageField = typeof(Exception).GetField("_message", BindingFlags.Instance | BindingFlags.NonPublic);

    private static FieldInfo[] GetSafeFieldsForDump(FieldInfo[] fields)
    {
        var writeIndex = 0;
        for (var readIndex = 0; readIndex < fields.Length; readIndex++)
        {
            var field = fields[readIndex];
            if (!field.IsStatic || field.IsLiteral || StaticMemberSafety.CanReadStaticMember(field))
            {
                fields[writeIndex++] = field;
            }
        }

        if (writeIndex == fields.Length)
        {
            return fields;
        }

        var safeFields = new FieldInfo[writeIndex];
        Array.Copy(fields, safeFields, writeIndex);
        return safeFields;
    }

    private static object GetFieldValueForDump(FieldInfo field, object source)
    {
        return field.IsLiteral ? StaticMemberSafety.GetRawConstantValue(field) : field.GetValue(field.IsStatic ? null : source);
    }

    // IDictionary<,> and IReadOnlyDictionary<,> don't implement IDictionary, so IsTypeSupportIndex doesn't see them.
    private static bool IsGenericDictionaryInterface(Type type)
    {
        if (!type.IsInterface || !type.IsGenericType)
        {
            return false;
        }

        var definition = type.GetGenericTypeDefinition();
        return definition == typeof(IDictionary<,>) || definition == typeof(IReadOnlyDictionary<,>);
    }

    private static bool IsDictionaryEntryEnumerable(Type type)
    {
        return type.IsGenericType && type.GetGenericTypeDefinition() == typeof(IEnumerable<>) && IsDictionaryEntryType(type.GetGenericArguments()[0]);
    }

    // Message and StackTrace are virtual, so they run only on a CoreLib runtime type. AggregateException and
    // ArgumentOutOfRangeException also format values in their Message and are still called.
    private static bool CanCallExceptionMembers(Type exceptionType)
    {
        return ReferenceEquals(exceptionType.Assembly, CoreLibAssembly) &&
               !ReferenceEquals(exceptionType, ReflectionTypeLoadExceptionType) &&
               !ReferenceEquals(exceptionType, SwitchExpressionExceptionType);
    }

    private static string DumpException(Exception exception, string prefix)
    {
        var runtimeType = exception.GetType();
        if (CanCallExceptionMembers(runtimeType))
        {
            return $"{prefix}{runtimeType.FullName}, {exception.Message}, {exception.StackTrace}";
        }

        // Any other runtime type shows the message it was constructed with, without calling any member.
        return ExceptionMessageField?.GetValue(exception) is string message
                   ? $"{prefix}{runtimeType.FullName}, {message}"
                   : $"{prefix}{runtimeType.FullName}";
    }

    // Reading Key on a CoreLib KeyValuePair<,> or DictionaryEntry runs no customer code.
    private static bool IsRedactedDictionaryEntry(object value)
    {
        var type = value.GetType();
        return IsDictionaryEntryType(type) && ShouldRedactDictionaryKey(type.GetProperty(nameof(DictionaryEntry.Key)).GetValue(value));
    }

    // Reads the value once into an object variable, then renders nullDump for null, {redacted} for a redacted
    // runtime type, or dump(variable).
    private static BlockExpression DumpRuntimeValueExpression(
        Expression expression,
        Expression nullDump,
        Func<ParameterExpression, Expression> dump,
        List<ParameterExpression> scopeMembers)
    {
        var value = Expression.Variable(typeof(object), "dumpValue");
        scopeMembers.Add(value);
        var declaredType = Nullable.GetUnderlyingType(expression.Type) ?? expression.Type;
        var isRedacted = Expression.Call(
            GetMethodByReflection(typeof(Redaction), nameof(Redaction.IsRedactedRuntimeValue), [typeof(object), typeof(Type)]),
            value,
            Expression.Constant(declaredType, typeof(Type)));

        return Expression.Block(
            Expression.Assign(value, Expression.Convert(expression, typeof(object))),
            Expression.Condition(
                Expression.ReferenceEqual(value, Expression.Constant(null)),
                nullDump,
                Expression.Condition(isRedacted, Expression.Constant(RedactedValueDump), dump(value))));
    }

    private Expression DumpExpression(Expression expression, List<ParameterExpression> scopeMembers)
    {
        var type = expression.Type;
        if (ShouldRedactValue(null, type))
        {
            return RedactedValue();
        }

        if (type == ProbeExpressionParserHelper.UndefinedValueType)
        {
            return Expression.Constant(UndefinedValueDump);
        }

        var nullDump = Expression.Constant("null");
        if (Datadog.Trace.Debugger.Helpers.TypeExtensions.IsSimple(type) ||
            Redaction.AllowedTypesSafeToCallToString.Contains(type))
        {
            var toStringMethod = GetMethodByReflection(typeof(object), nameof(object.ToString), Type.EmptyTypes);
            if (type.IsValueType || type.IsSealed)
            {
                return Expression.Call(expression, toStringMethod);
            }

            // Uri and StackTrace aren't sealed, and no subclass of them is allowed, so only an exact match may run ToString.
            return DumpRuntimeValueExpression(
                expression,
                nullDump,
                value => Expression.Condition(Expression.TypeEqual(value, type), Expression.Call(value, toStringMethod), DumpFieldsOrKeyValueExpression(value, type, scopeMembers)),
                scopeMembers);
        }

        if (typeof(Exception).IsAssignableFrom(type))
        {
            var dumpExceptionMethod = GetMethodByReflection(typeof(ProbeExpressionParser<T>), nameof(DumpException), [typeof(Exception), typeof(string)]);
            return DumpRuntimeValueExpression(
                expression,
                Expression.Constant(type.FullName, typeof(string)),
                value => Expression.Call(dumpExceptionMethod, Expression.Convert(value, typeof(Exception)), Expression.Constant(null, typeof(string))),
                scopeMembers);
        }

        if (IsDictionaryDumpType(type))
        {
            // The declared type may be an interface over a customer dictionary, or a wrapper such as ReadOnlyDictionary.
            return DumpRuntimeValueExpression(expression, nullDump, value => DumpFieldsOrKeyValueExpression(value, type, scopeMembers), scopeMembers);
        }

        if (type.IsArray)
        {
            // An array's enumerator can't be customer code.
            return DumpRuntimeValueExpression(expression, nullDump, value => DumpCollectionExpression(value, type, scopeMembers), scopeMembers);
        }

        if (IsSafeCollection(type) && (type.IsInterface || Redaction.IsSupportedCollection(type)))
        {
            // Enumerate only the collection types snapshot capture supports, so a customer enumerator never runs.
            return DumpRuntimeValueExpression(
                expression,
                nullDump,
                value => Expression.Condition(
                    Expression.Call(GetMethodByReflection(typeof(Redaction), nameof(Redaction.IsSupportedCollection), [typeof(object)]), value),
                    DumpCollectionExpression(value, type, scopeMembers),
                    DumpFieldsOrKeyValueExpression(value, type, scopeMembers)),
                scopeMembers);
        }

        // KeyValuePair<,> and DictionaryEntry implement no interface, so only these declared types can hold one. An
        // entry is redacted by its key, as it is when an index returns it.
        if (type == typeof(object) || type == typeof(ValueType) || IsDictionaryEntryType(Nullable.GetUnderlyingType(type) ?? type))
        {
            var isRedactedEntryMethod = GetMethodByReflection(typeof(ProbeExpressionParser<T>), nameof(IsRedactedDictionaryEntry), [typeof(object)]);
            return DumpRuntimeValueExpression(
                expression,
                nullDump,
                value => Expression.Condition(Expression.Call(isRedactedEntryMethod, value), Expression.Constant(RedactedValueDump), DumpFieldsOrKeyValueExpression(value, type, scopeMembers)),
                scopeMembers);
        }

        return DumpRuntimeValueExpression(expression, nullDump, value => DumpFieldsOrKeyValueExpression(value, type, scopeMembers), scopeMembers);
    }

    private Expression DumpFieldsOrKeyValueExpression(ParameterExpression value, Type declaredType, List<ParameterExpression> scopeMembers)
    {
        // A sealed declared type is the runtime type, except that a Nullable holds its underlying type.
        var type = Nullable.GetUnderlyingType(declaredType) ?? declaredType;
        if (type.IsSealed && !IsMicrosoftKeyValueCollection(type))
        {
            return DumpFieldsExpression(value, scopeMembers);
        }

        var dumpKeyValueCollection = Expression.Call(
            Expression.Constant(this),
            GetMethodByReflection(typeof(ProbeExpressionParser<T>), nameof(DumpKeyValueCollection), [typeof(object), typeof(Type)]),
            value,
            Expression.Constant(type, typeof(Type)));
        return Expression.Coalesce(dumpKeyValueCollection, DumpFieldsExpression(value, scopeMembers));
    }

    // A dictionary snapshot capture supports is enumerated, and another Microsoft key-value collection shows the
    // declared type name. Any other runtime type returns null and gets its fields dumped.
    private string DumpKeyValueCollection(object value, Type declaredType)
    {
        if (Redaction.IsSupportedDictionary(value))
        {
            return DumpCollection(value, typeof(IDictionary));
        }

        return IsMicrosoftKeyValueCollection(value.GetType()) ? declaredType.FullName : null;
    }

    // A field dump can print a key-value collection's values apart from their keys, so key redaction can't apply:
    // SortedList and FrozenDictionary keep their values in arrays, and the state of a log call in an object array.
    // Every one is IEnumerable, which skips the interface scan for most other types.
    private bool IsMicrosoftKeyValueCollection(Type type)
    {
        return IsMicrosoftType(type) &&
               typeof(IEnumerable).IsAssignableFrom(type) &&
               (typeof(IDictionary).IsAssignableFrom(type) || type.GetInterfaces().Any(IsDictionaryEntryEnumerable));
    }

    // DumpCollectionExpression takes the first generic argument as the item type, which is the key type for a
    // dictionary, so a dictionary type never goes through it.
    private bool IsDictionaryDumpType(Type type)
    {
        return IsSafeNonGenericDictionary(type) ||
               (IsMicrosoftType(type) &&
                (IsGenericDictionaryInterface(type) || type.GetInterfaces().Any(IsGenericDictionaryInterface)));
    }

    private BlockExpression DumpCollectionExpression(Expression value, Type collectionType, List<ParameterExpression> scopeMembers)
    {
        var collection = Expression.Convert(value, collectionType);
        var loopItemType = collectionType.IsGenericType ? collectionType.GetGenericArguments()[0] : typeof(object);
        var enumerableType = typeof(IEnumerable<>).MakeGenericType(loopItemType);
        var enumeratorType = typeof(IEnumerator<>).MakeGenericType(loopItemType);
        var stringBuilderAppend = GetMethodByReflection(typeof(StringBuilder), nameof(StringBuilder.Append), new[] { typeof(string) });
        var getEnumeratorCall = Expression.Call(collection, GetMethodByReflection(enumerableType, nameof(IEnumerable.GetEnumerator), Type.EmptyTypes));

        var expressions = new List<Expression>();
        var loopItem = Expression.Variable(loopItemType, "loopItem");
        scopeMembers.Add(loopItem);

        var enumeratorVar = Expression.Variable(enumeratorType, "enumerator");
        scopeMembers.Add(enumeratorVar);
        expressions.Add(enumeratorVar);
        var moveNextCall = Expression.Call(enumeratorVar, GetMethodByReflection(typeof(IEnumerator), nameof(IEnumerator.MoveNext), Type.EmptyTypes));

        expressions.Add(Expression.Assign(enumeratorVar, getEnumeratorCall));

        var index = Expression.Variable(typeof(int), "index");
        scopeMembers.Add(index);
        expressions.Add(Expression.Assign(index, Expression.Constant(0)));

        var result = Expression.Variable(typeof(StringBuilder), "itemValues");
        scopeMembers.Add(result);
        expressions.Add(Expression.Assign(result, Expression.New(typeof(StringBuilder).GetConstructor(Type.EmptyTypes))));

        expressions.Add(Expression.Call(result, stringBuilderAppend, Expression.Constant("[")));

        var dumpObjectCallExpression = Expression.Call(
            result,
            stringBuilderAppend,
            Expression.Call(
                Expression.Constant(this),
                GetMethodByReflection(typeof(ProbeExpressionParser<T>), nameof(DumpObject), new[] { typeof(object), typeof(Type), typeof(string), typeof(int) }),
                loopItem,
                Expression.Constant(loopItem.Type),
                Expression.Constant(string.Empty),
                Expression.Constant(1) /* no nested collection */));

        var condition = Expression.AndAlso(
            Expression.Equal(moveNextCall, Expression.Constant(true)),
            Expression.LessThan(index, Expression.Constant(3)));

        var breakLabel = Expression.Label("loopBreak");
        var loopBodyExpression = Expression.IfThenElse(
            Expression.Equal(moveNextCall, Expression.Constant(true)),
            Expression.Block(
                new[] { loopItem },
                BudgetCheck(),
                Expression.IfThenElse(
                    Expression.LessThan(index, Expression.Constant(3)),
                    Expression.Block(
                        Expression.IfThen(
                            Expression.GreaterThan(index, Expression.Constant(0)),
                            Expression.Call(result, stringBuilderAppend, Expression.Constant(", "))),
                        Expression.Assign(loopItem, Expression.Property(enumeratorVar, "Current")),
                        dumpObjectCallExpression,
                        Expression.PostIncrementAssign(index)),
                    Expression.Block(
                        Expression.Call(result, stringBuilderAppend, Expression.Constant(", ...")),
                        Expression.Break(breakLabel)))),
            Expression.Break(breakLabel));

        expressions.Add(Expression.Loop(loopBodyExpression, breakLabel));
        expressions.Add(Expression.Call(result, stringBuilderAppend, Expression.Constant("]")));
        expressions.Add(Expression.Call(result, GetMethodByReflection(typeof(StringBuilder), nameof(StringBuilder.ToString), Type.EmptyTypes)));
        return Expression.Block(expressions);
    }

    private BlockExpression DumpFieldsExpression(Expression expression, List<ParameterExpression> scopeMembers)
    {
        const BindingFlags flags = BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Static | BindingFlags.Instance | BindingFlags.DeclaredOnly;
        var getTypeMethod = GetMethodByReflection(typeof(object), nameof(object.GetType), Type.EmptyTypes);
        var getFieldsMethod = GetMethodByReflection(typeof(Type), nameof(Type.GetFields), [typeof(BindingFlags)]);
        var getSafeFieldsMethod = GetMethodByReflection(typeof(ProbeExpressionParser<T>), nameof(GetSafeFieldsForDump), [typeof(FieldInfo[])]);
        var orderByMethod = GetMethodByReflection(typeof(System.Linq.Enumerable), nameof(System.Linq.Enumerable.OrderBy), [typeof(IEnumerable<>), typeof(Func<,>)], [typeof(FieldInfo), typeof(int)]);
        var toArray = GetMethodByReflection(typeof(System.Linq.Enumerable), nameof(System.Linq.Enumerable.ToArray), [typeof(IEnumerable<>)], [typeof(FieldInfo)]);

        ParameterExpression parameterExp = Expression.Parameter(typeof(FieldInfo), "fieldInfo");
        MemberExpression propertyExp = Expression.Property(parameterExp, "MetadataToken");
        Expression<Func<FieldInfo, int>> lambdaExp = Expression.Lambda<Func<FieldInfo, int>>(propertyExp, parameterExp);
        var fieldInfoArray = Expression.Call(null, getSafeFieldsMethod, Expression.Call(Expression.Call(expression, getTypeMethod), getFieldsMethod, Expression.Constant(flags)));
        var fieldInfoOrderedArray = Expression.Call(null, toArray, Expression.Call(null, orderByMethod, fieldInfoArray, lambdaExp));
        var stringBuilderAppend = GetMethodByReflection(typeof(StringBuilder), nameof(StringBuilder.Append), [typeof(string)]);
        var expressions = new List<Expression>();

        var fields = Expression.Variable(typeof(FieldInfo[]), "fieldsArray");
        scopeMembers.Add(fields);
        expressions.Add(Expression.Assign(fields, fieldInfoOrderedArray));

        var result = Expression.Variable(typeof(StringBuilder), "fieldValues");
        scopeMembers.Add(result);
        expressions.Add(Expression.Assign(result, Expression.New(typeof(StringBuilder).GetConstructor(Type.EmptyTypes))));

        var index = Expression.Variable(typeof(int), "index");
        scopeMembers.Add(index);
        expressions.Add(Expression.Assign(index, Expression.Constant(0)));

        // Loop Content
        var fieldAtIndex = Expression.ArrayIndex(fields, index);
        var fieldTypeExpression = Expression.Property(fieldAtIndex, typeof(FieldInfo), nameof(FieldInfo.FieldType));
        var fieldNameExpression = Expression.Property(fieldAtIndex, typeof(FieldInfo), nameof(FieldInfo.Name));

        var fieldGetValueExpression =
           Expression.Call(
               null,
               GetMethodByReflection(typeof(ProbeExpressionParser<T>), nameof(GetFieldValueForDump), [typeof(FieldInfo), typeof(object)]),
               fieldAtIndex,
               Expression.Convert(expression, typeof(object)));

        var dumpObjectCallExpression = Expression.Call(
            result,
            stringBuilderAppend,
            Expression.Call(
                Expression.Constant(this),
                GetMethodByReflection(typeof(ProbeExpressionParser<T>), nameof(DumpObject), new[] { typeof(Expression), typeof(Type), typeof(string), typeof(int) }),
                fieldGetValueExpression,
                fieldTypeExpression,
                fieldNameExpression,
                Expression.Constant(0)));

        // End Loop Content

        var breakLabel = Expression.Label("loopBreak");
        var condition = Expression.AndAlso(
            Expression.LessThan(index, Expression.Property(fields, nameof(Array.Length))),
            Expression.LessThan(index, Expression.Constant(5)));

        var loopBodyExpression = Expression.IfThenElse(
           condition,
           Expression.Block(
               BudgetCheck(),
               dumpObjectCallExpression,
               Expression.PostIncrementAssign(index),
               Expression.IfThen(
                   condition,
                   Expression.Call(result, stringBuilderAppend, Expression.Constant(", ")))),
           Expression.Block(
               Expression.IfThen(
                   Expression.LessThan(index, Expression.Property(fields, nameof(Array.Length))),
                   Expression.Call(result, stringBuilderAppend, Expression.Constant(", ..."))),
               Expression.Break(breakLabel)));

        expressions.Add(Expression.Loop(loopBodyExpression, breakLabel));
        expressions.Add(Expression.Call(result, GetMethodByReflection(typeof(StringBuilder), nameof(StringBuilder.ToString), Type.EmptyTypes)));

        return Expression.Block(expressions);
    }

    private string DumpObject(object value, Type type, string name, int depth = 0)
    {
        var hasName = !StringUtil.IsNullOrEmpty(name);
        if (ShouldRedactValue(name, type) || Redaction.IsRedactedRuntimeValue(value, type))
        {
            return hasName ? $"{name}={RedactedValueDump}" : RedactedValueDump;
        }

        if (type == null)
        {
            return hasName ? $"{name}=" : string.Empty;
        }

        // only one level depth of collection
        // The declared type doesn't tell which collection the field holds, so enumerate only the runtime types
        // snapshot capture supports. Those cheap checks run before the declared type's interface lookup.
        if (depth == 0 &&
            (value is null || Redaction.IsSupportedDictionary(value) || Redaction.IsSupportedCollection(value)) &&
            (IsTypeSupportIndex(type, out var assignableFrom) || IsGenericDictionaryInterface(type)))
        {
            return DumpCollection(value, assignableFrom ?? typeof(IDictionary));
        }

        if (hasName)
        {
            name += "=";
        }

        if (type == ProbeExpressionParserHelper.UndefinedValueType)
        {
            return $"{name}{UndefinedValueDump}";
        }

        if (typeof(Exception).IsAssignableFrom(type))
        {
            return value is Exception ex ? DumpException(ex, name) : $"{name}{type.FullName}";
        }

        // type can be a declared base type, such as Uri, of a subclass that overrides ToString.
        return Redaction.IsSafeToCallToString(type) && (value is null || Redaction.IsSafeToCallToString(value.GetType())) ?
                   $"{name}{value?.ToString() ?? type.FullName}" :
                   $"{name}{type?.FullName}";
    }

    private string DumpCollection(object value, Type assignableFrom)
    {
        var sb = StringBuilderCache.Acquire();
        try
        {
            if (value == null)
            {
                sb.Append("null");
                return sb.ToString();
            }

            int count = 0;
            if (assignableFrom == typeof(IList))
            {
                sb.Append('[');
                foreach (var item in (value as IList))
                {
                    sb.Append(DumpObject(item, item?.GetType(), null, 1));
                    if (++count == 3)
                    {
                        sb.Append(", ...");
                        break;
                    }

                    sb.Append(", ");
                }

                sb.Append(']');
                return sb.ToString();
            }
            else if (assignableFrom == typeof(IReadOnlyList<>))
            {
                sb.Append('[');
                foreach (var item in (value as IEnumerable))
                {
                    sb.Append(DumpObject(item, item?.GetType(), null, 1));
                    if (++count == 3)
                    {
                        sb.Append(", ...");
                        break;
                    }

                    sb.Append(", ");
                }

                sb.Append(']');
                return sb.ToString();
            }
            else if (assignableFrom == typeof(IDictionary))
            {
                sb.Append('{');
                foreach (DictionaryEntry entry in (value as IDictionary))
                {
                    sb.Append('[');
                    sb.Append(DumpObject(entry.Key, entry.Key?.GetType(), null, 1));
                    sb.Append(", ");
                    sb.Append(ShouldRedactDictionaryKey(entry.Key) ? RedactedValueDump : DumpObject(entry.Value, entry.Value?.GetType(), null, 1));
                    sb.Append(']');
                    if (++count == 3)
                    {
                        sb.Append(", ...");
                        break;
                    }

                    sb.Append(", ");
                }

                sb.Append('}');
                return sb.ToString();
            }

            return sb.ToString();
        }
        finally
        {
            StringBuilderCache.Release(sb);
        }
    }
}
