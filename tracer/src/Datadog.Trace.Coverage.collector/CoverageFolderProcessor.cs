// <copyright file="CoverageFolderProcessor.cs" company="Datadog">
// Unless explicitly stated otherwise all files in this repository are licensed under the Apache 2 License.
// This product includes software developed at Datadog (https://www.datadoghq.com/). Copyright 2017 Datadog, Inc.
// </copyright>

using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Datadog.Trace.Ci.Coverage.Exceptions;
using Datadog.Trace.ClrProfiler;
using Datadog.Trace.SourceGenerators;
using Datadog.Trace.Vendors.Newtonsoft.Json;
using Datadog.Trace.Vendors.Newtonsoft.Json.Linq;
using Formatting = Datadog.Trace.Vendors.Newtonsoft.Json.Formatting;

namespace Datadog.Trace.Coverage.Collector;

/// <summary>
/// Rewrites the assemblies of a folder for per-test code coverage.
/// </summary>
internal static class CoverageFolderProcessor
{
    /// <summary>
    /// Waits between the attempts of an assembly that fails with an <see cref="IOException"/> while the folder is rewritten in parallel.
    /// </summary>
    private static readonly TimeSpan[] ParallelRetryDelays = [TimeSpan.FromSeconds(1), TimeSpan.FromSeconds(1)];

    /// <summary>
    /// Waits between the attempts of the final pass, which rewrites the assemblies that ran out of parallel attempts one at a time.
    /// </summary>
    private static readonly TimeSpan[] SequentialRetryDelays = [TimeSpan.FromSeconds(1), TimeSpan.FromSeconds(2)];

    /// <summary>
    /// Rewrites every assembly with symbols in the folder, copies <c>Datadog.Trace.dll</c> next to them and adds it to the <c>deps.json</c> files.
    /// Assemblies that were already rewritten are left as they are.
    /// </summary>
    /// <param name="folder">Folder with the assemblies.</param>
    /// <param name="searchOption">Whether subfolders are processed too.</param>
    /// <param name="settings">Coverage settings.</param>
    /// <param name="logger">Logger, or null.</param>
    /// <returns>The number of assemblies processed.</returns>
    public static int ProcessFolder(string folder, SearchOption searchOption, CoverageSettings settings, ICollectorLogger? logger)
        => ProcessFolder(folder, searchOption, logger, file => RewriteAssembly(file, settings, logger), Thread.Sleep);

    /// <summary>
    /// Rewrites the assemblies of the folder with <paramref name="rewriteAssembly"/>, which returns whether it copied
    /// <c>Datadog.Trace.dll</c> next to the assembly.
    /// </summary>
    [TestingAndPrivateOnly]
    internal static int ProcessFolder(string folder, SearchOption searchOption, ICollectorLogger? logger, Func<string, bool> rewriteAssembly, Action<TimeSpan> wait)
    {
        var processedDirectories = new HashSet<string>();
        var numAssemblies = 0;
        var outOfAttempts = new ConcurrentDictionary<string, List<Exception>>(StringComparer.Ordinal);
        var tracerAssemblyName = typeof(Tracer).Assembly.GetName().Name;

        // Bounding the parallelism keeps the thread pool from adding workers while the current ones wait on a locked
        // file, which would only add contention.
        Parallel.ForEach(
            Directory.EnumerateFiles(folder, "*.*", searchOption),
            new ParallelOptions { MaxDegreeOfParallelism = Environment.ProcessorCount },
            file =>
            {
                var path = Path.GetDirectoryName(file)!;
                var fileWithoutExtension = Path.GetFileNameWithoutExtension(file);
                // Skip the Datadog.Trace assembly
                if (tracerAssemblyName == fileWithoutExtension)
                {
                    return;
                }

                if (HasAssemblyExtension(file))
                {
                    if (File.Exists(Path.Combine(path, fileWithoutExtension + ".pdb")) || File.Exists(Path.Combine(path, fileWithoutExtension + ".PDB")))
                    {
                        List<Exception>? ioExceptions = null;
                        if (!TryRewrite(file, ParallelRetryDelays, ref ioExceptions))
                        {
                            logger?.Debug($"Rewriting {file} again after the other assemblies of the folder.");
                            outOfAttempts[file] = ioExceptions!;
                        }
                    }
                }
            });

        // No other rewrite runs in this process during this pass, so the path locks can't make an assembly wait. What
        // remains are IOExceptions from outside the collector, such as another process using the file.
        foreach (var entry in outOfAttempts.OrderBy(entry => entry.Key, StringComparer.Ordinal))
        {
            var ioExceptions = entry.Value;
            if (TryRewrite(entry.Key, SequentialRetryDelays, ref ioExceptions))
            {
                logger?.Debug($"Retried {entry.Key} after the other assemblies of the folder.");
            }
            else
            {
                logger?.Error(new AggregateException(ioExceptions!), $"Couldn't rewrite {entry.Key} for code coverage after {ioExceptions!.Count.ToString(CultureInfo.InvariantCulture)} attempts.");
            }
        }

        // Add Datadog.Trace dependency to the deps.json
        if (processedDirectories.Count > 0)
        {
            foreach (var directory in processedDirectories)
            {
                var version = typeof(Instrumentation).Assembly.GetName().Version?.ToString();
                foreach (var depsJsonPath in Directory.EnumerateFiles(directory, "*.deps.json", SearchOption.TopDirectoryOnly))
                {
                    if (AssemblyProcessor.IsIgnoredAssemblyDependencyManifest(Path.GetFileName(depsJsonPath)))
                    {
                        logger?.Debug($"Skipping dependency manifest for ignored assembly: {depsJsonPath}");
                        continue;
                    }

                    try
                    {
                        var json = JObject.Parse(File.ReadAllText(depsJsonPath));

                        var propertyName = $"Datadog.Trace/{version}";
                        var isDirty = false;

                        if (json["libraries"] is JObject libraries)
                        {
                            if (!libraries.ContainsKey(propertyName))
                            {
                                libraries.Add(propertyName, JObject.FromObject(new { type = "reference", serviceable = false, sha512 = string.Empty }));
                                isDirty = true;
                            }
                        }

                        var targetProperties = json["targets"] is JObject targets
                                                   ? targets.Properties()
                                                   : Array.Empty<JProperty>();
                        foreach (var targetProperty in targetProperties)
                        {
                            var target = (JObject)targetProperty.Value;
                            if (!target.ContainsKey(propertyName))
                            {
                                target.Add(
                                    propertyName,
                                    new JObject(
                                        new JProperty(
                                            "runtime",
                                            new JObject(
                                                new JProperty(
                                                    "Datadog.Trace.dll",
                                                    new JObject(
                                                        new JProperty("assemblyVersion", version),
                                                        new JProperty("fileVersion", version)))))));
                                isDirty = true;
                            }
                        }

                        if (isDirty)
                        {
                            using var stream = File.CreateText(depsJsonPath);
                            using var writer = new JsonTextWriter(stream) { Formatting = Formatting.Indented };
                            json.WriteTo(writer);
                        }

                        logger?.Debug($"Done: {depsJsonPath} [Modified:{isDirty}]");
                    }
                    catch (Exception ex)
                    {
                        logger?.Error(ex, $"Error processing file: {depsJsonPath}");
                    }
                }
            }
        }

        return numAssemblies;

        // Returns false when the last attempt failed with an IOException; the assembly is done otherwise, either rewritten,
        // skipped, or failed with an error that another attempt wouldn't fix, which is logged.
        bool TryRewrite(string file, TimeSpan[] retryDelays, ref List<Exception>? ioExceptions)
        {
            for (var attempt = 0; ; attempt++)
            {
                try
                {
                    if (rewriteAssembly(file))
                    {
                        lock (processedDirectories)
                        {
                            processedDirectories.Add(Path.GetDirectoryName(file) ?? string.Empty);
                        }
                    }

                    Interlocked.Increment(ref numAssemblies);
                    return true;
                }
                catch (PdbNotFoundException)
                {
                    // If the PDB file was not found, we skip the assembly without throwing error.
                    logger?.Debug($"{nameof(PdbNotFoundException)} processing file: {file}");
                    return true;
                }
                catch (BadImageFormatException)
                {
                    // If the Assembly has not the correct format (eg. native dll / exe)
                    // We skip processing the assembly.
                    logger?.Debug($"{nameof(BadImageFormatException)} processing file: {file}");
                    return true;
                }
                catch (IOException ioException)
                {
                    // We do retries if we have an IOException, for cases like a path lock that timed out or
                    // `The process cannot access the file 'file path' because it is being used by another process`.
                    (ioExceptions ??= []).Add(ioException);
                    if (attempt >= retryDelays.Length)
                    {
                        return false;
                    }

                    wait(retryDelays[attempt]);
                }
                catch (Exception ex)
                {
                    logger?.Error(ex);
                    return true;
                }
            }
        }
    }

    private static bool RewriteAssembly(string file, CoverageSettings settings, ICollectorLogger? logger)
    {
        var asmProcessor = new AssemblyProcessor(file, settings, logger);
        asmProcessor.Process();
        return asmProcessor.HasTracerAssemblyCopied;
    }

    [TestingAndPrivateOnly]
    internal static bool HasAssemblyExtension(string filePath)
    {
        if (Path.GetDirectoryName(filePath) is { } directory &&
            Path.GetFileName(directory).StartsWith(AssemblyProcessor.StagingDirectoryPrefix, StringComparison.Ordinal))
        {
            return false;
        }

        var extension = Path.GetExtension(filePath);
        return extension is "" ||
               string.Equals(extension, ".dll", StringComparison.OrdinalIgnoreCase) ||
               string.Equals(extension, ".exe", StringComparison.OrdinalIgnoreCase);
    }
}
