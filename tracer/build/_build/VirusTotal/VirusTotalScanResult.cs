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

    public List<string> Malicious { get; } = new();

    public List<string> Suspicious { get; } = new();

    public List<string> Ignored { get; } = new();

    public bool Failed => Error is not null || Malicious.Count > 0 || Suspicious.Count > 0;

    public string Url => $"{GuiBase}/{Sha256}";
}

internal class VirusTotalException(string message) : Exception(message);

internal sealed class VirusTotalBudgetExceededException(string message) : VirusTotalException(message);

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
