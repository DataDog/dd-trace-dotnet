// <copyright file="TestMethodAttributeExecuteIntegration.cs" company="Datadog">
// Unless explicitly stated otherwise all files in this repository are licensed under the Apache 2 License.
// This product includes software developed at Datadog (https://www.datadoghq.com/). Copyright 2017 Datadog, Inc.
// </copyright>

#nullable enable

using System;
using System.Collections;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.ComponentModel;
using System.Runtime.CompilerServices;
using System.Threading;
using System.Threading.Tasks;
using Datadog.Trace.Ci;
using Datadog.Trace.Ci.Tags;
using Datadog.Trace.ClrProfiler.CallTarget;
using Datadog.Trace.ClrProfiler.CallTarget.Handlers;
using Datadog.Trace.DuckTyping;
using Datadog.Trace.ExtensionMethods;
using Datadog.Trace.Util;

namespace Datadog.Trace.ClrProfiler.AutoInstrumentation.Testing.MsTestV2;

/// <summary>
/// Microsoft.VisualStudio.TestPlatform.TestFramework.Execute calltarget instrumentation
/// </summary>
[InstrumentMethod(
    AssemblyName = "Microsoft.VisualStudio.TestPlatform.TestFramework",
    TypeName = "Microsoft.VisualStudio.TestTools.UnitTesting.TestMethodAttribute",
    MethodName = "Execute",
    ReturnTypeName = "Microsoft.VisualStudio.TestTools.UnitTesting.TestResult",
    ParameterTypeNames = ["Microsoft.VisualStudio.TestTools.UnitTesting.ITestMethod"],
    MinimumVersion = "14.0.0",
    MaximumVersion = "14.*.*",
    IntegrationName = MsTestIntegration.IntegrationName)]
[InstrumentMethod(
    AssemblyName = "Microsoft.VisualStudio.TestPlatform.TestFramework",
    TypeName = "Microsoft.VisualStudio.TestTools.UnitTesting.TestMethodAttribute",
    MethodName = "Execute",
    ReturnTypeName = "Microsoft.VisualStudio.TestTools.UnitTesting.TestResult",
    ParameterTypeNames = ["Microsoft.VisualStudio.TestTools.UnitTesting.ITestMethod"],
    MinimumVersion = "14.0.0",
    MaximumVersion = "14.*.*",
    IntegrationName = MsTestIntegration.IntegrationName,
    CallTargetIntegrationKind = CallTargetKind.Derived)]
[Browsable(false)]
[EditorBrowsable(EditorBrowsableState.Never)]
public sealed class TestMethodAttributeExecuteIntegration
{
    internal static CallTargetState OnMethodBegin<TTarget, TTestMethod>(TTarget instance, TTestMethod testMethod)
        => TestMethodAttributeExecuteAsyncIntegration.OnMethodBegin(instance, testMethod);

    internal static CallTargetReturn<TReturn?> OnMethodEnd<TTarget, TReturn>(TTarget instance, TReturn? returnValue, Exception? exception, in CallTargetState state)
    {
        returnValue = TestMethodAttributeExecuteAsyncIntegration.OnAsyncMethodEnd(instance, returnValue, exception, state).SafeGetResult();
        IntegrationOptions.RestoreScopeFromAsyncExecution(in state);
        return new CallTargetReturn<TReturn?>(returnValue);
    }
}

/// <summary>
/// Microsoft.VisualStudio.TestPlatform.TestFramework.Execute calltarget instrumentation
/// </summary>
[InstrumentMethod(
    AssemblyName = "Microsoft.VisualStudio.TestPlatform.TestFramework",
    TypeName = "Microsoft.VisualStudio.TestTools.UnitTesting.TestMethodAttribute",
    MethodName = "ExecuteAsync",
    ReturnTypeName = "System.Threading.Tasks.Task`1[Microsoft.VisualStudio.TestTools.UnitTesting.TestResult[]]",
    ParameterTypeNames = ["Microsoft.VisualStudio.TestTools.UnitTesting.ITestMethod"],
    MinimumVersion = "14.0.0",
    MaximumVersion = "14.*.*",
    IntegrationName = MsTestIntegration.IntegrationName)]
[InstrumentMethod(
    AssemblyName = "Microsoft.VisualStudio.TestPlatform.TestFramework",
    TypeName = "Microsoft.VisualStudio.TestTools.UnitTesting.TestMethodAttribute",
    MethodName = "ExecuteAsync",
    ReturnTypeName = "System.Threading.Tasks.Task`1[Microsoft.VisualStudio.TestTools.UnitTesting.TestResult[]]",
    ParameterTypeNames = ["Microsoft.VisualStudio.TestTools.UnitTesting.ITestMethod"],
    MinimumVersion = "14.0.0",
    MaximumVersion = "14.*.*",
    IntegrationName = MsTestIntegration.IntegrationName,
    CallTargetIntegrationKind = CallTargetKind.Derived)]
[InstrumentMethod(
    AssemblyNames = ["MSTest.TestFramework"],
    TypeName = "Microsoft.VisualStudio.TestTools.UnitTesting.TestMethodAttribute",
    MethodName = "ExecuteAsync",
    ReturnTypeName = "System.Threading.Tasks.Task`1[Microsoft.VisualStudio.TestTools.UnitTesting.TestResult[]]",
    ParameterTypeNames = ["Microsoft.VisualStudio.TestTools.UnitTesting.ITestMethod"],
    MinimumVersion = "4.0.0",
    MaximumVersion = "4.*.*",
    IntegrationName = MsTestIntegration.IntegrationName)]
[InstrumentMethod(
    AssemblyNames = ["MSTest.TestFramework"],
    TypeName = "Microsoft.VisualStudio.TestTools.UnitTesting.TestMethodAttribute",
    MethodName = "ExecuteAsync",
    ReturnTypeName = "System.Threading.Tasks.Task`1[Microsoft.VisualStudio.TestTools.UnitTesting.TestResult[]]",
    ParameterTypeNames = ["Microsoft.VisualStudio.TestTools.UnitTesting.ITestMethod"],
    MinimumVersion = "4.0.0",
    MaximumVersion = "4.*.*",
    IntegrationName = MsTestIntegration.IntegrationName,
    CallTargetIntegrationKind = CallTargetKind.Derived)]
[Browsable(false)]
[EditorBrowsable(EditorBrowsableState.Never)]
#pragma warning disable SA1402
public sealed class TestMethodAttributeExecuteAsyncIntegration
#pragma warning restore SA1402
{
    // Per-row cache for parameterized test execution results, keyed by test identifier (DisplayName)
    // This survives across initial and retry executions for the same test method
    // Use ConcurrentDictionary for thread safety - MSTest can run parameterized rows in parallel
    // ConditionalWeakTable allows garbage collection of testMethod without manual cleanup
    private static readonly ConditionalWeakTable<object, ConcurrentDictionary<string, bool>> InitialExecutionPassedCache = new();
    private static readonly ConditionalWeakTable<object, ConcurrentDictionary<string, bool>> InitialExecutionFailedCache = new();
    private static readonly ConditionalWeakTable<object, ConcurrentDictionary<string, bool>> AnyRetryPassedCache = new();
    private static readonly ConditionalWeakTable<object, ConcurrentDictionary<string, bool>> AllAttemptsPassedCache = new();

    private static int _totalRetries = -1;

    internal static CallTargetState OnMethodBegin<TTarget, TTestMethod>(TTarget instance, TTestMethod testMethod)
    {
        if (!MsTestIntegration.IsEnabled || SkipTestMethodExecutor.IsReplacement(instance))
        {
            return CallTargetState.GetDefault();
        }

        if (Tracer.Instance.InternalActiveScope is { Span.Type: SpanTypes.Test } scope)
        {
            // Avoid a test inside another test
            Common.Log.Warning("Avoid a test inside another test: {Span}.", scope.Span.ResourceName);
            return CallTargetState.GetDefault();
        }

        var testMethodProxy = (ITestMethod?)testMethod.DuckAs<ITestMethodV4>() ?? testMethod.DuckAs<ITestMethodV3>();
        if (testMethodProxy is null)
        {
            DuckTypeException.Throw("Failed to duck type the test method instance to ITestMethodV3 or ITestMethodV4.");
        }

        var execution = MsTestExecution.GetForTestMethod(testMethodProxy.Instance);
        execution?.ObserveTestMethod(testMethodProxy);
        var isNativeRetry = execution is { HasNativeRetry: true, IsNativeRetry: true };
        var retryContext = execution is { HasNativeRetry: true } ? new MsTestRetryContext(testMethodProxy) : null;
        var testRunnerState = new TestRunnerState(testMethodProxy, MsTestIntegration.OnMethodBegin(testMethodProxy, testMethodProxy.Type, isRetry: isNativeRetry), execution, retryContext);
        return new CallTargetState(Tracer.Instance.InternalActiveScope, testRunnerState);
    }

    internal static CallTargetReturn<TReturn?> OnMethodEnd<TTarget, TReturn>(TTarget instance, TReturn? returnValue, Exception? exception, in CallTargetState state)
    {
        if (state.State is TestRunnerState { Test: not null, Execution: { HasNativeRetry: true } } testState && ReferenceEquals(Test.Current, testState.Test))
        {
            Test.Current = null;
        }

        return new CallTargetReturn<TReturn?>(returnValue);
    }

    internal static async Task<TReturn?> OnAsyncMethodEnd<TTarget, TReturn>(TTarget instance, TReturn? returnValue, Exception? exception, CallTargetState state)
    {
        var testOptimization = TestOptimization.Instance;
        if (state.State is TestRunnerState { Test: not null } testMethodState)
        {
            var duration = testMethodState.Elapsed;
            var testMethod = testMethodState.TestMethod;
            var isEfdTest = false;
            var isAttemptToFix = false;
            var allowRetries = false;
            var resultStatus = TestStatus.Skip;
            var execution = testMethodState.Execution;

            if (!(returnValue is IList { Count: > 0 } returnValueList))
            {
                Common.Log.Warning("TestMethodAttributeExecuteIntegration: Failed to extract TestResult from return value");
                if (exception is not null)
                {
                    testMethodState.Test.SetErrorInfo(exception);
                }

                if (execution is { HasNativeRetry: true })
                {
                    ApplyRetryTags(testMethodState.Test.GetTags(), new RetryState { IsNativeRetry = execution.IsNativeRetry });
                    execution.FinishAttempt(testMethodState.Test, result: null, TestStatus.Fail, skipReason: null);
                }
                else
                {
                    testMethodState.Test.Close(TestStatus.Fail);
                }

                return returnValue;
            }

            execution?.ObserveResults(returnValueList);
            if (execution is not { HasNativeRetry: true, IsNativeRetry: true })
            {
                MsTestIntegration.AddTotalTestCases(returnValueList.Count - 1);
            }

            var initialExecutionPassed = false;
            var initialExecutionFailed = false;
            var hasInitialFailure = HasFailedResult(returnValueList, exception);
            for (var i = 0; i < returnValueList.Count; i++)
            {
                var test = i == 0 ? testMethodState.Test : MsTestIntegration.OnMethodBegin(testMethodState.TestMethod, testMethodState.TestMethod.Type, isRetry: execution is { HasNativeRetry: true, IsNativeRetry: true }, testMethodState.Test.StartTime);
                if (test?.GetTags() is { } testTags)
                {
                    if (testTags.AutomationExclusions.AllowAutoRetry && testOptimization.EarlyFlakeDetectionFeature?.Enabled == true)
                    {
                        isEfdTest = isEfdTest || testTags.TestIsNew == "true";
                        if (isEfdTest && duration.TotalMinutes >= 5)
                        {
                            testTags.EarlyFlakeDetectionTestAbortReason = "slow";
                        }
                    }

                    if (testOptimization.TestManagementFeature?.Enabled == true)
                    {
                        isAttemptToFix = isAttemptToFix || Common.IsAttemptToFix(testTags);
                    }

                    if (returnValueList[i].TryDuckCast<ITestResult>(out var testResult))
                    {
                        // Check if this test will have EFD/ATF retries (based on tags)
                        var testIsEfd = testTags.AutomationExclusions.AllowAutoRetry && testTags.TestIsNew == "true";
                        var testIsAtf = Common.IsAttemptToFix(testTags);

                        var retryState = new RetryState
                        {
                            IsNativeRetry = execution is { HasNativeRetry: true, IsNativeRetry: true },
                            SelectedRetryMode = testIsAtf ? TestRetryMode.AttemptToFix : testIsEfd ? TestRetryMode.EarlyFlakeDetection : TestRetryMode.None,
                            AttemptToFixFailed = testIsAtf && hasInitialFailure,
                        };
                        resultStatus = HandleTestResult(test, testMethod, testResult, exception, retryState, execution);
                        allowRetries = allowRetries || resultStatus != TestStatus.Skip;

                        // Track if initial execution passed/failed (for final_status) - both aggregate and per-row
                        var displayName = testResult.DisplayName ?? test.Name;
                        if (resultStatus == TestStatus.Pass)
                        {
                            initialExecutionPassed = true;
                            var cacheKey = GetCacheKey(displayName);
                            // Cache per-row initial execution result for parameterized tests
                            SetInitialExecutionPassed(testMethodState.TestMethod, cacheKey, passed: true);
                        }
                        else if (resultStatus == TestStatus.Fail)
                        {
                            initialExecutionFailed = true;
                            var cacheKey = GetCacheKey(displayName);
                            // Cache per-row initial execution failure for ATF tracking
                            SetInitialExecutionFailed(testMethodState.TestMethod, cacheKey, failed: true);
                        }
                    }
                    else
                    {
                        Common.Log.Warning("TestMethodAttributeExecuteIntegration: Failed to cast {TestResultObject} to TestResultStruct", returnValueList[i]);
                        test.Close(TestStatus.Fail);
                    }
                }
            }

            var attempt = new TestAttemptResult
            {
                Duration = duration,
                IsEfdTest = isEfdTest,
                IsAttemptToFix = isAttemptToFix,
                AllowRetries = allowRetries,
                ResultStatus = resultStatus,
                InitialExecutionPassed = initialExecutionPassed,
                InitialExecutionFailed = initialExecutionFailed,
            };
            if (execution is { HasNativeRetry: true })
            {
                execution.RecordNativeAttempt(returnValueList, testMethodState, attempt);
                return returnValue;
            }

            returnValue = (TReturn?)await RunRetriesAsync(returnValueList, testMethodState, attempt).ConfigureAwait(false);
        }

        return returnValue;
    }

    /// <summary>
    /// Applies the existing EFD, Attempt to Fix, or automatic retry policy to the selected results.
    /// Native retry policies call this before MSTest cleanup, once their own outcome is known.
    /// </summary>
    internal static async Task<IList> RunRetriesAsync(IList returnValueList, TestRunnerState testMethodState, TestAttemptResult attempt, string? retryDisplayName = null)
    {
        var testOptimization = TestOptimization.Instance;
        var testMethod = testMethodState.TestMethod;
        if (!TestAutomationExclusions.From(testMethod.MethodInfo).AllowAutoRetry)
        {
            return returnValueList;
        }

        // A single failure proves the fix did not work.
        if (attempt is { IsAttemptToFix: true, InitialExecutionFailed: true })
        {
            return returnValueList;
        }

        if ((attempt.IsEfdTest || attempt.IsAttemptToFix) && attempt.AllowRetries)
        {
            var remainingRetries = 0;
            var retryReason = string.Empty;

            // Get retries number and reason
            if (attempt.IsAttemptToFix)
            {
                remainingRetries = testOptimization.TestManagementFeature?.TestManagementAttemptToFixRetryCount - 1 ?? TestOptimizationTestManagementFeature.TestManagementAttemptToFixRetryCountDefault;
                retryReason = "Attempt to fix";
            }
            else if (attempt.IsEfdTest)
            {
                remainingRetries = Common.GetNumberOfExecutionsForDuration(attempt.Duration) - 1;
                retryReason = "Early flake detection";
            }

            if (remainingRetries > 0)
            {
                var retryState = new RetryState
                {
                    IsARetry = true,
                    SelectedRetryMode = attempt.IsAttemptToFix ? TestRetryMode.AttemptToFix : TestRetryMode.EarlyFlakeDetection,
                    TotalExecutions = 1 + remainingRetries,
                    InitialExecutionPassed = attempt.InitialExecutionPassed,
                    InitialExecutionFailed = attempt.InitialExecutionFailed,
                };

                // Handle retries
                List<IList> results = [returnValueList];
                Common.Log.Debug<string?, int>("TestMethodAttributeExecuteIntegration: {Mode}: We need to retry {Times} times", retryReason, remainingRetries);
                for (var i = 0; i < remainingRetries; i++)
                {
                    retryState.IsLastRetry = i == remainingRetries - 1;
                    Common.Log.Debug<string?, int>("TestMethodAttributeExecuteIntegration: {Mode}: Retry number: {RetryNumber}", retryReason, i);
                    var failedResult = await RunRetryAsync(testMethod, testMethodState, retryState, results, retryDisplayName).ConfigureAwait(false);
                    if (failedResult && attempt.IsAttemptToFix)
                    {
                        break;
                    }
                }

                // Calculate final results
                returnValueList = GetFinalResults(results, preserveFailure: attempt.IsAttemptToFix);
            }
        }
        else if (testOptimization.FlakyRetryFeature?.Enabled == true && attempt.ResultStatus == TestStatus.Fail)
        {
            // check if is the first execution and the dynamic instrumentation feature is enabled
            if (testOptimization.DynamicInstrumentationFeature?.Enabled == true)
            {
                // let's wait for the instrumentation of an exception has been done
                Common.Log.Debug("TestMethodAttributeExecuteIntegration: First execution with an exception detected. Waiting for the exception instrumentation.");
                testOptimization.DynamicInstrumentationFeature.WaitForExceptionInstrumentation(TestOptimizationDynamicInstrumentationFeature.DefaultExceptionHandlerTimeout).SafeWait();
                Common.Log.Debug("TestMethodAttributeExecuteIntegration: Exception instrumentation was set or timed out.");
            }

            // Flaky retry is enabled and the test failed
            Interlocked.CompareExchange(ref _totalRetries, testOptimization.FlakyRetryFeature?.TotalFlakyRetryCount ?? TestOptimizationFlakyRetryFeature.TotalFlakyRetryCountDefault, -1);
            var remainingRetries = testOptimization.FlakyRetryFeature?.GetFlakyRetryCount(attempt.Duration) ?? TestOptimizationFlakyRetryFeature.FlakyRetryCountDefault;
            if (remainingRetries > 0)
            {
                var retryState = new RetryState
                {
                    IsARetry = true,
                    SelectedRetryMode = TestRetryMode.AutomaticTestRetry,
                    TotalExecutions = 1 + remainingRetries,
                    InitialExecutionPassed = attempt.InitialExecutionPassed,
                    InitialExecutionFailed = attempt.InitialExecutionFailed,
                };

                // Handle retries
                var results = new List<IList> { returnValueList };
                for (var i = 0; i < remainingRetries; i++)
                {
                    retryState.IsLastRetry = i == remainingRetries - 1;

                    if (Interlocked.Decrement(ref _totalRetries) <= 0)
                    {
                        Common.Log.Debug("TestMethodAttributeExecuteIntegration: FlakyRetry: Exceeded number of total retries. [{Number}]", testOptimization.FlakyRetryFeature?.TotalFlakyRetryCount);
                        break;
                    }

                    Common.Log.Debug<int>("TestMethodAttributeExecuteIntegration: FlakyRetry: [Retry {Num}] Running retry...", i + 1);
                    var failedResult = await RunRetryAsync(testMethod, testMethodState, retryState, results, retryDisplayName).ConfigureAwait(false);

                    // If the retried test passed, we can stop the retries
                    if (!failedResult)
                    {
                        Common.Log.Debug<int>("TestMethodAttributeExecuteIntegration: FlakyRetry: [Retry {Num}] Test passed in retry.", i + 1);
                        break;
                    }
                }

                // Calculate final results
                returnValueList = GetFinalResults(results);
            }
        }

        return returnValueList;

        static Task<bool> RunRetryAsync(ITestMethod testMethod, TestRunnerState testMethodState, RetryState retryState, List<IList> resultsCollection, string? retryDisplayName)
            => testMethodState.RetryContext is { } context
                   ? context.RunAsync(() => InvokeRetryAsync(testMethod, testMethodState, retryState, resultsCollection, retryDisplayName))
                   : InvokeRetryAsync(testMethod, testMethodState, retryState, resultsCollection, retryDisplayName);

        static async Task<bool> InvokeRetryAsync(ITestMethod testMethod, TestRunnerState testMethodState, RetryState retryState, List<IList> resultsCollection, string? retryDisplayName)
        {
            var retryTest = MsTestIntegration.OnMethodBegin(testMethod, testMethod.Type, isRetry: true);
            if (retryTest is not null && !StringUtil.IsNullOrEmpty(retryDisplayName))
            {
                retryTest.SetName(retryDisplayName);
                MsTestIntegration.UpdateTestParameters(retryTest, testMethod, retryDisplayName);
            }

            object? retryTestResult = null;
            Exception? retryException = null;
            var hasFailed = false;
            try
            {
                if (testMethodState.TestMethod is ITestMethodV4 testMethodV4)
                {
                    retryTestResult = await testMethodV4.InvokeAsync(testMethod.Arguments);
                }
                else if (testMethodState.TestMethod is ITestMethodV3 testMethodV3)
                {
                    retryTestResult = testMethodV3.Invoke(testMethod.Arguments);
                }
                else
                {
                    Common.Log.Warning("TestMethodAttributeExecuteIntegration: Unknown ITestMethod type {TestMethodType} for retry execution", testMethodState.TestMethod.GetType().FullName);
                }
            }
            catch (Exception ex)
            {
                retryException = ex;
            }
            finally
            {
                // Every result of the failing execution must see it as the last one.
                if (retryState.SelectedRetryMode == TestRetryMode.AttemptToFix && HasFailedResult(retryTestResult as IList ?? new List<object?> { retryTestResult }, retryException))
                {
                    retryState.IsLastRetry = true;
                }

                if (retryDisplayName is not null && retryTestResult.TryDuckCast<ITestResult>(out var namedResult))
                {
                    namedResult.DisplayName = retryDisplayName;
                }

                if (retryTestResult is IList { Count: > 0 } retryTestResultList)
                {
                    for (var j = 0; j < retryTestResultList.Count; j++)
                    {
                        var ciRetryTest = j == 0 ? retryTest : MsTestIntegration.OnMethodBegin(testMethod, testMethod.Type, isRetry: true, retryTest?.StartTime);
                        if (ciRetryTest is null)
                        {
                            continue;
                        }

                        if (HandleTestResult(ciRetryTest, testMethod, retryTestResultList[j].DuckCast<ITestResult>()!, retryException, retryState, testMethodState.Execution) == TestStatus.Fail)
                        {
                            hasFailed = true;
                        }
                    }

                    resultsCollection.Add(retryTestResultList);
                }
                else
                {
                    if (retryTest is not null && HandleTestResult(retryTest, testMethod, retryTestResult.DuckCast<ITestResult>()!, retryException, retryState, testMethodState.Execution) == TestStatus.Fail)
                    {
                        hasFailed = true;
                    }

                    resultsCollection.Add(new List<object?> { retryTestResult });
                }
            }

            return hasFailed;
        }
    }

    /// <summary>
    /// Records one executor result and either closes its test or defers closure for native retry tags.
    /// </summary>
    private static TestStatus HandleTestResult<TTestMethod, TTestResult>(Test test, TTestMethod testMethod, TTestResult testResult, Exception? exception, RetryState retryState, MsTestExecution? execution)
        where TTestResult : ITestResult
    {
        var testException = testResult.TestFailureException?.InnerException ??
                            testResult.TestFailureException ??
                            exception;
        if (testException is not null)
        {
            var testExceptionType = testException.GetType();
            var testExceptionName = testExceptionType.Name;
            if (testExceptionName != "UnitTestAssertException" && testExceptionName != "AssertInconclusiveException")
            {
                test.SetErrorInfo(testException);
            }
            else
            {
                test.SetErrorInfo(testExceptionType.ToString(), testException.Message, testException.ToString());
            }
        }

        if (!string.IsNullOrEmpty(testResult.DisplayName) && test.Name != testResult.DisplayName)
        {
            test.SetName(testResult.DisplayName!);
            var testMethodProxy = (ITestMethod?)testMethod.DuckAs<ITestMethodV4>() ?? testMethod.DuckAs<ITestMethodV3>();
            if (testMethodProxy is null)
            {
                DuckTypeException.Throw("Failed to duck type the test method instance to ITestMethodV3 or ITestMethodV4.");
            }

            MsTestIntegration.UpdateTestParameters(test, testMethodProxy, testResult.DisplayName);
        }

        // Get display name for per-row caching - must be before exception branch
        var displayName = testResult.DisplayName ?? test.Name;
        var cacheKey = GetCacheKey(displayName);

        var shouldMaskOutcome = false;
        try
        {
            if (exception is not null)
            {
                // Track failure for ATF - both shared state and per-row cache
                if (retryState.SelectedRetryMode == TestRetryMode.AttemptToFix)
                {
                    retryState.AllAttemptsPassed = false;

                    // Cache per-row ATF failure for parameterized tests (retry path)
                    if (retryState.IsARetry && testMethod is not null)
                    {
                        SetAllAttemptsPassed(testMethod, cacheKey, allPassed: false);
                    }
                }

                // Track initial execution failure - both shared state and per-row cache
                if (!retryState.IsARetry)
                {
                    retryState.InitialExecutionFailed = true;
                    if (testMethod is not null)
                    {
                        SetInitialExecutionFailed(testMethod, cacheKey, failed: true);
                    }
                }

                // Set final_status before closing
                if (execution is not { HasNativeRetry: true })
                {
                    SetFinalStatusIfApplicable(test, testMethod, cacheKey, TestStatus.Fail, retryState);
                }

                FinishAttempt(TestStatus.Fail);
                return TestStatus.Fail;
            }

            var testStatus = GetStatusFromOutcome(testResult.Outcome);

            // Track pass status for final_status calculation
            if (retryState.IsARetry)
            {
                // Retry execution
                if (testStatus != TestStatus.Fail)
                {
                    retryState.AllRetriesFailed = false;
                }

                if (testStatus == TestStatus.Pass && testMethod is not null)
                {
                    retryState.AnyRetryPassed = true;

                    // Cache per-row retry pass result for parameterized tests
                    SetAnyRetryPassed(testMethod, cacheKey, passed: true);
                }
                else if (retryState.SelectedRetryMode == TestRetryMode.AttemptToFix && testStatus == TestStatus.Fail && testMethod is not null)
                {
                    retryState.AllAttemptsPassed = false;

                    // Cache per-row ATF failure for parameterized tests
                    SetAllAttemptsPassed(testMethod, cacheKey, allPassed: false);
                }
            }
            else
            {
                // Initial execution
                if (testStatus == TestStatus.Pass && testMethod is not null)
                {
                    retryState.InitialExecutionPassed = true;

                    // Cache per-row initial pass result for parameterized tests
                    SetInitialExecutionPassed(testMethod, cacheKey, passed: true);
                }
                else if (testStatus == TestStatus.Fail && testMethod is not null)
                {
                    retryState.InitialExecutionFailed = true;

                    // Cache per-row initial execution failure for ATF tracking
                    SetInitialExecutionFailed(testMethod, cacheKey, failed: true);
                }
            }

            // Set final_status before closing the test
            if (execution is not { HasNativeRetry: true })
            {
                SetFinalStatusIfApplicable(test, testMethod, cacheKey, testStatus, retryState);
            }

            // Determine if we should mask outcome (quarantined/ATF) - only on final execution
            var testTags = test.GetTags();
            if (testTags is not null)
            {
                ApplyRetryTags(testTags, retryState);
            }

            if (execution is not { HasNativeRetry: true } && TestOptimization.Instance.TestManagementFeature?.Enabled == true)
            {
                shouldMaskOutcome = testTags.ShouldMaskTestManagementOutcome();
            }

            switch (testStatus)
            {
                case TestStatus.Fail:
                    FinishAttempt(TestStatus.Fail);
                    return TestStatus.Fail;
                case TestStatus.Skip:
                    FinishAttempt(TestStatus.Skip, testException?.Message ?? string.Empty);
                    return TestStatus.Skip;
                case TestStatus.Pass:
                    FinishAttempt(TestStatus.Pass);
                    return TestStatus.Pass;
                default:
                    FinishAttempt(TestStatus.Fail);
                    return TestStatus.Fail;
            }
        }
        finally
        {
            if (shouldMaskOutcome)
            {
                Common.Log.Debug("TestMethodAttributeExecuteIntegration: Test is quarantined or disabled. Masking outcome.");
                testResult.Outcome = UnitTestOutcome.Ignored;
                testResult.TestFailureException = null;
            }
        }

        void FinishAttempt(TestStatus status, string? skipReason = null)
        {
            if (execution is { HasNativeRetry: true })
            {
                execution.FinishAttempt(test, testResult, status, skipReason, isDatadogRetry: retryState.IsARetry);
            }
            else
            {
                test.Close(status, status == TestStatus.Skip ? TimeSpan.Zero : null, skipReason);
            }
        }
    }

    /// <summary>
    /// Labels the current attempt without guessing whether the native policy will retry again.
    /// </summary>
    private static void ApplyRetryTags(Ci.Tagging.TestSpanTags testTags, RetryState retryState)
    {
        if (retryState.IsNativeRetry)
        {
            testTags.TestIsRetry = "true";
            testTags.TestRetryReason = null;
            return;
        }

        Common.ApplyRetryTags(testTags, retryState.IsARetry, retryState.SelectedRetryMode);
    }

    internal static TestStatus GetStatusFromOutcome(UnitTestOutcome outcome)
    {
        return outcome switch
        {
            UnitTestOutcome.Error or UnitTestOutcome.Failed or UnitTestOutcome.Timeout => TestStatus.Fail,
            UnitTestOutcome.Inconclusive or UnitTestOutcome.NotRunnable => TestStatus.Skip,
            UnitTestOutcome.Passed => TestStatus.Pass,
            _ => Unknown(outcome),
        };

        static TestStatus Unknown(UnitTestOutcome outcome)
        {
            Common.Log.Warning("TestMethodAttributeExecuteIntegration: Failed to handle the test status: {Outcome}", outcome);
            return TestStatus.Fail;
        }
    }

    private static void SetFinalStatusIfApplicable<TTestMethod>(Test test, TTestMethod testMethod, string cacheKey, TestStatus testStatus, RetryState retryState)
    {
        var testTags = test.GetTags();
        if (testTags is null)
        {
            return;
        }

        // Per-span guard to prevent duplicate setting
        if (testTags.FinalStatus is not null)
        {
            return;
        }

        // Determine if this is a "final execution" for final_status calculation
        bool isFinalExecution;

        if (retryState.IsARetry)
        {
            // For retries, check various conditions
            var isAtrRetry = retryState.SelectedRetryMode == TestRetryMode.AutomaticTestRetry;

            // ATR early exit: test actually passed (Skip doesn't trigger early exit)
            var isAtrEarlyExit = isAtrRetry && testStatus == TestStatus.Pass;

            // ATR budget exhaustion: test failed and budget is about to run out
            // This check runs before retry scheduling decrements the shared ATR budget.
            // <= 1 means this failure is effectively final because the next decrement exhausts budget.
            var isAtrBudgetExhausted = isAtrRetry && testStatus == TestStatus.Fail && GetRemainingAtrBudget() <= 1;

            isFinalExecution = retryState.IsLastRetry || isAtrEarlyExit || isAtrBudgetExhausted;
        }
        else
        {
            // Initial execution - it's final if no retries will happen
            // For EFD/ATF, retries will always happen
            // For ATR, retries happen only if test fails and ATR is enabled
            var atrEnabled = testTags.AutomationExclusions.AllowAutoRetry && !Common.IsAttemptToFix(testTags) && TestOptimization.Instance.FlakyRetryFeature?.Enabled == true;
            var willHaveAtrRetries = atrEnabled && testStatus == TestStatus.Fail;
            isFinalExecution = retryState.AttemptToFixFailed || (!retryState.RetriesUnconditionally && !willHaveAtrRetries);
        }

        if (!isFinalExecution)
        {
            return;
        }

        // Only set retry-specific tags for tests with actual retries
        if (retryState.TotalExecutions > 1)
        {
            if (retryState.AllRetriesFailed && retryState.SelectedRetryMode != TestRetryMode.AttemptToFix)
            {
                testTags.HasFailedAllRetries = "true";
            }
        }

        // Calculate final_status using PER-ROW CACHE for parameterized tests
        // This ensures each row gets the correct final_status based on its own execution results,
        // not the shared RetryState which aggregates across all rows
        bool anyExecutionPassed;
        bool anyExecutionFailed;
        if (retryState.TotalExecutions == 1)
        {
            // Single execution: current status determines pass/fail
            anyExecutionPassed = testStatus == TestStatus.Pass;
            anyExecutionFailed = testStatus == TestStatus.Fail;
        }
        else if (testMethod is not null)
        {
            // Retry: use per-row cache for correct parameterized test handling
            var initialPassed = GetInitialExecutionPassed(testMethod, cacheKey);
            var initialFailed = GetInitialExecutionFailed(testMethod, cacheKey);
            var retryPassed = GetAnyRetryPassed(testMethod, cacheKey);
            var allAttemptsPassed = GetAllAttemptsPassed(testMethod, cacheKey);
            anyExecutionPassed = initialPassed || retryPassed;
            // For ATF: any actual failure (initial or retry) means the fix didn't work (test is still flaky)
            // Note: skip does NOT count as failure per ATF semantics
            anyExecutionFailed = initialFailed || !allAttemptsPassed;
        }
        else
        {
            // Fallback: use shared RetryState (shouldn't happen in normal flow)
            anyExecutionPassed = retryState.InitialExecutionPassed || retryState.AnyRetryPassed;
            // Use explicit InitialExecutionFailed - skip does NOT count as failure per ATF semantics
            anyExecutionFailed = retryState.InitialExecutionFailed || !retryState.AllAttemptsPassed;
        }

        var isSkippedOrInconclusive = testStatus == TestStatus.Skip;
        testTags.FinalStatus = Common.CalculateFinalStatus(anyExecutionPassed, anyExecutionFailed, isSkippedOrInconclusive, testTags);

        // ATF: AttemptToFixPassed should be consistent with final_status
        // If any execution failed, the fix didn't work
        if ((retryState.TotalExecutions > 1 || anyExecutionFailed) && retryState.SelectedRetryMode == TestRetryMode.AttemptToFix)
        {
            testTags.AttemptToFixPassed = anyExecutionFailed ? "false" : "true";
        }
    }

    private static bool HasFailedResult(IList results, Exception? exception)
    {
        if (exception is not null)
        {
            return true;
        }

        foreach (var result in results)
        {
            if (result.TryDuckCast<ITestResult>(out var testResult) && GetStatusFromOutcome(testResult.Outcome) == TestStatus.Fail)
            {
                return true;
            }
        }

        return false;
    }

    private static IList GetFinalResults(List<IList> executionStatuses, bool preserveFailure = false)
    {
        var lstExceptions = new List<Exception>();
        var initialResults = executionStatuses[0];
        List<object?> lstResultsFromDifferentRuns = new();
        var finalResults = new object[initialResults.Count];
        for (var i = 0; i < initialResults.Count; i++)
        {
            foreach (var execution in executionStatuses)
            {
                if (i < execution.Count)
                {
                    lstResultsFromDifferentRuns.Add(execution[i]);
                }
            }

            finalResults[i] = GetResultFromRetries(lstResultsFromDifferentRuns);
            lstResultsFromDifferentRuns.Clear();
            lstExceptions.Clear();
        }

        for (var i = 0; i < initialResults.Count; i++)
        {
            initialResults[i] = finalResults[i];
        }

        return initialResults;

        object GetResultFromRetries(IList results)
        {
            ITestResult? finalResult = null;
            var resultsCount = 0;
            var duration = TimeSpan.Zero;
            foreach (var result in results)
            {
                if (result.TryDuckCast<ITestResult>(out var testResult))
                {
                    duration += testResult.Duration;
                    if (testResult.TestFailureException is { } testFailureException)
                    {
                        lstExceptions.Add(testFailureException);
                    }

                    // When preserving failures, a failure always wins, but a pass can still replace a skipped or inconclusive result.
                    var replacesFinalResult = preserveFailure
                                                  ? finalResult is not null && GetStatusFromOutcome(finalResult.Outcome) != TestStatus.Fail && (GetStatusFromOutcome(testResult.Outcome) == TestStatus.Fail || testResult.Outcome == UnitTestOutcome.Passed)
                                                  : testResult.Outcome == UnitTestOutcome.Passed;
                    if (resultsCount++ == 0 || replacesFinalResult)
                    {
                        finalResult = testResult;
                    }
                }
            }

            if (finalResult is null)
            {
                ThrowHelper.ThrowNullReferenceException("Failed to get the final result from the retries");
            }

            finalResult.Duration = duration;
            if (finalResult.Outcome != UnitTestOutcome.Passed && lstExceptions.Count > 0)
            {
                finalResult.TestFailureException = new AggregateException(lstExceptions);
            }

            finalResult.InnerResultsCount = resultsCount;
            return finalResult.Instance!;
        }
    }

    /// <summary>
    /// Read-only snapshot of remaining ATR budget for pre-close checks.
    /// Value meanings: -1 = uninitialized, 0 = exhausted, positive = nominally available.
    /// This value is read before retry scheduling decrements budget, so values of 1 or 0 mean no
    /// further retry can run after the current failed execution.
    /// </summary>
    internal static int GetRemainingAtrBudget()
        => Interlocked.CompareExchange(ref _totalRetries, 0, 0);

    /// <summary>
    /// Gets the cache key for per-row tracking. Uses displayName (includes parameter values for parameterized tests).
    /// Falls back to a default key if displayName is null/empty to avoid collision.
    /// </summary>
    private static string GetCacheKey(string? displayName)
    {
        // For parameterized tests: displayName includes parameter values (e.g., "TestMethod (1, 2)")
        // For non-parameterized tests: displayName may be empty, use a default fallback
        if (StringUtil.IsNullOrEmpty(displayName))
        {
            return "__default__";
        }

        return displayName;
    }

    /// <summary>
    /// Gets whether the initial execution passed for a specific parameterized row.
    /// </summary>
    private static bool GetInitialExecutionPassed(object testMethodKey, string cacheKey)
    {
        if (InitialExecutionPassedCache.TryGetValue(testMethodKey, out var cache) && cache.TryGetValue(cacheKey, out var passed))
        {
            return passed;
        }

        return false; // Default: assume initial failed if not cached
    }

    /// <summary>
    /// Sets whether the initial execution passed for a specific parameterized row.
    /// </summary>
    private static void SetInitialExecutionPassed(object testMethodKey, string cacheKey, bool passed)
    {
        var cache = InitialExecutionPassedCache.GetOrCreateValue(testMethodKey);
        cache[cacheKey] = passed;
    }

    /// <summary>
    /// Gets whether any retry execution passed for a specific parameterized row.
    /// </summary>
    private static bool GetAnyRetryPassed(object testMethodKey, string cacheKey)
    {
        if (AnyRetryPassedCache.TryGetValue(testMethodKey, out var cache) && cache.TryGetValue(cacheKey, out var passed))
        {
            return passed;
        }

        return false; // Default: no retry has passed yet
    }

    /// <summary>
    /// Sets whether any retry execution passed for a specific parameterized row.
    /// </summary>
    private static void SetAnyRetryPassed(object testMethodKey, string cacheKey, bool passed)
    {
        var cache = AnyRetryPassedCache.GetOrCreateValue(testMethodKey);
        cache.AddOrUpdate(cacheKey, static (_, p) => p, static (_, v, p) => p || v, passed);
    }

    /// <summary>
    /// Gets whether the initial execution failed for a specific parameterized row.
    /// </summary>
    private static bool GetInitialExecutionFailed(object testMethodKey, string cacheKey)
    {
        if (InitialExecutionFailedCache.TryGetValue(testMethodKey, out var cache) && cache.TryGetValue(cacheKey, out var failed))
        {
            return failed;
        }

        return false; // Default: assume initial didn't fail if not cached
    }

    /// <summary>
    /// Sets whether the initial execution failed for a specific parameterized row.
    /// </summary>
    private static void SetInitialExecutionFailed(object testMethodKey, string cacheKey, bool failed)
    {
        var cache = InitialExecutionFailedCache.GetOrCreateValue(testMethodKey);
        cache[cacheKey] = failed;
    }

    /// <summary>
    /// Gets whether all attempts passed for a specific parameterized row (ATF tracking).
    /// </summary>
    private static bool GetAllAttemptsPassed(object testMethodKey, string cacheKey)
    {
        if (AllAttemptsPassedCache.TryGetValue(testMethodKey, out var cache) && cache.TryGetValue(cacheKey, out var allPassed))
        {
            return allPassed;
        }

        return true; // Default: assume all passed until a failure is recorded
    }

    /// <summary>
    /// Sets whether all attempts passed for a specific parameterized row (ATF tracking).
    /// </summary>
    private static void SetAllAttemptsPassed(object testMethodKey, string cacheKey, bool allPassed)
    {
        var cache = AllAttemptsPassedCache.GetOrCreateValue(testMethodKey);
        cache[cacheKey] = allPassed;
    }

    internal readonly struct TestRunnerState
    {
        private readonly TraceClock _clock;
        public readonly ITestMethod TestMethod;
        public readonly Test? Test;
        public readonly DateTimeOffset StartTime;
        public readonly MsTestExecution? Execution;
        public readonly MsTestRetryContext? RetryContext;
        public readonly int NativeRowIndex;

        public TestRunnerState(ITestMethod testMethod, Test? test, MsTestExecution? execution, MsTestRetryContext? retryContext)
        {
            Execution = execution;
            NativeRowIndex = execution?.NextNativeRowIndex ?? 0;
            RetryContext = retryContext;
            TestMethod = testMethod;
            Test = test;
            _clock = TraceClock.Instance;
            StartTime = _clock.UtcNow;
        }

        public TimeSpan Elapsed => _clock.UtcNow - StartTime;
    }

    private sealed class RetryState
    {
        public bool IsNativeRetry { get; set; }

        public bool IsARetry { get; set; }

        public bool IsLastRetry { get; set; }

        public bool AllAttemptsPassed { get; set; } = true;

        public bool AllRetriesFailed { get; set; } = true;

        public TestRetryMode SelectedRetryMode { get; set; } = TestRetryMode.None;

        /// <summary>
        /// Gets or sets a value indicating whether the initial execution failed an Attempt to Fix, which stops its retries.
        /// </summary>
        public bool AttemptToFixFailed { get; set; }

        public bool RetriesUnconditionally => SelectedRetryMode is TestRetryMode.EarlyFlakeDetection or TestRetryMode.AttemptToFix;

        /// <summary>
        /// Gets or sets a value indicating whether the initial execution passed. Only PASS counts as passed, not SKIP.
        /// </summary>
        public bool InitialExecutionPassed { get; set; }

        /// <summary>
        /// Gets or sets a value indicating whether the initial execution failed. Only FAIL counts as failed, not SKIP.
        /// Used for ATF final_status calculation.
        /// </summary>
        public bool InitialExecutionFailed { get; set; }

        /// <summary>
        /// Gets or sets a value indicating whether any retry execution passed. Only PASS counts as passed, not SKIP.
        /// Used for final_status calculation.
        /// </summary>
        public bool AnyRetryPassed { get; set; }

        /// <summary>
        /// Gets or sets the total number of executions for this test (1 = single execution, >1 = has retries).
        /// </summary>
        public int TotalExecutions { get; set; } = 1;
    }
}
