// <copyright file="CallTargetInventory.cs" company="Datadog">
// Unless explicitly stated otherwise all files in this repository are licensed under the Apache 2 License.
// This product includes software developed at Datadog (https://www.datadoghq.com/). Copyright 2017 Datadog, Inc.
// </copyright>

#nullable enable

using System;
using System.IO;
using System.Linq;
using Newtonsoft.Json;
using static CodeGenerators.CallTargetsGenerator;

namespace CodeGenerators;

internal static class CallTargetInventory
{
    public static AssemblyRange[] LoadAssemblyRanges(string path, Func<InstrumentationCategory, bool>? includeCategory = null)
    {
        var definitions = JsonConvert.DeserializeObject<CallTargetDefinitionSource[]>(File.ReadAllText(path))
                       ?? throw new InvalidDataException($"No CallTarget definitions found in {path}.");

        return definitions.Where(definition => includeCategory?.Invoke(definition.InstrumentationCategory) ?? true)
                          .Select(definition => new AssemblyRange(
                               definition.IntegrationName,
                               definition.AssemblyName,
                               new Version(definition.MinimumVersion.Major, definition.MinimumVersion.Minor, definition.MinimumVersion.Patch),
                               new Version(definition.MaximumVersion.Major, definition.MaximumVersion.Minor, definition.MaximumVersion.Patch)))
                          .Distinct()
                          .ToArray();
    }
}

internal sealed record AssemblyRange(string IntegrationName, string AssemblyName, Version Minimum, Version Maximum)
{
    /// <summary>
    /// Gets how many leading components of the maximum are fixed: 0 for an
    /// uncapped "*.*.*", 1 for "X.*.*", 2 for "X.Y.*", and 3 for "X.Y.Z".
    /// </summary>
    public int CapPrecision => Maximum switch
    {
        { Major: ushort.MaxValue } => 0,
        { Minor: ushort.MaxValue } => 1,
        { Build: ushort.MaxValue } => 2,
        _ => 3,
    };

    /// <summary>
    /// Gets the lowest version above the maximum, or null when uncapped.
    /// </summary>
    public string? ExclusiveBound => CapPrecision switch
    {
        0 => null,
        1 => $"{Maximum.Major + 1}.0.0",
        2 => $"{Maximum.Major}.{Maximum.Minor + 1}.0",
        _ => $"{Maximum.Major}.{Maximum.Minor}.{Maximum.Build + 1}",
    };

    /// <summary>
    /// Gets the range in assembly versions, for assemblies that have no package releases.
    /// </summary>
    public string AssemblyVersionRange => $"[{Minimum},{ExclusiveBound})";
}
