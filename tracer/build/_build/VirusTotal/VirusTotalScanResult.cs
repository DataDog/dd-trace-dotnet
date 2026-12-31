using System;
using System.Collections.Generic;
using System.Text.Json;

namespace VirusTotal;

internal sealed class VirusTotalScanResult(string name, string sha256)
{
    const string GuiBase = "https://www.virustotal.com/gui/file";

    public string Name { get; } = name;

    public string Sha256 { get; } = sha256;

    public JsonElement? Report { get; set; }

    public string Error { get; set; }

    public bool Reused { get; set; }

    public List<string> Malicious { get; } = [];

    public List<string> Suspicious { get; } = [];

    public List<string> Ignored { get; } = [];

    public bool HasDetections => Malicious.Count > 0 || Suspicious.Count > 0;

    public bool Failed => Error is not null || HasDetections;

    public string StatsText => VirusTotalJson.GetAttribute(Report, "last_analysis_stats")?.GetRawText() ?? "{}";

    public string Url => $"{GuiBase}/{Sha256}";
}

internal class VirusTotalException(string message) : Exception(message);

// Stops the whole scan (out of request budget or time), rather than failing a single file
internal sealed class VirusTotalScanAbortedException(string message) : VirusTotalException(message);

// A failure that may succeed if retried (network error, timeout, 429 or 5xx)
internal sealed class VirusTotalTransientException(string message, TimeSpan backoff, bool isTimeout) : VirusTotalException(message)
{
    public TimeSpan Backoff { get; } = backoff;

    public bool IsTimeout { get; } = isTimeout;
}

internal static class VirusTotalJson
{
    public static JsonElement? GetAttribute(JsonElement? report, string name)
        => report is { } r
        && r.TryGetProperty("attributes", out var attributes)
        && attributes.TryGetProperty(name, out var value)
               ? value
               : null;

    public static string GetString(JsonElement element, string name)
        => element.TryGetProperty(name, out var value) && value.ValueKind is not (JsonValueKind.Null or JsonValueKind.Undefined)
               ? value.ToString()
               : null;
}
