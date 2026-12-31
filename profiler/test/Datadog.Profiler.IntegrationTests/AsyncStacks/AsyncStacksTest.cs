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
    // Checks that sampled stacks are correct through compiler-generated state machines and .NET 11
    // runtime-async frames. For each marker, a sampled walk must reach the dispatch or harness frames,
    // resolve the async bodies by name, and agree with the live StackTrace the app captured at the marker.
    // Scenario 34 has more cases (continuation inlining, faults, WhenAll). They characterize runtime
    // scheduling rather than the profiler, so they stay in the demo and are not checked here.
    public class AsyncStacksTest(ITestOutputHelper output)
    {
        private const string AppModule = "Samples.Computer01";
        private const string CoreLib = "System.Private.CoreLib";
        private const string ScenarioType = AppModule + ".AsyncStackScenarios";
        private const string CopyBodyPrefix = "<CopyToAsync>g__Core|";

        // Sampling is statistical and a slow agent can miss a short marker in every pass. Run the
        // workload again while a marker has no matching complete walk. When complete walks contain the
        // marker but none of them match, the test fails at once.
        private const int MaxRuns = 3;

        [TestAppFact(TestApplication.Computer01, TestFramework.Net10)]
        public void CapturesPhysicalAsyncStacksWithCompilerAsync(TestAppContext app) =>
            CheckPhysicalAsyncStacks(app, runtimeAsync: false);

        [TestAppFact(TestApplication.Computer01RuntimeAsync, TestFramework.Net11)]
        public void CapturesPhysicalAsyncStacksWithRuntimeAsync(TestAppContext app) =>
            CheckPhysicalAsyncStacks(app, runtimeAsync: true);

        private void CheckPhysicalAsyncStacks(TestAppContext app, bool runtimeAsync)
        {
            var expected = ExpectedMarkers(runtimeAsync);
            var cases = expected.Select(item => item.Case).Distinct().ToArray();
            HashSet<(string Case, string Marker)> cpuCovered = [];
            HashSet<(string Case, string Marker)> wallCovered = [];
            List<string> uncovered = [];
            for (int run = 1; run <= MaxRuns; run++)
            {
                var outputDirectory = RunWorkload(app, runtimeAsync, cases, expected, cpuCovered, wallCovered);
                uncovered = expected.Where(item => !IsCovered((item.Case, item.Marker)))
                                    .Select(item => $"{item.Case}/{item.Marker} (CPU={cpuCovered.Contains((item.Case, item.Marker))}, wall time={wallCovered.Contains((item.Case, item.Marker))})")
                                    .ToList();
                if (uncovered.Count == 0)
                {
                    break;
                }

                output.WriteLine($"Run {run} of {MaxRuns}: no matching complete walk yet for [{string.Join(", ", uncovered)}].");
                if (run < MaxRuns)
                {
                    // The next runner deletes the test output directory. Keep this run's logs and profiles.
                    CopyDirectory(outputDirectory, $"{outputDirectory}-run{run}");
                }
            }

            uncovered.Should().BeEmpty("the required samplers should capture a matching complete walk for each marker within {0} runs", MaxRuns);

            // On Linux the CPU sampler walks from its own signal handler, so both walkers must match.
            // On Windows both samplers share the same suspend-and-walk path, so either one is enough.
            bool IsCovered((string Case, string Marker) key) =>
                OperatingSystem.IsWindows()
                    ? cpuCovered.Contains(key) || wallCovered.Contains(key)
                    : cpuCovered.Contains(key) && wallCovered.Contains(key);
        }

        // Adds each marker to the set of every sampler that captured a matching complete walk for it,
        // and returns the run's output directory.
        private string RunWorkload(
            TestAppContext app,
            bool runtimeAsync,
            string[] cases,
            ExpectedMarker[] expected,
            HashSet<(string Case, string Marker)> cpuCovered,
            HashSet<(string Case, string Marker)> wallCovered)
        {
            var runner = new TestApplicationRunner(app, output, $"--scenario 34 --async-case {string.Join(",", cases)} --dump-async-stacks")
            {
                UseTestRuntime = true,
                // Always finish the first pass for the live stacks. Windows samples each ~83 ms marker
                // only about once per pass, so give it more passes than Linux.
                Iterations = OperatingSystem.IsWindows() ? 8 : 4,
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
            foreach (var name in cases)
            {
                run.ProcessOutput.Should().Contain($"Async case completed: {name}{Environment.NewLine}")
                             .And.Contain($"Async case: {name}{Environment.NewLine}Async stack: ");
            }

            var managedStacks = ReadManagedStacks(run.ProcessOutput);
            var cpuStacks = run.Profiles.WithNonZeroValue(ProfileValue.CpuTime).CallStacks;
            var wallStacks = run.Profiles.WithNonZeroValue(ProfileValue.WallTime).CallStacks;
            foreach (var (caseName, marker, callers) in expected)
            {
                var managedFrames = ComparableManagedFrames(managedStacks, caseName, marker, runtimeAsync);
                // Validate every sampler that saw the marker, even when an earlier run already covered it.
                if (CheckSampledStack(cpuStacks, "CPU", caseName, marker, callers, managedFrames, runtimeAsync))
                {
                    cpuCovered.Add((caseName, marker));
                }

                if (CheckSampledStack(wallStacks, "wall time", caseName, marker, callers, managedFrames, runtimeAsync))
                {
                    wallCovered.Add((caseName, marker));
                }
            }

            return runner.TestOutputDir;
        }

        private static void CopyDirectory(string source, string destination)
        {
            if (Directory.Exists(destination))
            {
                Directory.Delete(destination, recursive: true);
            }

            foreach (var file in Directory.EnumerateFiles(source, "*", SearchOption.AllDirectories))
            {
                var target = Path.Combine(destination, Path.GetRelativePath(source, file));
                Directory.CreateDirectory(Path.GetDirectoryName(target));
                File.Copy(file, target);
            }
        }

        private static ExpectedMarker[] ExpectedMarkers(bool runtimeAsync)
        {
            var copyBody = new ExpectedFrame("Stream.CopyToAsync body", frame => frame.Module == CoreLib && frame.Type == "Stream" && frame.Function.StartsWith(CopyBodyPrefix, StringComparison.Ordinal));
            var gatedLeaf = AsyncBody("GatedLeafAsync", runtimeAsync);
            var gatedOuter = AsyncBody("GatedOuterAsync", runtimeAsync);
            var copyEntry = AsyncBody("CopyEntryAsync", runtimeAsync);
            return
            [
                new("sync", "SynchronousMarker", [AppFrame("SynchronousLeaf"), AppFrame("SynchronousCaller")]),
                new("completed", "CompletedMarker", [AsyncBody("CompletedLeafAsync", runtimeAsync), AsyncBody("CompletedMiddleAsync", runtimeAsync), AsyncBody("CompletedOuterAsync", runtimeAsync)]),
                // Before the first await, the whole chain is still on the stack.
                new("gated", "BeforeGateMarker", [gatedLeaf, AsyncBody("GatedMiddleAsync", runtimeAsync), gatedOuter]),
                new("gated", "AfterSecondGateMarker", [gatedLeaf]),
                new("gated", "GatedOuterMarker", [gatedOuter]),
                new("timer", "TimerMarker", [AsyncBody("TimerAsync", runtimeAsync)]),
                new("socket", "ReceiveMarker", [AsyncBody("ReceiveAsync", runtimeAsync)]),
                new("task", "TaskAdapterMarker", [AsyncBody("TaskAdapterAsync", runtimeAsync)]),
                new("copy", "BeforeCopyReadMarker", [copyBody, copyEntry]),
                new("copy", "SingleWriteMarker", [copyBody]),
                new("copy", "SingleCopyReturnedMarker", [copyEntry]),
                // Two activations of the same BCL body must be present in one stack, on opposite
                // sides of the app bridge; separate samples or the two native variants don't count.
                new("nested-copy", "BeforeNestedCopyReadMarker", [copyBody, AsyncBody("NestedReadBridgeAsync", runtimeAsync), copyBody, AsyncBody("NestedCopyEntryAsync", runtimeAsync)]),
            ];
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

        private static ManagedFrame[] ComparableManagedFrames(
            IReadOnlyDictionary<(string Case, string Marker), List<ManagedFrame>> managedStacks,
            string caseName,
            string marker,
            bool runtimeAsync)
        {
            var captured = managedStacks.Should().ContainKey((caseName, marker)).WhoseValue;
            // A previous case can resume the harness inline. Its completing frames below
            // RunAsync are not callers of this case and can differ between passes.
            var comparable = captured.TakeWhile(frame => !IsHarness(frame))
                                     .Where(frame => IsComparisonFrame(frame, marker, runtimeAsync))
                                     .ToArray();
            var rawFrames = string.Join(Environment.NewLine, captured);
            comparable.Should().HaveCountGreaterThan(1, "the live StackTrace for {0}/{1} should contain the marker and a caller. Raw frames:{2}{3}", caseName, marker, Environment.NewLine, rawFrames);
            comparable[0].Function.Should().Be(marker, "the live StackTrace for {0}/{1} should start at the marker. Raw frames:{2}{3}", caseName, marker, Environment.NewLine, rawFrames);
            return comparable;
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

        // Every checked workload runs below the harness or resumes from a dispatch frame.
        // A walk that reaches neither stopped early and can't prove or disprove the callers.
        private static bool IsCompleteWalk(StackTrace stack) =>
            stack.Any(frame => IsHarness(frame) || IsResumeBoundary(frame));

        private static ExpectedFrame AsyncBody(string name, bool runtimeAsync) =>
            runtimeAsync
                ? AppFrame(name)
                : new ExpectedFrame($"{name}.MoveNext", frame => frame.Module == AppModule && frame.Function == "MoveNext" && frame.Type.Contains($"<{name}>d__", StringComparison.Ordinal));

        private static bool IsComparisonFrame(ManagedFrame frame, string marker, bool runtimeAsync) =>
            IsComparisonFrame(frame.Module, frame.ProfilerType, frame.Function, marker, runtimeAsync);

        private static bool IsComparisonFrame(StackFrame frame, string marker, bool runtimeAsync) =>
            IsComparisonFrame(frame.Module, FullTypeName(frame), frame.Function, marker, runtimeAsync);

        // Compare workload bodies and markers. Helpers, scheduling frames, and wrappers
        // can vary with platform, inlining, and how the two stack walkers collect frames.
        private static bool IsComparisonFrame(string module, string type, string function, string marker, bool runtimeAsync)
        {
            if (module == CoreLib)
            {
                return type == "System.IO.Stream" && function.StartsWith(CopyBodyPrefix, StringComparison.Ordinal);
            }

            return module == AppModule &&
                   (type switch
                   {
                       ScenarioType => function == marker ||
                                       function is "SynchronousLeaf" or "SynchronousCaller" ||
                                       (runtimeAsync && function.EndsWith("Async", StringComparison.Ordinal)),
                       ScenarioType + ".NestedCopySource" => runtimeAsync && function == "NestedReadBridgeAsync",
                       _ => !runtimeAsync && type.StartsWith(ScenarioType + ".", StringComparison.Ordinal) && function == "MoveNext",
                   });
        }

        private static string FullTypeName(StackFrame frame) =>
            frame.Namespace.Length == 0 ? frame.Type : $"{frame.Namespace}.{frame.Type}";

        // True when at least one complete walk containing the marker has the expected callers and exactly
        // the live frames. Fails the test when complete walks contain the marker but none of them match.
        // A walk that stops early can't prove or disprove the callers, so it only counts as a sampling miss.
        private static bool CheckSampledStack(
            IReadOnlyList<StackTrace> stacks,
            string sampleType,
            string caseName,
            string marker,
            ExpectedFrame[] callers,
            ManagedFrame[] managedFrames,
            bool runtimeAsync)
        {
            var markerFrame = AppFrame(marker);
            foreach (var stack in stacks)
            {
                if (IsCandidate(stack) && IsCompleteWalk(stack) && Matches(stack) && MatchesManagedFrames(stack))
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
            var failure = $"No {sampleType} stack for {caseName}/{marker} contained [{string.Join(", ", callers.Select(frame => frame.Name))}] "
                        + $"and exactly the selected live StackTrace frames:{Environment.NewLine}{string.Join(Environment.NewLine, managedFrames)}"
                        + $"{Environment.NewLine}Matched {candidates.Length} of {stacks.Count} samples by marker, {complete.Length} of them complete. Observed complete stacks:{Environment.NewLine}{observed}";
            Execute.Assertion.FailWith("{0}", failure);
            return false;

            bool IsCandidate(StackTrace stack) => stack.Any(markerFrame.Matches);

            bool Matches(StackTrace stack)
            {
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

            // The comparable frames of the walk must be exactly the live ones, so a stale or phantom
            // workload frame fails the match. A runtime-async method called from synchronous code appears
            // twice in a native walk (its Task-returning thunk and its async variant) but once in StackTrace,
            // so adjacent duplicates of a runtime-async body are collapsed first. None of the workloads recurse.
            bool MatchesManagedFrames(StackTrace stack)
            {
                List<StackFrame> sampled = [];
                foreach (var frame in stack)
                {
                    if (IsHarness(frame))
                    {
                        break;
                    }

                    if (IsComparisonFrame(frame, marker, runtimeAsync) && !(sampled.Count > 0 && IsThunkDuplicate(sampled[^1], frame)))
                    {
                        sampled.Add(frame);
                    }
                }

                if (sampled.Count != managedFrames.Length)
                {
                    return false;
                }

                for (int i = 0; i < sampled.Count; i++)
                {
                    if (!managedFrames[i].Matches(sampled[i]))
                    {
                        return false;
                    }
                }

                return true;
            }

            // Only async bodies have a thunk, and only runtime-async lowering emits one. The app's methods
            // follow the build under test, but the CoreLib copy body follows how the runtime itself was
            // built: Linux walks show its thunk even when the app uses compiler async.
            bool IsThunkDuplicate(StackFrame previous, StackFrame frame) =>
                ((runtimeAsync && frame.Function.EndsWith("Async", StringComparison.Ordinal)) ||
                 (frame.Module == CoreLib && frame.Function.StartsWith(CopyBodyPrefix, StringComparison.Ordinal))) &&
                previous.Module == frame.Module && FullTypeName(previous) == FullTypeName(frame) && previous.Function == frame.Function;
        }

        private readonly record struct ExpectedMarker(string Case, string Marker, ExpectedFrame[] Callers);

        private readonly record struct ExpectedFrame(string Name, Func<StackFrame, bool> Matches);

        private readonly record struct ManagedFrame(string Module, string Type, string Function)
        {
            // Reflection uses '+' for nested types; the profiler uses '.'.
            public string ProfilerType => Type.Replace('+', '.');

            public bool Matches(StackFrame frame) =>
                frame.Module == Module &&
                frame.Function == Function &&
                FullTypeName(frame) == ProfilerType;

            public override string ToString() => $"{Module}!{Type}.{Function}";
        }
    }
}
