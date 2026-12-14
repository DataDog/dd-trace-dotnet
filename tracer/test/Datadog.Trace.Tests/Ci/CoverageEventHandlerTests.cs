// <copyright file="CoverageEventHandlerTests.cs" company="Datadog">
// Unless explicitly stated otherwise all files in this repository are licensed under the Apache 2 License.
// This product includes software developed at Datadog (https://www.datadoghq.com/). Copyright 2017 Datadog, Inc.
// </copyright>

using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Datadog.Trace.Ci.Configuration;
using Datadog.Trace.Ci.Coverage;
using Datadog.Trace.Ci.Coverage.Metadata;
using Datadog.Trace.Ci.Coverage.Models.Tests;
using Datadog.Trace.Configuration;
using Datadog.Trace.Configuration.Telemetry;
using FluentAssertions;
using Xunit;

namespace Datadog.Trace.Tests.Ci;

[Collection(nameof(CoverageGlobalStateTestCollection))]
public class CoverageEventHandlerTests
{
    [Fact]
    public async Task OwnerBoundHandlesCloseExactContextsFromAnUnrelatedExecutionContext()
    {
        var handler = new DefaultWithGlobalCoverageEventHandler();
        var metadata = CreateMetadata(totalLines: 128, coverageMode: 0, lastExecutableLine: 128);

        var firstHandle = await Task.Run(() => StartAndAllocate(handler, metadata));
        var secondHandle = await Task.Run(() => StartAndAllocate(handler, metadata));

        Task closeTask;
        using (ExecutionContext.SuppressFlow())
        {
            closeTask = Task.Run(
                () =>
                {
                    handler.EndSession(secondHandle);
                    handler.EndSession(firstHandle);
                });
        }

        await closeTask;

        using var snapshot = handler.AcquireGlobalCoverageSnapshot().Snapshot!;
        snapshot.MergedContextCount.Should().Be(2);
        firstHandle.Context!.SnapshotModules().Should().BeEmpty();
        secondHandle.Context!.SnapshotModules().Should().BeEmpty();
    }

    [Fact]
    public async Task ClosedFlowUsesLazyGlobalFallbackInsteadOfReopeningLocalContext()
    {
        var previousHandler = CoverageReporter.Handler;
        var handler = new DefaultWithGlobalCoverageEventHandler();
        CoverageReporter.Handler = handler;

        try
        {
            var handle = handler.StartSession("xunit");
            WriteStaleFlowCounter();

            var probe = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            var child = Task.Run(
                async () =>
                {
                    await probe.Task;
                    WriteStaleFlowCounter();
                });

            handler.EndSession(handle);
            probe.SetResult(true);
            await child;
            handle.Context!.SnapshotModules().Should().BeEmpty();
            handler.GlobalContainer.SnapshotModules().Should().ContainSingle();
        }
        finally
        {
            CoverageReporter.Handler = previousHandler;
        }
    }

    [Fact]
    public async Task EndSessionDefersBufferReleaseWhileAnInheritedExecutionContextIsActive()
    {
        var previousHandler = CoverageReporter.Handler;
        var handler = new DefaultWithGlobalCoverageEventHandler();
        CoverageReporter.Handler = handler;
        using var pointerAcquired = new ManualResetEventSlim();
        using var releaseProbe = new ManualResetEventSlim();
        var writeAfterClose = 0;

        try
        {
            var handle = handler.StartSession("xunit");
            var child = Task.Run(
                () =>
                {
                    var pointer = GetDeferredFlowCounter();
                    WriteCounter(pointer, 0);
                    pointerAcquired.Set();
                    releaseProbe.Wait();
                    if (Volatile.Read(ref writeAfterClose) != 0)
                    {
                        WriteCounter(pointer, 1);
                    }
                });

            pointerAcquired.Wait(TimeSpan.FromSeconds(5)).Should().BeTrue();
            var module = handle.Context!.SnapshotModules().Should().ContainSingle().Subject;
            try
            {
                handler.EndSession(handle);

                module.FilesLines.Should().NotBe(
                    IntPtr.Zero,
                    "the inherited execution context can still hold a raw counter pointer");
                using var intermediate = handler.AcquireGlobalCoverageSnapshot().Snapshot!;
                intermediate.MergedContextCount.Should().Be(0, "the final counters are not available while a probe is still active");
                Volatile.Write(ref writeAfterClose, 1);
            }
            finally
            {
                releaseProbe.Set();
                await child;
            }

            SpinWait.SpinUntil(() => module.FilesLines == IntPtr.Zero, TimeSpan.FromSeconds(5)).Should().BeTrue();
            module.AllocatedByteLength.Should().Be(0);
            using var snapshot = handler.AcquireGlobalCoverageSnapshot().Snapshot!;
            snapshot.MergedContextCount.Should().Be(1);
            snapshot.Model.Data.Should().Equal(100, 2, 2);
            snapshot.Model.Components.Should().ContainSingle().Subject.Files.Should().ContainSingle().Subject.ExecutedBitmap.Should().Equal(0xc0);
        }
        finally
        {
            CoverageReporter.Handler = previousHandler;
        }
    }

    [Fact]
    public async Task ReleasedBufferStaysOwnedByCoverageWhileAFrameRunsInAnotherExecutionContext()
    {
        var previousHandler = CoverageReporter.Handler;
        var handler = new DefaultWithGlobalCoverageEventHandler();
        CoverageReporter.Handler = handler;
        var unrelatedContext = ExecutionContext.Capture()!;
        using var insideUnrelatedContext = new ManualResetEventSlim();
        using var resumeFrame = new ManualResetEventSlim();
        var pointer = IntPtr.Zero;

        try
        {
            var handle = handler.StartSession("xunit");
            var frame = Task.Run(
                () =>
                {
                    // An instrumented method caches the counters pointer when it starts...
                    pointer = GetNestedFlowCounter();

                    // ...then runs code under an ExecutionContext without the session, so the session's context
                    // counts as inactive although this frame is still running.
                    ExecutionContext.Run(
                        unrelatedContext,
                        _ =>
                        {
                            insideUnrelatedContext.Set();
                            resumeFrame.Wait();
                        },
                        null);

                    // The next probe of the same frame.
                    WriteCounter(pointer, 0);
                });

            insideUnrelatedContext.Wait(TimeSpan.FromSeconds(30)).Should().BeTrue();
            var module = handle.Context!.SnapshotModules().Should().ContainSingle().Subject;

            handler.EndSession(handle);

            module.FilesLines.Should().Be(IntPtr.Zero);
            ModuleValue.ByteCounterContextBuffers.Contains(pointer).Should().BeTrue();
            resumeFrame.Set();
            await frame;
        }
        finally
        {
            resumeFrame.Set();
            CoverageReporter.Handler = previousHandler;
        }
    }

    [Fact]
    public unsafe void ProbeAcquisitionFailureDoesNotThrowIntoInstrumentedCode()
    {
        var previousHandler = CoverageReporter.Handler;
        var handler = new IncompleteCoverageRecordingHandler();
        CoverageReporter.Handler = handler;
        try
        {
            // Without a session the probe uses the global container; closing it makes acquiring the counters fail.
            handler.GlobalContainer.TryCloseAndGetModules(out _).Should().BeTrue();
            CoverageReporter<ClosedGlobalMetadata>.HasDiscardedCounters.Should().BeFalse();

            var pointer = (byte*)CoverageReporter<ClosedGlobalMetadata>.GetFileCounter(0);
            pointer[0] = 1;
            var nextPointer = (byte*)CoverageReporter<ClosedGlobalMetadata>.GetFileCounter(0);

            CoverageReporter<ClosedGlobalMetadata>.HasDiscardedCounters.Should().BeTrue();
            ((IntPtr)nextPointer).Should().Be((IntPtr)pointer, "every failed probe of a module shares its discard buffer");
            handler.IncompleteReasons.Should().Equal(GlobalCoverageFailureReason.ProbeDataIncomplete, GlobalCoverageFailureReason.ProbeDataIncomplete);
        }
        finally
        {
            CoverageReporter.Handler = previousHandler;
        }
    }

    [Fact]
    public unsafe void SessionWithAFailedProbeReportsNoCoverage()
    {
        var previousHandler = CoverageReporter.Handler;
        var handler = new DefaultCoverageEventHandler();
        CoverageReporter.Handler = handler;
        try
        {
            var handle = handler.StartSession("xunit");
            var pointer = (byte*)CoverageReporter<IncompleteSessionMetadata>.GetFileCounter(0);
            pointer[0] = 1;
            var module = handle.Context!.SnapshotModules().Should().ContainSingle().Subject;

            // What GetFileCounter does when a probe of this test cannot get its counters.
            handler.MarkProbeDataIncomplete(GlobalCoverageFailureReason.ProbeDataIncomplete);

            handler.EndSession(handle).Should().BeNull();
            module.FilesLines.Should().Be(IntPtr.Zero);

            // The next test starts complete again.
            var nextHandle = handler.StartSession("xunit");
            pointer = (byte*)CoverageReporter<IncompleteSessionMetadata>.GetFileCounter(0);
            pointer[0] = 1;
            handler.EndSession(nextHandle).Should().BeOfType<TestCoverage>().Which.Files.Should().ContainSingle();
        }
        finally
        {
            CoverageReporter.Handler = previousHandler;
        }
    }

    /// <summary>
    /// Verifies that a session that ends before an assembly the collector couldn't rewrite loads reports its coverage, and
    /// that sessions that end afterwards, including the one running when it loaded, report none.
    /// </summary>
    [Fact]
    public unsafe void SessionsThatEndAfterAnUninstrumentedAssemblyLoadsReportNoCoverage()
    {
        var directory = Path.Combine(Path.GetTempPath(), Path.GetRandomFileName());
        Directory.CreateDirectory(directory);
        CoverageRewriteMarker.WriteCompleted(directory, ["Uninstrumented.dll"]);
        var previousHandler = CoverageReporter.Handler;
        var monitor = new UninstrumentedAssemblyMonitor();
        var handler = new DefaultCoverageEventHandler { UninstrumentedAssemblies = monitor };
        CoverageReporter.Handler = handler;
        try
        {
            var completeHandle = handler.StartSession("xunit");
            var pointer = (byte*)CoverageReporter<UninstrumentedAssemblyMetadata>.GetFileCounter(0);
            pointer[0] = 1;
            handler.EndSession(completeHandle).Should().BeOfType<TestCoverage>().Which.Files.Should().ContainSingle();

            var runningHandle = handler.StartSession("xunit");
            pointer = (byte*)CoverageReporter<UninstrumentedAssemblyMetadata>.GetFileCounter(0);
            pointer[0] = 1;
            monitor.CheckAssemblyPath(Path.Combine(directory, "Uninstrumented.dll")).Should().BeTrue();
            handler.EndSession(runningHandle).Should().BeNull();

            var laterHandle = handler.StartSession("xunit");
            pointer = (byte*)CoverageReporter<UninstrumentedAssemblyMetadata>.GetFileCounter(0);
            pointer[0] = 1;
            handler.EndSession(laterHandle).Should().BeNull();
        }
        finally
        {
            CoverageReporter.Handler = previousHandler;
            Directory.Delete(directory, recursive: true);
        }
    }

    /// <summary>
    /// Verifies that the global coverage still merges the lines of the sessions that report no per-test coverage because an
    /// assembly the collector couldn't rewrite was loaded, and stays complete.
    /// </summary>
    [Fact]
    public unsafe void GlobalCoverageKeepsSessionsThatEndAfterAnUninstrumentedAssemblyLoads()
    {
        var directory = Path.Combine(Path.GetTempPath(), Path.GetRandomFileName());
        Directory.CreateDirectory(directory);
        CoverageRewriteMarker.WriteCompleted(directory, ["Uninstrumented.dll"]);
        var previousHandler = CoverageReporter.Handler;
        var monitor = new UninstrumentedAssemblyMonitor();
        var handler = new DefaultWithGlobalCoverageEventHandler { UninstrumentedAssemblies = monitor };
        CoverageReporter.Handler = handler;
        try
        {
            var completeHandle = handler.StartSession("xunit");
            var pointer = (byte*)CoverageReporter<UninstrumentedAssemblyMetadata>.GetFileCounter(0);
            pointer[0] = 1;
            handler.EndSession(completeHandle).Should().BeOfType<TestCoverage>();

            var runningHandle = handler.StartSession("xunit");
            pointer = (byte*)CoverageReporter<UninstrumentedAssemblyMetadata>.GetFileCounter(0);
            pointer[0] = 1;
            monitor.CheckAssemblyPath(Path.Combine(directory, "Uninstrumented.dll")).Should().BeTrue();
            handler.EndSession(runningHandle).Should().BeNull();

            var result = handler.AcquireGlobalCoverageSnapshot();
            result.Status.Should().Be(GlobalCoverageSnapshotStatus.Success);
            using var snapshot = result.Snapshot!;
            snapshot.MergedContextCount.Should().Be(2);
        }
        finally
        {
            CoverageReporter.Handler = previousHandler;
            Directory.Delete(directory, recursive: true);
        }
    }

    [Fact]
    public void DefaultHandlerWatchesForUninstrumentedAssemblies()
    {
        var settings = new TestOptimizationSettings(NullConfigurationSource.Instance, NullConfigurationTelemetry.Instance);

        CoverageReporter.CreateDefaultHandler(settings).UninstrumentedAssemblies.Should().BeSameAs(UninstrumentedAssemblyMonitor.Instance);
    }

    [Fact]
    public unsafe void EverySessionThatHitsAFailedReporterInitializationReportsNoCoverage()
    {
        var previousHandler = CoverageReporter.Handler;
        var handler = new DefaultCoverageEventHandler();
        CoverageReporter.Handler = handler;
        try
        {
            for (var session = 0; session < 2; session++)
            {
                var handle = handler.StartSession("xunit");
                var pointer = (byte*)CoverageReporter<IncompleteSessionMetadata>.GetFileCounter(0);
                pointer[0] = 1;

                // The second time, the runtime rethrows the cached TypeInitializationException.
                var probe = () => GetInvalidLayoutCounter();
                probe.Should().Throw<TypeInitializationException>();

                handler.EndSession(handle).Should().BeNull();
            }
        }
        finally
        {
            CoverageReporter.Handler = previousHandler;
        }
    }

    [Fact]
    public unsafe void SuccessfulProbesDoNotAllocateDiscardedCounters()
    {
        var previousHandler = CoverageReporter.Handler;
        var handler = new DefaultCoverageEventHandler();
        CoverageReporter.Handler = handler;
        try
        {
            var handle = handler.StartSession("xunit");
            var pointer = (byte*)CoverageReporter<SuccessfulProbeMetadata>.GetFileCounter(0);
            pointer[0] = 1;
            handler.EndSession(handle);

            CoverageReporter<SuccessfulProbeMetadata>.HasDiscardedCounters.Should().BeFalse();
        }
        finally
        {
            CoverageReporter.Handler = previousHandler;
        }
    }

    [Fact]
    public async Task ConcurrentFirstProbePublishesExactlyOneNativeBuffer()
    {
        var context = new CoverageContextContainer();
        var metadata = CreateMetadata(totalLines: 1024, coverageMode: 0, lastExecutableLine: 1);
        var rawByteLength = CoverageMetadataValidator.ValidateAndGetRawByteLength(metadata);
        var start = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);

        var tasks = Enumerable.Range(0, 32)
                              .Select(
                                   _ => Task.Run(
                                       async () =>
                                       {
                                           await start.Task;
                                           context.TryGetOrAddModuleValue(
                                                      metadata,
                                                      typeof(CoverageEventHandlerTests).Module,
                                                      rawByteLength,
                                                      out var module)
                                                  .Should()
                                                  .BeTrue();
                                           return module;
                                       }))
                              .ToArray();

        start.SetResult(true);
        var modules = await Task.WhenAll(tasks);

        modules.Distinct().Should().ContainSingle();
        modules.Should().OnlyContain(value => value != null);
        var module = modules[0]!;
        context.SnapshotModules().Should().ContainSingle().Which.Should().BeSameAs(module);
        module.FilesLines.Should().NotBe(IntPtr.Zero);
        module.AllocatedByteLength.Should().Be(rawByteLength);

        context.Dispose();
        module.FilesLines.Should().Be(IntPtr.Zero);
        module.AllocatedByteLength.Should().Be(0);
        context.SnapshotModules().Should().BeEmpty();
    }

    [Fact]
    public void DisposeReleasesEveryModuleAndIsIdempotent()
    {
        var context = new CoverageContextContainer();
        var metadata = CreateMetadata(totalLines: 8, coverageMode: 0, lastExecutableLine: 1);

        context.TryGetOrAddModuleValue(metadata, typeof(CoverageEventHandlerTests).Module, 8, out _).Should().BeTrue();
        context.TryGetOrAddModuleValue(metadata, typeof(string).Module, 8, out _).Should().BeTrue();
        var modules = context.SnapshotModules();

        context.Dispose();

        modules.Should().OnlyContain(module => module.FilesLines == IntPtr.Zero && module.AllocatedByteLength == 0);
        context.SnapshotModules().Should().BeEmpty();
        context.Dispose();
        context.SnapshotModules().Should().BeEmpty();
    }

    [Theory]
    [InlineData(0)]
    [InlineData(1)]
    public unsafe void PerTestCoveragePreservesTheExactUnionAcrossModules(int coverageMode)
    {
        var handler = new DefaultCoverageEventHandler();
        var metadata = new TestModuleCoverageMetadata(
            8,
            coverageMode,
            [new FileCoverageMetadata("/src/shared.cs", 0, 8, [0xff])]);
        var rawByteLength = CoverageMetadataValidator.ValidateAndGetRawByteLength(metadata);
        var handle = handler.StartSession("xunit");
        handler.Container!.TryGetOrAddModuleValue(
                               metadata,
                               typeof(CoverageEventHandlerTests).Module,
                               rawByteLength,
                               out var firstModule)
                           .Should()
                           .BeTrue();
        handler.Container.TryGetOrAddModuleValue(
                             metadata,
                             typeof(string).Module,
                             rawByteLength,
                             out var secondModule)
                       .Should()
                       .BeTrue();

        if (coverageMode == 0)
        {
            ((byte*)firstModule!.FilesLines)[0] = 1;
            ((byte*)secondModule!.FilesLines)[7] = 1;
        }
        else
        {
            // Call counters are deliberately unsynchronized; only zero versus non-zero is meaningful.
            ((int*)firstModule!.FilesLines)[0] = -1;
            ((int*)secondModule!.FilesLines)[7] = int.MinValue;
        }

        var coverage = handler.EndSession(handle).Should().BeOfType<TestCoverage>().Subject;

        coverage.Files.Should().ContainSingle().Subject.Bitmap.Should().Equal(0x81);
        firstModule.FilesLines.Should().Be(IntPtr.Zero);
        secondModule.FilesLines.Should().Be(IntPtr.Zero);
    }

    [Fact]
    public unsafe void TenThousandClosedContextsKeepTheExactUnionInOneCompactBitmap()
    {
        const int contextCount = 10_000;
        const int rawByteLength = 128 * 1024;
        const int executableLineCount = contextCount * 2;

        var handler = new DefaultWithGlobalCoverageEventHandler();
        var expectedExecutableBitmap = Enumerable.Repeat((byte)0xff, executableLineCount / 8).ToArray();
        var expectedExecutedBitmap = Enumerable.Repeat((byte)0xaa, executableLineCount / 8).ToArray();
        var metadata = new TestModuleCoverageMetadata(
            rawByteLength,
            0,
            [new FileCoverageMetadata("/src/stress.cs", 0, executableLineCount, expectedExecutableBitmap)]);

        for (var i = 0; i < contextCount; i++)
        {
            var handle = handler.StartSession("xunit");
            handler.Container!.TryGetOrAddModuleValue(
                                   metadata,
                                   typeof(CoverageEventHandlerTests).Module,
                                   rawByteLength,
                                   out var module)
                               .Should()
                               .BeTrue();
            var counters = (byte*)module!.FilesLines;
            counters[i * 2] = 1;
            handler.EndSession(handle);
            module.FilesLines.Should().Be(IntPtr.Zero, "closed contexts must release native buffers immediately");
            module.AllocatedByteLength.Should().Be(0);
        }

        using var snapshot = handler.AcquireGlobalCoverageSnapshot().Snapshot!;
        snapshot.MergedContextCount.Should().Be(contextCount);
        var file = snapshot.Model.Components.Should().ContainSingle().Subject.Files.Should().ContainSingle().Subject;
        file.ExecutableBitmap.Should().Equal(expectedExecutableBitmap);
        file.ExecutedBitmap.Should().Equal(expectedExecutedBitmap);
        file.Data.Should().Equal(50, executableLineCount, executableLineCount / 2);
    }

    private static CoverageSessionHandle StartAndAllocate(DefaultWithGlobalCoverageEventHandler handler, ModuleCoverageMetadata metadata)
    {
        var handle = handler.StartSession("xunit");
        handler.Container!.TryGetOrAddModuleValue(
                               metadata,
                               typeof(CoverageEventHandlerTests).Module,
                               CoverageMetadataValidator.ValidateAndGetRawByteLength(metadata),
                               out _)
                           .Should()
                           .BeTrue();
        return handle;
    }

    private static unsafe void WriteStaleFlowCounter()
    {
        var pointer = (byte*)CoverageReporter<StaleFlowMetadata>.GetFileCounter(0);
        *pointer = 1;
    }

    private static unsafe IntPtr GetDeferredFlowCounter()
        => (IntPtr)CoverageReporter<DeferredFlowMetadata>.GetFileCounter(0);

    private static unsafe IntPtr GetInvalidLayoutCounter()
        => (IntPtr)CoverageReporter<InvalidLayoutMetadata>.GetFileCounter(0);

    private static unsafe IntPtr GetNestedFlowCounter()
        => (IntPtr)CoverageReporter<NestedFlowMetadata>.GetFileCounter(0);

    private static unsafe void WriteCounter(IntPtr pointer, int line)
        => ((byte*)pointer)[line] = 1;

    private static TestModuleCoverageMetadata CreateMetadata(int totalLines, int coverageMode, int lastExecutableLine)
        => new(
            totalLines,
            coverageMode,
            [new FileCoverageMetadata("/src/example.cs", 0, lastExecutableLine, new byte[(lastExecutableLine + 7) / 8])]);

    private sealed class StaleFlowMetadata : TestModuleCoverageMetadata
    {
        public StaleFlowMetadata()
            : base(1, 0, [new FileCoverageMetadata("/src/stale.cs", 0, 1, [0x80])])
        {
        }
    }

    private sealed class DeferredFlowMetadata : TestModuleCoverageMetadata
    {
        public DeferredFlowMetadata()
            : base(2, 0, [new FileCoverageMetadata("/src/deferred.cs", 0, 2, [0xc0])])
        {
        }
    }

    private sealed class NestedFlowMetadata : TestModuleCoverageMetadata
    {
        public NestedFlowMetadata()
            : base(1, 0, [new FileCoverageMetadata("/src/nested.cs", 0, 1, [0x80])])
        {
        }
    }

    private sealed class SuccessfulProbeMetadata : TestModuleCoverageMetadata
    {
        public SuccessfulProbeMetadata()
            : base(1, 0, [new FileCoverageMetadata("/src/successful.cs", 0, 1, [0x80])])
        {
        }
    }

    private sealed class IncompleteSessionMetadata : TestModuleCoverageMetadata
    {
        public IncompleteSessionMetadata()
            : base(1, 0, [new FileCoverageMetadata("/src/incomplete.cs", 0, 1, [0x80])])
        {
        }
    }

    private sealed class UninstrumentedAssemblyMetadata : TestModuleCoverageMetadata
    {
        public UninstrumentedAssemblyMetadata()
            : base(1, 0, [new FileCoverageMetadata("/src/uninstrumented.cs", 0, 1, [0x80])])
        {
        }
    }

    private sealed class InvalidLayoutMetadata : TestModuleCoverageMetadata
    {
        public InvalidLayoutMetadata()
            : base(int.MaxValue, 1, [])
        {
        }
    }

    private sealed class ClosedGlobalMetadata : TestModuleCoverageMetadata
    {
        public ClosedGlobalMetadata()
            : base(1, 0, [new FileCoverageMetadata("/src/closed.cs", 0, 1, [0x80])])
        {
        }
    }

    private sealed class IncompleteCoverageRecordingHandler : DefaultCoverageEventHandler
    {
        public List<GlobalCoverageFailureReason> IncompleteReasons { get; } = [];

        protected override void MarkGlobalCoverageIncomplete(GlobalCoverageFailureReason reason)
            => IncompleteReasons.Add(reason);
    }
}
