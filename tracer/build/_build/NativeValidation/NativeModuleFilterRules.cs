// <copyright file="NativeModuleFilterRules.cs" company="Datadog">
// Unless explicitly stated otherwise all files in this repository are licensed under the Apache 2 License.
// This product includes software developed at Datadog (https://www.datadoghq.com/). Copyright 2017 Datadog, Inc.
// </copyright>

#nullable enable

using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.RegularExpressions;

namespace NativeValidation;

/// <summary>
/// Reads which modules the native tracer skips from dd_profiler_constants.h, and its CallTarget definitions from
/// generated_calltargets.g.cpp. Datadog.Trace.Tests links this file for NativeModuleFilterTests, so it only uses the BCL.
/// </summary>
internal sealed class NativeModuleFilterRules
{
    private static readonly Regex CallTargetDefinition = new(@"\{\(WCHAR\*\)WStr\(""(?<assembly>[^""]+)""\),\(WCHAR\*\)WStr\(""(?<type>[^""]+)""\),\(WCHAR\*\)WStr\(""[^""]+""\),sig\d+,[^}]*CallTargetKind::(?<kind>\w+)");

    private readonly string[] _includeAssemblies;

    public NativeModuleFilterRules(string nativeSourceDirectory)
    {
        var constants = Path.Combine(nativeSourceDirectory, "dd_profiler_constants.h");
        SkipAssemblies = GetStringArray(constants, "skip_assemblies");
        SkipAssemblyPrefixes = GetStringArray(constants, "skip_assembly_prefixes");
        _includeAssemblies = GetStringArray(constants, "include_assemblies");

        var callTargets = File.ReadAllText(Path.Combine(nativeSourceDirectory, "Generated", "generated_calltargets.g.cpp"));
        var definitions = CallTargetDefinition.Matches(callTargets).Cast<Match>().ToList();
        var rows = Regex.Matches(callTargets, "CallTargetKind::").Count;
        if (definitions.Count != rows)
        {
            throw new InvalidOperationException($"Only {definitions.Count} of the {rows} rows in generated_calltargets.g.cpp parse, so the others' targets would be ignored. Update {nameof(CallTargetDefinition)} for the new row format.");
        }

        var derivedOrInterface = definitions.Where(m => m.Groups["kind"].Value != "Default").ToList();
        TargetAssemblies = new HashSet<string>(definitions.Select(m => m.Groups["assembly"].Value));
        DerivedOrInterfaceTargetTypes = new HashSet<string>(derivedOrInterface.Select(m => $"{m.Groups["assembly"].Value}|{m.Groups["type"].Value}"));
        DerivedOrInterfaceTargetAssemblies = new HashSet<string>(derivedOrInterface.Select(m => m.Groups["assembly"].Value));
    }

    public IReadOnlyList<string> SkipAssemblies { get; }

    public IReadOnlyList<string> SkipAssemblyPrefixes { get; }

    public HashSet<string> TargetAssemblies { get; }

    /// <summary>
    /// Gets the "assembly|type" keys of the derived and interface CallTarget definitions.
    /// </summary>
    public HashSet<string> DerivedOrInterfaceTargetTypes { get; }

    public HashSet<string> DerivedOrInterfaceTargetAssemblies { get; }

    // Reads a WStr array, such as skip_assemblies, from a C++ source file.
    public static string[] GetStringArray(string path, string name)
    {
        var array = Regex.Match(File.ReadAllText(path), $@"\b{name}(\[\])?\s*=?\s*\{{(?<body>[^}}]*)\}}");
        if (!array.Success)
        {
            throw new InvalidOperationException($"{name} isn't defined in {path}. If it was renamed, update the code that reads it.");
        }

        return Regex.Matches(array.Groups["body"].Value, @"WStr\(""(?<value>[^""]*)""\)")
                    .Cast<Match>()
                    .Select(m => m.Groups["value"].Value)
                    .ToArray();
    }

    // Same rule as CorProfiler::TryRejitModule: include_assemblies only overrides skip_assembly_prefixes.
    public bool IsSkipped(string assemblyName)
        => SkipAssemblies.Contains(assemblyName) ||
           (SkipAssemblyPrefixes.Any(prefix => assemblyName.StartsWith(prefix, StringComparison.Ordinal)) && !_includeAssemblies.Contains(assemblyName));
}
