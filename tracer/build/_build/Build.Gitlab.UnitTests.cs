using System;
using System.IO;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Text;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;
using Nuke.Common;
using Nuke.Common.IO;
using Logger = Serilog.Log;

partial class Build
{
    [Parameter("JSON list of changed files captured from the GitLab runner checkout")]
    readonly AbsolutePath GitlabChangedFiles;

    AbsolutePath GitlabUnitTestsOutputDirectory => RootDirectory / ".gitlab" / "generated";

    Target ConfigureGitlabCiVisibility => _ => _
        .Unlisted()
        .Before(RunManagedUnitTests)
        .Executes(async () =>
        {
            var oidcToken = Environment.GetEnvironmentVariable("DD_STS_OIDC_TOKEN");
            Environment.SetEnvironmentVariable("DD_STS_OIDC_TOKEN", null);
            if (!string.IsNullOrWhiteSpace(Environment.GetEnvironmentVariable("DD_LOGGER_DD_API_KEY")))
            {
                return;
            }

            if (string.IsNullOrWhiteSpace(oidcToken))
            {
                throw new InvalidOperationException("CI Visibility credentials are required: DD_STS_OIDC_TOKEN is unavailable");
            }

            try
            {
                using var client = new HttpClient { Timeout = TimeSpan.FromSeconds(60) };
                client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", oidcToken);
                using var response = await client.GetAsync("https://dd-sts.us1.ddbuild.io/sts/datadog/exchange?policy=apm-sdks-api-key");
                response.EnsureSuccessStatusCode();
                var result = JObject.Parse(await response.Content.ReadAsStringAsync());
                var apiKey = result["api_key"];
                if (apiKey?.Type != JTokenType.String || string.IsNullOrWhiteSpace((string)apiKey))
                {
                    throw new InvalidOperationException();
                }

                Environment.SetEnvironmentVariable("DD_LOGGER_DD_API_KEY", (string)apiKey);
            }
            catch
            {
                // Do not include HTTP/JSON exception details, which could contain credentials.
                throw new InvalidOperationException("CI Visibility credential exchange failed or returned an invalid API key");
            }

            Logger.Information("CI Visibility API key configured using dd-sts");
        });

    Target GenerateGitlabIntegrationTestsPipelines => _ => _
        .Unlisted()
        .Requires(() => GitlabChangedFiles)
        .Executes(() =>
        {
            var changedFiles = JsonConvert.DeserializeObject<string[]>(File.ReadAllText(GitlabChangedFiles))
                            ?? throw new InvalidOperationException("The GitLab changed-file list is missing");
            var includeAll = IncludeAllTestFrameworks || RequiresThoroughTesting(changedFiles);
            GenerateConditionVariables(changedFiles, publishToAzure: false);

            WriteGitlabMacosUnitTestsPipeline(GetTestingFrameworks(PlatformFamily.OSX, isArm64: false, includeAllFrameworks: includeAll));
            WriteGitlabWindowsIntegrationTestsPipeline(GetTestingFrameworks(PlatformFamily.Windows, isArm64: false, includeAllFrameworks: includeAll));
            WriteGitlabLinuxIntegrationTestsPipeline(GetLinuxX64IntegrationTestPlatformMatrix(includeAll));
            WriteGitlabLinuxIntegrationTestsPipeline(GetLinuxArm64IntegrationTestPlatformMatrix(includeAll), isArm64: true);
        });

    Target WriteGitlabUnitTestsBaseBranch => _ => _
        .Unlisted()
        .Executes(() =>
        {
            var outputDirectory = GitlabUnitTestsOutputDirectory;
            Directory.CreateDirectory(outputDirectory);
            File.WriteAllText(outputDirectory / "base-branch.txt", TestComparisonBranch);
        });

    Target GenerateGitlabUnitTestsPipelines => _ => _
        .Unlisted()
        .Requires(() => GitlabChangedFiles)
        .Executes(() =>
        {
            var changedFiles = JsonConvert.DeserializeObject<string[]>(File.ReadAllText(GitlabChangedFiles))
                            ?? throw new InvalidOperationException("The GitLab changed-file list is missing");
            var includeAll = IncludeAllTestFrameworks || RequiresThoroughTesting(changedFiles);
            var outputDirectory = GitlabUnitTestsOutputDirectory;
            Directory.CreateDirectory(outputDirectory);

            WritePipeline("windows", PlatformFamily.Windows, isArm64: false);
            WritePipeline("linux", PlatformFamily.Linux, isArm64: false);
            WritePipeline("linux-arm64", PlatformFamily.Linux, isArm64: true);

            void WritePipeline(string name, PlatformFamily platform, bool isArm64)
            {
                var template = platform == PlatformFamily.Windows ? "windows" : "linux";
                var yaml = new StringBuilder($"include:\n  - local: .gitlab/{template}-unit-tests-child.yml\n\nstages:\n  - test\n\n");
                foreach (var framework in GetTestingFrameworks(platform, isArm64, includeAll))
                {
                    if (platform == PlatformFamily.Windows)
                    {
                        AppendJob($"unit-tests-windows:{framework}", ".windows-unit-test", framework);
                    }
                    else
                    {
                        var architecture = isArm64 ? "arm64" : "x64";
                        AppendJob($"unit-tests-linux-{architecture}:{framework}", $".linux-unit-test-{architecture}-glibc", framework);
                        AppendJob($"unit-tests-linux-musl-{architecture}:{framework}", $".linux-unit-test-{architecture}-musl", framework);
                    }
                }

                var output = outputDirectory / $"{name}-unit-tests.yml";
                File.WriteAllText(output, yaml.ToString());
                Logger.Information("Generated {Path} (all frameworks: {IncludeAll})", output, includeAll);

                void AppendJob(string job, string extends, TargetFramework framework)
                {
                    yaml.AppendLine($"\"{job}\":");
                    yaml.AppendLine($"  extends: {extends}");
                    yaml.AppendLine("  variables:");
                    yaml.AppendLine($"    FRAMEWORK: \"{framework}\"");
                }
            }
        });
}
