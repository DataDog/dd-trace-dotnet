// <copyright file="RuntimeAsyncProbesTests.cs" company="Datadog">
// Unless explicitly stated otherwise all files in this repository are licensed under the Apache 2 License.
// This product includes software developed at Datadog (https://www.datadoghq.com/). Copyright 2017 Datadog, Inc.
// </copyright>

#if NET11_0_OR_GREATER

using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using Datadog.Trace.Debugger.IntegrationTests.Helpers;
using Datadog.Trace.TestHelpers;
using Samples.Probes.TestRuns;
using Samples.Probes.TestRuns.SmokeTests;
using VerifyXunit;
using Xunit;
using Xunit.Abstractions;

namespace Datadog.Trace.Debugger.IntegrationTests;

/// <summary>
/// Runs the async probe tests against the runtime-async build of Samples.Probes, where the async test methods are
/// compiled as .NET 11 runtime-async methods instead of state machines.
/// </summary>
[Collection(nameof(ProbesTests))]
[UsesVerify]
public class RuntimeAsyncProbesTests : ProbesTestsBase
{
    public RuntimeAsyncProbesTests(ITestOutputHelper output)
        : base("Probes", "ProbeTests.RuntimeAsync", output)
    {
        // Built with DD_RuntimeAsync=true, see Samples.Probes.csproj
        EnvironmentHelper.ArtifactsPivotSuffix = "_runtime_async";
    }

    public static IEnumerable<object[]> AsyncProbeTests() =>
        DebuggerTestHelper.AllTestDescriptions()
                          .Where(data => ((ProbeTestDescription)data[0]).TestType.GetInterface(nameof(IAsyncRun)) is not null);

    [SkippableTheory]
    [Trait("Category", "EndToEnd")]
    [Trait("RunOnWindows", "True")]
    [MemberData(nameof(AsyncProbeTests))]
    [Flaky("This test fails for various different reasons and needs investigating")]
    public async Task MethodProbeTest(ProbeTestDescription testDescription)
    {
        if (!testDescription.IsOptimized)
        {
            throw new SkipException("Runtime-async probe tests have approvals for optimized code only.");
        }

        SkipIfApprovalsDifferOnLinux(testDescription.TestType);
        await RunMethodProbeTests(testDescription, useStatsD: true);
    }

    private protected override void AdjustExpectations(Type testType, ProbeAttributeBase probeTestData)
    {
        if (testType == typeof(AsyncGenericClass) || testType == typeof(AsyncGenericMethod) || testType == typeof(AsyncWithGenericArgumentAndLocal))
        {
            // Optimized builds give these a generic struct state machine, which we cannot instrument. Runtime-async has no state machine.
            probeTestData.ExpectedNumberOfSnapshots = 1;
            probeTestData.ExpectProbeStatusFailure = false;
        }
        else if (testType == typeof(AsyncGenericMethodWithLineProbeTest))
        {
            // Both probes are on an instance method of a generic struct, which DI does not yet instrument for runtime-async methods, so the method probe reports an error too.
            probeTestData.ExpectProbeStatusFailure = true;
        }
        else if (testType == typeof(AsyncStaticType) && probeTestData is LineProbeTestDataAttribute)
        {
            // The probe is on the closing brace, which has no IL here because the method ends with `return lastName;`.
            probeTestData.ExpectedNumberOfSnapshots = 0;
            probeTestData.ExpectProbeStatusFailure = true;
        }
    }
}

#endif
