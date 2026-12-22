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
using Datadog.Trace.Ci.Coverage;
using Datadog.Trace.Ci.Coverage.Exceptions;
using Datadog.Trace.Ci.Coverage.Util;
using Datadog.Trace.ClrProfiler;
using Datadog.Trace.SourceGenerators;
using Datadog.Trace.Util;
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
    /// Waits before the second and later rounds of the final pass, which retries the assemblies that failed with an
    /// <see cref="IOException"/>. Each wait applies once per round, whatever the number of assemblies left.
    /// </summary>
    private static readonly TimeSpan[] RetryRoundDelays = [TimeSpan.FromSeconds(1), TimeSpan.FromSeconds(2)];

    /// <summary>
    /// Rewrites every assembly with symbols in the folder, copies <c>Datadog.Trace.dll</c> next to them and adds it to the <c>deps.json</c> files.
    /// Assemblies that were already rewritten are left as they are.
    /// </summary>
    /// <param name="folder">Folder with the assemblies.</param>
    /// <param name="searchOption">Whether subfolders are processed too.</param>
    /// <param name="settings">Coverage settings.</param>
    /// <param name="logger">Logger, or null.</param>
    /// <param name="uninstrumentedAssemblies">The number of assemblies that couldn't be rewritten because of an error.</param>
    /// <returns>The number of assemblies processed.</returns>
    public static int ProcessFolder(string folder, SearchOption searchOption, CoverageSettings settings, ICollectorLogger? logger, out int uninstrumentedAssemblies)
        => ProcessFolder(folder, searchOption, logger, file => RewriteAssembly(file, settings, logger), new CoverageTimer(), out uninstrumentedAssemblies);

    /// <summary>
    /// Rewrites the assemblies of the folder with <paramref name="rewriteAssembly"/>, which returns whether it copied
    /// <c>Datadog.Trace.dll</c> next to the assembly, and waits between retry rounds with <paramref name="timer"/>.
    /// </summary>
    [TestingAndPrivateOnly]
    internal static int ProcessFolder(string folder, SearchOption searchOption, ICollectorLogger? logger, Func<string, bool> rewriteAssembly, ICoverageTimer timer, out int uninstrumentedAssemblies)
    {
        var processedDirectories = new HashSet<string>();
        var numAssemblies = 0;
        var toRetry = new ConcurrentDictionary<string, List<Exception>>(StringComparer.Ordinal);
        var uninstrumented = new ConcurrentBag<string>();
        var tracerAssemblyName = typeof(Tracer).Assembly.GetName().Name;
        var assemblies = Directory.EnumerateFiles(folder, "*.*", searchOption).Where(file => IsAssemblyWithSymbols(file, tracerAssemblyName)).ToList();

        // The test process reads this marker to know which assemblies of each folder have no coverage probes. Writing it
        // before the rewrite means that if the collector stops midway, the marker still says the folder can't be trusted.
        var assemblyDirectories = assemblies.Select(file => Path.GetDirectoryName(file)!).Distinct(FilePathComparison.Comparer).ToList();
        foreach (var directory in assemblyDirectories)
        {
            TryWriteMarker(directory, logger, () => CoverageRewriteMarker.WriteStarted(directory));
        }

        // Bounding the parallelism keeps the thread pool from adding workers while the current ones wait on a locked
        // file, which would only add contention.
        Parallel.ForEach(
            assemblies,
            new ParallelOptions { MaxDegreeOfParallelism = Environment.ProcessorCount },
            file =>
            {
                if (TryRewrite(file) is { } ioException)
                {
                    logger?.Debug($"Rewriting {file} again after the other assemblies of the folder.");
                    toRetry[file] = [ioException];
                }
            });

        // No other rewrite runs in this process from here on, so the path locks can't make an assembly wait. What remains
        // are IOExceptions from outside the collector, such as another process using the file. Each round retries every
        // assembly left once, and the waits go between rounds, so they don't add up with the number of failing assemblies.
        var pending = toRetry.OrderBy(entry => entry.Key, StringComparer.Ordinal).ToList();
        for (var round = 0; pending.Count > 0; round++)
        {
            if (round > 0)
            {
                timer.Sleep(RetryRoundDelays[round - 1]);
            }

            var stillFailing = new List<KeyValuePair<string, List<Exception>>>();
            foreach (var entry in pending)
            {
                if (TryRewrite(entry.Key) is not { } ioException)
                {
                    logger?.Debug($"Retried {entry.Key} after the other assemblies of the folder.");
                    continue;
                }

                var ioExceptions = entry.Value;
                ioExceptions.Add(ioException);
                if (round < RetryRoundDelays.Length)
                {
                    stillFailing.Add(entry);
                }
                else
                {
                    logger?.Error(new AggregateException(ioExceptions), $"Couldn't rewrite {entry.Key} for code coverage after {ioExceptions.Count.ToString(CultureInfo.InvariantCulture)} attempts.");
                    uninstrumented.Add(entry.Key);
                }
            }

            pending = stillFailing;
        }

        var uninstrumentedByDirectory = uninstrumented.ToLookup(file => Path.GetDirectoryName(file)!, FilePathComparison.Comparer);
        foreach (var directory in assemblyDirectories)
        {
            var uninstrumentedFiles = uninstrumentedByDirectory[directory].Select(Path.GetFileName).ToList();
            TryWriteMarker(directory, logger, () => CoverageRewriteMarker.WriteCompleted(directory, uninstrumentedFiles));
        }

        uninstrumentedAssemblies = uninstrumented.Count;
        if (uninstrumentedAssemblies > 0)
        {
            logger?.Warning($"{uninstrumentedAssemblies.ToString(CultureInfo.InvariantCulture)} assemblies in folder {folder} couldn't be rewritten for code coverage. Tests that load them report no per-test coverage, so test impact analysis doesn't rely on coverage that may miss files they executed.");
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

        // Rewrites the assembly once. Returns the IOException of a failed attempt, which another attempt may fix; the assembly
        // is done otherwise, either rewritten, skipped, or failed with an error that another attempt wouldn't fix, which is
        // logged and recorded as uninstrumented.
        IOException? TryRewrite(string file)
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
                return null;
            }
            catch (PdbNotFoundException)
            {
                // If the PDB file was not found, we skip the assembly without throwing error.
                logger?.Debug($"{nameof(PdbNotFoundException)} processing file: {file}");
                return null;
            }
            catch (BadImageFormatException)
            {
                // If the Assembly has not the correct format (eg. native dll / exe)
                // We skip processing the assembly.
                logger?.Debug($"{nameof(BadImageFormatException)} processing file: {file}");
                return null;
            }
            catch (IOException ioException)
            {
                // Retried for cases like a path lock that timed out or
                // `The process cannot access the file 'file path' because it is being used by another process`.
                return ioException;
            }
            catch (Exception ex)
            {
                logger?.Error(ex);
                uninstrumented.Add(file);
                return null;
            }
        }
    }

    private static bool IsAssemblyWithSymbols(string file, string? tracerAssemblyName)
    {
        var fileWithoutExtension = Path.GetFileNameWithoutExtension(file);
        // Skip the Datadog.Trace assembly
        if (tracerAssemblyName == fileWithoutExtension || !HasAssemblyExtension(file))
        {
            return false;
        }

        var path = Path.GetDirectoryName(file)!;
        return File.Exists(Path.Combine(path, fileWithoutExtension + ".pdb")) || File.Exists(Path.Combine(path, fileWithoutExtension + ".PDB"));
    }

    private static bool RewriteAssembly(string file, CoverageSettings settings, ICollectorLogger? logger)
    {
        var asmProcessor = new AssemblyProcessor(file, settings, logger);
        asmProcessor.Process();
        return asmProcessor.HasTracerAssemblyCopied;
    }

    private static void TryWriteMarker(string directory, ICollectorLogger? logger, Action writeMarker)
    {
        try
        {
            writeMarker();
        }
        catch (Exception ex)
        {
            // Without an up-to-date marker, the test process can't tell which assemblies of the folder have no probes.
            logger?.Error(ex, $"Error writing the coverage rewrite marker in folder: {directory}");
        }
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
