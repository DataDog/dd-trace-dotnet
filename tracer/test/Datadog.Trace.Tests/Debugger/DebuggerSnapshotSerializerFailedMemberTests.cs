// <copyright file="DebuggerSnapshotSerializerFailedMemberTests.cs" company="Datadog">
// Unless explicitly stated otherwise all files in this repository are licensed under the Apache 2 License.
// This product includes software developed at Datadog (https://www.datadoghq.com/). Copyright 2017 Datadog, Inc.
// </copyright>

#nullable enable

using System;
using Datadog.Trace.Debugger;
using Datadog.Trace.Debugger.Expressions;
using Datadog.Trace.Debugger.Snapshots;
using Datadog.Trace.Telemetry.Metrics;
using FluentAssertions;
using Newtonsoft.Json.Linq;
using Xunit;

namespace Datadog.Trace.Tests.Debugger;

public class DebuggerSnapshotSerializerFailedMemberTests
{
    [Fact]
    public void Capture_WhenFieldFailsHalfWritten_LaterArgumentsAreCapturedInPlace()
    {
        var (arguments, incompleteReasons) = CaptureThenInt(new LinkHolder { Link = new ThrowingUri() }, typeof(LinkHolder));

        ((string?)arguments.SelectToken("after.value")).Should().Be("42");
        arguments.SelectToken("failing.after").Should().BeNull();
        ((string?)arguments.SelectToken("failing.fields.Link.type")).Should().Be("Uri");
        ShouldBeJsonNull(arguments.SelectToken("failing.fields.Link.value"));
        HasRuntimeError(incompleteReasons).Should().BeTrue();
    }

    [Fact]
    public void Capture_WhenArgumentFailsHalfWritten_LaterArgumentsAreCaptured()
    {
        var (arguments, incompleteReasons) = CaptureThenInt(new ThrowingUri(), typeof(Uri));

        ((string?)arguments.SelectToken("after.value")).Should().Be("42");
        ((string?)arguments.SelectToken("failing.type")).Should().Be("Uri");
        ShouldBeJsonNull(arguments.SelectToken("failing.value"));
        HasRuntimeError(incompleteReasons).Should().BeTrue();
    }

    private static void ShouldBeJsonNull(JToken? token)
    {
        token.Should().NotBeNull();
        token!.Type.Should().Be(JTokenType.Null);
    }

    private static (JToken Arguments, uint IncompleteReasons) CaptureThenInt(object failing, Type failingType)
    {
        var snapshotCreator = new DebuggerSnapshotCreator(
            isFullSnapshot: true,
            ProbeLocation.Method,
            hasCondition: false,
            tags: [],
            new CaptureLimitInfo(MaxReferenceDepth: 3, MaxCollectionSize: 100, MaxLength: 255, MaxFieldCount: 20),
            processTagsProvider: static () => null,
            serviceNameProvider: static () => "test-service");

        snapshotCreator.StartEntry();
        snapshotCreator.CaptureArgument(failing, "failing", failingType);
        snapshotCreator.CaptureArgument(42, "after", typeof(int));
        snapshotCreator.EndEntry();
        snapshotCreator.FinalizeSnapshot("Foo", "Bar", "foo");

        var arguments = JObject.Parse(snapshotCreator.GetSnapshotJson()).SelectToken("$..entry.arguments");
        arguments.Should().NotBeNull();
        return (arguments!, snapshotCreator.IncompleteReasons);
    }

    private static bool HasRuntimeError(uint incompleteReasons)
        => (incompleteReasons & (1u << (int)MetricTags.DebuggerCaptureIncompleteReason.RuntimeError)) != 0;

    private sealed class LinkHolder
    {
        public Uri? Link { get; set; }
    }

    // The serializer calls ToString on Uri values. This one fails after the member's name and type are written.
    private sealed class ThrowingUri : Uri
    {
        public ThrowingUri()
            : base("http://localhost/")
        {
        }

        public override string ToString() => throw new InvalidOperationException("ToString failed");
    }
}
