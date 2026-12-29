// <copyright file="AzuriteFixture.cs" company="Datadog">
// Unless explicitly stated otherwise all files in this repository are licensed under the Apache 2 License.
// This product includes software developed at Datadog (https://www.datadoghq.com/). Copyright 2017 Datadog, Inc.
// </copyright>

#nullable enable

using System;
using System.Collections.Generic;
using System.Threading.Tasks;
using DotNet.Testcontainers.Builders;
using DotNet.Testcontainers.Containers;
using DotNet.Testcontainers.Networks;

namespace Datadog.Trace.TestHelpers.AutoInstrumentation.Containers;

public class AzuriteFixture : ContainerFixture
{
    protected const string AzuriteAlias = "azurite";
    private const int AzuriteBlobPort = 10000;
    private const int AzuriteQueuePort = 10001;
    private const int AzuriteTablePort = 10002;
    private const string AzuriteAccountKey = "Eby8vdM02xNOcqFlqUwJPLlmEtlCDXJ1OUzFT50uSRZ6IFsuFq2UVErCz4I6tq/K1SZFPTOtr/KBHBeksoGMGw==";

    // Keep synchronized with the image version in docker-compose.yml.
    private const string AzuriteImage = "mcr.microsoft.com/azure-storage/azurite:3.37.0@sha256:830430c1da1a2d537e08f3e6764dd1f5ae00cf0346bcaf625b968ec3f0971fd5";

    public string AzuriteConnectionString
        => $"DefaultEndpointsProtocol=http;AccountName=devstoreaccount1;AccountKey={AzuriteAccountKey};BlobEndpoint=http://{AzuriteContainer.Hostname}:{AzuriteContainer.GetMappedPublicPort(AzuriteBlobPort)}/devstoreaccount1;QueueEndpoint=http://{AzuriteContainer.Hostname}:{AzuriteContainer.GetMappedPublicPort(AzuriteQueuePort)}/devstoreaccount1;TableEndpoint=http://{AzuriteContainer.Hostname}:{AzuriteContainer.GetMappedPublicPort(AzuriteTablePort)}/devstoreaccount1;";

    private IContainer AzuriteContainer => GetResource<IContainer>("azurite");

    public override IEnumerable<KeyValuePair<string, string>> GetEnvironmentVariables()
    {
        yield return new("AzureWebJobsStorage", AzuriteConnectionString);
    }

    protected override Task InitializeResources(Action<string, object> registerResource)
        => StartAzuriteAsync(registerResource, network: null);

    /// <summary>
    /// Starts Azurite. When <paramref name="network"/> is provided, other containers on it reach Azurite as <see cref="AzuriteAlias"/>.
    /// </summary>
    protected async Task StartAzuriteAsync(Action<string, object> registerResource, INetwork? network)
    {
        var builder = new ContainerBuilder(AzuriteImage)
                     .WithLogger(Logger)
                     .WithPortBinding(AzuriteBlobPort, true)
                     .WithPortBinding(AzuriteQueuePort, true)
                     .WithPortBinding(AzuriteTablePort, true)
                     .WithWaitStrategy(
                          Wait.ForUnixContainer()
                              .UntilInternalTcpPortIsAvailable(AzuriteBlobPort)
                              .UntilInternalTcpPortIsAvailable(AzuriteQueuePort)
                              .UntilInternalTcpPortIsAvailable(AzuriteTablePort));

        if (network is not null)
        {
            builder = builder.WithNetwork(network)
                             .WithNetworkAliases(AzuriteAlias);
        }

        var container = builder.Build();
        registerResource("azurite", container);
        await StartContainerAsync(container).ConfigureAwait(false);
    }
}
