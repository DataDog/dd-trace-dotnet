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
    [InlineData("resource.test=comma%2Cequals%3Dvalue", new[] { "resource.test|comma,equals=value" })]
    [InlineData("key=one,%20key=two", new[] { "key|two" })]
    [InlineData("a%3Ab=v", new[] { "a:b|v" })]
    [InlineData("a%3Db=v", new[] { "a=b|v" })]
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
    [InlineData("a\nb", "malformed member(s) [\"a\\nb\"], expected key=value")]
    [InlineData("a\tb", "malformed member(s) [\"a\\tb\"], expected key=value")]
    [InlineData("a\rb", "malformed member(s) [\"a\\rb\"], expected key=value")]
    [InlineData("a\u001bb", "malformed member(s) [\"a\\x1bb\"], expected key=value")]
    [InlineData("a\u0085b", "malformed member(s) [\"a\\u0085b\"], expected key=value")]
    [InlineData("a\ab", "malformed member(s) [\"a\\ab\"], expected key=value")]
    [InlineData("a\bb", "malformed member(s) [\"a\\bb\"], expected key=value")]
    [InlineData("a\fb", "malformed member(s) [\"a\\fb\"], expected key=value")]
    [InlineData("a\vb", "malformed member(s) [\"a\\vb\"], expected key=value")]
    [InlineData("a\u007fb", "malformed member(s) [\"a\\x7fb\"], expected key=value")]
    [InlineData("a\u00a0b", "malformed member(s) [\"a\\u00a0b\"], expected key=value")]
    [InlineData("a\u200bb", "malformed member(s) [\"a\\u200bb\"], expected key=value")]
    [InlineData("a\u2028b", "malformed member(s) [\"a\\u2028b\"], expected key=value")]
    [InlineData("a\u202eb", "malformed member(s) [\"a\\u202eb\"], expected key=value")]
    [InlineData("a\ue000b", "malformed member(s) [\"a\\ue000b\"], expected key=value")]
    [InlineData("caf\u00e9 \U0001F600", "malformed member(s) [\"caf\u00e9 \U0001F600\"], expected key=value")]
    [InlineData("a\U000E0001b", "malformed member(s) [\"a\\U000e0001b\"], expected key=value")]
    public void ParseResourceAttributes_Malformed_IsFailure(string value, string expectedProblems)
    {
        var result = OpenTelemetryConfigurationHelpers.ParseResourceAttributes(value, out var problems);

        result.IsValid.Should().BeFalse();
        problems.Should().Be(expectedProblems);
        problems.Should().NotContain("\n").And.NotContain("\r").And.NotContain("\t").And.NotContain("\u001b");
    }

    [Fact]
    public void ParseResourceAttributes_UnpairedSurrogate_IsEscaped()
    {
        // not a theory row: xunit cannot round-trip an unpaired surrogate through its test case serialization
        var result = OpenTelemetryConfigurationHelpers.ParseResourceAttributes("a" + '\ud800' + "b", out var problems);

        result.IsValid.Should().BeFalse();
        problems.Should().Be("malformed member(s) [\"a\\ud800b\"], expected key=value");
    }

    [Theory]
    [InlineData("service.name=svc,discount=50%", "member(s) [\"discount=50%\"] that cannot be decoded (invalid percent-encoding, invalid UTF-8, or empty key)")]
    [InlineData("k=%ZZ", "member(s) [\"k=%ZZ\"] that cannot be decoded (invalid percent-encoding, invalid UTF-8, or empty key)")]
    [InlineData("%ZZ=v", "member(s) [\"%ZZ=v\"] that cannot be decoded (invalid percent-encoding, invalid UTF-8, or empty key)")]
    [InlineData("k=caf%E9", "member(s) [\"k=caf%E9\"] that cannot be decoded (invalid percent-encoding, invalid UTF-8, or empty key)")]
    [InlineData("%FF=v", "member(s) [\"%FF=v\"] that cannot be decoded (invalid percent-encoding, invalid UTF-8, or empty key)")]
    [InlineData("%20=v", "member(s) [\"%20=v\"] that cannot be decoded (invalid percent-encoding, invalid UTF-8, or empty key)")]
    [InlineData("a=b,first,k=%ZZ", "malformed member(s) [\"first\"], expected key=value; member(s) [\"k=%ZZ\"] that cannot be decoded (invalid percent-encoding, invalid UTF-8, or empty key)")]
    public void ParseResourceAttributes_Undecodable_IsFailure(string value, string expectedProblems)
    {
        var result = OpenTelemetryConfigurationHelpers.ParseResourceAttributes(value, out var problems);

        result.IsValid.Should().BeFalse();
        problems.Should().Be(expectedProblems);
    }

    [Theory]
    [InlineData("comma%2Cequals%3Dvalue", "comma,equals=value")]
    [InlineData("hello%20world", "hello world")]
    [InlineData("%2c", ",")]
    [InlineData("caf%C3%A9", "café")]
    [InlineData("1.0+build", "1.0+build")]
    [InlineData("%25", "%")]
    [InlineData("%2520", "%20")]
    [InlineData("café", "café")]
    [InlineData("", "")]
    public void TryPercentDecode_Valid(string value, string expected)
    {
        OpenTelemetryConfigurationHelpers.TryPercentDecode(value, out var decoded).Should().BeTrue();
        decoded.Should().Be(expected);
    }

    [Theory]
    [InlineData("%ZZ")]
    [InlineData("%4")]
    [InlineData("50%")]
    [InlineData("promo=50%off")]
    [InlineData("caf%E9")]
    [InlineData("%FF")]
    [InlineData("%C3x%A9")]
    public void TryPercentDecode_Invalid(string value)
    {
        OpenTelemetryConfigurationHelpers.TryPercentDecode(value, out var decoded).Should().BeFalse();
        decoded.Should().BeNull();
    }
}
