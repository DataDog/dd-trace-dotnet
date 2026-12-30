using System;
using System.Collections.Generic;
using Nuke.Common;
using Nuke.Common.IO;
using System.Linq;
using System.IO;
using DiffMatchPatch;
using NativeValidation;
using Nuke.Common.Tooling;
using Nuke.Common.Tools.MSBuild;
using Nuke.Common.Utilities;
using static Nuke.Common.EnvironmentInfo;
using static Nuke.Common.IO.FileSystemTasks;
using static Nuke.Common.Tools.MSBuild.MSBuildTasks;
using Logger = Serilog.Log;

partial class Build
{
    Target CompileNativeLoader => _ => _
        .Unlisted()
        .Description("Compiles the native loader")
        .DependsOn(CompileNativeLoaderWindows)
        .DependsOn(CompileNativeLoaderLinux)
        .DependsOn(CompileNativeLoaderOsx);

    Target CompileNativeLoaderNativeTests => _ => _
        .Unlisted()
        .Description("Compiles the native loader native test")
        .DependsOn(CompileNativeLoaderTestsWindows)
        .DependsOn(CompileNativeLoaderTestsLinux);

    Target CompileNativeLoaderWindows => _ => _
        .Unlisted()
        .OnlyWhenStatic(() => IsWin)
        .Executes(() =>
        {
            // If we're building for x64, build for x86 too
            var platforms = ArchitecturesForPlatformForTracer;

            // Can't use dotnet msbuild, as needs to use the VS version of MSBuild
            // Build native profiler assets
            MSBuild(s => s
                .SetTargetPath(NativeLoaderProject)
                .SetConfiguration(BuildConfiguration)
                .SetMSBuildPath()
                .DisableRestore()
                .SetMaxCpuCount(null)
                .CombineWith(platforms, (m, platform) => m
                    .SetTargetPlatform(platform)));
        });

    Target CompileNativeLoaderTestsWindows => _ => _
        .Unlisted()
        .OnlyWhenStatic(() => IsWin)
        .Executes(() =>
        {
            // If we're building for x64, build for x86 too
            var platforms =
                Equals(TargetPlatform, MSBuildTargetPlatform.x64)
                    ? new[] { MSBuildTargetPlatform.x64, MSBuildTargetPlatform.x86 }
                    : new[] { MSBuildTargetPlatform.x86 };

            // Can't use dotnet msbuild, as needs to use the VS version of MSBuild
            // Build native profiler assets
            MSBuild(s => s
                .SetTargetPath(NativeLoaderTestsProject)
                .SetConfiguration(BuildConfiguration)
                .SetMSBuildPath()
                .DisableRestore()
                .SetMaxCpuCount(null)
                .CombineWith(platforms, (m, platform) => m
                    .SetTargetPlatform(platform)));
        });

    Target RunNativeLoaderTestsWindows => _ => _
        .Unlisted()
        .After(CompileNativeLoaderTestsWindows)
        .OnlyWhenStatic(() => IsWin)
        .Executes(() =>
        {
            foreach (var architecture in ArchitecturesForPlatformForTracer)
            {
                var workingDirectory = GetNativeOutputDirectory(NativeLoaderTestsProject.Name) / BuildConfiguration / architecture.ToString();
                var testsResultFile = BuildDataDirectory / "tests" / $"{FileNames.NativeLoaderTests}.Results.{BuildConfiguration}.{architecture}.xml";
                var exePath = workingDirectory / $"{FileNames.NativeLoaderTests}.exe";
                var testExe = ToolResolver.GetLocalTool(exePath);
                testExe($"--gtest_output=xml:{testsResultFile}", workingDirectory: workingDirectory);
            }
        });

    Target CompileNativeLoaderLinux => _ => _
        .Unlisted()
        .OnlyWhenStatic(() => IsLinux)
        .Executes(() =>
        {
            EnsureExistingDirectory(NativeBuildDirectory);

            var additionalArgs = $"-DUNIVERSAL={(AsUniversal ? "ON" : "OFF")}";

            if (AsUniversal)
            {
                additionalArgs += $" -DCMAKE_TOOLCHAIN_FILE=./build/cmake/Universal.cmake.{(IsArm64 ? "aarch64" : "x86_64")}";
            }
            else
            {
                // Must match the toolchain passed everywhere else (shared build dir).
                additionalArgs += SysrootCMakeArgs;
            }

            CMake.Value(
                arguments: $"-DCMAKE_CXX_COMPILER=clang++ -DCMAKE_C_COMPILER=clang -B {NativeBuildDirectory} -S {RootDirectory} -DCMAKE_BUILD_TYPE={BuildConfiguration} {additionalArgs}");
            CMake.Value(
                arguments: $"--build . --parallel {Environment.ProcessorCount} --target native-loader",
                workingDirectory: NativeBuildDirectory);
        });

    Target CompileNativeLoaderTestsLinux => _ => _
        .Unlisted()
        .OnlyWhenStatic(() => IsLinux)
        .Executes(() =>
        {
            EnsureExistingDirectory(NativeBuildDirectory);

            // CMake defaults UNIVERSAL to ON; tests must use the non-universal mode
            // even when the loader/wrapper has not configured the shared build directory.
            CMake.Value(
                arguments: $"-DCMAKE_CXX_COMPILER=clang++ -DCMAKE_C_COMPILER=clang -B {NativeBuildDirectory} -S {RootDirectory} -DCMAKE_BUILD_TYPE={BuildConfiguration} -DUNIVERSAL=OFF{SysrootCMakeArgs}");
            CMake.Value(
                arguments: $"--build . --parallel {Environment.ProcessorCount} --target {FileNames.NativeLoaderTests}",
                workingDirectory: NativeBuildDirectory);
        });

    Target RunNativeLoaderTestsLinux => _ => _
        .Unlisted()
        .After(CompileNativeLoaderTestsLinux)
        .OnlyWhenStatic(() => IsLinux)
        .Executes(() =>
        {
            var workingDirectory = GetNativeOutputDirectory(FileNames.NativeLoaderTests);
            EnsureExistingDirectory(workingDirectory);

            var exePath = workingDirectory / FileNames.NativeLoaderTests;
            Chmod.Value.Invoke("+x " + exePath);

            var testsResultFile = BuildDataDirectory / "tests" / $"{FileNames.NativeLoaderTests}.Results.{BuildConfiguration}.{TargetPlatform}.xml";

            var testExe = ToolResolver.GetLocalTool(exePath);
            testExe($"--gtest_output=xml:{testsResultFile}", workingDirectory: workingDirectory);
        });

    Target ValidateNativeLoaderSnapshotTestsLinux => _ => _
        .Unlisted()
        .After(CompileNativeLoaderLinux)
        .Before(ExtractDebugInfoLinux)
        .OnlyWhenStatic(() => IsLinux)
        .Executes(() =>
        {
            // Compare the symbols in the native loader with the snapshot
            var libraryPath = GetNativeOutputDirectory(NativeLoaderProject.Name) / $"{NativeLoaderProject.Name}.so";
            var snapshotName = $"native-loader-symbols-{UnixArchitectureIdentifier}";
            var nativeLibHelper = new NativeValidationHelper(Nm, IsAlpine, BuildProjectDirectory);
            nativeLibHelper.ValidateNativeSymbols(libraryPath, snapshotName);
        });

    Target ValidatePublishedUniversal => _ => _
        .Unlisted()
        .Description("Checks the published Universal loader and API wrapper after patching and stripping")
        .After(PublishNativeLoaderUnix, PublishNativeWrapper, ExtractDebugInfoLinux)
        .Executes(() =>
        {
            var directory = MonitoringHomeDirectory / $"linux-musl-{UnixArchitectureIdentifier}";
            var helper = new NativeValidationHelper(Nm, IsAlpine, BuildProjectDirectory);
            helper.ValidatePublishedUniversal(directory / $"{FileNames.NativeLoader}.so", ReadElf.Value, IsArm64);
            helper.ValidatePublishedUniversal(directory / FileNames.ProfilerLinuxApiWrapper, ReadElf.Value, IsArm64);
        });

    Target CompileNativeLoaderOsx => _ => _
        .Unlisted()
        .OnlyWhenStatic(() => IsOsx)
        .Executes(() =>
        {
            DeleteDirectory(GetNativeOutputDirectory(NativeLoaderProject.Name));

            var finalArchs = string.Join(';', OsxArchs);
            var buildDirectory = NativeBuildDirectory + "_" + finalArchs.Replace(';', '_');
            EnsureExistingDirectory(buildDirectory);

            // Resolve the macOS SDK path so we can point the linker at it.
            // Homebrew llvm@15 installs an x86_64-only libunwind.dylib in
            // /usr/local/lib which shadows the system's universal version.
            // Passing the SDK sysroot ensures the linker finds the real one.
            var sdkProcess = ProcessTasks.StartProcess("xcrun", "--show-sdk-path");
            sdkProcess.WaitForExit();
            var sdkPath = sdkProcess.Output.Select(o => o.Text).First().Trim();

            var envVariables = new Dictionary<string, string>
            {
                ["HOME"] = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile),
                ["PATH"] = Environment.GetEnvironmentVariable("PATH"),
                ["CMAKE_OSX_ARCHITECTURES"] = finalArchs,
                ["CMAKE_MAKE_PROGRAM"] = "make",
                ["CMAKE_CXX_COMPILER"] = "clang++",
                ["CMAKE_C_COMPILER"] = "clang",
                // Clear Homebrew-injected flags that can cause linker failures when
                // cross-compiling for arm64 (e.g. llvm@15's x86_64-only libunwind).
                ["LDFLAGS"] = "",
                ["LIBRARY_PATH"] = "",
            };

            // Build native
            CMake.Value(
                arguments: $"-B {buildDirectory} -S {RootDirectory} -DCMAKE_BUILD_TYPE={BuildConfiguration} -DUNIVERSAL=OFF -DCMAKE_OSX_SYSROOT={sdkPath}",
                environmentVariables: envVariables);
            var parallelism = IsGitlab ? Math.Min(4, Environment.ProcessorCount) : Environment.ProcessorCount;
            CMake.Value(
                arguments: $"--build {buildDirectory} --parallel {parallelism} --target {FileNames.NativeLoader}",
                environmentVariables: envVariables);

            var sourceFile = GetNativeOutputDirectory(NativeLoaderProject.Name) / $"{NativeLoaderProject.Name}.dylib";

            foreach (var arch in finalArchs.Split(';'))
            {
                // Check the architecture of the build
                var output = Lipo.Value(arguments: $"-archs {sourceFile}", logOutput: false);
                var strOutput = string.Join('\n', output.Where(o => o.Type == OutputType.Std).Select(o => o.Text));
                if (!strOutput.Contains(arch, StringComparison.OrdinalIgnoreCase))
                {
                    throw new ApplicationException($"Invalid architecture, expected: '{arch}', actual: '{strOutput}'");
                }
            }
        });

    Target CppCheckNativeLoader => _ => _
        .Unlisted()
        .Description("Runs CppCheck over the native loader")
        .DependsOn(CppCheckNativeLoaderUnix);

    Target CppCheckNativeLoaderUnix => _ => _
        .Unlisted()
        .OnlyWhenStatic(() => IsLinux || IsOsx)
        .Executes(() =>
        {
            var (arch, ext) = GetUnixArchitectureAndExtension();
            CppCheck.Value(arguments: $"--inconclusive --project={NativeLoaderProject.Path} {CppCheckVersionDefines} --output-file={BuildDataDirectory}/{NativeLoaderProject.Name}-cppcheck-{arch}.xml --xml --enable=all --suppress=\"noExplicitConstructor\" --suppress=\"cstyleCast\" --suppress=\"duplicateBreak\" --suppress=\"unreadVariable\" --suppress=\"functionConst\" --suppress=\"funcArgNamesDifferent\" --suppress=\"variableScope\" --suppress=\"useStlAlgorithm\" --suppress=\"functionStatic\" --suppress=\"initializerList\" --suppress=\"redundantAssignment\" --suppress=\"redundantInitialization\" --suppress=\"shadowVariable\" --suppress=\"constParameter\" --suppress=\"unusedPrivateFunction\" --suppress=\"unusedFunction\" --suppress=\"missingInclude\" --suppress=\"unmatchedSuppression\" --suppress=\"knownConditionTrueFalse\"");
            CppCheck.Value(arguments: $"--inconclusive --project={NativeLoaderProject.Path} {CppCheckVersionDefines} --output-file={BuildDataDirectory}/{NativeLoaderProject.Name}-cppcheck-{arch}.txt --enable=all --suppress=\"noExplicitConstructor\" --suppress=\"cstyleCast\" --suppress=\"duplicateBreak\" --suppress=\"unreadVariable\" --suppress=\"functionConst\" --suppress=\"funcArgNamesDifferent\" --suppress=\"variableScope\" --suppress=\"useStlAlgorithm\" --suppress=\"functionStatic\" --suppress=\"initializerList\" --suppress=\"redundantAssignment\" --suppress=\"redundantInitialization\" --suppress=\"shadowVariable\" --suppress=\"constParameter\" --suppress=\"unusedPrivateFunction\" --suppress=\"unusedFunction\" --suppress=\"missingInclude\" --suppress=\"unmatchedSuppression\" --suppress=\"knownConditionTrueFalse\"");
        });

    Target PublishNativeLoader => _ => _
        .Unlisted()
        .DependsOn(PublishNativeLoaderWindows)
        .DependsOn(PublishNativeLoaderUnix)
        .DependsOn(PublishNativeLoaderOsx);

    Target PublishNativeLoaderWindows => _ => _
        .Unlisted()
        .OnlyWhenStatic(() => IsWin)
        .After(CompileNativeLoader)
        .Executes(() =>
        {
            foreach (var architecture in ArchitecturesForPlatformForTracer)
            {
                var archFolder = $"win-{architecture}";

                // Copy native loader assets
                var nativeOut = GetNativeOutputDirectory(NativeLoaderProject.Name) / BuildConfiguration / architecture.ToString();
                var dest = MonitoringHomeDirectory / archFolder;
                CopyFileToDirectory(nativeOut / "loader.conf", dest, FileExistsPolicy.Overwrite);
                CopyFileToDirectory(nativeOut / $"{NativeLoaderProject.Name}.dll", dest, FileExistsPolicy.Overwrite);
                CopyFileToDirectory(nativeOut / $"{NativeLoaderProject.Name}.pdb", SymbolsDirectory / archFolder, FileExistsPolicy.Overwrite);
            }
        });

    Target PublishNativeLoaderUnix => _ => _
        .Unlisted()
        .OnlyWhenStatic(() => IsLinux)
        .After(CompileNativeLoader)
        .Executes(() =>
        {
            // Copy native loader assets
            var (arch, ext) = GetUnixArchitectureAndExtension();
            var nativeOut = GetNativeOutputDirectory(NativeLoaderProject.Name);
            var source = nativeOut / "loader.conf";
            var dest = MonitoringHomeDirectory / arch;
            CopyFileToDirectory(source, dest, FileExistsPolicy.Overwrite);

            source = nativeOut / $"{NativeLoaderProject.Name}.{ext}";
            dest = MonitoringHomeDirectory / arch;
            CopyFileToDirectory(source, dest, FileExistsPolicy.Overwrite);

            if (AsUniversal)
            {
                var libc = IsArm64 ? "libc.musl-aarch64.so.1" : "libc.musl-x86_64.so.1";
                PatchElf.Value.Invoke($"--remove-needed {libc} {dest / source.Name} --remove-rpath");
            }
        });

    Target PublishNativeLoaderOsx => _ => _
        .Unlisted()
        .OnlyWhenStatic(() => IsOsx)
        .After(CompileNativeLoader)
        .Executes(() =>
        {
            var dest = MonitoringHomeDirectory / "osx";

            // Copy loader.conf
            var nativeOut = GetNativeOutputDirectory(NativeLoaderProject.Name);
            CopyFileToDirectory(
                nativeOut / "loader.conf",
                dest,
                FileExistsPolicy.Overwrite);

            // Copy the universal binary to the output folder
            CopyFileToDirectory(
                nativeOut / $"{NativeLoaderProject.Name}.dylib",
                dest,
                FileExistsPolicy.Overwrite,
                true);
        });

    Target ValidateNativeTracerGlibcCompatibility => _ => _
        .Unlisted()
        .OnlyWhenStatic(() => IsLinux)
        .After(CompileTracerNativeSrc)
        .After(PublishNativeTracer)
        .Before(ExtractDebugInfoLinux)
        .Executes(() =>
        {
            var (arch, extension) = GetUnixArchitectureAndExtension();
            var dest = MonitoringHomeDirectory / arch / $"{NativeTracerProject.Name}.{extension}";

            // This is a compatibility ceiling, not an expected exact value. Requiring an
            // older version is fine; requiring anything newer than 2.17 is not.
            // See also ValidateNativeProfilerGlibcCompatibility.
            var maximumAllowedGlibcVersion = new Version(2, 17);

            var nativeLibHelper = new NativeValidationHelper(Nm, IsAlpine, BuildProjectDirectory);
            nativeLibHelper.ValidateNativeLibraryCompatibility(dest, maximumAllowedGlibcVersion, $"native-tracer-symbols-alpine-{UnixArchitectureIdentifier}");
        });

    Target ValidateDdDotnetGlibcCompatibility => _ => _
        .Unlisted()
        .Description("Validates the glibc requirements of the uncompressed dd-dotnet NativeAOT executable")
        .OnlyWhenStatic(() => UseHarvestedSysroot && IsLinux && !IsAlpine)
        .After(BuildDdDotnet)
        .Executes(() =>
        {
            var binary = GetUncompressedDdDotnetPath(DdDotnetRuntimeIdentifier);
            Assert.FileExists(binary, "BuildDdDotnet writes the uncompressed copy of dd-dotnet that is validated here.");

            // Same compatibility ceiling as the native tracer and profiler.
            var helper = new NativeValidationHelper(Nm, IsAlpine, BuildProjectDirectory);
            helper.ValidateNativeLibraryCompatibility(binary, new Version(2, 17), snapshotPrefix: null);

            // The shared checker accepts a non-Alpine binary with no GLIBC_* requirements.
            // dd-dotnet must fail that case: a scan that finds nothing is not evidence of glibc 2.17.
            var nmOutput = Nm.Value($"--with-symbol-versions -D \"{binary}\"", logOutput: false)
                             .Where(x => x.Type == OutputType.Std)
                             .Select(x => x.Text);
            var maximumRequiredVersion = GlibcSymbolVersionChecker.GetMaximumVersion(
                GlibcSymbolVersionChecker.Scan(NmSymbolParser.Parse(nmOutput)));
            if (maximumRequiredVersion is null)
            {
                throw new InvalidOperationException($"{binary}: no versioned glibc symbols were found.");
            }

            var loader = IsArm64 ? "ld-linux-aarch64.so.1" : "ld-linux-x86-64.so.2";
            var interpreter = IsArm64 ? "/lib/ld-linux-aarch64.so.1" : "/lib64/ld-linux-x86-64.so.2";
            var allowedLibraries = new[] { "libc.so.6", "libdl.so.2", "libm.so.6", "libpthread.so.0", "librt.so.1", loader };

            var dynamicSection = ReadElf.Value($"--wide --dynamic \"{binary}\"", logOutput: false)
                                        .Where(x => x.Type == OutputType.Std)
                                        .Select(x => x.Text);
            ElfDynamicLinkingChecker.ValidateNeededLibraries(dynamicSection, allowedLibraries, "dd-dotnet");

            var programHeaders = ReadElf.Value($"--wide --program-headers \"{binary}\"", logOutput: false)
                                        .Where(x => x.Type == OutputType.Std)
                                        .Select(x => x.Text);
            ElfDynamicLinkingChecker.ValidateInterpreter(programHeaders, interpreter, "dd-dotnet");
        });

    Target ValidateDdDotnetMuslCompatibility => _ => _
        .Unlisted()
        .Description("Validates the musl requirements of the uncompressed dd-dotnet NativeAOT executable")
        .OnlyWhenStatic(() => UseHarvestedSysroot && IsAlpine)
        .After(BuildDdDotnet)
        .Executes(() =>
        {
            var binary = GetUncompressedDdDotnetPath(DdDotnetRuntimeIdentifier);
            Assert.FileExists(binary, "BuildDdDotnet writes the uncompressed copy of dd-dotnet that is validated here.");

            // Undefined symbols must be in the Alpine 3.14 musl list: dd-dotnet only needs libc (checked below), so
            // libgcc and libdatadog symbols are not allowed. No snapshot (null prefix): the symbols come from the
            // NativeAOT runtime and change with the .NET SDK.
            var helper = new NativeValidationHelper(Nm, IsAlpine, BuildProjectDirectory);
            helper.ValidateNativeLibraryCompatibility(binary, new Version(2, 17), snapshotPrefix: null, muslOnly: true);

            var arch = IsArm64 ? "aarch64" : "x86_64";
            var dynamicSection = ReadElf.Value($"--wide --dynamic \"{binary}\"", logOutput: false)
                                        .Where(x => x.Type == OutputType.Std)
                                        .Select(x => x.Text);
            ElfDynamicLinkingChecker.ValidateNeededLibraries(dynamicSection, [$"libc.musl-{arch}.so.1"], "dd-dotnet");

            var programHeaders = ReadElf.Value($"--wide --program-headers \"{binary}\"", logOutput: false)
                                        .Where(x => x.Type == OutputType.Std)
                                        .Select(x => x.Text);
            ElfDynamicLinkingChecker.ValidateInterpreter(programHeaders, $"/lib/ld-musl-{arch}.so.1", "dd-dotnet");
        });

    Target ValidateNativeConfigurations => _ => _
        .Description("Validates that every DD_* environment variable read by native code is registered in supported-configurations.yaml with native scope")
        .Executes(() =>
        {
            var supportedConfigurationsPath = TracerDirectory / "src" / "Datadog.Trace" / "Configuration" / "supported-configurations.yaml";
            new NativeConfigValidator().Validate(RootDirectory, supportedConfigurationsPath);
        });
}
