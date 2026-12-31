// <copyright file="NUnitIntegration.cs" company="Datadog">
// Unless explicitly stated otherwise all files in this repository are licensed under the Apache 2 License.
// This product includes software developed at Datadog (https://www.datadoghq.com/). Copyright 2017 Datadog, Inc.
// </copyright>

#nullable enable

using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Threading;
using Datadog.Trace.Ci;
using Datadog.Trace.Ci.Tags;
using Datadog.Trace.Configuration;
using Datadog.Trace.DuckTyping;
using Datadog.Trace.Logging;
using Datadog.Trace.OpenTelemetry.Traces;

namespace Datadog.Trace.ClrProfiler.AutoInstrumentation.Testing.NUnit;

internal static class NUnitIntegration
{
    internal const string TestModuleConst = "Assembly";
    internal const string TestSuiteConst = "TestFixture";

    private static readonly ConditionalWeakTable<object, object> ModulesItems = new();
    private static readonly ConditionalWeakTable<object, object> SuiteItems = new();
    private static readonly ConditionalWeakTable<object, HashSet<object>> Prerequisites = new();
    private static readonly ConditionalWeakTable<object, object> PrerequisitesWithHiddenFailures = new();
    private static readonly Dictionary<string, WeakReference<Test>> Tests = new();

    internal const string IntegrationName = nameof(Configuration.IntegrationId.NUnit);
    internal const IntegrationId IntegrationId = Configuration.IntegrationId.NUnit;
    internal const string SkipReasonKey = "_SKIPREASON";
    internal static readonly IDatadogLogger Log = DatadogLogging.GetLoggerFor(typeof(NUnitIntegration));

    private static long _totalTestCases;
    private static long _newTestCases;

    internal static bool IsEnabled => TestOptimization.Instance.IsRunning && Tracer.Instance.CurrentTraceSettings.Settings.IsIntegrationEnabled(IntegrationId);

    internal static Test? GetOrCreateTest(ITest currentTest, int repeatCount = 0, string? skipReasonOverride = null)
    {
        var key = StringUtil.Invariant($"{currentTest.Id}|{repeatCount}");
        lock (Tests)
        {
            if (Tests.TryGetValue(key, out var testReference) && testReference.TryGetTarget(out var test))
            {
                return test;
            }

            test = InternalCreateTest(currentTest, repeatCount > 0, skipReasonOverride);
            if (test is not null)
            {
                Tests[key] = new WeakReference<Test>(test);
            }

            return test;
        }
    }

    internal static void FinishTest(Test test, ITestResult testResult)
    {
        GetExceptionAndMessage(testResult, out var exceptionType, out var resultMessage);
        switch (testResult.ResultState.Status)
        {
            case TestStatus.Skipped or TestStatus.Inconclusive:
                ClearErrorInfo(test);
                test.Close(Ci.TestStatus.Skip, TimeSpan.Zero, resultMessage);
                break;
            case TestStatus.Failed:
                test.SetErrorInfo(exceptionType, resultMessage, testResult.StackTrace);
                test.Close(Ci.TestStatus.Fail);
                break;
            default:
                ClearErrorInfo(test);
                if (!string.IsNullOrEmpty(resultMessage))
                {
                    test.SetTag(TestTags.Message, resultMessage);
                }

                test.Close(Ci.TestStatus.Pass);
                break;
        }
    }

    private static void ClearErrorInfo(Test test)
    {
        // Native Repeat/Retry commands can end without failing after an exception captured by Reflect.InvokeMethod.
        // The completed NUnit result determines the outcome of the whole command.
        var span = test.GetInternalSpan();
        if (!span.Error)
        {
            return;
        }

        span.SetStatus(Status.Unset);
        span.SetTag(Tags.ErrorType, null);
        span.SetTag(Tags.ErrorMsg, null);
        span.SetTag(Tags.ErrorStack, null);
    }

    internal static TTestCommand CreateTestOptimizationTestCommand<TTestCommand>(TTestCommand testCommand)
    {
        if (testCommand.TryDuckCast<ITestCommand>(out var duckTypedTestCommand))
        {
            var retryTestCommand = new TestOptimizationTestCommand(duckTypedTestCommand);
            return (TTestCommand)retryTestCommand.DuckImplement(typeof(TTestCommand));
        }

        return testCommand;
    }

    internal static TestModule? GetTestModuleFrom(ITest? test)
    {
        if (test is null)
        {
            return null;
        }

        if (test.TestType != TestModuleConst)
        {
            test = GetParentWithTestType(test, TestModuleConst);
        }

        if (test is not null &&
            ModulesItems.TryGetValue(test.Instance!, out var moduleObject) &&
            moduleObject is TestModule module)
        {
            return module;
        }

        return null;
    }

    internal static void SetTestModuleTo(ITest test, TestModule module)
    {
        if (test.TestType == TestModuleConst)
        {
            ModulesItems.Add(test.Instance!, module);
        }
        else if (GetParentWithTestType(test, TestModuleConst) is { } assemblyITest)
        {
            ModulesItems.Add(assemblyITest.Instance!, module);
        }
    }

    internal static TestSuite? GetTestSuiteFrom(ITest? test)
    {
        if (test is null)
        {
            return null;
        }

        if (test.TestType != TestSuiteConst)
        {
            test = GetParentWithTestType(test, TestSuiteConst);
        }

        if (test is not null &&
            SuiteItems.TryGetValue(test.Instance!, out var suiteObject) &&
            suiteObject is TestSuite suite)
        {
            return suite;
        }

        return null;
    }

    internal static void SetTestSuiteTo(ITest test, TestSuite suite)
    {
        if (test.TestType == TestSuiteConst)
        {
            SuiteItems.Add(test.Instance!, suite);
        }
        else if (GetParentWithTestType(test, TestSuiteConst) is { } suiteITest)
        {
            SuiteItems.Add(suiteITest.Instance!, suite);
        }
    }

    internal static bool ShouldSkip(ITest currentTest, out bool isUnskippable, out bool isForcedRun, Dictionary<string, List<string>?>? traits = null)
        => ShouldSkip(currentTest, out isUnskippable, out isForcedRun, out _, traits);

    internal static bool ShouldSkip(ITest currentTest, out bool isUnskippable, out bool isForcedRun, out SkippableTest? skippableTest, Dictionary<string, List<string>?>? traits = null)
    {
        isUnskippable = false;
        isForcedRun = false;
        skippableTest = null;

        if (TestOptimization.Instance.Settings.IntelligentTestRunnerEnabled != true)
        {
            return false;
        }

        var testMethod = currentTest.Method?.MethodInfo;
        if (testMethod is null)
        {
            return false;
        }

        var testSuite = testMethod.DeclaringType?.FullName ?? string.Empty;
        var module = GetTestModuleFrom(currentTest);
        var moduleName = module?.Tags.Bundle ?? module?.Tags.Module;
        var itrShouldSkip = Common.ShouldSkip(testSuite, testMethod.Name, currentTest.Arguments, testMethod.GetParameters(), out var matchedSkippableTest, moduleName, currentTest.Name ?? string.Empty);
        if (traits is null)
        {
            ExtractTraits(currentTest, ref traits);
        }

        isUnskippable = traits?.ContainsKey(IntelligentTestRunnerTags.UnskippableTraitName) == true;
        isForcedRun = matchedSkippableTest is not null && isUnskippable;
        var shouldSkip = itrShouldSkip && !isUnskippable;
        skippableTest = shouldSkip ? matchedSkippableTest : null;
        return shouldSkip;
    }

    internal static bool HasDependencies(ITest currentTest)
    {
        // Older NUnit versions do not expose a dependency graph.
        if (!currentTest.Instance.TryDuckCast<TestWithDependencyStruct>(out _))
        {
            return false;
        }

        var test = currentTest;
        while (test?.Instance is { } instance)
        {
            if (instance.TryDuckCast<TestWithDependencyStruct>(out var dependency) && dependency.DependantTest?.Instance is not null)
            {
                return true;
            }

            var parent = test.Parent;
            if (parent?.Instance is { } parentInstance && IsPrerequisite(parentInstance, instance))
            {
                return true;
            }

            test = parent;
        }

        return false;
    }

    // Reports a test management result to NUnit as ignored, keeping the actual outcome in Datadog.
    // NUnit 5 runs dependents only when their prerequisite, or the prerequisite suite containing it, passes or ends with
    // a warning. Inside a dependency chain only failures are hidden, so NUnit schedules dependents from the real outcomes,
    // and a hidden failure still blocks the dependents of every prerequisite suite containing it.
    internal static bool TryHideResult(ITestResult result, string message)
    {
        var currentTest = result.Test;

        // Older NUnit versions do not expose a dependency graph.
        if (currentTest.Instance is { } currentInstance && currentInstance.TryDuckCast<TestWithDependencyStruct>(out _))
        {
            var isFailure = result.ResultState.Status == TestStatus.Failed;
            var test = currentTest;
            while (test?.Instance is { } instance)
            {
                var parent = test.Parent;
                if (parent?.Instance is { } parentInstance && IsPrerequisite(parentInstance, instance))
                {
                    if (!isFailure)
                    {
                        return false;
                    }

                    if (!ReferenceEquals(instance, currentInstance))
                    {
                        PrerequisitesWithHiddenFailures.GetValue(instance, static _ => new object());
                    }
                }

                test = parent;
            }
        }

        result.SetResult(result.ResultState.StaticIgnored, message, string.Empty);
        return true;
    }

    // Runs before a suite completes, while NUnit has not read its result to decide whether the dependents run.
    // Test cases are never marked, and only marked suites reach the lock taken by Remove.
    internal static void BlockDependentsOfHiddenFailures(ITest suite, ITestResult result)
    {
        if (suite.IsSuite &&
            suite.Instance is { } instance &&
            PrerequisitesWithHiddenFailures.TryGetValue(instance, out _) &&
            PrerequisitesWithHiddenFailures.Remove(instance) &&
            result.ResultState.Status is TestStatus.Passed or TestStatus.Warning)
        {
            result.SetResult(result.ResultState.StaticIgnored, "Flaky test failures in this prerequisite are hidden by Datadog.", string.Empty);
        }
    }

    private static bool IsPrerequisite(object parent, object test) => Prerequisites.GetValue(parent, GetPrerequisites).Contains(test);

    private static HashSet<object> GetPrerequisites(object parent)
    {
        // WorkItemBuilder prepares the graph before execution. Index each sibling group once,
        // including fixture and parameterized-method dependencies, without retaining the test tree.
        var prerequisites = new HashSet<object>();
        if (parent.DuckCast<ITest>().Tests is { } children)
        {
            foreach (var child in children)
            {
                if (child.TryDuckCast<TestWithDependencyStruct>(out var dependency) && dependency.DependantTest?.Instance is { } prerequisite)
                {
                    prerequisites.Add(prerequisite);
                }
            }
        }

        return prerequisites;
    }

    internal static void GetExceptionAndMessage(ITestResult result, out string exceptionType, out string resultMessage)
    {
        exceptionType = result.ResultState.Site switch
        {
            FailureSite.Child => "ChildException",
            FailureSite.Parent => "ParentException",
            FailureSite.Test => "TestException",
            FailureSite.SetUp => "SetUpException",
            FailureSite.TearDown => "TearDownException",
            _ => string.Empty
        };

        resultMessage = result.Message ?? string.Empty;
        while (true)
        {
            // Formatted result messages in NUnit contains the exception type and the type, but also can contain the origin so we can end up having something like:
            // SetUpException: System.Exception: Exception of type 'System.Exception' was thrown.
            // The goal of this algorithm is to extract the exception type and the message from the formatted message.
            var resultSplittedMessage = resultMessage.Split(':');
            var tmpExType = resultSplittedMessage[0].Trim();

            if (resultSplittedMessage.Length < 2 || string.IsNullOrWhiteSpace(tmpExType))
            {
                Common.Log.Debug("NUnitIntegration: Exception type: {ExceptionType}, Message: {ResultMessage}", exceptionType, resultMessage);
                break;
            }

            resultMessage = string.Join(':', resultSplittedMessage.Skip(1)).Trim();
            exceptionType = tmpExType;
        }
    }

    private static Test? InternalCreateTest(ITest currentTest, bool isRetry, string? skipReasonOverride)
    {
        var testMethod = currentTest.Method?.MethodInfo;
        var testMethodArguments = currentTest.Arguments;
        var testMethodProperties = currentTest.Properties;

        if (testMethod == null)
        {
            Log.Warning("NUnitIntegration: Test method cannot be found. ITest.Method(IMethodInfo).MethodInfo is null.");
            return null;
        }

        if (GetTestSuiteFrom(currentTest) is not { } suite)
        {
            return null;
        }

        var test = suite.CreateTest(testMethod.Name);
        var testTags = test.GetTags();
        TestAutomationExclusions.From(testMethod).ApplyTo(testTags);
        string? skipReason = skipReasonOverride;

        // Get test parameters
        var methodParameters = testMethod.GetParameters();
        if (methodParameters?.Length > 0)
        {
            test.SetParameters(Common.CreateTestParameters(testMethodArguments, methodParameters, currentTest.Name ?? string.Empty));
        }

        // Get traits
        Dictionary<string, List<string>?>? traits = null;
        if (testMethodProperties != null)
        {
            skipReason ??= testMethodProperties.Get(SkipReasonKey) as string;
            ExtractTraits(currentTest, ref traits);
        }

        if (traits?.Count > 0)
        {
            // Unskippable test
            if (TestOptimization.Instance.Settings.IntelligentTestRunnerEnabled)
            {
                ShouldSkip(currentTest, out var isUnskippable, out var isForcedRun, traits);
                testTags.Unskippable = isUnskippable ? "true" : "false";
                testTags.ForcedRun = isForcedRun ? "true" : "false";
                traits.Remove(IntelligentTestRunnerTags.UnskippableTraitName);
            }

            test.SetTraits(traits);
        }
        else if (TestOptimization.Instance.Settings.IntelligentTestRunnerEnabled)
        {
            // Unskippable test
            testTags.Unskippable = "false";
            testTags.ForcedRun = "false";
        }

        // Set known tests feature tags
        Common.SetKnownTestsFeatureTags(test);

        // Early flake detection flags
        Common.SetEarlyFlakeDetectionTestTagsAndAbortReason(test, isRetry, ref _newTestCases, ref _totalTestCases);

        // Flaky Retry
        Common.SetFlakyRetryTags(test, isRetry);

        // Test management feature
        Common.SetTestManagementFeature(test, isRetry);

        // Test code and code owners
        test.SetTestMethodInfo(testMethod);

        // Telemetry
        Tracer.Instance.TracerManager.Telemetry.IntegrationGeneratedSpan(IntegrationId);

        // Skip tests
        if (skipReason is not null)
        {
            testTags.FinalStatus = TestTags.StatusSkip;
            test.Close(Ci.TestStatus.Skip, skipReason: skipReason, duration: TimeSpan.Zero);
            return test;
        }

        test.ResetStartTime();
        return test;
    }

    private static void ExtractTraits(ITest currentTest, ref Dictionary<string, List<string>?>? traits)
    {
        if (currentTest?.Instance is null)
        {
            return;
        }

        if (currentTest.Parent is { Instance: { } })
        {
            ExtractTraits(currentTest.Parent, ref traits);
        }

        if (currentTest.Properties is { } properties)
        {
            var keys = properties.Keys;
            if (keys?.Count > 0)
            {
                foreach (var key in keys)
                {
                    if (key is SkipReasonKey or "_APPDOMAIN" or "_JOINTYPE" or "_PID" or "_PROVIDERSTACKTRACE")
                    {
                        continue;
                    }

                    var value = properties[key];
                    if (value is not null)
                    {
                        traits ??= new();
                        if (!traits.TryGetValue(key, out var lstValues))
                        {
                            lstValues = new List<string>();
                            traits[key] = lstValues;
                        }

                        foreach (var valObj in value)
                        {
                            if (valObj is null)
                            {
                                continue;
                            }

                            lstValues?.Add(valObj.ToString() ?? string.Empty);
                        }
                    }
                }
            }
        }
    }

    private static ITest? GetParentWithTestType(ITest test, string testType)
    {
        var parent = test?.Parent;
        if (parent?.Instance is null)
        {
            return null;
        }

        return parent.TestType == testType ? parent : GetParentWithTestType(parent, testType);
    }

    internal static void IncrementTotalTestCases()
    {
        Interlocked.Increment(ref _totalTestCases);
    }

    internal static string GetFrameworkVersion(Assembly assembly)
    {
        // AssemblyVersion can lag the package version: NUnit 4.6.1 ships 4.6.0.0 and every NUnit 5 release ships 5.0.0.0.
        // The informational version carries the package version. NUnit 3 does not define one.
        if (assembly.GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion is { Length: > 0 } informationalVersion)
        {
            var metadataIndex = informationalVersion.IndexOf('+');
            return metadataIndex < 0 ? informationalVersion : informationalVersion.Substring(0, metadataIndex);
        }

        return assembly.GetName().Version?.ToString() ?? string.Empty;
    }

    internal static void ReportDependencySkip(ICompositeWorkItem parent, ITestResult result)
    {
        var skipReason = result.Message ?? string.Empty;
        if (!result.Test.IsSuite)
        {
            // Test cases have no selected descendants, so the result already identifies the skipped test.
            GetOrCreateTest(result.Test, skipReasonOverride: skipReason);
            return;
        }

        if (parent.Children is { } children)
        {
            foreach (var child in children)
            {
                if (child.TryDuckCast<IWorkItem>(out var workItem) && ReferenceEquals(workItem.Result.Instance, result.Instance))
                {
                    ReportDependencySkip(workItem, skipReason);
                    return;
                }
            }
        }
    }

    private static void ReportDependencySkip(IWorkItem workItem, string skipReason)
    {
        var currentTest = workItem.Test;
        TestSuite? skippedSuite = null;
        if (currentTest.TestType == TestSuiteConst && GetTestSuiteFrom(currentTest) is null && GetTestModuleFrom(currentTest) is { } module)
        {
            skippedSuite = module.GetOrCreateSuite(currentTest.FullName);
            SetTestSuiteTo(currentTest, skippedSuite);
        }

        if (currentTest.IsSuite)
        {
            // WorkItems contain the effective selection, including prerequisites forced into the run.
            // The discovered Test.Tests tree also contains cases excluded by the execution filter.
            if (workItem.Instance.TryDuckCast<ICompositeWorkItem>(out var composite) && composite.Children is { } children)
            {
                foreach (var child in children)
                {
                    if (child.TryDuckCast<IWorkItem>(out var childWorkItem))
                    {
                        ReportDependencySkip(childWorkItem, skipReason);
                    }
                }
            }
        }
        else
        {
            GetOrCreateTest(currentTest, skipReasonOverride: skipReason);
        }

        if (skippedSuite is not null)
        {
            skippedSuite.Tags.Status = TestTags.StatusSkip;
            skippedSuite.Close(TimeSpan.Zero);
        }
    }
}
