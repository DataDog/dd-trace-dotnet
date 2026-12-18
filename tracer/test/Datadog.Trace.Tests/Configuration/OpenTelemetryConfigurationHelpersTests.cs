// <copyright file="OpenTelemetryConfigurationHelpersTests.cs" company="Datadog">
// Unless explicitly stated otherwise all files in this repository are licensed under the Apache 2 License.
// This product includes software developed at Datadog (https://www.datadoghq.com/). Copyright 2017 Datadog, Inc.
// </copyright>

#nullable enable

using System.Collections.Generic;
using Datadog.Trace.Configuration.ConfigurationSources;
using FluentAssertions;
using Xunit;

namespace Datadog.Trace.Tests.Configuration;

public class OpenTelemetryConfigurationHelpersTests
{
    [Theory]
    [InlineData("a=b,c=d", new[] { "a|b", "c|d" })]
    [InlineData(" a = b , ,c=d ", new[] { "a|b", "c|d" })]
    [InlineData("a=b=c", new[] { "a|b=c" })]
    [InlineData("k=", new[] { "k|" })]
    [InlineData("k=1,k=2", new[] { "k|2" })]
    public void ParseResourceAttributes_Valid(string value, string[] expected)
    {
        var result = OpenTelemetryConfigurationHelpers.ParseResourceAttributes(value, out var problems);

        result.IsValid.Should().BeTrue();
        problems.Should().BeNull();
        var expectedPairs = new Dictionary<string, string>();
        foreach (var pair in expected)
        {
            var index = pair.IndexOf('|');
            expectedPairs[pair.Substring(0, index)] = pair.Substring(index + 1);
        }

        result.Result.Should().BeEquivalentTo(expectedPairs);
    }

    [Theory]
    [InlineData("resource.test=discarded,invalid", "malformed member(s) [\"invalid\"], expected key=value")]
    [InlineData("invalid", "malformed member(s) [\"invalid\"], expected key=value")]
    [InlineData("=v", "malformed member(s) [\"=v\"], expected key=value")]
    [InlineData(" =v", "malformed member(s) [\"=v\"], expected key=value")]
    [InlineData("a=b,,=c", "malformed member(s) [\"=c\"], expected key=value")]
    [InlineData("first,a=b,=c", "malformed member(s) [\"first\" \"=c\"], expected key=value")]
    [InlineData("a\"b", "malformed member(s) [\"a\\\"b\"], expected key=value")]
    public void ParseResourceAttributes_Malformed_IsFailure(string value, string expectedProblems)
    {
        var result = OpenTelemetryConfigurationHelpers.ParseResourceAttributes(value, out var problems);

        result.IsValid.Should().BeFalse();
        problems.Should().Be(expectedProblems);
    }
}
