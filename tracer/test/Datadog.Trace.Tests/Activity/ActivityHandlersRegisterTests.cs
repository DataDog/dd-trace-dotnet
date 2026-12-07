// <copyright file="ActivityHandlersRegisterTests.cs" company="Datadog">
// Unless explicitly stated otherwise all files in this repository are licensed under the Apache 2 License.
// This product includes software developed at Datadog (https://www.datadoghq.com/). Copyright 2017 Datadog, Inc.
// </copyright>

using System;
using Datadog.Trace.Activity.Handlers;
using FluentAssertions;
using Xunit;
#if NET5_0_OR_GREATER
using System.Linq;
using Datadog.Trace.Activity;
using Datadog.Trace.Activity.DuckTypes;
using Datadog.Trace.DuckTyping;
using SD = System.Diagnostics;
#endif

namespace Datadog.Trace.Tests.Activity;

public class ActivityHandlersRegisterTests
{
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
        ActivityHandlersRegister.GetHandler(sourceName, version: null)
                                .Should().BeOfType(expectedHandler, $"source '{sourceName}' should be handled by {expectedHandler.Name}");
    }

    [Theory]
    [InlineData("Npgsql", false)]
    [InlineData("RabbitMQ.Client.Publisher", false)]
    [InlineData("Microsoft.AspNetCore", true)]
    [InlineData("Grpc.Net.Client", true)]
    public void GetHandler_OnlySamplesTheIgnoredSourcesThatFallBackToCreatingAnActivity(string sourceName, bool expected)
    {
        var handler = ActivityHandlersRegister.GetHandler(sourceName, version: null);

        handler.Should().BeOfType<IgnoreActivityHandler>();
        handler!.SampleActivities.Should().Be(expected, $"source '{sourceName}' should {(expected ? string.Empty : "not ")}ask for its activities to be created");
        IgnoreActivityHandler.IsIgnoredSource(sourceName).Should().BeTrue();
    }

#if NET5_0_OR_GREATER
    [Theory]
    [MemberData(nameof(SourceHandlers))]
    public void ShouldListenTo_ExactlyOneListenerClaimsEachSource(string sourceName, Type expectedHandler)
    {
        using var source = new SD.ActivitySource(sourceName);
        var duckSource = source.DuckCast<IActivitySource>();

        // Every handler except the disable handler gets a listener
        var claimedBy = ActivityHandlersRegister.Handlers
                                                .Where(handler => handler is not DisableActivityHandler)
                                                .Where(handler => ActivityListenerHandler.OnActivitySourceShouldListenTo(handler, duckSource))
                                                .ToList();

        claimedBy.Should().ContainSingle($"only one listener should handle source '{sourceName}'")
                 .Which.Should().BeOfType(expectedHandler);
    }
#endif
}
