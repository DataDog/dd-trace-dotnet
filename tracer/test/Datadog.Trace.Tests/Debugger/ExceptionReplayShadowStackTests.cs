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
    private static readonly MethodInfo Method = ((Action)InstrumentedMethod).Method;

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

            // Only the thread that ends a request switches its fallback back to the outer request.
            // Another thread's fallback returns once the outer request tracks on it again.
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

        try
        {
            ShadowStackHolder.EndRequest(first);
            second.Outer.Should().BeSameAs(first);

            ShadowStackHolder.EndRequest(second);

            second.Outer.Should().BeNull();
        }
        finally
        {
            ShadowStackHolder.EndRequest(second);
        }
    }

    [Fact]
    public void WorkWithoutRequestExecutionContext_AfterItsRequestEnded_IsTrackedForTheNextRequest()
    {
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
                    forFirst.Owner.Should().BeSameAs(first);
                    forFirst.Leave(forFirst.Enter(Method), exception);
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
        var processor = CreateProcessor();
        var tree = ShadowStackHolder.BeginRequest();

        try
        {
            processor.TryBeginProcess(default, out var snapshotCreator).Should().BeTrue();

            ShadowStackHolder.EndRequest(tree);

            var entry = Capture(MethodState.EntryStart);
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
        var processor = CreateProcessor();
        var request = ShadowStackHolder.BeginRequest();
        ShadowStackTree? nested = null;

        try
        {
            processor.TryBeginProcess(default, out var snapshotCreator).Should().BeTrue();
            var entry = Capture(MethodState.EntryStart);
            processor.Process(ref entry, snapshotCreator!, default).Should().BeTrue();
            request.CurrentStackFrameNode.Should().NotBeNull();

            // A root span started inside the method makes another tree current before the method exits.
            nested = ShadowStackHolder.BeginRequest();
            var exit = Capture(MethodState.ExitStart);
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
    public async Task TwoTreesInOneExecutionContext_KeepTheirOwnActiveFrames()
    {
        var outer = ShadowStackHolder.BeginRequest();
        var nested = ShadowStackHolder.BeginRequest();

        try
        {
            var outerFrame = outer.Enter(Method);
            var nestedFrame = nested.Enter(Method);

            outer.CurrentStackFrameNode.Should().BeSameAs(outerFrame);
            nested.CurrentStackFrameNode.Should().BeSameAs(nestedFrame);

            var outerFrameInChild = await Task.Run(
                () =>
                {
                    nested.Enter(Method);
                    return outer.CurrentStackFrameNode;
                });

            outerFrameInChild.Should().BeSameAs(outerFrame);
            nested.CurrentStackFrameNode.Should().BeSameAs(nestedFrame);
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
        var request = ShadowStackHolder.BeginRequest();
        request.Enter(Method);
        var child = request.Enter(Method);

        ShadowStackHolder.EndRequest(request);
        request.Leave(child);

        request.CurrentStackFrameNode.Should().BeNull();
    }

    [Fact]
    public void RequestEndingWhileAFrameIsActive_DoesNotKeepTheFrameInTheExecutionContext()
    {
        var firstFrame = EnterAndEndRequest();
        EnterAndEndRequest();

        GC.Collect();
        GC.WaitForPendingFinalizers();

        firstFrame.IsAlive.Should().BeFalse();
    }

    // The frame never leaves, as when the request ends before the method returns.
    [MethodImpl(MethodImplOptions.NoInlining)]
    private static WeakReference EnterAndEndRequest()
    {
        var tree = ShadowStackHolder.BeginRequest();
        var frame = new WeakReference(tree.Enter(Method));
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

    private static ExceptionReplayProcessor CreateProcessor()
        => new("probe-id", new MethodUniqueIdentifier(Method.Module.ModuleVersionId, Method.MetadataToken, Method), maxFramesToCapture: 4);

    private static CaptureInfo<object> Capture(MethodState state)
        => new(methodMetadataIndex: 0, state, method: Method);

    private static void InstrumentedMethod()
    {
    }
}
