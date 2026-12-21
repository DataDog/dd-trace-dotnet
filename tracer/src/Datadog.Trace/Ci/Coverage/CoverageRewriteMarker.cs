// <copyright file="CoverageRewriteMarker.cs" company="Datadog">
// Unless explicitly stated otherwise all files in this repository are licensed under the Apache 2 License.
// This product includes software developed at Datadog (https://www.datadoghq.com/). Copyright 2017 Datadog, Inc.
// </copyright>

#nullable enable

using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using Datadog.Trace.Logging;
using Datadog.Trace.Util;
using Datadog.Trace.Util.Json;
using Datadog.Trace.Vendors.Newtonsoft.Json;
using Datadog.Trace.Vendors.Newtonsoft.Json.Linq;

namespace Datadog.Trace.Ci.Coverage;

/// <summary>
/// A file the coverage collector leaves in a folder whose assemblies it rewrites, naming the assemblies that stayed without
/// coverage probes. Their code runs without recording coverage, so the test process uses the marker to avoid reporting
/// per-test coverage that misses it. A folder without the marker had every assembly rewritten, unless the collector couldn't
/// write the marker, for example in a read-only folder.
/// The marker is a single file per folder, and nothing coordinates it across processes: when two test runs rewrite the same
/// folder at the same time, the last one to finish decides its content. A test process that reads the marker while the
/// other run is still rewriting treats every assembly of the folder as uninstrumented. On systems that let a loaded
/// assembly be replaced, a test process can also load an assembly its run couldn't rewrite and then find no entry for it,
/// because the other run rewrote it in the meantime. In that case, and when the marker couldn't be written, the coverage of
/// the test process misses the assembly, as it did before the marker existed.
/// </summary>
internal sealed class CoverageRewriteMarker
{
    internal const string FileName = ".dd-coverage-rewrite.json";

    private const string CompleteProperty = "complete";
    private const string UninstrumentedProperty = "uninstrumented";

    private static readonly IDatadogLogger Log = DatadogLogging.GetLoggerFor(typeof(CoverageRewriteMarker));

    private readonly HashSet<string> _uninstrumentedFiles;

    private CoverageRewriteMarker(bool isComplete, IEnumerable<string> uninstrumentedFiles)
    {
        IsComplete = isComplete;
        _uninstrumentedFiles = new HashSet<string>(uninstrumentedFiles, FilePathComparison.Comparer);
    }

    /// <summary>
    /// Gets a value indicating whether the collector finished rewriting the folder. It writes an incomplete marker before it
    /// starts, so a marker left incomplete means the collector stopped midway and any assembly of the folder may lack probes.
    /// </summary>
    public bool IsComplete { get; }

    /// <summary>
    /// Writes the marker that says the collector is rewriting the folder.
    /// </summary>
    /// <param name="directory">The folder with the assemblies.</param>
    public static void WriteStarted(string directory) => Write(directory, isComplete: false, []);

    /// <summary>
    /// Records the assemblies that stayed without probes, or deletes the marker when there are none.
    /// </summary>
    /// <param name="directory">The folder with the assemblies.</param>
    /// <param name="uninstrumentedFiles">The file names of the assemblies of the folder that couldn't be rewritten.</param>
    public static void WriteCompleted(string directory, IReadOnlyCollection<string> uninstrumentedFiles)
    {
        if (uninstrumentedFiles.Count > 0)
        {
            Write(directory, isComplete: true, uninstrumentedFiles);
        }
        else
        {
            File.Delete(Path.Combine(directory, FileName));
        }
    }

    /// <summary>
    /// Reads the marker of a folder.
    /// </summary>
    /// <param name="directory">The folder with the assemblies.</param>
    /// <returns>The marker, or null if the folder has none. A marker that can't be read is returned as incomplete.</returns>
    public static CoverageRewriteMarker? Read(string directory)
    {
        var path = Path.Combine(directory, FileName);
        if (!File.Exists(path))
        {
            return null;
        }

        try
        {
            var json = JsonHelper.ParseJObject(File.ReadAllText(path));
            var uninstrumentedFiles = json[UninstrumentedProperty] is JArray files
                                          ? files.Select(file => file.Value<string>()).Where(file => file is not null).Select(file => file!)
                                          : [];
            return new CoverageRewriteMarker(json.Value<bool?>(CompleteProperty) == true, uninstrumentedFiles);
        }
        catch (Exception ex)
        {
            // A marker that can't be read can't say which assemblies have probes.
            Log.Warning(ex, "Couldn't read the coverage rewrite marker {Path}. Every assembly in its folder counts as having no coverage probes.", path);
            return new CoverageRewriteMarker(isComplete: false, []);
        }
    }

    /// <summary>
    /// Gets a value indicating whether an assembly of the folder may lack coverage probes.
    /// </summary>
    /// <param name="fileName">The file name of the assembly.</param>
    /// <returns>True if the collector didn't finish the folder or couldn't rewrite the assembly.</returns>
    public bool IsUninstrumented(string fileName) => !IsComplete || _uninstrumentedFiles.Contains(fileName);

    private static void Write(string directory, bool isComplete, IEnumerable<string> uninstrumentedFiles)
    {
        var json = new JObject
        {
            [CompleteProperty] = isComplete,
            [UninstrumentedProperty] = new JArray(uninstrumentedFiles.OrderBy(file => file, StringComparer.Ordinal).Cast<object>().ToArray()),
        };

        File.WriteAllText(Path.Combine(directory, FileName), JsonHelper.TokenToString(json, Formatting.None));
    }
}
