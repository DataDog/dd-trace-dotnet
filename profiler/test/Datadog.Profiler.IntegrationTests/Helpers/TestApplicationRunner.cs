// <copyright file="TestApplicationRunner.cs" company="Datadog">
// Unless explicitly stated otherwise all files in this repository are licensed under the Apache 2 License.
// This product includes software developed at Datadog (https://www.datadoghq.com/). Copyright 2022 Datadog, Inc.
// </copyright>

using System;
using System.Collections.Specialized;
using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;
using System.Text.RegularExpressions;
using FluentAssertions.Execution;
using Xunit.Abstractions;
using Xunit.Sdk;

namespace Datadog.Profiler.IntegrationTests.Helpers
{
    internal class TestApplicationRunner
    {
        private readonly string _appName;
        private readonly string _framework;
        private readonly string _appAssembly;
        private readonly XUnitFileLogger _output;
        private readonly string _commandLine;
        private readonly string _testBaseOutputDir;

        // The max test duration is _really_ big on some runners the test(s) can
        // take long time to start and to end.
        private TimeSpan _maxTestRunDuration = TimeSpan.FromSeconds(600);

        private string _appListenerPort;

        public TestApplicationRunner(
            TestAppContext context,
            ITestOutputHelper output,
            string commandLine = null,
            bool enableTracer = false,
            bool enableProfiler = true)
            : this(
                context.Application.FolderName,
                TestFrameworkInfo.ToMoniker(context.Framework),
                context.Application.AssemblyName,
                output,
                commandLine,
                enableTracer,
                enableProfiler)
        {
        }

        private TestApplicationRunner(
            string appName,
            string framework,
            string appAssembly,
            ITestOutputHelper output,
            string commandLine = null,
            bool enableTracer = false,
            bool enableProfiler = true)
        {
            _appName = appName;
            _framework = framework;
            Environment = new EnvironmentHelper(framework, enableTracer, enableProfiler);
            _testBaseOutputDir = Environment.GetTestOutputPath();
            var logPath = Path.Combine(_testBaseOutputDir, "logs");
            // create the log folder now instead of waiting for the profiler to create it
            Directory.CreateDirectory(_testBaseOutputDir);
            _appAssembly = appAssembly;
            _output = new XUnitFileLogger(output, Path.Combine(logPath, "xunit.txt"));
            _commandLine = commandLine ?? string.Empty;
            ServiceName = $"IntegrationTest-{_appName}";
        }

        public string TestOutputDir => _testBaseOutputDir;

        public EnvironmentHelper Environment { get; }

        public string ServiceName { get; set; }

        // Host a framework-dependent sample on the exact runtime running the test,
        // without changing which target-framework artifact we launch.
        public bool UseTestRuntime { get; set; }

        public int TestDurationInSeconds { get; set; } = 10;

        public int? Iterations { get; init; }

        public double TotalTestDurationInMilliseconds { get; set; } = 0;

        public int ProfilingExportsIntervalInSeconds { get; } = 3;

        // The application is killed (and the test fails) if it runs for longer than that.
        public TimeSpan MaxTestRunDuration
        {
            get => _maxTestRunDuration;
            set => _maxTestRunDuration = value;
        }

        public string ProcessOutput { get; set; }

        public ITestOutputHelper XUnitLogger => _output;

        public string AppListenerPort => _appListenerPort;

        public static string GetApplicationOutputFolderPath(string appName)
        {
            var configurationAndPlatform = $"{EnvironmentHelper.GetConfiguration()}-{EnvironmentHelper.GetPlatform()}";
            var binPath = EnvironmentHelper.GetBinOutputPath();
            return Path.Combine(binPath, configurationAndPlatform, "profiler", "src", "Demos", appName);
        }

        public ProfilerTestRun Run()
        {
            var agent = MockDatadogAgent.CreateHttpAgent(_output);
            try
            {
                Run(agent);
                return ProfilerTestRun.From(this, agent);
            }
            catch
            {
                // The caller does not receive a run on failure, so dispose one here. That dispose stops the agent.
                agent.Dispose();
                throw;
            }
        }

        public void Run(MockDatadogAgent agent)
        {
            RunTest(agent);
            PrintTestInfo();
            agent.ThrowIfHandlerFailed();
        }

        public bool WaitForExitOrCaptureDump(Process process, int milliseconds)
        {
            var success = process.WaitForExit(milliseconds);

            if (!success)
            {
                process.GetAllThreadsStack(_testBaseOutputDir, _output);
                process.TakeMemoryDump(_testBaseOutputDir, _output);
            }

            return success;
        }

        public ProcessHelper LaunchProcess(MockDatadogAgent agent = null)
        {
            var (executor, arguments) = BuildTestCommandLine();

            var process = new Process();

            SetEnvironmentVariables(process.StartInfo.EnvironmentVariables, agent);

            process.StartInfo.FileName = executor;
            process.StartInfo.Arguments = arguments;
            process.StartInfo.UseShellExecute = false;
            process.StartInfo.CreateNoWindow = true;
            process.StartInfo.RedirectStandardOutput = true;
            process.StartInfo.RedirectStandardError = true;
            process.StartInfo.RedirectStandardInput = false;
            process.Start();

            return new ProcessHelper(process);
        }

        private static string ParseListeningUrl(string output)
        {
            if (output is null)
            {
                return null;
            }

            var match = Regex.Match(output, @"##LISTENING_URL:(.+?)##");
            return match.Success ? match.Groups[1].Value : null;
        }

        private void PrintTestInfo()
        {
            _output.WriteLine("Test information:");
            _output.WriteLine($"* Name: {_appName}");
            _output.WriteLine($"* Assembly: {_appAssembly}");
            _output.WriteLine($"* Command Line: {_commandLine}");
            _output.WriteLine($"* Path: {GetApplicationPath()}");
            _output.WriteLine($"* Test base dir: {_testBaseOutputDir}");
            _output.WriteLine($"* LogDir: {Environment.LogDir}");
            _output.WriteLine($"* PprofDir: {Environment.PprofDir}");
        }

        private string GetApplicationAssemblyFileName()
        {
            if (UseTestRuntime)
            {
                return $"{_appAssembly}.dll";
            }

            var extension = string.Empty;
            if (EnvironmentHelper.IsRunningOnWindows())
            {
                extension = ".exe";
            }

            return $"{_appAssembly}{extension}";
        }

        private string GetApplicationPath()
        {
            return Path.Combine(GetApplicationOutputFolderPath(_appName), _framework, GetApplicationAssemblyFileName());
        }

        private (string Executor, string Arguments) BuildTestCommandLine()
        {
            var applicationPath = GetApplicationPath();

            if (!File.Exists(applicationPath))
            {
                throw new Exception($"Unable to find executing assembly at {applicationPath}");
            }

            var limit = Iterations is int count ? $"--iterations {count}" : $"--timeout {TestDurationInSeconds}";
            var arguments = $"{limit} --urls http://127.0.0.1:0";
            if (!string.IsNullOrEmpty(_commandLine))
            {
                arguments += $" {_commandLine}";
            }

            if (UseTestRuntime)
            {
                var runtimeDirectory = Path.TrimEndingDirectorySeparator(RuntimeEnvironment.GetRuntimeDirectory());
                var runtimeVersion = Path.GetFileName(runtimeDirectory);
                var muxerName = EnvironmentHelper.IsRunningOnWindows() ? "dotnet.exe" : "dotnet";
                var muxer = Path.GetFullPath(Path.Combine(runtimeDirectory, "..", "..", "..", muxerName));
                if (!File.Exists(muxer))
                {
                    throw new FileNotFoundException("Unable to find the dotnet host for the test runtime.", muxer);
                }

                return (muxer, $"exec --fx-version {runtimeVersion} \"{applicationPath}\" {arguments}");
            }

            return (applicationPath, arguments);
        }

        private void RunTest(MockDatadogAgent agent)
        {
            if (!agent.IsReady)
            {
                throw new XunitException("Agent was not ready to accept connection from profiler");
            }

            (var executor, var arguments) = BuildTestCommandLine();

            using var process = new Process();

            SetEnvironmentVariables(process.StartInfo.EnvironmentVariables, agent);

            process.StartInfo.FileName = executor;
            process.StartInfo.Arguments = arguments;
            process.StartInfo.UseShellExecute = false;
            process.StartInfo.CreateNoWindow = true;
            process.StartInfo.RedirectStandardOutput = true;
            process.StartInfo.RedirectStandardError = true;
            process.StartInfo.RedirectStandardInput = false;
            var startTime = DateTime.Now;
            process.Start();

            using var processHelper = new ProcessHelper(process);

            var ranToCompletion = process.WaitForExit((int)_maxTestRunDuration.TotalMilliseconds) && processHelper.Drain((int)_maxTestRunDuration.TotalMilliseconds / 2);

            agent.ProfiledProcessId = process.Id;

            var standardOutput = processHelper.StandardOutput;
            var errorOutput = processHelper.ErrorOutput;
            ProcessOutput = standardOutput;
            _appListenerPort = ParseListeningUrl(standardOutput);

            if (!ranToCompletion)
            {
                if (!process.HasExited)
                {
                    process.GetAllThreadsStack(_testBaseOutputDir, _output);

                    process.TakeMemoryDump(_testBaseOutputDir, _output);

                    try
                    {
                        process.KillTree();
                    }
                    catch
                    {
                        // do nothing
                    }

                    _output.WriteLine($"The test {_appName} is running for too long (more than {_maxTestRunDuration.TotalSeconds} seconds) or was lost.");
                    _output.WriteLine(standardOutput);
                    _output.WriteLine(errorOutput);
                    throw new TimeoutException($"The test {_appName} is running for too long or was lost");
                }
            }

            var endTime = process.ExitTime;
            TotalTestDurationInMilliseconds = (endTime - startTime).TotalMilliseconds;

            if (standardOutput.Contains("[Error]"))
            {
                _output.WriteLine($"[TestRunner] Standard output: \n{standardOutput}");
                throw new XunitException("An error occured during the test. See the standard output above.");
            }

            if (errorOutput.Contains("[Error]"))
            {
                _output.WriteLine($"[TestRunner] Error output: \n{errorOutput}");
                throw new XunitException("An error occured during the test. See the error output above.");
            }

            if (process.ExitCode != 0)
            {
                _output.WriteLine($"[TestRunner] Process exited with code {process.ExitCode} (0x{process.ExitCode:X})");
                _output.WriteLine($"[TestRunner] Standard output:\n{standardOutput}");
                _output.WriteLine($"[TestRunner] Error output:\n{errorOutput}");

                Execute.Assertion.FailWith(
                    $"Exit code of {{0}} should be 0 instead of {{1}} (= 0x{process.ExitCode:X})",
                    Path.GetFileName(process.StartInfo?.FileName ?? string.Empty),
                    process.ExitCode);
            }
        }

        private void SetEnvironmentVariables(StringDictionary environmentVariables, MockDatadogAgent agent)
        {
            Environment.PopulateEnvironmentVariables(environmentVariables, agent, ProfilingExportsIntervalInSeconds, ServiceName);
        }
    }
}
