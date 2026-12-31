// <copyright file="KafkaFixture.cs" company="Datadog">
// Unless explicitly stated otherwise all files in this repository are licensed under the Apache 2 License.
// This product includes software developed at Datadog (https://www.datadoghq.com/). Copyright 2017 Datadog, Inc.
// </copyright>

#nullable enable

using System;
using System.Collections.Generic;
using System.Threading.Tasks;
using Testcontainers.Kafka;

namespace Datadog.Trace.TestHelpers.AutoInstrumentation.Containers;

public class KafkaFixture : ContainerFixture
{
    // Testcontainers runs the ZooKeeper bundled in this image (3.5.9) inside the broker container.
    private const string KafkaImage = "confluentinc/cp-server:6.1.1@sha256:4a1ff92bd03e361759ba339c97b4c4b7dbb52d7cea478dda22d034261a8991e4";

    private KafkaContainer KafkaContainer => GetResource<KafkaContainer>("container");

    public override IEnumerable<KeyValuePair<string, string>> GetEnvironmentVariables()
    {
        yield return new("KAFKA_BROKER_HOST", KafkaContainer.GetBootstrapAddress());
    }

    protected override async Task InitializeResources(Action<string, object> registerResource)
    {
        // KafkaBuilder sets the standard internal topics to one replica, but cp-server's Confluent topics
        // default to three, which a single broker cannot satisfy.
        var kafkaContainer = new KafkaBuilder(KafkaImage)
                            .WithLogger(Logger)
                            .WithEnvironment("KAFKA_AUTO_CREATE_TOPICS_ENABLE", "false")
                            .WithEnvironment("KAFKA_CONFLUENT_LICENSE_TOPIC_REPLICATION_FACTOR", "1")
                            .WithEnvironment("KAFKA_CONFLUENT_BALANCER_TOPIC_REPLICATION_FACTOR", "1")
                            .Build();

        registerResource("container", kafkaContainer);
        await StartContainerAsync(kafkaContainer).ConfigureAwait(false);
    }
}
