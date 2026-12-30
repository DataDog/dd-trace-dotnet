// <copyright file="UninstrumentedAssemblyMonitor.cs" company="Datadog">
// Unless explicitly stated otherwise all files in this repository are licensed under the Apache 2 License.
// This product includes software developed at Datadog (https://www.datadoghq.com/). Copyright 2017 Datadog, Inc.
// </copyright>

#nullable enable

using System;
using System.Collections.Generic;
using System.IO;
using System.Reflection;
using System.Threading;
using Datadog.Trace.Logging;
using Datadog.Trace.SourceGenerators;
using Datadog.Trace.Telemetry;
using Datadog.Trace.Util;

namespace Datadog.Trace.Ci.Coverage;

/// <summary>
/// Watches the test process for assemblies that the coverage collector couldn't rewrite, as recorded by the
/// <see cref="CoverageRewriteMarker"/> of their folder. Their code runs without coverage probes, and it can only run
/// once they are loaded, so a test that ends before the first of them loads reports complete coverage, while the
/// coverage of any later test may miss files it executed.
/// Assemblies are matched to a marker through their folder, so an assembly without a location, such as one loaded from a
/// byte array, isn't checked.
/// </summary>
internal sealed class UninstrumentedAssemblyMonitor
{
    private static readonly IDatadogLogger Log = DatadogLogging.GetLoggerFor(typeof(UninstrumentedAssemblyMonitor));

    private readonly Dictionary<string, CoverageRewriteMarker?> _markersByDirectory = new(FilePathComparison.Comparer);
    private readonly object _startLock = new();
    private readonly Func<Assembly[]> _getLoadedAssemblies;
    private bool _started;
    private int _detected;

    public UninstrumentedAssemblyMonitor()
        : this(static () => AppDomain.CurrentDomain.GetAssemblies())
    {
    }

    [TestingAndPrivateOnly]
    internal UninstrumentedAssemblyMonitor(Func<Assembly[]> getLoadedAssemblies)
    {
        _getLoadedAssemblies = getLoadedAssemblies;
    }

    /// <summary>
    /// Gets the monitor of the current process.
    /// </summary>
    public static UninstrumentedAssemblyMonitor Instance { get; } = new();

    /// <summary>
    /// Gets a value indicating whether the process loaded an assembly that the coverage collector couldn't rewrite.
    /// </summary>
    public bool HasLoadedUninstrumentedAssembly => Volatile.Read(ref _detected) != 0;

    /// <summary>
    /// Starts watching assembly loads, and checks the assemblies the process already loaded. Calls after the first do nothing.
    /// Calls made while the first one checks the loaded assemblies wait for it, so no caller can use a coverage handler before
    /// an uninstrumented assembly that was already loaded is detected.
    /// </summary>
    public void EnsureStarted()
    {
        if (Volatile.Read(ref _started))
        {
            return;
        }

        lock (_startLock)
        {
            if (_started)
            {
                return;
            }

            try
            {
                // Subscribe before listing the loaded assemblies, so an assembly loaded in between isn't missed.
                AppDomain.CurrentDomain.AssemblyLoad += OnAssemblyLoad;
                foreach (var assembly in _getLoadedAssemblies())
                {
                    CheckAssembly(assembly);
                }
            }
            catch (Exception ex)
            {
                Log.Error(ex, "Error watching for assemblies without coverage probes.");
            }
            finally
            {
                Volatile.Write(ref _started, true);
            }
        }
    }

    /// <summary>
    /// Gets the file path of a <c>file://</c> code base. .NET Framework doesn't escape <see cref="Assembly.CodeBase"/>, so
    /// parsing it as a <see cref="Uri"/> would read a <c>#</c> in the path as a fragment and a <c>%</c> as an escape.
    /// </summary>
    /// <param name="codeBase">The code base of an assembly.</param>
    /// <returns>The file path, or null if the code base isn't a file.</returns>
    internal static string? GetPathFromCodeBase(string? codeBase)
    {
        const string fileScheme = "file://";
        if (codeBase is null || !codeBase.StartsWith(fileScheme, StringComparison.OrdinalIgnoreCase))
        {
            return null;
        }

        var path = codeBase.Substring(fileScheme.Length);
        if (path.Length == 0 || path[0] != '/')
        {
            // file://server/share/a.dll is a UNC path.
            return "//" + path;
        }

        // file:///C:/dir/a.dll is a local path with a drive letter.
        return path.Length > 2 && path[2] == ':' ? path.Substring(1) : path;
    }

    /// <summary>
    /// Records an assembly load, and reports whether the assembly is one the coverage collector couldn't rewrite.
    /// </summary>
    /// <param name="assemblyPath">The path of the assembly file.</param>
    /// <returns>True if the collector didn't rewrite the assembly.</returns>
    internal bool CheckAssemblyPath(string assemblyPath)
    {
        if (Path.GetDirectoryName(assemblyPath) is not { Length: > 0 } directory ||
            GetMarker(directory) is not { } marker ||
            !marker.IsUninstrumented(Path.GetFileName(assemblyPath)))
        {
            return false;
        }

        if (Interlocked.Exchange(ref _detected, 1) == 0)
        {
            AppDomain.CurrentDomain.AssemblyLoad -= OnAssemblyLoad;
            TelemetryFactory.Metrics.RecordCountCIVisibilityCodeCoverageErrors();
            if (marker.IsComplete)
            {
                Log.Warning(
                    "The coverage collector couldn't add coverage probes to {AssemblyPath}, which is now loaded. Tests that end from now on report no per-test coverage, so test impact analysis doesn't rely on coverage that may miss files they executed.",
                    assemblyPath);
            }
            else
            {
                Log.Warning(
                    "The coverage collector didn't finish rewriting the assemblies in {Directory}, because it stopped midway or another test run is still rewriting them, or its marker couldn't be read. {AssemblyPath}, which is now loaded, may have no coverage probes. Tests that end from now on report no per-test coverage, so test impact analysis doesn't rely on coverage that may miss files they executed.",
                    directory,
                    assemblyPath);
            }
        }

        return true;
    }

    private void OnAssemblyLoad(object? sender, AssemblyLoadEventArgs args) => CheckAssembly(args.LoadedAssembly);

    private void CheckAssembly(Assembly assembly)
    {
        if (HasLoadedUninstrumentedAssembly || assembly.IsDynamic)
        {
            return;
        }

        try
        {
            if (!StringUtil.IsNullOrEmpty(assembly.Location) && CheckAssemblyPath(assembly.Location))
            {
                return;
            }

#if NETFRAMEWORK
            // With shadow copying, Location is the copy in the shadow cache, and only CodeBase keeps the original folder,
            // which has the marker.
            if (AppDomain.CurrentDomain.ShadowCopyFiles && GetPathFromCodeBase(assembly.CodeBase) is { } originalPath)
            {
                CheckAssemblyPath(Path.GetFullPath(originalPath));
            }
#endif
        }
        catch (Exception ex)
        {
            Log.Error(ex, "Error checking whether an assembly has coverage probes.");
        }
    }

    private CoverageRewriteMarker? GetMarker(string directory)
    {
        lock (_markersByDirectory)
        {
            if (_markersByDirectory.TryGetValue(directory, out var cachedMarker))
            {
                return cachedMarker;
            }
        }

        var marker = CoverageRewriteMarker.Read(directory);
        lock (_markersByDirectory)
        {
            _markersByDirectory[directory] = marker;
        }

        return marker;
    }
}
