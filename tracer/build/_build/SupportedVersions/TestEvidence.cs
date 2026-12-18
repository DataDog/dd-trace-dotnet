// <copyright file="TestEvidence.cs" company="Datadog">
// Unless explicitly stated otherwise all files in this repository are licensed under the Apache 2 License.
// This product includes software developed at Datadog (https://www.datadoghq.com/). Copyright 2017 Datadog, Inc.
// </copyright>

#nullable enable

using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.RegularExpressions;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using static SupportedVersions.InstrumentationSupport;

namespace SupportedVersions;

/// <summary>
/// A CI job that runs the integration tests, with its default trait filter. Jobs with
/// TestAllPackageVersions use the generated package matrix. Other jobs use the default sample.
/// </summary>
internal sealed record CiTestJob(string Name, string Filter, TargetFramework[] Frameworks, bool IsWindows, bool AllPackageVersions);

internal sealed record TestRun(CiTestJob Job, string Framework);

/// <summary>
/// Records which CI jobs and target frameworks run each test class and each PackageVersions
/// matrix. The integration tests are parsed with each job's preprocessor symbols and selected
/// with each job's trait filter, so tests excluded by either don't count as evidence.
/// </summary>
internal sealed class TestEvidence
{
    private static readonly string[] NetFrameworkVersions = { "20", "30", "35", "40", "45", "451", "452", "46", "461", "462", "47", "471", "472", "48" };
    private static readonly Version[] NetCoreAppVersions = { new(1, 0), new(1, 1), new(2, 0), new(2, 1), new(2, 2), new(3, 0), new(3, 1) };
    private static readonly Regex DeclaredClass = new(@"\bclass\s+(\w+)", RegexOptions.Compiled);

    private readonly HashSet<string> _declared = new();
    private readonly Dictionary<string, HashSet<TestRun>> _matrixRuns = new();
    private readonly Dictionary<string, HashSet<TestRun>> _classRuns = new();

    // The base classes and sample literals of each class, under any job's symbols.
    private readonly Dictionary<string, TestClass> _classes = new();

    public static TestEvidence Load(string testDirectory, IEnumerable<CiTestJob> jobs)
    {
        // PackageVersions*.g.cs define the matrices; only the tests that consume them count.
        var sources = Directory.EnumerateFiles(testDirectory, "*.cs", SearchOption.AllDirectories)
                               .Where(f => !Path.GetRelativePath(testDirectory, f).Split(Path.DirectorySeparatorChar).Any(d => d is "bin" or "obj")
                                        && !Path.GetFileName(f).StartsWith("PackageVersions", StringComparison.Ordinal))
                               .Select(File.ReadAllText)
                               .ToArray();
        var evidence = new TestEvidence();

        // Classes that CI never compiles still exist, but provide no evidence.
        evidence._declared.UnionWith(sources.SelectMany(s => DeclaredClass.Matches(s)).Select(m => m.Groups[1].Value));
        var runs = jobs.SelectMany(j => j.Frameworks.Select(f => new TestRun(j, f)));
        foreach (var group in runs.GroupBy(r => string.Join(";", GetSymbols(r.Framework, r.Job.AllPackageVersions))))
        {
            var options = CSharpParseOptions.Default.WithLanguageVersion(LanguageVersion.Preview).WithPreprocessorSymbols(group.Key.Split(';'));
            evidence.Record(ReadClasses(sources.Select(s => CSharpSyntaxTree.ParseText(s, options))), group.ToArray());
        }

        return evidence;
    }

    public IReadOnlyCollection<TestRun> GetMatrixRuns(string matrix)
        => _matrixRuns.TryGetValue(matrix, out var runs) ? runs : Array.Empty<TestRun>();

    /// <summary>
    /// Gets the runs of a test class, including the classes that inherit its tests.
    /// </summary>
    public IReadOnlyCollection<TestRun> GetClassRuns(string testClass)
        => !_declared.Contains(testClass) ? throw new InvalidOperationException($"{testClass}: test class not found. Update the test classes in InstrumentationSupport.")
         : _classRuns.TryGetValue(testClass, out var runs) ? runs
         : Array.Empty<TestRun>();

    /// <summary>
    /// Gets the sample project that a test class, or a class it inherits from, passes to its
    /// base constructor, with or without the "Samples." prefix that TestHelper adds by default.
    /// </summary>
    public string? GetSampleProject(string testClass, Func<string, bool> exists)
        => Walk(testClass, name => _classes.TryGetValue(name, out var c) ? c.Bases : Enumerable.Empty<string>())
          .SelectMany(name => _classes.TryGetValue(name, out var c) ? c.Samples : Enumerable.Empty<string>())
          .SelectMany(literal => new[] { $"Samples.{literal}", literal })
          .FirstOrDefault(exists);

    private static IEnumerable<string> GetSymbols(string framework, bool allPackageVersions)
    {
        // The SDK's implicit symbols for a Release build, plus DEFAULT_SAMPLES, which
        // Datadog.Trace.ClrProfiler.IntegrationTests.csproj defines without TestAllPackageVersions.
        yield return "TRACE";
        yield return "RELEASE";
        if (!allPackageVersions)
        {
            yield return "DEFAULT_SAMPLES";
        }

        var (runtime, version) = GetRuntime(framework);
        if (runtime == Runtimes.NetFramework)
        {
            yield return "NETFRAMEWORK";
            yield return framework.ToUpperInvariant();
            foreach (var orGreater in NetFrameworkVersions.Take(Array.IndexOf(NetFrameworkVersions, framework.Substring(3)) + 1))
            {
                yield return $"NET{orGreater}_OR_GREATER";
            }

            yield break;
        }

        yield return "NETCOREAPP";
        yield return version.Major >= 5 ? $"NET{version.Major}_{version.Minor}" : $"NETCOREAPP{version.Major}_{version.Minor}";
        foreach (var orGreater in NetCoreAppVersions.Where(v => v <= version))
        {
            yield return $"NETCOREAPP{orGreater.Major}_{orGreater.Minor}_OR_GREATER";
        }

        if (version.Major >= 5)
        {
            yield return "NET";
            for (var major = 5; major <= version.Major; major++)
            {
                yield return $"NET{major}_0_OR_GREATER";
            }
        }
    }

    private static Dictionary<string, TestClass> ReadClasses(IEnumerable<SyntaxTree> trees)
    {
        // Classes are keyed by simple name, merging partial declarations, because base
        // lists and MemberData references name classes without their namespace.
        var classes = new Dictionary<string, TestClass>();
        foreach (var declaration in trees.SelectMany(t => t.GetRoot().DescendantNodes().OfType<ClassDeclarationSyntax>()))
        {
            var testClass = classes.GetOrAdd(declaration.Identifier.Text, name => new TestClass(name));
            testClass.IsAbstract |= declaration.Modifiers.Any(m => m.IsKind(SyntaxKind.AbstractKeyword) || m.IsKind(SyntaxKind.StaticKeyword));
            testClass.Bases.UnionWith(declaration.BaseList?.Types.Select(t => GetName(t.Type)) ?? Enumerable.Empty<string>());
            testClass.Traits.AddRange(GetTraits(declaration.AttributeLists));
            testClass.Samples.UnionWith(declaration.Members.OfType<ConstructorDeclarationSyntax>()
                                                   .SelectMany(c => c.Initializer?.ArgumentList.Arguments ?? default)
                                                   .Select(a => a.Expression)
                                                   .OfType<LiteralExpressionSyntax>()
                                                   .Where(l => l.IsKind(SyntaxKind.StringLiteralExpression))
                                                   .Select(l => l.Token.ValueText));

            foreach (var member in declaration.Members)
            {
                var memberName = member switch
                {
                    MethodDeclarationSyntax method => method.Identifier.Text,
                    PropertyDeclarationSyntax property => property.Identifier.Text,
                    FieldDeclarationSyntax field => field.Declaration.Variables.FirstOrDefault()?.Identifier.Text,
                    _ => null,
                };
                if (memberName is null)
                {
                    continue;
                }

                var matrices = member.DescendantNodes().OfType<MemberAccessExpressionSyntax>()
                                     .Where(m => m.Expression is IdentifierNameSyntax { Identifier.Text: "PackageVersions" }
                                              || m.Expression is MemberAccessExpressionSyntax { Name.Identifier.Text: "PackageVersions" })
                                     .Select(m => m.Name.Identifier.Text)
                                     .ToHashSet();
                testClass.DataMatrices.GetOrAdd(memberName).UnionWith(matrices);
                testClass.DataReferences.GetOrAdd(memberName).UnionWith(member.DescendantNodes().OfType<IdentifierNameSyntax>().Select(i => i.Identifier.Text));

                if (member is MethodDeclarationSyntax test
                 && test.AttributeLists.SelectMany(l => l.Attributes).Select(GetName).Any(a => a.EndsWith("Fact", StringComparison.Ordinal) || a.EndsWith("Theory", StringComparison.Ordinal)))
                {
                    testClass.Tests.Add(new TestMethod(GetTraits(test.AttributeLists).ToArray(), matrices, GetDataSources(test).ToArray()));
                }
            }
        }

        return classes;
    }

    private static IEnumerable<(string Member, string? Type)> GetDataSources(MethodDeclarationSyntax method)
    {
        // [MemberData] on the method, or [CombinatorialMemberData] on its parameters.
        foreach (var attribute in method.AttributeLists.Concat(method.ParameterList.Parameters.SelectMany(p => p.AttributeLists)).SelectMany(l => l.Attributes))
        {
            if (!GetName(attribute).EndsWith("MemberData", StringComparison.Ordinal) || attribute.ArgumentList is not { Arguments.Count: > 0 } arguments)
            {
                continue;
            }

            var type = arguments.Arguments.FirstOrDefault(a => a.NameEquals?.Name.Identifier.Text == "MemberType")?.Expression is TypeOfExpressionSyntax typeOf
                           ? GetName(typeOf.Type)
                           : null;
            yield return (GetText(arguments.Arguments[0].Expression), type);
        }
    }

    private static IEnumerable<(string Name, string Value)> GetTraits(SyntaxList<AttributeListSyntax> attributeLists)
        => attributeLists.SelectMany(l => l.Attributes)
                         .Where(a => GetName(a) == "Trait" && a.ArgumentList is { Arguments.Count: 2 })
                         .Select(a => (GetText(a.ArgumentList!.Arguments[0].Expression), GetText(a.ArgumentList.Arguments[1].Expression)));

    private static string GetName(AttributeSyntax attribute)
    {
        var name = GetName(attribute.Name);
        return name.EndsWith("Attribute", StringComparison.Ordinal) ? name.Substring(0, name.Length - "Attribute".Length) : name;
    }

    private static string GetName(TypeSyntax type) => type switch
    {
        QualifiedNameSyntax qualified => qualified.Right.Identifier.Text,
        AliasQualifiedNameSyntax alias => alias.Name.Identifier.Text,
        SimpleNameSyntax simple => simple.Identifier.Text,
        _ => type.ToString(),
    };

    private static string GetText(ExpressionSyntax expression) => expression switch
    {
        LiteralExpressionSyntax literal => literal.Token.ValueText,
        InvocationExpressionSyntax { Expression: IdentifierNameSyntax { Identifier.Text: "nameof" } } nameOf
            => nameOf.ArgumentList.Arguments[0].Expression switch
            {
                MemberAccessExpressionSyntax member => member.Name.Identifier.Text,
                var argument => argument.ToString(),
            },
        _ => expression.ToString(),
    };

    private static bool Selects(string filter, ILookup<string, string> traits)
    {
        // CI filters are conjunctions of "(Name=Value)" and "(Name!=Value)" terms,
        // which vstest matches case-insensitively.
        foreach (var term in filter.Split('&'))
        {
            var text = term.Trim();
            var negated = text.Contains("!=");
            var parts = text.Length > 2 && text[0] == '(' && text[^1] == ')' ? text[1..^1].Split(negated ? "!=" : "=") : Array.Empty<string>();
            if (parts.Length != 2 || parts.Any(p => p.IndexOfAny(new[] { '(', ')', '|' }) >= 0))
            {
                throw new InvalidOperationException($"Unsupported test filter term {term} in {filter}.");
            }

            if (traits[parts[0]].Contains(parts[1], StringComparer.OrdinalIgnoreCase) == negated)
            {
                return false;
            }
        }

        return true;
    }

    /// <summary>
    /// Gets a class and the classes it inherits from, breadth first.
    /// </summary>
    private static List<T> Walk<T>(T start, Func<T, IEnumerable<T>> getBases)
    {
        var visited = new List<T>();
        var pending = new Queue<T>(new[] { start });
        while (pending.TryDequeue(out var current))
        {
            if (!visited.Contains(current))
            {
                visited.Add(current);
                foreach (var baseItem in getBases(current))
                {
                    pending.Enqueue(baseItem);
                }
            }
        }

        return visited;
    }

    private static void ResolveMatrices(string member, List<TestClass> owners, HashSet<string> matrices, HashSet<string> visited)
    {
        // Data members can build on other data members of the same class hierarchy.
        foreach (var owner in owners)
        {
            if (owner.DataMatrices.TryGetValue(member, out var data) && visited.Add($"{owner.Name}.{member}"))
            {
                matrices.UnionWith(data);
                foreach (var reference in owner.DataReferences[member])
                {
                    ResolveMatrices(reference, owners, matrices, visited);
                }
            }
        }
    }

    private void Record(Dictionary<string, TestClass> classes, TestRun[] runs)
    {
        foreach (var testClass in classes.Values)
        {
            var merged = _classes.GetOrAdd(testClass.Name, name => new TestClass(name));
            merged.Bases.UnionWith(testClass.Bases);
            merged.Samples.UnionWith(testClass.Samples);
        }

        // xUnit runs the tests of concrete classes, including inherited tests and traits.
        foreach (var testClass in classes.Values.Where(c => !c.IsAbstract))
        {
            var lineage = GetLineage(testClass);
            var classTraits = lineage.SelectMany(c => c.Traits).ToArray();
            foreach (var test in lineage.SelectMany(c => c.Tests))
            {
                var traits = classTraits.Concat(test.Traits).ToLookup(t => t.Name, t => t.Value, StringComparer.OrdinalIgnoreCase);
                var matrices = new HashSet<string>(test.Matrices);
                foreach (var (member, type) in test.DataSources)
                {
                    var owners = type is not null && classes.TryGetValue(type, out var owner) ? GetLineage(owner) : lineage;
                    ResolveMatrices(member, owners, matrices, new HashSet<string>());
                }

                foreach (var run in runs.Where(r => Selects(r.Job.Filter, traits)))
                {
                    foreach (var name in lineage.Select(c => c.Name))
                    {
                        _classRuns.GetOrAdd(name).Add(run);
                    }

                    foreach (var matrix in matrices)
                    {
                        _matrixRuns.GetOrAdd(matrix).Add(run);
                    }
                }
            }
        }

        List<TestClass> GetLineage(TestClass testClass)
            => Walk(testClass, c => c.Bases.Where(classes.ContainsKey).Select(b => classes[b]));
    }

    private sealed class TestClass
    {
        public TestClass(string name) => Name = name;

        public string Name { get; }

        public bool IsAbstract { get; set; }

        public HashSet<string> Bases { get; } = new();

        public List<(string Name, string Value)> Traits { get; } = new();

        /// <summary>
        /// Gets the string literals passed to base constructors, which include the sample name.
        /// </summary>
        public HashSet<string> Samples { get; } = new();

        /// <summary>
        /// Gets the matrices that each data member reads, and the names it references.
        /// </summary>
        public Dictionary<string, HashSet<string>> DataMatrices { get; } = new();

        public Dictionary<string, HashSet<string>> DataReferences { get; } = new();

        public List<TestMethod> Tests { get; } = new();
    }

    private sealed record TestMethod((string Name, string Value)[] Traits, HashSet<string> Matrices, (string Member, string? Type)[] DataSources);
}
