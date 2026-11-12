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
    [InlineData("diff --git a/src/file.cs b/src/file.cs", "src/file.cs")]
    [InlineData("diff --git a/old.cs b/new.cs", "new.cs")]
    [InlineData("diff --git a/a b/c b/d b/e", "e")] // " b/" in the file names: everything after the last one
    [InlineData("diff --git a/x b/y b/", "y b/")] // fileB can't be empty, so the last " b/" is skipped
    [InlineData("diff --git a/x b/y", "y")]
    [InlineData("diff --git a/my file.cs b/my file.cs", "my file.cs")] // git doesn't quote paths with spaces
    [InlineData("diff --git a/dir with space/a b.cs b/dir with space/a b.cs", "dir with space/a b.cs")]
    [InlineData("diff --git a/end b b/end b", "end b")]
    [InlineData("diff --git a/plain.cs b/renamed file.cs", "renamed file.cs")]
    // Not supported (and wasn't with the previous regex either):
    // A directory name ending in " b" is ambiguous, and the last " b/" is used
    // [InlineData("diff --git a/x b/y.cs b/x b/y.cs", "x b/y.cs")]
    // Paths with non-ASCII chars, ", \, or control chars are quoted by default (core.quotePath)
    // [InlineData("diff --git \"a/caf\\303\\251.cs\" \"b/caf\\303\\251.cs\"", "café.cs")]
    public void TryParseDiffHeader_ReturnsFileB(string line, string expected)
    {
        GitCommandHelper.TryParseDiffHeader(line, out var fileB).Should().BeTrue();
        fileB.Should().Be(expected);
    }

    [Theory]
    [InlineData("")]
    [InlineData("diff --git a/x b/")] // empty fileB
    [InlineData("diff --git a/ b/y")] // empty fileA
    [InlineData("diff --git a/x")]
    [InlineData("diff --git x b/y")]
    [InlineData(" diff --git a/x b/y")]
    [InlineData("@@ -1,2 +3,4 @@")]
    public void TryParseDiffHeader_ReturnsFalseForOtherLines(string line)
    {
        GitCommandHelper.TryParseDiffHeader(line, out var fileB).Should().BeFalse();
        fileB.Should().BeNull();
    }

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
