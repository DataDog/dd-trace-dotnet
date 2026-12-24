// <copyright file="DebuggerSnapshotSerializerBudgetTests.cs" company="Datadog">
// Unless explicitly stated otherwise all files in this repository are licensed under the Apache 2 License.
// This product includes software developed at Datadog (https://www.datadoghq.com/). Copyright 2017 Datadog, Inc.
// </copyright>

#nullable enable

using System.Diagnostics;
using System.Globalization;
using Datadog.Trace.Debugger;
using Datadog.Trace.Debugger.Expressions;
using Datadog.Trace.Debugger.Snapshots;
using Datadog.Trace.Telemetry.Metrics;
using FluentAssertions;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;
using Xunit;
using static Datadog.Trace.Tests.Debugger.DebuggerSnapshotSerializerGuardrailTests;
using static Datadog.Trace.Tests.Debugger.DebuggerSnapshotSerializerPrimitiveArrayTests;

namespace Datadog.Trace.Tests.Debugger;

public class DebuggerSnapshotSerializerBudgetTests
{
    private static readonly CaptureLimitInfo Limits = new(
        MaxReferenceDepth: DebuggerSettings.DefaultMaxDepthToSerialize,
        MaxCollectionSize: DebuggerSettings.DefaultMaxNumberOfItemsInCollectionToCopy,
        MaxLength: DebuggerSettings.DefaultMaxStringLength,
        MaxFieldCount: DebuggerSettings.DefaultMaxNumberOfFieldsToCopy);

    [Fact]
    public void Budget_WithDebuggerAttached_NeverTimesOut()
    {
        var budget = SerializationBudget.Create(maxSerializationTimeInMilliseconds: 0, isDebuggerAttached: true);

        budget.Resume();
        budget.TimedOutNow().Should().BeFalse();
    }

    [Theory]
    [CombinatorialData]
    public void Budget_CountsOnlyTimeWhileRunning(bool ranUntilNow)
    {
        const int budgetMilliseconds = 60_000;
        var budget = SerializationBudget.Create(budgetMilliseconds, isDebuggerAttached: false);

        // Resumed twice the budget ago, then paused either now or at once.
        var resumedAt = Stopwatch.GetTimestamp() - (2 * budgetMilliseconds * Stopwatch.Frequency / 1000);
        budget.ResumeAt(resumedAt);
        budget.PauseAt(ranUntilNow ? Stopwatch.GetTimestamp() : resumedAt);
        budget.Resume();

        budget.TimedOutNow().Should().Be(ranUntilNow);
    }

    [Fact]
    public void Serialize_PausesTheBudget()
    {
        var budget = CreateTestBudget();
        Serialize(new Outer(), typeof(Outer), Limits, fastPathDisabled: false, budget: budget);

        // A paused budget doesn't read the clock: with no time left, it only times out once resumed.
        budget.Value.Expire();
        budget.Value.TimedOutNow().Should().BeFalse();
    }

    [Fact]
    public void Snapshot_EntryArgumentsShareOneBudget_ReturnHasItsOwn()
    {
        using var snapshotCreator = new DebuggerSnapshotCreator(isFullSnapshot: true, ProbeLocation.Method, hasCondition: false, [], Limits, processTagsProvider: static () => null, serviceNameProvider: static () => "test-service");
        snapshotCreator.StartEntry();
        snapshotCreator.CaptureArgument(1, "first");

        // As if serializing "first" had used up the budget of the method entry.
        snapshotCreator.CurrentSerializationBudget.Expire();
        snapshotCreator.CaptureArgument(2, "second");
        snapshotCreator.CaptureArgument<string?>(null, "third");
        snapshotCreator.EndEntry();

        snapshotCreator.StartReturn();
        snapshotCreator.CaptureLocal(3, "@return");
        snapshotCreator.EndReturn();

        var captures = JObject.Parse(snapshotCreator.Complete().GetSnapshotJson())["debugger"]!["snapshot"]!["captures"]!;
        captures["entry"]!["arguments"]!["first"]!["value"]!.Value<string>().Should().Be("1");
        captures["entry"]!["arguments"]!["second"]!.ToString(Formatting.None).Should().Be("""{"type":"Int32","notCapturedReason":"timeout"}""");
        captures["entry"]!["arguments"]!["third"]!.ToString(Formatting.None).Should().Be("""{"type":"String","isNull":"true"}""");
        captures["return"]!["locals"]!["@return"]!["value"]!.Value<string>().Should().Be("3");
        HasReason(snapshotCreator.IncompleteReasons, MetricTags.DebuggerCaptureIncompleteReason.Timeout).Should().BeTrue();
    }

    [Fact]
    public void ObjectWalkWithoutCollections_StopsAtTimeout()
    {
        // Formatting _first, a negative int, asks the culture for its NumberFormatInfo, which uses up the budget.
        var (json, incompleteReasons) = Serialize(
            new Outer(),
            typeof(Outer),
            Limits,
            fastPathDisabled: false,
            before: static budget => CultureInfo.CurrentCulture = new FailingNumberFormatCulture(1, ElementFailure.TimeOut, budget));

        json.Should().Be("""{"arg":{"type":"Outer","fields":{"_inner":{"type":"Inner","fields":{"_first":{"type":"Int32","value":"-1"}},"notCapturedReason":"timeout"}},"notCapturedReason":"timeout"}}""");
        HasReason(incompleteReasons, MetricTags.DebuggerCaptureIncompleteReason.Timeout).Should().BeTrue();
    }

    [Fact]
    public void FieldDiscovery_AfterDeadline_StopsAndTheObjectIsStillMarkedTimedOut()
    {
        var budget = CreateTestBudget();
        budget.Value.Resume();
        budget.Value.Expire();

        SnapshotSerializerFieldsAndPropsSelector.CreateDeepClonerFieldsAndPropsSelector(typeof(Outer)).GetFieldsAndProps(typeof(Outer), new Outer(), budget.Value).Should().BeEmpty();

        var (json, _) = Serialize(new Outer(), typeof(Outer), Limits, fastPathDisabled: false, budget: budget);
        json.Should().Be("""{"arg":{"type":"Outer","notCapturedReason":"timeout"}}""");
    }

    [Fact]
    public void CustomerOperationCanceledException_IsNotReportedAsTimeout()
    {
        var (_, incompleteReasons) = Serialize(
            new Outer(),
            typeof(Outer),
            Limits,
            fastPathDisabled: false,
            before: static budget => CultureInfo.CurrentCulture = new FailingNumberFormatCulture(1, ElementFailure.ThrowCanceled, budget));

        HasReason(incompleteReasons, MetricTags.DebuggerCaptureIncompleteReason.Timeout).Should().BeFalse();
        HasReason(incompleteReasons, MetricTags.DebuggerCaptureIncompleteReason.RuntimeError).Should().BeTrue();
    }

#pragma warning disable CS0414 // Fields are read by the serializer through reflection.
    private sealed class Outer
    {
        private readonly Inner _inner = new();
        private readonly int _after = 3;
    }

    private sealed class Inner
    {
        private readonly int _first = -1;
        private readonly int _second = 2;
    }
#pragma warning restore CS0414
}
