// <copyright file="SamplePackages.cs" company="Datadog">
// Unless explicitly stated otherwise all files in this repository are licensed under the Apache 2 License.
// This product includes software developed at Datadog (https://www.datadoghq.com/). Copyright 2017 Datadog, Inc.
// </copyright>

#nullable enable

using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using System.Xml.Linq;
using Newtonsoft.Json;
using Nuke.Common.Tooling;

namespace SupportedVersions;

/// <summary>
/// Reads the package versions that samples use when built with their defaults,
/// which is what CI jobs that don't run every package version test.
/// </summary>
internal sealed class SamplePackages
{
    private readonly ILookup<string, string> _projects;
    private readonly ConcurrentDictionary<string, Task<Evaluation>> _evaluations = new(StringComparer.OrdinalIgnoreCase);
    private readonly SemaphoreSlim _concurrency = new(Environment.ProcessorCount);

    public SamplePackages(string testApplicationsDirectory)
        => _projects = Directory.EnumerateFiles(testApplicationsDirectory, "*.csproj", SearchOption.AllDirectories)
                                .ToLookup(p => Path.GetFileNameWithoutExtension(p), StringComparer.OrdinalIgnoreCase);

    public bool Exists(string sample) => _projects.Contains(sample);

    /// <summary>
    /// Gets a sample's default $(ApiVersion), which PackageVersionsGeneratorDefinitions.json
    /// sets to its package version, or null when the sample doesn't define one.
    /// </summary>
    public async Task<string?> GetApiVersion(string sample, string framework, bool windows)
        => (await Evaluate(sample, framework, windows)).ApiVersion;

    /// <summary>
    /// Gets the version of a package that a sample directly references, or null when it doesn't.
    /// </summary>
    public async Task<string?> GetPackageVersion(string sample, string package, string framework, bool windows)
        => (await Evaluate(sample, framework, windows)).References.GetValueOrDefault(package);

    private Task<Evaluation> Evaluate(string sample, string framework, bool windows)
    {
        var project = _projects[sample].ToArray() switch
        {
            [var single] => single,
            var found => throw new InvalidOperationException($"{sample}: expected one sample project, found {found.Length}."),
        };
        return _evaluations.GetOrAdd($"{project}|{framework}|{windows}", _ => EvaluateProject(project, framework, windows));
    }

    private async Task<Evaluation> EvaluateProject(string project, string framework, bool windows)
    {
        var packagesConfig = Path.Combine(Path.GetDirectoryName(project)!, "packages.config");
        if (File.Exists(packagesConfig))
        {
            return new Evaluation(
                null,
                XDocument.Load(packagesConfig).Root!.Elements("package")
                         .GroupBy(p => (string)p.Attribute("id")!, StringComparer.OrdinalIgnoreCase)
                         .ToDictionary(g => g.Key, g => (string)g.Last().Attribute("version")!, StringComparer.OrdinalIgnoreCase));
        }

        // Evaluate out-of-process for the same reason as ProjectExtensions. Some samples
        // choose versions by $(OS), so set the CI job's OS rather than this machine's.
        await _concurrency.WaitAsync();
        try
        {
            var arguments = $"msbuild \"{project}\" -nologo -v:q -p:TargetFramework={framework} -p:OS={(windows ? "Windows_NT" : "Unix")} -getProperty:ApiVersion -getItem:PackageReference";
            var process = await Task.Run(() => ProcessTasks.StartProcess("dotnet", arguments, logOutput: false, logInvocation: false).AssertZeroExitCode());
            var output = string.Join(Environment.NewLine, process.Output.Where(o => o.Type == OutputType.Std).Select(o => o.Text));
            GetResult? result;
            try
            {
                result = JsonConvert.DeserializeObject<GetResult>(output);
            }
            catch (JsonException ex)
            {
                throw new InvalidOperationException($"{project}: unexpected MSBuild output for {framework}: {output}", ex);
            }

            var apiVersion = result?.Properties.GetValueOrDefault("ApiVersion");
            return new Evaluation(
                string.IsNullOrEmpty(apiVersion) ? null : apiVersion,
                (result?.Items.GetValueOrDefault("PackageReference") ?? new List<Dictionary<string, string>>())
                      .Where(i => i.ContainsKey("Version"))
                      .GroupBy(i => i["Identity"], StringComparer.OrdinalIgnoreCase)
                      .ToDictionary(g => g.Key, g => g.Last()["Version"], StringComparer.OrdinalIgnoreCase));
        }
        finally
        {
            _concurrency.Release();
        }
    }

    private sealed record Evaluation(string? ApiVersion, Dictionary<string, string> References);

    private sealed class GetResult
    {
        public Dictionary<string, string> Properties { get; set; } = new();

        public Dictionary<string, List<Dictionary<string, string>>> Items { get; set; } = new();
    }
}
