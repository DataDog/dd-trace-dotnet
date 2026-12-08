// <copyright file="DisableActivityHandlerTests.cs" company="Datadog">
// Unless explicitly stated otherwise all files in this repository are licensed under the Apache 2 License.
// This product includes software developed at Datadog (https://www.datadoghq.com/). Copyright 2017 Datadog, Inc.
// </copyright>

using System.Threading.Tasks;
using Datadog.Trace.Activity.Handlers;
using Datadog.Trace.Agent;
using Datadog.Trace.Configuration;
using Datadog.Trace.TestHelpers;
using Datadog.Trace.TestHelpers.TestTracer;
using FluentAssertions;
using Moq;
using Xunit;

namespace Datadog.Trace.Tests.Activity;

[Collection(nameof(TracerInstanceTestCollection))]
[TracerRestorer]
public class DisableActivityHandlerTests
{
    [Theory]
    [InlineData("*", "MyCompany.MyLibrary", true)]
    [InlineData("MyCompany.*", "MyCompany.MyLibrary", true)]
    [InlineData("MyCompany.*", "OtherCompany.MyLibrary", false)]
    [InlineData("OtherCompany.*,*", "MyCompany.MyLibrary", true)]
    public async Task ShouldListenTo_GivesTheSameAnswerOnTheFirstAndLaterCalls(string disabledSources, string sourceName, bool expected)
    {
        var settings = TracerSettings.Create(new() { [ConfigurationKeys.DisabledActivitySources] = disabledSources });
        await using var tracer = TracerHelper.Create(settings, agentWriter: Mock.Of<IAgentWriter>());
        TracerRestorerAttribute.SetTracer(tracer);

        // A new handler, so the first call is the one that reads the settings
        var handler = new DisableActivityHandler();

        handler.ShouldListenTo(sourceName, version: null).Should().Be(expected, $"'{sourceName}' with disabled sources '{disabledSources}', on the first call");
        handler.ShouldListenTo(sourceName, version: null).Should().Be(expected, $"'{sourceName}' with disabled sources '{disabledSources}', on later calls");
    }
}
