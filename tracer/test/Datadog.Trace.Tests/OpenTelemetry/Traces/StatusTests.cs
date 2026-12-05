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
        Status.Unset.StatusCode.Should().Be(StatusCode.Unset);
        Status.Unset.Description.Should().BeNull();

        Status.Ok.StatusCode.Should().Be(StatusCode.Ok);
        Status.Ok.Description.Should().BeNull();

        Status.Error.StatusCode.Should().Be(StatusCode.Error);
        Status.Error.Description.Should().BeNull();

        default(Status).Should().Be(Status.Unset);
    }

    [Fact]
    public void WithDescription_OnError_SetsUpdatesAndClearsDescription()
    {
        var withDesc = Status.Error.WithDescription("something failed");
        withDesc.StatusCode.Should().Be(StatusCode.Error);
        withDesc.Description.Should().Be("something failed");

        var sameDesc = withDesc.WithDescription("something failed");
        sameDesc.Should().Be(withDesc);

        var updated = withDesc.WithDescription("new failure");
        updated.StatusCode.Should().Be(StatusCode.Error);
        updated.Description.Should().Be("new failure");

        var cleared = updated.WithDescription(null);
        cleared.StatusCode.Should().Be(StatusCode.Error);
        cleared.Description.Should().BeNull();
        cleared.Should().Be(Status.Error);
    }

    [Theory]
    [InlineData((int)StatusCode.Unset)]
    [InlineData((int)StatusCode.Ok)]
    public void WithDescription_OnNonErrorStatus_IgnoresDescription(int rawStatusCode)
    {
        var statusCode = (StatusCode)rawStatusCode;
        var status = new Status(statusCode);
        var result = status.WithDescription("should be ignored");

        result.StatusCode.Should().Be(statusCode);
        result.Description.Should().BeNull();
        result.Should().Be(status);
    }

    [Theory]
    [InlineData((int)StatusCode.Unset)]
    [InlineData((int)StatusCode.Ok)]
    [InlineData((int)StatusCode.Error)]
    public void InternalConstructor_StoresStatusCodeAndDescriptionVerbatim(int rawStatusCode)
    {
        var statusCode = (StatusCode)rawStatusCode;
        var constructed = new Status(statusCode, "explicit description");

        constructed.StatusCode.Should().Be(statusCode);
        constructed.Description.Should().Be("explicit description");
    }

    [Fact]
    public void EqualityAndHashCode_FollowValueSemantics()
    {
        var err1 = Status.Error.WithDescription("boom");
        var err2 = new Status(StatusCode.Error, "boom");
        var errOther = Status.Error.WithDescription("other");

        (err1 == err2).Should().BeTrue();
        (err1 != err2).Should().BeFalse();
        err1.Equals(err2).Should().BeTrue();
        err1.Equals((object)err2).Should().BeTrue();
        err1.GetHashCode().Should().Be(err2.GetHashCode());

        (err1 == errOther).Should().BeFalse();
        (err1 != errOther).Should().BeTrue();
        err1.Equals(errOther).Should().BeFalse();

        (Status.Ok == Status.Unset).Should().BeFalse();
        (Status.Ok != Status.Error).Should().BeTrue();
        Status.Ok.Equals(null).Should().BeFalse();
        Status.Ok.Equals("Ok").Should().BeFalse();

        // Hash codes for statuses with null descriptions match newly constructed instances
        Status.Unset.GetHashCode().Should().Be(new Status(StatusCode.Unset).GetHashCode());
        Status.Ok.GetHashCode().Should().Be(new Status(StatusCode.Ok).GetHashCode());
        Status.Error.GetHashCode().Should().Be(new Status(StatusCode.Error).GetHashCode());
        Status.Unset.GetHashCode().Should().NotBe(Status.Ok.GetHashCode());
        Status.Ok.GetHashCode().Should().NotBe(Status.Error.GetHashCode());
#if !NETCOREAPP3_1_OR_GREATER
        // Pin upstream OpenTelemetry .NET legacy hash formula: (((17 * 31) + (int)StatusCode) * 31) + 0
        Status.Unset.GetHashCode().Should().Be(16337);
        Status.Ok.GetHashCode().Should().Be(16368);
        Status.Error.GetHashCode().Should().Be(16399);
#endif
    }

    [Fact]
    public void ToString_MatchesOpenTelemetryFormat()
    {
        Status.Unset.ToString().Should().Be("Status{StatusCode=Unset, Description=}");
        Status.Ok.ToString().Should().Be("Status{StatusCode=Ok, Description=}");
        Status.Error.ToString().Should().Be("Status{StatusCode=Error, Description=}");
        Status.Error.WithDescription("disk full").ToString().Should().Be("Status{StatusCode=Error, Description=disk full}");
    }
}
