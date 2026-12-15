using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Security.Cryptography;
using System.Text.Json;
using System.Threading.Tasks;
using System.Xml.Linq;
using Nuke.Common;
using Nuke.Common.IO;
using Nuke.Common.Tooling;
using static Nuke.Common.IO.FileSystemTasks;
using Logger = Serilog.Log;

partial class Build
{
    // Our VirusTotal API key only allows 500 requests per day and 4 requests per minute, and every
    // request counts: lookups, upload URLs, the uploads themselves, and every analysis poll. So we
    // upload each package as a whole (VirusTotal unpacks archives itself) rather than each file
    // inside it, pace requests, poll slowly, and cap the number of requests a single run can make.
    const string VirusTotalApiBase = "https://www.virustotal.com/api/v3";
    const string VirusTotalGuiBase = "https://www.virustotal.com/gui/file";

    // The key lives in Vault at kv/ci/datadog/dd-trace-dotnet/trusted-jobs/virustotal (field api_key).
    // Only "trusted" CI jobs (pipelines on master) can read it.
    const string VirusTotalVaultSecretPath = "virustotal";
    const string VirusTotalVaultSecretField = "api_key";
    const string CiIdentitiesClientPath = "c:/devtools/ci-identities-gitlab-job-client.exe";

    [Parameter("The VirusTotal API key. If not provided, it is read from Vault using the CI Identities client (only works in trusted CI jobs)", Name = "VT_API_KEY")]
    readonly string VirusTotalApiKey;

    [Parameter("Scan the binaries inside each .nupkg/.zip individually instead of the archive itself. Uses much more of the daily quota, so raise --VirusTotalMaxRequests too")]
    readonly bool VirusTotalExpand;

    [Parameter("The maximum number of VirusTotal API requests to make before aborting. Default 60")]
    readonly int VirusTotalMaxRequests = 60;

    [Parameter("Optional JSON file of triaged false positives: [{\"engine\": \"...\", \"sha256\": \"...\", \"reason\": \"...\"}]")]
    readonly AbsolutePath VirusTotalIgnoreFile;

    AbsolutePath VirusTotalScanDirectory => ArtifactsDirectory / "virustotal-scan";
    AbsolutePath VirusTotalReportPath => ArtifactsDirectory / "virustotal" / "vt-junit.xml";

    Target ScanVirusTotal => _ => _
       .Description("Uploads every file in the artifacts/virustotal-scan directory to VirusTotal, writes a JUnit report, and fails if any engine flags a file or a file could not be scanned")
       .Executes(async () =>
        {
            var files = VirusTotalScanDirectory.GlobFiles("*");
            if (files.Count == 0)
            {
                throw new Exception($"No files found to scan in {VirusTotalScanDirectory}");
            }

            var ignore = LoadVirusTotalIgnoreList(VirusTotalIgnoreFile);
            var targets = new List<(AbsolutePath Path, string Name)>();
            foreach (var file in files)
            {
                targets.AddRange(VirusTotalExpand ? ExpandArchiveForVirusTotal(file) : new[] { (file, file.Name) });
            }

            using var client = new VirusTotalClient(GetVirusTotalApiKey(), VirusTotalMaxRequests);
            var results = new List<VirusTotalScanResult>();

            Logger.Information("Scanning {Count} file(s) with a budget of {Budget} VirusTotal API requests", targets.Count, VirusTotalMaxRequests);
            try
            {
                foreach (var (path, name) in targets)
                {
                    results.Add(await ScanFileWithVirusTotal(client, path, name, ignore));
                    Logger.Information("VirusTotal API requests used so far: {Requests}", client.Requests);
                }
            }
            catch (VirusTotalBudgetExceededException ex)
            {
                Logger.Error(ex.Message);
                // Never report a file that wasn't scanned as clean
                var scanned = results.Select(r => r.Name).ToHashSet();
                results.AddRange(targets
                                .Where(t => !scanned.Contains(t.Name))
                                .Select(t => new VirusTotalScanResult(t.Name, GetSha256(t.Path)) { Error = ex.Message }));
            }

            WriteVirusTotalJUnitReport(results, VirusTotalReportPath, client.Requests);
            Logger.Information("JUnit report written to {Path}", VirusTotalReportPath);
            Logger.Information("Total VirusTotal API requests: {Requests}", client.Requests);

            Logger.Information("Summary:");
            foreach (var result in results)
            {
                var status = result.Error is not null ? "ERROR"
                           : result.Failed ? $"DETECTED (malicious={result.Malicious.Count}, suspicious={result.Suspicious.Count})"
                           : "clean";
                Logger.Information("  {Status,-45} {Name}  {Url}", status, result.Name, result.Url);
            }

            if (results.Any(r => r.Failed))
            {
                throw new Exception("VirusTotal scan failed: detections were found or some files could not be scanned. See the JUnit report for details");
            }
        });

    string GetVirusTotalApiKey()
    {
        if (!string.IsNullOrWhiteSpace(VirusTotalApiKey))
        {
            return VirusTotalApiKey.Trim();
        }

        if (!File.Exists(CiIdentitiesClientPath))
        {
            throw new Exception($"No VirusTotal API key was provided (set VT_API_KEY) and the CI Identities client was not found at {CiIdentitiesClientPath}");
        }

        // Never log the output: on success it's the API key
        var process = ProcessTasks.StartProcess(
            CiIdentitiesClientPath,
            $"secrets read {VirusTotalVaultSecretPath} {VirusTotalVaultSecretField}",
            logOutput: false,
            logInvocation: true);
        process.WaitForExit();

        if (process.ExitCode != 0)
        {
            foreach (var line in process.Output.Where(o => o.Type == OutputType.Err))
            {
                Logger.Error("[ci-identities] {Line}", line.Text);
            }

            throw new Exception(
                $"Failed to read the VirusTotal API key from Vault (exit code {process.ExitCode}). " +
                "The key is only readable by trusted CI jobs, i.e. pipelines on master");
        }

        var key = string.Concat(process.Output.Where(o => o.Type == OutputType.Std).Select(o => o.Text)).Trim();
        if (string.IsNullOrEmpty(key))
        {
            throw new Exception("The VirusTotal API key read from Vault was empty");
        }

        return key;
    }

    static async Task<VirusTotalScanResult> ScanFileWithVirusTotal(
        VirusTotalClient client,
        AbsolutePath path,
        string name,
        HashSet<(string Engine, string Sha256)> ignore)
    {
        // Reuse an existing analysis if it's recent, otherwise re-upload to pick up new signatures
        const double maxAnalysisAgeDays = 30;
        const int maxPolls = 8;
        var pollInterval = TimeSpan.FromSeconds(60);

        var result = new VirusTotalScanResult(name, GetSha256(path));
        Logger.Information("Scanning {Name} ({Size:N0} bytes)", name, new FileInfo(path).Length);
        Logger.Information("  SHA256: {Sha256}", result.Sha256);
        Logger.Information("  {Url}", result.Url);

        try
        {
            var report = await client.GetFileReport(result.Sha256);
            if (report is { } existing && IsRecent(existing, maxAnalysisAgeDays))
            {
                Logger.Information("  VirusTotal already has a recent analysis for this file, reusing it");
                result.Report = existing;
                result.Reused = true;
            }
            else
            {
                var analysisId = await client.Upload(path);
                Logger.Information("  Uploaded, analysis id: {AnalysisId}", analysisId);

                var status = "queued";
                for (var i = 0; i < maxPolls && status != "completed"; i++)
                {
                    await Task.Delay(pollInterval);
                    status = await client.GetAnalysisStatus(analysisId);
                    Logger.Information("  Analysis status: {Status}", status);
                }

                if (status != "completed")
                {
                    throw new VirusTotalException(
                        $"Analysis did not complete after {maxPolls} polls ({maxPolls * pollInterval.TotalSeconds}s), last status '{status}'");
                }

                result.Report = await client.GetFileReport(result.Sha256)
                             ?? throw new VirusTotalException("Analysis completed but VirusTotal has no file report");
            }

            ClassifyVirusTotalResults(result, ignore);
        }
        catch (VirusTotalException ex) when (ex is not VirusTotalBudgetExceededException)
        {
            // Out of budget aborts the whole scan, everything else just fails this file
            result.Error = ex.Message;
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
                GetAttribute(result.Report, "last_analysis_stats")?.GetRawText() ?? "{}");
            foreach (var line in result.Malicious.Concat(result.Suspicious))
            {
                Logger.Warning("    {Line}", line);
            }
        }

        return result;

        static bool IsRecent(JsonElement report, double maxAgeDays)
            => GetAttribute(report, "last_analysis_date") is { ValueKind: JsonValueKind.Number } date
            && DateTimeOffset.UtcNow - DateTimeOffset.FromUnixTimeSeconds(date.GetInt64()) < TimeSpan.FromDays(maxAgeDays);
    }

    // Splits the engine verdicts into malicious/suspicious/ignored, in the same format as the datadog-agent's scan
    static void ClassifyVirusTotalResults(VirusTotalScanResult result, HashSet<(string Engine, string Sha256)> ignore)
    {
        if (GetAttribute(result.Report, "last_analysis_results") is not { ValueKind: JsonValueKind.Object } engines)
        {
            return;
        }

        foreach (var engine in engines.EnumerateObject().OrderBy(e => e.Name, StringComparer.Ordinal))
        {
            var category = GetString(engine.Value, "category");
            if (category is not ("malicious" or "suspicious"))
            {
                continue;
            }

            var engineName = GetString(engine.Value, "engine_name") ?? engine.Name;
            var line = $"{engineName} ({GetString(engine.Value, "engine_version") ?? "N/A"} - {GetString(engine.Value, "engine_update") ?? string.Empty}) "
                     + $"-> {category}: {GetString(engine.Value, "result")}";

            if (ignore.Contains((engineName.ToLowerInvariant(), result.Sha256)))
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
    IEnumerable<(AbsolutePath Path, string Name)> ExpandArchiveForVirusTotal(AbsolutePath archive)
    {
        var extension = Path.GetExtension(archive);
        if (!extension.Equals(".nupkg", StringComparison.OrdinalIgnoreCase) && !extension.Equals(".zip", StringComparison.OrdinalIgnoreCase))
        {
            return new[] { (archive, archive.Name) };
        }

        var scannableExtensions = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { ".dll", ".exe", ".so", ".dylib", ".msi", ".ps1", ".sh", ".cmd" };
        var target = TemporaryDirectory / "virustotal-expand" / archive.Name;
        EnsureCleanDirectory(target);

        var files = new List<(AbsolutePath, string)>();
        var seen = new HashSet<string>();
        using var zip = ZipFile.OpenRead(archive);
        foreach (var entry in zip.Entries)
        {
            if (string.IsNullOrEmpty(entry.Name) || !scannableExtensions.Contains(Path.GetExtension(entry.Name)))
            {
                continue;
            }

            // Guard against zip-slip: never write outside the target directory
            var fullPath = Path.GetFullPath(Path.Combine(target, entry.FullName));
            if (!fullPath.StartsWith(target + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase))
            {
                throw new Exception($"Refusing to extract {entry.FullName} from {archive.Name}: it would be written outside {target}");
            }

            var destination = (AbsolutePath)fullPath;
            EnsureExistingParentDirectory(destination);
            entry.ExtractToFile(destination, overwrite: true);
            if (seen.Add(GetSha256(destination)))
            {
                files.Add((destination, $"{archive.Name}/{entry.FullName}"));
            }
        }

        return files;
    }

    static void WriteVirusTotalJUnitReport(List<VirusTotalScanResult> results, AbsolutePath output, int requests)
    {
        var testCases = results.Select(r =>
        {
            var lines = new List<string>
            {
                $"File: {r.Name}",
                $"SHA256: {r.Sha256}",
                $"Report: {r.Url}",
                $"Reused existing analysis: {r.Reused}",
                $"Signature verified: {(GetAttribute(r.Report, "signature_info") is { ValueKind: JsonValueKind.Object } sig ? GetString(sig, "verified") : null) ?? "N/A"}",
                $"Analysis stats: {GetAttribute(r.Report, "last_analysis_stats")?.GetRawText() ?? "{}"}",
            };

            if (r.Ignored.Count > 0)
            {
                lines.Add(string.Empty);
                lines.Add("Ignored detections:");
                lines.AddRange(r.Ignored);
            }

            var testCase = new XElement("testcase", new XAttribute("classname", "virustotal"), new XAttribute("name", r.Name), new XAttribute("time", "0"));
            if (r.Error is not null)
            {
                testCase.Add(new XElement("error", new XAttribute("message", "VirusTotal scan did not complete"), r.Error));
            }
            else if (r.Malicious.Count > 0 || r.Suspicious.Count > 0)
            {
                var detail = new[] { $"Detections: malicious={r.Malicious.Count} suspicious={r.Suspicious.Count}", string.Empty, "Malicious engines:" }
                            .Concat(r.Malicious)
                            .Concat(new[] { string.Empty, "Suspicious engines:" })
                            .Concat(r.Suspicious);
                testCase.Add(new XElement("failure", new XAttribute("message", "VirusTotal detections found"), string.Join("\n", detail)));
            }

            testCase.Add(new XElement("system-out", string.Join("\n", lines)));
            return testCase;
        });

        var suite = new XElement(
            "testsuite",
            new XAttribute("name", "VirusTotal Scan"),
            new XAttribute("tests", results.Count),
            new XAttribute("failures", results.Count(r => r.Error is null && r.Failed)),
            new XAttribute("errors", results.Count(r => r.Error is not null)),
            new XAttribute("time", "0"),
            new XAttribute("timestamp", DateTime.UtcNow.ToString("yyyy-MM-ddTHH:mm:ssZ")),
            new XElement("properties", new XElement("property", new XAttribute("name", "vt.api_call_count"), new XAttribute("value", requests))),
            testCases);

        EnsureExistingParentDirectory(output);
        new XDocument(new XElement("testsuites", suite)).Save(output);
    }

    static HashSet<(string Engine, string Sha256)> LoadVirusTotalIgnoreList(AbsolutePath path)
    {
        var ignore = new HashSet<(string, string)>();
        if (path is null)
        {
            return ignore;
        }

        using var doc = JsonDocument.Parse(File.ReadAllText(path));
        foreach (var entry in doc.RootElement.EnumerateArray())
        {
            var engine = GetString(entry, "engine");
            var sha = GetString(entry, "sha256");
            if (string.IsNullOrWhiteSpace(engine) || string.IsNullOrWhiteSpace(sha) || string.IsNullOrWhiteSpace(GetString(entry, "reason")))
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

    static JsonElement? GetAttribute(JsonElement? report, string name)
        => report is { } r
        && r.TryGetProperty("attributes", out var attributes)
        && attributes.TryGetProperty(name, out var value)
               ? value
               : null;

    static string GetString(JsonElement element, string name)
        => element.TryGetProperty(name, out var value) && value.ValueKind is not (JsonValueKind.Null or JsonValueKind.Undefined)
               ? value.ToString()
               : null;

    sealed class VirusTotalScanResult(string name, string sha256)
    {
        public string Name { get; } = name;

        public string Sha256 { get; } = sha256;

        public JsonElement? Report { get; set; }

        public string Error { get; set; }

        public bool Reused { get; set; }

        public List<string> Malicious { get; } = new();

        public List<string> Suspicious { get; } = new();

        public List<string> Ignored { get; } = new();

        public bool Failed => Error is not null || Malicious.Count > 0 || Suspicious.Count > 0;

        public string Url => $"{VirusTotalGuiBase}/{Sha256}";
    }

    class VirusTotalException(string message) : Exception(message);

    sealed class VirusTotalBudgetExceededException(string message) : VirusTotalException(message);

    // A minimal VirusTotal v3 client that counts and paces every request
    sealed class VirusTotalClient : IDisposable
    {
        // POST /files accepts up to 32MB; anything bigger must go via /files/upload_url, which accepts up to 650MB
        const long DirectUploadLimit = 32L * 1024 * 1024;
        const long MaxUploadSize = 650L * 1024 * 1024;
        const int MaxRetries = 3;
        static readonly TimeSpan MinInterval = TimeSpan.FromSeconds(15); // stay under 4 requests/minute

        readonly HttpClient _http = new() { Timeout = TimeSpan.FromMinutes(30) };
        readonly string _apiKey;
        readonly int _maxRequests;
        readonly Stopwatch _sinceLastRequest = new();

        public VirusTotalClient(string apiKey, int maxRequests)
        {
            _apiKey = apiKey;
            _maxRequests = maxRequests;
        }

        public int Requests { get; private set; }

        public async Task<JsonElement?> GetFileReport(string sha256)
            => await Send(() => new HttpRequestMessage(HttpMethod.Get, $"{VirusTotalApiBase}/files/{sha256}"), $"GET /files/{sha256}", allowNotFound: true) is { } response
                   ? response.GetProperty("data")
                   : null;

        public async Task<string> GetAnalysisStatus(string analysisId)
        {
            var response = await Send(() => new HttpRequestMessage(HttpMethod.Get, $"{VirusTotalApiBase}/analyses/{analysisId}"), $"GET /analyses/{analysisId}");
            return GetAttribute(response!.Value.GetProperty("data"), "status")?.GetString() ?? "unknown";
        }

        public async Task<string> Upload(AbsolutePath path)
        {
            var size = new FileInfo(path).Length;
            if (size > MaxUploadSize)
            {
                throw new VirusTotalException($"{path.Name} is {size} bytes, larger than VirusTotal's {MaxUploadSize} byte limit");
            }

            string url;
            if (size > DirectUploadLimit)
            {
                var uploadUrl = await Send(() => new HttpRequestMessage(HttpMethod.Get, $"{VirusTotalApiBase}/files/upload_url"), "GET /files/upload_url");
                url = uploadUrl!.Value.GetProperty("data").GetString();
            }
            else
            {
                url = $"{VirusTotalApiBase}/files";
            }

            // A fresh request (and file stream) per attempt, so retries re-send the whole file
            var response = await Send(() => new HttpRequestMessage(HttpMethod.Post, url) { Content = CreateFileContent(path) }, $"upload of {path.Name}");
            return response!.Value.GetProperty("data").GetProperty("id").GetString();
        }

        static MultipartFormDataContent CreateFileContent(AbsolutePath path)
        {
            // Match what VirusTotal's own clients send: an unquoted boundary, and a plain filename
            // without the RFC 5987 filename* parameter that .NET adds by default
            var boundary = Guid.NewGuid().ToString("N");
            var form = new MultipartFormDataContent(boundary);
            form.Headers.ContentType = MediaTypeHeaderValue.Parse($"multipart/form-data; boundary={boundary}");

            var file = new StreamContent(File.OpenRead(path), bufferSize: 1024 * 1024);
            file.Headers.ContentType = new MediaTypeHeaderValue("application/octet-stream");
            file.Headers.ContentDisposition = new ContentDispositionHeaderValue("form-data") { Name = "\"file\"", FileName = $"\"{path.Name}\"" };
            form.Add(file);
            return form;
        }

        // `description` is used in logs and errors instead of the URL, as upload URLs are one-time credentials
        async Task<JsonElement?> Send(Func<HttpRequestMessage> createRequest, string description, bool allowNotFound = false)
        {
            for (var attempt = 0; ; attempt++)
            {
                if (Requests >= _maxRequests)
                {
                    throw new VirusTotalBudgetExceededException(
                        $"Reached the budget of {_maxRequests} VirusTotal API requests; aborting so we don't exhaust the daily quota. " +
                        "Re-run with a larger --VirusTotalMaxRequests if this is expected");
                }

                if (_sinceLastRequest.IsRunning && _sinceLastRequest.Elapsed < MinInterval)
                {
                    await Task.Delay(MinInterval - _sinceLastRequest.Elapsed);
                }

                using var request = createRequest();
                request.Headers.Add("x-apikey", _apiKey);
                request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));

                Requests++;
                _sinceLastRequest.Restart();

                HttpResponseMessage response;
                try
                {
                    response = await _http.SendAsync(request);
                }
                catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException)
                {
                    if (attempt < MaxRetries)
                    {
                        Logger.Warning("  Error calling VirusTotal ({Description}), retrying: {Error}", description, ex.Message);
                        await Task.Delay(TimeSpan.FromSeconds(30));
                        continue;
                    }

                    throw new VirusTotalException($"{description} failed: {ex.Message}");
                }

                using (response)
                {
                    var body = await response.Content.ReadAsStringAsync();
                    if (response.IsSuccessStatusCode)
                    {
                        using var doc = JsonDocument.Parse(string.IsNullOrEmpty(body) ? "{}" : body);
                        return doc.RootElement.Clone();
                    }

                    if (response.StatusCode == HttpStatusCode.NotFound && allowNotFound)
                    {
                        return null;
                    }

                    var detail = body.Length > 500 ? body[..500] : body;
                    // 429 = QuotaExceededError (per-minute) or TooManyRequests; 5xx = transient
                    if ((response.StatusCode == HttpStatusCode.TooManyRequests || (int)response.StatusCode >= 500) && attempt < MaxRetries)
                    {
                        var backoff = TimeSpan.FromSeconds(60 * (attempt + 1));
                        Logger.Warning("  VirusTotal returned {StatusCode} for {Description}, retrying in {Backoff}: {Detail}", (int)response.StatusCode, description, backoff, detail);
                        await Task.Delay(backoff);
                        continue;
                    }

                    throw new VirusTotalException($"{description} failed with HTTP {(int)response.StatusCode}: {detail}");
                }
            }
        }

        public void Dispose() => _http.Dispose();
    }
}
