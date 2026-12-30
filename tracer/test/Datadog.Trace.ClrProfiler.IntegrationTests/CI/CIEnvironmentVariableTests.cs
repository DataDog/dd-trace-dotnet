// <copyright file="CIEnvironmentVariableTests.cs" company="Datadog">
// Unless explicitly stated otherwise all files in this repository are licensed under the Apache 2 License.
// This product includes software developed at Datadog (https://www.datadoghq.com/). Copyright 2017 Datadog, Inc.
// </copyright>

using System;
using System.Collections;
using System.Collections.Generic;
using System.IO;
using System.Reflection;
using System.Text.RegularExpressions;
using Datadog.Trace.Ci;
using Datadog.Trace.Ci.CiEnvironment;
using Datadog.Trace.Ci.Tags;
using Datadog.Trace.Configuration;
using FluentAssertions;
using Newtonsoft.Json;
using Xunit;
using Xunit.Abstractions;

namespace Datadog.Trace.ClrProfiler.IntegrationTests.CI
{
    [CollectionDefinition(nameof(CIEnvironmentVariableTests), DisableParallelization = true)]
    [Collection(nameof(CIEnvironmentVariableTests))]
    [Trait("Area", "CIVisibility")]
    public class CIEnvironmentVariableTests
    {
        private IDictionary _originalEnvVars;

        public CIEnvironmentVariableTests()
        {
            _originalEnvVars = Environment.GetEnvironmentVariables();
        }

        public static IEnumerable<object[]> GetJsonItems()
        {
            // Check if the CI\Data folder exists.
            var jsonFolder = DataHelpers.GetCiDataDirectory();

            // JSON file path
            foreach (var filePath in Directory.EnumerateFiles(jsonFolder, "*.json", SearchOption.TopDirectoryOnly))
            {
                var name = Path.GetFileNameWithoutExtension(filePath);
                var content = File.ReadAllText(filePath);
                var jsonObject = JsonConvert.DeserializeObject<Dictionary<string, string>[][]>(content);
                if (jsonObject is not null)
                {
                    yield return [new JsonDataItem(name, jsonObject)];
                }
            }
        }

        [InlineData("git@github.com:DataDog/dd-trace-dotnet.git", true)]
        [InlineData("git@git@hub.com:DataDog/dd-trace-dotnet.git", false)]
        [InlineData("git@git/hub.com:DataDog/dd-trace-dotnet.git", false)]
        [InlineData("git@git$hub.com:DataDog/dd-trace-dotnet.git", false)]
        [InlineData("github.com:DataDog/dd-trace-dotnet.git", false)]
        [InlineData("https://github.com/DataDog/dd-trace-dotnet.git", true)]
        [InlineData("https://github.com/DataDog/dd-trace-dotnet", true)]
        [InlineData("git@gitlab.com:gitlab-org/gitlab.git", true)]
        [InlineData("https://gitlab.com/gitlab-org/gitlab.git", true)]
        [SkippableTheory]
        public void RepositoryPattern(string value, bool expected)
        {
            Assert.Equal(expected, Regex.Match(value, CIEnvironmentValues.RepositoryUrlPattern).Length == value.Length);
        }

        [InlineData(null, null)]
        [InlineData("", "")]
        [InlineData("Hello World", "Hello World")]
        [InlineData("user@host", "user@host")]
        [InlineData("https://username@github.com/username/repository.git", "https://github.com/username/repository.git")]
        [InlineData("https://username:password@github.com/username/repository.git", "https://github.com/username/repository.git")]
        [InlineData("user@host:path/to/repo", "user@host:path/to/repo")]
        [InlineData("ssh://user@host:path/to/repo", "ssh://host:path/to/repo")]
        [InlineData("ssh://user@host:23/path/to/repo", "ssh://host:23/path/to/repo")]
        [InlineData("ftp://user@host:23/path/to/repo", "ftp://host:23/path/to/repo")]
        [SkippableTheory]
        public void CleanSensitiveDataFromRepositoryUrl(string value, string expected)
        {
            CIEnvironmentValues.RemoveSensitiveInformationFromUrl(value).Should().Be(expected);
        }

        [SkippableTheory]
        [MemberData(nameof(GetJsonItems))]
        public void CheckEnvironmentVariables(JsonDataItem jsonData)
        {
            var context = new SpanContext(null, null, null);
            var time = DateTimeOffset.UtcNow;
            var testIndex = -1;
            foreach (var testItem in jsonData.Data)
            {
                var envData = testItem[0];
                var spanData = testItem[1];
                testIndex++;

                var span = new Span(context, time);
                CIEnvironmentValues.Create(envData).DecorateSpan(span);

                foreach (var spanDataItem in spanData)
                {
                    var value = span.Tags.GetTag(spanDataItem.Key);

                    /* Due date parsing and DateTimeOffset.ToString() we need to remove
                     * The fraction of a second part from the actual value.
                     *     Expected: 2021-07-21T11:43:07-04:00
                     *     Actual:   2021-07-21T11:43:07.000-04:00
                     */
                    if (spanDataItem.Key.Contains(".date"))
                    {
                        if (jsonData.Name == "usersupplied")
                        {
                            // We cannot compare dates on the usersupplied json file.
                            continue;
                        }

                        if (spanDataItem.Value.Contains("usersupplied"))
                        {
                            // We cannot parse non datetime data.
                            continue;
                        }

                        value = value.Replace(".000", string.Empty);
                    }

                    if (spanDataItem.Key == CommonTags.CINodeLabels)
                    {
                        var labelsExpected = Datadog.Trace.Vendors.Newtonsoft.Json.JsonConvert.DeserializeObject<string[]>(
                            spanDataItem.Value);
                        Array.Sort(labelsExpected);

                        var labelsActual =
                            Datadog.Trace.Vendors.Newtonsoft.Json.JsonConvert.DeserializeObject<string[]>(value);
                        Array.Sort(labelsActual);

                        labelsActual.Should().Equal(labelsExpected);
                        continue;
                    }

                    value.Should().Be(spanDataItem.Value, $"for {jsonData.Name}[{testIndex}]\\{spanDataItem.Key}");
                }
            }
        }

        [SkippableFact]
        public void GithubEventJsonTest()
        {
            var reloadEnvironmentData = typeof(CIEnvironmentValues).GetMethod("ReloadEnvironmentData", BindingFlags.Instance | BindingFlags.NonPublic);

            // Check if the CI\Data folder exists.
            var ciDataFolder = DataHelpers.GetCiDataDirectory();

            // JSON file path
            var jsonFile = Path.Combine(ciDataFolder, "githubevent", "github-event.json");

            // Let's test the github-event.json load and check the values first.
            var githubEnvVars = new GithubActionsEnvironmentValues<DictionaryValuesProvider>(
                new DictionaryValuesProvider(
                    new Dictionary<string, string>
                    {
                        [PlatformKeys.Ci.GitHub.EventPath] = jsonFile,
                    }));

            reloadEnvironmentData?.Invoke(githubEnvVars, null);
            githubEnvVars.HeadCommit.Should().Be("df289512a51123083a8e6931dd6f57bb3883d4c4");
            githubEnvVars.PrBaseHeadCommit.Should().Be("52e0974c74d41160a03d59ddc73bb9f5adab054b");
            githubEnvVars.PrBaseBranch.Should().Be("main");
            githubEnvVars.PrNumber.Should().Be("1");

            // Let's test now the `GITHUB_BASE_REF` environment variable.
            githubEnvVars = new GithubActionsEnvironmentValues<DictionaryValuesProvider>(
                new DictionaryValuesProvider(
                    new Dictionary<string, string>
                    {
                        [PlatformKeys.Ci.GitHub.BaseRef] = "my-custom-branch",
                    }));

            reloadEnvironmentData?.Invoke(githubEnvVars, null);
            githubEnvVars.PrBaseBranch.Should().Be("my-custom-branch");
        }

        [SkippableFact]
        public void GithubJobIdFromEnvironmentVariableTest()
        {
            var reloadEnvironmentData = typeof(CIEnvironmentValues).GetMethod("ReloadEnvironmentData", BindingFlags.Instance | BindingFlags.NonPublic);

            // Test with JOB_CHECK_RUN_ID set
            var githubEnvVars = new GithubActionsEnvironmentValues<DictionaryValuesProvider>(
                new DictionaryValuesProvider(
                    new Dictionary<string, string>
                    {
                        [PlatformKeys.Ci.GitHub.Sha] = "abc123",
                        [PlatformKeys.Ci.GitHub.Repository] = "owner/repo",
                        [PlatformKeys.Ci.GitHub.RunId] = "98765",
                        [PlatformKeys.Ci.GitHub.Job] = "build-job",
                        [PlatformKeys.Ci.GitHub.JobCheckRunId] = "12345678901",
                    }));

            reloadEnvironmentData?.Invoke(githubEnvVars, null);

            githubEnvVars.JobId.Should().Be("12345678901");
            githubEnvVars.JobName.Should().Be("build-job");
            githubEnvVars.JobUrl.Should().Contain("/actions/runs/98765/job/12345678901");
        }

        [SkippableFact]
        public void GithubJobIdFallbackTest()
        {
            var reloadEnvironmentData = typeof(CIEnvironmentValues).GetMethod("ReloadEnvironmentData", BindingFlags.Instance | BindingFlags.NonPublic);

            // Test without JOB_CHECK_RUN_ID - should fall back to GITHUB_JOB
            var githubEnvVars = new GithubActionsEnvironmentValues<DictionaryValuesProvider>(
                new DictionaryValuesProvider(
                    new Dictionary<string, string>
                    {
                        [PlatformKeys.Ci.GitHub.Sha] = "abc123",
                        [PlatformKeys.Ci.GitHub.Repository] = "owner/repo",
                        [PlatformKeys.Ci.GitHub.RunId] = "98765",
                        [PlatformKeys.Ci.GitHub.Job] = "build-job",
                    }));

            reloadEnvironmentData?.Invoke(githubEnvVars, null);

            githubEnvVars.JobId.Should().Be("build-job");
            githubEnvVars.JobName.Should().Be("build-job");
            githubEnvVars.JobUrl.Should().Contain("/commit/abc123/checks");
        }

        [SkippableFact]
        public void GithubDiagnosticsFileExtractionTest()
        {
            var githubEnvVars = new GithubActionsEnvironmentValues<DictionaryValuesProvider>(
                new DictionaryValuesProvider(new Dictionary<string, string>()));

            // Create a temp file with valid JSON content matching the GitHub Actions diagnostics format
            var tempFile = Path.GetTempFileName();
            try
            {
                var validJsonContent =
                    """
                    {
                        "inputs": { "t": 2 },
                        "job": {
                            "t": 2,
                            "d": [
                                { "k": "check_run_id", "v": 55411116365.0 }
                            ]
                        },
                        "matrix": null
                    }
                    """;
                File.WriteAllText(tempFile, validJsonContent);

                var result = githubEnvVars.TryExtractJobIdFromFileTest(tempFile, out var jobId);
                result.Should().BeTrue("the file contains valid check_run_id");
                jobId.Should().Be("55411116365", "the extracted job ID should match");
            }
            finally
            {
                File.Delete(tempFile);
            }
        }

        [SkippableFact]
        public void GithubDiagnosticsFileSizeLimitTest()
        {
            var githubEnvVars = new GithubActionsEnvironmentValues<DictionaryValuesProvider>(
                new DictionaryValuesProvider(new Dictionary<string, string>()));

            var tryExtractJobIdFromFile = typeof(GithubActionsEnvironmentValues<DictionaryValuesProvider>)
                .GetMethod("TryExtractJobIdFromFile", BindingFlags.Instance | BindingFlags.NonPublic);

            // Create a temp file larger than 10MB to test the file size limit
            var tempFile = Path.GetTempFileName();
            try
            {
                const long fileSizeBytes = 11 * 1024 * 1024; // 11MB, over the 10MB limit
                using (var fs = new FileStream(tempFile, FileMode.Create))
                {
                    fs.SetLength(fileSizeBytes);
                }

                // Invoke the private method using reflection
                var parameters = new object[] { tempFile, null };
                var result = (bool)tryExtractJobIdFromFile?.Invoke(githubEnvVars, parameters);

                result.Should().BeFalse("files larger than 10MB should be skipped");
                parameters[1].Should().BeNull("no job ID should be extracted from oversized files");
            }
            finally
            {
                File.Delete(tempFile);
            }
        }

        [SkippableFact]
        public void GithubDiagnosticsFileTextFallbackTest()
        {
            var githubEnvVars = new GithubActionsEnvironmentValues<DictionaryValuesProvider>(
                new DictionaryValuesProvider(new Dictionary<string, string>()));

            var tryExtractJobIdFromFile = typeof(GithubActionsEnvironmentValues<DictionaryValuesProvider>)
                .GetMethod("TryExtractJobIdFromFile", BindingFlags.Instance | BindingFlags.NonPublic);

            // Create a temp file with log content that has embedded JSON (not pure JSON)
            var tempFile = Path.GetTempFileName();
            try
            {
                var logContent = @"[2024-01-15 10:30:45Z INFO] Starting job execution
Some random log line here
{""k"": ""check_run_id"", ""v"": 98765432101}
[2024-01-15 10:30:46Z INFO] Job completed";
                File.WriteAllText(tempFile, logContent);

                // Invoke the private method using reflection
                var parameters = new object[] { tempFile, null };
                var result = (bool)tryExtractJobIdFromFile?.Invoke(githubEnvVars, parameters);

                result.Should().BeTrue("the text fallback should extract check_run_id from embedded JSON");
                parameters[1].Should().Be("98765432101", "the extracted job ID should match");
            }
            finally
            {
                File.Delete(tempFile);
            }
        }

        [Theory]
        [InlineData("""{"k":"check_run_id","v":123}""", "123")]
        [InlineData("{ \"k\" :\n \"check_run_id\"\t,\r\n \"v\" : 456 }", "456")]
        [InlineData("""{"k": "check_run_id", "v": 789.0}""", "789")]
        [InlineData("""{"k": "other", "v": 1} {"k": "check_run_id", "v": 2}""", "2")]
        [InlineData("""{"k": "check_run_id", "v": "x"} {"k": "check_run_id", "v": 3}""", "3")] // the first one has no digits
        [InlineData("""{"x": "check_run_id", "v": 4} {"k": "check_run_id", "v": 5}""", "5")] // the first one has no "k"
        public void GithubCheckRunIdTextSearch_ReturnsTheFirstMatch(string content, string expected)
        {
            GithubActionsEnvironmentValues<DictionaryValuesProvider>.TryExtractFromText(content, out var jobId).Should().BeTrue();
            jobId.Should().Be(expected);
        }

        [Theory]
        [InlineData("")]
        [InlineData("\"check_run_id\"")]
        [InlineData("""{"k": "check_run_id"}""")]
        [InlineData("""{"k": "check_run_id", "v": }""")]
        [InlineData("""{"k": "check_run_id" "v": 1}""")]
        [InlineData("""{"k" "check_run_id", "v": 1}""")]
        [InlineData("""{"K": "check_run_id", "v": 1}""")]
        public void GithubCheckRunIdTextSearch_ReturnsFalseWhenNotFound(string content)
        {
            GithubActionsEnvironmentValues<DictionaryValuesProvider>.TryExtractFromText(content, out var jobId).Should().BeFalse();
            jobId.Should().BeNull();
        }

        /*
         *  Test matrix
         *  ───────────
         *  1.   refs/heads/tags/<tag>     → <tag>
         *  2.   refs/heads/<branch>       → <branch>
         *  3.   refs/tags/<tag>           → <tag>
         *  4.   refs/<anything>           → <anything>
         *  5.   origin/tags/<tag>         → <tag>
         *  6.   origin/<branch>           → <branch>
         *  7.   Empty / null input        → Pass-through
         *  8.   No known prefix           → Pass-through (including a known prefix that isn't at the start)
         */

        [Theory]
        // refs/heads/tags/…
        [InlineData("refs/heads/tags/v1.0.0",         "v1.0.0")]
        [InlineData("refs/heads/tags/release-2025",   "release-2025")]

        // refs/heads/…
        [InlineData("refs/heads/main",                "main")]
        [InlineData("refs/heads/feature/add-login",   "feature/add-login")]

        // refs/tags/…
        [InlineData("refs/tags/v2.3.4",               "v2.3.4")]

        // refs/…
        [InlineData("refs/release/2025-07-21",        "release/2025-07-21")]

        // origin/tags/…
        [InlineData("origin/tags/v3.0.0-beta",        "v3.0.0-beta")]

        // origin/…
        [InlineData("origin/hotfix-42",               "hotfix-42")]

        // Edge & negative cases
        [InlineData("",                              "")]          // empty input
        [InlineData(null,                            null)]         // null input
        [InlineData("foo/bar",                       "foo/bar")]    // no known prefix → passthrough
        [InlineData("feature/refs/tags/v1",          "feature/refs/tags/v1")]  // prefix not at the start → passthrough
        [InlineData("my-origin/v1",                  "my-origin/v1")]
        [InlineData("refs/tags/  ",                  "")]           // whitespace-only name → empty
        [InlineData("refs/heads/",                   "")]
        public void CleanTagValue_Should_Return_Expected_Result(string input, string expected)
        {
            var actual = CIEnvironmentValues.CleanTagValue(input);
            actual.Should().Be(expected);
        }

        /*
         *  Test matrix
         *  ───────────
         *  1. refs/heads/tags/<tag>      → tag only
         *  2. refs/heads/<branch>        → branch only
         *  3. refs/tags/<tag>            → tag only
         *  4. refs/<anything>            → branch only
         *  5. origin/tags/<tag>          → tag only
         *  6. origin/<branch>            → branch only
         *  7. Empty / null input         → pass-through
         *  8. No known prefix            → pass-through (branch untouched, tag null)
         */

        [Theory]
        // refs/heads/tags/…
        [InlineData("refs/heads/tags/v1.0.0",            "",               "v1.0.0")]
        [InlineData("refs/heads/tags/release-2025",      "",               "release-2025")]

        // refs/heads/…
        [InlineData("refs/heads/main",                   "main",          "")]
        [InlineData("refs/heads/feature/add-login",      "feature/add-login", "")]

        // refs/tags/…
        [InlineData("refs/tags/v2.3.4",                  "",               "v2.3.4")]

        // refs/…
        [InlineData("refs/release/2025-07-21",           "release/2025-07-21", "")]

        // origin/tags/…
        [InlineData("origin/tags/v3.0.0-beta",           "",               "v3.0.0-beta")]

        // origin/…
        [InlineData("origin/hotfix-42",                  "hotfix-42",     "")]

        // Edge & negative cases
        [InlineData("",                                   "",              null)]    // empty input
        [InlineData(null,                                 null,            null)]    // null input
        [InlineData("foo/bar",                            "foo/bar",       null)]    // no known prefix
        [InlineData("feature/refs/heads/main",            "feature/refs/heads/main", null)] // prefix not at the start
        [InlineData("my-origin/main",                     "my-origin/main", null)]
        [InlineData("refs/heads/  ",                      "",              "")]      // whitespace-only name → empty
        [InlineData("origin/tags/ ",                      "",              "")]
        public void CleanBranchValue_Should_Return_Expected(string input, string expectedBranch, string expectedTag)
        {
            var result = CIEnvironmentValues.CleanBranchValue(input);
            result.Item1.Should().Be(expectedBranch);   // branch
            result.Item2.Should().Be(expectedTag);      // tag
        }

        public class JsonDataItem : IXunitSerializable
        {
            public JsonDataItem()
            {
            }

            internal JsonDataItem(string name, Dictionary<string, string>[][] data)
            {
                Name = name;
                Data = data;
            }

            internal string Name { get; private set; }

            internal Dictionary<string, string>[][] Data { get; private set; }

            private string DataString
            {
                get => JsonConvert.SerializeObject(Data) ?? string.Empty;
                set
                {
                    if (!string.IsNullOrEmpty(value))
                    {
                        Data = JsonConvert.DeserializeObject<Dictionary<string, string>[][]>(value);
                    }
                }
            }

            public void Deserialize(IXunitSerializationInfo info)
            {
                Name = info.GetValue<string>(nameof(Name));
                DataString = info.GetValue<string>(nameof(Data));
            }

            public void Serialize(IXunitSerializationInfo info)
            {
                info.AddValue(nameof(Name), Name);
                info.AddValue(nameof(Data), DataString);
            }

            public override string ToString() => $"Name={Name}";
        }
    }
}
