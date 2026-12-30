// <copyright file="CoverageAssemblyResolver.cs" company="Datadog">
// Unless explicitly stated otherwise all files in this repository are licensed under the Apache 2 License.
// This product includes software developed at Datadog (https://www.datadoghq.com/). Copyright 2017 Datadog, Inc.
// </copyright>

using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection;
using Datadog.Trace.Ci.Coverage;
using Datadog.Trace.Util;
using Mono.Cecil;

namespace Datadog.Trace.Coverage.Collector;

/// <summary>
/// Resolves coverage rewrite dependencies without keeping file handles open on resolved assemblies.
/// </summary>
internal sealed class CoverageAssemblyResolver : BaseAssemblyResolver
{
    private static readonly Assembly TracerAssembly = typeof(CoverageReporter).Assembly;
    private static readonly string[] ManagedAssemblyExtensions = [".exe", ".dll"];
    private static readonly string[] WindowsRuntimeAssemblyExtensions = [".winmd", ".dll"];
    private readonly Dictionary<string, AssemblyDefinition> _cache = new(StringComparer.Ordinal);
    private readonly ICollectorLogger _logger;
    private readonly string _assemblyFilePath;
    private readonly string _preferredSearchDirectory;
    private readonly string? _sharedFrameworkRoot;
    private string _tracerAssemblyLocation;
    private bool _disposed;

    /// <summary>
    /// Initializes a new instance of the <see cref="CoverageAssemblyResolver"/> class.
    /// </summary>
    /// <param name="logger">Logger used to report resolution failures.</param>
    /// <param name="assemblyFilePath">The target assembly currently being rewritten.</param>
    public CoverageAssemblyResolver(ICollectorLogger logger, string assemblyFilePath)
        : this(logger, assemblyFilePath, sharedFrameworkRoot: null)
    {
    }

    internal CoverageAssemblyResolver(ICollectorLogger logger, string assemblyFilePath, string? sharedFrameworkRoot)
    {
        _logger = logger;
        _assemblyFilePath = assemblyFilePath;
        _preferredSearchDirectory = Path.GetDirectoryName(assemblyFilePath) ?? string.Empty;
        _sharedFrameworkRoot = sharedFrameworkRoot;
        _tracerAssemblyLocation = string.Empty;
    }

    /// <inheritdoc />
    public override AssemblyDefinition Resolve(AssemblyNameReference name)
        => Resolve(name, new ReaderParameters());

    /// <inheritdoc />
    public override AssemblyDefinition Resolve(AssemblyNameReference name, ReaderParameters parameters)
    {
        if (name is null)
        {
            throw new ArgumentNullException(nameof(name));
        }

        ThrowIfDisposed();
        if (_cache.TryGetValue(name.FullName, out var cachedAssembly))
        {
            return cachedAssembly;
        }

        try
        {
            return ResolveAndCache(name);
        }
        catch (IOException ex)
        {
            // CoverageFolderProcessor retries the target after an IOException, such as a path lock that timed out, and
            // logs the error only if every attempt fails.
            _logger.Debug($"{nameof(CoverageAssemblyResolver)} couldn't read dependency '{name.FullName}' while processing target assembly '{_assemblyFilePath}': {ex.Message}");
            throw;
        }
        catch (Exception ex)
        {
            _logger.Error(ex, $"{nameof(CoverageAssemblyResolver)} failed to resolve dependency '{name.FullName}' while processing target assembly '{_assemblyFilePath}'.");
            throw;
        }
    }

    /// <summary>
    /// Sets the Datadog.Trace assembly path that should be preferred for later resolutions.
    /// </summary>
    /// <param name="assemblyLocation">The copied Datadog.Trace assembly path.</param>
    public void SetTracerAssemblyLocation(string assemblyLocation)
    {
        ThrowIfDisposed();
        assemblyLocation ??= string.Empty;
        if (string.Equals(_tracerAssemblyLocation, assemblyLocation, FilePathComparison.Comparison))
        {
            return;
        }

        InvalidateTracerCache();
        _tracerAssemblyLocation = assemblyLocation;
    }

    /// <inheritdoc />
    protected override void Dispose(bool disposing)
    {
        if (!_disposed && disposing)
        {
            foreach (var assembly in _cache.Values.Distinct())
            {
                assembly.Dispose();
            }

            _cache.Clear();
        }

        _disposed = true;
        base.Dispose(disposing);
    }

    private static bool AssemblyNamesMatch(AssemblyNameReference requestedName, AssemblyNameDefinition candidateName)
        => string.Equals(requestedName.Name, candidateName.Name, StringComparison.OrdinalIgnoreCase) &&
           requestedName.Version == candidateName.Version &&
           string.Equals(requestedName.Culture ?? string.Empty, candidateName.Culture ?? string.Empty, StringComparison.OrdinalIgnoreCase) &&
           (requestedName.PublicKeyToken ?? []).SequenceEqual(candidateName.PublicKeyToken ?? []);

    private static IEnumerable<string> GetDirectoryCandidatePaths(AssemblyNameReference name, IEnumerable<string> directories)
    {
        var extensions = name.IsWindowsRuntime ? WindowsRuntimeAssemblyExtensions : ManagedAssemblyExtensions;
        foreach (var directory in directories)
        {
            foreach (var extension in extensions)
            {
                yield return Path.Combine(directory, name.Name + extension);
            }
        }
    }

    private AssemblyDefinition ResolveAndCache(AssemblyNameReference name)
    {
        var tracerAssemblyName = TracerAssembly.GetName();
        if (IsTracerAssembly(name, tracerAssemblyName) && !string.IsNullOrEmpty(_tracerAssemblyLocation))
        {
            return ReadAndCache(name.FullName, _tracerAssemblyLocation);
        }

        var assemblyFromSearchDirectory = ResolveFromSearchDirectories(name);
        if (assemblyFromSearchDirectory is not null)
        {
            return assemblyFromSearchDirectory;
        }

        var sharedFrameworkDirectories = SharedFrameworkLocator.GetDirectories(_preferredSearchDirectory, _sharedFrameworkRoot);
        var assemblyFromSharedFramework = ResolveFromDirectories(name, sharedFrameworkDirectories, requireMatchingIdentity: true);
        if (assemblyFromSharedFramework is not null)
        {
            return assemblyFromSharedFramework;
        }

        // Different manifests can provide distinct versions. Copies of the same package in multiple probing roots can still unify a reference.
        string[] packageAssemblyPaths = name.IsWindowsRuntime ? [] : PackageAssemblyLocator.GetCandidatePaths(_preferredSearchDirectory, name.Name, _logger);
        var assemblyFromPackages = ResolveFromFiles(name, packageAssemblyPaths, requireMatchingIdentity: packageAssemblyPaths.Length > 1, allowUnambiguousFallback: true);
        if (assemblyFromPackages is not null)
        {
            return assemblyFromPackages;
        }

        if (IsTracerAssembly(name, tracerAssemblyName))
        {
            return ReadAndCache(name.FullName, TracerAssembly.Location);
        }

        if (name.Name == "mscorlib")
        {
            var mscorlibPath = Path.Combine(GetMscorlibBasePath(name.Version), "mscorlib.dll");
            if (File.Exists(mscorlibPath))
            {
                return ReadAndCache(name.FullName, mscorlibPath);
            }
        }

        var assembly = ResolveWithoutDirectoryFallback(name);
        return CacheAssembly(name.FullName, assembly);
    }

    private AssemblyDefinition? ResolveFromSearchDirectories(AssemblyNameReference name)
        => ResolveFromDirectories(name, GetSearchDirectoryCandidates(), requireMatchingIdentity: false);

    private AssemblyDefinition? ResolveFromDirectories(AssemblyNameReference name, IEnumerable<string> directories, bool requireMatchingIdentity)
        => ResolveFromFiles(name, GetDirectoryCandidatePaths(name, directories), requireMatchingIdentity);

    private AssemblyDefinition? ResolveFromFiles(AssemblyNameReference name, IEnumerable<string> paths, bool requireMatchingIdentity, bool allowUnambiguousFallback = false)
    {
        string? fallbackIdentity = null;
        string? fallbackPath = null;
        foreach (var path in paths)
        {
            _logger.Debug($"Looking for: {path}");
            if (!CoverageAssemblyPathLock.FileExists(path))
            {
                continue;
            }

            try
            {
                var assembly = ReadAssembly(path);
                if (requireMatchingIdentity && !AssemblyNamesMatch(name, assembly.Name))
                {
                    if (allowUnambiguousFallback)
                    {
                        if (fallbackIdentity is null)
                        {
                            fallbackIdentity = assembly.Name.FullName;
                            fallbackPath = path;
                        }
                        else if (!string.Equals(fallbackIdentity, assembly.Name.FullName, StringComparison.OrdinalIgnoreCase))
                        {
                            fallbackPath = null;
                        }
                    }

                    assembly.Dispose();
                    continue;
                }

                return CacheAssembly(name.FullName, assembly);
            }
            catch (BadImageFormatException)
            {
                continue;
            }
            catch (UnauthorizedAccessException)
            {
                // Like a missing file, a candidate the collector can't read doesn't stop probing the next ones.
                _logger.Debug($"Skipping unreadable assembly: {path}");
                continue;
            }
        }

        return fallbackPath is null ? null : ReadAndCache(name.FullName, fallbackPath);
    }

    private IEnumerable<string> GetSearchDirectoryCandidates()
    {
        if (!string.IsNullOrEmpty(_preferredSearchDirectory))
        {
            yield return _preferredSearchDirectory;
        }

        foreach (var directory in GetSearchDirectories())
        {
            if (!string.Equals(directory, _preferredSearchDirectory, FilePathComparison.Comparison))
            {
                yield return directory;
            }
        }
    }

    private AssemblyDefinition ReadAndCache(string requestedFullName, string assemblyPath)
        => CacheAssembly(requestedFullName, ReadAssembly(assemblyPath));

    private AssemblyDefinition ReadAssembly(string assemblyPath)
    {
        using var assemblyLock = CoverageAssemblyPathLock.EnterRead(assemblyPath);
        return AssemblyDefinition.ReadAssembly(assemblyPath, CreateDependencyReaderParameters());
    }

    private AssemblyDefinition CacheAssembly(string requestedFullName, AssemblyDefinition assembly)
    {
        _cache[requestedFullName] = assembly;
        _cache[assembly.Name.FullName] = assembly;
        return assembly;
    }

    private AssemblyDefinition ResolveWithoutDirectoryFallback(AssemblyNameReference name)
    {
        // Directory probing is handled by ResolveFromSearchDirectories so every output-folder read
        // goes through CoverageAssemblyPathLock. The base resolver is only used for platform/TPA
        // fallback paths that are not rewritten by the coverage collector.
        var searchDirectories = GetSearchDirectories();
        foreach (var directory in searchDirectories)
        {
            RemoveSearchDirectory(directory);
        }

        try
        {
            return base.Resolve(name, CreateDependencyReaderParameters());
        }
        finally
        {
            foreach (var directory in searchDirectories)
            {
                AddSearchDirectory(directory);
            }
        }
    }

    private ReaderParameters CreateDependencyReaderParameters()
        => new()
        {
            InMemory = true,
            AssemblyResolver = this
        };

    private void InvalidateTracerCache()
    {
        var tracerAssemblyName = TracerAssembly.GetName();
        HashSet<AssemblyDefinition>? assembliesToDispose = null;
        List<string>? cacheKeysToRemove = null;
        foreach (var entry in _cache)
        {
            if (IsTracerAssembly(entry.Value.Name, tracerAssemblyName))
            {
                cacheKeysToRemove ??= [];
                cacheKeysToRemove.Add(entry.Key);
                assembliesToDispose ??= [];
                assembliesToDispose.Add(entry.Value);
            }
        }

        if (cacheKeysToRemove?.Count > 0)
        {
            foreach (var entryKey in cacheKeysToRemove)
            {
                _cache.Remove(entryKey);
            }

            foreach (var assembly in assembliesToDispose!)
            {
                assembly.Dispose();
            }
        }
    }

    private bool IsTracerAssembly(AssemblyNameReference name, AssemblyName tracerAssemblyName)
        => name.Name == tracerAssemblyName.Name && name.Version == tracerAssemblyName.Version;

    private string GetMscorlibBasePath(Version version)
    {
        string? GetSubFolderForVersion()
            => version.Major switch
            {
                1 when version.MajorRevision == 3300 => "v1.0.3705",
                1 => "v1.1.4322",
                2 => "v2.0.50727",
                4 => "v4.0.30319",
                _ => throw new NotSupportedException("Version not supported: " + version),
            };

        var rootPath = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.Windows), "Microsoft.NET");
        string[] frameworkPaths =
        [
            Path.Combine(rootPath, "Framework"),
            Path.Combine(rootPath, "Framework64")
        ];

        var folder = GetSubFolderForVersion();

        if (folder != null)
        {
            foreach (var path in frameworkPaths)
            {
                var basePath = Path.Combine(path, folder);
                if (Directory.Exists(basePath))
                {
                    return basePath;
                }
            }
        }

        throw new NotSupportedException("Version not supported: " + version);
    }

    private void ThrowIfDisposed()
    {
        if (_disposed)
        {
            throw new ObjectDisposedException(nameof(CoverageAssemblyResolver));
        }
    }
}
