// <copyright file="SymbolPdbExtractor.cs" company="Datadog">
// Unless explicitly stated otherwise all files in this repository are licensed under the Apache 2 License.
// This product includes software developed at Datadog (https://www.datadoghq.com/). Copyright 2017 Datadog, Inc.
// </copyright>

#nullable enable
using System;
using System.Collections.Generic;
using System.Runtime.InteropServices;
using Datadog.Trace.Debugger.Symbols.Model;
using Datadog.Trace.Pdb;

#if NETCOREAPP
using System.Reflection.Metadata;
using System.Reflection.Metadata.Ecma335;
#else
using Datadog.Trace.VendoredMicrosoftCode.System.Reflection.Metadata;
using Datadog.Trace.VendoredMicrosoftCode.System.Reflection.Metadata.Ecma335;
#endif

namespace Datadog.Trace.Debugger.Symbols;

internal sealed class SymbolPdbExtractor : SymbolExtractor
{
    private const string GeneratedClassPrefix = "<>";

    internal SymbolPdbExtractor(DatadogMetadataReader pdbReader, string assemblyName)
        : base(pdbReader, assemblyName)
    {
    }

    protected override bool TryCreateMethodScope(TypeDefinition type, MethodDefinitionHandle methodHandle, MethodDefinition method, out Model.Scope methodScope)
    {
        if (!base.TryCreateMethodScope(type, methodHandle, method, out methodScope))
        {
            return false;
        }

        // For async methods, the user-facing scope is the kickoff method, but the executable
        // sequence points often live on the generated MoveNext state machine method.
        using var memory = DatadogMetadataReader.GetMethodSequencePointsAsMemoryOwner(MetadataTokens.GetToken(methodHandle), true, out var count);
        if (memory == null || count == 0)
        {
            return true;
        }

        ReadOnlySpan<DatadogMetadataReader.DatadogSequencePoint> sequencePoints = memory.Memory.Span.Slice(0, count);
        SetSourceLocation(ref methodScope, sequencePoints);

        var localScopes = GetLocalSymbols(methodHandle, method, sequencePoints, methodScope);
        methodScope.Scopes = ConcatMethodScopes(methodScope.Scopes ?? null, localScopes);
        return true;
    }

    protected override bool TryCreateLocalFunctionScope(TypeDefinition ownerType, MethodDefinitionHandle methodHandle, MethodDefinition method, string localFunctionName, bool declaredOnClosureClass, out Model.Scope methodScope)
    {
        if (!base.TryCreateLocalFunctionScope(ownerType, methodHandle, method, localFunctionName, declaredOnClosureClass, out methodScope))
        {
            return false;
        }

        // The code of an async or iterator local function lives in the MoveNext method of its state machine
        var bodyHandle = DatadogMetadataReader.GetStateMachineMoveNextMethod(MetadataTokens.GetToken(methodHandle));
        if (bodyHandle.IsNil)
        {
            bodyHandle = methodHandle;
        }

        using var memory = DatadogMetadataReader.GetMethodSequencePointsAsMemoryOwner(MetadataTokens.GetToken(bodyHandle), false, out var count);
        if (memory is null || count == 0)
        {
            return true;
        }

        ReadOnlySpan<DatadogMetadataReader.DatadogSequencePoint> sequencePoints = memory.Memory.Span.Slice(0, count);
        SetSourceLocation(ref methodScope, sequencePoints);
        var localScopes = GetLocalSymbols(bodyHandle, MetadataReader.GetMethodDefinition(bodyHandle), sequencePoints, methodScope);
        if (declaredOnClosureClass && !method.IsStaticMethod() && GetCapturedVariablesScope(ownerType, in methodScope, localScopes) is { } capturedVariablesScope)
        {
            localScopes = ConcatMethodScopes(localScopes, [capturedVariablesScope]);
        }

        methodScope.Scopes = localScopes;
        return true;
    }

    private static Model.Scope CreateLocalScope(Symbol[] symbols, in Model.Scope methodScope)
    {
        var scope = new Model.Scope
        {
            ScopeType = ScopeType.Local,
            Symbols = symbols,
            StartLine = methodScope.StartLine,
            EndLine = methodScope.EndLine,
            SourceFile = methodScope.SourceFile,
        };

        if (methodScope.LanguageSpecifics is { } languageSpecifics)
        {
            scope.LanguageSpecifics = new LanguageSpecifics { StartColumn = languageSpecifics.StartColumn, EndColumn = languageSpecifics.EndColumn };
        }

        return scope;
    }

    private static bool IsArgumentOrLocal(Symbol[]? args, Model.Scope[]? localScopes, string name)
    {
        foreach (var arg in args ?? [])
        {
            if (arg.Name == name)
            {
                return true;
            }
        }

        foreach (var localScope in localScopes ?? [])
        {
            foreach (var local in localScope.Symbols ?? [])
            {
                if (local.Name == name)
                {
                    return true;
                }
            }
        }

        return false;
    }

    /// <summary>
    /// A local function declared on a closure class runs with the closure as 'this' (for an async one, the 'this' of its kickoff method).
    /// Its fields are the variables captured by the lambdas and local functions of that scope, and a probe reads them by their source name,
    /// since a name that is neither an argument nor a local resolves to a member of 'this'. In an iterator 'this' is the iterator, so like
    /// the iterator's hoisted locals they are listed but can't be read by name.
    /// A field hidden by an argument or a local of the same name, whatever its type, can't be read by name either and is left out.
    /// Fields named by the compiler (the user's 'this', the closure of a parent scope, cached delegates) are not variables of the user.
    /// </summary>
    private Model.Scope? GetCapturedVariablesScope(TypeDefinition closureType, in Model.Scope methodScope, Model.Scope[]? localScopes)
    {
        List<Symbol>? capturedVariables = null;
        foreach (var fieldHandle in closureType.GetFields())
        {
            var field = MetadataReader.GetFieldDefinition(fieldHandle);
            if (field.Name.IsNil)
            {
                continue;
            }

            var name = MetadataReader.GetString(field.Name);
            if (name.IndexOf(GeneratedClassPrefix, StringComparison.Ordinal) >= 0)
            {
                continue;
            }

            var type = field.DecodeSignature(new TypeProvider(false), 0);
            if (StringUtil.IsNullOrEmpty(type) || IsArgumentOrLocal(methodScope.Symbols, localScopes, name))
            {
                continue;
            }

            capturedVariables ??= [];
            capturedVariables.Add(new Symbol { Name = name, Type = type, SymbolType = SymbolType.Local, Line = UnknownFieldAndArgLine });
        }

        return capturedVariables is null ? null : CreateLocalScope(capturedVariables.ToArray(), in methodScope);
    }

    private void SetSourceLocation(ref Model.Scope methodScope, ReadOnlySpan<DatadogMetadataReader.DatadogSequencePoint> sequencePoints)
    {
        var sourcePdbInfo = GetSourceLocationInfo(sequencePoints);
        methodScope.StartLine = sourcePdbInfo.StartLine;
        methodScope.EndLine = sourcePdbInfo.EndLine;
        methodScope.SourceFile = sourcePdbInfo.Path;
        methodScope.InjectibleLines = BuildInjectibleLineRanges(sequencePoints);
        if (methodScope.InjectibleLines is { Length: > 0 })
        {
            methodScope.HasInjectibleLines = true;
        }

        if (sourcePdbInfo.EndColumn > 0)
        {
            var ls = new LanguageSpecifics
            {
                Annotations = methodScope.LanguageSpecifics?.Annotations,
                AccessModifiers = methodScope.LanguageSpecifics?.AccessModifiers,
                ReturnType = methodScope.LanguageSpecifics?.ReturnType,
                StartColumn = sourcePdbInfo.StartColumn,
                EndColumn = sourcePdbInfo.EndColumn,
            };

            methodScope.LanguageSpecifics = ls;
        }
    }

    internal static LineRange[]? BuildInjectibleLineRanges(ReadOnlySpan<DatadogMetadataReader.DatadogSequencePoint> sequencePoints, LineRange[]? existingLineRanges = null)
    {
        if (sequencePoints.IsEmpty)
        {
            return existingLineRanges;
        }

        var lineRangeCount = existingLineRanges?.Length ?? 0;
        var lineRanges = ArrayPool<LineRange>.Shared.Rent(sequencePoints.Length + lineRangeCount);
        try
        {
            existingLineRanges?.CopyTo(lineRanges, 0);
            ref var firstSequencePoint = ref MemoryMarshal.GetReference(sequencePoints);
            for (var i = 0; i < sequencePoints.Length; i++)
            {
                var sequencePoint = Unsafe.Add(ref firstSequencePoint, i);
                if (sequencePoint.StartLine <= 0)
                {
                    continue;
                }

                var endLine = sequencePoint.EndLine >= sequencePoint.StartLine ? sequencePoint.EndLine : sequencePoint.StartLine;
                lineRanges[lineRangeCount] = new LineRange { Start = sequencePoint.StartLine, End = endLine };
                lineRangeCount++;
            }

            if (lineRangeCount == 0)
            {
                return null;
            }

            Array.Sort(lineRanges, 0, lineRangeCount, LineRangeComparer.Instance);
            var mergedLineRangeCount = 0;
            var currentRange = lineRanges[0];

            for (var i = 1; i < lineRangeCount; i++)
            {
                var nextRange = lineRanges[i];
                if (nextRange.Start <= currentRange.End + 1)
                {
                    if (nextRange.End > currentRange.End)
                    {
                        currentRange.End = nextRange.End;
                    }

                    continue;
                }

                lineRanges[mergedLineRangeCount] = currentRange;
                mergedLineRangeCount++;
                currentRange = nextRange;
            }

            lineRanges[mergedLineRangeCount] = currentRange;
            mergedLineRangeCount++;

            var mergedRanges = new LineRange[mergedLineRangeCount];
            Array.Copy(lineRanges, mergedRanges, mergedLineRangeCount);
            return mergedRanges;
        }
        finally
        {
            ArrayPool<LineRange>.Shared.Return(lineRanges);
        }
    }

    private SourceLocationInfo GetSourceLocationInfo(ReadOnlySpan<DatadogMetadataReader.DatadogSequencePoint> span)
    {
        ref var firstSq = ref MemoryMarshal.GetReference(span);
        var startLine = firstSq.StartLine == 0 ? UnknownMethodStartLine : firstSq.StartLine;
        var lastSq = Unsafe.Add(ref firstSq, span.Length - 1);
        var endLine = lastSq.EndLine == 0 ? UnknownMethodEndLine : lastSq.EndLine;
        var typeSourceFile = firstSq.URL;
        int startColumn = firstSq.StartColumn;
        int endColumn = 0;

        for (int i = 0; i < span.Length; i++)
        {
            var current = Unsafe.Add(ref firstSq, i);

            if (endColumn < current.EndColumn)
            {
                endColumn = current.EndColumn;
            }
        }

        if (endColumn == 0)
        {
            endColumn = int.MaxValue;
        }

        return new SourceLocationInfo(startLine: startLine, endLine: endLine, startColumn: startColumn, endColumn: endColumn, path: typeSourceFile);
    }

    protected override bool TryCreateMethodScopeForGeneratedMethod(MethodDefinitionHandle methodHandle, MethodDefinition method, MethodDefinitionHandle generatedMethodHandle, MethodDefinition generatedMethod, TypeDefinition nestedType, out Model.Scope closureMethodScope)
    {
        closureMethodScope = default;
        if (method.Name.IsNil || generatedMethod.Name.IsNil)
        {
            return false;
        }

        string? generatedMethodName = null;
        if (MetadataReader.StringComparer.StartsWith(generatedMethod.Name, "<"))
        {
            generatedMethodName = MetadataReader.GetString(generatedMethod.Name);

            // Local functions are surfaced as methods under their own name, not as closures of the containing method
            if (IsLocalFunctionName(generatedMethodName))
            {
                return false;
            }
        }

        var methodToken = MetadataTokens.GetToken(generatedMethodHandle);
        if (!DatadogMetadataReader.HasSequencePoints(methodToken))
        {
            return false;
        }

        var cdi = DatadogMetadataReader.GetAsyncAndClosureCustomDebugInfo(methodToken);
        string? methodName;
        var isStateMachineMoveNext = cdi.StateMachineHoistedLocal && MetadataTokens.GetToken(methodHandle) == cdi.StateMachineKickoffMethodToken;
        if (isStateMachineMoveNext)
        {
            var kickoffDefHandle = DatadogMetadataReader.GetMethodDefHandle(cdi.StateMachineKickoffMethodToken);
            var kickoffDef = DatadogMetadataReader.GetMethodDef(kickoffDefHandle);
            methodName = MetadataReader.GetString(kickoffDef.Name);
        }
        else
        {
            if (generatedMethodName is null)
            {
                return false;
            }

            var notGeneratedMethodName = generatedMethodName.AsSpan(1, generatedMethodName.IndexOf('>') - 1);
            methodName = MetadataReader.GetString(method.Name);
            if (!methodName.Equals(notGeneratedMethodName.ToString()))
            {
                return false;
            }
        }

        if (string.IsNullOrEmpty(methodName))
        {
            return false;
        }

        if (!TryCreateMethodScope(nestedType, generatedMethodHandle, generatedMethod, out closureMethodScope))
        {
            return false;
        }

        closureMethodScope.Name = methodName;
        closureMethodScope.ScopeType = ScopeType.Closure;
        if (isStateMachineMoveNext)
        {
            AddIteratorFinallyLines(ref closureMethodScope, nestedType);
        }

        // for closure scopes we want 'this' to reflect the user-declared type
        // that owns the original method and not the compiler-generated type.
        if (closureMethodScope.Symbols is { Length: > 0 } symbols)
        {
            // If the original method is static, there is no user 'this'. The generated closure/state-machine
            // may still have an instance 'this', but we don't want to surface that in symbols presented to users.
            if (method.IsStaticMethod())
            {
                closureMethodScope.Symbols = ReplaceGeneratedThis(symbols, userTypeName: null);
            }
            else
            {
                var declaringTypeName = method.GetDeclaringType().FullName(MetadataReader);
                if (!string.IsNullOrEmpty(declaringTypeName))
                {
                    closureMethodScope.Symbols = ReplaceGeneratedThis(symbols, declaringTypeName);
                }
            }
        }

        return true;
    }

    /// <summary>
    /// The compiler moves the finally block of each try that contains a yield into a &lt;&gt;m__Finally method of the iterator,
    /// which MoveNext and Dispose call. A line probe on a line of that block binds to that method, so its lines are injectible lines of the iterator.
    /// </summary>
    private void AddIteratorFinallyLines(ref Model.Scope iteratorScope, TypeDefinition stateMachineType)
    {
        foreach (var methodHandle in stateMachineType.GetMethods())
        {
            if (!MetadataReader.StringComparer.StartsWith(MetadataReader.GetMethodDefinition(methodHandle).Name, "<>m__Finally"))
            {
                continue;
            }

            using var memory = DatadogMetadataReader.GetMethodSequencePointsAsMemoryOwner(MetadataTokens.GetToken(methodHandle), false, out var count);
            if (memory is null)
            {
                continue;
            }

            iteratorScope.InjectibleLines = BuildInjectibleLineRanges(memory.Memory.Span.Slice(0, count), iteratorScope.InjectibleLines);
        }

        iteratorScope.HasInjectibleLines = iteratorScope.InjectibleLines is { Length: > 0 };
    }

    private Model.Scope[]? GetLocalSymbols(MethodDefinitionHandle methodHandle, MethodDefinition methodDefinition, ReadOnlySpan<DatadogMetadataReader.DatadogSequencePoint> sequencePoints, Model.Scope methodScope)
    {
        List<Model.Scope>? scopes = null;
        var generatedClassPrefix = GeneratedClassPrefix.AsSpan();

        var methodToken = MetadataTokens.GetToken(methodHandle);
        if (DatadogMetadataReader.GetAsyncAndClosureCustomDebugInfo(methodToken).StateMachineHoistedLocal
         && (DatadogMetadataReader.IsCompilerGeneratedAttributeDefinedOnType(MetadataTokens.GetToken(methodDefinition.GetDeclaringType()))
          || IsNestedInCompilerGeneratedType(MetadataReader.GetTypeDefinition(methodDefinition.GetDeclaringType()))))
        {
            scopes = new List<Model.Scope>();
            using var localsMemory = MemoryPool<Model.Symbol>.Shared.Rent();
            var localIndex = 0;
            var localSymbols = localsMemory.Memory.Span;
            var fields = MetadataReader.GetTypeDefinition(methodDefinition.GetDeclaringType()).GetFields();
            foreach (var fieldHandle in fields)
            {
                var field = MetadataReader.GetFieldDefinition(fieldHandle);
                if (field.Name.IsNil)
                {
                    continue;
                }

                var fieldName = MetadataReader.GetString(field.Name);
                var span = fieldName.AsSpan();
                if (span.IndexOf(generatedClassPrefix, StringComparison.Ordinal) == 0)
                {
                    continue;
                }

                var type = field.DecodeSignature(new TypeProvider(false), 0);
                if (string.IsNullOrEmpty(type))
                {
                    continue;
                }

                var localName = MetadataReader.GetString(field.Name).AsSpan();
                if (localName.IsEmpty || localName[0] != '<')
                {
                    continue;
                }

                var endNameIndex = localName.IndexOf('>');
                if (endNameIndex > 1)
                {
                    localName = localName.Slice(1, endNameIndex - 1);
                }

                var name = localName.ToString();
                if (string.IsNullOrEmpty(name))
                {
                    continue;
                }

                if (IsArgument(methodScope.Symbols, name, type))
                {
                    continue;
                }

                localSymbols[localIndex] = new Symbol
                {
                    Name = name,
                    Type = type,
                    SymbolType = SymbolType.Local,
                    Line = 0, // they are actually fields
                };
                localIndex++;
            }

            scopes.Add(CreateLocalScope(localSymbols.Slice(0, localIndex).ToArray(), in methodScope));
        }

        var localScopes = DatadogMetadataReader.GetLocalSymbols(methodToken, sequencePoints, false);
        if (localScopes is not { Length: > 0 })
        {
            return scopes?.ToArray();
        }

        scopes ??= new List<Model.Scope>(localScopes.Value.Length);
        foreach (var localScope in localScopes)
        {
            using var localsMemory = MemoryPool<Model.Symbol>.Shared.Rent();
            var localSymbols = localsMemory.Memory.Span;
            int localIndex = 0;
            foreach (var local in localScope.Locals)
            {
                var nameAsSpan = local.Name.AsSpan();
                if (nameAsSpan.IsEmpty)
                {
                    continue;
                }

                if (nameAsSpan.IndexOf(generatedClassPrefix, StringComparison.Ordinal) > 0)
                {
                    var cdi = DatadogMetadataReader.GetAsyncAndClosureCustomDebugInfo(methodToken);
                    if (cdi.EncLambdaAndClosureMap || cdi.LocalSlot)
                    {
                        var nestedTypes = MetadataReader.GetTypeDefinition(methodDefinition.GetDeclaringType()).GetNestedTypes();
                        for (int i = 0; i < nestedTypes.Length; i++)
                        {
                            var nestedHandle = nestedTypes[i];
                            if (nestedHandle.IsNil)
                            {
                                continue;
                            }

                            var name = nestedHandle.FullName(MetadataReader);
                            if (local.Type != name)
                            {
                                continue;
                            }

                            var nestedType = MetadataReader.GetTypeDefinition(nestedHandle);
                            var fields = nestedType.GetFields();
                            int addedIndex = 0;
                            using var addedMemory = MemoryPool<string?>.Shared.Rent(fields.Count);
                            var added = addedMemory.Memory.Span;

                            foreach (var fieldHandle in fields)
                            {
                                if (fieldHandle.IsNil)
                                {
                                    continue;
                                }

                                var field = MetadataReader.GetFieldDefinition(fieldHandle);
                                if (field.Name.IsNil)
                                {
                                    continue;
                                }

                                var fieldName = MetadataReader.GetString(field.Name);
                                if (fieldName.AsSpan().IndexOf(generatedClassPrefix, StringComparison.Ordinal) == 0)
                                {
                                    continue;
                                }

                                var type = field.DecodeSignature(new TypeProvider(false), 0);
                                if (string.IsNullOrEmpty(type))
                                {
                                    continue;
                                }

                                if (IsArgument(methodScope.Symbols, fieldName, type))
                                {
                                    continue;
                                }

                                bool contains = false;
                                for (int j = 0; j < added.Length; j++)
                                {
                                    if (added[j] == null)
                                    {
                                        break;
                                    }

                                    if (added[j] == fieldName)
                                    {
                                        contains = true;
                                        break;
                                    }
                                }

                                if (contains)
                                {
                                    continue;
                                }

                                added[addedIndex] = fieldName;
                                localSymbols[localIndex] = new Symbol
                                {
                                    Name = fieldName,
                                    Type = type,
                                    SymbolType = SymbolType.Local,
                                    Line = local.Line
                                };
                                addedIndex++;
                                localIndex++;
                            }
                        }
                    }
                }
                else
                {
                    localSymbols[localIndex] = new Symbol
                    {
                        Name = local.Name,
                        Type = local.Type,
                        SymbolType = SymbolType.Local,
                        Line = local.Line
                    };
                    localIndex++;
                }
            }

            scopes.Add(CreateLocalScope(localSymbols.Slice(0, localIndex).ToArray(), in methodScope));
        }

        return scopes?.ToArray();
    }

    private Model.Scope[]? ConcatMethodScopes(Model.Scope[]? oldScopes, Model.Scope[]? localScopes)
    {
        var localScopesLength = localScopes?.Length ?? 0;
        var oldScopesLength = oldScopes?.Length ?? 0;
        if (oldScopesLength == 0)
        {
            return localScopes;
        }

        var scopesLength = oldScopesLength + localScopesLength;
        if (scopesLength == 0)
        {
            return null;
        }

        using var memory = MemoryPool<Model.Scope>.Shared.Rent(scopesLength);
        var scopes = memory.Memory.Span;
        oldScopes!.CopyTo(scopes);
        var localScopesSlice = scopes.Slice(oldScopesLength);
        localScopes!.CopyTo(localScopesSlice);
        return scopes.Slice(0, scopesLength).ToArray();
    }

    private bool IsArgument(Symbol[]? args, string name, string type)
    {
        if (args == null)
        {
            return false;
        }

        for (int i = 0; i < args.Length; i++)
        {
            var arg = args[i];
            if (arg.Name == name && arg.Type == type)
            {
                return true;
            }
        }

        return false;
    }

    private sealed class LineRangeComparer : IComparer<LineRange>
    {
        public static readonly LineRangeComparer Instance = new();

        public int Compare(LineRange x, LineRange y)
        {
            var startComparison = x.Start.CompareTo(y.Start);
            return startComparison != 0 ? startComparison : x.End.CompareTo(y.End);
        }
    }
}
