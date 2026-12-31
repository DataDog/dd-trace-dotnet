// <copyright file="Test.cs" company="Datadog">
// Unless explicitly stated otherwise all files in this repository are licensed under the Apache 2 License.
// This product includes software developed at Datadog (https://www.datadoghq.com/). Copyright 2017 Datadog, Inc.
// </copyright>

#nullable enable

using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using System.Threading;
using Datadog.Trace.Ci.CiEnvironment;
using Datadog.Trace.Ci.Tagging;
using Datadog.Trace.Ci.Tags;
using Datadog.Trace.Ci.Telemetry;
using Datadog.Trace.Pdb;
using Datadog.Trace.Sampling;
using Datadog.Trace.Telemetry;
using Datadog.Trace.Telemetry.Metrics;
using Datadog.Trace.Util.Json;

namespace Datadog.Trace.Ci;

/// <summary>
/// CI Visibility test
/// </summary>
public sealed class Test
{
    private static readonly AsyncLocal<Test?> CurrentTest = new();
    private static readonly HashSet<Test> OpenedTests = new();
    private readonly ITestOptimization _testOptimization;
    private readonly Scope _scope;
    private readonly object _executionLock = new();
    private readonly Test? _priorTest;
    private Coverage.CoverageSessionHandle? _coverageSessionHandle;
    private int _finished;
    private bool _finishingExecution;
    private bool _executionFinished;
    private bool _closeRequested;
    private TimeSpan? _executionDuration;
    // Execution callbacks (for example, Selenium RUM flush) must run before leaving the attempt context,
    // even when MSTest keeps the span open until its retry policy selects the final result.
    private List<Action<Test>>? _executionCompletedActions;

    internal Test(TestSuite suite, string name, DateTimeOffset? startDate)
        : this(suite, name, startDate, default, 0)
    {
    }

    internal Test(TestSuite suite, string name, DateTimeOffset? startDate, TraceId traceId, ulong spanId)
    {
        Suite = suite;
        var module = suite.Module;
        module.CountTest();
        _priorTest = CurrentTest.Value;
        _testOptimization = TestOptimization.Instance;

        Scope? activatedScope = null;
        Coverage.CoverageSessionHandle? coverageSessionHandle = null;
        try
        {
            var tags = new TestSpanTags(Suite.Tags, name);
            var tracer = Tracer.Instance;
            var span = tracer.StartSpan(
                StringUtil.IsNullOrEmpty(module.Framework) ? "test" : $"{StringUtil.ToLowerInvariant(module.Framework)}.test",
                tags: tags,
                startTime: startDate,
                traceId: traceId,
                spanId: spanId);
            _testOptimization.Settings.RuntimeTags.SetTags(span);
            activatedScope = tracer.TracerManager.ScopeManager.Activate(span, true);
            _scope = activatedScope;

            activatedScope.Span.Type = SpanTypes.Test;
            activatedScope.Span.ResourceName = $"{suite.Name}.{name}";
            activatedScope.Span.Context.TraceContext.SetSamplingPriority(SamplingPriorityValues.AutoKeep, SamplingMechanism.Manual);
            activatedScope.Span.Context.TraceContext.Origin = TestTags.CIAppTestOriginName;
            TelemetryFactory.Metrics.RecordCountSpanCreated(MetricTags.IntegrationName.CiAppManual);

            if (_testOptimization.Settings.CodeCoverageEnabled == true)
            {
                coverageSessionHandle = Coverage.CoverageReporter.Handler.StartSession(module.Framework);
            }

            // Capabilities tags (yes they are strings, this is because previously the values were "true" or "false" and we changed the format in attempt_to_fix-v2)
            tags.CapabilitiesTestImpactAnalysis = "1";
            tags.CapabilitiesEarlyFlakeDetection = "1";
            tags.CapabilitiesAutoTestRetries = "1";
            tags.CapabilitiesTestManagementQuarantine = "1";
            tags.CapabilitiesTestManagementDisable = "1";
            tags.CapabilitiesTestManagementAttemptToFix = "5";

            CurrentTest.Value = this;
            lock (OpenedTests)
            {
                OpenedTests.Add(this);
            }

            _testOptimization.Log.Debug("######### New Test Created: {Name} ({Suite} | {Module})", Name, Suite.Name, Suite.Module.Name);

            if (startDate is null)
            {
                // If a test doesn't have a fixed start time we reset it before running the test code
                activatedScope.Span.ResetStartTime();
            }

            // Record EventCreate telemetry metric
            if (TelemetryHelper.GetEventTypeWithCodeOwnerAndSupportedCiAndBenchmark(
                    MetricTags.CIVisibilityTestingEventType.Test,
                    module.Framework == CommonTags.TestingFrameworkNameBenchmarkDotNet) is { } eventTypeWithMetadata)
            {
                TelemetryFactory.Metrics.RecordCountCIVisibilityEventCreated(TelemetryHelper.GetTelemetryTestingFrameworkEnum(module.Framework), eventTypeWithMetadata);
            }

            _coverageSessionHandle = coverageSessionHandle;
        }
        catch
        {
            try
            {
                (coverageSessionHandle ?? _coverageSessionHandle)?.AbortIncomplete(Coverage.GlobalCoverageFailureReason.TestConstructionFailed);
            }
            catch
            {
            }

            try
            {
                activatedScope?.Dispose();
            }
            catch
            {
            }

            if (ReferenceEquals(CurrentTest.Value, this))
            {
                CurrentTest.Value = _priorTest;
            }

            lock (OpenedTests)
            {
                OpenedTests.Remove(this);
            }

            throw;
        }
    }

    internal bool IsClosed => Interlocked.CompareExchange(ref _finished, 0, 0) == 1;

    /// <summary>
    /// Gets the test name
    /// </summary>
    public string? Name => ((TestSpanTags)_scope.Span.Tags).Name;

    /// <summary>
    /// Gets the test start date
    /// </summary>
    public DateTimeOffset StartTime => _scope.Span.StartTime;

    /// <summary>
    /// Gets the test suite for this test
    /// </summary>
    public TestSuite Suite { get; }

    /// <summary>
    /// Gets or sets the current Test
    /// </summary>
    internal static Test? Current
    {
        get => CurrentTest.Value;
        set => CurrentTest.Value = value;
    }

    /// <summary>
    /// Gets the active tests
    /// </summary>
    internal static IReadOnlyCollection<Test> ActiveTests
    {
        get
        {
            lock (OpenedTests)
            {
                return OpenedTests.Count == 0 ? [] : OpenedTests.ToArray();
            }
        }
    }

    /// <summary>
    /// Sets a string tag into the test
    /// </summary>
    /// <param name="key">Key of the tag</param>
    /// <param name="value">Value of the tag</param>
    public void SetTag(string key, string? value)
    {
        _scope.Span.SetTag(key, value);
    }

    /// <summary>
    /// Sets a number tag into the test
    /// </summary>
    /// <param name="key">Key of the tag</param>
    /// <param name="value">Value of the tag</param>
    public void SetTag(string key, double? value)
    {
        _scope.Span.SetMetric(key, value);
    }

    /// <summary>
    /// Set Error Info
    /// </summary>
    /// <param name="type">Error type</param>
    /// <param name="message">Error message</param>
    /// <param name="callStack">Error callstack</param>
    public void SetErrorInfo(string type, string message, string? callStack)
    {
        var span = _scope.Span;
        span.Error = true;
        span.SetTag(Trace.Tags.ErrorType, type);
        span.SetTag(Trace.Tags.ErrorMsg, message);
        if (callStack is not null)
        {
            span.SetTag(Trace.Tags.ErrorStack, callStack);
        }
    }

    /// <summary>
    /// Set Error Info from Exception
    /// </summary>
    /// <param name="exception">Exception instance</param>
    public void SetErrorInfo(Exception exception)
    {
        _scope.Span.SetException(exception);
    }

    /// <summary>
    /// Set Test method info
    /// </summary>
    /// <param name="methodInfo">Test MethodInfo instance</param>
    public void SetTestMethodInfo(MethodInfo methodInfo)
    {
        if (MethodSymbolResolver.Instance.TryGetMethodSymbol(methodInfo, out var methodSymbol))
        {
            var startLine = methodSymbol.StartLine;
            // startline refers to the first instruction of method body.
            // In order to improve the source code in the CI Visibility UI, we decrease
            // this value by 2 so <bold>most of the time</bold> will show the missing
            // `{` char and the method signature.
            // There's no an easy way to extract the correct startline number.
            if (startLine > 1)
            {
                startLine -= 2;
            }

            var ciValues = TestOptimization.Instance.CIValues;
            var sourceOwnership = ciValues.ResolveSourceOwnership(methodSymbol.File, useOSSeparator: false);

            var tags = (TestSpanTags)_scope.Span.Tags;
            tags.SourceFile = sourceOwnership.RepositoryRelativePath;
            tags.SourceStart = startLine;
            tags.SourceEnd = methodSymbol.EndLine;
            _testOptimization.ImpactedTestsDetectionFeature?.ImpactedTestsAnalyzer.Analyze(this);

            SetStringOrArray(
                tags,
                Suite.Tags,
                static testTags => testTags.SourceFile,
                static suiteTags => suiteTags.SourceFile,
                static (suiteTags, value) => suiteTags.SourceFile = value);

            if (sourceOwnership.CodeOwnersTag is { } codeOwnersTag)
            {
                SetCodeOwnersOnTags(tags, Suite.Tags, sourceOwnership.MatchingOwners, codeOwnersTag);
            }
        }
    }

    internal static void SetStringOrArray(TestSpanTags testTags, TestSuiteSpanTags suiteTags, Func<TestSpanTags, string?> getTestTag, Func<TestSuiteSpanTags, string?> getSuiteTag, Action<TestSuiteSpanTags, string?> setSuiteTag)
    {
        // If the value is not set, we set it to the current test tag
        // If it is set, we check if it is an array and add the current test tag to it
        // If it is not an array, we create a new array with both values
        // This is to support multiple values in a single tag
        var suiteTagValue = getSuiteTag(suiteTags);
        var testTagValue = getTestTag(testTags);
        if (StringUtil.IsNullOrEmpty(testTagValue))
        {
            return;
        }

        if (StringUtil.IsNullOrEmpty(suiteTagValue))
        {
            setSuiteTag(suiteTags, testTagValue);
        }
        else if (!string.Equals(suiteTagValue, testTagValue, StringComparison.Ordinal))
        {
            if (suiteTagValue.StartsWith('[') &&
                suiteTagValue.EndsWith(']'))
            {
                // If the source file is an array, we add the new source file to it
                List<string>? files;
                try
                {
                    files = JsonHelper.DeserializeObject<List<string>>(suiteTagValue);
                }
                catch (Exception ex)
                {
                    TestOptimization.Instance.Log.Warning(ex, "Error deserializing '{SuiteTagValue}' environment variable.", suiteTagValue);
                    files = [];
                }

                if (files is not null && !files.Contains(testTagValue, StringComparer.Ordinal))
                {
                    files.Add(testTagValue);
                    setSuiteTag(suiteTags, JsonHelper.SerializeObject(files));
                }
            }
            else
            {
                // If the source file is not an array, we create a new one with both values
                try
                {
                    setSuiteTag(suiteTags, JsonHelper.SerializeObject(new List<string> { suiteTagValue, testTagValue }));
                }
                catch (Exception ex)
                {
                    TestOptimization.Instance.Log.Warning(ex, "Error serializing '{SuiteTagValue}' environment variable.", suiteTagValue);
                    setSuiteTag(suiteTags, $"[\"{suiteTagValue}\",\"{testTagValue}\"]");
                }
            }
        }
    }

    internal static void SetCodeOwnersOnTags(TestSpanTags testTags, TestSuiteSpanTags suiteTags, string[] codeOwners)
        => SetCodeOwnersOnTags(testTags, suiteTags, codeOwners, "[\"" + string.Join("\",\"", codeOwners) + "\"]");

    private static void SetCodeOwnersOnTags(TestSpanTags testTags, TestSuiteSpanTags suiteTags, string[] codeOwners, string codeOwnersTag)
    {
        testTags.CodeOwners = codeOwnersTag;
        if (StringUtil.IsNullOrEmpty(suiteTags.CodeOwners))
        {
            suiteTags.CodeOwners = testTags.CodeOwners;
        }
        else if (!string.Equals(suiteTags.CodeOwners, testTags.CodeOwners, StringComparison.Ordinal))
        {
            List<string> suiteCodeOwners;
            try
            {
                suiteCodeOwners = JsonHelper.DeserializeObject<List<string>>(suiteTags.CodeOwners) ?? [];
            }
            catch (Exception ex)
            {
                TestOptimization.Instance.Log.Warning(ex, "Error deserializing '{SuiteCodeOwners}' environment variable.", suiteTags.CodeOwners);
                suiteCodeOwners = [];
            }

            suiteCodeOwners.AddRange(codeOwners);
            suiteTags.CodeOwners = "[\"" + string.Join("\",\"", suiteCodeOwners.Distinct(StringComparer.Ordinal)) + "\"]";
        }
    }

    /// <summary>
    /// Set Test traits
    /// </summary>
    /// <param name="traits">Traits dictionary</param>
    public void SetTraits(Dictionary<string, List<string>?> traits)
    {
        if (traits?.Count > 0)
        {
            var tags = (TestSpanTags)_scope.Span.Tags;
            tags.Traits = JsonHelper.SerializeObject(traits);
        }
    }

    /// <summary>
    /// Set Test parameters
    /// </summary>
    /// <param name="parameters">TestParameters instance</param>
    public void SetParameters(TestParameters parameters)
    {
        if (parameters is not null)
        {
            var tags = (TestSpanTags)_scope.Span.Tags;
            tags.Parameters = parameters.ToJSON();
        }
    }

    /// <summary>
    /// Set benchmark metadata
    /// </summary>
    /// <param name="hostInfo">Host info</param>
    /// <param name="jobInfo">Job info</param>
    public void SetBenchmarkMetadata(in BenchmarkHostInfo hostInfo, in BenchmarkJobInfo jobInfo)
    {
        ((TestSpanTags)_scope.Span.Tags).Type = TestTags.TypeBenchmark;

        // Host info
        SetTagIfNotNull(BenchmarkTestTags.HostProcessorName, hostInfo.ProcessorName);
        SetDoubleTagIfNotNull(BenchmarkTestTags.HostProcessorPhysicalProcessorCount, hostInfo.ProcessorCount);
        SetDoubleTagIfNotNull(BenchmarkTestTags.HostProcessorPhysicalCoreCount, hostInfo.PhysicalCoreCount);
        SetDoubleTagIfNotNull(BenchmarkTestTags.HostProcessorLogicalCoreCount, hostInfo.LogicalCoreCount);
        SetDoubleTagIfNotNull(BenchmarkTestTags.HostProcessorMaxFrequencyHertz, hostInfo.ProcessorMaxFrequencyHertz);
        SetTagIfNotNull(BenchmarkTestTags.HostOsVersion, hostInfo.OsVersion);
        SetTagIfNotNull(BenchmarkTestTags.HostRuntimeVersion, hostInfo.RuntimeVersion);
        SetDoubleTagIfNotNull(BenchmarkTestTags.HostChronometerFrequencyHertz, hostInfo.ChronometerFrequencyHertz);
        SetDoubleTagIfNotNull(BenchmarkTestTags.HostChronometerResolution, hostInfo.ChronometerResolution);

        // Job info
        SetTagIfNotNull(BenchmarkTestTags.JobDescription, jobInfo.Description);
        SetTagIfNotNull(BenchmarkTestTags.JobPlatform, jobInfo.Platform);
        SetTagIfNotNull(BenchmarkTestTags.JobRuntimeName, jobInfo.RuntimeName);
        SetTagIfNotNull(BenchmarkTestTags.JobRuntimeMoniker, jobInfo.RuntimeMoniker);

        void SetTagIfNotNull(string tag, string? value)
        {
            if (value is not null)
            {
                SetTag(tag, value);
            }
        }

        void SetDoubleTagIfNotNull(string tag, double? value)
        {
            if (value is not null)
            {
                SetTag(tag, value);
            }
        }
    }

    /// <summary>
    /// Add benchmark data
    /// </summary>
    /// <param name="measureType">Measure type</param>
    /// <param name="info">Measure info</param>
    /// <param name="statistics">Statistics values</param>
    public void AddBenchmarkData(BenchmarkMeasureType measureType, string info, in BenchmarkDiscreteStats statistics)
    {
        var measureTypeAsString = measureType switch
        {
            BenchmarkMeasureType.Duration => "duration",
            BenchmarkMeasureType.RunTime => "run_time",
            BenchmarkMeasureType.ApplicationLaunch => "application_launch",
            BenchmarkMeasureType.MeanHeapAllocations => "mean_heap_allocations",
            BenchmarkMeasureType.TotalHeapAllocations => "total_heap_allocations",
            BenchmarkMeasureType.GarbageCollectorGen0 => "gc_gen0_collections",
            BenchmarkMeasureType.GarbageCollectorGen1 => "gc_gen1_collections",
            BenchmarkMeasureType.GarbageCollectorGen2 => "gc_gen2_collections",
            BenchmarkMeasureType.MemoryTotalOperations => "memory_total_operations",
            _ => string.Empty,
        };

        SetTag($"benchmark.{measureTypeAsString}.run", statistics.N);
        SetTag($"benchmark.{measureTypeAsString}.mean", GetValidDoubleValue(statistics.Mean));
        SetTag($"benchmark.{measureTypeAsString}.info", info);
        SetTag($"benchmark.{measureTypeAsString}.statistics.n", statistics.N);
        SetTag($"benchmark.{measureTypeAsString}.statistics.max", GetValidDoubleValue(statistics.Max));
        SetTag($"benchmark.{measureTypeAsString}.statistics.min", GetValidDoubleValue(statistics.Min));
        SetTag($"benchmark.{measureTypeAsString}.statistics.mean", GetValidDoubleValue(statistics.Mean));
        SetTag($"benchmark.{measureTypeAsString}.statistics.median", GetValidDoubleValue(statistics.Median));
        SetTag($"benchmark.{measureTypeAsString}.statistics.std_dev", GetValidDoubleValue(statistics.StandardDeviation));
        SetTag($"benchmark.{measureTypeAsString}.statistics.std_err", GetValidDoubleValue(statistics.StandardError));
        SetTag($"benchmark.{measureTypeAsString}.statistics.kurtosis", GetValidDoubleValue(statistics.Kurtosis));
        SetTag($"benchmark.{measureTypeAsString}.statistics.skewness", GetValidDoubleValue(statistics.Skewness));
        SetTag($"benchmark.{measureTypeAsString}.statistics.p90", GetValidDoubleValue(statistics.P90));
        SetTag($"benchmark.{measureTypeAsString}.statistics.p95", GetValidDoubleValue(statistics.P95));
        SetTag($"benchmark.{measureTypeAsString}.statistics.p90", GetValidDoubleValue(statistics.P99));

        static double GetValidDoubleValue(double value)
        {
            if (double.IsNaN(value) || double.IsInfinity(value))
            {
                return 0;
            }

            return value;
        }
    }

    /// <summary>
    /// Close test
    /// </summary>
    /// <param name="status">Test status</param>
    public void Close(TestStatus status)
    {
        Close(status, null, null);
    }

    /// <summary>
    /// Close test
    /// </summary>
    /// <param name="status">Test status</param>
    /// <param name="duration">Duration of the test suite</param>
    public void Close(TestStatus status, TimeSpan? duration)
    {
        Close(status, duration, null);
    }

    /// <summary>
    /// Close test
    /// </summary>
    /// <param name="status">Test status</param>
    /// <param name="duration">Duration of the test suite</param>
    /// <param name="skipReason">In case </param>
    public void Close(TestStatus status, TimeSpan? duration, string? skipReason)
        => Close(status, duration, skipReason, beforeClose: null);

    /// <summary>
    /// Assigns remaining tags and closes the test under the same guard as shutdown.
    /// The callback is skipped if another caller has already closed the test.
    /// </summary>
    /// <remarks>
    /// The callback is reserved for internal final-tag assignment and must not block or invoke user code.
    /// It runs under the execution lock so shutdown cannot finish the span between tag writes.
    /// </remarks>
    internal void Close(TestStatus status, TimeSpan? duration, string? skipReason, Action<Test>? beforeClose)
    {
        lock (_executionLock)
        {
            if (IsClosed)
            {
                _testOptimization.Log.Debug("Test.Close() was already called before.");
                return;
            }

            _closeRequested = true;
            try
            {
                beforeClose?.Invoke(this);
            }
            finally
            {
                // A completion callback can request Close on this same thread. The outer
                // execution completion will close the span after all callbacks have returned.
                if (!_finishingExecution)
                {
                    try
                    {
                        FinishExecution(status, duration, skipReason);
                    }
                    finally
                    {
                        CompleteClose();
                    }
                }
            }
        }
    }

    /// <summary>
    /// Captures the attempt's duration and outcome and finishes its coverage and callbacks once.
    /// The test remains open until Close is called with its final tags already assigned.
    /// </summary>
    /// <remarks>
    /// Only instrumentation that owns the remaining test lifetime may call this method.
    /// It must restore the active execution context and arrange a later Close, including error paths.
    /// The scope is not disposed here. Shutdown can still find the test and use its captured duration.
    /// </remarks>
    internal void UnsafeFinishExecution(TestStatus status, TimeSpan duration, string? skipReason)
    {
        lock (_executionLock)
        {
            try
            {
                FinishExecution(status, duration, skipReason);
            }
            finally
            {
                if (_closeRequested && !_finishingExecution)
                {
                    CompleteClose();
                }
            }
        }
    }

    /// <summary>
    /// Captures status and duration once and ends coverage and execution callbacks.
    /// Requires the execution lock; reentrant Close waits until callbacks have completed.
    /// </summary>
    private void FinishExecution(TestStatus status, TimeSpan? duration, string? skipReason)
    {
        if (_executionFinished || _finishingExecution)
        {
            return;
        }

        _finishingExecution = true;
        _executionDuration = duration ?? _scope.Span.Context.TraceContext.Clock.ElapsedSince(_scope.Span.StartTime);
        var tags = (TestSpanTags)_scope.Span.Tags;
        try
        {
            // Record the attempt outcome and update suite failure and skip accounting.
            switch (status)
            {
                case TestStatus.Pass:
                    tags.Status = TestTags.StatusPass;
                    break;
                case TestStatus.Fail:
                    tags.Status = TestTags.StatusFail;
                    Suite.Tags.Status = TestTags.StatusFail;
                    break;
                case TestStatus.Skip:
                    tags.Status = TestTags.StatusSkip;
                    tags.SkipReason = skipReason;
                    if (tags.SkipReason == IntelligentTestRunnerTags.SkippedByReason)
                    {
                        tags.SkippedByIntelligentTestRunner = "true";
                        var moduleName = tags.Bundle ?? tags.Module;
                        _testOptimization.SkippableFeature?.RecordTestSkippedByItr(Suite.Module.Tags.SessionId, moduleName);
                        Suite.Tags.AddIntelligentTestRunnerSkippingCount(1);
                        TelemetryFactory.Metrics.RecordCountCIVisibilityITRSkipped(MetricTags.CIVisibilityTestingEventType.Test);
                    }
                    else
                    {
                        tags.SkippedByIntelligentTestRunner = "false";
                    }

                    break;
            }

            if (tags.Unskippable is not null && string.Equals(tags.Unskippable, "true", StringComparison.OrdinalIgnoreCase))
            {
                TelemetryFactory.Metrics.RecordCountCIVisibilityITRUnskippable(MetricTags.CIVisibilityTestingEventType.Test);
            }

            if (tags.ForcedRun is not null && string.Equals(tags.ForcedRun, "true", StringComparison.OrdinalIgnoreCase))
            {
                TelemetryFactory.Metrics.RecordCountCIVisibilityITRForcedRun(MetricTags.CIVisibilityTestingEventType.Test);
            }

            try
            {
                FinishCoverage(tags, status);
            }
            finally
            {
                RunCompletionCallbacks();
            }
        }
        finally
        {
            _executionFinished = true;
            _finishingExecution = false;
            if (ReferenceEquals(Current, this))
            {
                Current = null;
            }
        }
    }

    /// <summary>
    /// Ends the exact coverage session captured at test creation, even after an async context switch.
    /// </summary>
    private void FinishCoverage(TestSpanTags tags, TestStatus status)
    {
        var scope = _scope;
        // The immutable coverage handle must be claimed once because Close() may be called concurrently.
        var coverageSessionHandle = Interlocked.Exchange(ref _coverageSessionHandle, null);
        var coverageEnded = coverageSessionHandle is null || !coverageSessionHandle.IsValid;
        try
        {
            // Set coverage through the exact handler/context captured when the test was constructed.
            if (coverageSessionHandle is { IsValid: true })
            {
                var coverageResult = coverageSessionHandle.Owner.EndSession(coverageSessionHandle);
                coverageEnded = true;
                if (coverageResult is Coverage.Models.Tests.TestCoverage testCoverage)
                {
                    testCoverage.SessionId = tags.SessionId;
                    testCoverage.SuiteId = tags.SuiteId;
                    testCoverage.SpanId = scope.Span.SpanId;

                    _testOptimization.Log.Debug("Coverage data for SessionId={SessionId}, SuiteId={SuiteId} and SpanId={SpanId} processed.", testCoverage.SessionId, testCoverage.SuiteId, testCoverage.SpanId);
                    _testOptimization.TracerManagement?.Manager?.WriteEvent(testCoverage);
                }
                else if (status != TestStatus.Skip && !coverageSessionHandle.Owner.HasLoadedUninstrumentedAssembly)
                {
                    // Tests without coverage because of an assembly the collector couldn't rewrite aren't logged one by
                    // one; UninstrumentedAssemblyMonitor logs the assembly once.
                    var testName = scope.Span.ResourceName;
                    _testOptimization.Log.Warning("Coverage data for test: {TestName} with Status: {Status} is empty. File: {File}", testName, status, tags.SourceFile);
                }
            }
        }
        finally
        {
            if (!coverageEnded)
            {
                coverageSessionHandle?.AbortIncomplete(Coverage.GlobalCoverageFailureReason.TestCloseBeforeCoverage);
            }
        }
    }

    /// <summary>
    /// Runs each execution callback once, allowing remaining callbacks to run if one fails.
    /// </summary>
    private void RunCompletionCallbacks()
    {
        var callbacks = _executionCompletedActions;
        _executionCompletedActions = null;
        if (callbacks is null)
        {
            return;
        }

        foreach (var callback in callbacks)
        {
            try
            {
                callback(this);
            }
            catch (Exception ex)
            {
                _testOptimization.Log.Error(ex, "Error completing a test callback.");
            }
        }
    }

    /// <summary>
    /// Finishes the span with its captured duration, disposes its scope, and removes the active test.
    /// Requires the execution lock and completed execution callbacks.
    /// </summary>
    private void CompleteClose()
    {
        if (Interlocked.Exchange(ref _finished, 1) == 1)
        {
            return;
        }

        var tags = (TestSpanTags)_scope.Span.Tags;
        try
        {
            try
            {
                _scope.Span.Finish(_executionDuration!.Value);
            }
            finally
            {
                _scope.Dispose();
            }

            // Record closure after final retry tags are available.
            if (TelemetryHelper.GetEventTypeWithCodeOwnerAndSupportedCiAndBenchmarkAndEarlyFlakeDetection(
                    MetricTags.CIVisibilityTestingEventType.Test,
                    tags.Type == TestTags.TypeBenchmark,
                    tags.TestIsNew == "true",
                    tags.EarlyFlakeDetectionTestAbortReason == "slow",
                    !StringUtil.IsNullOrEmpty(tags.BrowserDriver),
                    tags.IsRumActive == "true") is { } eventTypeWithMetadata)
            {
                var retryReasonTag = tags.TestRetryReason switch
                {
                    TestTags.TestRetryReasonEfd => MetricTags.CIVisibilityTestingEventTypeRetryReason.EarlyFlakeDetection,
                    TestTags.TestRetryReasonAtr => MetricTags.CIVisibilityTestingEventTypeRetryReason.AutomaticTestRetry,
                    _ => MetricTags.CIVisibilityTestingEventTypeRetryReason.None
                };

                var quarantinedOrDisabled = tags.IsQuarantined == "true" ? MetricTags.CIVisibilityTestingEventTypeTestManagementQuarantinedOrDisabled.IsQuarantined :
                                            tags.IsDisabled == "true" ? MetricTags.CIVisibilityTestingEventTypeTestManagementQuarantinedOrDisabled.IsDisabled :
                                                                        MetricTags.CIVisibilityTestingEventTypeTestManagementQuarantinedOrDisabled.None;
                var attemptToFix = tags.IsAttemptToFix == "true" ? (tags.HasFailedAllRetries == "true" ? MetricTags.CIVisibilityTestingEventTypeTestManagementAttemptToFix.AttemptToFixHasFailedAllRetries : MetricTags.CIVisibilityTestingEventTypeTestManagementAttemptToFix.IsAttemptToFix) : MetricTags.CIVisibilityTestingEventTypeTestManagementAttemptToFix.None;

                TelemetryFactory.Metrics.RecordCountCIVisibilityEventFinished(
                    TelemetryHelper.GetTelemetryTestingFrameworkEnum(tags.Framework),
                    eventTypeWithMetadata,
                    retryReasonTag,
                    quarantinedOrDisabled,
                    attemptToFix);
            }
        }
        finally
        {
            if (ReferenceEquals(Current, this))
            {
                Current = null;
            }

            lock (OpenedTests)
            {
                OpenedTests.Remove(this);
            }
        }

        _testOptimization.Log.Debug("######### Test Closed: {Name} ({Suite} | {Module}) | {Status}", Name, Suite.Name, Suite.Module.Name, tags.Status);
    }

    internal void ResetStartTime()
    {
        _scope.Span.ResetStartTime();
    }

    internal Span GetInternalSpan()
    {
        return _scope.Span;
    }

    internal TestSpanTags GetTags()
    {
        return (TestSpanTags)_scope.Span.Tags;
    }

    internal void SetName(string name)
    {
        ((TestSpanTags)_scope.Span.Tags).Name = name;
    }

    /// <summary>
    /// Registers a callback that runs once when execution finishes, before the span is closed.
    /// Final retry tags may still be pending. Callbacks registered after execution finishes are rejected.
    /// </summary>
    internal void AddOnExecutionCompletedAction(Action<Test> action)
    {
        lock (_executionLock)
        {
            if (_executionFinished || _finishingExecution)
            {
                _testOptimization.Log.Warning("Cannot register a completion callback after test execution has finished.");
                return;
            }

            _executionCompletedActions ??= [];
            _executionCompletedActions.Add(action);
        }
    }
}
