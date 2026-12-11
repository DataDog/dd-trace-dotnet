// <copyright file="LibraryLocationHelperTests.cs" company="Datadog">
// Unless explicitly stated otherwise all files in this repository are licensed under the Apache 2 License.
// This product includes software developed at Datadog (https://www.datadoghq.com/). Copyright 2017 Datadog, Inc.
// </copyright>

using System.IO;
using Datadog.Trace.AppSec.Waf.Initialization;
using FluentAssertions;
using Xunit;

namespace Datadog.Trace.Security.Unit.Tests
{
    public class LibraryLocationHelperTests
    {
        private static readonly string Folder = Path.Combine(Path.GetTempPath(), "datadog", "win-x64");
        private static readonly string FilePath = Path.Combine(Folder, "Datadog.Trace.ClrProfiler.Native.dll");

        // Path.GetDirectoryName only validates path characters on .NET Framework
        private static readonly string InvalidFilePath = Path.GetTempPath() + "dat|adog" + Path.DirectorySeparatorChar + "Datadog<>.dll";

        [Theory]
        [InlineData(null)]
        [InlineData("")]
        [InlineData("   ")]
        [InlineData("\"\"")]
        [InlineData("file.dll")]
        public void TryGetDirectoryName_WhenNoDirectory_ReturnsFalse(string filePath)
        {
            LibraryLocationHelper.TryGetDirectoryName(filePath, out var directory).Should().BeFalse();
            directory.Should().BeNullOrEmpty();
        }

        [Theory]
        [InlineData("{0}")]
        [InlineData("\"{0}\"")]
        [InlineData("  \"{0}\"  ")]
        [InlineData(" {0} ")]
        public void TryGetDirectoryName_TrimsQuotesAndWhitespace(string format)
        {
            LibraryLocationHelper.TryGetDirectoryName(string.Format(format, FilePath), out var directory).Should().BeTrue();
            directory.Should().Be(Folder);
        }

        [Fact]
        public void TryGetDirectoryName_WithInvalidPathChars_DoesNotThrow()
        {
            var result = LibraryLocationHelper.TryGetDirectoryName(InvalidFilePath, out _);
#if NETFRAMEWORK
            result.Should().BeFalse();
#else
            result.Should().BeTrue();
#endif
        }

        [Fact]
        public void GetDatadogNativeFolders_WithInvalidNativeEnginePath_DoesNotThrow()
        {
            var fwk = FrameworkDescription.Instance;
            var paths = LibraryLocationHelper.GetDatadogNativeFolders(null, InvalidFilePath, fwk, LibraryLocationHelper.GetRuntimeIds(fwk));
            paths.Should().NotBeEmpty();
        }

        [Fact]
        public void GetProfilerFolder_PrefersArchAgnosticPath()
        {
            LibraryLocationHelper.GetProfilerFolder(FilePath, Path.Combine(Path.GetTempPath(), "other", "profiler.dll")).Should().Be(Folder);
        }

        [Theory]
        [InlineData(null)]
        [InlineData("   ")]
        [InlineData("\"\"")]
        public void GetProfilerFolder_FallsBackToArchSpecificPath(string archAgnosticPath)
        {
            LibraryLocationHelper.GetProfilerFolder(archAgnosticPath, "\"" + FilePath + "\"").Should().Be(Folder);
        }

#if NETFRAMEWORK
        [Fact]
        public void GetProfilerFolder_WithInvalidArchAgnosticPath_FallsBackToArchSpecificPath()
        {
            LibraryLocationHelper.GetProfilerFolder(InvalidFilePath, FilePath).Should().Be(Folder);
        }

        [Fact]
        public void GetProfilerFolder_WithOnlyInvalidPaths_ReturnsNull()
        {
            LibraryLocationHelper.GetProfilerFolder(InvalidFilePath, InvalidFilePath).Should().BeNull();
        }
#endif

        [Fact]
        public void GetProfilerFolder_WhenNothingSet_ReturnsNull()
        {
            LibraryLocationHelper.GetProfilerFolder(null, null).Should().BeNull();
        }
    }
}
