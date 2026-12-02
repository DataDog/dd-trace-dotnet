// <copyright file="CompletionPortThreadWarmUpTests.cs" company="Datadog">
// Unless explicitly stated otherwise all files in this repository are licensed under the Apache 2 License.
// This product includes software developed at Datadog (https://www.datadoghq.com/). Copyright 2017 Datadog, Inc.
// </copyright>

#if NETFRAMEWORK
using System;
using System.Globalization;
using System.Threading;
using Datadog.Trace.Configuration;
using Datadog.Trace.TestHelpers;
using Datadog.Trace.Util;
using FluentAssertions;
using Xunit;

namespace Datadog.Trace.Tests.Util;

public class CompletionPortThreadWarmUpTests
{
    [Fact]
    public void QueueCallbacks_RunsAllCallbacksAtTheSameTime()
    {
        const int count = 4;
        var started = -1;
        var allRanTogether = false;
        using var completed = new ManualResetEventSlim();

        var queued = CompletionPortThreadWarmUp.QueueCallbacks(
            count,
            timeoutMilliseconds: 30_000,
            (s, all) =>
            {
                started = s;
                allRanTogether = all;
                completed.Set();
            });

        queued.Should().Be(count);
        completed.Wait(TimeSpan.FromSeconds(60)).Should().BeTrue();
        started.Should().Be(count);
        allRanTogether.Should().BeTrue();
    }

    [Fact]
    [EnvironmentRestorer(ConfigurationKeys.InternalCompletionPortThreadWarmupPid)]
    public void RunOnce_RunsOncePerProcess()
    {
        Environment.SetEnvironmentVariable(ConfigurationKeys.InternalCompletionPortThreadWarmupPid, null);

        CompletionPortThreadWarmUp.RunOnce(enabled: true).Should().BeGreaterThan(0);
        EnvironmentHelpers.GetEnvironmentVariable(ConfigurationKeys.InternalCompletionPortThreadWarmupPid)
                          .Should().Be(DomainMetadata.Instance.ProcessId.ToString(CultureInfo.InvariantCulture));

        CompletionPortThreadWarmUp.RunOnce(enabled: true).Should().Be(0);
    }

    [Fact]
    [EnvironmentRestorer(ConfigurationKeys.InternalCompletionPortThreadWarmupPid)]
    public void RunOnce_WhenInheritedFromAnotherProcess_Runs()
    {
        Environment.SetEnvironmentVariable(ConfigurationKeys.InternalCompletionPortThreadWarmupPid, "-1");

        CompletionPortThreadWarmUp.RunOnce(enabled: true).Should().BeGreaterThan(0);
    }

    [Fact]
    [EnvironmentRestorer(ConfigurationKeys.InternalCompletionPortThreadWarmupPid)]
    public void RunOnce_WhenDisabled_DoesNothing()
    {
        Environment.SetEnvironmentVariable(ConfigurationKeys.InternalCompletionPortThreadWarmupPid, null);

        CompletionPortThreadWarmUp.RunOnce(enabled: false).Should().Be(0);
        EnvironmentHelpers.GetEnvironmentVariable(ConfigurationKeys.InternalCompletionPortThreadWarmupPid).Should().BeNull();
    }
}
#endif
