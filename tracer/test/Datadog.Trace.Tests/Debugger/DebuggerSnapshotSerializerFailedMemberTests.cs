// <copyright file="DebuggerSnapshotSerializerFailedMemberTests.cs" company="Datadog">
// Unless explicitly stated otherwise all files in this repository are licensed under the Apache 2 License.
// This product includes software developed at Datadog (https://www.datadoghq.com/). Copyright 2017 Datadog, Inc.
// </copyright>

#nullable enable

using System;
using System.IO;
using Datadog.Trace.Debugger.Expressions;
using Datadog.Trace.Debugger.Snapshots;
using Datadog.Trace.Telemetry.Metrics;
using Datadog.Trace.Vendors.Newtonsoft.Json;
using FluentAssertions;
using Newtonsoft.Json.Linq;
using Xunit;

namespace Datadog.Trace.Tests.Debugger;

public class DebuggerSnapshotSerializerFailedMemberTests
{
    private const string FailingValue = "fails when written";
    private static readonly CaptureLimitInfo Limits = new(MaxReferenceDepth: 3, MaxCollectionSize: 100, MaxLength: 255, MaxFieldCount: 20);

    [Fact]
    public void Serialize_WhenFieldFailsHalfWritten_LaterMembersAreWrittenInPlace()
    {
        var (members, incompleteReasons) = SerializeThenInt(new TextHolder { Text = FailingValue }, typeof(TextHolder));

        ((string?)members.SelectToken("after.value")).Should().Be("42");
        members.SelectToken("failing.after").Should().BeNull();
        ((string?)members.SelectToken("failing.fields.Text.type")).Should().Be("String");
        ShouldBeJsonNull(members.SelectToken("failing.fields.Text.value"));
        HasRuntimeError(incompleteReasons).Should().BeTrue();
    }

    [Fact]
    public void Serialize_WhenMemberFailsHalfWritten_LaterMembersAreWritten()
    {
        var (members, incompleteReasons) = SerializeThenInt(FailingValue, typeof(string));

        ((string?)members.SelectToken("after.value")).Should().Be("42");
        ((string?)members.SelectToken("failing.type")).Should().Be("String");
        ShouldBeJsonNull(members.SelectToken("failing.value"));
        HasRuntimeError(incompleteReasons).Should().BeTrue();
    }

    private static void ShouldBeJsonNull(JToken? token)
    {
        token.Should().NotBeNull();
        token!.Type.Should().Be(JTokenType.Null);
    }

    private static (JObject Members, uint IncompleteReasons) SerializeThenInt(object failing, Type failingType)
    {
        using var output = new StringWriter();
        using var writer = new FailingValueWriter(output);
        uint incompleteReasons = 0;

        writer.WriteStartObject();
        DebuggerSnapshotSerializer.Serialize(failing, failingType, "failing", writer, Limits, ref incompleteReasons);
        DebuggerSnapshotSerializer.Serialize(42, typeof(int), "after", writer, Limits, ref incompleteReasons);
        writer.WriteEndObject();
        writer.Flush();

        return (JObject.Parse(output.ToString()), incompleteReasons);
    }

    private static bool HasRuntimeError(uint incompleteReasons)
        => (incompleteReasons & (1u << (int)MetricTags.DebuggerCaptureIncompleteReason.RuntimeError)) != 0;

    private sealed class TextHolder
    {
        public string? Text { get; set; }
    }

    // Fails after the member's name, type and "value" property are written, as a value whose ToString throws would.
    private sealed class FailingValueWriter : JsonTextWriter
    {
        public FailingValueWriter(TextWriter output)
            : base(output)
        {
        }

        public override void WriteValue(string? value)
        {
            if (value == FailingValue)
            {
                throw new InvalidOperationException("Writing the value failed");
            }

            base.WriteValue(value);
        }
    }
}
