// <copyright file="StackWalkerTests.cs" company="Datadog">
// Unless explicitly stated otherwise all files in this repository are licensed under the Apache 2 License.
// This product includes software developed at Datadog (https://www.datadoghq.com/). Copyright 2017 Datadog, Inc.
// </copyright>

#nullable enable

using System;
using System.Diagnostics;
using System.Reflection;
using System.Runtime.CompilerServices;
using Datadog.Trace.AppSec;
using Datadog.Trace.Iast;
using FluentAssertions;
using Xunit;

namespace Datadog.Trace.Security.Unit.Tests.IAST
{
    public class StackWalkerTests
    {
        [Theory]
        [InlineData("System", true)]
        [InlineData("SystemOfGame", false)]
        [InlineData("systemofgame", false)]
        [InlineData("System.OfGame", true)]
        [InlineData("system.ofgame", true)]
        [InlineData("Datadog.Trace", true)]
        [InlineData("MySqlConnector", true)]
        [InlineData("MySqlHelper", false)]
        public void CheckAssemblyExclussion(string assemblyName, bool outcome)
        {
            // we check twice to make sure that the cache does not change the outcome
            StackWalker.MustSkipAssembly(assemblyName).Should().Be(outcome);
            StackWalker.MustSkipAssembly(assemblyName).Should().Be(outcome);
        }

        [Fact]
        public void GivenAStack_WhenGetStackTrace_ThenTheTargetFrameIsTheFirstNonExcludedCaller()
        {
            var stack = Capture();

            stack.Should().NotBeNull();
            StackWalker.TryGetFrame(stack!, out var frame, out _).Should().BeTrue();
            frame!.GetMethod()!.DeclaringType.Should().Be(typeof(StackWalkerTests));
            frame.GetMethod()!.Name.Should().Be(nameof(GivenAStack_WhenGetStackTrace_ThenTheTargetFrameIsTheFirstNonExcludedCaller));
        }

        [Fact]
        public void GivenExcludedFramesBeforeTheTarget_WhenTryGetFrame_ThenTheyAreSkipped()
        {
            // Lazy<T> lives in an excluded assembly, so the target is not simply the first frame.
            var stack = new Lazy<StackTrace?>(Capture).Value;

            stack.Should().NotBeNull();
            StackWalker.TryGetFrame(stack!, out var frame, out _).Should().BeTrue();
            frame!.GetMethod()!.Name.Should().Be(nameof(GivenExcludedFramesBeforeTheTarget_WhenTryGetFrame_ThenTheyAreSkipped));
        }

        [Fact]
        public void GivenACallerWithoutDebugInfo_WhenTryGetFrame_ThenTheFirstCallerWithDebugInfoIsChosenButTheIdentityStaysOnTheFirstCaller()
        {
            var stack = new FakeStackTrace(
                new FakeStackFrame(typeof(object).GetMethod(nameof(ToString))!, line: 10),
                new FakeStackFrame(typeof(NoPdbCaller).GetMethod(nameof(NoPdbCaller.Call))!, line: 0),
                new FakeStackFrame(typeof(PdbCaller).GetMethod(nameof(PdbCaller.Call))!, line: 42),
                new FakeStackFrame(typeof(OtherPdbCaller).GetMethod(nameof(OtherPdbCaller.Call))!, line: 7));

            StackWalker.TryGetFrame(stack, out var frame, out var identityFrame).Should().BeTrue();
            frame!.GetMethod()!.DeclaringType.Should().Be(typeof(PdbCaller));
            frame.GetFileLineNumber().Should().Be(42);
            identityFrame!.GetMethod()!.DeclaringType.Should().Be(typeof(NoPdbCaller));
        }

        [Fact]
        public void GivenNoCallerWithDebugInfo_WhenTryGetFrame_ThenTheFirstNonExcludedCallerIsKept()
        {
            var stack = new FakeStackTrace(
                new FakeStackFrame(typeof(object).GetMethod(nameof(ToString))!, line: 10),
                new FakeStackFrame(typeof(NoPdbCaller).GetMethod(nameof(NoPdbCaller.Call))!, line: 0),
                new FakeStackFrame(typeof(PdbCaller).GetMethod(nameof(PdbCaller.Call))!, line: 0));

            StackWalker.TryGetFrame(stack, out var frame, out var identityFrame).Should().BeTrue();
            frame!.GetMethod()!.DeclaringType.Should().Be(typeof(NoPdbCaller));
            identityFrame.Should().BeSameAs(frame);
        }

        [Fact]
        public void GivenACallerWithALineButNoFileName_WhenTryGetFrame_ThenItIsNotConsideredToHaveDebugInfo()
        {
            var stack = new FakeStackTrace(
                new FakeStackFrame(typeof(NoPdbCaller).GetMethod(nameof(NoPdbCaller.Call))!, line: 42, fileName: string.Empty),
                new FakeStackFrame(typeof(PdbCaller).GetMethod(nameof(PdbCaller.Call))!, line: 7));

            StackWalker.TryGetFrame(stack, out var frame, out var identityFrame).Should().BeTrue();
            frame!.GetMethod()!.DeclaringType.Should().Be(typeof(PdbCaller));
            identityFrame!.GetMethod()!.DeclaringType.Should().Be(typeof(NoPdbCaller));
        }

        [Fact]
        public void GivenNoSourceInfoIsNeeded_WhenGetStackTrace_ThenNoFrameHasIt()
        {
            // the default capture resolves this frame's file, so the one below would if it resolved any
            Capture()!.GetFrame(0)!.GetFileName().Should().NotBeNullOrEmpty();

            var stack = CaptureWithoutSourceInfo();

            stack.Should().NotBeNull();
            stack!.GetFrames().Should().NotBeEmpty().And.OnlyContain(f => f.GetFileName() == null && f.GetFileLineNumber() == 0);
        }

        [Fact]
        public void GivenANearlyExhaustedStack_WhenGetStackTrace_ThenItBailsOutInsteadOfWalking()
        {
            RecurseUntilTheStackIsNearlyExhausted().Should().BeNull();
        }

        // StackWalker skips its own frame and its immediate caller, so going through this helper
        // leaves the target frame on whoever called it.
        [MethodImpl(MethodImplOptions.NoInlining)]
        private static StackTrace? Capture() => StackWalker.GetStackTrace();

        [MethodImpl(MethodImplOptions.NoInlining)]
        private static StackTrace? CaptureWithoutSourceInfo() => StackWalker.GetStackTrace(needSourceInfo: false);

        [MethodImpl(MethodImplOptions.NoInlining)]
        private static StackTrace? RecurseUntilTheStackIsNearlyExhausted()
        {
            if (ExecutionStackGuard.HasSufficientStack())
            {
                return RecurseUntilTheStackIsNearlyExhausted();
            }

            return StackWalker.GetStackTrace();
        }

        private sealed class NoPdbCaller
        {
            public void Call()
            {
            }
        }

        private sealed class PdbCaller
        {
            public void Call()
            {
            }
        }

        private sealed class OtherPdbCaller
        {
            public void Call()
            {
            }
        }
    }
}
