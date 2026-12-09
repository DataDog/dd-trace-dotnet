// <copyright file="ProbeExpressionParser.cs" company="Datadog">
// Unless explicitly stated otherwise all files in this repository are licensed under the Apache 2 License.
// This product includes software developed at Datadog (https://www.datadoghq.com/). Copyright 2017 Datadog, Inc.
// </copyright>

using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq.Expressions;
using System.Reflection;
using Datadog.Trace.Debugger.Helpers;
using Datadog.Trace.Debugger.Models;
using Datadog.Trace.Logging;
using Datadog.Trace.Util;
using Datadog.Trace.Util.Json;
using Datadog.Trace.Vendors.Newtonsoft.Json;
using Datadog.Trace.Vendors.Newtonsoft.Json.Linq;
using static Datadog.Trace.Debugger.Expressions.ProbeExpressionParserHelper;

namespace Datadog.Trace.Debugger.Expressions;

internal partial class ProbeExpressionParser<T>
{
    private const string @Return = "@return";
    private const string @Exceptions = "@exception";
    private const string @Duration = "@duration";
    private const string @It = "@it";
    private const string @Key = "@key";
    private const string @Value = "@value";
    private const string @This = "this";

    private static readonly IDatadogLogger Log = DatadogLogging.GetLoggerFor(typeof(ProbeExpressionParser<T>));
    private static readonly LabelTarget ReturnTarget = Expression.Label(typeof(T));

    /// <summary>
    /// This, Return, Exception, LocalsAndArgs
    /// </summary>
    private static readonly CompiledExpressionDelegate<T> DefaultDelegate;
    private static readonly Type EvaluationBudgetByRefType = typeof(EvaluationBudget).MakeByRefType();
    private static readonly MethodInfo ThrowIfExceededMethod = GetMethodByReflection(typeof(EvaluationBudget), nameof(EvaluationBudget.ThrowIfExceeded), [EvaluationBudgetByRefType]);
    private static readonly MethodInfo ThrowIfExceededImmediatelyMethod = GetMethodByReflection(typeof(EvaluationBudget), nameof(EvaluationBudget.ThrowIfExceededImmediately), [EvaluationBudgetByRefType]);

    private List<EvaluationError> _errors;
    private int _arrayStack;
    private MethodCallExpression _budgetCheckExpression;
    private ParameterExpression _evaluationBudgetParameterExpression;
    private ParserContext _parserContext;
    private CaptureLimitInfo? _captureLimitInfo;
    private bool _hasRedaction;

    // Sentinel node for a value redacted at compile time. IsRedactedValue compares it by reference, so a literal
    // "{redacted}" string in an expression is never mistaken for it.
    private ConstantExpression _redactedValue;

    static ProbeExpressionParser()
    {
        DefaultDelegate = DefaultValue;
    }

    private static T DefaultValue(ScopeMember invocationTarget, ScopeMember returnValue, ScopeMember duration, Exception exception, ScopeMember[] members, ref EvaluationBudget budget)
    {
        budget.ThrowIfExceededImmediately();
        if (typeof(T) == typeof(bool))
        {
            return (T)(object)true;
        }

        if (typeof(T) == typeof(object))
        {
            return (T)(object)Expressions.UndefinedValue.Instance;
        }

        return default;
    }

    private static bool IsComment(JsonTextReader reader) => reader is { TokenType: JsonToken.String, Value: string value } && value.StartsWith('#');

    private Expression ParseRoot(
        JsonTextReader reader,
        List<ParameterExpression> parameters,
        ParameterExpression itParameter = null)
    {
        var readerValue = reader.Value?.ToString();
        if (_parserContext == ParserContext.CaptureExpression && readerValue == "filter")
        {
            _isBoundedFilterCapture = true;
            _boundedFilterMaxCollectionSize = _captureLimitInfo.GetValueOrDefault().MaxCollectionSize;
        }

        switch (reader.TokenType)
        {
            case JsonToken.PropertyName:
                switch (readerValue)
                {
                    case "and":
                        {
                            return ConditionalOperator(reader, Expression.AndAlso, parameters, itParameter);
                        }

                    case "or":
                        {
                            return ConditionalOperator(reader, Expression.OrElse, parameters, itParameter);
                        }

                    default:
                        return ParseTree(reader, parameters, itParameter, false);
                }
        }

        return null;
    }

    private Expression ConditionalOperator(JsonTextReader reader, Func<Expression, Expression, Expression> combiner, List<ParameterExpression> parameters, ParameterExpression itParameter)
    {
        _arrayStack++;
        reader.Read();
        var right = ParseTree(reader, parameters, itParameter);
        var left = Combine(null, right, combiner);

        while (reader.Read())
        {
            if (reader.TokenType == JsonToken.StartArray)
            {
                _arrayStack++;
                continue;
            }
            else if (reader.TokenType == JsonToken.EndArray)
            {
                _arrayStack--;
                continue;
            }

            if (reader.TokenType is JsonToken.StartObject or JsonToken.EndObject)
            {
                continue;
            }

            if (_arrayStack == 0)
            {
                break;
            }

            right = ParseTree(reader, parameters, itParameter, false);
            left = Combine(left, right, combiner);
        }

        return left;
    }

    private Expression Combine(Expression leftOperand, Expression rightOperand, Func<Expression, Expression, Expression> combiner)
    {
        return leftOperand is null ? AsBoolean(rightOperand) : combiner(AsBoolean(leftOperand), AsBoolean(rightOperand));

        Expression AsBoolean(Expression operand)
        {
            if (IsRedactedValue(operand))
            {
                return Expression.Constant(false);
            }

            return operand?.Type == ProbeExpressionParserHelper.UndefinedValueType
                       ? Expression.Constant(true)
                       : RedactBooleanOperand(operand);
        }
    }

    private Expression ParseTree(
        JsonTextReader reader,
        List<ParameterExpression> parameters,
        ParameterExpression itParameter,
        bool shouldAdvanceReader = true)
    {
        int safeguard = 0;
        const int maxIteration = 100000;
        while (ConditionalRead(reader, shouldAdvanceReader) && safeguard++ <= maxIteration)
        {
            // Only property names and strings are read as text; other tokens use the typed reader.Value, because
            // formatting it (e.g. a double or a negative number) would depend on the current culture
            var readerValue = reader.Value as string;
            try
            {
                switch (reader.TokenType)
                {
                    case JsonToken.PropertyName:
                        {
                            switch (readerValue)
                            {
                                // operators
                                case "and":
                                case "&&":
                                    {
                                        var right = ParseRoot(reader, parameters, itParameter);
                                        return right;
                                    }

                                case "or":
                                case "||":
                                    {
                                        var right = ParseRoot(reader, parameters, itParameter);
                                        return right;
                                    }

                                case "eq":
                                case "==":
                                    {
                                        return Equal(reader, parameters, itParameter);
                                    }

                                case "!=":
                                case "ne":
                                    {
                                        return NotEqual(reader, parameters, itParameter);
                                    }

                                case ">":
                                case "gt":
                                    {
                                        return GreaterThan(reader, parameters, itParameter);
                                    }

                                case ">=":
                                case "ge":
                                    {
                                        return GreaterThanOrEqual(reader, parameters, itParameter);
                                    }

                                case "<":
                                case "lt":
                                    {
                                        return LessThan(reader, parameters, itParameter);
                                    }

                                case "<=":
                                case "le":
                                    {
                                        return LessThanOrEqual(reader, parameters, itParameter);
                                    }

                                case "not":
                                case "!":
                                    {
                                        return Not(reader, parameters, itParameter);
                                    }

                                // string operations
                                case "isEmpty":
                                    {
                                        return IsEmpty(reader, parameters, itParameter);
                                    }

                                case "len":
                                    {
                                        return Length(reader, parameters, itParameter);
                                    }

                                case "substring":
                                    {
                                        return Substring(reader, parameters, itParameter);
                                    }

                                case "startsWith":
                                    {
                                        return StartsWith(reader, parameters, itParameter);
                                    }

                                case "endsWith":
                                    {
                                        return EndsWith(reader, parameters, itParameter);
                                    }

                                case "contains":
                                    {
                                        return Contains(reader, parameters, itParameter);
                                    }

                                case "matches":
                                    {
                                        return RegexMatches(reader, parameters, itParameter);
                                    }

                                // collection operations
                                case "any":
                                // backward compability
                                case "hasAny":
                                    {
                                        return HasAny(reader, parameters, itParameter);
                                    }

                                case "all":
                                // backward compability
                                case "hasAll":
                                    {
                                        return HasAll(reader, parameters, itParameter);
                                    }

                                case "filter":
                                    {
                                        return Filter(reader, parameters);
                                    }

                                // see `len` above
                                // case "len":

                                case "index":
                                    {
                                        return GetItemAtIndex(reader, parameters, itParameter);
                                    }

                                // general operations
                                case "getmember":
                                    {
                                        return GetMember(reader, parameters, itParameter);
                                    }

                                case "ref":
                                    {
                                        return GetReference(reader, parameters, itParameter);
                                    }

                                case "instanceof":
                                    {
                                        return IsInstanceOf(reader, parameters, itParameter);
                                    }

                                case "typeof":
                                    {
                                        return GetTypeName(reader, parameters, itParameter);
                                    }

                                case "isUndefined":
                                    {
                                        return IsUndefined(reader, parameters, itParameter);
                                    }

                                case "isDefined":
                                    {
                                        return IsDefined(reader, parameters, itParameter);
                                    }

                                case "Ignore":
                                case "ignore":
                                    {
                                        reader.Read();
                                        break;
                                    }

                                default:
                                    {
                                        AddError(readerValue, "Operator is not defined");
                                        return ReturnDefaultValueExpression();
                                    }
                            }

                            break;
                        }

                    case JsonToken.String:
                        {
                            if (IsComment(reader))
                            {
                                // skip comment
                                return ParseTree(reader, parameters, itParameter);
                            }

                            if (readerValue == This)
                            {
                                return RedactIfRedactedType(GetParameterExpression(parameters, ScopeMemberKind.This), null, readerValue);
                            }

                            if (readerValue == Return)
                            {
                                // Unlike `this`, @return is compiled with its declared type.
                                return RedactByType(GetParameterExpression(parameters, ScopeMemberKind.Return), null, readerValue, RootRedactionGuardScope);
                            }

                            if (readerValue == Exceptions)
                            {
                                return RedactByType(GetParameterExpression(parameters, ScopeMemberKind.Exception), null, readerValue, RootRedactionGuardScope);
                            }

                            if (readerValue == Duration)
                            {
                                return GetParameterExpression(parameters, ScopeMemberKind.Duration);
                            }

                            if (readerValue == It)
                            {
                                // current item in iterator
                                if (itParameter == null)
                                {
                                    AddError(readerValue, "current item in iterator is null");
                                    return Expression.Parameter(UndefinedValueType, UndefinedValueDump);
                                }

                                return RedactByType(itParameter, null, readerValue, CurrentRedactionGuardScope);
                            }

                            if (readerValue == Key)
                            {
                                if (itParameter == null)
                                {
                                    AddError(readerValue, "current item in iterator is null");
                                    return UndefinedValue();
                                }

                                if (TryGetIteratorEntryMember(itParameter, nameof(KeyValuePair<int, int>.Key), readerValue, out var keyExpression))
                                {
                                    return keyExpression;
                                }

                                AddError(readerValue, $"{readerValue} is only supported when iterating over dictionary entries");
                                return UndefinedValue();
                            }

                            if (readerValue == Value)
                            {
                                if (itParameter == null)
                                {
                                    AddError(readerValue, "current item in iterator is null");
                                    return UndefinedValue();
                                }

                                if (TryGetIteratorEntryMember(itParameter, nameof(KeyValuePair<int, int>.Value), readerValue, out var valueExpression))
                                {
                                    return valueExpression;
                                }

                                AddError(readerValue, $"{readerValue} is only supported when iterating over dictionary entries");
                                return UndefinedValue();
                            }

                            return Expression.Constant(readerValue);
                        }

                    case JsonToken.Integer:
                        {
                            return Expression.Constant(Convert.ChangeType(reader.Value, TypeCode.Int32, CultureInfo.InvariantCulture));
                        }

                    case JsonToken.Float:
                        {
                            return Expression.Constant(Convert.ChangeType(reader.Value, TypeCode.Double, CultureInfo.InvariantCulture));
                        }

                    case JsonToken.StartArray:
                        {
                            _arrayStack++;
                            break;
                        }

                    case JsonToken.EndArray:
                        {
                            _arrayStack--;
                            break;
                        }

                    case JsonToken.Null:
                        {
                            return Expression.Constant(null);
                        }

                    case JsonToken.Boolean:
                        {
                            return Expression.Constant(Convert.ChangeType(reader.Value, TypeCode.Boolean, CultureInfo.InvariantCulture));
                        }
                }
            }
            catch (Exception e)
            {
                AddError(reader.Value?.ToString() ?? "N/A", e.Message);
                return ReturnDefaultValueExpression();
            }
        }

        if (safeguard >= maxIteration)
        {
            throw new ArgumentException("Invalid json file", nameof(reader));
        }

        return null;
    }

    private void AddError(string expression, string error)
    {
        (_errors ??= new List<EvaluationError>()).Add(new EvaluationError { Expression = expression, Message = error });
    }

    private void AddRedactionError(string expression)
    {
        _hasRedaction = true;
        (_errors ??= new List<EvaluationError>()).Add(
            new EvaluationError
            {
                Expression = expression,
                Message = "The property or field is redacted.",
                IsRedaction = true
            });
    }

    private bool ConditionalRead(JsonTextReader reader, bool shouldAdvanceReader)
    {
        return !shouldAdvanceReader || reader.Read();
    }

    private void SetReaderAtExpressionStart(JsonTextReader reader)
    {
        int safeguard = 0;
        const int maxIteration = 100;
        while (reader.Read() && safeguard++ <= maxIteration)
        {
            if (reader.TokenType != JsonToken.PropertyName)
            {
                continue;
            }

            return;
        }

        if (safeguard >= maxIteration)
        {
            throw new ArgumentException("Invalid json file", nameof(reader));
        }
    }

    private Expression HandleReturnType(Expression finalExpr, List<ParameterExpression> scopeMembers)
    {
        if (TryGetRedactionGuard(finalExpr, out var guard))
        {
            return RedactGuardedValueForReturn(guard, finalExpr, scopeMembers);
        }

        if (typeof(T).IsAssignableFrom(finalExpr.Type))
        {
            // If the expression type is already exactly T, return as-is.
            if (finalExpr.Type == typeof(T))
            {
                return finalExpr;
            }

            // When the expression type is assignable to T but different (e.g., value type -> object),
            // we need an explicit conversion.
            return Expression.Convert(finalExpr, typeof(T));
        }

        if (typeof(T).IsNumeric()
            && TryConvertToNumericType<T>(finalExpr, out var result))
        {
            return result;
        }

        if (typeof(T) != typeof(string))
        {
            // let the caller throw the correct exception
            return finalExpr;
        }

        return DumpExpression(finalExpr, scopeMembers);
    }

    private void AddLocalAndArgs(ScopeMember[] argsOrLocals, List<ParameterExpression> scopeMembers, List<Expression> expressions, ParameterExpression argsOrLocalsParameterExpression)
    {
        for (var index = 0; index < argsOrLocals.Length; index++)
        {
            if (argsOrLocals[index].Type == null)
            {
                // ArrayPool can allocate more items than we need, if "Type == null", this mean we can exit the loop because Type should never be null
                break;
            }

            var argOrLocal = argsOrLocals[index];

            // CRITICAL: Use runtime type (Value.GetType()) instead of declared type (Type).
            // The compilation must use the same types as runtime.
            // If declared type is Int32 but actual value is Int64, using declared type
            // would cause InvalidCastException when the lambda is executed.
            var runtimeType = argOrLocal.Value?.GetType() ?? argOrLocal.Type;
            if (runtimeType.ContainsGenericParameters)
            {
                runtimeType = CloseOpenGenericType(runtimeType);
            }

            var variable = Expression.Variable(runtimeType, argOrLocal.Name);
            scopeMembers.Add(variable);

            expressions.Add(
                Expression.Assign(
                    variable,
                    Expression.Convert(
                        Expression.Field(
                            Expression.ArrayIndex(
                                argsOrLocalsParameterExpression,
                                Expression.Constant(index)),
                            "Value"),
                        runtimeType)));
        }
    }

    private ExpressionBodyAndParameters ParseProbeExpression(string expressionJson, MethodScopeMembers methodScopeMembers, Type thisTypeOverride)
    {
        var argsOrLocals = methodScopeMembers.Members;
        var @this = methodScopeMembers.InvocationTarget;
        var thisType = thisTypeOverride;

        if (StringUtil.IsNullOrEmpty(expressionJson) || argsOrLocals == null || thisType == null)
        {
            var ex = new InvalidOperationException("Method has been called with an invalid argument");
            Log.Error(
                ex,
                "{Method} has been called with an invalid argument. Expression: {Expression}, Type: {Type}",
                nameof(ProbeExpressionParser<T>) + "." + nameof(ParseProbeExpression),
                expressionJson ?? "expression is null",
                thisType?.FullName ?? "type is null");

            throw ex;
        }

        var scopeMembers = new List<ParameterExpression>();
        var expressions = new List<Expression>();

        // Add 'this'
        var thisParameterExpression = AddParameterAndVariable(@this, thisType, "this", expressions, scopeMembers);

        // add 'return'
        var @return = methodScopeMembers.Return;
        var returnType = @return.Type ?? @return.Value?.GetType();
        ParameterExpression returnParameterExpression;
        if (returnType == null || returnType == typeof(void))
        {
            returnParameterExpression = Expression.Parameter(typeof(ScopeMember));
            var returnVariable = Expression.Variable(typeof(string), Return);
            expressions.Add(Expression.Assign(returnVariable, Expression.Constant($"Return type is {typeof(void).FullName}")));
            scopeMembers.Add(returnVariable);
        }
        else
        {
            returnParameterExpression = AddParameterAndVariable(@return, returnType, Return, expressions, scopeMembers);
        }

        // add duration
        var @duration = methodScopeMembers.Duration;
        var durationType = @duration.Type ?? @duration.Value?.GetType();
        var durationParameterExpression = AddParameterAndVariable(@duration, durationType, Duration, expressions, scopeMembers);

        // add exception
        var exceptionParameterExpression = Expression.Parameter(typeof(Exception));
        var exceptionVariable = Expression.Variable(typeof(Exception), "@exception");
        expressions.Add(Expression.Assign(exceptionVariable, exceptionParameterExpression));
        scopeMembers.Add(exceptionVariable);

        // add args and locals
        var argsOrLocalsParameterExpression = Expression.Parameter(argsOrLocals.GetType());
        AddLocalAndArgs(argsOrLocals, scopeMembers, expressions, argsOrLocalsParameterExpression);

        _evaluationBudgetParameterExpression = Expression.Parameter(EvaluationBudgetByRefType, "evaluationBudget");
        expressions.Add(BudgetCheck(checkImmediately: true));

        var result = Expression.Variable(typeof(T), "$dd_el_result");
        scopeMembers.Add(result);

        using var reader = new JsonTextReader(new StringReader(expressionJson)) { ArrayPool = JsonArrayPool.Shared };
        SetReaderAtExpressionStart(reader);

        var finalExpr = ParseRoot(reader, scopeMembers);
        AddRootRedactionGuards(scopeMembers, expressions);

        if (_hasRedaction && (typeof(T) == typeof(string) || typeof(T) == typeof(object)))
        {
            // A rendered or captured value that uses a redacted value is itself redacted. Otherwise operators would
            // run on the placeholder text and render made-up values, such as len(password) = 10. The replaced
            // expression never runs, so its other errors, such as a member looked up on the placeholder, don't apply.
            finalExpr = RedactedValue();
            _errors.RemoveAll(static error => !error.IsRedaction);
        }

        if (_hasRedaction && typeof(T) == typeof(bool))
        {
            // A condition that uses a redacted value is false. Its redaction error sets HasConditionError.
            finalExpr = Expression.Constant(false);
        }

        finalExpr = HandleReturnType(finalExpr, scopeMembers);
        expressions.Add(finalExpr is not GotoExpression ? Expression.Assign(result, finalExpr) : finalExpr);
        expressions.Add(Expression.Label(ReturnTarget, result));
        var body = (Expression)Expression.Block(scopeMembers, expressions);
        if (body.CanReduce)
        {
            body = body.ReduceAndCheck();
        }

        _redactionGuards = null;
        return new ExpressionBodyAndParameters(body, thisParameterExpression, returnParameterExpression, durationParameterExpression, exceptionParameterExpression, argsOrLocalsParameterExpression, _evaluationBudgetParameterExpression);
    }

    private ParameterExpression AddParameterAndVariable(ScopeMember scopeMember, Type type, string name, List<Expression> expressions, List<ParameterExpression> scopeMembers)
    {
        var parameterExpression = Expression.Parameter(typeof(ScopeMember));
        if (type.ContainsGenericParameters)
        {
            type = CloseOpenGenericType(scopeMember.Value?.GetType() ?? type);
        }

        var variable = Expression.Variable(type, name);
        var valueField = Expression.Field(parameterExpression, "Value");

        // For value types, we need to handle null gracefully to avoid NullReferenceException during unboxing.
        // When ScopeMember.Value is null and type is a struct, unboxing throws NRE.
        // For reference types, Convert handles null correctly (returns null).
        Expression assignmentValue;
        if (type.IsValueType)
        {
            // If value is null, use default; otherwise unbox
            var isNull = Expression.ReferenceEqual(valueField, Expression.Constant(null, typeof(object)));
            assignmentValue = Expression.Condition(
                isNull,
                Expression.Default(type),
                Expression.Convert(valueField, type));
        }
        else
        {
            // Reference types: Convert handles null correctly, throws on type mismatch
            assignmentValue = Expression.Convert(valueField, type);
        }

        expressions.Add(Expression.Assign(variable, assignmentValue));
        scopeMembers.Add(variable);
        return parameterExpression;
    }

    private MethodCallExpression BudgetCheck(bool checkImmediately = false)
    {
        return checkImmediately
                   ? Expression.Call(ThrowIfExceededImmediatelyMethod, _evaluationBudgetParameterExpression)
                   : _budgetCheckExpression ??= Expression.Call(ThrowIfExceededMethod, _evaluationBudgetParameterExpression);
    }

    internal static CompiledExpression<T> ParseExpression(JObject expressionJson, MethodScopeMembers scopeMembers)
    {
        return ParseExpression(expressionJson.ToString(), scopeMembers);
    }

    internal static CompiledExpression<T> ParseExpression(string expressionJson, MethodScopeMembers scopeMembers)
    {
        // Extract thisType here to ensure consistency - use runtime type over declared type
        var thisType = scopeMembers.InvocationTarget.Value?.GetType() ?? scopeMembers.InvocationTarget.Type ?? typeof(object);
        return ParseExpression(expressionJson, scopeMembers, thisType);
    }

    internal static CompiledExpression<T> ParseExpression(string expressionJson, MethodScopeMembers scopeMembers, Type thisTypeOverride)
    {
        return ParseExpression(expressionJson, scopeMembers, thisTypeOverride, ParserContext.Default, captureLimitInfo: null);
    }

    internal static CompiledExpression<T> ParseCaptureExpression(string expressionJson, MethodScopeMembers scopeMembers, CaptureLimitInfo captureLimitInfo)
    {
        if (typeof(T) != typeof(object))
        {
            throw new InvalidOperationException("Capture expressions must be compiled with an object return type.");
        }

        // Extract thisType here to ensure consistency - use runtime type over declared type
        var thisType = scopeMembers.InvocationTarget.Value?.GetType() ?? scopeMembers.InvocationTarget.Type ?? typeof(object);
        return ParseExpression(expressionJson, scopeMembers, thisType, ParserContext.CaptureExpression, captureLimitInfo);
    }

    private static CompiledExpression<T> ParseExpression(
        string expressionJson,
        MethodScopeMembers scopeMembers,
        Type thisTypeOverride,
        ParserContext parserContext,
        CaptureLimitInfo? captureLimitInfo)
    {
        var parser = new ProbeExpressionParser<T>();
        parser._parserContext = parserContext;
        parser._captureLimitInfo = captureLimitInfo;

        ExpressionBodyAndParameters parsedExpression = default;
        try
        {
            parsedExpression = parser.ParseProbeExpression(expressionJson, scopeMembers, thisTypeOverride);
            if (parser._hasRedaction && typeof(T).IsNumeric())
            {
                // A number computed from a redacted value, such as len(password), would be made up.
                return CompiledExpression<T>.WithoutDelegate(expressionJson, parser._errors.ToArray());
            }

            var expression = Expression.Lambda<CompiledExpressionDelegate<T>>(
                parsedExpression.ExpressionBody,
                parsedExpression.ThisParameterExpression,
                parsedExpression.ReturnParameterExpression,
                parsedExpression.DurationParameterExpression,
                parsedExpression.ExceptionParameterExpression,
                parsedExpression.ArgsAndLocalsParameterExpression,
                parsedExpression.EvaluationBudgetParameterExpression);
            var compiled = expression.Compile();
            return new CompiledExpression<T>(compiled, expression, expressionJson, parser._errors?.ToArray());
        }
        catch (Exception e)
        {
            Log.Error(e, "Expression was: {Expression}", expressionJson);
            parser.AddError(parsedExpression.ExpressionBody?.ToString() ?? expressionJson, e.Message);
            if (parser._hasRedaction && typeof(T).IsNumeric())
            {
                // Parsing failed after the redaction: the default delegate would report a made-up 0.
                return CompiledExpression<T>.WithoutDelegate(expressionJson, parser._errors.ToArray());
            }

            return new CompiledExpression<T>(
                DefaultDelegate,
                parsedExpression.ExpressionBody ?? Expression.Constant("N/A"),
                expressionJson,
                parser._errors.ToArray());
        }
    }
}
