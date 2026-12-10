// <copyright file="FileTestOptimizationClient.cs" company="Datadog">
// Unless explicitly stated otherwise all files in this repository are licensed under the Apache 2 License.
// This product includes software developed at Datadog (https://www.datadoghq.com/). Copyright 2017 Datadog, Inc.
// </copyright>

#nullable enable
using System;
using System.Diagnostics.CodeAnalysis;
using System.IO;
using System.Security.Cryptography;
using System.Text;
using System.Threading.Tasks;
using Datadog.Trace.Ci.Coverage.Backfill;
using Datadog.Trace.Logging;
using Datadog.Trace.Util;
using Datadog.Trace.Util.Json;
using Datadog.Trace.Vendors.Newtonsoft.Json;

namespace Datadog.Trace.Ci.Net;

internal sealed class FileTestOptimizationClient : ITestOptimizationClient
{
    private static readonly IDatadogLogger Log = DatadogLogging.GetLoggerFor(typeof(FileTestOptimizationClient));
    private static readonly SHA256 Hasher = SHA256.Create();
    private readonly ITestOptimizationClient _testOptimizationClient;
    private readonly ITestOptimization _testOptimization;
    private readonly string _cacheFolder;

    /// <summary>
    /// Hash of the configurations sent with the settings, known-tests and skippable-tests requests.
    /// Every process of a run shares the cache folder, but they don't all run on the same runtime: `dotnet test`
    /// runs on the SDK runtime and each testhost on its target framework runtime. Responses to requests that carry
    /// the runtime are only reused by processes that would send the same configurations.
    /// It's only empty when <see cref="_cacheFolder"/> is empty too, which disables the cache, so a key built
    /// from an empty hash is never read or written.
    /// </summary>
    private readonly string _requestConfigurationsHash;

    /// <summary>
    /// Initializes a new instance of the <see cref="FileTestOptimizationClient"/> class.
    /// </summary>
    /// <param name="testOptimizationClient">Client used when the response isn't cached yet.</param>
    /// <param name="testOptimization">Test Optimization instance that owns the run folder.</param>
    /// <param name="requestConfigurations">Configurations the wrapped client sends for the current process.</param>
    internal FileTestOptimizationClient(ITestOptimizationClient testOptimizationClient, ITestOptimization testOptimization, TestsConfigurations requestConfigurations)
    {
        _testOptimizationClient = testOptimizationClient;
        _testOptimization = testOptimization;

        string cacheFolder;
        string requestConfigurationsHash;
        try
        {
            var values = testOptimization.CIValues;
            var salt = values.Branch + values.Commit + values.WorkspacePath + testOptimization.Settings.TestSessionName;
            lock (Hasher)
            {
                var hash = Hasher.ComputeHash(Encoding.UTF8.GetBytes(salt));
                salt = StringUtil.ToLowerInvariant(BitConverter.ToString(hash));
            }

            requestConfigurationsHash = Sha256Helper.ComputeHashAsHexString(JsonHelper.SerializeObject(requestConfigurations));

            var runFolder = CoverageBackfillDataStore.GetOrCreateRunFolder(testOptimization);
            cacheFolder = Path.Combine(runFolder, salt, "http");
            if (!Directory.Exists(cacheFolder))
            {
                Directory.CreateDirectory(cacheFolder);
            }
        }
        catch (Exception ex)
        {
            cacheFolder = string.Empty;
            requestConfigurationsHash = string.Empty;
            Log.Warning(ex, "FileTestOptimizationClient: error creating the cache folder, disabling cache.");
        }

        _cacheFolder = cacheFolder;
        _requestConfigurationsHash = requestConfigurationsHash;
    }

    public async Task<TestOptimizationClient.SettingsResponse> GetSettingsAsync(bool skipFrameworkInfo = false)
    {
        using var cd = CodeDuration.Create();

        // Without framework info the request doesn't carry the runtime, so the response stays shared
        // and the children of `dd-trace ci run` can reuse the one the runner already requested.
        var key = skipFrameworkInfo ? "getSettings-true.json" : $"getSettings-false-{_requestConfigurationsHash}.json";

        if (TryReadPayload<TestOptimizationClient.SettingsResponse>(key, out var payload))
        {
            return payload;
        }

        var response = await _testOptimizationClient.GetSettingsAsync(skipFrameworkInfo).ConfigureAwait(false);
        if (response.RequireGit == false)
        {
            // we store the value if RequireGit is false (means that another settings request needs to be made with updated data)
            WritePayload(key, response);
        }

        return response;
    }

    public async Task<TestOptimizationClient.KnownTestsResponse> GetKnownTestsAsync()
    {
        using var cd = CodeDuration.Create();
        var key = $"getKnownTests-{_requestConfigurationsHash}.json";
        if (TryReadPayload<TestOptimizationClient.KnownTestsResponse>(key, out var payload))
        {
            return payload;
        }

        var response = await _testOptimizationClient.GetKnownTestsAsync().ConfigureAwait(false);
        WritePayload(key, response);
        return response;
    }

    public async Task<TestOptimizationClient.SearchCommitResponse> GetCommitsAsync()
    {
        using var cd = CodeDuration.Create();
        const string key = "getCommits.json";
        if (TryReadPayload<TestOptimizationClient.SearchCommitResponse>(key, out var payload))
        {
            return payload;
        }

        var response = await _testOptimizationClient.GetCommitsAsync().ConfigureAwait(false);
        WritePayload(key, response);
        return response;
    }

    public async Task<TestOptimizationClient.SkippableTestsResponse> GetSkippableTestsAsync(SkippableTestsRequestScope scope = default)
    {
        using var cd = CodeDuration.Create();
        var key = GetSkippableTestsCacheKey(scope);
        var bypassCache = ShouldBypassSkippableTestsCacheForCoverageBackfill(scope);
        if (!bypassCache && TryReadPayload<TestOptimizationClient.SkippableTestsResponse>(key, out var payload))
        {
            return payload;
        }

        var response = await _testOptimizationClient.GetSkippableTestsAsync(scope).ConfigureAwait(false);
        if (!bypassCache)
        {
            WritePayload(key, response);
        }

        return response;
    }

    public async Task<long> SendPackFilesAsync(string commitSha, string[]? commitsToInclude, string[]? commitsToExclude)
    {
        return await _testOptimizationClient.SendPackFilesAsync(commitSha, commitsToInclude, commitsToExclude).ConfigureAwait(false);
    }

    public async Task<long> UploadRepositoryChangesAsync()
    {
        return await _testOptimizationClient.UploadRepositoryChangesAsync().ConfigureAwait(false);
    }

    public async Task<TestOptimizationClient.TestManagementResponse> GetTestManagementTests()
    {
        using var cd = CodeDuration.Create();
        const string key = "getTestManagement.json";
        if (TryReadPayload<TestOptimizationClient.TestManagementResponse>(key, out var payload))
        {
            return payload!;
        }

        var response = await _testOptimizationClient.GetTestManagementTests().ConfigureAwait(false);
        WritePayload(key, response);
        return response;
    }

    /// <summary>
    /// Builds the file-cache key for the skippable-tests response without sharing responses across request scopes or configurations.
    /// </summary>
    /// <param name="scope">Skippable-tests request scope.</param>
    /// <returns>Cache file name for the supplied scope.</returns>
    private string GetSkippableTestsCacheKey(SkippableTestsRequestScope scope)
    {
        // The scope fingerprint already covers the request configurations.
        if (scope.HasFingerprint)
        {
            return $"getSkippableTests-{scope.Fingerprint}.json";
        }

        return $"getSkippableTests-{_requestConfigurationsHash}.json";
    }

    private bool TryReadPayload<T>(string name, [NotNullWhen(true)] out T? payload)
    {
        if (string.IsNullOrEmpty(_cacheFolder))
        {
            // cache is disabled.
            payload = default;
            return false;
        }

        try
        {
            var file = Path.Combine(_cacheFolder, name);
            if (File.Exists(file))
            {
                var value = File.ReadAllText(file);
                payload = JsonHelper.DeserializeObject<T>(value);
                Log.Debug("FileTestOptimizationClient: Loaded from: {File}", file);
                return payload is not null;
            }
        }
        catch (Exception ex)
        {
            Log.Warning(ex, "FileTestOptimizationClient: error on TryReadPayload.");
        }

        payload = default;
        return false;
    }

    private void WritePayload(string name, object value)
    {
        if (string.IsNullOrEmpty(_cacheFolder))
        {
            // cache is disabled.
            return;
        }

        try
        {
            var file = Path.Combine(_cacheFolder, name);
            Log.Debug("FileTestOptimizationClient: Writing to: {File}", file);
            File.WriteAllText(file, JsonHelper.SerializeObject(value));
        }
        catch (Exception ex)
        {
            Log.Warning(ex, "FileTestOptimizationClient: Error writing the cache file.");
        }
    }

    /// <summary>
    /// Gets whether the skippable-tests cache is unsafe because coverage backfill is required but no scoped fingerprint is available.
    /// </summary>
    /// <param name="scope">Skippable-tests request scope.</param>
    /// <returns>True when the request should bypass the shared cache.</returns>
    private bool ShouldBypassSkippableTestsCacheForCoverageBackfill(SkippableTestsRequestScope scope)
    {
        return CoverageBackfillCapability.IsCoverageBackfillRequired(_testOptimization.Settings) && !scope.HasFingerprint;
    }
}
