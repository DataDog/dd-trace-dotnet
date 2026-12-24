// <copyright file="ActivityFormatDuckTypingTests.cs" company="Datadog">
// Unless explicitly stated otherwise all files in this repository are licensed under the Apache 2 License.
// This product includes software developed at Datadog (https://www.datadoghq.com/). Copyright 2017 Datadog, Inc.
// </copyright>

using Datadog.Trace.Activity.DuckTypes;
using Datadog.Trace.DuckTyping;
using FluentAssertions;
using Xunit;
using SD = System.Diagnostics;

namespace Datadog.Trace.Tests.Activity;

public class ActivityFormatDuckTypingTests
{
    [Fact]
    public void StaticProxy_ReadsDefaultIdFormat_WithoutAnActivityInstance()
    {
        var proxyResult = DuckType.GetOrCreateProxyType(typeof(IActivityFormat), typeof(SD.Activity));
        proxyResult.Success.Should().BeTrue();

        var activityFormat = proxyResult.CreateInstance<IActivityFormat>(null);

        ((int)activityFormat.DefaultIdFormat).Should().Be((int)SD.Activity.DefaultIdFormat);
    }
}
