// <copyright file="GitCommandHelperTests.cs" company="Datadog">
// Unless explicitly stated otherwise all files in this repository are licensed under the Apache 2 License.
// This product includes software developed at Datadog (https://www.datadoghq.com/). Copyright 2017 Datadog, Inc.
// </copyright>

using Datadog.Trace.Ci;
using FluentAssertions;
using Xunit;

namespace Datadog.Trace.Tests.Ci;

public class GitCommandHelperTests
{
    [Theory]
    [InlineData("main", true)]
    [InlineData("master", true)]
    [InlineData("preprod", true)]
    [InlineData("prod", true)]
    [InlineData("release/1.0", true)]
    [InlineData("release/", true)]
    [InlineData("hotfix/fix-crash", true)]
    [InlineData("Main", false)]
    [InlineData("main2", false)]
    [InlineData("production", false)]
    [InlineData("release", false)]
    [InlineData("my-release/1.0", false)]
    [InlineData("feature/main", false)]
    [InlineData("", false)]
    public void IsBaseBranchCandidate(string branch, bool expected)
    {
        GitCommandHelper.IsBaseBranchCandidate(branch).Should().Be(expected);
    }
}
