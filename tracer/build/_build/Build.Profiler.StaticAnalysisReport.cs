using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Xml.Linq;
using Nuke.Common.IO;
using Logger = Serilog.Log;

/// <summary>
/// Reads the cppcheck and clang-tidy result files of the profiler static analysis jobs and writes
/// one report, grouped and ordered by criticality, compared with the committed baseline.
/// </summary>
internal static class StaticAnalysisReport
{
    public const string ClangTidy = "clang-tidy";
    public const string CppCheck = "cppcheck";
    public const string Msvc = "msvc";
    public const string Untriaged = "untriaged";
    const string New = "new";
    const string Known = "known";
    const string ThirdPartyStatus = "third-party"; // not compared with the baseline: only our code is triaged
    const string Narrowing = "cppcoreguidelines-narrowing-conversions";
    static readonly string[] StatusOrder = { New, Known, ThirdPartyStatus };

    // Criticality of a finding: C1 likely bug, C2 risky pattern, C3 style or readability, C4 noise.
    // Every finding in third-party code is C4. Otherwise the first matching row wins.
    // Check: exact id, prefix ending with '*', or "severity:<cppcheck severity>".
    static readonly (string Tool, string Check, string Criticality)[] CriticalityTable =
    {
        (ClangTidy, "clang-diagnostic-error", "C4"), // compilation errors: tool setup
        (ClangTidy, "clang-analyzer-*", "C1"),
        (ClangTidy, "cppcoreguidelines-pro-type-member-init", "C1"),
        (ClangTidy, Narrowing, "C1"), // C2 when no data can be lost
        (ClangTidy, "cppcoreguidelines-init-variables", "C2"),
        (ClangTidy, "cppcoreguidelines-special-member-functions", "C2"),
        (ClangTidy, "cppcoreguidelines-owning-memory", "C2"),
        (ClangTidy, "cppcoreguidelines-no-malloc", "C2"),
        (ClangTidy, "cppcoreguidelines-pro-bounds-*", "C2"),
        (ClangTidy, "cppcoreguidelines-pro-type-reinterpret-cast", "C2"),
        (ClangTidy, "cppcoreguidelines-explicit-virtual-functions", "C2"), // same as cppcheck missingOverride
        (ClangTidy, "cppcoreguidelines-virtual-class-destructor", "C2"),
        (ClangTidy, "clang-diagnostic-*", "C2"),
        (ClangTidy, "*", "C3"),
        (CppCheck, "invalidPrintfArgType_*", "C1"),
        (CppCheck, "missingOverride", "C2"),
        (CppCheck, "severity:error", "C1"),
        (CppCheck, "severity:warning", "C1"),
        (CppCheck, "severity:performance", "C2"),
        (CppCheck, "severity:portability", "C2"),
        (CppCheck, "severity:information", "C4"),
        (CppCheck, "*", "C3"),
        (Msvc, "C6*", "C1"), // PREfast analyzer (null dereference, buffer overrun...)
        (Msvc, "C28*", "C1"),
        (Msvc, "C26495", "C1"), // uninitialized member
        (Msvc, "C26800", "C1"), // use of a moved-from object
        (Msvc, "C4244", "C1"), // conversion, possible loss of data
        (Msvc, "C4267", "C1"),
        (Msvc, "C4018", "C2"), // signed/unsigned mismatch
        (Msvc, "C26817", "C2"),
        (Msvc, "C26819", "C2"),
        (Msvc, "C5272", "C2"),
        (Msvc, "*", "C3"),
    };

    static readonly string[] OurCode = { "profiler/src/", "shared/src/native-src/" };
    static readonly string[] VendoredCode = { "shared/src/native-src/miniutf" }; // third-party code inside our folders

    // Inputs ("tool/platform/project") of a complete run. The project is the result file name before "-cppcheck"
    // or "-clang-tidy". The MSVC lines are in the Windows clang-tidy logs. cppcheck checks two Windows projects.
    static readonly string[] RequiredInputs =
    {
        "cppcheck/linux-x64/linux-profiler", "clang-tidy/linux-x64/linux-profiler",
        "cppcheck/windows-x64/Datadog.Profiler.Native", "cppcheck/windows-x64/Datadog.Profiler.Native.Windows",
        "clang-tidy/windows-x64/windows-profiler", "msvc/windows-x64/windows-profiler",
        "cppcheck/windows-x86/Datadog.Profiler.Native", "cppcheck/windows-x86/Datadog.Profiler.Native.Windows",
        "clang-tidy/windows-x86/windows-profiler", "msvc/windows-x86/windows-profiler",
    };

    static readonly string[] CiRoots = { "/project/", "D:/a/_work/1/s/" };

    static readonly Regex ClangTidyLine = new(@"^(?<file>.+?):(?<line>\d+):(?<col>\d+): (?<sev>warning|error): (?<msg>.*) \[(?<check>[^\]]+)\]\s*$", RegexOptions.Compiled);
    // "<file>(<line>[,<col>]): warning Cxxxx: <message> [<project>]", with an optional MSBuild node prefix ("  1>").
    // The file ends at the "(<line>): warning Cxxxx:" boundary: it can be relative and contain '('.
    // Continuation lines of a multi-line message ("warning C4244:         with") are skipped.
    static readonly Regex MsvcLine = new(@"^\s*(?:\d+>)?(?<file>[^""<>|?*]+?)\((?<line>\d+)(?:,(?<col>\d+))?\)\s*:\s*(?<sev>warning|error) (?<check>C\d+): (?<msg>\S.*?)(?: \[[^\]]+\])?\s*$", RegexOptions.Compiled);
    static readonly Regex NarrowingTypes = new(@"from '(?<from>[^']+)'(?: \(aka '(?<fromAka>[^']+)'\))? to (?:signed type )?'(?<to>[^']+)'(?: \(aka '(?<toAka>[^']+)'\))?", RegexOptions.Compiled);
    static readonly Regex Numbers = new(@"(?<![A-Za-z_0-9])\d+", RegexOptions.Compiled); // not the digits of an identifier (field1, v12)
    const string MsBuildSucceeded = "Build succeeded.";

    // Last line of the Linux clang-tidy result file, written by RunClangTidyProfilerLinux once all the output is written.
    public const string ClangTidyCompleted = "# profiler clang-tidy run completed";
    static readonly Regex Spaces = new(@"\s+", RegexOptions.Compiled);
    static readonly Regex Aka = new(@" \(aka '[^']*'\)", RegexOptions.Compiled);
    static readonly Regex TemplateArguments = new(@"<[^<>']*>", RegexOptions.Compiled);

    static readonly JsonSerializerOptions JsonOptions = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
    };

    public class Finding
    {
        public string Tool { get; set; }
        public string Check { get; set; }
        public string Severity { get; set; }
        public string File { get; set; }
        public int Line { get; set; }
        public int Column { get; set; }
        public string Message { get; set; }
        public bool ThirdParty { get; set; }
        public string Criticality { get; set; }
        public string Fingerprint { get; set; }
        public string Site { get; set; }
        public List<string> Platforms { get; set; } = new();
        public string Status { get; set; }
        public string Verdict { get; set; }
        public string Reason { get; set; }
    }

    // One entry per finding of our code: several findings with the same fingerprint have one entry each.
    public class BaselineEntry
    {
        public string Fingerprint { get; set; }
        public string Site { get; set; }
        public int Line { get; set; }
        public string Tool { get; set; }
        public string Check { get; set; }
        public string File { get; set; }
        public string Criticality { get; set; }
        public List<string> Platforms { get; set; } = new();
        public string Verdict { get; set; }
        public string Reason { get; set; }
    }

    public class Baseline
    {
        public List<BaselineEntry> Entries { get; set; } = new();
    }

    record RawFinding(string Tool, string Check, string Severity, string File, int Line, int Column, string Message);

    public record Group(string Tool, string Check, string Criticality, List<Finding> Findings);

    public static void Generate(
        IReadOnlyCollection<AbsolutePath> cppcheckFiles,
        IReadOnlyCollection<AbsolutePath> clangTidyFiles,
        AbsolutePath rootDirectory,
        AbsolutePath baselineFile,
        AbsolutePath outputDirectory,
        bool updateBaseline)
    {
        var roots = CiRoots.Append(rootDirectory.ToString().Replace('\\', '/').TrimEnd('/') + "/").ToArray();
        var findings = new Dictionary<string, Finding>();
        var inputs = new List<string>();
        var failedInputs = new List<string>();
        var read = new HashSet<string>(); // "tool/platform/project" of the files read without error
        var sources = new Dictionary<string, string[]>();

        string SourceLine(string file, int line)
        {
            if (!sources.TryGetValue(file, out var lines))
            {
                try
                {
                    var path = Path.Combine(rootDirectory, file);
                    lines = File.Exists(path) ? File.ReadAllLines(path) : Array.Empty<string>();
                }
                catch (Exception)
                {
                    lines = Array.Empty<string>(); // not a readable file: no source text
                }

                sources[file] = lines;
            }

            return line >= 1 && line <= lines.Length ? lines[line - 1] : null;
        }

        // occurrence: number of the finding among the identical ones of its line in its result file (see Read)
        void Add(string tool, string check, string severity, string file, int line, int column, string message, string platform, int occurrence)
        {
            var key = $"{DeduplicationKey(tool, check, file, line, message)}|{occurrence}";
            if (!findings.TryGetValue(key, out var finding))
            {
                finding = new Finding { Tool = tool, Check = check, Severity = severity, File = file, Line = line, Column = column, Message = message };
                finding.ThirdParty = !IsOurCode(file);
                finding.Criticality = "C4";
                finding.Fingerprint = FingerprintOf(tool, check, file, message);
                finding.Site = finding.ThirdParty ? string.Empty : SiteOf(SourceLine(file, line));
                findings[key] = finding;
            }

            if (!finding.Platforms.Contains(platform))
            {
                finding.Platforms.Add(platform);
            }

            // the most critical of the platforms (a narrowing conversion can lose data on one platform only)
            var criticality = CriticalityOf(finding, message, platform);
            if (string.CompareOrdinal(criticality, finding.Criticality) < 0)
            {
                finding.Criticality = criticality;
            }
        }

        // A file that cannot be read adds no finding and does not count as analyzed.
        // A file read without error but without the sign that the analysis finished (incomplete is set) adds its findings
        // but does not count as analyzed either: the findings it lacks must not look gone.
        void Read(AbsolutePath file, string tool, Func<List<RawFinding>, List<string>> readFile, Func<bool> incomplete = null)
        {
            var platform = PlatformOf(file);
            var project = ProjectOf(file, tool);
            var raw = new List<RawFinding>();
            try
            {
                var counts = readFile(raw);

                // A result file can print the same diagnostic more than once (a header for each file that includes it,
                // the MSBuild summary): same line and column, one finding. Identical findings at different columns of
                // a line are numbered by column, so that they stay apart, and match one to one those of the other files
                // (x64 and x86, two projects).
                foreach (var sameLine in raw.Select(r => r with { File = NormalizePath(r.File, roots) })
                                            .GroupBy(r => DeduplicationKey(r.Tool, r.Check, r.File, r.Line, r.Message)))
                {
                    var occurrence = 0;
                    foreach (var r in sameLine.GroupBy(r => r.Column).OrderBy(g => g.Key).Select(g => g.First()))
                    {
                        Add(r.Tool, r.Check, r.Severity, r.File, r.Line, r.Column, r.Message, platform, occurrence++);
                    }
                }

                inputs.Add($"{Path.GetFileName(file)} ({platform}): {string.Join(", ", counts)}");
                if (incomplete?.Invoke() == true)
                {
                    failedInputs.Add($"{Path.GetFileName(file)} ({platform}): incomplete, no sign that the analysis finished");
                    Logger.Warning("Static analysis result file {File} is incomplete: its findings are reported, but it does not count as analyzed", file);
                    return;
                }

                read.Add($"{tool}/{platform}/{project}");
                if (tool == ClangTidy && platform.StartsWith("windows-", StringComparison.Ordinal))
                {
                    read.Add($"{Msvc}/{platform}/{project}");
                }
            }
            catch (Exception ex)
            {
                failedInputs.Add($"{Path.GetFileName(file)} ({platform}): {ex.GetType().Name}: {ex.Message}");
                Logger.Warning("Static analysis result file {File} could not be read: {Error}", file, ex.Message);
            }
        }

        foreach (var file in cppcheckFiles.OrderBy(f => f.ToString(), StringComparer.Ordinal))
        {
            Read(file, CppCheck, raw =>
            {
                // a cppcheck XML report: <results><cppcheck version=".."/><errors>...</errors></results>
                var root = XDocument.Load(file).Root;
                var errorList = root?.Name == "results" && root.Element("cppcheck") is not null ? root.Element("errors") : null;
                if (errorList is null)
                {
                    throw new InvalidDataException("not a cppcheck XML report (no results/cppcheck and results/errors elements)");
                }

                var errors = errorList.Elements("error").ToList();
                foreach (var error in errors)
                {
                    var location = error.Element("location");
                    raw.Add(new RawFinding(
                        CppCheck,
                        (string)error.Attribute("id"),
                        (string)error.Attribute("severity"),
                        (string)location?.Attribute("file") ?? (string)error.Attribute("file0") ?? string.Empty,
                        (int?)location?.Attribute("line") ?? 0,
                        (int?)location?.Attribute("column") ?? 0,
                        (string)error.Attribute("msg")));
                }

                return new List<string> { $"{errors.Count} cppcheck findings" };
            });
        }

        foreach (var file in clangTidyFiles.OrderBy(f => f.ToString(), StringComparer.Ordinal))
        {
            // The Windows file is the MSBuild log, written while the build runs: it is complete only if the build succeeded.
            // The Linux file is complete only if it ends with the line its producer writes last (an empty run has it too).
            var completed = false;
            Read(file, ClangTidy, raw =>
            {
                var lines = File.ReadAllLines(file);
                completed = PlatformOf(file).StartsWith("windows-", StringComparison.Ordinal)
                                ? lines.Any(l => l.Trim() == MsBuildSucceeded)
                                : lines.LastOrDefault(l => !string.IsNullOrWhiteSpace(l))?.Trim() == ClangTidyCompleted;
                var clangTidyCount = 0;
                var msvcCount = 0;
                foreach (var line in lines)
                {
                    var match = ClangTidyLine.Match(line);
                    if (match.Success)
                    {
                        // aliases are listed as "check1,check2": the first one is the check id
                        raw.Add(new RawFinding(ClangTidy, match.Groups["check"].Value.Split(',')[0], match.Groups["sev"].Value, match.Groups["file"].Value,
                            int.Parse(match.Groups["line"].Value), int.Parse(match.Groups["col"].Value), match.Groups["msg"].Value));
                        clangTidyCount++;
                        continue;
                    }

                    match = MsvcLine.Match(line);
                    if (match.Success)
                    {
                        raw.Add(new RawFinding(Msvc, match.Groups["check"].Value, match.Groups["sev"].Value, match.Groups["file"].Value,
                            int.Parse(match.Groups["line"].Value), match.Groups["col"].Success ? int.Parse(match.Groups["col"].Value) : 0,
                            match.Groups["msg"].Value));
                        msvcCount++;
                    }
                }

                return new List<string> { $"{clangTidyCount} clang-tidy lines", $"{msvcCount} MSVC code analysis lines" };
            }, () => !completed);
        }

        // A tool/platform is analyzed when its files were read and none of its expected project files is missing.
        var missingInputs = RequiredInputs.Where(i => !read.Contains(i)).ToList();
        var analyzed = read.Select(i => i.Substring(0, i.LastIndexOf('/')))
                           .Where(tp => !missingInputs.Any(m => m.StartsWith(tp + "/", StringComparison.Ordinal)))
                           .ToHashSet();

        var baseline = File.Exists(baselineFile)
                           ? JsonSerializer.Deserialize<Baseline>(File.ReadAllText(baselineFile), JsonOptions) ?? new Baseline()
                           : null;
        var all = findings.Values
                          .OrderBy(f => f.Criticality, StringComparer.Ordinal).ThenBy(f => f.Tool, StringComparer.Ordinal).ThenBy(f => f.Check, StringComparer.Ordinal).ThenBy(f => f.File, StringComparer.Ordinal).ThenBy(f => f.Line)
                          .ToList();
        all.ForEach(f => f.Platforms.Sort(StringComparer.Ordinal));

        // Findings of our code and baseline entries with the same fingerprint are paired, each entry at most once:
        // first the entries with the same site (source line text) and line, then the same site at the nearest line,
        // then the others at the nearest line. Each pass covers the whole group, so that an unchanged finding keeps
        // its entry when an identical one is added before it. An entry must share a platform with the finding.
        // The findings left are new; the entries left are not found.
        var pools = (baseline?.Entries ?? new List<BaselineEntry>())
                   .Where(e => !string.IsNullOrEmpty(e.Fingerprint) && IsOurCode(e.File))
                   .GroupBy(e => e.Fingerprint)
                   .ToDictionary(g => g.Key, g => g.OrderBy(e => e.Line).ToList());
        var matched = new Dictionary<Finding, BaselineEntry>();
        foreach (var group in all.Where(f => !f.ThirdParty).GroupBy(f => f.Fingerprint))
        {
            if (!pools.TryGetValue(group.Key, out var pool))
            {
                continue;
            }

            var ordered = group.OrderBy(f => f.Line).ToList();
            var passes = new Func<Finding, BaselineEntry, bool>[]
            {
                (f, e) => e.Site == f.Site && e.Line == f.Line,
                (f, e) => e.Site == f.Site,
                (f, e) => true,
            };
            foreach (var pass in passes)
            {
                foreach (var finding in ordered.Where(f => !matched.ContainsKey(f)))
                {
                    var entry = pool.Where(e => pass(finding, e) && (e.Platforms is not { Count: > 0 } || e.Platforms.Intersect(finding.Platforms).Any()))
                                    .OrderBy(e => Math.Abs(e.Line - finding.Line))
                                    .FirstOrDefault();
                    if (entry is not null)
                    {
                        matched[finding] = entry;
                        pool.Remove(entry);
                    }
                }
            }
        }

        foreach (var finding in all)
        {
            if (finding.ThirdParty)
            {
                finding.Status = ThirdPartyStatus;
            }
            else if (matched.TryGetValue(finding, out var entry))
            {
                finding.Status = Known;
                finding.Verdict = entry.Verdict;
                finding.Reason = entry.Reason;
            }
            else
            {
                finding.Status = New;
            }
        }

        var notFound = pools.Values.SelectMany(p => p).ToList();
        var notChecked = notFound.Count(e => !WasAnalyzed(e, analyzed, missingInputs));
        var gone = notFound.Where(e => WasAnalyzed(e, analyzed, missingInputs)).OrderBy(e => e.Tool, StringComparer.Ordinal).ThenBy(e => e.Check, StringComparer.Ordinal).ThenBy(e => e.File, StringComparer.Ordinal).ThenBy(e => e.Line).ToList();
        var newGroups = GroupFindings(all.Where(f => f.Status == New));
        var knownGroups = GroupFindings(all.Where(f => f.Status == Known));
        var thirdPartyGroups = GroupFindings(all.Where(f => f.Status == ThirdPartyStatus));

        var json = new
        {
            inputs,
            failedInputs,
            missingInputs,
            baseline = baseline is null ? null : Path.GetFileName(baselineFile),
            findings = all.OrderBy(f => Array.IndexOf(StatusOrder, f.Status)), // same order as the Markdown
            groups = GroupFindings(all).Select(g => new
            {
                g.Tool,
                g.Check,
                g.Criticality,
                Count = g.Findings.Count,
                NewCount = g.Findings.Count(f => f.Status == New),
                TopFiles = TopFiles(g.Findings).Select(t => new { File = t.Key, Count = t.Value }),
            }),
            gone,
            notChecked,
        };
        File.WriteAllText(outputDirectory / "static-analysis-report.json", JsonSerializer.Serialize(json, new JsonSerializerOptions(JsonOptions) { WriteIndented = true }));
        File.WriteAllText(outputDirectory / "static-analysis-report.md", FormatMarkdown(inputs, failedInputs, missingInputs, baseline is null ? null : baselineFile, all, newGroups, knownGroups, thirdPartyGroups, gone, notChecked));

        Logger.Information("Static analysis report: {Total} findings ({New} new, {Known} known), {Gone} gone baseline entries. Written to {Directory}",
                           all.Count, all.Count(f => f.Status == New), all.Count(f => f.Status == Known), gone.Count, outputDirectory);

        // Updating from a partial set of result files would remove the entries of the missing analyzers and platforms.
        if (updateBaseline && missingInputs.Count > 0)
        {
            Logger.Error("Baseline not updated: no readable and complete result files for {Inputs}", string.Join(", ", missingInputs));
        }
        else if (updateBaseline && failedInputs.Count > 0)
        {
            Logger.Error("Baseline not updated: unreadable or incomplete result files: {Inputs}", string.Join("; ", failedInputs));
        }
        else if (updateBaseline)
        {
            // the known findings keep their verdict, with their current site and line; the new ones are untriaged
            var entries = all.Where(f => !f.ThirdParty)
                             .Select(f => new BaselineEntry
                              {
                                  Fingerprint = f.Fingerprint, Site = f.Site, Line = f.Line, Tool = f.Tool, Check = f.Check, File = f.File, Criticality = f.Criticality, Platforms = f.Platforms,
                                  Verdict = matched.TryGetValue(f, out var e) ? e.Verdict : Untriaged,
                                  Reason = e?.Reason ?? string.Empty,
                              })
                             .ToList();
            entries.AddRange(notFound.Where(e => !WasAnalyzed(e, analyzed, missingInputs))); // not checked by this run
            WriteBaseline(baselineFile, entries);
            Logger.Information("Baseline {File} updated: {Count} entries", baselineFile, entries.Count);
        }
    }

    static bool IsOurCode(string file) =>
        OurCode.Any(p => file.StartsWith(p, StringComparison.Ordinal)) && !VendoredCode.Any(p => file.StartsWith(p, StringComparison.Ordinal));

    // No column, and the message without what depends on the platform: x64 and x86 report the same finding once.
    // Other findings of the same check on the same line (one per uninitialized member, for example) stay apart.
    // Identical findings at different columns of a line are told apart by their occurrence number (see Read).
    static string DeduplicationKey(string tool, string check, string file, int line, string message) => $"{tool}|{check}|{file}|{line}|{CanonicalMessage(message)}";

    // Without numbers, template arguments and "(aka '...')": they change with the platform (size_t, __int64...).
    // The digits of an identifier stay: S::field1 and S::field2 are two findings.
    static string CanonicalMessage(string message)
    {
        message = Aka.Replace(message, string.Empty);
        string previous;
        do
        {
            previous = message;
            message = TemplateArguments.Replace(message, "<>");
        }
        while (message != previous);

        return Numbers.Replace(message, "#");
    }

    // A baseline entry is gone only if the run analyzed all the platforms where it was found, with its tool.
    // Old entries without platforms need a complete run.
    static bool WasAnalyzed(BaselineEntry entry, HashSet<string> analyzed, List<string> missingInputs) =>
        entry.Platforms is { Count: > 0 }
            ? entry.Platforms.All(p => analyzed.Contains($"{entry.Tool}/{p}"))
            : missingInputs.Count == 0;

    static string NormalizePath(string path, IEnumerable<string> roots)
    {
        // ".." removes the previous ordinary segment. It is dropped at an absolute root ("/", "D:")
        // and kept when there is nothing to remove ("../../src/Foo.cpp").
        var parts = new List<string>();
        foreach (var part in path.Trim().Replace('\\', '/').Split('/'))
        {
            var atRoot = parts.Count == 1 && (parts[0] == string.Empty || parts[0].EndsWith(':'));
            if (part == ".." && atRoot)
            {
                continue;
            }

            if (part == ".." && parts.Count > 0 && parts[^1] != "..")
            {
                parts.RemoveAt(parts.Count - 1);
            }
            else if (part != "." && (part != string.Empty || parts.Count == 0))
            {
                parts.Add(part);
            }
        }

        var normalized = string.Join('/', parts);
        var root = roots.FirstOrDefault(r => normalized.StartsWith(r, StringComparison.OrdinalIgnoreCase));
        return root is null ? normalized : normalized.Substring(root.Length);
    }

    // Tool, check, file and canonical message. No line number: a finding moved by a few lines stays known.
    static string FingerprintOf(string tool, string check, string file, string message) =>
        Hash($"{tool}|{check}|{file}|{CanonicalMessage(message)}", 8);

    // Text of the source line (spaces collapsed): tells apart the findings with the same fingerprint.
    // Read from the checkout the report runs in, which must be the analyzed commit (true in CI).
    static string SiteOf(string sourceLine) =>
        sourceLine is null ? string.Empty : Hash(Spaces.Replace(sourceLine.Trim(), " "), 4);

    static string Hash(string text, int bytes) => Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(text)), 0, bytes).ToLowerInvariant();

    static string CriticalityOf(Finding finding, string message, string platform)
    {
        if (finding.ThirdParty)
        {
            return "C4";
        }

        foreach (var (tool, check, criticality) in CriticalityTable)
        {
            if (tool != finding.Tool)
            {
                continue;
            }

            var matches = check.StartsWith("severity:", StringComparison.Ordinal)
                              ? string.Equals(check.Substring("severity:".Length), finding.Severity, StringComparison.OrdinalIgnoreCase)
                              : check.EndsWith('*')
                                  ? finding.Check.StartsWith(check.TrimEnd('*'), StringComparison.Ordinal)
                                  : finding.Check == check;
            if (matches)
            {
                return check == Narrowing && !NarrowingCanLoseData(message, platform) ? "C2" : criticality;
            }
        }

        return "C3";
    }

    // A narrowing conversion can lose data unless every value of the source type is exact in the target type
    // (range and precision), with the sizes of the platform: Windows is LLP64 (long is 32-bit), Linux is LP64.
    // An unknown type (typedef without "aka", class...) or message format counts as a possible loss.
    static bool NarrowingCanLoseData(string message, string platform)
    {
        var match = NarrowingTypes.Match(message);
        if (!match.Success)
        {
            return true;
        }

        var windows = platform.StartsWith("windows-", StringComparison.Ordinal);
        var from = TypeOf(match.Groups["fromAka"].Success ? match.Groups["fromAka"].Value : match.Groups["from"].Value, windows);
        var to = TypeOf(match.Groups["toAka"].Success ? match.Groups["toAka"].Value : match.Groups["to"].Value, windows);
        if (from is null || to is null)
        {
            return true;
        }

        var (fromBits, fromSigned, fromFloat) = from.Value;
        var (toBits, toSigned, toFloat) = to.Value;
        return (fromFloat, toFloat) switch
        {
            (true, false) => true, // the fraction is lost
            (true, true) => toBits < fromBits, // mantissa digits
            (false, true) => (fromSigned ? fromBits - 1 : fromBits) > toBits, // integer digits beyond the mantissa are rounded
            _ => fromSigned ? !toSigned || toBits < fromBits : toBits < fromBits || (toSigned && toBits == fromBits),
        };
    }

    // (bits, signed, floating-point) of a built-in type. For floating-point types, bits are the mantissa digits.
    static (int Bits, bool Signed, bool Float)? TypeOf(string type, bool windows)
    {
        var words = Regex.Replace(type.Replace("std::", string.Empty), @"\b(const|volatile)\b", string.Empty)
                         .Split(' ', StringSplitOptions.RemoveEmptyEntries).ToList();
        var unsigned = words.Remove("unsigned");
        var signed = words.Remove("signed");
        if (words.Count > 1)
        {
            words.Remove("int"); // "long int", "short int"
        }

        var name = string.Join(' ', words);
        (int Bits, bool Signed, bool Float)? result = name switch
        {
            "" or "int" => (32, true, false),
            "bool" => (1, false, false),
            "char" => (8, true, false), // signed on x86 and x64
            "char8_t" => (8, false, false),
            "short" => (16, true, false),
            "char16_t" => (16, false, false),
            "char32_t" => (32, false, false),
            "wchar_t" => windows ? (16, false, false) : (32, true, false),
            "long" => (windows ? 32 : 64, true, false),
            "long long" or "__int64" => (64, true, false),
            "float" => (24, true, true),
            "double" => (53, true, true),
            "long double" => (windows ? 53 : 64, true, true),
            _ => null,
        };
        if (result is { Float: false } && (unsigned || signed))
        {
            result = (result.Value.Bits, !unsigned, false);
        }

        return result;
    }

    static string PlatformOf(AbsolutePath file)
    {
        var name = Path.GetFileNameWithoutExtension(file);
        var arch = name.Split('-').Last();
        return (name.Contains("linux", StringComparison.OrdinalIgnoreCase) ? "linux-" : "windows-") + arch;
    }

    static string ProjectOf(AbsolutePath file, string tool)
    {
        var name = Path.GetFileNameWithoutExtension(file);
        var index = name.IndexOf($"-{tool}", StringComparison.OrdinalIgnoreCase);
        return index > 0 ? name.Substring(0, index) : name;
    }

    static List<Group> GroupFindings(IEnumerable<Finding> findings) =>
        findings.GroupBy(f => (f.Tool, f.Check, f.Criticality))
                .Select(g => new Group(g.Key.Tool, g.Key.Check, g.Key.Criticality, g.ToList()))
                .OrderBy(g => g.Criticality, StringComparer.Ordinal).ThenByDescending(g => g.Findings.Count).ThenBy(g => g.Tool, StringComparer.Ordinal).ThenBy(g => g.Check, StringComparer.Ordinal)
                .ToList();

    static List<KeyValuePair<string, int>> TopFiles(List<Finding> findings) =>
        findings.GroupBy(f => f.File)
                .Select(g => new KeyValuePair<string, int>(g.Key, g.Count()))
                .OrderByDescending(p => p.Value).ThenBy(p => p.Key, StringComparer.Ordinal)
                .Take(5)
                .ToList();

    static string ToolName(string tool) => tool == Msvc ? "MSVC code analysis" : tool;

    static string FormatMarkdown(List<string> inputs, List<string> failedInputs, List<string> missingInputs, AbsolutePath baselineFile, List<Finding> all, List<Group> newGroups, List<Group> knownGroups, List<Group> thirdPartyGroups, List<BaselineEntry> gone, int notChecked)
    {
        var sb = new StringBuilder();
        sb.AppendLine("# Profiler static analysis report").AppendLine();
        sb.AppendLine("Inputs:");
        inputs.ForEach(i => sb.AppendLine($"- {i}"));
        if (failedInputs.Count > 0)
        {
            sb.AppendLine().AppendLine("Input files that could not be read (not analyzed):");
            failedInputs.ForEach(i => sb.AppendLine($"- {i}"));
        }

        if (missingInputs.Count > 0)
        {
            sb.AppendLine().AppendLine($"Missing inputs (tool/platform/project): {string.Join(", ", missingInputs)}");
        }

        sb.AppendLine().AppendLine(baselineFile is null ? "Baseline: none" : $"Baseline: `{Path.GetFileName(baselineFile)}`").AppendLine();
        sb.AppendLine("Criticality: C1 likely bug, C2 risky pattern, C3 style or readability, C4 noise (third-party code, tool setup).").AppendLine();

        sb.AppendLine("## Summary").AppendLine();
        sb.AppendLine("| Tool | C1 | C2 | C3 | C4 | Total | New |");
        sb.AppendLine("|---|---|---|---|---|---|---|");
        foreach (var tool in all.Select(f => f.Tool).Distinct().OrderBy(t => t, StringComparer.Ordinal))
        {
            var ofTool = all.Where(f => f.Tool == tool).ToList();
            var counts = new[] { "C1", "C2", "C3", "C4" }.Select(c => ofTool.Count(f => f.Criticality == c));
            sb.AppendLine($"| {ToolName(tool)} | {string.Join(" | ", counts)} | {ofTool.Count} | {ofTool.Count(f => f.Status == New)} |");
        }

        sb.AppendLine().AppendLine($"Findings: {all.Count} ({all.Count(f => f.Status == New)} new, {all.Count(f => f.Status == Known)} known, {all.Count(f => f.Status == ThirdPartyStatus)} third-party). Gone baseline entries: {gone.Count}. Baseline entries not checked (platform or tool not in the inputs): {notChecked}.");

        sb.AppendLine().AppendLine($"## New findings ({newGroups.Sum(g => g.Findings.Count)})").AppendLine();
        newGroups.ForEach(g => WriteGroup(sb, g, withVerdicts: false));

        sb.AppendLine($"## Known findings ({knownGroups.Sum(g => g.Findings.Count)})").AppendLine();
        knownGroups.ForEach(g => WriteGroup(sb, g, withVerdicts: true));

        sb.AppendLine($"## Third-party findings ({thirdPartyGroups.Sum(g => g.Findings.Count)})").AppendLine();
        thirdPartyGroups.ForEach(g => WriteGroup(sb, g, withVerdicts: false));

        sb.AppendLine($"## Gone baseline entries ({gone.Count})").AppendLine();
        if (gone.Count > 0)
        {
            sb.AppendLine("| Criticality | Tool | Check | File (baseline line) | Verdict |");
            sb.AppendLine("|---|---|---|---|---|");
            gone.ForEach(e => sb.AppendLine($"| {e.Criticality} | {ToolName(e.Tool)} | `{e.Check}` | `{e.File}:{e.Line}` | {e.Verdict} |"));
        }

        return sb.ToString();
    }

    static void WriteGroup(StringBuilder sb, Group group, bool withVerdicts)
    {
        sb.AppendLine($"### {group.Criticality} {ToolName(group.Tool)} `{group.Check}` ({group.Findings.Count})").AppendLine();
        if (withVerdicts)
        {
            var verdicts = group.Findings.GroupBy(f => (f.Verdict, f.Reason)).OrderByDescending(g => g.Count());
            sb.AppendLine("Verdicts:");
            foreach (var verdict in verdicts)
            {
                var reason = string.IsNullOrEmpty(verdict.Key.Reason) ? string.Empty : $": {verdict.Key.Reason}";
                sb.AppendLine($"- {verdict.Key.Verdict} ({verdict.Count()}){reason}");
            }

            sb.AppendLine();
        }

        sb.AppendLine("Top files: " + string.Join(", ", TopFiles(group.Findings).Select(t => $"`{t.Key}` ({t.Value})"))).AppendLine();
        sb.AppendLine("Examples:");
        foreach (var finding in group.Findings.Take(3))
        {
            sb.AppendLine($"- `{finding.File}:{finding.Line}` ({string.Join(", ", finding.Platforms)}): {finding.Message}");
        }

        sb.AppendLine();
    }

    // One entry per line, sorted, so that the diffs of the committed baseline stay readable.
    static void WriteBaseline(AbsolutePath file, List<BaselineEntry> entries)
    {
        var lines = entries.OrderBy(e => e.Criticality, StringComparer.Ordinal).ThenBy(e => e.Tool, StringComparer.Ordinal).ThenBy(e => e.Check, StringComparer.Ordinal).ThenBy(e => e.File, StringComparer.Ordinal).ThenBy(e => e.Line).ThenBy(e => e.Fingerprint, StringComparer.Ordinal).ThenBy(e => e.Site, StringComparer.Ordinal)
                           .Select(e => "    " + JsonSerializer.Serialize(e, JsonOptions));
        File.WriteAllText(file, "{\n  \"entries\": [\n" + string.Join(",\n", lines) + "\n  ]\n}\n");
    }
}
