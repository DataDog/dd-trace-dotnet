// <copyright file="AsyncStacksTest.cs" company="Datadog">
// Unless explicitly stated otherwise all files in this repository are licensed under the Apache 2 License.
// This product includes software developed at Datadog (https://www.datadoghq.com/). Copyright 2022 Datadog, Inc.
// </copyright>

using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using Datadog.Profiler.IntegrationTests.Helpers;
using Datadog.Profiler.IntegrationTests.Helpers.Profiles;
using FluentAssertions;
using FluentAssertions.Execution;
using Xunit.Abstractions;

namespace Datadog.Profiler.IntegrationTests.AsyncStacks
{
    public class AsyncStacksTest(ITestOutputHelper output)
    {
        private const string AppModule = "Samples.Computer01";
        private const string CoreLib = "System.Private.CoreLib";
        private const string ScenarioType = AppModule + ".AsyncStackScenarios";
        private const string CopyBodyPrefix = "<CopyToAsync>g__Core|";
        private const string NestedCopyReadMarker = "BeforeNestedCopyReadMarker";

        [TestAppFact(TestApplication.Computer01, TestFramework.Net10)]
        public void CapturesPhysicalAsyncStacksWithCompilerAsync(TestAppContext app) =>
            CheckPhysicalAsyncStacks(app, runtimeAsync: false);

        [TestAppFact(TestApplication.Computer01RuntimeAsync, TestFramework.Net11)]
        public void CapturesPhysicalAsyncStacksWithRuntimeAsync(TestAppContext app) =>
            CheckPhysicalAsyncStacks(app, runtimeAsync: true);

        private void CheckPhysicalAsyncStacks(TestAppContext app, bool runtimeAsync)
        {
            var runner = new TestApplicationRunner(app, output, "--scenario 34 --dump-async-stacks")
            {
                UseTestRuntime = true,
                // Always finish the first pass for the live stacks. Give the x86 CLR walker more passes.
                Iterations = Environment.Is64BitProcess ? 4 : 7,
                MaxTestRunDuration = TimeSpan.FromMinutes(2),
            };
            runner.Environment.EnableOnly(ProfilerFeature.WallTime, ProfilerFeature.Cpu);
            // A marker lasts ~83 ms and may resume on any worker. Don't rotate only five threads per tick.
            runner.Environment.SetVariable(EnvironmentVariables.WallTimeThreadsThreshold, "64");
            // Inline socket completions would resume receive continuations on the epoll thread instead of the thread pool.
            runner.Environment.SetVariable("DOTNET_SYSTEM_NET_SOCKETS_INLINE_COMPLETIONS", "0");

            using var run = runner.Run();
            run.UploadCount.Should().BeGreaterThan(0);
            run.ProcessOutput.Should().Contain("Running Scenario AsyncStacks")
                         .And.Contain($"Async workload: .NETCoreApp,Version=v{(runtimeAsync ? "11.0" : "10.0")}, CoreCLR 11.")
                         .And.Contain($"Computer01 runtime-async: {runtimeAsync}")
                         .And.Contain("Stream.CopyToAsync runtime-async: True");
            foreach (var name in new[] { "sync", "completed", "gated", "timer", "socket", "task", "copy", "nested-copy", "completion", "outcome", "timer-chain", "timer-chain-fault", "when-all", "when-all-fault", "when-all-overlap-fault", "when-all-parallel-fault" })
            {
                run.ProcessOutput.Should().Contain($"Async case completed: {name}{Environment.NewLine}")
                             .And.Contain($"Async case: {name}{Environment.NewLine}Async stack: ");
            }

            var managedStacks = ReadManagedStacks(run.ProcessOutput);
            CheckStacks(
                run.Profiles.WithNonZeroValue(ProfileValue.CpuTime).CallStacks,
                run.Profiles.WithNonZeroValue(ProfileValue.WallTime).CallStacks,
                managedStacks,
                runtimeAsync);
        }

        private static Dictionary<(string Case, string Marker), List<ManagedFrame>> ReadManagedStacks(string stdout)
        {
            const string caseHeader = "Async case: ";
            const string stackHeader = "Async stack: ";
            const string framePrefix = "  Raw: ";
            var stacks = new Dictionary<(string Case, string Marker), List<ManagedFrame>>();
            string caseName = null;
            List<ManagedFrame> frames = null;
            using var reader = new StringReader(stdout);
            while (reader.ReadLine() is { } line)
            {
                if (line.StartsWith(caseHeader, StringComparison.Ordinal))
                {
                    caseName = line[caseHeader.Length..];
                    frames = null;
                }
                else if (line.StartsWith(stackHeader, StringComparison.Ordinal))
                {
                    caseName.Should().NotBeNull("a stack is always dumped after its case header");
                    frames = [];
                    stacks.Add((caseName, line[stackHeader.Length..]), frames);
                }
                else if (line.StartsWith(framePrefix, StringComparison.Ordinal))
                {
                    var fields = line[framePrefix.Length..].Split('\t');
                    fields.Should().HaveCount(3, "a raw frame is dumped as module, type and method: {0}", line);
                    frames.Should().NotBeNull("a raw frame is always dumped after its stack header");
                    frames.Add(new ManagedFrame(fields[0], fields[1], fields[2]));
                }
            }

            return stacks;
        }

        private static void CheckStacks(
            IReadOnlyList<StackTrace> cpuStacks,
            IReadOnlyList<StackTrace> wallStacks,
            IReadOnlyDictionary<(string Case, string Marker), List<ManagedFrame>> managedStacks,
            bool runtimeAsync)
        {
            var cpuCases = new HashSet<string>();
            var wallCases = new HashSet<string>();
            // Every stage checking caller absence resumes from the thread pool. Require() appends
            // this boundary to the callers whenever an absent list is given, so a truncated stack
            // cannot prove caller absence.
            var resumeBoundary = new ExpectedFrame("runtime-async or thread pool dispatch", IsResumeBoundary);
            var copyBody = new ExpectedFrame("Stream.CopyToAsync body", frame => frame.Module == CoreLib && frame.Type == "Stream" && frame.Function.StartsWith(CopyBodyPrefix, StringComparison.Ordinal));
            var gatedLeaf = AsyncBody("GatedLeafAsync", runtimeAsync);
            var gatedMiddle = AsyncBody("GatedMiddleAsync", runtimeAsync);
            var gatedOuter = AsyncBody("GatedOuterAsync", runtimeAsync);
            var copyEntry = AsyncBody("CopyEntryAsync", runtimeAsync);
            var nestedEntry = AsyncBody("NestedCopyEntryAsync", runtimeAsync);
            var bridge = AsyncBody("NestedReadBridgeAsync", runtimeAsync);

            Require("sync", "SynchronousMarker", [AppFrame("SynchronousLeaf"), AppFrame("SynchronousCaller")]);
            Require("completed", "CompletedMarker", [AsyncBody("CompletedLeafAsync", runtimeAsync), AsyncBody("CompletedMiddleAsync", runtimeAsync), AsyncBody("CompletedOuterAsync", runtimeAsync)]);
            Require("gated", "BeforeGateMarker", [gatedLeaf, gatedMiddle, gatedOuter]);
            Require("gated", "AfterFirstGateMarker", [gatedLeaf], [gatedMiddle, gatedOuter]);
            Require("gated", "AfterSecondGateMarker", [gatedLeaf], [gatedMiddle, gatedOuter]);
            Require("gated", "GatedMiddleMarker", [gatedMiddle]);
            Require("gated", "GatedOuterMarker", [gatedOuter]);
            Require("timer", "TimerMarker", [AsyncBody("TimerAsync", runtimeAsync)]);
            Require("socket", "ReceiveMarker", [AsyncBody("ReceiveAsync", runtimeAsync)]);
            Require("task", "TaskAdapterMarker", [AsyncBody("TaskAdapterAsync", runtimeAsync)]);

            Require("copy", "BeforeCopyReadMarker", [copyBody, copyEntry]);
            Require("copy", "SingleWriteMarker", [copyBody], [copyEntry]);
            Require("copy", "SingleCopyReturnedMarker", [copyEntry]);

            // Both occurrences of the same BCL body must be present in one stack, on opposite
            // sides of the bridge; separate samples or the two native variants don't count.
            Require("nested-copy", NestedCopyReadMarker, [copyBody, bridge, copyBody, nestedEntry]);
            Require("nested-copy", "InnerWriteMarker", [copyBody], [bridge, nestedEntry]);
            Require("nested-copy", "BridgeReturnedMarker", [bridge]);
            Require("nested-copy", "OuterWriteMarker", [copyBody], [nestedEntry]);
            Require("nested-copy", "NestedCopyReturnedMarker", [nestedEntry]);

            var completionDriver = AppFrame("CompleteAndWait");
            Require("completion", "InlineCompletionMarker", [AsyncBody("ObserveCompletionAsync", runtimeAsync), completionDriver]);
            Require("completion", "QueuedCompletionMarker", [AsyncBody("ObserveCompletionAsync", runtimeAsync)], [completionDriver]);
            Require("outcome", "FaultMarker", [AsyncBody("ObserveOutcomeAsync", runtimeAsync)]);
            Require("outcome", "CancellationMarker", [AsyncBody("ObserveOutcomeAsync", runtimeAsync)]);

            var timerLeaf = AsyncBody("TimerChainLeafAsync", runtimeAsync);
            var timerMiddle = AsyncBody("TimerChainMiddleAsync", runtimeAsync);
            var timerOuter = AsyncBody("TimerChainOuterAsync", runtimeAsync);
            var timerOuterCatches = AsyncBody("TimerChainOuterCatchesAsync", runtimeAsync);
            Require("timer-chain", "TimerChainBeforeDelayMarker", [timerLeaf, timerMiddle, timerOuter]);
            Require("timer-chain", "TimerChainLeafMarker", [timerLeaf], [timerMiddle, timerOuter]);
            // V1 may inline the continuation of an already-completing callee on its physical stack.
            Require("timer-chain", "TimerChainMiddleMarker", [timerMiddle], runtimeAsync ? [timerLeaf, timerOuter] : null);
            Require("timer-chain", "TimerChainOuterMarker", [timerOuter], runtimeAsync ? [timerLeaf, timerMiddle] : null);
            Require("timer-chain-fault", "TimerChainThrowMarker", [timerLeaf], [timerMiddle, timerOuterCatches]);
            Require("timer-chain-fault", "TimerChainCatchMarker", [timerOuterCatches], runtimeAsync ? [timerLeaf, timerMiddle] : null);

            var whenAllDriver = AsyncBody("RunWhenAllAsync", runtimeAsync);
            var whenAllObserver = AsyncBody("ObserveWhenAllAsync", runtimeAsync);
            var whenAllTimer = AsyncBody("WhenAllTimerAsync", runtimeAsync);
            foreach (var caseName in new[] { "when-all", "when-all-fault" })
            {
                Require(caseName, "WhenAllCompletedMarker", [AsyncBody("WhenAllCompletedAsync", runtimeAsync), whenAllDriver]);
                Require(caseName, "WhenAllBeforeJoinMarker", [whenAllObserver, whenAllDriver]);
                Require(caseName, "WhenAllReceiveMarker", [AsyncBody("WhenAllReceiveAsync", runtimeAsync)], [whenAllObserver, whenAllTimer]);
            }

            Require("when-all", "WhenAllTimerMarker", [whenAllTimer], [whenAllObserver]);
            Require("when-all", "WhenAllJoinedMarker", [whenAllObserver]);
            Require("when-all-fault", "WhenAllTimerThrowMarker", [whenAllTimer], [whenAllObserver]);
            Require("when-all-fault", "WhenAllCatchMarker", [whenAllObserver]);
            Require("when-all-overlap-fault", "WhenAllBeforeJoinMarker", [whenAllObserver, whenAllDriver]);
            Require("when-all-overlap-fault", "WhenAllTimerThrowMarker", [whenAllTimer], [whenAllObserver]);
            Require("when-all-overlap-fault", "WhenAllReceiveMarker", [AsyncBody("WhenAllReceiveAsync", runtimeAsync)], [whenAllObserver, whenAllTimer]);
            Require("when-all-overlap-fault", "WhenAllCatchMarker", [whenAllObserver]);
            Require("when-all-parallel-fault", "WhenAllBeforeJoinMarker", [whenAllObserver, AsyncBody("RunWhenAllParallelAsync", runtimeAsync)]);
            Require("when-all-parallel-fault", "WhenAllTimerThrowMarker", [whenAllTimer], [whenAllObserver]);
            Require("when-all-parallel-fault", "WhenAllReceiveMarker", [AsyncBody("WhenAllReceiveAsync", runtimeAsync)], [whenAllObserver, whenAllTimer]);
            Require("when-all-parallel-fault", "WhenAllCatchMarker", [whenAllObserver]);

            // Require both samplers to cover each multi-stage workload, even if they hit different markers.
            foreach (var group in managedStacks.Keys.GroupBy(key => key.Case).Where(group => group.Count() > 1))
            {
                cpuCases.Should().Contain(group.Key);
                wallCases.Should().Contain(group.Key);
            }

            void Require(string caseName, string marker, ExpectedFrame[] callers, ExpectedFrame[] absent = null)
            {
                var captured = managedStacks.Should().ContainKey((caseName, marker)).WhoseValue;
                if (absent is not null)
                {
                    callers = [.. callers, resumeBoundary];
                }

                // A previous case can resume the harness inline. Its completing frames below
                // RunAsync are not callers of this case and can differ between passes.
                var comparable = captured.TakeWhile(frame => !IsHarness(frame))
                                         .Where(frame => IsComparisonFrame(frame, marker, runtimeAsync))
                                         .ToArray();
                // Either pending branch can complete WhenAll last and run the observer inline.
                // Compare through the observer, not the winning branch from the first pass.
                if (marker == "WhenAllJoinedMarker")
                {
                    comparable = comparable.Take(2).ToArray();
                }

                var rawFrames = string.Join(Environment.NewLine, captured);
                comparable.Should().HaveCountGreaterThan(1, "the live StackTrace for {0}/{1} should contain the marker and a caller. Raw frames:{2}{3}", caseName, marker, Environment.NewLine, rawFrames);
                comparable[0].Function.Should().Be(marker, "the live StackTrace for {0}/{1} should start at the marker. Raw frames:{2}{3}", caseName, marker, Environment.NewLine, rawFrames);
                // Validate every sampler that saw the marker. A malformed complete stack is never a
                // sampling miss; a walk that stops early is, so the coverage rule below decides.
                var cpu = CheckSampledStack(cpuStacks, "CPU", caseName, marker, callers, absent, comparable);
                var wall = CheckSampledStack(wallStacks, "wall time", caseName, marker, callers, absent, comparable);
                if (cpu)
                {
                    cpuCases.Add(caseName);
                }

                if (wall)
                {
                    wallCases.Add(caseName);
                }

                // Windows CPU sampling only visits running threads with a positive CPU-time delta.
                // A short marker can expire while descheduled. On x86 the CLR-assisted wall walk
                // can also miss a marker, so require at least one sampler there.
                // No other marker can prove the CPU walker captured both CopyToAsync activations.
                var requireCpu = !OperatingSystem.IsWindows() || marker == NestedCopyReadMarker;
                var covered = Environment.Is64BitProcess ? wall && (cpu || !requireCpu) : cpu || wall;
                covered.Should().BeTrue("the required samplers should cover {0}/{1} (CPU={2}, wall time={3})", caseName, marker, cpu, wall);
            }
        }

        private static ExpectedFrame AppFrame(string name) => new(name, frame => frame.Module == AppModule && frame.Function == name);

        private static bool IsHarness(ManagedFrame frame) =>
            frame.Module == AppModule &&
            ((frame.Type == ScenarioType && frame.Function == "RunAsync") ||
             (frame.Type.StartsWith(ScenarioType + "+<RunAsync>d__", StringComparison.Ordinal) && frame.Function == "MoveNext"));

        private static bool IsHarness(StackFrame frame) =>
            frame.Module == AppModule &&
            (frame.Function == "RunAsync" ||
             (frame.Function == "MoveNext" && frame.Type.Contains("<RunAsync>d__", StringComparison.Ordinal)));

        // On Linux the sampled stack may skip DispatchContinuations and go straight to the thread pool.
        private static bool IsResumeBoundary(StackFrame frame) =>
            frame.Module == CoreLib &&
            ((frame.Type == "ThreadPoolWorkQueue" && frame.Function == "Dispatch") ||
             (frame.Type.Contains("RuntimeAsyncTask", StringComparison.Ordinal) && frame.Function == "DispatchContinuations"));

        // Every workload runs below the harness, resumes from a dispatch frame, or (when-all-parallel-fault
        // under compiler async) resumes inline at the root of the LongRunning thread that completes WhenAll.
        // A walk that reaches none of them stopped early and can't prove or disprove the callers.
        private static bool IsCompleteWalk(StackTrace stack) =>
            stack.Any(frame => IsHarness(frame) || IsResumeBoundary(frame) ||
                               (frame.Module == CoreLib && frame.Type == "Thread" && frame.Function == "StartCallback"));

        private static ExpectedFrame AsyncBody(string name, bool runtimeAsync) =>
            runtimeAsync
                ? AppFrame(name)
                : new ExpectedFrame($"{name}.MoveNext", frame => frame.Module == AppModule && frame.Function == "MoveNext" && frame.Type.Contains($"<{name}>d__", StringComparison.Ordinal));

        private static bool IsComparisonFrame(ManagedFrame frame, string marker, bool runtimeAsync)
        {
            // Compare workload bodies and markers. Helpers, scheduling frames, and wrappers
            // can vary with platform, inlining, and how the two stack walkers collect frames.
            if (frame.Module == CoreLib)
            {
                return frame.Type == "System.IO.Stream" && frame.Function.StartsWith(CopyBodyPrefix, StringComparison.Ordinal);
            }

            return frame.Module == AppModule &&
                   (frame.Type switch
                   {
                       ScenarioType => frame.Function == marker ||
                                       frame.Function is "SynchronousLeaf" or "SynchronousCaller" or "CompleteAndWait" ||
                                       (runtimeAsync && frame.Function.EndsWith("Async", StringComparison.Ordinal)),
                       ScenarioType + "+NestedCopySource" => runtimeAsync && frame.Function == "NestedReadBridgeAsync",
                       _ => !runtimeAsync && frame.Type.StartsWith(ScenarioType + "+", StringComparison.Ordinal) && frame.Function == "MoveNext",
                   });
        }

        private static bool CheckSampledStack(
            IReadOnlyList<StackTrace> stacks,
            string sampleType,
            string caseName,
            string marker,
            ExpectedFrame[] callers,
            ExpectedFrame[] absent,
            ManagedFrame[] managedFrames)
        {
            var markerFrame = AppFrame(marker);
            var caseMarker = caseName switch
            {
                // These markers identify the success case even when sampled outside BurnWhenAll.
                "when-all" when marker is "WhenAllTimerMarker" or "WhenAllJoinedMarker" => null,
                "when-all" => "BurnWhenAll",
                "when-all-fault" => "BurnWhenAllFault",
                "when-all-overlap-fault" => "BurnWhenAllOverlapFault",
                "when-all-parallel-fault" => "BurnWhenAllParallelFault",
                _ => null,
            };
            foreach (var stack in stacks)
            {
                if (IsCandidate(stack) && Matches(stack) && MatchesManagedFrames(stack))
                {
                    return true;
                }
            }

            var candidates = stacks.Where(IsCandidate).ToArray();
            var complete = candidates.Where(IsCompleteWalk).ToArray();
            if (complete.Length == 0)
            {
                return false;
            }

            var observed = string.Join($"{Environment.NewLine}{Environment.NewLine}", complete.Select(stack => stack.ToString()).Distinct().Take(5));
            var missingCallers = absent is null ? string.Empty : $" without [{string.Join(", ", absent.Select(frame => frame.Name))}]";
            var failure = $"No {sampleType} stack for {caseName}/{marker} contained [{string.Join(", ", callers.Select(frame => frame.Name))}]{missingCallers} "
                        + $"and matched the selected live StackTrace frames in order:{Environment.NewLine}{string.Join(Environment.NewLine, managedFrames)}"
                        + $"{Environment.NewLine}Matched {candidates.Length} of {stacks.Count} samples by marker, {complete.Length} of them complete. Observed complete stacks:{Environment.NewLine}{observed}";
            Execute.Assertion.FailWith("{0}", failure);
            return false;

            bool IsCandidate(StackTrace stack) =>
                stack.Any(markerFrame.Matches) && (caseMarker is null || stack.Any(AppFrame(caseMarker).Matches));

            bool Matches(StackTrace stack)
            {
                if (absent is not null && absent.Any(frame => stack.TakeWhile(item => !IsHarness(item)).Any(frame.Matches)))
                {
                    return false;
                }

                int next = 0;
                bool sawMarker = false;
                foreach (var frame in stack)
                {
                    if (IsHarness(frame))
                    {
                        break;
                    }

                    if (!sawMarker)
                    {
                        sawMarker = markerFrame.Matches(frame);
                    }
                    else if (callers[next].Matches(frame) && ++next == callers.Length)
                    {
                        return true;
                    }
                }

                return false;
            }

            bool MatchesManagedFrames(StackTrace stack)
            {
                int next = 0;
                foreach (var frame in stack)
                {
                    if (IsHarness(frame))
                    {
                        break;
                    }

                    if (managedFrames[next].Matches(frame) && ++next == managedFrames.Length)
                    {
                        return true;
                    }
                }

                return false;
            }
        }

        private readonly record struct ExpectedFrame(string Name, Func<StackFrame, bool> Matches);

        private readonly record struct ManagedFrame(string Module, string Type, string Function)
        {
            public bool Matches(StackFrame frame) =>
                frame.Module == Module &&
                frame.Function == Function &&
                // Reflection uses '+' for nested types; the profiler uses '.'.
                (frame.Namespace.Length == 0 ? frame.Type : $"{frame.Namespace}.{frame.Type}") == Type.Replace('+', '.');

            public override string ToString() => $"{Module}!{Type}.{Function}";
        }
    }
}
