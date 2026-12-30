using System;
using System.Collections.Generic;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Security.Cryptography;
using System.Text.Json;
using System.Threading.Tasks;
using Nuke.Common.IO;
using static Nuke.Common.IO.FileSystemTasks;
using Logger = Serilog.Log;

namespace VirusTotal;

/// <summary>
/// Uploads files to VirusTotal, waits for the analyses, and writes a JUnit report.
/// </summary>
/// <remarks>
/// Our VirusTotal API key only allows 500 requests per day and 4 requests per minute, and every
/// request counts: lookups, upload URLs, the uploads themselves, and every analysis poll. So we
/// upload each package as a whole (VirusTotal unpacks archives itself) rather than each file
/// inside it, pace requests, poll slowly, and cap the number of requests a single run can make.
/// </remarks>
internal sealed class VirusTotalScanner
{
    // Reuse an existing analysis if it's recent, otherwise re-upload to pick up new signatures
    static readonly TimeSpan MaxAnalysisAge = TimeSpan.FromDays(30);
    static readonly TimeSpan PollInterval = TimeSpan.FromSeconds(60);
    const int MaxPolls = 8;

    // Stop starting new requests after this long, so the report is written well within the scan-virustotal
    // GitLab job's timeout (which also covers building _build), even if an upload is still in flight.
    static readonly TimeSpan ScanDeadline = TimeSpan.FromMinutes(50);

    // Allowed clock difference between us and VirusTotal when checking a report is from our upload
    static readonly TimeSpan ClockSkewTolerance = TimeSpan.FromMinutes(5);

    // "" matches files without an extension, i.e. the Linux and macOS executables (e.g. dd-dotnet)
    static readonly HashSet<string> ScannableExtensions = new(StringComparer.OrdinalIgnoreCase)
    {
        ".dll", ".exe", ".so", ".dylib", ".msi", ".ps1", ".sh", ".cmd", string.Empty,
    };

    readonly string _apiKey;
    readonly int _maxRequests;
    readonly HashSet<(string Engine, string Sha256)> _ignore;
    readonly AbsolutePath _expandDirectory;

    /// <param name="apiKey">The VirusTotal API key</param>
    /// <param name="maxRequests">The maximum number of API requests to make before aborting</param>
    /// <param name="ignoreFile">Optional JSON file of triaged false positives: <c>[{"engine": "...", "sha256": "...", "reason": "..."}]</c></param>
    /// <param name="expandDirectory">
    /// If set, the binaries inside each .nupkg/.zip are extracted to this directory and scanned individually,
    /// instead of scanning the archive itself. This uses much more of the daily quota.
    /// </param>
    public VirusTotalScanner(string apiKey, int maxRequests, AbsolutePath ignoreFile, AbsolutePath expandDirectory)
    {
        _apiKey = apiKey;
        _maxRequests = maxRequests;
        _ignore = LoadIgnoreList(ignoreFile);
        _expandDirectory = expandDirectory;
    }

    /// <summary>
    /// Scans the files and writes a JUnit report to <paramref name="reportPath"/>.
    /// </summary>
    /// <returns><c>true</c> if every file was scanned and none were flagged</returns>
    public async Task<bool> Scan(IReadOnlyCollection<AbsolutePath> files, AbsolutePath reportPath)
    {
        List<VirusTotalScanResult> results = [];
        List<(AbsolutePath Path, string Name)> targets = [];
        foreach (var file in files)
        {
            if (_expandDirectory is null)
            {
                targets.Add((file, file.Name));
                continue;
            }

            try
            {
                targets.AddRange(ExpandArchive(file));
            }
            catch (Exception ex)
            {
                // Report the archive as an error rather than stopping before the report is written
                var error = $"Could not extract the archive to scan its contents: {ex.Message}";
                Logger.Error("{Name}: {Error}", file.Name, error);
                results.Add(new VirusTotalScanResult(file.Name, GetSha256(file)) { Error = error });
            }
        }

        using var client = new VirusTotalClient(_apiKey, _maxRequests, DateTimeOffset.UtcNow + ScanDeadline);

        Logger.Information("Scanning {Count} file(s) with a budget of {Budget} VirusTotal API requests", targets.Count, _maxRequests);
        try
        {
            foreach (var (path, name) in targets)
            {
                results.Add(await ScanFile(client, path, name));
                Logger.Information("VirusTotal API requests used so far: {Requests}", client.Requests);
            }
        }
        catch (VirusTotalScanAbortedException ex)
        {
            Logger.Error(ex.Message);
            // Never report a file that wasn't scanned as clean
            var scanned = results.Select(r => r.Name).ToHashSet();
            results.AddRange(targets
                            .Where(t => !scanned.Contains(t.Name))
                            .Select(t => new VirusTotalScanResult(t.Name, GetSha256(t.Path)) { Error = ex.Message }));
        }

        VirusTotalJUnitReport.Write(results, reportPath, client.Requests);
        Logger.Information("JUnit report written to {Path}", reportPath);
        Logger.Information("Total VirusTotal API requests: {Requests}", client.Requests);

        Logger.Information("Summary:");
        foreach (var result in results)
        {
            var status = result.Error is not null ? "ERROR"
                       : result.Failed ? $"DETECTED (malicious={result.Malicious.Count}, suspicious={result.Suspicious.Count})"
                       : "clean";
            Logger.Information("  {Status,-45} {Name}  {Url}", status, result.Name, result.Url);
        }

        return !results.Any(r => r.Failed);
    }

    async Task<VirusTotalScanResult> ScanFile(VirusTotalClient client, AbsolutePath path, string name)
    {
        var result = new VirusTotalScanResult(name, GetSha256(path));
        Logger.Information("Scanning {Name} ({Size:N0} bytes)", name, new FileInfo(path).Length);
        Logger.Information("  SHA256: {Sha256}", result.Sha256);
        Logger.Information("  {Url}", result.Url);

        try
        {
            var report = await client.GetFileReport(result.Sha256);
            if (report is { } existing && IsRecent(existing))
            {
                Logger.Information("  VirusTotal already has a recent analysis for this file, reusing it");
                result.Report = existing;
                result.Reused = true;
            }
            else
            {
                var uploadStarted = DateTimeOffset.UtcNow;
                var analysisId = await client.Upload(path);
                Logger.Information("  Uploaded, analysis id: {AnalysisId}", analysisId);

                var status = "queued";
                for (var i = 0; i < MaxPolls && status != "completed"; i++)
                {
                    await Task.Delay(PollInterval);
                    status = await client.GetAnalysisStatus(analysisId);
                    Logger.Information("  Analysis status: {Status}", status);
                }

                if (status != "completed")
                {
                    throw new VirusTotalException(
                        $"Analysis did not complete after {MaxPolls} polls ({MaxPolls * PollInterval.TotalSeconds}s), last status '{status}'");
                }

                result.Report = await client.GetFileReport(result.Sha256)
                             ?? throw new VirusTotalException("Analysis completed but VirusTotal has no file report");

                // Make sure we classify the verdicts from our upload, not a previous (stale) analysis
                var analysisDate = GetAnalysisDate(result.Report.Value);
                if (analysisDate is null || analysisDate < uploadStarted - ClockSkewTolerance)
                {
                    throw new VirusTotalException(
                        $"Analysis completed but VirusTotal's file report is from an earlier analysis ({analysisDate?.ToString("u") ?? "unknown date"})");
                }
            }

            Classify(result);
        }
        catch (Exception ex) when (ex is not VirusTotalScanAbortedException)
        {
            // Running out of budget or time aborts the whole scan. Anything else (including unexpected errors,
            // so we still write the report) just fails this file
            result.Error = ex is VirusTotalException ? ex.Message : $"Unexpected error: {ex}";
        }

        if (result.Error is not null)
        {
            Logger.Error("  ERROR: {Error}", result.Error);
        }
        else
        {
            Logger.Information(
                "  Result: malicious={Malicious} suspicious={Suspicious} ignored={Ignored} (stats: {Stats})",
                result.Malicious.Count,
                result.Suspicious.Count,
                result.Ignored.Count,
                result.StatsText);
            foreach (var line in result.Malicious.Concat(result.Suspicious))
            {
                Logger.Warning("    {Line}", line);
            }
        }

        return result;

        static bool IsRecent(JsonElement report)
            => GetAnalysisDate(report) is { } date && DateTimeOffset.UtcNow - date < MaxAnalysisAge;

        static DateTimeOffset? GetAnalysisDate(JsonElement report)
            => VirusTotalJson.GetAttribute(report, "last_analysis_date") is { ValueKind: JsonValueKind.Number } date
                   ? DateTimeOffset.FromUnixTimeSeconds(date.GetInt64())
                   : null;
    }

    // Splits the engine verdicts into malicious/suspicious/ignored, in the same format as the datadog-agent's scan
    void Classify(VirusTotalScanResult result)
    {
        // We can only say the file is clean if at least one engine actually scanned it. The other
        // categories (failure, timeout, confirmed-timeout, type-unsupported) are unsuccessful scans
        if (VirusTotalJson.GetAttribute(result.Report, "last_analysis_results") is not { ValueKind: JsonValueKind.Object } engines
         || !engines.EnumerateObject().Any(e => VirusTotalJson.GetString(e.Value, "category") is "undetected" or "harmless" or "malicious" or "suspicious"))
        {
            throw new VirusTotalException("No VirusTotal engine successfully scanned this file");
        }

        foreach (var engine in engines.EnumerateObject().OrderBy(e => e.Name, StringComparer.Ordinal))
        {
            var category = VirusTotalJson.GetString(engine.Value, "category");
            if (category is not ("malicious" or "suspicious"))
            {
                continue;
            }

            var engineName = VirusTotalJson.GetString(engine.Value, "engine_name") ?? engine.Name;
            var line = $"{engineName} ({VirusTotalJson.GetString(engine.Value, "engine_version") ?? "N/A"} - {VirusTotalJson.GetString(engine.Value, "engine_update") ?? string.Empty}) "
                     + $"-> {category}: {VirusTotalJson.GetString(engine.Value, "result")}";

            if (_ignore.Contains((engineName.ToLowerInvariant(), result.Sha256)))
            {
                result.Ignored.Add(line);
            }
            else if (category == "malicious")
            {
                result.Malicious.Add(line);
            }
            else
            {
                result.Suspicious.Add(line);
            }
        }
    }

    // Extracts the scannable binaries from a .nupkg/.zip, de-duplicated by content. Other files are scanned as-is.
    IEnumerable<(AbsolutePath Path, string Name)> ExpandArchive(AbsolutePath archive)
    {
        var extension = Path.GetExtension(archive);
        if (!extension.Equals(".nupkg", StringComparison.OrdinalIgnoreCase) && !extension.Equals(".zip", StringComparison.OrdinalIgnoreCase))
        {
            return [(archive, archive.Name)];
        }

        var target = _expandDirectory / archive.Name;
        EnsureCleanDirectory(target);

        List<(AbsolutePath, string)> files = [];
        HashSet<string> seen = [];
        using var zip = ZipFile.OpenRead(archive);
        foreach (var entry in zip.Entries)
        {
            if (string.IsNullOrEmpty(entry.Name) || !ScannableExtensions.Contains(Path.GetExtension(entry.Name)))
            {
                continue;
            }

            // Guard against zip-slip: never write outside the target directory
            var fullPath = Path.GetFullPath(Path.Combine(target, entry.FullName));
            if (!fullPath.StartsWith(target + Path.DirectorySeparatorChar, StringComparison.Ordinal))
            {
                throw new Exception($"Refusing to extract {entry.FullName} from {archive.Name}: it would be written outside {target}");
            }

            var destination = (AbsolutePath)fullPath;
            EnsureExistingParentDirectory(destination);
            // Two entries with the same path (e.g. differing only in case on Windows) would otherwise
            // overwrite each other before they're scanned, so the first would never be scanned
            entry.ExtractToFile(destination, overwrite: false);
            if (seen.Add(GetSha256(destination)))
            {
                files.Add((destination, $"{archive.Name}/{entry.FullName}"));
            }
        }

        return files;
    }

    static HashSet<(string Engine, string Sha256)> LoadIgnoreList(AbsolutePath path)
    {
        HashSet<(string, string)> ignore = [];
        if (path is null)
        {
            return ignore;
        }

        using var doc = JsonDocument.Parse(File.ReadAllText(path));
        foreach (var entry in doc.RootElement.EnumerateArray())
        {
            var engine = VirusTotalJson.GetString(entry, "engine");
            var sha = VirusTotalJson.GetString(entry, "sha256");
            if (string.IsNullOrWhiteSpace(engine) || string.IsNullOrWhiteSpace(sha) || string.IsNullOrWhiteSpace(VirusTotalJson.GetString(entry, "reason")))
            {
                throw new Exception($"Every entry in {path} needs an 'engine', a 'sha256' and a 'reason': {entry.GetRawText()}");
            }

            ignore.Add((engine.ToLowerInvariant(), sha.ToLowerInvariant()));
        }

        return ignore;
    }

    static string GetSha256(AbsolutePath path)
    {
        using var stream = File.OpenRead(path);
        return Convert.ToHexString(SHA256.HashData(stream)).ToLowerInvariant();
    }
}
