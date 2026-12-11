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

    [Theory]
    [InlineData(false, "failing")]
    [InlineData(true, "failing.fields.Text")]
    public void Serialize_WhenValueFailsHalfWritten_LaterMembersAreWritten(bool failsInField, string failedValuePath)
    {
        object failing = failsInField ? new TextHolder { Text = FailingValue } : FailingValue;

        var (members, incompleteReasons) = SerializeFollowedByInt(failing);

        ((string?)members.SelectToken("after.value")).Should().Be("42");
        ((string?)members.SelectToken($"{failedValuePath}.type")).Should().Be("String");
        members.SelectToken($"{failedValuePath}.value").Should().BeOfType<JValue>().Which.Type.Should().Be(JTokenType.Null);
        (incompleteReasons & (1u << (int)MetricTags.DebuggerCaptureIncompleteReason.RuntimeError)).Should().NotBe(0);
    }

    private static (JObject Members, uint IncompleteReasons) SerializeFollowedByInt(object failing)
    {
        using var output = new StringWriter();
        using var writer = new FailingValueWriter(output);
        uint incompleteReasons = 0;

        writer.WriteStartObject();
        DebuggerSnapshotSerializer.Serialize(failing, failing.GetType(), "failing", writer, Limits, ref incompleteReasons);
        DebuggerSnapshotSerializer.Serialize(42, typeof(int), "after", writer, Limits, ref incompleteReasons);
        writer.WriteEndObject();
        writer.Flush();

        return (JObject.Parse(output.ToString()), incompleteReasons);
    }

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
