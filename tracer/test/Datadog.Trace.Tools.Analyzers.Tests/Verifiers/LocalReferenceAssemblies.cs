// <copyright file="LocalReferenceAssemblies.cs" company="Datadog">
// Unless explicitly stated otherwise all files in this repository are licensed under the Apache 2 License.
// This product includes software developed at Datadog (https://www.datadoghq.com/). Copyright 2017 Datadog, Inc.
// </copyright>

using System;
using System.Collections.Generic;
using System.Collections.Immutable;
using System.IO;
#if NETFRAMEWORK
using System.Linq;
#endif
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.Testing;

namespace Datadog.Trace.Tools.Analyzers.Tests.Verifiers;

internal static class LocalReferenceAssemblies
{
    public static ReferenceAssemblies Empty { get; } = CreateEmptyReferenceAssemblies();

    public static ImmutableArray<MetadataReference> HostReferences { get; } = CreateHostReferences();

    private static ReferenceAssemblies CreateEmptyReferenceAssemblies()
    {
        // Constructing ReferenceAssemblies without a ReferenceAssemblyPackage or Packages
        // prevents Microsoft.CodeAnalysis.Testing from contacting NuGet at test runtime.
#if NETFRAMEWORK
        return new ReferenceAssemblies("net48")
            .WithAssemblyIdentityComparer(DesktopAssemblyIdentityComparer.Default);
#else
        return new ReferenceAssemblies("netcoreapp3.1");
#endif
    }

    private static ImmutableArray<MetadataReference> CreateHostReferences()
    {
        var paths = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var runtimeDir = Path.GetDirectoryName(typeof(object).Assembly.Location);

#if NETFRAMEWORK
        // On .NET Framework, TRUSTED_PLATFORM_ASSEMBLIES is not populated.
        // Ensure core BCL assemblies referenced by test snippets are loaded before enumerating AppDomain,
        // and restrict to GAC / runtime-directory BCL assemblies so test host, Roslyn, or Datadog.Trace
        // assemblies cannot leak into test compilations.
        _ = typeof(object).Assembly;
        _ = typeof(Uri).Assembly;
        _ = typeof(Enumerable).Assembly;

        var seenNames = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var assembly in AppDomain.CurrentDomain.GetAssemblies())
        {
            if (assembly.IsDynamic || string.IsNullOrWhiteSpace(assembly.Location) || !File.Exists(assembly.Location))
            {
                continue;
            }

            var isFrameworkLocation =
                assembly.GlobalAssemblyCache ||
                (!string.IsNullOrEmpty(runtimeDir) &&
                 string.Equals(Path.GetDirectoryName(assembly.Location), runtimeDir, StringComparison.OrdinalIgnoreCase));
            if (!isFrameworkLocation)
            {
                continue;
            }

            var name = assembly.GetName().Name;
            if (name is null || !IsFrameworkBclAssemblyName(name) || !seenNames.Add(name))
            {
                continue;
            }

            paths.Add(assembly.Location);
        }
#else
        if (AppContext.GetData("TRUSTED_PLATFORM_ASSEMBLIES") is string tpa && !string.IsNullOrWhiteSpace(tpa))
        {
            foreach (var path in tpa.Split(Path.PathSeparator))
            {
                if (string.IsNullOrWhiteSpace(path) || !File.Exists(path))
                {
                    continue;
                }

                // Restrict to the shared runtime directory so test compilations see all BCL assemblies
                // without pulling in the analyzer, code-fix, Roslyn, or xUnit test host assemblies.
                if (!string.IsNullOrEmpty(runtimeDir) &&
                    !string.Equals(Path.GetDirectoryName(path), runtimeDir, StringComparison.OrdinalIgnoreCase))
                {
                    continue;
                }

                paths.Add(path);
            }
        }
#endif

        var builder = ImmutableArray.CreateBuilder<MetadataReference>(paths.Count);
        foreach (var path in paths)
        {
            builder.Add(MetadataReference.CreateFromFile(path));
        }

        return builder.MoveToImmutable();
    }

#if NETFRAMEWORK
    private static bool IsFrameworkBclAssemblyName(string name)
        => string.Equals(name, "mscorlib", StringComparison.OrdinalIgnoreCase) ||
           string.Equals(name, "netstandard", StringComparison.OrdinalIgnoreCase) ||
           string.Equals(name, "System", StringComparison.OrdinalIgnoreCase) ||
           string.Equals(name, "Microsoft.CSharp", StringComparison.OrdinalIgnoreCase) ||
           name.StartsWith("System.", StringComparison.OrdinalIgnoreCase);
#endif
}
