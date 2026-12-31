// <copyright file="AzureMessagingEmulatorTestsCollection.cs" company="Datadog">
// Unless explicitly stated otherwise all files in this repository are licensed under the Apache 2 License.
// This product includes software developed at Datadog (https://www.datadoghq.com/). Copyright 2017 Datadog, Inc.
// </copyright>

using Datadog.Trace.TestHelpers.AutoInstrumentation.Containers;
using Xunit;

namespace Datadog.Trace.ClrProfiler.IntegrationTests.Azure;

// Shared by the Azure messaging tests so each emulator stack starts once per test run. xUnit starts every fixture
// in a collection when any of its tests run, so running a single test class here still starts all of them.
[CollectionDefinition(Name, DisableParallelization = true)]
public class AzureMessagingEmulatorTestsCollection : ICollectionFixture<AzureEventHubsFixture>, ICollectionFixture<AzureServiceBusFixture>
{
    public const string Name = nameof(AzureMessagingEmulatorTestsCollection);
}
