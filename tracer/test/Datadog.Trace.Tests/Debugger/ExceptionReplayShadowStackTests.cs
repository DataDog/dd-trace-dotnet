// <copyright file="ExceptionReplayShadowStackTests.cs" company="Datadog">
// Unless explicitly stated otherwise all files in this repository are licensed under the Apache 2 License.
// This product includes software developed at Datadog (https://www.datadoghq.com/). Copyright 2017 Datadog, Inc.
// </copyright>

#nullable enable

using System;
using System.Reflection;
using System.Threading;
using System.Threading.Tasks;
using Datadog.Trace.Debugger.ExceptionAutoInstrumentation;
using Datadog.Trace.Debugger.Expressions;
using FluentAssertions;
using Xunit;

namespace Datadog.Trace.Tests.Debugger;

public class ExceptionReplayShadowStackTests
{
    [Fact]
    public void AddUniqueId_AfterRequestEnded_DoesNotThrow()
    {
        var tree = ShadowStackHolder.BeginRequest();
        ShadowStackHolder.EndRequest(tree);

        var addAfterEnd = () => tree.AddUniqueId(42);

        addAfterEnd.Should().NotThrow();
    }

    [Fact]
    public async Task WorkLeftRunningByRequest_AfterRequestEnded_StopsTracking()
    {
        var tree = ShadowStackHolder.BeginRequest();
        using var requestEnded = new ManualResetEventSlim();

        try
        {
            var leftOverWork = Task.Run(
                () =>
                {
                    requestEnded.Wait();
                    return ShadowStackHolder.IsShadowStackTrackingEnabled;
                });

            ShadowStackHolder.EndRequest(tree);
            requestEnded.Set();

            (await leftOverWork).Should().BeFalse();
            ShadowStackHolder.IsShadowStackTrackingEnabled.Should().BeFalse();
        }
        finally
        {
            requestEnded.Set();
            ShadowStackHolder.EndRequest(tree);
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task NestedRequest_WhenEnded_TracksOuterRequestAgain(bool endOnOtherExecutionContext)
    {
        var outer = ShadowStackHolder.BeginRequest();

        try
        {
            outer.AddUniqueId(7).Should().BeTrue();

            var inner = ShadowStackHolder.BeginRequest();
            ShadowStackHolder.ShadowStack.Should().BeSameAs(inner);

            if (endOnOtherExecutionContext)
            {
                await Task.Run(() => ShadowStackHolder.EndRequest(inner));
            }
            else
            {
                ShadowStackHolder.EndRequest(inner);
            }

            ShadowStackHolder.ShadowStack.Should().BeSameAs(outer);
            ShadowStackHolder.IsShadowStackTrackingEnabled.Should().BeTrue();
            outer.AddUniqueId(7).Should().BeFalse();
        }
        finally
        {
            ShadowStackHolder.EndRequest(outer);
        }
    }

    [Fact]
    public void OverlappingRequests_WhenEnded_DoNotKeepEndedTreesLinked()
    {
        var first = ShadowStackHolder.BeginRequest();
        var second = ShadowStackHolder.BeginRequest();
        ShadowStackHolder.EndRequest(first);
        var third = ShadowStackHolder.BeginRequest();

        try
        {
            second.Outer.Should().BeSameAs(first);

            ShadowStackHolder.EndRequest(second);

            second.Outer.Should().BeNull();
            third.Outer.Should().BeSameAs(second);
        }
        finally
        {
            ShadowStackHolder.EndRequest(second);
            ShadowStackHolder.EndRequest(third);
        }
    }

    [Fact]
    public void WorkWithoutRequestExecutionContext_IsTrackedSeparately_AndEndsWithRequest()
    {
        var contextWithoutRequest = ExecutionContext.Capture()!;
        var request = ShadowStackHolder.BeginRequest();
        ShadowStackTree? separateTree = null;

        try
        {
            ExecutionContext.Run(contextWithoutRequest.CreateCopy(), _ => separateTree = ShadowStackHolder.GetShadowStackForTracking(), null);

            separateTree.Should().NotBeNull().And.NotBeSameAs(request);
            separateTree!.IsEnded.Should().BeFalse();

            ShadowStackHolder.EndRequest(request);

            separateTree.IsEnded.Should().BeTrue();
            var enabledWithoutRequest = true;
            ExecutionContext.Run(contextWithoutRequest.CreateCopy(), _ => enabledWithoutRequest = ShadowStackHolder.IsShadowStackTrackingEnabled, null);
            enabledWithoutRequest.Should().BeFalse();
        }
        finally
        {
            ShadowStackHolder.EndRequest(request);
        }
    }

    [Fact]
    public void Process_AfterRequestEnded_DoesNotTrackFrames()
    {
        var method = typeof(ExceptionReplayShadowStackTests).GetMethod(nameof(InstrumentedMethod), BindingFlags.NonPublic | BindingFlags.Static)!;
        var processor = new ExceptionReplayProcessor("probe-id", new MethodUniqueIdentifier(method.Module.ModuleVersionId, method.MetadataToken, method), maxFramesToCapture: 4);
        var tree = ShadowStackHolder.BeginRequest();

        try
        {
            processor.TryBeginProcess(default, out var snapshotCreator).Should().BeTrue();

            ShadowStackHolder.EndRequest(tree);

            var entry = new CaptureInfo<object>(methodMetadataIndex: 0, MethodState.EntryStart, method: method);
            processor.Process(ref entry, snapshotCreator!, default).Should().BeFalse();
            tree.CurrentStackFrameNode.Should().BeNull();
            processor.TryBeginProcess(default, out _).Should().BeFalse();
        }
        finally
        {
            ShadowStackHolder.EndRequest(tree);
        }
    }

    private static void InstrumentedMethod()
    {
    }
}
