// <copyright file="GitMetadataTagsProviderTests.cs" company="Datadog">
// Unless explicitly stated otherwise all files in this repository are licensed under the Apache 2 License.
// This product includes software developed at Datadog (https://www.datadoghq.com/). Copyright 2017 Datadog, Inc.
// </copyright>

#nullable enable

using System;
using System.Collections.Generic;
using System.Reflection;
using System.Reflection.Emit;
using Datadog.Trace.Configuration;
using Datadog.Trace.Serverless;
using Datadog.Trace.Telemetry;
using Datadog.Trace.TestHelpers;
using FluentAssertions;
using Xunit;

namespace Datadog.Trace.Tests.Configuration;

[Collection(nameof(EnvironmentVariablesTestCollection))]
[EnvironmentRestorer(
    "WEBSITE_SITE_NAME",
    "FUNCTIONS_WORKER_RUNTIME",
    "FUNCTIONS_EXTENSION_VERSION")]
public class GitMetadataTagsProviderTests
{
    private const string ConfiguredSha = "0123456789abcdef0123456789abcdef01234567";
    private const string ConfiguredUrl = "https://github.com/DataDog/configured";
    private const string SourceLinkSha = "fedcba9876543210fedcba9876543210fedcba98";
    private const string SourceLinkUrl = "https://github.com/Azure/azure-functions-host";

    // Stands in for the entry assembly of the process, e.g. Microsoft's Functions host in the host process.
    private static readonly Assembly EntryAssemblyWithSourceLink = CreateAssemblyWithSourceLink();

    [Fact]
    public void OutsideAzureFunctions_UsesEntryAssemblySourceLink()
    {
        var azureInfo = new AzureInfo();
        azureInfo.IsIsolatedFunctionHostProcess.Should().BeFalse();

        var provider = CreateProvider(configuredSha: null, configuredUrl: null, azureInfo);

        provider.TryExtractGitMetadata(out var gitMetadata).Should().BeTrue();
        gitMetadata!.CommitSha.Should().Be(SourceLinkSha);
        gitMetadata.RepositoryUrl.Should().Be(SourceLinkUrl);
    }

    [Theory]
    [InlineData(null, null, "", "")]
    [InlineData(null, ConfiguredUrl, "", ConfiguredUrl)]
    [InlineData(ConfiguredSha, null, ConfiguredSha, "")]
    public void IsolatedFunctionHostProcess_DoesNotUseEntryAssemblySourceLink(string? configuredSha, string? configuredUrl, string expectedSha, string expectedUrl)
    {
        // Environment.CommandLine of the test runner has no --workerId / --functions-worker-id,
        // so these variables make the process look like an isolated Functions host.
        Environment.SetEnvironmentVariable("WEBSITE_SITE_NAME", "test");
        Environment.SetEnvironmentVariable("FUNCTIONS_WORKER_RUNTIME", "dotnet-isolated");
        Environment.SetEnvironmentVariable("FUNCTIONS_EXTENSION_VERSION", "~4");

        var azureInfo = new AzureInfo();
        azureInfo.IsIsolatedFunctionHostProcess.Should().BeTrue();

        var provider = CreateProvider(configuredSha, configuredUrl, azureInfo);

        provider.TryExtractGitMetadata(out var gitMetadata).Should().BeTrue();
        gitMetadata!.CommitSha.Should().Be(expectedSha);
        gitMetadata.RepositoryUrl.Should().Be(expectedUrl);
    }

    private static GitMetadataTagsProvider CreateProvider(string? configuredSha, string? configuredUrl, AzureInfo azureInfo)
    {
        var config = new Dictionary<string, object?>
        {
            { ConfigurationKeys.CIVisibility.GitCommitSha, configuredSha },
            { ConfigurationKeys.CIVisibility.GitRepositoryUrl, configuredUrl },
        };

        var tracerSettings = new TracerSettings(NullConfigurationSource.Instance);
        var mutableSettings = MutableSettings.CreateForTesting(tracerSettings, config);
        return new GitMetadataTagsProvider(
            tracerSettings,
            mutableSettings,
            new AsyncLocalScopeManager(),
            NullTelemetryController.Instance,
            azureInfo,
            getEntryAssembly: () => EntryAssemblyWithSourceLink);
    }

    private static Assembly CreateAssemblyWithSourceLink()
    {
        // These are the two attributes SourceLinkInformationExtractor reads before falling back to the PDB.
        var metadataCtor = typeof(AssemblyMetadataAttribute).GetConstructor([typeof(string), typeof(string)])!;
        var versionCtor = typeof(AssemblyInformationalVersionAttribute).GetConstructor([typeof(string)])!;

        return AssemblyBuilder.DefineDynamicAssembly(
            new AssemblyName("GitMetadataTagsProviderTests.FakeEntryAssembly"),
            AssemblyBuilderAccess.Run,
            [
                new CustomAttributeBuilder(metadataCtor, ["RepositoryUrl", SourceLinkUrl]),
                new CustomAttributeBuilder(versionCtor, ["1.0.0+" + SourceLinkSha]),
            ]);
    }
}
