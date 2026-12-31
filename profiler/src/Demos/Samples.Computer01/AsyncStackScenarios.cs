// <copyright file="AsyncStackScenarios.cs" company="Datadog">
// Unless explicitly stated otherwise all files in this repository are licensed under the Apache 2 License.
// This product includes software developed at Datadog (https://www.datadoghq.com/). Copyright 2022 Datadog, Inc.
// </copyright>

#if NET10_0_OR_GREATER
using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Diagnostics;
using System.Diagnostics.Tracing;
using System.IO;
using System.Net;
using System.Net.Sockets;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Runtime.Versioning;
using System.Threading;
using System.Threading.Tasks;
using System.Threading.Tasks.Sources;

namespace Samples.Computer01
{
    internal static class AsyncStackScenarios
    {
        private const byte Data = 42;
        private const int ProgressInterval = 5;
        private static readonly TimeSpan OperationTimeout = TimeSpan.FromSeconds(10);
        private static readonly AsyncLocal<int> AmbientValue = new();
        private static readonly Dictionary<string, Func<Task>> Cases = new(StringComparer.OrdinalIgnoreCase)
        {
            ["sync"] = AsCase(RunSynchronous),
            ["completed"] = AsCase(RunCompleted),
            ["gated"] = AsCase(RunGated),
            ["timer"] = AsCase(RunTimer),
            ["socket"] = AsCase(RunSocket),
            ["task"] = AsCase(RunTaskAdapter),
            ["copy"] = AsCase(() => RunCopy(nested: false)),
            ["nested-copy"] = AsCase(() => RunCopy(nested: true)),
            ["completion"] = AsCase(RunCompletion),
            ["outcome"] = AsCase(RunOutcome),
            ["timer-chain"] = () => RunTimerChainAsync(throwOnLeave: false),
            ["timer-chain-fault"] = () => RunTimerChainAsync(throwOnLeave: true),
            ["when-all"] = () => RunWhenAllAsync(fault: false, overlap: false),
            ["when-all-fault"] = () => RunWhenAllAsync(fault: true, overlap: false),
            ["when-all-overlap-fault"] = () => RunWhenAllAsync(fault: true, overlap: true),
            ["when-all-parallel-fault"] = RunWhenAllParallelAsync,
        };

        private static uint _workSink;
        private static int _nextWhenAllInvocation;
        private static volatile string _activeCase;
        private static volatile ConcurrentQueue<(string Marker, StackTrace Trace)> _stackSnapshots;

        [ThreadStatic]
        private static bool _insideSetResult;

        // Wire values consumed by the Scenario 34 flow viewer.
        private enum WhenAllStage
        {
            Start = 1,
            BranchesReady = 2,
            JoinPending = 3,
            TimerDelay = 4,
            TimerThrow = 5,
            TimerFaultWhileJoinPending = 6,
            Send = 7,
            Receive = 8,
            TimerReturn = 9,
            JoinSuccess = 10,
            JoinFault = 11,
            End = 12,
            ThreeBranchesPending = 13,
            SocketCompletedWhileJoinPending = 14,
            ReleaseGatedBranch = 15,
            GatedBranchReturning = 16,
            ParallelBranchesPending = 17,
            TimerWorkStart = 18,
            TimerWorkEnd = 19,
            SocketWorkStart = 20,
            SocketWorkEnd = 21,
            SyncSleepStart = 22,
            SyncSleepEnd = 23,
            SyncBranchReturning = 24,
            ParallelBranchesReady = 25,
            TimerWindowStart = 26,
            SocketWindowStart = 27,
            ParallelJoinStillPending = 28,
        }

        public static async Task RunAsync(string name, TimeSpan duration, int iterations, bool dumpAsyncStacks)
        {
            // "all" or a comma-separated list of case names.
            HashSet<string> selected = null;
            if (!name.Equals("all", StringComparison.OrdinalIgnoreCase))
            {
                selected = new HashSet<string>(name.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries), StringComparer.OrdinalIgnoreCase);
                if (selected.Count == 0)
                {
                    throw new ArgumentException("No async case selected.", nameof(name));
                }

                foreach (var caseName in selected)
                {
                    if (!Cases.ContainsKey(caseName))
                    {
                        throw new ArgumentException($"Unknown async case '{caseName}'.", nameof(name));
                    }
                }
            }

            var assembly = typeof(AsyncStackScenarios).Assembly;
            Console.WriteLine($"Async workload: {assembly.GetCustomAttribute<TargetFrameworkAttribute>().FrameworkName}, CoreCLR {Environment.Version}");

#if COMPUTER01_RUNTIME_ASYNC
            const bool expectedRuntimeAsync = true;
#else
            const bool expectedRuntimeAsync = false;
#endif
            Check(IsRuntimeAsync(typeof(AsyncStackScenarios), nameof(GatedLeafAsync), prefix: false) == expectedRuntimeAsync, "Unexpected async lowering in Computer01.");
            Check(IsRuntimeAsync(typeof(NestedCopySource), "NestedReadBridgeAsync", prefix: false) == expectedRuntimeAsync, "Unexpected async lowering in the stream override.");
            Console.WriteLine($"Computer01 runtime-async: {expectedRuntimeAsync}");

            if (Environment.Version.Major == 11 && (selected is null || selected.Contains("copy") || selected.Contains("nested-copy")))
            {
                // CopyToAsync is an ordinary wrapper. Check the actual BCL body instead.
                Check(IsRuntimeAsync(typeof(Stream), "<CopyToAsync>g__Core|", prefix: true), "The .NET 11 Stream.CopyToAsync body is not runtime-async.");
                Console.WriteLine("Stream.CopyToAsync runtime-async: True");
            }

            Task<string> stopInput = null;
            if (iterations == 0 && duration == TimeSpan.MinValue)
            {
                Console.WriteLine($"{Environment.NewLine} ########### Press Enter to finish.");
                // Don't tie up a pool worker waiting for input.
                stopInput = Task.Factory.StartNew(Console.ReadLine, CancellationToken.None, TaskCreationOptions.LongRunning, TaskScheduler.Default);
            }

            var timed = iterations == 0 && stopInput is null && duration != Timeout.InfiniteTimeSpan;
            var capturedCases = dumpAsyncStacks ? new List<CaseStackSnapshots>() : null;
            try
            {
                var elapsed = Stopwatch.StartNew();
                var runs = 0;
                do
                {
                    foreach (var (caseName, action) in Cases)
                    {
                        if (stopInput?.IsCompleted == true)
                        {
                            stopInput.GetAwaiter().GetResult();
                            return;
                        }

                        if (selected is null || selected.Contains(caseName))
                        {
                            if (timed && elapsed.Elapsed >= duration)
                            {
                                return;
                            }

                            _activeCase = caseName;
                            if (capturedCases is not null)
                            {
                                var capturedCase = new CaseStackSnapshots(caseName);
                                capturedCases.Add(capturedCase);
                                _stackSnapshots = capturedCase.Snapshots;
                            }

                            await action().ConfigureAwait(false);
                            if (runs == 0)
                            {
                                Console.WriteLine($"Async case completed: {caseName}");
                            }
                        }
                    }

                    runs++;
                    if (runs == 1)
                    {
                        DumpCapturedStacks();
                    }

                    if (runs % ProgressInterval == 0)
                    {
                        Console.WriteLine($"Async progress: {runs} runs completed.");
                    }
                }
                while (iterations == 0 || runs < iterations);
            }
            finally
            {
                _activeCase = null;
                // Include completed stages if the first pass ended early.
                DumpCapturedStacks();
            }

            void DumpCapturedStacks()
            {
                _stackSnapshots = null;
                if (capturedCases is { } cases)
                {
                    capturedCases = null;
                    foreach (var capturedCase in cases)
                    {
                        PrintCaseStacks(capturedCase);
                    }
                }
            }
        }

        private static Func<Task> AsCase(Action action) => () =>
        {
            action();
            return Task.CompletedTask;
        };

        private static void PrintCaseStacks(CaseStackSnapshots capturedCase)
        {
            if (capturedCase.Snapshots.IsEmpty)
            {
                return;
            }

            Console.WriteLine($"Async case: {capturedCase.Name}");
            foreach (var (marker, trace) in capturedCase.Snapshots)
            {
                Console.WriteLine($"Async stack: {marker}");
                Console.WriteLine(trace);
                foreach (var frame in trace.GetFrames())
                {
                    var method = frame.GetMethod();
                    // ToString can hide runtime frames and turn a generated MoveNext into its source method.
                    Console.WriteLine($"  Raw: {method?.Module.Assembly.GetName().Name}\t{method?.DeclaringType?.FullName}\t{method?.Name ?? "<unknown>"}");
                }

                Console.WriteLine();
            }
        }

        private static bool IsRuntimeAsync(Type type, string name, bool prefix)
        {
            const MethodImplAttributes runtimeAsync = (MethodImplAttributes)0x2000;
            foreach (var method in type.GetMethods(BindingFlags.NonPublic | BindingFlags.Static | BindingFlags.Instance))
            {
                if (prefix ? method.Name.StartsWith(name, StringComparison.Ordinal) : method.Name == name)
                {
                    return (method.MethodImplementationFlags & runtimeAsync) != 0;
                }
            }

            throw new InvalidOperationException($"Could not find '{name}' on {type}.");
        }

        private static void RunSynchronous() => Check(SynchronousCaller() == Data, "Incorrect synchronous result.");

        [MethodImpl(MethodImplOptions.NoInlining)]
        private static int SynchronousCaller() => SynchronousLeaf() + 1;

        [MethodImpl(MethodImplOptions.NoInlining)]
        private static int SynchronousLeaf()
        {
            SynchronousMarker();
            return Data - 1;
        }

        private static void RunCompleted()
        {
            var operation = CompletedOuterAsync();
            Check(operation.IsCompletedSuccessfully && operation.GetAwaiter().GetResult() == Data, "The completed awaits did not complete synchronously.");
        }

        [MethodImpl(MethodImplOptions.NoInlining)]
        private static async Task<int> CompletedOuterAsync() => 1 + await CompletedMiddleAsync().ConfigureAwait(false);

        [MethodImpl(MethodImplOptions.NoInlining)]
        private static async ValueTask<int> CompletedMiddleAsync() => 1 + await CompletedLeafAsync().ConfigureAwait(false);

        [MethodImpl(MethodImplOptions.NoInlining)]
        private static async Task<int> CompletedLeafAsync()
        {
            var result = await Task.FromResult(Data - 2).ConfigureAwait(false);
            CompletedMarker();
            return result;
        }

        private static void RunGated()
        {
            var first = new AwaitGate();
            var second = new AwaitGate();
            var operation = GatedOuterAsync(first, second);
            Check(!operation.IsCompleted, "The gated chain did not suspend.");
            first.Release();
            second.Release(); // waits for the second await to register, not just for entry into its method
            Check(Wait(operation) == Data, "The gated chain lost its saved state.");
        }

        [MethodImpl(MethodImplOptions.NoInlining)]
        private static async Task<int> GatedOuterAsync(AwaitGate first, AwaitGate second)
        {
            var result = await GatedMiddleAsync(first, second).ConfigureAwait(false);
            GatedOuterMarker();
            return result + 1;
        }

        [MethodImpl(MethodImplOptions.NoInlining)]
        private static async ValueTask<int> GatedMiddleAsync(AwaitGate first, AwaitGate second)
        {
            var result = await GatedLeafAsync(first, second).ConfigureAwait(false);
            GatedMiddleMarker();
            return result + 1;
        }

        [MethodImpl(MethodImplOptions.NoInlining)]
        private static async ValueTask<int> GatedLeafAsync(AwaitGate first, AwaitGate second)
        {
            BeforeGateMarker();
            var a = await first.Operation.ConfigureAwait(false);
            AfterFirstGateMarker();
            var b = await second.Operation.ConfigureAwait(false);
            AfterSecondGateMarker();
            return a + b;
        }

        private static void RunTimer() => Wait(TimerAsync());

        [MethodImpl(MethodImplOptions.NoInlining)]
        private static async ValueTask TimerAsync()
        {
            await Task.Delay(TimeSpan.FromMilliseconds(20)).ConfigureAwait(false);
            TimerMarker();
        }

        private static async Task RunTimerChainAsync(bool throwOnLeave)
        {
            // Observe through a separate task so the harness doesn't join the demo's continuation chain.
            var startTimer = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var operation = throwOnLeave ? TimerChainOuterCatchesAsync(startTimer.Task) : TimerChainOuterAsync(startTimer.Task);
            Check(!operation.IsCompleted, "The timer chain did not suspend.");
            startTimer.SetResult();
            var result = await operation.WaitAsync(OperationTimeout).ConfigureAwait(false);
            Check(result == (throwOnLeave ? -1 : 43), "Incorrect timer chain result.");
        }

        [MethodImpl(MethodImplOptions.NoInlining)]
        private static async Task<int> TimerChainOuterAsync(Task startTimer)
        {
            var result = await TimerChainMiddleAsync(startTimer, throwOnLeave: false);
            TimerChainOuterMarker();
            return result + 1;
        }

        [MethodImpl(MethodImplOptions.NoInlining)]
        private static async Task<int> TimerChainOuterCatchesAsync(Task startTimer)
        {
            try
            {
                var result = await TimerChainMiddleAsync(startTimer, throwOnLeave: true);
                return result + 1;
            }
            catch (ExpectedFailure)
            {
                TimerChainCatchMarker();
                return -1;
            }
        }

        [MethodImpl(MethodImplOptions.NoInlining)]
        private static async Task<int> TimerChainMiddleAsync(Task startTimer, bool throwOnLeave)
        {
            var value = await TimerChainLeafAsync(startTimer, throwOnLeave);
            TimerChainMiddleMarker();
            return value * 2;
        }

        [MethodImpl(MethodImplOptions.NoInlining)]
        private static async Task<int> TimerChainLeafAsync(Task startTimer, bool throwOnLeave)
        {
            if (!throwOnLeave)
            {
                TimerChainBeforeDelayMarker();
            }

            await startTimer.ConfigureAwait(false);
            await Task.Delay(100).ConfigureAwait(false);
            if (throwOnLeave)
            {
                TimerChainThrowMarker();
                throw new ExpectedFailure();
            }

            TimerChainLeafMarker();
            return 21;
        }

        private static void RunSocket()
        {
            using var listener = new Socket(AddressFamily.InterNetwork, SocketType.Stream, ProtocolType.Tcp);
            listener.Bind(new IPEndPoint(IPAddress.Loopback, 0));
            listener.Listen(1);
            using var sender = new Socket(AddressFamily.InterNetwork, SocketType.Stream, ProtocolType.Tcp);
            sender.Connect(listener.LocalEndPoint);
            using var receiver = listener.Accept();

            var receive = ReceiveAsync(receiver);
            Check(!receive.IsCompleted, "The socket receive did not pend.");
            Check(sender.Send(new byte[] { Data }) == 1, "The loopback send did not send one byte.");
            Check(Wait(receive) == Data, "Incorrect socket payload.");
        }

        [MethodImpl(MethodImplOptions.NoInlining)]
        private static async Task<int> ReceiveAsync(Socket socket)
        {
            var buffer = new byte[1];
            var count = await socket.ReceiveAsync(buffer.AsMemory(), SocketFlags.None).ConfigureAwait(false);
            ReceiveMarker();
            Check(count == 1, "The loopback receive did not read one byte.");
            return buffer[0];
        }

        [MethodImpl(MethodImplOptions.NoInlining)]
        private static async Task RunWhenAllAsync(bool fault, bool overlap)
        {
            int invocation = Interlocked.Increment(ref _nextWhenAllInvocation);
            var flow = WhenAllFlowEvents.Log;
            flow.Mark(invocation, WhenAllStage.Start);
            using var listener = new Socket(AddressFamily.InterNetwork, SocketType.Stream, ProtocolType.Tcp);
            listener.Bind(new IPEndPoint(IPAddress.Loopback, 0));
            listener.Listen(1);
            using var sender = new Socket(AddressFamily.InterNetwork, SocketType.Stream, ProtocolType.Tcp);
            sender.Connect(listener.LocalEndPoint);
            using var receiver = listener.Accept();

            var startTimer = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var releaseGated = overlap ? new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously) : null;
            var receive = WhenAllReceiveAsync(receiver, invocation);
            var timer = WhenAllTimerAsync(startTimer.Task, fault, invocation);
            var first = overlap ? WhenAllGatedAsync(releaseGated.Task, invocation) : WhenAllCompletedAsync();
            Check(!timer.IsCompleted && !receive.IsCompleted, "Expected the timer and socket branches to be pending.");
            Check(overlap ? !first.IsCompleted : first.IsCompletedSuccessfully, "Unexpected state of the first WhenAll branch.");
            flow.Mark(invocation, overlap ? WhenAllStage.ThreeBranchesPending : WhenAllStage.BranchesReady);

            var all = Task.WhenAll(first, timer, receive);
            var join = ObserveWhenAllAsync(all, fault, invocation);
            Check(!join.IsCompleted, "The WhenAll observer did not suspend.");
            flow.Mark(invocation, WhenAllStage.JoinPending);
            // These delays make the plateaus visible. Gates and assertions, not timing, enforce their order.
            if (overlap)
            {
                await Task.Delay(250).ConfigureAwait(false);
            }

            startTimer.SetResult();

            if (fault)
            {
                // Leave the socket pending until the timer has faulted to exercise WhenAll's wait-for-all behavior.
                try
                {
                    await timer.WaitAsync(OperationTimeout).ConfigureAwait(false);
                }
                catch (ExpectedFailure)
                {
                }

                Check(timer.IsFaulted && !all.IsCompleted, "WhenAll must keep waiting for the socket after the timer faults.");
                if (overlap)
                {
                    Check(!receive.IsCompleted && !first.IsCompleted, "Both other branches must still be pending after the timer fault.");
                }

                flow.Mark(invocation, WhenAllStage.TimerFaultWhileJoinPending);
            }

            if (overlap)
            {
                await Task.Delay(250).ConfigureAwait(false);
            }

            flow.Mark(invocation, WhenAllStage.Send);
            Check(sender.Send(new byte[] { Data }) == 1, "The WhenAll loopback send did not send one byte.");
            if (overlap)
            {
                Check(await receive.WaitAsync(OperationTimeout).ConfigureAwait(false) == Data, "Incorrect WhenAll socket result.");
                Check(!first.IsCompleted && !all.IsCompleted && !join.IsCompleted, "WhenAll must keep waiting after the socket completes.");
                flow.Mark(invocation, WhenAllStage.SocketCompletedWhileJoinPending);
                await Task.Delay(250).ConfigureAwait(false);
                flow.Mark(invocation, WhenAllStage.ReleaseGatedBranch);
                releaseGated.SetResult();
            }

            await join.WaitAsync(OperationTimeout).ConfigureAwait(false);
            Check(receive.IsCompletedSuccessfully && receive.Result == Data, "Incorrect WhenAll socket result.");
            flow.Mark(invocation, WhenAllStage.End);
        }

        [MethodImpl(MethodImplOptions.NoInlining)]
        private static async Task RunWhenAllParallelAsync()
        {
            int invocation = Interlocked.Increment(ref _nextWhenAllInvocation);
            var flow = WhenAllFlowEvents.Log;
            flow.Mark(invocation, WhenAllStage.Start);
            using var listener = new Socket(AddressFamily.InterNetwork, SocketType.Stream, ProtocolType.Tcp);
            listener.Bind(new IPEndPoint(IPAddress.Loopback, 0));
            listener.Listen(1);
            using var sender = new Socket(AddressFamily.InterNetwork, SocketType.Stream, ProtocolType.Tcp);
            sender.Connect(listener.LocalEndPoint);
            using var receiver = listener.Accept();

            var parallel = new WhenAllParallelWindow(invocation);
            var startTimer = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var receive = WhenAllReceiveAsync(receiver, invocation, parallel);
            var timer = WhenAllTimerAsync(startTimer.Task, fault: true, invocation, parallel);
            var sync = Task.Factory.StartNew(parallel.Sleep, CancellationToken.None, TaskCreationOptions.LongRunning, TaskScheduler.Default);
            flow.Mark(invocation, WhenAllStage.ParallelBranchesReady);
            var all = Task.WhenAll(sync, timer, receive);
            var join = ObserveWhenAllAsync(all, fault: true, invocation);
            Check(!timer.IsCompleted && !receive.IsCompleted && !sync.IsCompleted && !join.IsCompleted, "All three branches and the join must be pending.");
            flow.Mark(invocation, WhenAllStage.ParallelBranchesPending);

            try
            {
                startTimer.SetResult();
                flow.Mark(invocation, WhenAllStage.Send);
                Check(sender.Send(new byte[] { Data }) == 1, "The WhenAll loopback send did not send one byte.");
                try
                {
                    await timer.WaitAsync(OperationTimeout).ConfigureAwait(false);
                }
                catch (ExpectedFailure)
                {
                }

                Check(timer.IsFaulted, "Expected the parallel timer branch to fault.");
                Check(await receive.WaitAsync(OperationTimeout).ConfigureAwait(false) == Data, "Incorrect WhenAll socket result.");
                Check(!sync.IsCompleted && !all.IsCompleted && !join.IsCompleted, "WhenAll must keep waiting for the synchronous branch.");
                flow.Mark(invocation, WhenAllStage.ParallelJoinStillPending);
            }
            finally
            {
                parallel.ReleaseSync.TrySetResult();
            }

            await join.WaitAsync(OperationTimeout).ConfigureAwait(false);
            flow.Mark(invocation, WhenAllStage.End);
        }

        [MethodImpl(MethodImplOptions.NoInlining)]
        private static async Task<int> WhenAllGatedAsync(Task release, int invocation)
        {
            await release.ConfigureAwait(false);
            WhenAllFlowEvents.Log.Mark(invocation, WhenAllStage.GatedBranchReturning);
            return 1;
        }

        [MethodImpl(MethodImplOptions.NoInlining)]
        private static async Task<int> WhenAllCompletedAsync()
        {
            var result = await Task.FromResult(1).ConfigureAwait(false);
            WhenAllCompletedMarker();
            return result;
        }

        [MethodImpl(MethodImplOptions.NoInlining)]
        private static async Task<int> WhenAllTimerAsync(Task start, bool fault, int invocation, WhenAllParallelWindow parallel = null)
        {
            // The join is installed before either pending branch can complete.
            await start.ConfigureAwait(false);
            WhenAllFlowEvents.Log.Mark(invocation, WhenAllStage.TimerDelay);
            await Task.Delay(TimeSpan.FromMilliseconds(20)).ConfigureAwait(false);
            if (fault)
            {
                parallel?.Enter(WhenAllStage.TimerWindowStart, WhenAllStage.TimerWorkStart);
                WhenAllTimerThrowMarker(parallel is null ? 0 : 250);
                parallel?.Leave(WhenAllStage.TimerWorkEnd);
                WhenAllFlowEvents.Log.Mark(invocation, WhenAllStage.TimerThrow);
                throw new ExpectedFailure();
            }

            WhenAllTimerMarker();
            WhenAllFlowEvents.Log.Mark(invocation, WhenAllStage.TimerReturn);
            return 2;
        }

        [MethodImpl(MethodImplOptions.NoInlining)]
        private static async Task<int> WhenAllReceiveAsync(Socket socket, int invocation, WhenAllParallelWindow parallel = null)
        {
            var buffer = new byte[1];
            var count = await socket.ReceiveAsync(buffer.AsMemory(), SocketFlags.None).ConfigureAwait(false);
            parallel?.Enter(WhenAllStage.SocketWindowStart, WhenAllStage.SocketWorkStart);
            WhenAllReceiveMarker(parallel is null ? 0 : 250);
            parallel?.Leave(WhenAllStage.SocketWorkEnd);
            Check(count == 1, "The WhenAll loopback receive did not read one byte.");
            WhenAllFlowEvents.Log.Mark(invocation, WhenAllStage.Receive);
            return buffer[0];
        }

        [MethodImpl(MethodImplOptions.NoInlining)]
        private static async Task ObserveWhenAllAsync(Task<int[]> all, bool fault, int invocation)
        {
            WhenAllBeforeJoinMarker();
            try
            {
                var results = await all.ConfigureAwait(false);
                Check(!fault && results is [1, 2, Data], "Incorrect WhenAll result or result order.");
                WhenAllFlowEvents.Log.Mark(invocation, WhenAllStage.JoinSuccess);
                WhenAllJoinedMarker();
            }
            catch (ExpectedFailure) when (fault)
            {
                Check(all.Exception?.InnerExceptions is [ExpectedFailure], "Unexpected aggregate exception from WhenAll.");
                WhenAllFlowEvents.Log.Mark(invocation, WhenAllStage.JoinFault);
                WhenAllCatchMarker();
            }
        }

        private static void RunTaskAdapter()
        {
            var gate = new TaskCompletionSource<int>(TaskCreationOptions.RunContinuationsAsynchronously);
            var operation = TaskAdapterAsync(gate.Task);
            Check(!operation.IsCompleted, "The task adapter did not pend.");
            gate.SetResult(Data);
            Check(Wait(operation) == Data, "Incorrect task adapter result.");
        }

        [MethodImpl(MethodImplOptions.NoInlining)]
        private static async Task<int> TaskAdapterAsync(Task<int> task)
        {
            var result = await PassThroughTask(task).ConfigureAwait(false);
            TaskAdapterMarker();
            return result;
        }

        [MethodImpl(MethodImplOptions.NoInlining)]
        private static Task<int> PassThroughTask(Task<int> task) => task;

        private static void RunCopy(bool nested)
        {
            var gate = new TaskCompletionSource<int>(TaskCreationOptions.RunContinuationsAsynchronously);
            using var gated = new GatedCopySource(gate.Task, nested ? BeforeNestedCopyReadMarker : BeforeCopyReadMarker);
            using var innerDestination = new CopyDestination(nested ? InnerWriteMarker : SingleWriteMarker);
            using var outerSource = new NestedCopySource(gated, innerDestination);
            using var outerDestination = new CopyDestination(OuterWriteMarker);

            var operation = nested ? NestedCopyEntryAsync(outerSource, outerDestination) : CopyEntryAsync(gated, innerDestination);
            Check(!operation.IsCompleted, "The stream copy did not pend.");
            gate.SetResult(1);
            Wait(operation);
            Check(innerDestination.BytesWritten == 1 && (!nested || outerDestination.BytesWritten == 1), "Incorrect stream copy result.");
        }

        [MethodImpl(MethodImplOptions.NoInlining)]
        private static async Task CopyEntryAsync(Stream source, Stream destination)
        {
            await source.CopyToAsync(destination, 128, CancellationToken.None).ConfigureAwait(false);
            SingleCopyReturnedMarker();
        }

        [MethodImpl(MethodImplOptions.NoInlining)]
        private static async Task NestedCopyEntryAsync(Stream source, Stream destination)
        {
            await source.CopyToAsync(destination, 128, CancellationToken.None).ConfigureAwait(false);
            NestedCopyReturnedMarker();
        }

        private static void RunCompletion()
        {
            CompleteAndWait(queued: false);
            CompleteAndWait(queued: true);
        }

        [MethodImpl(MethodImplOptions.NoInlining)]
        private static void CompleteAndWait(bool queued)
        {
            var gate = new TaskCompletionSource<int>(queued ? TaskCreationOptions.RunContinuationsAsynchronously : TaskCreationOptions.None);
            var operation = ObserveCompletionAsync(gate.Task);
            Check(!operation.IsCompleted, "The completion fixture did not pend.");
            _insideSetResult = true;
            try
            {
                gate.SetResult(Data);
            }
            finally
            {
                _insideSetResult = false;
            }

            Check(Wait(operation) != queued, "Unexpected inline/queued completion.");
        }

        [MethodImpl(MethodImplOptions.NoInlining)]
        private static async Task<bool> ObserveCompletionAsync(Task<int> task)
        {
            Check(await task.ConfigureAwait(false) == Data, "Incorrect completion result.");
            if (_insideSetResult)
            {
                InlineCompletionMarker();
                return true;
            }

            QueuedCompletionMarker();
            return false;
        }

        private static void RunOutcome()
        {
            try
            {
                foreach (bool cancel in new[] { false, true })
                {
                    var gate = new TaskCompletionSource<int>(TaskCreationOptions.RunContinuationsAsynchronously);
                    AmbientValue.Value = Data;
                    var operation = ObserveOutcomeAsync(gate.Task);
                    Check(!operation.IsCompleted, "The outcome fixture did not pend.");
                    AmbientValue.Value = -1;

                    if (cancel)
                    {
                        gate.SetCanceled();
                    }
                    else
                    {
                        gate.SetException(new ExpectedFailure());
                    }

                    Check(Wait(operation) == cancel && AmbientValue.Value == -1, "Incorrect outcome or leaked execution context.");
                }
            }
            finally
            {
                AmbientValue.Value = 0;
            }
        }

        [MethodImpl(MethodImplOptions.NoInlining)]
        private static async Task<bool> ObserveOutcomeAsync(Task<int> task)
        {
            try
            {
                await task.ConfigureAwait(false);
            }
            catch (ExpectedFailure)
            {
                Check(AmbientValue.Value == Data, "ExecutionContext did not flow on fault.");
                FaultMarker();
                return false;
            }
            catch (OperationCanceledException)
            {
                Check(AmbientValue.Value == Data, "ExecutionContext did not flow on cancellation.");
                CancellationMarker();
                return true;
            }

            throw new InvalidOperationException("The awaited task should not succeed.");
        }

        private static T Wait<T>(Task<T> task) => task.WaitAsync(OperationTimeout).GetAwaiter().GetResult();

        private static void Wait(Task task) => task.WaitAsync(OperationTimeout).GetAwaiter().GetResult();

        private static void Wait(ValueTask task) => Wait(task.AsTask());

        private static void Check(bool condition, string message)
        {
            if (!condition)
            {
                throw new InvalidOperationException(message);
            }
        }

        // Keep a recognizable frame on stack for multiple sampling periods. Storing the result
        // prevents elision of the work and keeps the marker from tailcalling BurnCpu.
        [MethodImpl(MethodImplOptions.NoInlining)]
        private static void SynchronousMarker() => _workSink = BurnCpu();

        [MethodImpl(MethodImplOptions.NoInlining)]
        private static void CompletedMarker() => _workSink = BurnCpu();

        [MethodImpl(MethodImplOptions.NoInlining)]
        private static void BeforeGateMarker() => _workSink = BurnCpu();

        [MethodImpl(MethodImplOptions.NoInlining)]
        private static void AfterFirstGateMarker() => _workSink = BurnCpu();

        [MethodImpl(MethodImplOptions.NoInlining)]
        private static void AfterSecondGateMarker() => _workSink = BurnCpu();

        [MethodImpl(MethodImplOptions.NoInlining)]
        private static void GatedMiddleMarker() => _workSink = BurnCpu();

        [MethodImpl(MethodImplOptions.NoInlining)]
        private static void GatedOuterMarker() => _workSink = BurnCpu();

        [MethodImpl(MethodImplOptions.NoInlining)]
        private static void TimerMarker() => _workSink = BurnCpu();

        [MethodImpl(MethodImplOptions.NoInlining)]
        private static void TimerChainBeforeDelayMarker() => _workSink = BurnCpu();

        [MethodImpl(MethodImplOptions.NoInlining)]
        private static void TimerChainLeafMarker() => _workSink = BurnCpu();

        [MethodImpl(MethodImplOptions.NoInlining)]
        private static void TimerChainMiddleMarker() => _workSink = BurnCpu();

        [MethodImpl(MethodImplOptions.NoInlining)]
        private static void TimerChainOuterMarker() => _workSink = BurnCpu();

        [MethodImpl(MethodImplOptions.NoInlining)]
        private static void TimerChainThrowMarker() => _workSink = BurnCpu();

        [MethodImpl(MethodImplOptions.NoInlining)]
        private static void TimerChainCatchMarker() => _workSink = BurnCpu();

        [MethodImpl(MethodImplOptions.NoInlining)]
        private static void ReceiveMarker() => _workSink = BurnCpu();

        [MethodImpl(MethodImplOptions.NoInlining)]
        private static void WhenAllCompletedMarker() => _workSink = BurnCpu();

        [MethodImpl(MethodImplOptions.NoInlining)]
        private static void WhenAllTimerMarker() => _workSink = BurnCpu();

        [MethodImpl(MethodImplOptions.NoInlining)]
        private static void WhenAllTimerThrowMarker(int milliseconds) => _workSink = BurnCpu(milliseconds: milliseconds);

        [MethodImpl(MethodImplOptions.NoInlining)]
        private static void WhenAllReceiveMarker(int milliseconds) => _workSink = BurnCpu(milliseconds: milliseconds);

        [MethodImpl(MethodImplOptions.NoInlining)]
        private static void WhenAllBeforeJoinMarker() => _workSink = BurnCpu();

        [MethodImpl(MethodImplOptions.NoInlining)]
        private static void WhenAllJoinedMarker() => _workSink = BurnCpu();

        [MethodImpl(MethodImplOptions.NoInlining)]
        private static void WhenAllCatchMarker() => _workSink = BurnCpu();

        [MethodImpl(MethodImplOptions.NoInlining)]
        private static void TaskAdapterMarker() => _workSink = BurnCpu();

        [MethodImpl(MethodImplOptions.NoInlining)]
        private static void BeforeCopyReadMarker() => _workSink = BurnCpu();

        // Only this marker has both copies on the stack. Give the Windows CPU sampler
        // a longer window here, without slowing down the other stages.
        [MethodImpl(MethodImplOptions.NoInlining)]
        private static void BeforeNestedCopyReadMarker() =>
            _workSink = BurnCpu(milliseconds: OperatingSystem.IsWindows() && Environment.Is64BitProcess ? 500 : 0);

        [MethodImpl(MethodImplOptions.NoInlining)]
        private static void SingleWriteMarker() => _workSink = BurnCpu();

        [MethodImpl(MethodImplOptions.NoInlining)]
        private static void InnerWriteMarker() => _workSink = BurnCpu();

        [MethodImpl(MethodImplOptions.NoInlining)]
        private static void OuterWriteMarker() => _workSink = BurnCpu();

        [MethodImpl(MethodImplOptions.NoInlining)]
        private static void SingleCopyReturnedMarker() => _workSink = BurnCpu();

        [MethodImpl(MethodImplOptions.NoInlining)]
        private static void NestedCopyReturnedMarker() => _workSink = BurnCpu();

        [MethodImpl(MethodImplOptions.NoInlining)]
        private static void BridgeReturnedMarker() => _workSink = BurnCpu();

        [MethodImpl(MethodImplOptions.NoInlining)]
        private static void InlineCompletionMarker() => _workSink = BurnCpu();

        [MethodImpl(MethodImplOptions.NoInlining)]
        private static void QueuedCompletionMarker() => _workSink = BurnCpu();

        [MethodImpl(MethodImplOptions.NoInlining)]
        private static void FaultMarker() => _workSink = BurnCpu();

        [MethodImpl(MethodImplOptions.NoInlining)]
        private static void CancellationMarker() => _workSink = BurnCpu();

        private static uint BurnCpu([CallerMemberName] string marker = null, int milliseconds = 0)
        {
            // Capture on the executing thread; format and print only after the first pass.
            _stackSnapshots?.Enqueue((marker, new StackTrace(fNeedFileInfo: false)));
            return _activeCase switch
            {
                "when-all" => BurnWhenAll(milliseconds),
                "when-all-fault" => BurnWhenAllFault(milliseconds),
                "when-all-overlap-fault" => BurnWhenAllOverlapFault(milliseconds),
                "when-all-parallel-fault" => BurnWhenAllParallelFault(milliseconds),
                _ => SpinCpu(milliseconds),
            };
        }

        // Keep a distinct physical frame for each case even when they share the same workload markers.
        [MethodImpl(MethodImplOptions.NoInlining)]
        private static uint BurnWhenAll(int milliseconds) => _workSink = SpinCpu(milliseconds);

        [MethodImpl(MethodImplOptions.NoInlining)]
        private static uint BurnWhenAllFault(int milliseconds) => _workSink = SpinCpu(milliseconds);

        [MethodImpl(MethodImplOptions.NoInlining)]
        private static uint BurnWhenAllOverlapFault(int milliseconds) => _workSink = SpinCpu(milliseconds);

        [MethodImpl(MethodImplOptions.NoInlining)]
        private static uint BurnWhenAllParallelFault(int milliseconds) => _workSink = SpinCpu(milliseconds);

        private static uint SpinCpu(int milliseconds)
        {
            var end = Stopwatch.GetTimestamp() + (milliseconds == 0 ? Stopwatch.Frequency / 12 : Stopwatch.Frequency * milliseconds / 1000);
            var state = _workSink;
            do
            {
                for (int i = 0; i < 1024; i++)
                {
                    state = unchecked((state * 1664525) + 1013904223);
                }
            }
            while (Stopwatch.GetTimestamp() < end);

            return state;
        }

        private sealed class WhenAllParallelWindow(int invocation)
        {
            private readonly TaskCompletionSource _ready = new(TaskCreationOptions.RunContinuationsAsynchronously);
            private readonly TaskCompletionSource _start = new(TaskCreationOptions.RunContinuationsAsynchronously);
            private readonly TaskCompletionSource _working = new(TaskCreationOptions.RunContinuationsAsynchronously);
            private int _arrivals = 2;
            private int _workStarts = 2;

            public TaskCompletionSource ReleaseSync { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

            public int Sleep()
            {
                Check(_ready.Task.Wait(OperationTimeout), "Timed out waiting for the two async continuations.");
                Leave(WhenAllStage.SyncSleepStart);
                _start.SetResult();
                Thread.Sleep(750);
                Leave(WhenAllStage.SyncSleepEnd);
                Check(ReleaseSync.Task.Wait(OperationTimeout), "Timed out waiting for the driver to observe the other branches.");
                Leave(WhenAllStage.SyncBranchReturning);
                return 1;
            }

            public void Enter(WhenAllStage arrived, WhenAllStage workStart)
            {
                // Deliberately keep both continuations on separate threads in this demo.
                // An async wait here would allow the work windows to share a thread.
                Leave(arrived);
                if (Interlocked.Decrement(ref _arrivals) == 0)
                {
                    _ready.SetResult();
                }

                Check(_start.Task.Wait(OperationTimeout), "Timed out starting the parallel work window.");
                Leave(workStart);
                if (Interlocked.Decrement(ref _workStarts) == 0)
                {
                    _working.SetResult();
                }

                Check(_working.Task.Wait(OperationTimeout), "Timed out entering the parallel work window.");
            }

            public void Leave(WhenAllStage stage) => WhenAllFlowEvents.Log.Mark(invocation, stage);
        }

        private sealed class CaseStackSnapshots(string name)
        {
            public string Name { get; } = name;

            public ConcurrentQueue<(string Marker, StackTrace Trace)> Snapshots { get; } = new();
        }

        private sealed class AwaitGate : IValueTaskSource<int>
        {
            private readonly TaskCompletionSource _registered = new(TaskCreationOptions.RunContinuationsAsynchronously);
            private ManualResetValueTaskSourceCore<int> _source = new() { RunContinuationsAsynchronously = true };

            public ValueTask<int> Operation => new(this, _source.Version);

            public void Release()
            {
                Wait(_registered.Task);
                _source.SetResult(20);
            }

            public int GetResult(short token) => _source.GetResult(token);

            public ValueTaskSourceStatus GetStatus(short token) => _source.GetStatus(token);

            public void OnCompleted(Action<object> continuation, object state, short token, ValueTaskSourceOnCompletedFlags flags)
            {
                _source.OnCompleted(continuation, state, token, flags);
                _registered.SetResult();
            }
        }

        private abstract class CopyStream(bool canRead) : Stream
        {
            public override bool CanRead => canRead;

            public override bool CanSeek => false;

            public override bool CanWrite => !canRead;

            public override long Length => throw new NotSupportedException();

            public override long Position
            {
                get => throw new NotSupportedException();
                set => throw new NotSupportedException();
            }

            public override void Flush() => throw new NotSupportedException();

            public override int Read(byte[] buffer, int offset, int count) => throw new NotSupportedException();

            public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();

            public override void SetLength(long value) => throw new NotSupportedException();

            public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
        }

        private sealed class GatedCopySource(Task<int> gate, Action mark) : CopyStream(canRead: true)
        {
            private bool _alreadyRead;

            public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
            {
                if (_alreadyRead)
                {
                    return ValueTask.FromResult(0);
                }

                _alreadyRead = true;
                buffer.Span[0] = Data;
                mark();
                return new ValueTask<int>(gate);
            }
        }

        private sealed class NestedCopySource(Stream innerSource, Stream innerDestination) : CopyStream(canRead: true)
        {
            private bool _alreadyRead;

            public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
            {
                if (_alreadyRead)
                {
                    return ValueTask.FromResult(0);
                }

                _alreadyRead = true;
                return NestedReadBridgeAsync(buffer, cancellationToken);
            }

            [MethodImpl(MethodImplOptions.NoInlining)]
            private async ValueTask<int> NestedReadBridgeAsync(Memory<byte> buffer, CancellationToken cancellationToken)
            {
                await innerSource.CopyToAsync(innerDestination, 128, cancellationToken).ConfigureAwait(false);
                BridgeReturnedMarker();
                buffer.Span[0] = Data;
                return 1;
            }
        }

        private sealed class CopyDestination(Action mark) : CopyStream(canRead: false)
        {
            public int BytesWritten { get; private set; }

            public override ValueTask WriteAsync(ReadOnlyMemory<byte> buffer, CancellationToken cancellationToken = default)
            {
                Check(buffer.Length == 1 && buffer.Span[0] == Data, "Incorrect byte copied.");
                mark();
                BytesWritten += buffer.Length;
                return ValueTask.CompletedTask;
            }
        }

        [EventSource(Name = "Datadog-Computer01-AsyncFlow")]
        private sealed class WhenAllFlowEvents : EventSource
        {
            internal static readonly WhenAllFlowEvents Log = new();

            [Event(1, Level = EventLevel.Informational)]
            public void WhenAllStageReached(int invocation, int stage) => WriteEvent(1, invocation, stage);

            [NonEvent]
            internal void Mark(int invocation, WhenAllStage stage)
            {
                if (IsEnabled())
                {
                    WhenAllStageReached(invocation, (int)stage);
                }
            }
        }

        private sealed class ExpectedFailure : Exception;
    }
}
#endif
