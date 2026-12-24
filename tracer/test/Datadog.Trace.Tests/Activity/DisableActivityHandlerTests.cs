// <copyright file="DisableActivityHandlerTests.cs" company="Datadog">
// Unless explicitly stated otherwise all files in this repository are licensed under the Apache 2 License.
// This product includes software developed at Datadog (https://www.datadoghq.com/). Copyright 2017 Datadog, Inc.
// </copyright>

using Datadog.Trace.Activity.Handlers;
using FluentAssertions;
using Xunit;

namespace Datadog.Trace.Tests.Activity;

public class DisableActivityHandlerTests
{
    [Theory]
    [InlineData("*", "MyCompany.MyLibrary", true)]
    [InlineData("MyCompany.*", "MyCompany.MyLibrary", true)]
    [InlineData("MyCompany.*", "OtherCompany.MyLibrary", false)]
    [InlineData("OtherCompany.*,*", "MyCompany.MyLibrary", true)]
    public void ShouldListenTo_GivesTheSameAnswerOnTheFirstAndLaterCalls(string disabledSources, string sourceName, bool expected)
    {
        // A new handler, so the first call is the one that parses the setting
        var handler = new DisableActivityHandler(disabledSources.Split(','));

        handler.ShouldListenTo(sourceName, version: null).Should().Be(expected);
        handler.ShouldListenTo(sourceName, version: null).Should().Be(expected);
    }

    [Fact]
    public void ShouldListenTo_DoesNotDisableAnythingWhenNoSourcesAreDisabled()
    {
        new DisableActivityHandler([]).ShouldListenTo("MyCompany.MyLibrary", version: null).Should().BeFalse();
    }
}
