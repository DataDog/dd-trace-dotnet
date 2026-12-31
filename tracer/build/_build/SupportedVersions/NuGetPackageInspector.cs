// <copyright file="NuGetPackageInspector.cs" company="Datadog">
// Unless explicitly stated otherwise all files in this repository are licensed under the Apache 2 License.
// This product includes software developed at Datadog (https://www.datadoghq.com/). Copyright 2017 Datadog, Inc.
// </copyright>

#nullable enable

using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection.Metadata;
using System.Reflection.PortableExecutable;
using System.Threading;
using System.Threading.Tasks;
using CodeGenerators;
using GeneratePackageVersions;
using Honeypot;
using NuGet.Common;
using NuGet.Frameworks;
using NuGet.Packaging;
using NuGet.Packaging.Core;
using NuGet.Protocol.Core.Types;
using NuGet.Versioning;
using Logger = Serilog.Log;

namespace SupportedVersions;

internal static class NuGetPackageInspector
{
    private static readonly ConcurrentDictionary<string, Task<PackageRelease[]>> AvailableVersions = new(StringComparer.OrdinalIgnoreCase);
    private static readonly ConcurrentDictionary<string, Task<PackageContents>> PackageCache = new(StringComparer.OrdinalIgnoreCase);
    private static readonly ConcurrentDictionary<string, Task<Version[]>> AssemblyVersionCache = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>
    /// Maps the instrumentation's assembly bounds to published NuGet releases, or returns null
    /// when no release contains a supported assembly.
    /// </summary>
    public static async Task<string?> GetSupportRange(string packageName, AssemblyRange definition)
    {
        var releases = await AvailableVersions.GetOrAdd(packageName, LoadVersions);
        var versions = releases.Select(release => release.Version).ToArray();
        if (versions.Length == 0)
        {
            throw new InvalidOperationException($"No published releases found for {packageName}.");
        }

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
        {
            // Cache resolved assemblies, including absent ones, across ranges for the same package.
            var assemblyVersions = await AssemblyVersionCache.GetOrAdd(
                $"{packageName}/{version.ToNormalizedString()}/{definition.AssemblyName}",
                _ => GetAssemblyVersions(packageName, version, definition.AssemblyName, new HashSet<string>(StringComparer.OrdinalIgnoreCase)));
            return assemblyVersions.Where(v => v >= definition.Minimum && v <= definition.Maximum);
        }
    }

    /// <summary>
    /// Splits an assembly-derived package range at releases that are incompatible with the
    /// target framework. Preserves the original bounds where compatible releases reach them.
    /// </summary>
    public static async Task<VersionRange[]> GetFrameworkRanges(
        string packageName, VersionRange range, string targetFramework, IReadOnlyCollection<NuGetVersion> tested)
    {
        var framework = NuGetFramework.ParseFolder(targetFramework);
        var available = await AvailableVersions.GetOrAdd(packageName, LoadVersions);
        var releases = available.Where(release => range.Satisfies(release.Version))
                                .Concat(tested.Select(version => new PackageRelease(version, [])))
                                .DistinctBy(release => release.Version)
                                .OrderBy(release => release.Version)
                                .ToArray();
        var compatible = new bool[releases.Length];
        // Use the processor count to bound concurrent downloads and archive reads.
        await Parallel.ForEachAsync(Enumerable.Range(0, releases.Length), async (index, _) =>
        {
            compatible[index] = await IsCompatible(releases[index]);
        });

        var result = new List<VersionRange>();
        var first = Array.IndexOf(compatible, true);
        while (first >= 0)
        {
            var next = Array.IndexOf(compatible, false, first);
            result.Add(new VersionRange(
                minVersion: first == 0 ? range.MinVersion : releases[first].Version,
                includeMinVersion: first > 0 || range.IsMinInclusive,
                maxVersion: next < 0 ? range.MaxVersion : releases[next].Version,
                includeMaxVersion: next < 0 && range.IsMaxInclusive));
            first = next < 0 ? -1 : Array.IndexOf(compatible, true, next);
        }

        return result.ToArray();

        async Task<bool> IsCompatible(PackageRelease release)
        {
            // A CI-tested version may use fallback assets which regular framework
            // matching would reject.
            if (tested.Contains(release.Version) || HasCompatibleFramework(release.DependencyFrameworks))
            {
                return true;
            }

            // Registration metadata lists dependency groups. Packages may also
            // have compatible assets for frameworks absent from those groups.
            var key = $"{packageName}/{release.Version.ToNormalizedString()}";
            var contents = await PackageCache.GetOrAdd(key, _ => ReadPackage(packageName, release.Version));
            // Some packages leave the framework unspecified.
            return contents.Frameworks.Length == 0 || HasCompatibleFramework(contents.Frameworks);
        }

        bool HasCompatibleFramework(NuGetFramework[] frameworks)
            => frameworks.Any(candidate => DefaultCompatibilityProvider.Instance.IsCompatible(framework, candidate));
    }

    private static async Task<Version[]> GetAssemblyVersions(string packageName, NuGetVersion version, string assemblyName, HashSet<string> visited)
    {
        var key = $"{packageName}/{version.ToNormalizedString()}";
        if (!visited.Add(key))
        {
            return Array.Empty<Version>();
        }

        var package = await PackageCache.GetOrAdd(key, _ => ReadPackage(packageName, version));
        if (package.Assemblies.TryGetValue(assemblyName, out var versions))
        {
            return versions;
        }

        // Some existing mappings name a wrapper package, e.g. HotChocolate.AspNetCore.
        // Resolve its instrumented dependencies using NuGet's lowest applicable version.
        var resource = await NuGetPackageHelper.PackageRepository.GetResourceAsync<FindPackageByIdResource>();
        using var cache = new SourceCacheContext();
        var providers = InstrumentationSupport.GetPackages(assemblyName);
        var prefix = assemblyName.Split('.')[0];
        foreach (var dependency in package.Dependencies.OrderByDescending(d => d.Id.Equals(assemblyName, StringComparison.OrdinalIgnoreCase)))
        {
            if (!dependency.Id.Equals(assemblyName, StringComparison.OrdinalIgnoreCase)
             && !providers.Contains(dependency.Id, StringComparer.OrdinalIgnoreCase)
             && !dependency.Id.Equals(prefix, StringComparison.OrdinalIgnoreCase)
             && !dependency.Id.StartsWith(prefix + ".", StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            var available = await resource.GetAllVersionsAsync(dependency.Id, cache, NullLogger.Instance, CancellationToken.None);
            var selected = available.Where(v => !v.IsPrerelease || dependency.VersionRange.MinVersion?.IsPrerelease == true)
                                    .Where(dependency.VersionRange.Satisfies)
                                    .OrderBy(v => v)
                                    .FirstOrDefault();
            if (selected is not null && await GetAssemblyVersions(dependency.Id, selected, assemblyName, visited) is { Length: > 0 } dependencyVersions)
            {
                return dependencyVersions;
            }
        }

        return Array.Empty<Version>();
    }

    private static async Task<PackageContents> ReadPackage(string packageName, NuGetVersion version)
    {
        var resource = await NuGetPackageHelper.PackageRepository.GetResourceAsync<FindPackageByIdResource>();
        // Published package contents are immutable; refresh version lists normally
        // while reusing the downloaded contents of each specific release.
        using var cache = new SourceCacheContext { MaxAge = DateTimeOffset.MinValue };
        // Package archives can be large. Keep the download off the managed heap
        // and delete the temporary file when inspection finishes or fails.
        using var stream = new FileStream(
            Path.Combine(Path.GetTempPath(), Path.GetRandomFileName()),
            FileMode.CreateNew,
            FileAccess.ReadWrite,
            FileShare.None,
            bufferSize: 4096,
            FileOptions.DeleteOnClose);
        if (!await resource.CopyNupkgToStreamAsync(packageName, version, stream, cache, NullLogger.Instance, CancellationToken.None))
        {
            // The download looks the release up in the package's version index, which
            // that cache context also serves from disk. Releases published after the
            // index was cached are missing from it, so retry with a refreshed index.
            using var refreshed = cache.WithRefreshCacheTrue();
            stream.SetLength(0);
            stream.Position = 0;
            if (!await resource.CopyNupkgToStreamAsync(packageName, version, stream, refreshed, NullLogger.Instance, CancellationToken.None))
            {
                throw new InvalidOperationException($"Could not download {packageName} {version} to inspect its assemblies.");
            }
        }

        stream.Position = 0;
        using var archive = new PackageArchiveReader(stream, leaveStreamOpen: true);
        var assemblies = new List<(string Name, Version Version)>();
        var assemblyFiles = archive.GetFiles().Where(f => f.EndsWith(".dll", StringComparison.OrdinalIgnoreCase)).ToArray();
        foreach (var file in assemblyFiles.Where(f => !f.StartsWith("ref/", StringComparison.OrdinalIgnoreCase)))
        {
            var name = Path.GetFileNameWithoutExtension(file);
            if (IntegrationMap.NugetPackages.ContainsKey(name))
            {
                // Read only assembly metadata: parsing debug headers can allocate large
                // buffers even though the support inventory only needs the version.
                using var content = archive.GetStream(file);
                using var buffer = new MemoryStream();
                await content.CopyToAsync(buffer);
                buffer.Position = 0;
                using var assembly = new PEReader(buffer, PEStreamOptions.PrefetchMetadata | PEStreamOptions.LeaveOpen);
                var assemblyVersion = assembly.GetMetadataReader().GetAssemblyDefinition().Version;
                assemblies.Add((name, new Version(assemblyVersion.Major, assemblyVersion.Minor, assemblyVersion.Build)));
            }
        }

        var dependencies = archive.GetPackageDependencies().ToArray();
        var frameworks = archive.GetLibItems()
                                .Where(group => group.Items.Any(file => file.EndsWith(".dll", StringComparison.OrdinalIgnoreCase)))
                                .Select(group => group.TargetFramework)
                                .Concat(assemblyFiles.Select(file => file.Split('/') is ["runtimes", _, "lib", var framework, ..]
                                                                       ? NuGetFramework.ParseFolder(framework)
                                                                       : NuGetFramework.UnsupportedFramework))
                                .Where(framework => !framework.IsUnsupported)
                                .Distinct()
                                .ToArray();
        if (frameworks.Length == 0)
        {
            // Meta-packages may contribute only dependencies for a framework.
            frameworks = dependencies.Select(group => group.TargetFramework).Distinct().ToArray();
        }

        return new PackageContents(
            assemblies.GroupBy(a => a.Name, StringComparer.OrdinalIgnoreCase)
                      .ToDictionary(g => g.Key, g => g.Select(a => a.Version).Distinct().ToArray(), StringComparer.OrdinalIgnoreCase),
            dependencies.SelectMany(g => g.Packages).ToArray(),
            frameworks);
    }

    private static async Task<PackageRelease[]> LoadVersions(string package)
    {
        var metadata = await NuGetPackageHelper.GetPackageMetadatas(package);
        return metadata.Where(p => p.Identity.HasVersion)
                       .DistinctBy(p => p.Identity.Version)
                       .OrderBy(p => p.Identity.Version)
                       .Select(p => new PackageRelease(
                           p.Identity.Version,
                           p.DependencySets.Select(group => group.TargetFramework).Where(framework => !framework.IsUnsupported).ToArray()))
                       .ToArray();
    }

    private sealed record PackageRelease(NuGetVersion Version, NuGetFramework[] DependencyFrameworks);

    private sealed record PackageContents(Dictionary<string, Version[]> Assemblies, PackageDependency[] Dependencies, NuGetFramework[] Frameworks);
}
