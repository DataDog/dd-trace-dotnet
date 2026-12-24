// <copyright file="UninstrumentedAssemblyMonitorTests.cs" company="Datadog">
// Unless explicitly stated otherwise all files in this repository are licensed under the Apache 2 License.
// This product includes software developed at Datadog (https://www.datadoghq.com/). Copyright 2017 Datadog, Inc.
// </copyright>

using System;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Threading;
using System.Threading.Tasks;
using Datadog.Trace.Ci.Coverage;
using FluentAssertions;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Xunit;

namespace Datadog.Trace.Tests.Ci;

[Collection(nameof(CoverageGlobalStateTestCollection))]
public class UninstrumentedAssemblyMonitorTests : IDisposable
{
    private readonly string _directory;

    public UninstrumentedAssemblyMonitorTests()
    {
        _directory = Path.Combine(Path.GetTempPath(), Path.GetRandomFileName());
        Directory.CreateDirectory(_directory);
    }

    public void Dispose()
    {
        try
        {
            Directory.Delete(_directory, recursive: true);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // On Windows, an assembly loaded by a test keeps its file locked.
        }
    }

    [Fact]
    public void AssemblyNamedByTheMarkerIsDetected()
    {
        CoverageRewriteMarker.WriteCompleted(_directory, ["Uninstrumented.dll"]);
        var monitor = new UninstrumentedAssemblyMonitor();

        monitor.CheckAssemblyPath(Path.Combine(_directory, "Instrumented.dll")).Should().BeFalse();
        monitor.HasLoadedUninstrumentedAssembly.Should().BeFalse();

        monitor.CheckAssemblyPath(Path.Combine(_directory, "Uninstrumented.dll")).Should().BeTrue();
        monitor.HasLoadedUninstrumentedAssembly.Should().BeTrue();
    }

    [Fact]
    public void AssemblyOfAFolderWithoutMarkerIsNotDetected()
    {
        var monitor = new UninstrumentedAssemblyMonitor();

        monitor.CheckAssemblyPath(Path.Combine(_directory, "Any.dll")).Should().BeFalse();
        monitor.HasLoadedUninstrumentedAssembly.Should().BeFalse();
    }

    /// <summary>
    /// Verifies that a marker the collector didn't complete, because it stopped while rewriting the folder, makes every
    /// assembly of the folder count as uninstrumented.
    /// </summary>
    [Fact]
    public void AssemblyOfAFolderWhoseRewriteDidNotFinishIsDetected()
    {
        CoverageRewriteMarker.WriteStarted(_directory);
        var monitor = new UninstrumentedAssemblyMonitor();

        monitor.CheckAssemblyPath(Path.Combine(_directory, "Any.dll")).Should().BeTrue();
        monitor.HasLoadedUninstrumentedAssembly.Should().BeTrue();
    }

    [Fact]
    public void AssemblyOfAFolderWithAnUnreadableMarkerIsDetected()
    {
        File.WriteAllText(Path.Combine(_directory, CoverageRewriteMarker.FileName), "{ not json");
        var monitor = new UninstrumentedAssemblyMonitor();

        monitor.CheckAssemblyPath(Path.Combine(_directory, "Any.dll")).Should().BeTrue();
    }

    /// <summary>
    /// Verifies that the monitor checks the assemblies the process loaded before it started.
    /// </summary>
    [Fact]
    public void AssemblyLoadedBeforeTheMonitorStartsIsDetected()
    {
        // The process monitor may be running; starting it here, while the folder has no marker, keeps it from detecting the
        // assembly this test loads and affecting other tests.
        UninstrumentedAssemblyMonitor.Instance.EnsureStarted();
        var assemblyPath = CompileAssembly(_directory);
        Assembly.LoadFrom(assemblyPath);
        CoverageRewriteMarker.WriteCompleted(_directory, [Path.GetFileName(assemblyPath)]);
        var monitor = new UninstrumentedAssemblyMonitor();

        monitor.EnsureStarted();

        monitor.HasLoadedUninstrumentedAssembly.Should().BeTrue();
    }

    /// <summary>
    /// Verifies that the monitor checks the assemblies the process loads after it started.
    /// </summary>
    [Fact]
    public void AssemblyLoadedAfterTheMonitorStartsIsDetected()
    {
        // The process monitor may be running; caching that this folder has no marker keeps it from detecting the assembly
        // this test loads and affecting other tests.
        UninstrumentedAssemblyMonitor.Instance.CheckAssemblyPath(Path.Combine(_directory, "Any.dll")).Should().BeFalse();
        var assemblyPath = CompileAssembly(_directory);
        CoverageRewriteMarker.WriteCompleted(_directory, [Path.GetFileName(assemblyPath)]);
        var monitor = new UninstrumentedAssemblyMonitor();
        monitor.EnsureStarted();
        monitor.HasLoadedUninstrumentedAssembly.Should().BeFalse();

        Assembly.LoadFrom(assemblyPath);

        monitor.HasLoadedUninstrumentedAssembly.Should().BeTrue();
    }

    /// <summary>
    /// Verifies that a caller that starts the monitor while another one is still checking the loaded assemblies waits for that
    /// check, so it can't use a coverage handler before an uninstrumented assembly that was already loaded is detected.
    /// </summary>
    [Fact]
    public async Task ConcurrentStartWaitsForTheCheckOfTheLoadedAssemblies()
    {
        // The process monitor may be running; caching that this folder has no marker keeps it from detecting the assembly
        // this test loads and affecting other tests.
        UninstrumentedAssemblyMonitor.Instance.CheckAssemblyPath(Path.Combine(_directory, "Any.dll")).Should().BeFalse();
        var assembly = Assembly.LoadFrom(CompileAssembly(_directory));
        CoverageRewriteMarker.WriteCompleted(_directory, [Path.GetFileName(assembly.Location)]);
        using var checkStarted = new ManualResetEventSlim();
        using var releaseCheck = new ManualResetEventSlim();
        var monitor = new UninstrumentedAssemblyMonitor(() =>
        {
            checkStarted.Set();
            releaseCheck.Wait();
            return new[] { assembly };
        });

        var first = Task.Run(monitor.EnsureStarted);
        checkStarted.Wait(TimeSpan.FromSeconds(30)).Should().BeTrue();
        var second = Task.Run(() =>
        {
            monitor.EnsureStarted();
            return monitor.HasLoadedUninstrumentedAssembly;
        });

        // Give the second caller time to start while the first one is still checking.
        await Task.WhenAny(second, Task.Delay(TimeSpan.FromMilliseconds(500)));
        releaseCheck.Set();
        await first;

        (await second).Should().BeTrue();
    }

    /// <summary>
    /// Verifies that code base paths keep characters that a URI would read as a fragment or an escape, because .NET Framework
    /// doesn't escape <see cref="Assembly.CodeBase"/>.
    /// </summary>
    [Theory]
    [InlineData("file:///C:/src/My.C#.Tests/bin/Debug/Tests.dll", "C:/src/My.C#.Tests/bin/Debug/Tests.dll")]
    [InlineData("file:///C:/src/100%25/Tests.dll", "C:/src/100%25/Tests.dll")]
    [InlineData("FILE:///C:/src/Tests.dll", "C:/src/Tests.dll")]
    [InlineData("file://server/share/Tests.dll", "//server/share/Tests.dll")]
    [InlineData("file:///home/user/Tests.dll", "/home/user/Tests.dll")]
    [InlineData("https://example.com/Tests.dll", null)]
    [InlineData(null, null)]
    public void CodeBaseIsReadAsAFilePath(string codeBase, string expectedPath)
    {
        UninstrumentedAssemblyMonitor.GetPathFromCodeBase(codeBase).Should().Be(expectedPath);
    }

    private static string CompileAssembly(string directory)
    {
        var assemblyName = $"Uninstrumented_{Guid.NewGuid():N}";
        var compilation = CSharpCompilation.Create(
            assemblyName,
            syntaxTrees: [CSharpSyntaxTree.ParseText("public class Uninstrumented { }")],
            references: [MetadataReference.CreateFromFile(typeof(object).Assembly.Location)],
            options: new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary));
        var assemblyPath = Path.Combine(directory, assemblyName + ".dll");
        var result = compilation.Emit(assemblyPath);
        result.Success.Should().BeTrue(string.Join(Environment.NewLine, result.Diagnostics.Where(x => x.Severity == DiagnosticSeverity.Error)));
        return assemblyPath;
    }
}
