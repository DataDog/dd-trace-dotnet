// <copyright file="AzureEventHubsFixture.cs" company="Datadog">
// Unless explicitly stated otherwise all files in this repository are licensed under the Apache 2 License.
// This product includes software developed at Datadog (https://www.datadoghq.com/). Copyright 2017 Datadog, Inc.
// </copyright>

#nullable enable

using System;
using System.Collections.Generic;
using System.IO;
using System.Threading.Tasks;
using DotNet.Testcontainers.Builders;
using DotNet.Testcontainers.Containers;

namespace Datadog.Trace.TestHelpers.AutoInstrumentation.Containers;

/// <summary>
/// Runs the Event Hubs emulator together with the Azurite instance it stores blobs and metadata in.
/// </summary>
public class AzureEventHubsFixture : AzuriteFixture
{
    private const int EventHubsAmqpPort = 5672;
    private const int EventHubsHealthPort = 5300;
    private const string EventHubsImage = "mcr.microsoft.com/azure-messaging/eventhubs-emulator:latest@sha256:2c8e0d4dd93a5fc078df2721eeb3e211442d555d61293ac3972df931c6d9333a";
    private const string EventHubsConfigContainerPath = "/Eventhubs_Emulator/ConfigFiles/Config.json";

    public string EventHubsConnectionString
        => $"Endpoint=sb://{EventHubsHostname}:{EventHubsContainer.GetMappedPublicPort(EventHubsAmqpPort)};SharedAccessKeyName=RootManageSharedAccessKey;SharedAccessKey=SAS_KEY_VALUE;UseDevelopmentEmulator=true;";

    public string EventHubsHostname => EventHubsContainer.Hostname;

    private IContainer EventHubsContainer => GetResource<IContainer>("eventhubs");

    public override IEnumerable<KeyValuePair<string, string>> GetEnvironmentVariables()
    {
        foreach (var variable in base.GetEnvironmentVariables())
        {
            yield return variable;
        }

        yield return new("EVENTHUBS_CONNECTION_STRING", EventHubsConnectionString);
    }

    protected override async Task InitializeResources(Action<string, object> registerResource)
    {
        // Keep image versions synchronized with docker-compose.yml.
        var network = new NetworkBuilder().WithLogger(Logger).Build();
        registerResource("network", network);
        await network.CreateAsync().ConfigureAwait(false);
        await StartAzuriteAsync(registerResource, network).ConfigureAwait(false);

        var configPath = Path.Combine(TestHelpers.EnvironmentTools.GetSolutionDirectory(), "docker", "eventhubs-emulator-config.json");
        var configBytes = File.ReadAllBytes(configPath);
        var eventHubsContainer = new ContainerBuilder(EventHubsImage)
                                .WithLogger(Logger)
                                .WithNetwork(network)
                                .WithEnvironment("ACCEPT_EULA", "Y")
                                .WithEnvironment("BLOB_SERVER", AzuriteAlias)
                                .WithEnvironment("METADATA_SERVER", AzuriteAlias)
                                .WithResourceMapping(configBytes, EventHubsConfigContainerPath)
                                .WithPortBinding(EventHubsAmqpPort, true)
                                .WithPortBinding(EventHubsHealthPort, true)
                                .WithWaitStrategy(
                                     Wait.ForUnixContainer()
                                         .AddCustomWaitStrategy(
                                              new HealthEndpointWaitStrategy(EventHubsHealthPort),
                                              strategy => strategy.WithTimeout(TimeSpan.FromMinutes(5))))
                                .Build();

        registerResource("eventhubs", eventHubsContainer);
        await StartContainerAsync(eventHubsContainer).ConfigureAwait(false);
    }
}
