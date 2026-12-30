using System;
using System.Diagnostics;
using System.IO;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Nuke.Common.IO;
using Logger = Serilog.Log;

namespace VirusTotal;

/// <summary>
/// A minimal VirusTotal v3 API client that counts and paces every request
/// </summary>
internal sealed class VirusTotalClient : IDisposable
{
    const string ApiBase = "https://www.virustotal.com/api/v3";

    // POST /files accepts up to 32MB; anything bigger must go via /files/upload_url, which accepts up to 650MB
    const long DirectUploadLimit = 32L * 1024 * 1024;
    const long MaxUploadSize = 650L * 1024 * 1024;
    const int MaxRetries = 3;
    static readonly TimeSpan MinInterval = TimeSpan.FromSeconds(15); // stay under 4 requests/minute
    static readonly TimeSpan RequestTimeout = TimeSpan.FromMinutes(2);
    static readonly TimeSpan UploadTimeout = TimeSpan.FromMinutes(15);

    // Timeouts are per request (see Send), so the client itself never times out
    readonly HttpClient _http = new() { Timeout = Timeout.InfiniteTimeSpan };
    readonly string _apiKey;
    readonly int _maxRequests;
    readonly DateTimeOffset _deadline;
    readonly Stopwatch _sinceLastRequest = new();
    int _consecutiveRateLimits;

    /// <param name="deadline">No new requests are started after this time, so the caller still has time to write its report</param>
    public VirusTotalClient(string apiKey, int maxRequests, DateTimeOffset deadline)
    {
        _apiKey = apiKey;
        _maxRequests = maxRequests;
        _deadline = deadline;
    }

    public int Requests { get; private set; }

    public async Task<JsonElement?> GetFileReport(string sha256)
        => await Send(() => new HttpRequestMessage(HttpMethod.Get, $"{ApiBase}/files/{sha256}"), $"GET /files/{sha256}", allowNotFound: true) is { } response
               ? GetData(response)
               : null;

    public async Task<string> GetAnalysisStatus(string analysisId)
    {
        var response = await Send(() => new HttpRequestMessage(HttpMethod.Get, $"{ApiBase}/analyses/{analysisId}"), $"GET /analyses/{analysisId}");
        return VirusTotalJson.GetAttribute(GetData(response), "status")?.GetString() ?? "unknown";
    }

    /// <returns>The id of the analysis</returns>
    public async Task<string> Upload(AbsolutePath path)
    {
        var size = new FileInfo(path).Length;
        if (size > MaxUploadSize)
        {
            throw new VirusTotalException($"{path.Name} is {size} bytes, larger than VirusTotal's {MaxUploadSize} byte limit");
        }

        // Uploads are retried here rather than in Send, because each attempt of a large upload needs a
        // new upload URL: they're single-use, so re-posting to the same one can never succeed.
        for (var attempt = 0; ; attempt++)
        {
            var url = size > DirectUploadLimit
                          ? GetString(await Send(() => new HttpRequestMessage(HttpMethod.Get, $"{ApiBase}/files/upload_url"), "GET /files/upload_url"), "data")
                          : $"{ApiBase}/files";

            try
            {
                var response = await Send(
                    () => new HttpRequestMessage(HttpMethod.Post, url) { Content = CreateFileContent(path) },
                    $"upload of {path.Name}",
                    retryTransientErrors: false,
                    timeout: UploadTimeout);
                return GetString(GetData(response), "id");
            }
            catch (VirusTotalTransientException ex) when (!ex.IsTimeout && attempt < MaxRetries)
            {
                // Don't retry after a timeout: VirusTotal may have received the file anyway,
                // and re-sending a large package could take longer than the job has left
                var backoff = ex.Backoff * (attempt + 1);
                Logger.Warning("  {Error}, retrying in {Backoff}", ex.Message, backoff);
                await Task.Delay(backoff);
            }
        }
    }

    public void Dispose() => _http.Dispose();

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

    static string GetString(JsonElement? element, string property)
        => element is { ValueKind: JsonValueKind.Object } e && e.TryGetProperty(property, out var value) && value.ValueKind == JsonValueKind.String
               ? value.GetString()
               : throw new VirusTotalException($"VirusTotal's response did not contain the expected '{property}' value");

    static JsonElement GetData(JsonElement? response)
        => response is { ValueKind: JsonValueKind.Object } r && r.TryGetProperty("data", out var data)
               ? data
               : throw new VirusTotalException("VirusTotal's response did not contain the expected 'data' value");

    // `description` is used in logs and errors instead of the URL, as upload URLs are one-time credentials.
    // When retryTransientErrors is false, transient failures throw VirusTotalTransientException so the caller can decide.
    async Task<JsonElement?> Send(Func<HttpRequestMessage> createRequest, string description, bool allowNotFound = false, bool retryTransientErrors = true, TimeSpan? timeout = null)
    {
        var requestTimeout = timeout ?? RequestTimeout;
        for (var attempt = 0; ; attempt++)
        {
            if (Requests >= _maxRequests)
            {
                throw new VirusTotalScanAbortedException(
                    $"Reached the budget of {_maxRequests} VirusTotal API requests; aborting so we don't exhaust the daily quota. " +
                    "Re-run with a larger --VirusTotalMaxRequests if this is expected");
            }

            if (DateTimeOffset.UtcNow >= _deadline)
            {
                throw new VirusTotalScanAbortedException(
                    $"Reached the scan deadline of {_deadline:u}; aborting so the report is written before the job times out");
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
                using var cts = new CancellationTokenSource(requestTimeout);
                response = await _http.SendAsync(request, cts.Token);
            }
            catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException)
            {
                var isTimeout = ex is TaskCanceledException;
                var message = isTimeout ? $"{description} timed out after {requestTimeout}" : $"{description} failed: {ex.Message}";
                var backoff = TimeSpan.FromSeconds(30);
                if (!retryTransientErrors)
                {
                    throw new VirusTotalTransientException(message, backoff, isTimeout);
                }

                if (attempt < MaxRetries)
                {
                    Logger.Warning("  {Error}, retrying in {Backoff}", message, backoff);
                    await Task.Delay(backoff);
                    continue;
                }

                throw new VirusTotalException(message);
            }

            using (response)
            {
                var body = await response.Content.ReadAsStringAsync();
                var detail = body.Length > 500 ? body[..500] : body;
                var message = $"{description} failed with HTTP {(int)response.StatusCode}: {detail}";

                // We pace requests to stay under the per-minute limit, so a second 429 in a row almost certainly
                // means the daily quota is used up (VirusTotal returns the same error for both). Retrying would
                // then just waste time until the scan deadline, so stop instead.
                if (response.StatusCode == HttpStatusCode.TooManyRequests)
                {
                    if (++_consecutiveRateLimits >= 2)
                    {
                        throw new VirusTotalScanAbortedException(
                            $"{message}. VirusTotal rate-limited two requests in a row, so the daily quota is probably used up; aborting");
                    }
                }
                else
                {
                    _consecutiveRateLimits = 0;
                }

                if (response.IsSuccessStatusCode)
                {
                    try
                    {
                        using var doc = JsonDocument.Parse(string.IsNullOrEmpty(body) ? "{}" : body);
                        return doc.RootElement.Clone();
                    }
                    catch (JsonException ex)
                    {
                        throw new VirusTotalException($"{description} returned a response that isn't valid JSON: {ex.Message}");
                    }
                }

                if (response.StatusCode == HttpStatusCode.NotFound && allowNotFound)
                {
                    return null;
                }

                // 429 = QuotaExceededError (per-minute) or TooManyRequests; 5xx = transient
                if (response.StatusCode == HttpStatusCode.TooManyRequests || (int)response.StatusCode >= 500)
                {
                    var backoff = TimeSpan.FromSeconds(60 * (attempt + 1));
                    if (!retryTransientErrors)
                    {
                        throw new VirusTotalTransientException(message, backoff, isTimeout: false);
                    }

                    if (attempt < MaxRetries)
                    {
                        Logger.Warning("  {Error}, retrying in {Backoff}", message, backoff);
                        await Task.Delay(backoff);
                        continue;
                    }
                }

                throw new VirusTotalException(message);
            }
        }
    }
}
