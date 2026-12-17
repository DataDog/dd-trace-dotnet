// <copyright file="StatusTests.cs" company="Datadog">
// Unless explicitly stated otherwise all files in this repository are licensed under the Apache 2 License.
// This product includes software developed at Datadog (https://www.datadoghq.com/). Copyright 2017 Datadog, Inc.
// </copyright>

#nullable enable

using Datadog.Trace.OpenTelemetry.Traces;
using FluentAssertions;
using Xunit;

namespace Datadog.Trace.Tests.OpenTelemetry.Traces;

public class StatusTests
{
    [Fact]
    public void PredefinedStatuses_HaveExpectedCodesAndNullDescriptions()
    {
        Status.Unset.Should().Be(new Status(StatusCode.Unset, null));
        Status.Ok.Should().Be(new Status(StatusCode.Ok, null));
        Status.Error.Should().Be(new Status(StatusCode.Error, null));
        default(Status).Should().Be(Status.Unset);
    }

    [Theory]
    [InlineData((int)StatusCode.Unset, "ignored", null)]
    [InlineData((int)StatusCode.Ok, "ignored", null)]
    [InlineData((int)StatusCode.Error, "something failed", "something failed")]
    [InlineData((int)StatusCode.Error, null, null)]
    public void WithDescription_OnlyAppliesToErrorStatus(int rawStatusCode, string? description, string? expectedDescription)
    {
        var statusCode = (StatusCode)rawStatusCode;
        var result = new Status(statusCode).WithDescription(description);

        result.StatusCode.Should().Be(statusCode);
        result.Description.Should().Be(expectedDescription);
    }

    [Fact]
    public void EqualityAndHashCode_FollowValueSemantics()
    {
        var err1 = Status.Error.WithDescription("boom");
        var err2 = new Status(StatusCode.Error, "boom");
        var errOther = err1.WithDescription("other");

        err1.WithDescription("boom").Should().Be(err1);
        err1.WithDescription(null).Should().Be(Status.Error);
        (err1 == err2).Should().BeTrue();
        (err1 != err2).Should().BeFalse();
        err1.Equals(err2).Should().BeTrue();
        err1.Equals((object)err2).Should().BeTrue();
        err1.GetHashCode().Should().Be(err2.GetHashCode());

        (err1 == errOther).Should().BeFalse();
        (err1 != errOther).Should().BeTrue();
        (Status.Ok == Status.Unset).Should().BeFalse();
        Status.Ok.Equals(null).Should().BeFalse();
        Status.Ok.Equals("Ok").Should().BeFalse();
        Status.Unset.GetHashCode().Should().NotBe(Status.Ok.GetHashCode());
        Status.Ok.GetHashCode().Should().NotBe(Status.Error.GetHashCode());
    }

    [Theory]
    [InlineData((int)StatusCode.Unset, null, "Status{StatusCode=Unset, Description=}")]
    [InlineData((int)StatusCode.Ok, null, "Status{StatusCode=Ok, Description=}")]
    [InlineData((int)StatusCode.Error, null, "Status{StatusCode=Error, Description=}")]
    [InlineData((int)StatusCode.Error, "disk full", "Status{StatusCode=Error, Description=disk full}")]
    public void ToString_MatchesOpenTelemetryFormat(int rawStatusCode, string? description, string expected)
    {
        new Status((StatusCode)rawStatusCode).WithDescription(description).ToString().Should().Be(expected);
    }
}
