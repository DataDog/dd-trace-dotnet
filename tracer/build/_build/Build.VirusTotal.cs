using System;
using System.IO;
using System.Linq;
using Nuke.Common;
using Nuke.Common.IO;
using Nuke.Common.Tooling;
using VirusTotal;
using Logger = Serilog.Log;

partial class Build
{
    [Parameter("The VirusTotal API key. If not provided, it is read from Vault using the CI Identities client (only works in trusted CI jobs)", Name = "VT_API_KEY")]
    readonly string VirusTotalApiKey;

    [Parameter("Scan the binaries inside each .nupkg/.zip individually instead of the archive itself. Uses much more of the daily quota, so raise --VirusTotalMaxRequests too")]
    readonly bool VirusTotalExpand;

    [Parameter("The maximum number of VirusTotal API requests to make before aborting. Default 60")]
    readonly int VirusTotalMaxRequests = 60;

    [Parameter("Optional JSON file of triaged false positives: [{\"engine\": \"...\", \"sha256\": \"...\", \"reason\": \"...\"}]")]
    readonly AbsolutePath VirusTotalIgnoreFile;

    Target ScanVirusTotal => _ => _
        .Description(
            "Uploads every file in <ArtifactsDirectory>/virustotal-scan (artifacts/output/virustotal-scan by default) to VirusTotal, writes a JUnit report to <ArtifactsDirectory>/virustotal, and fails if any engine flags a file or a file could not be scanned")
        .Executes(async () =>
        {
            var virusTotalScanDirectory = ArtifactsDirectory / "virustotal-scan";
            var virusTotalReportPath = ArtifactsDirectory / "virustotal" / "vt-junit.xml";

            var files = virusTotalScanDirectory.GlobFiles("*");
            if (files.Count == 0)
            {
                throw new Exception($"No files found to scan in {virusTotalScanDirectory}");
            }

            var apiKey = !string.IsNullOrWhiteSpace(VirusTotalApiKey)
                ? VirusTotalApiKey.Trim()
                : GetVirusTotalApiKeyFromVault();

            var scanner = new VirusTotalScanner(
                apiKey,
                VirusTotalMaxRequests,
                VirusTotalIgnoreFile,
                expandDirectory: VirusTotalExpand ? TemporaryDirectory / "virustotal-expand" : null);

            if (!await scanner.Scan(files, virusTotalReportPath))
            {
                throw new Exception("VirusTotal scan failed: detections were found or some files could not be scanned. See the JUnit report for details");
            }

            static string GetVirusTotalApiKeyFromVault()
            {
                // The key lives in Vault at kv/ci/datadog/dd-trace-dotnet/trusted-jobs/virustotal (field api_key) and in 1Password.
                // Only "trusted" CI jobs (pipelines on master) can read it and depend on client being provided at the path below.
                const string virusTotalVaultSecretPath = "virustotal";
                const string virusTotalVaultSecretField = "api_key";
                const string ciIdentitiesClientPath = "c:/devtools/ci-identities-gitlab-job-client.exe";

                if (!File.Exists(ciIdentitiesClientPath))
                {
                    throw new Exception($"No VirusTotal API key was provided (set VT_API_KEY) and the CI Identities client was not found at {ciIdentitiesClientPath}");
                }

                // Never log the output: on success it's the API key
                var process = ProcessTasks.StartProcess(
                    ciIdentitiesClientPath,
                    $"secrets read {virusTotalVaultSecretPath} {virusTotalVaultSecretField}",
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
        });
}
