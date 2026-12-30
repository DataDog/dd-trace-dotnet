// <copyright file="CoverageFolderProcessorTests.cs" company="Datadog">
// Unless explicitly stated otherwise all files in this repository are licensed under the Apache 2 License.
// This product includes software developed at Datadog (https://www.datadoghq.com/). Copyright 2017 Datadog, Inc.
// </copyright>

using System;
using System.Collections.Generic;
using System.IO;
using System.Xml;
using Datadog.Trace.Ci.Coverage;
using Datadog.Trace.Ci.Coverage.Util;
using Datadog.Trace.Coverage.Collector;
using FluentAssertions;
using Mono.Cecil.Cil;
using Xunit;

namespace Datadog.Trace.Tools.Runner.Tests;

public class CoverageFolderProcessorTests
{
    /// <summary>
    /// Verifies that an assembly that fails with an IOException while the folder is rewritten in parallel is rewritten again
    /// once every other assembly of the folder is done.
    /// </summary>
    [Fact]
    public void AssemblyThatFailsWithAnIOExceptionIsRewrittenAfterTheOthers()
    {
        using var folder = AssemblyFolder.Create("First", "Locked", "Second");
        var lockedAssembly = folder.GetAssemblyPath("Locked");
        var rewritten = new List<string>();
        var lockedAttempts = 0;
        var logger = new RecordingLogger();

        var processed = CoverageFolderProcessor.ProcessFolder(
            folder.Path,
            SearchOption.TopDirectoryOnly,
            logger,
            file =>
            {
                lock (rewritten)
                {
                    if (file == lockedAssembly && ++lockedAttempts <= 3)
                    {
                        throw new IOException($"Timed out waiting for read access to assembly: {file}");
                    }

                    rewritten.Add(Path.GetFileNameWithoutExtension(file));
                    return false;
                }
            },
            new RecordingTimer(),
            out var uninstrumented);

        processed.Should().Be(3);
        uninstrumented.Should().Be(0);
        rewritten.Should().HaveCount(3).And.EndWith("Locked");
        logger.Errors.Should().BeEmpty();
    }

    /// <summary>
    /// Verifies that an assembly whose attempts keep failing is reported once, with the failure of every attempt, and that
    /// the final pass waits longer before each round.
    /// </summary>
    [Fact]
    public void AssemblyThatKeepsFailingIsReportedOnceWithEveryAttempt()
    {
        using var folder = AssemblyFolder.Create("Locked");
        var timer = new RecordingTimer();
        var attempts = 0;
        var logger = new RecordingLogger();

        var processed = CoverageFolderProcessor.ProcessFolder(
            folder.Path,
            SearchOption.TopDirectoryOnly,
            logger,
            file => throw new IOException($"Attempt {++attempts} can't access {file}"),
            timer,
            out var uninstrumented);

        processed.Should().Be(0);
        uninstrumented.Should().Be(1);
        attempts.Should().Be(4);
        timer.Sleeps.Should().Equal(TimeSpan.FromSeconds(1), TimeSpan.FromSeconds(2));
        logger.Errors.Should().ContainSingle()
              .Which.Should().BeOfType<AggregateException>()
              .Which.InnerExceptions.Should().HaveCount(attempts).And.AllBeOfType<IOException>();
        logger.ErrorTexts.Should().ContainSingle()
              .Which.Should().Contain(Path.Combine(folder.Path, "Locked.dll")).And.Contain("4 attempts");
    }

    /// <summary>
    /// Verifies that the retry waits apply once per round of the final pass, so they don't add up with the number of
    /// assemblies that keep failing, and that the parallel pass doesn't wait.
    /// </summary>
    [Fact]
    public void RetryWaitsDoNotGrowWithTheNumberOfFailingAssemblies()
    {
        using var folder = AssemblyFolder.Create("First", "Second", "Third");
        var timer = new RecordingTimer();
        var attempts = new Dictionary<string, int>();
        var logger = new RecordingLogger();

        var processed = CoverageFolderProcessor.ProcessFolder(
            folder.Path,
            SearchOption.TopDirectoryOnly,
            logger,
            file =>
            {
                lock (attempts)
                {
                    var name = Path.GetFileNameWithoutExtension(file);
                    attempts[name] = attempts.TryGetValue(name, out var count) ? count + 1 : 1;
                }

                throw new IOException($"Can't access {file}");
            },
            timer,
            out var uninstrumented);

        processed.Should().Be(0);
        uninstrumented.Should().Be(3);
        timer.Sleeps.Should().Equal(TimeSpan.FromSeconds(1), TimeSpan.FromSeconds(2));
        attempts.Should().HaveCount(3).And.OnlyContain(entry => entry.Value == 4);
        logger.Errors.Should().HaveCount(3);
    }

    /// <summary>
    /// Verifies that the folder marker names the assemblies that couldn't be rewritten, whether they ran out of attempts or
    /// failed with an error that isn't retried, so the test process can tell their code has no coverage probes.
    /// </summary>
    [Fact]
    public void MarkerNamesTheAssembliesThatCouldNotBeRewritten()
    {
        using var folder = AssemblyFolder.Create("Rewritten", "Locked", "Broken");

        var processed = CoverageFolderProcessor.ProcessFolder(
            folder.Path,
            SearchOption.TopDirectoryOnly,
            new RecordingLogger(),
            file => Path.GetFileNameWithoutExtension(file) switch
            {
                "Locked" => throw new IOException($"Timed out waiting for read access to assembly: {file}"),
                "Broken" => throw new InvalidOperationException($"Cannot rewrite {file}"),
                _ => false,
            },
            new RecordingTimer(),
            out var uninstrumented);

        processed.Should().Be(1);
        uninstrumented.Should().Be(2);
        var marker = CoverageRewriteMarker.Read(folder.Path);
        marker.Should().NotBeNull();
        marker!.IsComplete.Should().BeTrue();
        marker.IsUninstrumented("Locked.dll").Should().BeTrue();
        marker.IsUninstrumented("Broken.dll").Should().BeTrue();
        marker.IsUninstrumented("Rewritten.dll").Should().BeFalse();
    }

    /// <summary>
    /// Verifies that the marker says the folder is being rewritten until the rewrite ends, and that a folder whose
    /// assemblies were all rewritten ends without a marker, even if an earlier run left one.
    /// </summary>
    [Fact]
    public void MarkerIsIncompleteDuringTheRewriteAndRemovedWhenEveryAssemblyIsRewritten()
    {
        using var folder = AssemblyFolder.Create("First", "Second");
        CoverageRewriteMarker.WriteCompleted(folder.Path, ["First.dll"]);
        var markersDuringRewrite = new List<CoverageRewriteMarker>();

        CoverageFolderProcessor.ProcessFolder(
            folder.Path,
            SearchOption.TopDirectoryOnly,
            new RecordingLogger(),
            _ =>
            {
                lock (markersDuringRewrite)
                {
                    markersDuringRewrite.Add(CoverageRewriteMarker.Read(folder.Path));
                }

                return false;
            },
            new RecordingTimer(),
            out var uninstrumented);

        uninstrumented.Should().Be(0);
        markersDuringRewrite.Should().HaveCount(2).And.OnlyContain(marker => marker != null && !marker.IsComplete);
        File.Exists(Path.Combine(folder.Path, CoverageRewriteMarker.FileName)).Should().BeFalse();
        CoverageRewriteMarker.Read(folder.Path).Should().BeNull();
    }

    /// <summary>
    /// Verifies that an assembly whose symbols don't match it, such as a PDB left over from an older build, is recorded as
    /// uninstrumented instead of being skipped like an assembly without symbols, unless the settings exclude it from coverage,
    /// even when a later step, such as reading the tracer assembly, would fail.
    /// </summary>
    [Theory]
    [InlineData(false, false)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    public void AssemblyWithSymbolsThatDoNotMatchIsRecordedAsUninstrumentedUnlessExcluded(bool excluded, bool tracerIsMissing)
    {
        using var folder = AssemblyFolder.Create();
        var assemblyPath = folder.GetAssemblyPath("CoverageRewriterAssembly");
        File.Copy("CoverageRewriterAssembly.dll", assemblyPath);
        File.Copy(typeof(CoverageFolderProcessorTests).Assembly.GetName().Name + ".pdb", Path.ChangeExtension(assemblyPath, ".pdb"));
        var configuration = new XmlDocument();
        configuration.LoadXml(excluded ? "<Configuration><Exclude>[CoverageRewriterAssembly]*</Exclude></Configuration>" : "<Configuration />");

        // A tracer home without Datadog.Trace.dll makes reading the tracer assembly fail.
        var settings = new CoverageSettings(configuration.DocumentElement, tracerIsMissing ? Path.Combine(folder.Path, "missing-tracer-home") : string.Empty);
        var logger = new RecordingLogger();

        var processed = ProcessFolderWithAssemblyProcessor(folder.Path, settings, logger, out var uninstrumented);

        if (excluded)
        {
            processed.Should().Be(1);
            uninstrumented.Should().Be(0);
            logger.Errors.Should().BeEmpty();
            CoverageRewriteMarker.Read(folder.Path).Should().BeNull();
        }
        else
        {
            processed.Should().Be(0);
            uninstrumented.Should().Be(1);
            logger.Errors.Should().ContainSingle().Which.InnerException.Should().BeOfType<SymbolsNotMatchingException>();
            var marker = CoverageRewriteMarker.Read(folder.Path);
            marker.Should().NotBeNull();
            marker!.IsUninstrumented("CoverageRewriterAssembly.dll").Should().BeTrue();
        }
    }

    /// <summary>
    /// Verifies that an assembly whose symbols stay locked through every attempt is recorded as uninstrumented, unless the
    /// settings exclude it by name, in which case it's skipped before any file is read.
    /// </summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void AssemblyWithLockedSymbolsIsRecordedAsUninstrumentedUnlessExcluded(bool excluded)
    {
        using var folder = AssemblyFolder.Create();
        var assemblyPath = folder.GetAssemblyPath("CoverageRewriterAssembly");
        File.Copy("CoverageRewriterAssembly.dll", assemblyPath);
        File.Copy("CoverageRewriterAssembly.pdb", Path.ChangeExtension(assemblyPath, ".pdb"));
        var configuration = new XmlDocument();
        configuration.LoadXml(excluded ? "<Configuration><Exclude>[CoverageRewriterAssembly]*</Exclude></Configuration>" : "<Configuration />");
        var settings = new CoverageSettings(configuration.DocumentElement, string.Empty);
        var logger = new RecordingLogger();

        int processed;
        int uninstrumented;
        using (new FileStream(Path.ChangeExtension(assemblyPath, ".pdb"), FileMode.Open, FileAccess.Read, FileShare.None))
        {
            processed = ProcessFolderWithAssemblyProcessor(folder.Path, settings, logger, out uninstrumented);
        }

        if (excluded)
        {
            processed.Should().Be(1);
            uninstrumented.Should().Be(0);
            logger.Errors.Should().BeEmpty();
            CoverageRewriteMarker.Read(folder.Path).Should().BeNull();
        }
        else
        {
            // Also proves that the lock blocks reads on this platform, so the excluded case can't pass by accident.
            processed.Should().Be(0);
            uninstrumented.Should().Be(1);
            logger.Errors.Should().ContainSingle()
                  .Which.Should().BeOfType<AggregateException>()
                  .Which.InnerExceptions.Should().HaveCount(4).And.AllBeAssignableTo<IOException>();
            var marker = CoverageRewriteMarker.Read(folder.Path);
            marker.Should().NotBeNull();
            marker!.IsUninstrumented("CoverageRewriterAssembly.dll").Should().BeTrue();
        }
    }

    private static int ProcessFolderWithAssemblyProcessor(string folder, CoverageSettings settings, RecordingLogger logger, out int uninstrumented)
        => CoverageFolderProcessor.ProcessFolder(
            folder,
            SearchOption.TopDirectoryOnly,
            logger,
            file =>
            {
                var processor = new AssemblyProcessor(file, settings, logger);
                processor.Process();
                return processor.HasTracerAssemblyCopied;
            },
            new RecordingTimer(),
            out uninstrumented);

    /// <summary>
    /// Records the waits instead of blocking, and advances its elapsed time by them.
    /// </summary>
    private sealed class RecordingTimer : ICoverageTimer
    {
        public List<TimeSpan> Sleeps { get; } = [];

        public TimeSpan Elapsed { get; private set; }

        public void Sleep(TimeSpan delay)
        {
            Sleeps.Add(delay);
            Elapsed += delay;
        }
    }

    private sealed class RecordingLogger : ICollectorLogger
    {
        public List<Exception> Errors { get; } = [];

        public List<string> ErrorTexts { get; } = [];

        public void Error(string text)
        {
        }

        public void Error(Exception exception)
        {
            lock (Errors)
            {
                Errors.Add(exception);
            }
        }

        public void Error(Exception exception, string text)
        {
            lock (Errors)
            {
                Errors.Add(exception);
                ErrorTexts.Add(text);
            }
        }

        public void Warning(string text)
        {
        }

        public void Debug(string text)
        {
        }
    }

    private sealed class AssemblyFolder : IDisposable
    {
        private AssemblyFolder(string path)
        {
            Path = path;
        }

        public string Path { get; }

        /// <summary>
        /// Creates a folder with an assembly and its symbols for each name. The files are empty because the tests replace the rewrite.
        /// </summary>
        public static AssemblyFolder Create(params string[] assemblyNames)
        {
            var folder = new AssemblyFolder(System.IO.Path.Combine(System.IO.Path.GetTempPath(), System.IO.Path.GetRandomFileName()));
            Directory.CreateDirectory(folder.Path);
            foreach (var assemblyName in assemblyNames)
            {
                File.WriteAllBytes(folder.GetAssemblyPath(assemblyName), []);
                File.WriteAllBytes(System.IO.Path.Combine(folder.Path, assemblyName + ".pdb"), []);
            }

            return folder;
        }

        public string GetAssemblyPath(string assemblyName) => System.IO.Path.Combine(Path, assemblyName + ".dll");

        public void Dispose()
        {
            if (Directory.Exists(Path))
            {
                Directory.Delete(Path, recursive: true);
            }
        }
    }
}
