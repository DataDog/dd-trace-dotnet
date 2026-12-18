// <copyright file="SupportedVersionsGenerator.cs" company="Datadog">
// Unless explicitly stated otherwise all files in this repository are licensed under the Apache 2 License.
// This product includes software developed at Datadog (https://www.datadoghq.com/). Copyright 2017 Datadog, Inc.
// </copyright>

#nullable enable

using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Threading.Tasks;
using GeneratePackageVersions;
using Newtonsoft.Json;
using NuGet.Versioning;
using static SupportedVersions.InstrumentationSupport;
using JsonSerializer = System.Text.Json.JsonSerializer;
using Logger = Serilog.Log;

namespace SupportedVersions;

internal static class SupportedVersionsGenerator
{
    public static async Task<int> Generate(string buildDirectory, string testDirectory, string testApplicationsDirectory, IReadOnlyCollection<CiTestJob> jobs, string outputPath)
    {
        var definitions = JsonConvert.DeserializeObject<PackageVersionEntry[]>(File.ReadAllText(Path.Combine(buildDirectory, "PackageVersionsGeneratorDefinitions.json")))!;
        var entries = new Dictionary<(string, string), Library>();
        var expected = new HashSet<(string, string)>();
        foreach (var support in LoadDefinitions(buildDirectory))
        {
            if (GetExclusionReason(support.IntegrationName) is { } reason)
            {
                Logger.Debug("Excluding {Integration}/{Assembly}: {Reason}", support.IntegrationName, support.AssemblyName, reason);
                continue;
            }

            if (GetRuntimeProvider(support.AssemblyName) is { } runtimes)
            {
                if (GetTestClasses(support.IntegrationName).Length == 0 && definitions.All(d => d.TestedIntegrationName != support.IntegrationName))
                {
                    throw new InvalidOperationException($"{support.IntegrationName}/{support.AssemblyName}: runtime-provided assembly has no test evidence. Declare its test classes in InstrumentationSupport.GetTestClasses or exclude the integration.");
                }

                // Runtime-provided assemblies have no package releases to inspect, so the
                // attribute range is the supported range, in assembly versions.
                AddRange(support.AssemblyName, support.IntegrationName, support.AssemblyVersionRange, runtimes);
                continue;
            }

            var packages = GetPackages(support.AssemblyName);
            if (packages.Length == 0)
            {
                Logger.Debug("Excluding {Assembly}: {Reason}", support.AssemblyName, GetNonPackageReason(support.AssemblyName));
            }

            foreach (var package in packages)
            {
                expected.Add(Key(package, support.IntegrationName));
                if (await NuGetPackageInspector.GetSupportRange(package, support) is { } range)
                {
                    AddRange(package, support.IntegrationName, range, runtimes: null);
                }
            }
        }

        var unsupported = expected.Except(entries.Keys).FirstOrDefault();
        if (unsupported != default)
        {
            throw new InvalidOperationException($"{unsupported}: no published release matches any attribute range. Check the assembly-to-package mapping in InstrumentationSupport.");
        }

        // Quartz uses DiagnosticSource/Activity listeners, with events from 3.1
        // and no listener version cap. It is absent from the CallTarget inventory.
        AddRange("Quartz", "Quartz", "[3.1.0,)", runtimes: null);

        var evidence = TestEvidence.Load(testDirectory, jobs);
        var samples = new SamplePackages(testApplicationsDirectory);
        var coverage = new Coverage();
        AddMatrixCoverage(coverage, testDirectory, definitions, entries.Keys.ToHashSet(), evidence, samples);
        AddTestClassCoverage(coverage, entries.Values, definitions, evidence, samples);
        await coverage.ResolveDefaults();

        var output = entries.Values.OrderBy(e => e.IntegrationName, StringComparer.Ordinal).ThenBy(e => e.LibraryName, StringComparer.Ordinal)
                            .Select(e => new SupportedLibrary(
                                e.LibraryName,
                                e.IntegrationName,
                                true,
                                GetVersionGroups(e.LibraryName, e.IntegrationName, e.Runtimes, e.Ranges, coverage.Get(Key(e.LibraryName, e.IntegrationName)))))
                            .Where(l => l.Versions.Count > 0)
                            .ToArray();
        if (output.Length == 0)
        {
            throw new InvalidOperationException("No library/integration pair has test evidence.");
        }

        var json = JsonSerializer.Serialize(output, new JsonSerializerOptions { WriteIndented = true, PropertyNamingPolicy = JsonNamingPolicy.CamelCase });
        await File.WriteAllTextAsync(outputPath, json.Replace("\r\n", "\n") + "\n");
        return output.Length;

        void AddRange(string package, string integration, string range, Runtimes? runtimes)
            => entries.GetOrAdd(Key(package, integration), _ => new Library(package, integration, runtimes)).Ranges.Add(range);
    }

    private static void AddMatrixCoverage(
        Coverage coverage,
        string testDirectory,
        PackageVersionEntry[] definitions,
        HashSet<(string, string)> exported,
        TestEvidence evidence,
        SamplePackages samples)
    {
        // Reuse the updater's reader. Sample names cannot identify matrices because
        // several package definitions can share a sample project.
        var matrices = new[] { "LatestMinors", "LatestSpecific" }
                      .Select(strategy => new XUnitFileGenerator(Path.Combine(testDirectory, $"PackageVersions{strategy}.g.cs"), $"PackageVersions{strategy}").LoadExistingVersions())
                      .ToArray();
        foreach (var definition in definitions)
        {
            if (GetMatrixExclusionReason(definition.IntegrationName) is { } reason)
            {
                Logger.Debug("Excluding the {Matrix} matrix: {Reason}", definition.IntegrationName, reason);
                continue;
            }

            // Matrix names identify test data, not necessarily instrumentation integrations.
            // Require an explicit association so packages shared by multiple integrations
            // (for example Google.Protobuf under Protobuf and Grpc) cannot share coverage.
            var key = Key(definition.NugetPackageSearchName, definition.TestedIntegrationName ?? string.Empty);
            if (!exported.Contains(key))
            {
                throw new InvalidOperationException($"{definition.IntegrationName}/{definition.NugetPackageSearchName}: TestedIntegrationName must identify an exported package/integration pair in PackageVersionsGeneratorDefinitions.json.");
            }

            var rows = matrices.SelectMany(matrix => matrix.TryGetValue(definition.IntegrationName, out var frameworks)
                                                         ? frameworks
                                                         : throw new InvalidOperationException($"{definition.IntegrationName}: missing generated test matrix. Run GeneratePackageVersions."))
                               .ToArray();

            // Jobs that run every package version run the generated rows for their framework.
            // The other jobs build the sample with its default $(ApiVersion) (DEFAULT_SAMPLES).
            foreach (var runs in evidence.GetMatrixRuns(definition.IntegrationName).GroupBy(r => r.Framework))
            {
                if (runs.Any(r => r.Job.AllPackageVersions))
                {
                    coverage.Tested(key, runs.Key).UnionWith(rows.Where(r => (string)r.Framework == runs.Key).SelectMany(r => r.Versions));
                }

                foreach (var windows in runs.Where(r => !r.Job.AllPackageVersions).Select(r => r.Job.IsWindows).Distinct())
                {
                    coverage.AddDefault(key, runs.Key, samples.GetApiVersion(definition.SampleProjectName, runs.Key, windows));
                }
            }
        }
    }

    private static void AddTestClassCoverage(Coverage coverage, IEnumerable<Library> entries, PackageVersionEntry[] definitions, TestEvidence evidence, SamplePackages samples)
    {
        foreach (var entry in entries)
        {
            var key = Key(entry.LibraryName, entry.IntegrationName);
            var testClasses = GetTestClasses(entry.IntegrationName);
            if (entry.Runtimes is { } runtimes)
            {
                // A runtime-provided assembly has no package version of its own, so any CI run
                // of the integration's tests, on a runtime that provides it, is evidence. Its
                // tested set stays empty.
                var runs = testClasses.SelectMany(evidence.GetClassRuns)
                                      .Concat(definitions.Where(d => d.TestedIntegrationName == entry.IntegrationName)
                                                         .SelectMany(d => evidence.GetMatrixRuns(d.IntegrationName)));
                foreach (var framework in runs.Select(r => r.Framework).Distinct().Where(f => runtimes.HasFlag(GetRuntime(f).Runtime)))
                {
                    coverage.Tested(key, framework);
                }

                continue;
            }

            // Otherwise the tests use the sample's default package version: its $(ApiVersion)
            // when a matrix definition ties that to the package, or the version it references.
            foreach (var testClass in testClasses)
            {
                var sample = evidence.GetSampleProject(testClass, samples.Exists)
                          ?? throw new InvalidOperationException($"{testClass}: no sample project found. Update the test classes in InstrumentationSupport.");
                var usesApiVersion = definitions.Any(d => d.SampleProjectName == sample && string.Equals(d.NugetPackageSearchName, entry.LibraryName, StringComparison.OrdinalIgnoreCase));
                foreach (var (framework, windows) in evidence.GetClassRuns(testClass).Where(r => r.Job.IsWindows || !IsWindowsOnly(entry.LibraryName))
                                                             .Select(r => (r.Framework, r.Job.IsWindows)).Distinct())
                {
                    coverage.AddDefault(key, framework, usesApiVersion
                                                            ? samples.GetApiVersion(sample, framework, windows)
                                                            : samples.GetPackageVersion(sample, entry.LibraryName, framework, windows));
                }
            }
        }
    }

    [TestingAndPrivateOnly]
    internal static List<SupportedVersion> GetVersionGroups(
        string libraryName,
        string integrationName,
        Runtimes? runtimes,
        IEnumerable<string> ranges,
        Dictionary<string, SortedSet<Version>> recorded)
    {
        var coverageByFramework = new Dictionary<string, (List<VersionRange> Ranges, SortedSet<Version> Tested)>();
        foreach (var rangeText in ranges)
        {
            var range = VersionRange.Parse(rangeText);
            var tested = runtimes is null
                             ? recorded.Select(f => KeyValuePair.Create(f.Key, new SortedSet<Version>(f.Value.Where(v => range.Satisfies(new NuGetVersion(v))))))
                                       .Where(f => f.Value.Count > 0).ToArray()
                             : recorded.Where(f => IsProvidedInRange(libraryName, range, f.Key)).ToArray();
            if (tested.Length == 0)
            {
                // The one-pipeline contract requires tested runtimes for every range and
                // cannot represent unknown coverage, so omit the range rather than invent evidence.
                Logger.Information("Omitting {Library}/{Integration} {Range}: no test evidence", libraryName, integrationName, rangeText);
                continue;
            }

            foreach (var (framework, versions) in tested)
            {
                var (supportedRanges, testedVersions) = coverageByFramework.GetOrAdd(framework, static _ => (new List<VersionRange>(), new SortedSet<Version>()));
                supportedRanges.Add(range);
                testedVersions.UnionWith(versions);
            }
        }

        // The portal stores one range per runtime. Group runtimes only when both
        // their combined support range and their complete tested package sets match.
        return coverageByFramework
              .GroupBy(f => (Range: MergeRanges(f.Value.Ranges), Tested: string.Join(",", f.Value.Tested)))
              .OrderBy(g => g.Key.Range, StringComparer.Ordinal)
              .ThenBy(g => g.Key.Tested, StringComparer.Ordinal)
              .Select(group => new SupportedVersion(
                  group.Key.Range,
                  group.First().Value.Tested.Select(v => v.ToString()).ToArray(),
                  group.Select(f => GetRuntime(f.Key))
                       .GroupBy(r => r.Runtime == Runtimes.NetFramework ? ".NET Framework" : ".NET")
                       .OrderBy(r => r.Key, StringComparer.Ordinal)
                       .ToDictionary(r => r.Key, r => r.Select(v => v.Version).Distinct().OrderBy(v => v).Select(v => v.ToString()).ToArray())))
              .ToList();
    }

    private static string MergeRanges(List<VersionRange> ranges)
    {
        var merged = new List<VersionRange>();
        foreach (var range in ranges.OrderBy(r => r.MinVersion).ThenByDescending(r => r.IsMinInclusive))
        {
            if (merged.Count == 0)
            {
                merged.Add(range);
                continue;
            }

            var previous = merged[^1];
            if (previous.MaxVersion is { } maximum && range.MinVersion is { } minimum
             && (minimum > maximum || (minimum == maximum && !previous.IsMaxInclusive && !range.IsMinInclusive)))
            {
                merged.Add(range);
            }
            else
            {
                merged[^1] = VersionRange.Combine([previous, range]);
            }
        }

        return string.Join(" || ", merged.Select(r => $"{(r.IsMinInclusive ? '[' : '(')}{r.MinVersion?.ToNormalizedString()},{r.MaxVersion?.ToNormalizedString()}{(r.IsMaxInclusive ? ']' : ')')}"));
    }

    /// <summary>
    /// Checks that the attribute range includes a runtime-provided assembly's version on a
    /// runtime, where that version is known.
    /// </summary>
    private static bool IsProvidedInRange(string assembly, VersionRange range, string framework)
    {
        var (runtime, version) = GetRuntime(framework);
        return runtime != Runtimes.Net
            || GetRuntimeAssemblyVersion(assembly, version) is not { } assemblyVersion
            || range.Satisfies(new NuGetVersion(assemblyVersion));
    }

    private static (string Package, string Integration) Key(string package, string integration) => (package.ToUpperInvariant(), integration);

    /// <param name="Runtimes">The runtimes that provide the library, or null for a package.</param>
    private sealed record Library(string LibraryName, string IntegrationName, Runtimes? Runtimes)
    {
        public SortedSet<string> Ranges { get; } = new(StringComparer.Ordinal);
    }

    /// <summary>
    /// The tested package versions of each library/integration pair, by test target framework.
    /// </summary>
    private sealed class Coverage
    {
        private readonly Dictionary<(string, string), Dictionary<string, SortedSet<Version>>> _tested = new();
        private readonly List<((string, string) Key, string Framework, Task<string?> Version)> _defaults = new();

        public Dictionary<string, SortedSet<Version>> Get((string, string) key) => _tested.GetOrAdd(key);

        public SortedSet<Version> Tested((string, string) key, string framework) => Get(key).GetOrAdd(framework);

        /// <summary>
        /// Adds a sample's default package version once it is evaluated. Samples that don't
        /// reference the package directly provide no evidence for it.
        /// </summary>
        public void AddDefault((string, string) key, string framework, Task<string?> version) => _defaults.Add((key, framework, version));

        public async Task ResolveDefaults()
        {
            foreach (var (key, framework, version) in _defaults)
            {
                if (await version is { } tested)
                {
                    Tested(key, framework).Add(Version.Parse(tested));
                }
            }
        }
    }

    public sealed record SupportedLibrary(string LibraryName, string IntegrationName, bool AutoInstrumented, List<SupportedVersion> Versions);

    public sealed record SupportedVersion(string SupportedRange, string[] Tested, Dictionary<string, string[]> TestedRuntimes);
}

internal static class DictionaryExtensions
{
    public static TValue GetOrAdd<TKey, TValue>(this Dictionary<TKey, TValue> dictionary, TKey key)
        where TKey : notnull
        where TValue : new()
        => dictionary.GetOrAdd(key, _ => new TValue());

    public static TValue GetOrAdd<TKey, TValue>(this Dictionary<TKey, TValue> dictionary, TKey key, Func<TKey, TValue> create)
        where TKey : notnull
    {
        if (!dictionary.TryGetValue(key, out var value))
        {
            value = create(key);
            dictionary.Add(key, value);
        }

        return value;
    }
}
