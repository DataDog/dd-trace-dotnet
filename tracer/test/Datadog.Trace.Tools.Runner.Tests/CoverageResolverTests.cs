// <copyright file="CoverageResolverTests.cs" company="Datadog">
// Unless explicitly stated otherwise all files in this repository are licensed under the Apache 2 License.
// This product includes software developed at Datadog (https://www.datadoghq.com/). Copyright 2017 Datadog, Inc.
// </copyright>

using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Reflection.PortableExecutable;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using System.Threading;
using Datadog.Trace.Coverage.Collector;
using Datadog.Trace.TestHelpers;
using FluentAssertions;
using Mono.Cecil;
using Mono.Cecil.Cil;
using Xunit;

namespace Datadog.Trace.Tools.Runner.Tests;

public class CoverageResolverTests
{
    private static readonly TimeSpan LockAcquisitionTimeout = TimeSpan.FromSeconds(30);
    private static readonly TimeSpan ExpectedContentionTimeout = TimeSpan.FromMilliseconds(200);

    private static AssemblyNameReference ProbedAssemblyName => new("Probed.Assembly", new Version(1, 0, 0, 0));

    /// <summary>
    /// Verifies that sibling assembly resolution still finds assemblies in the target output directory.
    /// </summary>
    [Fact]
    public void ResolveCopiedSiblingAssemblySucceeds()
    {
        using var directory = TemporaryDirectory.Create();
        var dependencyPath = CopyCoverageFixture(directory.Path);
        using var resolver = CreateResolver(directory.Path);
        var assemblyName = AssemblyNameReference.Parse(AssemblyName.GetAssemblyName(dependencyPath).FullName);

        var assembly = resolver.Resolve(assemblyName);

        assembly.Name.Name.Should().Be("CoverageRewriterAssembly");
    }

    /// <summary>
    /// Verifies that repeated resolutions reuse the same owned Cecil assembly instead of opening the DLL again.
    /// </summary>
    [Fact]
    public void ResolveCopiedSiblingAssemblyUsesCache()
    {
        using var directory = TemporaryDirectory.Create();
        var dependencyPath = CopyCoverageFixture(directory.Path);
        using var resolver = CreateResolver(directory.Path);
        var assemblyName = AssemblyNameReference.Parse(AssemblyName.GetAssemblyName(dependencyPath).FullName);

        var first = resolver.Resolve(assemblyName);
        var second = resolver.Resolve(assemblyName);

        second.Should().BeSameAs(first);
    }

    /// <summary>
    /// Verifies that dependencies supplied by a declared shared framework can be resolved outside the test output directory.
    /// </summary>
    [Fact]
    public void ResolveAssemblyFromDeclaredSharedFrameworkSucceeds()
    {
        using var directory = TemporaryDirectory.Create();
        var outputDirectory = Path.Combine(directory.Path, "output");
        var sharedFrameworkRoot = Path.Combine(directory.Path, "shared");
        var stableFrameworkDirectory = Path.Combine(sharedFrameworkRoot, "Microsoft.AspNetCore.App", "10.0.8");
        Directory.CreateDirectory(outputDirectory);
        Directory.CreateDirectory(stableFrameworkDirectory);
        var dependencyPath = CreateAssembly(stableFrameworkDirectory, "SharedFrameworkDependency", new Version(10, 0, 0, 0));
        const string RuntimeConfig = """
                                     {
                                       "runtimeOptions": {
                                         "frameworks": [
                                           { "name": "Microsoft.NETCore.App", "version": "10.0.0" },
                                           { "name": "Microsoft.AspNetCore.App", "version": "10.0.0" }
                                         ]
                                       }
                                     }
                                     """;
        var runtimeConfigPath = Path.Combine(outputDirectory, "Repro.Tests.runtimeconfig.json");
        File.WriteAllText(Path.Combine(outputDirectory, "Malformed.runtimeconfig.json"), "{");
        File.WriteAllText(runtimeConfigPath, RuntimeConfig);
        var targetPath = Path.Combine(outputDirectory, "Repro.Library.dll");
        var assemblyName = new AssemblyNameReference("SharedFrameworkDependency", new Version(10, 0, 0, 0));

        using (var resolver = new CoverageAssemblyResolver(new ConsoleCollectorLogger(), targetPath, sharedFrameworkRoot))
        {
            var assembly = resolver.Resolve(assemblyName);
            assembly.MainModule.FileName.Should().Be(dependencyPath);
        }

        if (EnvironmentTools.IsWindows())
        {
            AssertCanOpenExclusively(dependencyPath);
        }

        File.Delete(runtimeConfigPath);
        using var cachedResolver = new CoverageAssemblyResolver(new ConsoleCollectorLogger(), targetPath, sharedFrameworkRoot);
        cachedResolver.Resolve(assemblyName).MainModule.FileName.Should().Be(dependencyPath);
    }

    /// <summary>
    /// Verifies that the resolver follows the shared framework selected for the current test process.
    /// </summary>
    [SkippableFact]
    public void ResolveAssemblyFromCurrentSharedFrameworkSucceeds()
    {
        var coreLibraryPath = typeof(object).Assembly.Location;
        Skip.IfNot(
            string.Equals(Path.GetFileName(coreLibraryPath), "System.Private.CoreLib.dll", StringComparison.OrdinalIgnoreCase),
            "The current test process does not use a .NET shared framework.");
        var targetPath = typeof(CoverageResolverTests).Assembly.Location;
        using var resolver = new CoverageAssemblyResolver(new ConsoleCollectorLogger(), targetPath);
        var assemblyName = AssemblyNameReference.Parse(typeof(object).Assembly.FullName);

        var assembly = resolver.Resolve(assemblyName);

        Path.GetFullPath(assembly.MainModule.FileName).Should().Be(Path.GetFullPath(coreLibraryPath));
    }

    /// <summary>
    /// Verifies that shared frameworks can be found when the collector itself is hosted by .NET Framework.
    /// </summary>
    [Fact]
    public void SharedFrameworkRootsUseDotnetRootOutsideCoreClr()
    {
        using var directory = TemporaryDirectory.Create();
        var dotnetRoot = Path.Combine(directory.Path, "dotnet");
        var sharedFrameworkRoot = Path.Combine(dotnetRoot, "shared");
        Directory.CreateDirectory(sharedFrameworkRoot);

        var roots = SharedFrameworkLocator.GetSharedFrameworkRoots(
            Path.Combine(directory.Path, "mscorlib.dll"),
            name => name == "DOTNET_ROOT" ? dotnetRoot : null);

        roots.Should().Equal(sharedFrameworkRoot);
    }

    /// <summary>
    /// Verifies that an explicitly configured target runtime is searched before the collector runtime.
    /// </summary>
    [Theory]
    [InlineData("DOTNET_HOST_PATH")]
    [InlineData("DOTNET_ROOT")]
    public void SharedFrameworkRootsPreferConfiguredTargetRuntime(string variableName)
    {
        using var directory = TemporaryDirectory.Create();
        var targetDotnetRoot = Path.Combine(directory.Path, "target-dotnet");
        var targetSharedFrameworkRoot = Path.Combine(targetDotnetRoot, "shared");
        var collectorSharedFrameworkRoot = Path.Combine(directory.Path, "collector-dotnet", "shared");
        var coreLibraryPath = Path.Combine(collectorSharedFrameworkRoot, "Microsoft.NETCore.App", "10.0.0", "System.Private.CoreLib.dll");
        Directory.CreateDirectory(targetSharedFrameworkRoot);
        Directory.CreateDirectory(collectorSharedFrameworkRoot);
        var configuredPath = variableName == "DOTNET_HOST_PATH" ? Path.Combine(targetDotnetRoot, "dotnet") : targetDotnetRoot;

        var roots = SharedFrameworkLocator.GetSharedFrameworkRoots(
            coreLibraryPath,
            name => name == variableName ? configuredPath : null);

        roots.Should().Equal(targetSharedFrameworkRoot, collectorSharedFrameworkRoot);
    }

    /// <summary>
    /// Verifies stable and explicit prerelease roll-forward framework selection.
    /// </summary>
    [Theory]
    [InlineData(false, "10.0.8")]
    [InlineData(true, "10.0.10-servicing.1")]
    public void SharedFrameworkDiscoveryHonorsPrereleaseRollForward(bool rollForwardToPrerelease, string expectedVersion)
    {
        using var directory = TemporaryDirectory.Create();
        var outputDirectory = Path.Combine(directory.Path, "output");
        var sharedFrameworkRoot = Path.Combine(directory.Path, "shared");
        var stableFrameworkDirectory = Path.Combine(sharedFrameworkRoot, "Microsoft.AspNetCore.App", "10.0.8");
        var prereleaseFrameworkDirectory = Path.Combine(sharedFrameworkRoot, "Microsoft.AspNetCore.App", "10.0.10-servicing.1");
        Directory.CreateDirectory(outputDirectory);
        Directory.CreateDirectory(stableFrameworkDirectory);
        Directory.CreateDirectory(prereleaseFrameworkDirectory);
        File.WriteAllText(Path.Combine(outputDirectory, "Repro.Tests.runtimeconfig.json"), CreateRuntimeConfig("framework", "Microsoft.AspNetCore.App", "10.0.0"));

        var directories = SharedFrameworkLocator.DiscoverDirectories(
            outputDirectory,
            [sharedFrameworkRoot],
            rollForwardToPrerelease);

        directories.Should().Equal(Path.Combine(sharedFrameworkRoot, "Microsoft.AspNetCore.App", expectedVersion));
    }

    /// <summary>
    /// Verifies all runtimeconfig framework declaration shapes used by the host.
    /// </summary>
    [Theory]
    [InlineData("framework")]
    [InlineData("includedFrameworks")]
    public void ResolveAssemblySupportsRuntimeConfigFrameworkShape(string propertyName)
    {
        using var directory = TemporaryDirectory.Create();
        var outputDirectory = Path.Combine(directory.Path, "output");
        var sharedFrameworkRoot = Path.Combine(directory.Path, "shared");
        var frameworkDirectory = Path.Combine(sharedFrameworkRoot, "Microsoft.AspNetCore.App", "10.0.8");
        Directory.CreateDirectory(outputDirectory);
        Directory.CreateDirectory(frameworkDirectory);
        _ = CreateAssembly(frameworkDirectory, "SharedFrameworkDependency", new Version(10, 0, 0, 0));
        File.WriteAllText(Path.Combine(outputDirectory, "Repro.Tests.runtimeconfig.json"), CreateRuntimeConfig(propertyName, "Microsoft.AspNetCore.App", "10.0.0"));
        var targetPath = Path.Combine(outputDirectory, "Repro.Library.dll");
        using var resolver = new CoverageAssemblyResolver(new ConsoleCollectorLogger(), targetPath, sharedFrameworkRoot);

        var assembly = resolver.Resolve(new AssemblyNameReference("SharedFrameworkDependency", new Version(10, 0, 0, 0)));

        assembly.Name.Version.Should().Be(new Version(10, 0, 0, 0));
    }

    /// <summary>
    /// Verifies that a candidate from one runtimeconfig cannot satisfy a different requested assembly identity.
    /// </summary>
    [Fact]
    public void ResolveAssemblySkipsSharedFrameworkCandidateWithDifferentIdentity()
    {
        using var directory = TemporaryDirectory.Create();
        var outputDirectory = Path.Combine(directory.Path, "output");
        var sharedFrameworkRoot = Path.Combine(directory.Path, "shared");
        var net8FrameworkDirectory = Path.Combine(sharedFrameworkRoot, "Microsoft.AspNetCore.App", "8.0.10");
        var net9FrameworkDirectory = Path.Combine(sharedFrameworkRoot, "Microsoft.AspNetCore.App", "9.0.10");
        Directory.CreateDirectory(outputDirectory);
        Directory.CreateDirectory(net8FrameworkDirectory);
        Directory.CreateDirectory(net9FrameworkDirectory);
        _ = CreateAssembly(net8FrameworkDirectory, "SharedFrameworkDependency", new Version(8, 0, 0, 0));
        _ = CreateAssembly(net9FrameworkDirectory, "SharedFrameworkDependency", new Version(9, 0, 0, 0));
        File.WriteAllText(Path.Combine(outputDirectory, "A.runtimeconfig.json"), CreateRuntimeConfig("framework", "Microsoft.AspNetCore.App", "8.0.0"));
        File.WriteAllText(Path.Combine(outputDirectory, "B.runtimeconfig.json"), CreateRuntimeConfig("framework", "Microsoft.AspNetCore.App", "9.0.0"));
        var targetPath = Path.Combine(outputDirectory, "Repro.Library.dll");
        using var resolver = new CoverageAssemblyResolver(new ConsoleCollectorLogger(), targetPath, sharedFrameworkRoot);

        var assembly = resolver.Resolve(new AssemblyNameReference("SharedFrameworkDependency", new Version(9, 0, 0, 0)));

        assembly.Name.Version.Should().Be(new Version(9, 0, 0, 0));
    }

    /// <summary>
    /// Verifies that installed frameworks are not probed unless a runtimeconfig declares them.
    /// </summary>
    [Fact]
    public void ResolveAssemblyDoesNotProbeUndeclaredSharedFramework()
    {
        using var directory = TemporaryDirectory.Create();
        var outputDirectory = Path.Combine(directory.Path, "output");
        var sharedFrameworkRoot = Path.Combine(directory.Path, "shared");
        var frameworkDirectory = Path.Combine(sharedFrameworkRoot, "Microsoft.AspNetCore.App", "10.0.8");
        Directory.CreateDirectory(outputDirectory);
        Directory.CreateDirectory(frameworkDirectory);
        _ = CreateAssembly(frameworkDirectory, "SharedFrameworkDependency", new Version(10, 0, 8, 0));
        File.WriteAllText(Path.Combine(outputDirectory, "Repro.Tests.runtimeconfig.json"), CreateRuntimeConfig("framework", "Microsoft.NETCore.App", "10.0.0"));
        var targetPath = Path.Combine(outputDirectory, "Repro.Library.dll");
        using var resolver = new CoverageAssemblyResolver(new ConsoleCollectorLogger(), targetPath, sharedFrameworkRoot);

        var action = () => resolver.Resolve(new AssemblyNameReference("SharedFrameworkDependency", new Version(10, 0, 0, 0)));

        action.Should().Throw<AssemblyResolutionException>();
    }

    /// <summary>
    /// Verifies that an older prerelease framework is not considered compatible with a newer requested prerelease.
    /// </summary>
    [Fact]
    public void ResolveAssemblyDoesNotRollBackToOlderPrereleaseFramework()
    {
        using var directory = TemporaryDirectory.Create();
        var outputDirectory = Path.Combine(directory.Path, "output");
        var sharedFrameworkRoot = Path.Combine(directory.Path, "shared");
        var frameworkDirectory = Path.Combine(sharedFrameworkRoot, "Microsoft.AspNetCore.App", "11.0.0-preview.6");
        Directory.CreateDirectory(outputDirectory);
        Directory.CreateDirectory(frameworkDirectory);
        _ = CreateAssembly(frameworkDirectory, "SharedFrameworkDependency", new Version(11, 0, 0, 6));
        File.WriteAllText(Path.Combine(outputDirectory, "Repro.Tests.runtimeconfig.json"), CreateRuntimeConfig("framework", "Microsoft.AspNetCore.App", "11.0.0-preview.8"));
        var targetPath = Path.Combine(outputDirectory, "Repro.Library.dll");
        using var resolver = new CoverageAssemblyResolver(new ConsoleCollectorLogger(), targetPath, sharedFrameworkRoot);

        var action = () => resolver.Resolve(new AssemblyNameReference("SharedFrameworkDependency", new Version(11, 0, 0, 0)));

        action.Should().Throw<AssemblyResolutionException>();
    }

    /// <summary>
    /// Verifies that a rewrite resolves an enum from a package asset that a deps.json declares but the output directory doesn't contain.
    /// </summary>
    [Fact]
    public void WriteTargetAssemblyResolvesEnumFromDeclaredPackageAsset()
    {
        using var directory = TemporaryDirectory.Create();
        var outputDirectory = Path.Combine(directory.Path, "output");
        var packagesRoot = Path.Combine(directory.Path, "packages");
        var packageAssemblyDirectory = Path.Combine(packagesRoot, "package.enums", "1.2.3", "lib", "net6.0");
        Directory.CreateDirectory(outputDirectory);
        Directory.CreateDirectory(packageAssemblyDirectory);
        var enumAssembly = CreateEnumAssembly(packageAssemblyDirectory, "Package.Enums", new Version(1, 0, 0, 0));
        File.WriteAllText(Path.Combine(outputDirectory, "Repro.Tests.deps.json"), CreateDepsJson("Package.Enums", "1.2.3", "lib/net6.0/Package.Enums.dll"));
        File.WriteAllText(Path.Combine(outputDirectory, "Repro.Tests.runtimeconfig.dev.json"), CreateRuntimeConfigWithProbingPaths(packagesRoot));
        var assemblyPath = CopyCoverageFixture(outputDirectory);
        using var resolver = CreateResolver(outputDirectory);
        using var assembly = AssemblyProcessor.ReadTargetAssembly(assemblyPath, resolver);
        AddOptionalParameterWithEnumDefault(assembly.MainModule, enumAssembly, "MethodWithPackageEnumDefault");

        AssemblyProcessor.WriteTargetAssembly(assembly, assemblyPath, strongNameKeyBlob: null, writePortablePdb: true);

        using var rewrittenAssembly = AssemblyDefinition.ReadAssembly(assemblyPath);
        var method = rewrittenAssembly.MainModule.GetTypes().SelectMany(type => type.Methods).Single(method => method.Name == "MethodWithPackageEnumDefault");
        method.Parameters.Single().Constant.Should().Be(0);
    }

    [Theory]
    [CombinatorialData]
    public void ResolvePackageAssemblyPrefersExactIdentityWhenVersionsCoexist(bool includeFirstVersion)
    {
        using var directory = TemporaryDirectory.Create();
        const string Name = "Package.Enums";
        string[] probingRoots = [directory.Path, Path.Combine(directory.Path, "mirror")];
        for (var version = includeFirstVersion ? 1 : 2; version <= 2; version++)
        {
            var packageVersion = $"{version}.0.0";
            foreach (var root in probingRoots)
            {
                var packageDirectory = Directory.CreateDirectory(Path.Combine(root, "package.enums", packageVersion));
                CreateAssembly(packageDirectory.FullName, Name, new Version(version, 0, 0, 0));
            }

            File.WriteAllText(Path.Combine(directory.Path, $"{version}.deps.json"), CreateDepsJson(Name, packageVersion, Name + ".dll"));
        }

        File.WriteAllText(Path.Combine(directory.Path, "Tests.runtimeconfig.dev.json"), CreateRuntimeConfigWithProbingPaths(probingRoots));
        using var resolver = CreateResolver(directory.Path);
        var first = new AssemblyNameReference(Name, new Version(1, 0, 0, 0));
        var second = new AssemblyNameReference(Name, new Version(2, 0, 0, 0));

        resolver.Resolve(second).Name.FullName.Should().Be(second.FullName);
        resolver.Resolve(first).Name.FullName.Should().Be(includeFirstVersion ? first.FullName : second.FullName);

        if (includeFirstVersion)
        {
            var missing = new AssemblyNameReference(Name, new Version(3, 0, 0, 0));
            var resolveMissing = () => resolver.Resolve(missing);
            resolveMissing.Should().Throw<AssemblyResolutionException>();
        }
    }

    [Theory]
    [InlineData(true, true, "platform")]
    [InlineData(false, true, "any")]
    [InlineData(false, false, "portable")]
    public void ResolvePackageAssemblySelectsCompatibleManagedGroup(bool includePlatform, bool includeAny, string expectedGroup)
    {
        using var directory = TemporaryDirectory.Create();
        const string Name = "Rid.Assembly";
        var platform = RuntimeInformation.IsOSPlatform(OSPlatform.Windows) ? "win" :
                       RuntimeInformation.IsOSPlatform(OSPlatform.OSX) ? "osx" : "linux";
        var rid = $"{platform}-{RuntimeInformation.ProcessArchitecture.ToString().ToLowerInvariant()}";
        var platformRid = includePlatform ? rid : "other-os";
        var fallbackRid = includeAny ? "any" : "other-os";
        var portableAssets = includePlatform ? string.Empty : """
            "runtime": { "portable/Rid.Assembly.dll": {} },
            """;

        string[] groups = ["portable", "native", "any", "platform"];
        foreach (var group in groups)
        {
            var folder = Directory.CreateDirectory(Path.Combine(directory.Path, "rid.assembly", "1.0", group));
            CreateAssembly(folder.FullName, Name, new Version(1, 0, 0, 0));
        }

        var deps = $$"""
            {
              "runtimeTarget": { "name": "net8.0" },
              "targets": { "net8.0": { "Rid.Assembly/1.0": {
                {{portableAssets}}
                "runtimeTargets": {
                  "native/Rid.Assembly.dll": { "rid": "{{rid}}", "assetType": "native" },
                  "any/Rid.Assembly.dll": { "rid": "{{fallbackRid}}", "assetType": "runtime" },
                  "platform/Rid.Assembly.dll": { "rid": "{{platformRid}}", "assetType": "runtime" }
                }
              } } },
              "libraries": { "Rid.Assembly/1.0": { "type": "package" } }
            }
            """;
        File.WriteAllText(Path.Combine(directory.Path, "Tests.deps.json"), deps);
        File.WriteAllText(Path.Combine(directory.Path, "Tests.runtimeconfig.dev.json"), CreateRuntimeConfigWithProbingPaths(directory.Path));
        using var resolver = CreateResolver(directory.Path);

        var assembly = resolver.Resolve(new AssemblyNameReference(Name, new Version(1, 0, 0, 0)));

        assembly.MainModule.FileName.Should().Be(Path.Combine(directory.Path, "rid.assembly", "1.0", expectedGroup, Name + ".dll"));
    }

    [Theory]
    [InlineData("missing")]
    [InlineData("directory")]
    public void ResolvePackageAssemblySkipsCandidateThatIsNotAFile(string firstCandidate)
    {
        using var directory = TemporaryDirectory.Create();
        string[] roots = [Path.Combine(directory.Path, "first"), Path.Combine(directory.Path, "second")];
        var firstPath = CreateProbedPackageAssembly(roots[0]);
        var secondPath = CreateProbedPackageAssembly(roots[1]);
        File.Delete(firstPath);
        if (firstCandidate == "directory")
        {
            Directory.CreateDirectory(firstPath);
        }

        WriteProbedPackageManifests(directory.Path, roots);
        using var resolver = CreateResolver(directory.Path);

        var assembly = resolver.Resolve(ProbedAssemblyName);

        assembly.MainModule.FileName.Should().Be(secondPath);
    }

#if NET7_0_OR_GREATER
    [SkippableFact]
    [UnsupportedOSPlatform("windows")]
    public void ResolvePackageAssemblySkipsUnreadableCandidate()
    {
        SkipOn.Platform(SkipOn.PlatformValue.Windows);

        using var directory = TemporaryDirectory.Create();
        string[] roots = [Path.Combine(directory.Path, "first"), Path.Combine(directory.Path, "second")];
        var firstPath = CreateProbedPackageAssembly(roots[0]);
        var secondPath = CreateProbedPackageAssembly(roots[1]);
        File.SetUnixFileMode(firstPath, UnixFileMode.None);
        Skip.If(CanOpenForRead(firstPath), "The current user can read files without read permission, for example as root.");
        WriteProbedPackageManifests(directory.Path, roots);
        using var resolver = CreateResolver(directory.Path);

        var assembly = resolver.Resolve(ProbedAssemblyName);

        assembly.MainModule.FileName.Should().Be(secondPath);
    }
#endif

#if NET6_0_OR_GREATER
    [SkippableFact]
    public void ResolvePackageAssemblyFollowsSymbolicLinkToPackageRoot()
    {
        using var directory = TemporaryDirectory.Create();
        var packageRoot = Path.Combine(directory.Path, "packages");
        var linkedRoot = Path.Combine(directory.Path, "linked-packages");
        CreateProbedPackageAssembly(packageRoot);
        try
        {
            Directory.CreateSymbolicLink(linkedRoot, packageRoot);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            throw new SkipException($"The current user can't create symbolic links: {ex.Message}");
        }

        WriteProbedPackageManifests(directory.Path, linkedRoot);
        using var resolver = CreateResolver(directory.Path);

        var assembly = resolver.Resolve(ProbedAssemblyName);

        assembly.MainModule.FileName.Should().Be(Path.Combine(linkedRoot, "probed.assembly", "1.0.0", "lib", "net8.0", "Probed.Assembly.dll"));
    }
#endif

    /// <summary>
    /// Verifies that package folders follow the host's runtimeconfig probing paths, then the NuGet global packages folder.
    /// </summary>
    [Theory]
    [CombinatorialData]
    public void PackageRootsUseRuntimeConfigProbingPathsBeforeNuGetGlobalPackages(bool nugetPackagesIsSet)
    {
        using var directory = TemporaryDirectory.Create();
        var outputDirectory = Path.Combine(directory.Path, "output");
        var probingPath = Path.Combine(directory.Path, "probing");
        var nugetPackages = Path.Combine(directory.Path, "nuget-packages");
        var userProfile = Path.Combine(directory.Path, "profile");
        var defaultNuGetPackages = Path.Combine(userProfile, ".nuget", "packages");
        string[] directories = [outputDirectory, probingPath, nugetPackages, defaultNuGetPackages];
        foreach (var path in directories)
        {
            Directory.CreateDirectory(path);
        }

        File.WriteAllText(Path.Combine(outputDirectory, "Repro.Tests.runtimeconfig.json"), CreateRuntimeConfigWithProbingPaths(probingPath));

        var roots = PackageAssemblyLocator.GetPackageRoots(outputDirectory, name => nugetPackagesIsSet && name == "NUGET_PACKAGES" ? nugetPackages : null, userProfile);

        roots.Should().Equal(probingPath, nugetPackagesIsSet ? nugetPackages : defaultNuGetPackages);
    }

    /// <summary>
    /// Verifies the Windows failure mode from issue 8592: resolved dependency handles are released.
    /// </summary>
    [SkippableFact]
    public void DisposingResolverReleasesCopiedSiblingAssembly()
    {
        using var directory = TemporaryDirectory.Create();
        var dependencyPath = CopyCoverageFixture(directory.Path);
        var resolver = CreateResolver(directory.Path);
        var assemblyName = AssemblyNameReference.Parse(AssemblyName.GetAssemblyName(dependencyPath).FullName);

        _ = resolver.Resolve(assemblyName);
        resolver.Dispose();

        AssertCanOpenExclusively(dependencyPath);
    }

    /// <summary>
    /// Verifies that changing the copied tracer location invalidates and releases the previous cached tracer assembly.
    /// </summary>
    [Fact]
    public void SetTracerAssemblyLocationInvalidatesCachedTracerAssembly()
    {
        using var directory = TemporaryDirectory.Create();
        var firstTracerPath = CopyTracerAssembly(directory.Path, "first");
        var secondTracerPath = CopyTracerAssembly(directory.Path, "second");
        using var resolver = CreateResolver(directory.Path);
        var tracerName = AssemblyNameReference.Parse(AssemblyName.GetAssemblyName(firstTracerPath).FullName);

        resolver.SetTracerAssemblyLocation(firstTracerPath);
        var first = resolver.Resolve(tracerName);
        resolver.SetTracerAssemblyLocation(secondTracerPath);
        var second = resolver.Resolve(tracerName);

        second.Should().NotBeSameAs(first);
        if (EnvironmentTools.IsWindows())
        {
            AssertCanOpenExclusively(firstTracerPath);
        }
    }

    /// <summary>
    /// Verifies that setting the same copied tracer location keeps the existing cached tracer assembly.
    /// </summary>
    [Fact]
    public void SetTracerAssemblyLocationKeepsCachedTracerAssemblyForSamePath()
    {
        using var directory = TemporaryDirectory.Create();
        var tracerPath = CopyTracerAssembly(directory.Path, "tracer");
        using var resolver = CreateResolver(directory.Path);
        var tracerName = AssemblyNameReference.Parse(AssemblyName.GetAssemblyName(tracerPath).FullName);

        resolver.SetTracerAssemblyLocation(tracerPath);
        var first = resolver.Resolve(tracerName);
        resolver.SetTracerAssemblyLocation(tracerPath);
        var second = resolver.Resolve(tracerName);

        second.Should().BeSameAs(first);
    }

    /// <summary>
    /// Verifies that an active target rewrite lock blocks dependency reads for the same path.
    /// </summary>
    [Fact]
    public void TargetWriteLockBlocksDependencyReadLockForSamePath()
    {
        using var directory = TemporaryDirectory.Create();
        var assemblyPath = CopyCoverageFixture(directory.Path);
        using var writeLock = CoverageAssemblyPathLock.EnterWrite(assemblyPath, LockAcquisitionTimeout);

        var exception = CaptureExceptionFromThread(() =>
        {
            using var readLock = CoverageAssemblyPathLock.EnterRead(assemblyPath, ExpectedContentionTimeout);
        });

        exception.Should().BeOfType<IOException>();
    }

    /// <summary>
    /// Verifies that resolver dependency reads wait behind an active rewrite for the same assembly path, and that the
    /// resolver doesn't log the timeout as an error, because CoverageFolderProcessor retries the target and reports the
    /// final failure.
    /// </summary>
    [Fact]
    public void ResolverCannotReadDependencyWhileTargetWriteLockIsHeld()
    {
        using var directory = TemporaryDirectory.Create();
        var dependencyPath = CopyCoverageFixture(directory.Path);
        var logger = new RecordingCollectorLogger();
        using var resolver = CreateResolver(directory.Path, logger);
        var assemblyName = AssemblyNameReference.Parse(AssemblyName.GetAssemblyName(dependencyPath).FullName);
        using var writeLock = CoverageAssemblyPathLock.EnterWrite(dependencyPath, LockAcquisitionTimeout);

        var exception = CaptureExceptionFromThread(() => resolver.Resolve(assemblyName));

        exception.Should().BeOfType<IOException>();
        logger.Errors.Should().BeEmpty();
        logger.DebugMessages.Should().Contain(message => message.Contains(assemblyName.FullName));
    }

    [Fact]
    public void ResolverWaitsForRewriteWhenDependencyIsBrieflyMissing()
    {
        using var directory = TemporaryDirectory.Create();
        var dependencyPath = CopyCoverageFixture(directory.Path);
        using var resolver = CreateResolver(directory.Path);
        var assemblyName = AssemblyNameReference.Parse(AssemblyName.GetAssemblyName(dependencyPath).FullName);
        using var writeLock = CoverageAssemblyPathLock.EnterWrite(dependencyPath, LockAcquisitionTimeout);

        // On Windows, File.Replace briefly removes the target name while the rewrite holds the path lock.
        File.Delete(dependencyPath);
        var exception = CaptureExceptionFromThread(() => resolver.Resolve(assemblyName));

        exception.Should().BeOfType<IOException>();
    }

    /// <summary>
    /// Verifies that target reads load the assembly into memory and release the path lock before processing continues.
    /// </summary>
    [Fact]
    public void ReadTargetAssemblyDoesNotHoldPathLockAfterRead()
    {
        using var directory = TemporaryDirectory.Create();
        var assemblyPath = CopyCoverageFixture(directory.Path);
        using var resolver = CreateResolver(directory.Path);

        using var assembly = AssemblyProcessor.ReadTargetAssembly(assemblyPath, resolver);

        using var writeLock = CoverageAssemblyPathLock.EnterWrite(assemblyPath, LockAcquisitionTimeout);
        assembly.Name.Name.Should().Be("CoverageRewriterAssembly");
    }

    /// <summary>
    /// Verifies that target writes still exclude concurrent dependency reads of the same assembly path.
    /// </summary>
    [Fact]
    public void WriteTargetAssemblyCannotWriteWhileDependencyReadLockIsHeld()
    {
        using var directory = TemporaryDirectory.Create();
        var assemblyPath = CopyCoverageFixture(directory.Path);
        using var resolver = CreateResolver(directory.Path);
        using var assembly = AssemblyProcessor.ReadTargetAssembly(assemblyPath, resolver);
        using var readLock = CoverageAssemblyPathLock.EnterRead(assemblyPath, LockAcquisitionTimeout);

        var exception = CaptureExceptionFromThread(() => AssemblyProcessor.WriteTargetAssembly(assembly, assemblyPath, strongNameKeyBlob: null, writePortablePdb: true));

        exception.Should().BeOfType<IOException>();
    }

    /// <summary>
    /// Verifies that a rewrite doesn't hold the target-path lock while Cecil writes the assembly and resolves its dependencies,
    /// so a thread that reads the target as a dependency doesn't wait for those resolutions too.
    /// </summary>
    [Fact]
    public void WriteTargetAssemblyDoesNotHoldPathLockWhileResolvingDependencies()
    {
        using var directory = TemporaryDirectory.Create();
        var enumAssembly = CreateEnumAssembly(directory.Path, "Sibling.Enums", new Version(1, 0, 0, 0));
        var assemblyPath = CopyCoverageFixture(directory.Path);
        var resolutions = 0;
        var readFailures = new List<Exception>();
        using var coverageResolver = CreateResolver(directory.Path);
        using var resolver = new ObservingAssemblyResolver(
            coverageResolver,
            () =>
            {
                resolutions++;
                var exception = CaptureExceptionFromThread(() =>
                {
                    using var readLock = CoverageAssemblyPathLock.EnterRead(assemblyPath, ExpectedContentionTimeout);
                });

                if (exception is not null)
                {
                    readFailures.Add(exception);
                }
            });
        using var assembly = AssemblyProcessor.ReadTargetAssembly(assemblyPath, resolver);
        AddOptionalParameterWithEnumDefault(assembly.MainModule, enumAssembly, "MethodWithSiblingEnumDefault");

        AssemblyProcessor.WriteTargetAssembly(assembly, assemblyPath, strongNameKeyBlob: null, writePortablePdb: true);

        resolutions.Should().BePositive();
        readFailures.Should().BeEmpty();
    }

    /// <summary>
    /// Verifies that a Cecil write failure cannot damage the original assembly or symbols.
    /// </summary>
    [Fact]
    public void WriteTargetAssemblyFailurePreservesOriginalFiles()
    {
        using var directory = TemporaryDirectory.Create();
        var assemblyPath = CopyCoverageFixture(directory.Path);
        var symbolsPath = Path.ChangeExtension(assemblyPath, ".pdb");
        var originalAssembly = File.ReadAllBytes(assemblyPath);
        var originalSymbols = File.ReadAllBytes(symbolsPath);
        using var resolver = CreateResolver(directory.Path);
        using var assembly = AssemblyProcessor.ReadTargetAssembly(assemblyPath, resolver);

        AddOptionalParameterWithUnresolvableEnum(assembly.MainModule);

        var action = () => AssemblyProcessor.WriteTargetAssembly(assembly, assemblyPath, strongNameKeyBlob: null, writePortablePdb: true);

        action.Should().Throw<AssemblyResolutionException>();
        File.ReadAllBytes(assemblyPath).Should().Equal(originalAssembly);
        File.ReadAllBytes(symbolsPath).Should().Equal(originalSymbols);
        using var unchangedAssembly = AssemblyDefinition.ReadAssembly(assemblyPath, new ReaderParameters { ReadSymbols = true });
        unchangedAssembly.Name.Name.Should().Be("CoverageRewriterAssembly");
        Directory.GetFiles(directory.Path).Select(Path.GetFileName).Should().BeEquivalentTo("CoverageRewriterAssembly.dll", "CoverageRewriterAssembly.pdb");
        Directory.GetDirectories(directory.Path).Should().BeEmpty();
    }

    /// <summary>
    /// Verifies that a successful staged write publishes readable matching assembly and symbol files.
    /// </summary>
    [Fact]
    public void WriteTargetAssemblySuccessPublishesRewrittenFiles()
    {
        using var directory = TemporaryDirectory.Create();
        var assemblyPath = CopyCoverageFixture(directory.Path);
        using var resolver = CreateResolver(directory.Path);
        using var assembly = AssemblyProcessor.ReadTargetAssembly(assemblyPath, resolver);
        assembly.MainModule.Types.Add(new TypeDefinition("CoverageRewriterAssembly", "AddedByTest", Mono.Cecil.TypeAttributes.Public | Mono.Cecil.TypeAttributes.Class, assembly.MainModule.TypeSystem.Object));
        var stagingPaths = new List<string>();
        string stagedAssemblyPath = null;

        AssemblyProcessor.WriteTargetAssembly(assembly, assemblyPath, strongNameKeyBlob: null, writePortablePdb: true, (source, destination, backup) =>
        {
            stagingPaths.Add(source);
            if (destination == assemblyPath)
            {
                stagedAssemblyPath = source;
            }

            if (backup is not null)
            {
                stagingPaths.Add(backup);
            }

            File.Replace(source, destination, backup);
        });

        using var rewrittenAssembly = AssemblyDefinition.ReadAssembly(assemblyPath, new ReaderParameters { ReadSymbols = true });
        rewrittenAssembly.MainModule.GetType("CoverageRewriterAssembly.AddedByTest").Should().NotBeNull();
        Path.GetFileName(stagedAssemblyPath).Should().Be(Path.GetFileName(assemblyPath));
        (stagedAssemblyPath.Length - assemblyPath.Length).Should().BeLessOrEqualTo(20);
        stagingPaths.Where(CoverageFolderProcessor.HasAssemblyExtension).Should().BeEmpty();
        Directory.GetFiles(directory.Path).Select(Path.GetFileName).Should().BeEquivalentTo("CoverageRewriterAssembly.dll", "CoverageRewriterAssembly.pdb");
        Directory.GetDirectories(directory.Path).Should().BeEmpty();

        using var stream = File.OpenRead(assemblyPath);
        using var peReader = new PEReader(stream);
        var codeViewEntry = peReader.ReadDebugDirectory().Single(entry => entry.Type == DebugDirectoryEntryType.CodeView);
        var codeViewData = peReader.ReadCodeViewDebugDirectoryData(codeViewEntry);
        Path.GetFileName(codeViewData.Path).Should().Be(Path.GetFileName(Path.ChangeExtension(assemblyPath, ".pdb")));
    }

#if NET7_0_OR_GREATER
    /// <summary>
    /// Verifies that replacing the assembly does not drop Unix mode bits from the original file.
    /// </summary>
    [SkippableFact]
    [UnsupportedOSPlatform("windows")]
    public void WriteTargetAssemblyPreservesUnixMode()
    {
        SkipOn.Platform(SkipOn.PlatformValue.Windows);

        using var directory = TemporaryDirectory.Create();
        var assemblyPath = CopyCoverageFixture(directory.Path, "CoverageRewriterAssembly");
        var expectedMode = UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute | UnixFileMode.GroupRead;
        File.SetUnixFileMode(assemblyPath, expectedMode);
        using var resolver = CreateResolver(directory.Path);
        using var assembly = AssemblyProcessor.ReadTargetAssembly(assemblyPath, resolver);

        AssemblyProcessor.WriteTargetAssembly(assembly, assemblyPath, strongNameKeyBlob: null, writePortablePdb: true);

        File.GetUnixFileMode(assemblyPath).Should().Be(expectedMode);
    }
#endif

    /// <summary>
    /// Verifies that both original files are restored when publishing the DLL reports a failure after replacement.
    /// </summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void WriteTargetAssemblyPublicationFailureRestoresOriginalFiles(bool replacementWasPublished)
    {
        using var directory = TemporaryDirectory.Create();
        var assemblyPath = CopyCoverageFixture(directory.Path);
        var symbolsPath = Path.ChangeExtension(assemblyPath, ".pdb");
        var originalAssembly = File.ReadAllBytes(assemblyPath);
        var originalSymbols = File.ReadAllBytes(symbolsPath);
        using var resolver = CreateResolver(directory.Path);
        using var assembly = AssemblyProcessor.ReadTargetAssembly(assemblyPath, resolver);
        assembly.MainModule.Types.Add(new TypeDefinition("CoverageRewriterAssembly", "AddedByTest", Mono.Cecil.TypeAttributes.Public | Mono.Cecil.TypeAttributes.Class, assembly.MainModule.TypeSystem.Object));
        var replaceCallCount = 0;

        var action = () => AssemblyProcessor.WriteTargetAssembly(assembly, assemblyPath, strongNameKeyBlob: null, writePortablePdb: true, (source, destination, backup) =>
        {
            replaceCallCount++;
            if (replaceCallCount == 2)
            {
                File.Move(destination, backup!);
                if (replacementWasPublished)
                {
                    File.Move(source, destination);
                }

                throw new IOException("Injected DLL publication failure during replacement.");
            }

            File.Replace(source, destination, backup);
        });

        action.Should().Throw<IOException>();
        File.ReadAllBytes(assemblyPath).Should().Equal(originalAssembly);
        File.ReadAllBytes(symbolsPath).Should().Equal(originalSymbols);
        Directory.GetFiles(directory.Path).Select(Path.GetFileName).Should().BeEquivalentTo("CoverageRewriterAssembly.dll", "CoverageRewriterAssembly.pdb");
        Directory.GetDirectories(directory.Path).Should().BeEmpty();
    }

    /// <summary>
    /// Verifies that multiple dependency reads for the same path can proceed together.
    /// </summary>
    [Fact]
    public void DependencyReadLocksAllowConcurrentReads()
    {
        using var directory = TemporaryDirectory.Create();
        var assemblyPath = CopyCoverageFixture(directory.Path);

        using var firstReadLock = CoverageAssemblyPathLock.EnterRead(assemblyPath, LockAcquisitionTimeout);
        using var secondReadLock = CoverageAssemblyPathLock.EnterRead(assemblyPath, LockAcquisitionTimeout);
    }

    /// <summary>
    /// Verifies that unrelated assembly paths do not serialize each other.
    /// </summary>
    [Fact]
    public void DifferentPathLocksDoNotBlockEachOther()
    {
        using var directory = TemporaryDirectory.Create();
        var firstPath = CopyCoverageFixture(directory.Path, "first.dll");
        var secondPath = CopyCoverageFixture(directory.Path, "second.dll");
        using var writeLock = CoverageAssemblyPathLock.EnterWrite(firstPath, LockAcquisitionTimeout);

        using var readLock = CoverageAssemblyPathLock.EnterRead(secondPath, LockAcquisitionTimeout);
    }

    /// <summary>
    /// Verifies that Windows path casing aliases use the same lock registry entry.
    /// </summary>
    [SkippableFact]
    public void WindowsPathCasingUsesSameLock()
    {
        SkipOn.AllExcept(SkipOn.PlatformValue.Windows);

        using var directory = TemporaryDirectory.Create();
        var assemblyPath = CopyCoverageFixture(directory.Path);
        using var writeLock = CoverageAssemblyPathLock.EnterWrite(assemblyPath.ToUpperInvariant(), LockAcquisitionTimeout);

        var exception = CaptureExceptionFromThread(() =>
        {
            using var readLock = CoverageAssemblyPathLock.EnterRead(assemblyPath.ToLowerInvariant(), ExpectedContentionTimeout);
        });

        exception.Should().BeOfType<IOException>();
    }

    private static CoverageAssemblyResolver CreateResolver(string directory, ICollectorLogger logger = null)
    {
        var targetPath = Path.Combine(directory, "Target.dll");
        var resolver = new CoverageAssemblyResolver(logger ?? new ConsoleCollectorLogger(), targetPath);
        resolver.AddSearchDirectory(directory);
        return resolver;
    }

    private static void AddOptionalParameterWithUnresolvableEnum(ModuleDefinition module)
        => AddOptionalParameterWithEnumDefault(module, new AssemblyNameReference("Missing.Enums", new Version(1, 0, 0, 0)), "MethodWithMissingEnumDefault");

    /// <summary>
    /// Adds a method whose optional parameter uses an enum from another assembly, which Cecil must resolve to write the default value.
    /// </summary>
    private static void AddOptionalParameterWithEnumDefault(ModuleDefinition module, AssemblyNameReference enumAssembly, string methodName)
    {
        module.AssemblyReferences.Add(enumAssembly);
        var enumType = new TypeReference(enumAssembly.Name, "PackageEnum", module, enumAssembly, true);
        var method = new MethodDefinition(methodName, Mono.Cecil.MethodAttributes.Public | Mono.Cecil.MethodAttributes.Static, module.TypeSystem.Void);
        method.Parameters.Add(new ParameterDefinition("value", Mono.Cecil.ParameterAttributes.Optional | Mono.Cecil.ParameterAttributes.HasDefault, enumType) { Constant = 0 });
        method.Body.Instructions.Add(Instruction.Create(OpCodes.Ret));
        module.Types.First(type => type.Name != "<Module>").Methods.Add(method);
    }

    private static AssemblyNameReference CreateEnumAssembly(string directory, string assemblyName, Version version)
    {
        using var assembly = AssemblyDefinition.CreateAssembly(new AssemblyNameDefinition(assemblyName, version), assemblyName, ModuleKind.Dll);
        var module = assembly.MainModule;
        var enumType = new TypeDefinition(assemblyName, "PackageEnum", Mono.Cecil.TypeAttributes.Public | Mono.Cecil.TypeAttributes.Sealed, module.ImportReference(typeof(Enum)));
        enumType.Fields.Add(new FieldDefinition("value__", Mono.Cecil.FieldAttributes.Public | Mono.Cecil.FieldAttributes.SpecialName | Mono.Cecil.FieldAttributes.RTSpecialName, module.TypeSystem.Int32));
        module.Types.Add(enumType);
        assembly.Write(Path.Combine(directory, assemblyName + ".dll"));
        return new AssemblyNameReference(assemblyName, version);
    }

    private static string CreateDepsJson(string packageName, string packageVersion, string runtimeAssetPath)
    {
        var library = $"{packageName}/{packageVersion}";
        return $$"""
                 {
                   "runtimeTarget": { "name": ".NETCoreApp,Version=v6.0" },
                   "targets": {
                     ".NETCoreApp,Version=v6.0": {
                       "{{library}}": { "runtime": { "{{runtimeAssetPath}}": {} } }
                     }
                   },
                   "libraries": {
                     "{{library}}": { "type": "package", "path": "{{library.ToLowerInvariant()}}" }
                   }
                 }
                 """;
    }

    /// <summary>
    /// Creates the Probed.Assembly 1.0.0 package assembly under a package folder and returns its path.
    /// </summary>
    private static string CreateProbedPackageAssembly(string packageRoot)
    {
        var assemblyDirectory = Directory.CreateDirectory(Path.Combine(packageRoot, "probed.assembly", "1.0.0", "lib", "net8.0"));
        return CreateAssembly(assemblyDirectory.FullName, ProbedAssemblyName.Name, ProbedAssemblyName.Version);
    }

    /// <summary>
    /// Declares the Probed.Assembly package in a deps.json and the package folders as runtimeconfig probing paths.
    /// </summary>
    private static void WriteProbedPackageManifests(string outputDirectory, params string[] probingRoots)
    {
        File.WriteAllText(Path.Combine(outputDirectory, "Tests.deps.json"), CreateDepsJson(ProbedAssemblyName.Name, "1.0.0", "lib/net8.0/Probed.Assembly.dll"));
        File.WriteAllText(Path.Combine(outputDirectory, "Tests.runtimeconfig.dev.json"), CreateRuntimeConfigWithProbingPaths(probingRoots));
    }

    private static bool CanOpenForRead(string path)
    {
        try
        {
            using var stream = File.OpenRead(path);
            return true;
        }
        catch (UnauthorizedAccessException)
        {
            return false;
        }
    }

    private static string CreateRuntimeConfigWithProbingPaths(params string[] probingPaths)
        => $"{{ \"runtimeOptions\": {{ \"additionalProbingPaths\": [{string.Join(", ", probingPaths.Select(path => "\"" + path.Replace("\\", "\\\\") + "\""))}] }} }}";

    private static string CopyCoverageFixture(string directory, string fileName = "CoverageRewriterAssembly.dll")
    {
        var targetPath = Path.Combine(directory, fileName);
        File.Copy("CoverageRewriterAssembly.dll", targetPath, overwrite: true);
        File.Copy("CoverageRewriterAssembly.pdb", Path.ChangeExtension(targetPath, ".pdb"), overwrite: true);
        return targetPath;
    }

    private static string CreateAssembly(string directory, string assemblyName, Version version)
    {
        var assemblyPath = Path.Combine(directory, assemblyName + ".dll");
        using var assembly = AssemblyDefinition.CreateAssembly(new AssemblyNameDefinition(assemblyName, version), assemblyName, ModuleKind.Dll);
        assembly.Write(assemblyPath);
        return assemblyPath;
    }

    private static string CreateRuntimeConfig(string propertyName, string frameworkName, string version)
    {
        var framework = $"{{ \"name\": \"{frameworkName}\", \"version\": \"{version}\" }}";
        var value = propertyName == "framework" ? framework : $"[{framework}]";
        return $"{{ \"runtimeOptions\": {{ \"{propertyName}\": {value} }} }}";
    }

    private static Exception CaptureExceptionFromThread(ThreadStart action)
    {
        Exception exception = null;
        var thread = new Thread(() =>
        {
            try
            {
                action();
            }
            catch (Exception ex)
            {
                exception = ex;
            }
        });

        thread.Start();
        thread.Join(LockAcquisitionTimeout).Should().BeTrue();
        return exception;
    }

    private static string CopyTracerAssembly(string directory, string subDirectory)
    {
        var tracerDirectory = Path.Combine(directory, subDirectory);
        Directory.CreateDirectory(tracerDirectory);
        var tracerPath = typeof(Datadog.Trace.Tracer).Assembly.Location;
        var targetPath = Path.Combine(tracerDirectory, Path.GetFileName(tracerPath));
        File.Copy(tracerPath, targetPath, overwrite: true);
        return targetPath;
    }

    private static void AssertCanOpenExclusively(string path)
    {
        using var stream = File.Open(path, FileMode.Open, FileAccess.ReadWrite, FileShare.None);
    }

    /// <summary>
    /// Runs a callback on every resolution before delegating to the coverage resolver.
    /// </summary>
    private sealed class ObservingAssemblyResolver(IAssemblyResolver resolver, Action onResolve) : IAssemblyResolver
    {
        public AssemblyDefinition Resolve(AssemblyNameReference name)
        {
            onResolve();
            return resolver.Resolve(name);
        }

        public AssemblyDefinition Resolve(AssemblyNameReference name, ReaderParameters parameters)
        {
            onResolve();
            return resolver.Resolve(name, parameters);
        }

        public void Dispose()
        {
        }
    }

    private sealed class RecordingCollectorLogger : ICollectorLogger
    {
        public List<string> Errors { get; } = [];

        public List<string> DebugMessages { get; } = [];

        public void Error(string text) => Add(Errors, text);

        public void Error(Exception exception) => Add(Errors, exception.ToString());

        public void Error(Exception exception, string text) => Add(Errors, text);

        public void Warning(string text)
        {
        }

        public void Debug(string text) => Add(DebugMessages, text);

        private static void Add(List<string> messages, string text)
        {
            lock (messages)
            {
                messages.Add(text);
            }
        }
    }

    private sealed class TemporaryDirectory : IDisposable
    {
        private TemporaryDirectory(string path)
        {
            Path = path;
        }

        public string Path { get; }

        public static TemporaryDirectory Create()
        {
            var path = System.IO.Path.Combine(System.IO.Path.GetTempPath(), System.IO.Path.GetRandomFileName());
            Directory.CreateDirectory(path);
            return new TemporaryDirectory(path);
        }

        public void Dispose()
        {
            if (Directory.Exists(Path))
            {
                Directory.Delete(Path, recursive: true);
            }
        }
    }
}
