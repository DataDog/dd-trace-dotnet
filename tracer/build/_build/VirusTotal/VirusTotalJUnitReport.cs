using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json;
using System.Xml.Linq;
using Nuke.Common.IO;
using static Nuke.Common.IO.FileSystemTasks;

namespace VirusTotal;

internal static class VirusTotalJUnitReport
{
    public static void Write(IReadOnlyCollection<VirusTotalScanResult> results, AbsolutePath output, int requests)
    {
        var suite = new XElement(
            "testsuite",
            new XAttribute("name", "VirusTotal Scan"),
            new XAttribute("tests", results.Count),
            new XAttribute("failures", results.Count(r => r.Error is null && r.Failed)),
            new XAttribute("errors", results.Count(r => r.Error is not null)),
            new XAttribute("time", "0"),
            new XAttribute("timestamp", DateTime.UtcNow.ToString("yyyy-MM-ddTHH:mm:ssZ")),
            new XElement("properties", new XElement("property", new XAttribute("name", "vt.api_call_count"), new XAttribute("value", requests))),
            results.Select(CreateTestCase));

        EnsureExistingParentDirectory(output);
        new XDocument(new XElement("testsuites", suite)).Save(output);
    }

    static XElement CreateTestCase(VirusTotalScanResult result)
    {
        var signature = VirusTotalJson.GetAttribute(result.Report, "signature_info") is { ValueKind: JsonValueKind.Object } sig
                            ? VirusTotalJson.GetString(sig, "verified")
                            : null;
        var lines = new List<string>
        {
            $"File: {result.Name}",
            $"SHA256: {result.Sha256}",
            $"Report: {result.Url}",
            $"Reused existing analysis: {result.Reused}",
            $"Signature verified: {signature ?? "N/A"}",
            $"Analysis stats: {VirusTotalJson.GetAttribute(result.Report, "last_analysis_stats")?.GetRawText() ?? "{}"}",
        };

        if (result.Ignored.Count > 0)
        {
            lines.Add(string.Empty);
            lines.Add("Ignored detections:");
            lines.AddRange(result.Ignored);
        }

        var testCase = new XElement("testcase", new XAttribute("classname", "virustotal"), new XAttribute("name", result.Name), new XAttribute("time", "0"));
        if (result.Error is not null)
        {
            testCase.Add(new XElement("error", new XAttribute("message", "VirusTotal scan did not complete"), result.Error));
        }
        else if (result.Malicious.Count > 0 || result.Suspicious.Count > 0)
        {
            var detail = new[] { $"Detections: malicious={result.Malicious.Count} suspicious={result.Suspicious.Count}", string.Empty, "Malicious engines:" }
                        .Concat(result.Malicious)
                        .Concat(new[] { string.Empty, "Suspicious engines:" })
                        .Concat(result.Suspicious);
            testCase.Add(new XElement("failure", new XAttribute("message", "VirusTotal detections found"), string.Join("\n", detail)));
        }

        testCase.Add(new XElement("system-out", string.Join("\n", lines)));
        return testCase;
    }
}
