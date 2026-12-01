// <copyright file="ExceptionReplayShadowStackTests.cs" company="Datadog">
// Unless explicitly stated otherwise all files in this repository are licensed under the Apache 2 License.
// This product includes software developed at Datadog (https://www.datadoghq.com/). Copyright 2017 Datadog, Inc.
// </copyright>

#nullable enable

using System;
using System.Reflection;
using System.Runtime.CompilerServices;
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
                    return ShadowStackHolder.ShadowStack;
                });

            ShadowStackHolder.EndRequest(tree);
            requestEnded.Set();

            (await leftOverWork).Should().BeNull();
            ShadowStackHolder.ShadowStack.Should().BeNull();
        }
        finally
        {
            requestEnded.Set();
            ShadowStackHolder.EndRequest(tree);
        }
    }

    [Fact]
    public void WorkLeftRunningByRequest_WhileTheThreadRunsAnotherRequest_IsNotTracked()
    {
        var contextWithoutRequest = ExecutionContext.Capture()!;
        var request = ShadowStackHolder.BeginRequest();
        ShadowStackTree? other = null;

        try
        {
            ShadowStackHolder.EndRequest(request);
            other = BeginRequestInItsOwnContext(contextWithoutRequest);

            ShadowStackHolder.GetShadowStackForTracking().Should().BeNull();
            ShadowStackHolder.ShadowStack.Should().BeNull();
        }
        finally
        {
            if (other is not null)
            {
                ShadowStackHolder.EndRequest(other);
            }

            ShadowStackHolder.EndRequest(request);
        }
    }

    [Theory]
    [CombinatorialData]
    public void NestedRequest_WhenEnded_TracksOuterRequestAgain(bool endOnOtherThread)
    {
        var contextWithoutRequest = ExecutionContext.Capture()!;
        var outer = ShadowStackHolder.BeginRequest();

        try
        {
            outer.AddUniqueId(7).Should().BeTrue();

            var inner = ShadowStackHolder.BeginRequest();
            ShadowStackHolder.ShadowStack.Should().BeSameAs(inner);

            if (endOnOtherThread)
            {
                // This thread keeps the ended tree as its own.
                var otherThread = new Thread(() => ShadowStackHolder.EndRequest(inner));
                otherThread.Start();
                otherThread.Join();
            }
            else
            {
                ShadowStackHolder.EndRequest(inner);
            }

            ShadowStackHolder.ShadowStack.Should().BeSameAs(outer);
            outer.AddUniqueId(7).Should().BeFalse();

            // Work without a tree in its execution context falls back to this thread's tree: reporting and tracking agree on whether there is one.
            ShadowStackTree? reported = null;
            ShadowStackTree? tracked = null;
            ExecutionContext.Run(
                contextWithoutRequest.CreateCopy(),
                _ =>
                {
                    reported = ShadowStackHolder.ShadowStack;
                    tracked = ShadowStackHolder.GetShadowStackForTracking();
                },
                null);
            (reported is null).Should().Be(tracked is null);
            (tracked is null).Should().Be(endOnOtherThread);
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
            ShadowStackTree? visibleWithoutRequest = request;
            ExecutionContext.Run(contextWithoutRequest.CreateCopy(), _ => visibleWithoutRequest = ShadowStackHolder.ShadowStack, null);
            visibleWithoutRequest.Should().BeNull();
        }
        finally
        {
            ShadowStackHolder.EndRequest(request);
        }
    }

    [Fact]
    public void WorkWithoutRequestExecutionContext_AfterItsRequestEnded_IsTrackedForTheNextRequest()
    {
        var method = typeof(ExceptionReplayShadowStackTests).GetMethod(nameof(InstrumentedMethod), BindingFlags.NonPublic | BindingFlags.Static)!;
        var contextWithoutRequest = ExecutionContext.Capture()!;
        var exception = new InvalidOperationException();
        ShadowStackTree? first = null;
        ShadowStackTree? second = null;

        try
        {
            // One context for all the work, as a background loop's, while requests run on the same thread in their own contexts.
            ExecutionContext.Run(
                contextWithoutRequest.CreateCopy(),
                _ =>
                {
                    first = BeginRequestInItsOwnContext(contextWithoutRequest);
                    var forFirst = ShadowStackHolder.GetShadowStackForTracking()!;
                    forFirst.Leave(forFirst.Enter(method), exception);
                    forFirst.ContainsReport(exception).Should().BeTrue();

                    // No live request on the thread: the context has no tree, and the ended one lets go of its frames.
                    ShadowStackHolder.EndRequest(first);
                    ShadowStackHolder.ShadowStack.Should().BeNull();
                    ShadowStackHolder.GetShadowStackForTracking().Should().BeNull();
                    forFirst.ContainsReport(exception).Should().BeFalse();

                    second = BeginRequestInItsOwnContext(contextWithoutRequest);
                    ShadowStackHolder.ShadowStack.Should().BeSameAs(second);
                    var forSecond = ShadowStackHolder.GetShadowStackForTracking();
                    forSecond.Should().NotBeNull().And.NotBeSameAs(forFirst);
                    forSecond!.Owner.Should().BeSameAs(second);
                    ShadowStackHolder.ShadowStack.Should().BeSameAs(forSecond);
                },
                null);
        }
        finally
        {
            if (first is not null)
            {
                ShadowStackHolder.EndRequest(first);
            }

            if (second is not null)
            {
                ShadowStackHolder.EndRequest(second);
            }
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

    [Fact]
    public void Process_ExitAfterAnotherTreeBecameCurrent_LeavesTheTreeTheMethodEnteredOn()
    {
        var method = typeof(ExceptionReplayShadowStackTests).GetMethod(nameof(InstrumentedMethod), BindingFlags.NonPublic | BindingFlags.Static)!;
        var processor = new ExceptionReplayProcessor("probe-id", new MethodUniqueIdentifier(method.Module.ModuleVersionId, method.MetadataToken, method), maxFramesToCapture: 4);
        var request = ShadowStackHolder.BeginRequest();
        ShadowStackTree? nested = null;

        try
        {
            processor.TryBeginProcess(default, out var snapshotCreator).Should().BeTrue();
            var entry = new CaptureInfo<object>(methodMetadataIndex: 0, MethodState.EntryStart, method: method);
            processor.Process(ref entry, snapshotCreator!, default).Should().BeTrue();
            request.CurrentStackFrameNode.Should().NotBeNull();

            // A root span started inside the method makes another tree current before the method exits.
            nested = ShadowStackHolder.BeginRequest();
            var exit = new CaptureInfo<object>(methodMetadataIndex: 0, MethodState.ExitStart, method: method);
            processor.Process(ref exit, snapshotCreator!, default);

            request.CurrentStackFrameNode.Should().BeNull();
            nested.CurrentStackFrameNode.Should().BeNull();
        }
        finally
        {
            if (nested is not null)
            {
                ShadowStackHolder.EndRequest(nested);
            }

            ShadowStackHolder.EndRequest(request);
        }
    }

    [Fact]
    public void Process_ExitAfterRequestEnded_ReturnsFalse()
    {
        var method = typeof(ExceptionReplayShadowStackTests).GetMethod(nameof(InstrumentedMethod), BindingFlags.NonPublic | BindingFlags.Static)!;
        var processor = new ExceptionReplayProcessor("probe-id", new MethodUniqueIdentifier(method.Module.ModuleVersionId, method.MetadataToken, method), maxFramesToCapture: 4);
        var request = ShadowStackHolder.BeginRequest();

        try
        {
            processor.TryBeginProcess(default, out var snapshotCreator).Should().BeTrue();
            var entry = new CaptureInfo<object>(methodMetadataIndex: 0, MethodState.EntryStart, method: method);
            processor.Process(ref entry, snapshotCreator!, default).Should().BeTrue();

            ShadowStackHolder.EndRequest(request);

            var exit = new CaptureInfo<object>(methodMetadataIndex: 0, MethodState.ExitStart, method: method);
            processor.Process(ref exit, snapshotCreator!, default).Should().BeFalse();
        }
        finally
        {
            ShadowStackHolder.EndRequest(request);
        }
    }

    [Fact]
    public async Task TwoTreesInOneExecutionContext_KeepTheirOwnActiveFrames()
    {
        var method = typeof(ExceptionReplayShadowStackTests).GetMethod(nameof(InstrumentedMethod), BindingFlags.NonPublic | BindingFlags.Static)!;
        var outer = ShadowStackHolder.BeginRequest();
        var nested = ShadowStackHolder.BeginRequest();

        try
        {
            var outerFrame = outer.Enter(method);
            var nestedFrame = nested.Enter(method);

            outer.CurrentStackFrameNode.Should().BeSameAs(outerFrame);
            nested.CurrentStackFrameNode.Should().BeSameAs(nestedFrame);

            var outerFrameInChild = await Task.Run(
                () =>
                {
                    nested.Enter(method);
                    return outer.CurrentStackFrameNode;
                });

            outerFrameInChild.Should().BeSameAs(outerFrame);
            nested.CurrentStackFrameNode.Should().BeSameAs(nestedFrame);

            // The nested request ends before its frame leaves; the outer frame's exit drops it.
            ShadowStackHolder.EndRequest(nested);
            outer.Leave(outerFrame);

            outer.CurrentStackFrameNode.Should().BeNull();
            nested.CurrentStackFrameNode.Should().BeNull();
        }
        finally
        {
            ShadowStackHolder.EndRequest(nested);
            ShadowStackHolder.EndRequest(outer);
        }
    }

    [Fact]
    public void FrameLeavingAfterRequestEnded_DoesNotMakeItsParentActive()
    {
        var method = typeof(ExceptionReplayShadowStackTests).GetMethod(nameof(InstrumentedMethod), BindingFlags.NonPublic | BindingFlags.Static)!;
        var request = ShadowStackHolder.BeginRequest();
        request.Enter(method);
        var child = request.Enter(method);

        ShadowStackHolder.EndRequest(request);
        request.Leave(child);

        request.CurrentStackFrameNode.Should().BeNull();
    }

    [Fact]
    public void RequestEndingWhileAFrameIsActive_DoesNotKeepTheFrameInTheExecutionContext()
    {
        var method = typeof(ExceptionReplayShadowStackTests).GetMethod(nameof(InstrumentedMethod), BindingFlags.NonPublic | BindingFlags.Static)!;
        var firstFrame = EnterAndEndRequest(method);
        EnterAndEndRequest(method);

        GC.Collect();
        GC.WaitForPendingFinalizers();

        firstFrame.IsAlive.Should().BeFalse();
    }

    // The frame never leaves, as when the request ends before the method returns.
    [MethodImpl(MethodImplOptions.NoInlining)]
    private static WeakReference EnterAndEndRequest(MethodBase method)
    {
        var tree = ShadowStackHolder.BeginRequest();
        var frame = new WeakReference(tree.Enter(method));
        ShadowStackHolder.EndRequest(tree);
        return frame;
    }

    // The request runs on this thread, in an execution context of its own.
    private static ShadowStackTree BeginRequestInItsOwnContext(ExecutionContext context)
    {
        ShadowStackTree? tree = null;
        ExecutionContext.Run(context.CreateCopy(), _ => tree = ShadowStackHolder.BeginRequest(), null);
        return tree!;
    }

    private static void InstrumentedMethod()
    {
    }
}
