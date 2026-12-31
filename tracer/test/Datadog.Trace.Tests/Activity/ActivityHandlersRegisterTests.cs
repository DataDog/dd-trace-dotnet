// <copyright file="ActivityHandlersRegisterTests.cs" company="Datadog">
// Unless explicitly stated otherwise all files in this repository are licensed under the Apache 2 License.
// This product includes software developed at Datadog (https://www.datadoghq.com/). Copyright 2017 Datadog, Inc.
// </copyright>

#nullable enable

using System;
using System.Linq;
using Datadog.Trace.Activity;
using Datadog.Trace.Activity.Handlers;
using FluentAssertions;
using Xunit;

namespace Datadog.Trace.Tests.Activity;

public class ActivityHandlersRegisterTests
{
    // The real handlers, in their real order, but with no disabled sources
    private static readonly IActivityHandler[] Handlers = ActivityHandlersRegister.CreateHandlers(new DisableActivityHandler([]));

    public static TheoryData<string, Type> SourceHandlers => new()
    {
        { string.Empty, typeof(NoSourceActivityHandler) },
        { "(null)", typeof(NoSourceActivityHandler) },
        { "MyCompany.MyLibrary", typeof(DefaultActivityHandler) },
        { "System.Net.Http", typeof(DefaultActivityHandler) },
        { "Azure.Messaging.ServiceBus", typeof(AzureServiceBusActivityHandler) },
        { "Azure.Messaging.ServiceBus.ServiceBusSender", typeof(AzureServiceBusActivityHandler) },
        { "Quartz", typeof(QuartzActivityHandler) },
        { "Npgsql", typeof(IgnoreActivityHandler) },
        { "RabbitMQ.Client.Publisher", typeof(IgnoreActivityHandler) },
        { "Microsoft.AspNetCore", typeof(IgnoreActivityHandler) },
        { "Grpc.Net.Client", typeof(IgnoreActivityHandler) },
    };

    [Theory]
    [MemberData(nameof(SourceHandlers))]
    public void GetHandler_ReturnsTheFirstMatchingHandler(string sourceName, Type expectedHandler)
    {
        ActivityHandlersRegister.GetHandler(Handlers, sourceName, version: null)
                                .Should().BeOfType(expectedHandler);
    }

    [Theory]
    [InlineData("Npgsql", false)]
    [InlineData("RabbitMQ.Client.Publisher", false)]
    [InlineData("Microsoft.AspNetCore", true)]
    [InlineData("Grpc.Net.Client", true)]
    public void GetHandler_OnlySamplesTheIgnoredSourcesThatFallBackToCreatingAnActivity(string sourceName, bool expected)
    {
        var handler = ActivityHandlersRegister.GetHandler(Handlers, sourceName, version: null);

        handler.Should().BeOfType<IgnoreActivityHandler>();
        handler!.SampleActivities.Should().Be(expected);
        IgnoreActivityHandler.IsIgnoredSource(sourceName).Should().BeTrue();
    }

    // MySql.Data 8.1.0 - 9.1.0 throws if its source has a listener but no listener samples the activity
    [Theory]
    [InlineData("8.1.0.0", true)]
    [InlineData("8.4.0", true)]
    [InlineData("9.1.0", true)]
    [InlineData("9.2.0.0", false)]
    [InlineData("26.10.0.0", false)]
    [InlineData(null, true)]
    [InlineData("not-a-version", true)]
    public void GetHandler_SamplesMySqlDataVersionsThatThrowWithoutAnActivity(string? version, bool expected)
    {
        const string sourceName = "connector-net";

        var handler = ActivityHandlersRegister.GetHandler(Handlers, sourceName, version);

        handler.Should().BeOfType<IgnoreActivityHandler>();
        handler!.SampleActivities.Should().Be(expected, $"MySql.Data version '{version}' should {(expected ? string.Empty : "not ")}be sampled");
        ClaimedBy(Handlers, sourceName, version).Should().ContainSingle().Which.Should().BeSameAs(handler);
    }

    [Theory]
    [MemberData(nameof(SourceHandlers))]
    public void ShouldHandlerListenTo_ExactlyOneListenerClaimsEachSource(string sourceName, Type expectedHandler)
    {
        ClaimedBy(Handlers, sourceName).Should().ContainSingle()
                                       .Which.Should().BeOfType(expectedHandler);
    }

    [Theory]
    [InlineData("MyCompany.MyLibrary")]
    [InlineData("Quartz")]
    [InlineData("Npgsql")]
    public void DisabledSource_IsNotClaimedByAnyListener(string sourceName)
    {
        var handlers = ActivityHandlersRegister.CreateHandlers(new DisableActivityHandler([sourceName]));

        ActivityHandlersRegister.GetHandler(handlers, sourceName, version: null).Should().BeNull();
        ClaimedBy(handlers, sourceName).Should().BeEmpty();
    }

    [Fact]
    public void DiagnosticListenerPath_ListensToEverySourceWithTheSameName()
    {
        // The DiagnosticListener path caches handlers by name, so use a name no other test uses
        var sourceName = $"{nameof(ActivityHandlersRegisterTests)}.{Guid.NewGuid():N}";

        ActivityListenerHandler.ShouldListenTo(Handlers, sourceName, version: null).Should().BeTrue();
        ActivityListenerHandler.ShouldListenTo(Handlers, sourceName, version: null).Should().BeTrue();
    }

    // Every handler except the disable handler gets an ActivityListener
    private static IActivityHandler[] ClaimedBy(IActivityHandler[] handlers, string sourceName, string? version = null)
        => handlers.Where(handler => handler is not DisableActivityHandler)
                   .Where(handler => ActivityListenerHandler.ShouldHandlerListenTo(handlers, handler, sourceName, version))
                   .ToArray();
}
