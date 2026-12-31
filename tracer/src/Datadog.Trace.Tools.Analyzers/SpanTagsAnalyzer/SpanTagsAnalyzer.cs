// <copyright file="SpanTagsAnalyzer.cs" company="Datadog">
// Unless explicitly stated otherwise all files in this repository are licensed under the Apache 2 License.
// This product includes software developed at Datadog (https://www.datadoghq.com/). Copyright 2017 Datadog, Inc.
// </copyright>

#nullable enable

using System.Collections.Immutable;
using Datadog.Trace.Tools.Analyzers.Helpers;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.Diagnostics;
using Microsoft.CodeAnalysis.Operations;

namespace Datadog.Trace.Tools.Analyzers.SpanTagsAnalyzer;

/// <summary>
/// Analyzer that prevents bypassing <c>Span</c> when enumerating tags or accessing <c>error.msg</c> on <c>ITags</c>.
/// </summary>
[DiagnosticAnalyzer(LanguageNames.CSharp)]
public sealed class SpanTagsAnalyzer : DiagnosticAnalyzer
{
    /// <summary>
    /// Diagnostic ID for calling <c>ITags.EnumerateTags</c> directly outside <c>Span</c>.
    /// </summary>
    public const string DirectEnumerateTagsDiagnosticId = "DD0016";

    /// <summary>
    /// Diagnostic ID for passing <c>"error.msg"</c> directly to <c>ITags.GetTag</c> or <c>ITags.SetTag</c> outside <c>Span</c>.
    /// </summary>
    public const string DirectErrorMsgTagAccessDiagnosticId = "DD0017";

    private const string ITagsMetadataName = "Datadog.Trace.Tagging.ITags";
    private const string SpanMetadataName = "Datadog.Trace.Span";
    private const string EnumerateTagsMethodName = "EnumerateTags";
    private const string GetTagMethodName = "GetTag";
    private const string SetTagMethodName = "SetTag";
    private const string ErrorMsgTagKey = "error.msg";

    private static readonly DiagnosticDescriptor DirectEnumerateTagsRule = new(
        id: DirectEnumerateTagsDiagnosticId,
        title: "Do not call ITags.EnumerateTags directly",
        messageFormat: "Call Span.EnumerateTags instead of ITags.EnumerateTags directly so error.msg stored in Span.Status.Description is included",
        category: "Usage",
        defaultSeverity: DiagnosticSeverity.Error,
        isEnabledByDefault: true,
        description: "Error messages for error spans are stored in Span.Status.Description rather than Span.Tags. Call Span.EnumerateTags so error.msg is included consistently.");

    private static readonly DiagnosticDescriptor DirectErrorMsgTagAccessRule = new(
        id: DirectErrorMsgTagAccessDiagnosticId,
        title: "Do not access error.msg directly on ITags",
        messageFormat: "Do not pass 'error.msg' directly to ITags.{0}; use Span.GetTag, Span.SetTag, or Span.SetStatus instead",
        category: "Usage",
        defaultSeverity: DiagnosticSeverity.Error,
        isEnabledByDefault: true,
        description: "Error messages for error spans are stored in Span.Status.Description rather than Span.Tags. Use Span.GetTag, Span.SetTag, or Span.SetStatus so Span.Status and Span.Tags stay consistent.");

    /// <inheritdoc/>
    public override ImmutableArray<DiagnosticDescriptor> SupportedDiagnostics =>
        ImmutableArray.Create(DirectEnumerateTagsRule, DirectErrorMsgTagAccessRule, Diagnostics.MissingRequiredType);

    /// <inheritdoc/>
    public override void Initialize(AnalysisContext context)
    {
        context.ConfigureGeneratedCodeAnalysis(GeneratedCodeAnalysisFlags.None);
        context.EnableConcurrentExecution();
        context.RegisterCompilationStartAction(static compilationContext =>
        {
            var wellKnownTypeProvider = WellKnownTypeProvider.GetOrCreate(compilationContext.Compilation);

            var iTagsType = wellKnownTypeProvider.GetOrCreateTypeByMetadataName(ITagsMetadataName);
            if (Diagnostics.IsTypeNullAndReportForDatadogTrace(compilationContext, iTagsType, nameof(SpanTagsAnalyzer), ITagsMetadataName))
            {
                return;
            }

            var spanType = wellKnownTypeProvider.GetOrCreateTypeByMetadataName(SpanMetadataName);
            if (Diagnostics.IsTypeNullAndReportForDatadogTrace(compilationContext, spanType, nameof(SpanTagsAnalyzer), SpanMetadataName))
            {
                return;
            }

            var enumerateTagsMethod = FindInterfaceMethod(iTagsType, EnumerateTagsMethodName);
            var getTagMethod = FindInterfaceMethod(iTagsType, GetTagMethodName);
            var setTagMethod = FindInterfaceMethod(iTagsType, SetTagMethodName);

            if (enumerateTagsMethod is null && getTagMethod is null && setTagMethod is null)
            {
                return;
            }

            compilationContext.RegisterOperationAction(
                operationContext => AnalyzeInvocation(operationContext, iTagsType, spanType, enumerateTagsMethod, getTagMethod, setTagMethod),
                OperationKind.Invocation);
        });
    }

    private static void AnalyzeInvocation(
        OperationAnalysisContext context,
        INamedTypeSymbol iTagsType,
        INamedTypeSymbol spanType,
        IMethodSymbol? enumerateTagsMethod,
        IMethodSymbol? getTagMethod,
        IMethodSymbol? setTagMethod)
    {
        var invocation = (IInvocationOperation)context.Operation;
        var methodName = invocation.TargetMethod.Name;

        if (methodName is not (EnumerateTagsMethodName or GetTagMethodName or SetTagMethodName))
        {
            return;
        }

        if (IsInsideType(context.ContainingSymbol, spanType))
        {
            return;
        }

        var targetMethod = invocation.TargetMethod.OriginalDefinition;

        if (methodName == EnumerateTagsMethodName)
        {
            if (enumerateTagsMethod is null || !ImplementsOrIsInterfaceMethod(targetMethod, iTagsType, enumerateTagsMethod))
            {
                return;
            }

            if (invocation.Instance is IInstanceReferenceOperation { ReferenceKind: InstanceReferenceKind.ContainingTypeInstance }
                && ImplementsInterface(context.ContainingSymbol?.ContainingType, iTagsType))
            {
                return;
            }

            context.ReportDiagnostic(Diagnostic.Create(DirectEnumerateTagsRule, invocation.Syntax.GetLocation()));
            return;
        }

        var expectedInterfaceMethod = methodName == GetTagMethodName ? getTagMethod : setTagMethod;
        if (expectedInterfaceMethod is null || !ImplementsOrIsInterfaceMethod(targetMethod, iTagsType, expectedInterfaceMethod))
        {
            return;
        }

        if (HasErrorMsgKeyArgument(invocation))
        {
            context.ReportDiagnostic(Diagnostic.Create(DirectErrorMsgTagAccessRule, invocation.Syntax.GetLocation(), methodName));
        }
    }

    private static IMethodSymbol? FindInterfaceMethod(INamedTypeSymbol interfaceType, string methodName)
    {
        foreach (var member in interfaceType.GetMembers(methodName))
        {
            if (member is IMethodSymbol method)
            {
                return method;
            }
        }

        return null;
    }

    private static bool IsInsideType(ISymbol? symbol, INamedTypeSymbol targetType)
    {
        for (var current = symbol?.ContainingType; current is not null; current = current.ContainingType)
        {
            if (SymbolEqualityComparer.Default.Equals(current, targetType))
            {
                return true;
            }
        }

        return false;
    }

    private static bool ImplementsInterface(INamedTypeSymbol? type, INamedTypeSymbol interfaceType)
    {
        if (type is null)
        {
            return false;
        }

        if (SymbolEqualityComparer.Default.Equals(type, interfaceType))
        {
            return true;
        }

        foreach (var implementedInterface in type.AllInterfaces)
        {
            if (SymbolEqualityComparer.Default.Equals(implementedInterface, interfaceType))
            {
                return true;
            }
        }

        return false;
    }

    private static bool ImplementsOrIsInterfaceMethod(
        IMethodSymbol method,
        INamedTypeSymbol interfaceType,
        IMethodSymbol interfaceMethod)
    {
        if (SymbolEqualityComparer.Default.Equals(method, interfaceMethod))
        {
            return true;
        }

        var containingType = method.ContainingType;
        if (containingType is null || !ImplementsInterface(containingType, interfaceType))
        {
            return false;
        }

        var implementation = containingType.FindImplementationForInterfaceMember(interfaceMethod)?.OriginalDefinition;
        if (implementation is null)
        {
            return false;
        }

        for (var current = method; current is not null; current = current.OverriddenMethod?.OriginalDefinition)
        {
            if (SymbolEqualityComparer.Default.Equals(implementation, current))
            {
                return true;
            }
        }

        return false;
    }

    private static bool HasErrorMsgKeyArgument(IInvocationOperation invocation)
    {
        foreach (var argument in invocation.Arguments)
        {
            if (argument.Parameter?.Ordinal == 0)
            {
                return argument.Value.ConstantValue is { HasValue: true, Value: ErrorMsgTagKey };
            }
        }

        return false;
    }
}
