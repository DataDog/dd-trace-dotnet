// <copyright file="SymbolExtractorWindowsPdbTest.cs" company="Datadog">
// Unless explicitly stated otherwise all files in this repository are licensed under the Apache 2 License.
// This product includes software developed at Datadog (https://www.datadoghq.com/). Copyright 2017 Datadog, Inc.
// </copyright>

using System;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Text;
using Datadog.Trace.Debugger.Symbols;
using Datadog.Trace.Debugger.Symbols.Model;
using Datadog.Trace.TestHelpers;
using FluentAssertions;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.Emit;
using Xunit;
using SymbolScope = Datadog.Trace.Debugger.Symbols.Model.Scope;

namespace Datadog.Trace.Tests.Debugger.SymbolsTests;

/// <summary>
/// Covers the dnlib PDB path of <see cref="Datadog.Trace.Pdb.DatadogMetadataReader"/>, used when the assembly has
/// no portable PDB that System.Reflection.Metadata can find: Windows PDBs, and portable PDBs found only next to the DLL.
/// </summary>
public class SymbolExtractorWindowsPdbTest
{
    private const string Source = """
                                  using System.Collections.Generic;

                                  namespace WindowsPdbSamples
                                  {
                                      public class Iterators
                                      {
                                          public IEnumerable<int> WithHoistedLocal(int max)
                                          {
                                              var doubled = 0;
                                              for (var i = 0; i < max; i++)
                                              {
                                                  doubled = i * 2;
                                                  yield return doubled;
                                              }
                                          }

                                          public IEnumerable<int> WithoutLocals()
                                          {
                                              yield return 1;
                                              yield return 2;
                                          }
                                      }
                                  }
                                  """;

    [SkippableTheory]
    [Trait("Category", "LinuxUnsupported")]
    [InlineData(DebugInformationFormat.Pdb)]
    [InlineData(DebugInformationFormat.PortablePdb)]
    public void IteratorClosureScopesHaveInjectibleLines(DebugInformationFormat pdbFormat)
    {
        if (!EnvironmentTools.IsWindows())
        {
            throw new SkipException("Writing a Windows PDB requires Windows");
        }

        var directory = Path.Combine(Path.GetTempPath(), nameof(SymbolExtractorWindowsPdbTest), Path.GetRandomFileName());
        Directory.CreateDirectory(directory);
        var assemblyName = "WindowsPdbSamples." + pdbFormat;
        var dllPath = Path.Combine(directory, assemblyName + ".dll");

        var compilation = CSharpCompilation.Create(
            assemblyName,
            syntaxTrees: [CSharpSyntaxTree.ParseText(Source, path: "Iterators.cs", encoding: Encoding.UTF8)],
            references: [MetadataReference.CreateFromFile(typeof(object).Assembly.Location)],
            options: new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary, optimizationLevel: OptimizationLevel.Release));

        using (var dll = File.Create(dllPath))
        using (var pdb = File.Create(Path.ChangeExtension(dllPath, ".pdb")))
        {
            // The debug directory names a PDB that doesn't exist, so a portable PDB is found only by
            // the fallback lookup next to the DLL, which reads it with dnlib.
            var emitResult = compilation.Emit(dll, pdb, options: new EmitOptions(debugInformationFormat: pdbFormat, pdbFilePath: "Missing.pdb"));
            emitResult.Success.Should().BeTrue(string.Join(Environment.NewLine, emitResult.Diagnostics));
        }

        using var extractor = SymbolExtractor.Create(Assembly.LoadFile(dllPath));
        extractor.Should().NotBeNull();
        var classScope = extractor.GetClassSymbols("WindowsPdbSamples.Iterators");
        classScope.Should().NotBeNull();

        GetClosureScope(classScope.Value, "WithHoistedLocal").InjectibleLines.Should().Equal(
            new LineRange { Start = 9, End = 10 },
            new LineRange { Start = 12, End = 13 },
            new LineRange { Start = 15, End = 15 });
        GetClosureScope(classScope.Value, "WithoutLocals").InjectibleLines.Should().Equal(
            new LineRange { Start = 19, End = 21 });
    }

    private static SymbolScope GetClosureScope(SymbolScope classScope, string methodName)
    {
        var methodScope = classScope.Scopes.Single(s => s.ScopeType == ScopeType.Method && s.Name == methodName);
        return methodScope.Scopes.Should().ContainSingle(s => s.ScopeType == ScopeType.Closure).Subject;
    }
}
