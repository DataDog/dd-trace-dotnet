// <copyright file="TestEvidenceTests.cs" company="Datadog">
// Unless explicitly stated otherwise all files in this repository are licensed under the Apache 2 License.
// This product includes software developed at Datadog (https://www.datadoghq.com/). Copyright 2017 Datadog, Inc.
// </copyright>

using System;
using System.IO;
using FluentAssertions;
using Xunit;

namespace SupportedVersions.Tests;

public class TestEvidenceTests : IDisposable
{
    private readonly DirectoryInfo _directory = Directory.CreateTempSubdirectory();

    [Fact]
    public void IgnoresTestsExcludedByFrameworkSymbolsOrCiTraits()
    {
        var allVersions = new CiTestJob("linux", "(Category=Database)&(SkipInCI!=True)", [TargetFramework.NET8_0, TargetFramework.NET9_0], IsWindows: false, AllPackageVersions: true);
        var defaults = new CiTestJob("windows", "(Category=Database)&(SkipInCI!=True)", [TargetFramework.NET9_0], IsWindows: true, AllPackageVersions: false);

        var evidence = Load(
            """
            [Trait("Category", "database")]
            class DatabaseTests
            {
            #if NET9_0_OR_GREATER && !DEFAULT_SAMPLES
                [Theory]
                [MemberData(nameof(PackageVersions.Database))]
                public void TestsCurrentVersion(string version) { }
            #endif

                [Theory]
                [Trait("SkipInCI", "true")]
                [MemberData(nameof(PackageVersions.SkippedDatabase))]
                public void SkippedTest(string version) { }
            }

            [Trait("Category", "Other")]
            class OtherTests
            {
                [Theory]
                [MemberData(nameof(PackageVersions.Other))]
                public void Test(string version) { }
            }
            """,
            allVersions,
            defaults);

        var expectedRun = new TestRun(allVersions, "net9.0");
        evidence.GetMatrixRuns("Database").Should().Equal(expectedRun);
        evidence.GetClassRuns("DatabaseTests").Should().Equal(expectedRun);
        evidence.GetMatrixRuns("SkippedDatabase").Should().BeEmpty();
        evidence.GetMatrixRuns("Other").Should().BeEmpty();
        evidence.GetClassRuns("OtherTests").Should().BeEmpty();
    }

    [Fact]
    public void ResolvesInheritedTraitsAndIndirectMemberData()
    {
        var database = new CiTestJob("database", "(Category=Database)", [TargetFramework.NET8_0], IsWindows: false, AllPackageVersions: true);
        var normal = new CiTestJob("normal", "(Category!=Database)", [TargetFramework.NET8_0], IsWindows: false, AllPackageVersions: true);

        var evidence = Load(
            """
            [Trait("Category", "Database")]
            abstract class DatabaseTestBase : TestHelper
            {
                protected DatabaseTestBase() : base("DatabaseSample") { }

                [Theory]
                [MemberData(nameof(DatabaseRows.Rows), MemberType = typeof(DatabaseRows))]
                public void Test(string version) { }
            }

            class DatabaseTests : DatabaseTestBase { }

            static class DatabaseRows
            {
                public static object Rows => Versions;
                private static object Versions => PackageVersions.Database;
                public static object UnusedRows => PackageVersions.Unused;
            }
            """,
            database,
            normal);

        var expectedRun = new TestRun(database, "net8.0");
        evidence.GetMatrixRuns("Database").Should().Equal(expectedRun);
        evidence.GetClassRuns("DatabaseTestBase").Should().Equal(expectedRun);
        evidence.GetClassRuns("DatabaseTests").Should().Equal(expectedRun);
        evidence.GetMatrixRuns("Unused").Should().BeEmpty();
        evidence.GetSampleProject("DatabaseTests", name => name == "Samples.DatabaseSample").Should().Be("Samples.DatabaseSample");
    }

    public void Dispose() => _directory.Delete(recursive: true);

    private TestEvidence Load(string source, params CiTestJob[] jobs)
    {
        File.WriteAllText(Path.Combine(_directory.FullName, "FixtureTests.cs"), source);
        return TestEvidence.Load(_directory.FullName, jobs);
    }
}
