// <copyright file="NuGetSupportRange.cs" company="Datadog">
// Unless explicitly stated otherwise all files in this repository are licensed under the Apache 2 License.
// This product includes software developed at Datadog (https://www.datadoghq.com/). Copyright 2017 Datadog, Inc.
// </copyright>

#nullable enable

using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using NuGet.Versioning;
using Logger = Serilog.Log;

namespace SupportedVersions;

internal static class NuGetSupportRange
{
    public static async Task<string?> Resolve(
        string packageName,
        InstrumentationSupport.AssemblyRange definition,
        NuGetVersion[] versions,
        Func<NuGetVersion, Task<Version[]>> getAssemblyVersions)
    {
        // Package versions that match the assembly bounds are a search hint only. The
        // assemblies in each release establish the boundaries, expanding while adjacent
        // releases are also compatible.
        var first = Array.FindIndex(versions, v => v.Version >= definition.Minimum);
        if (first < 0 || !await IsSupported(versions[first]))
        {
            first = 0;
        }

        while (first < versions.Length && !await IsSupported(versions[first]))
        {
            first++;
        }

        if (first == versions.Length)
        {
            return null;
        }

        while (first > 0 && await IsSupported(versions[first - 1]))
        {
            first--;
        }

        var last = Array.FindLastIndex(versions, v => v.Version <= definition.Maximum);
        if (last < first || !await IsSupported(versions[last]))
        {
            last = versions.Length - 1;
        }

        while (last > first && !await IsSupported(versions[last]))
        {
            last--;
        }

        while (last + 1 < versions.Length && await IsSupported(versions[last + 1]))
        {
            last++;
        }

        var lowerBound = versions[first].ToNormalizedString();
        if (last + 1 < versions.Length)
        {
            return $"[{lowerBound},{versions[last + 1].ToNormalizedString()})";
        }

        // No published release exceeds the attributes yet, but a capped attribute range
        // still excludes future releases. Translate the cap into package versions only
        // when the latest release's assembly version matches its package version to the
        // cap's precision. Otherwise the latest release is the highest bound we can prove.
        if (definition.ExclusiveBound is null)
        {
            return $"[{lowerBound},)";
        }

        var latest = versions[last];
        var precision = definition.CapPrecision;
        var latestAssemblies = (await GetSupportedAssemblyVersions(latest)).ToArray();
        if (latestAssemblies.All(v => v.Major == latest.Major && (precision < 2 || v.Minor == latest.Minor) && (precision < 3 || v.Build == latest.Patch)))
        {
            return $"[{lowerBound},{definition.ExclusiveBound})";
        }

        Logger.Information(
            "Capping {Package}/{Integration} at its latest release {Latest}: assembly versions {Assemblies} don't track the package version up to the {Maximum} attribute cap",
            packageName, definition.IntegrationName, latest.ToNormalizedString(), string.Join<Version>(", ", latestAssemblies), definition.Maximum);
        return $"[{lowerBound},{latest.ToNormalizedString()}]";

        async Task<bool> IsSupported(NuGetVersion version) => (await GetSupportedAssemblyVersions(version)).Any();

        async Task<IEnumerable<Version>> GetSupportedAssemblyVersions(NuGetVersion version)
            => (await getAssemblyVersions(version)).Where(v => v >= definition.Minimum && v <= definition.Maximum);
    }
}
