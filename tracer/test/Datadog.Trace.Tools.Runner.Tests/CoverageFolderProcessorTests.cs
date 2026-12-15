// <copyright file="CoverageFolderProcessorTests.cs" company="Datadog">
// Unless explicitly stated otherwise all files in this repository are licensed under the Apache 2 License.
// This product includes software developed at Datadog (https://www.datadoghq.com/). Copyright 2017 Datadog, Inc.
// </copyright>

using System;
using System.Collections.Generic;
using System.IO;
using Datadog.Trace.Ci.Coverage.Util;
using Datadog.Trace.Coverage.Collector;
using FluentAssertions;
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
            new RecordingTimer());

        processed.Should().Be(3);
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
            timer);

        processed.Should().Be(0);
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
            timer);

        processed.Should().Be(0);
        timer.Sleeps.Should().Equal(TimeSpan.FromSeconds(1), TimeSpan.FromSeconds(2));
        attempts.Should().HaveCount(3).And.OnlyContain(entry => entry.Value == 4);
        logger.Errors.Should().HaveCount(3);
    }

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
