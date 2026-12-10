// <copyright file="AspNetCore5ExceptionReplayRuntimeAsyncTests.cs" company="Datadog">
// Unless explicitly stated otherwise all files in this repository are licensed under the Apache 2 License.
// This product includes software developed at Datadog (https://www.datadoghq.com/). Copyright 2017 Datadog, Inc.
// </copyright>

#if NET11_0_OR_GREATER

using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Datadog.Trace.Configuration;
using Datadog.Trace.TestHelpers;
using FluentAssertions;
using Xunit;
using Xunit.Abstractions;

namespace Datadog.Trace.Debugger.IntegrationTests.ExceptionReplay;

/// <summary>
/// Exception Replay when the exception goes through .NET 11 runtime-async methods (the runtime-async build of the samples).
/// </summary>
[CollectionDefinition(nameof(AspNetCore5ExceptionReplayRuntimeAsyncTests), DisableParallelization = true)]
[Collection(nameof(AspNetCore5ExceptionReplayRuntimeAsyncTests))]
public class AspNetCore5ExceptionReplayRuntimeAsyncTests : AspNetBase, IClassFixture<AspNetCoreTestFixture>
{
    // Internal to the sample, so referenced by name
    private const string RecursiveExceptionTest = "Samples.Probes.TestRuns.ExceptionReplay.RecursiveExceptionTest";
    private const string SampleClassName = "RecursiveExceptionTest";
    private const string RecursiveMethod = "Recursive";
    private const string RecursiveLambdaPrefix = "<Recursive>b__";
    private const string ExceptionReplayPhaseTag = "_dd.di._er";
    private const string FrameFunctionTagSuffix = ".frame_data.function";
    private const string FrameClassNameTagSuffix = ".frame_data.class_name";
    private const string NoCaptureReasonTagSuffix = ".no_capture_reason";
    private const int MaxAttempts = 8;

    public AspNetCore5ExceptionReplayRuntimeAsyncTests(AspNetCoreTestFixture fixture, ITestOutputHelper outputHelper)
        : base("AspNetCore5", outputHelper)
    {
        // Built with DD_RuntimeAsync=true, see Samples.Debugger.AspNetCore5.csproj
        EnvironmentHelper.ArtifactsPivotSuffix = "_runtime_async";

        SetEnvironmentVariable(ConfigurationKeys.Debugger.ExceptionReplayEnabled, "true");
        SetEnvironmentVariable(ConfigurationKeys.Debugger.DynamicInstrumentationEnabled, "false");
        SetEnvironmentVariable(ConfigurationKeys.Rcm.PollInterval, "100");
        SetEnvironmentVariable(ConfigurationKeys.Debugger.DiagnosticsInterval, "1");
        SetEnvironmentVariable("DD_CLR_ENABLE_INLINING", "0");
        SetEnvironmentVariable("ASPNETCORE_ENVIRONMENT", "Production");

        // See https://github.com/dotnet/runtime/issues/91963
        SetEnvironmentVariable("COMPLUS_ForceEnc", "0");

        Fixture = fixture;
        Fixture.SetOutput(outputHelper);
    }

    protected AspNetCoreTestFixture Fixture { get; }

    public override void Dispose()
    {
        base.Dispose();
        Fixture.SetOutput(null);
    }

    [SkippableFact]
    [Trait("Category", "EndToEnd")]
    [Trait("RunOnWindows", "True")]
    public async Task RecursiveException_CapturesRuntimeAsyncFrames()
    {
        var url = $"/RunTest/{RecursiveExceptionTest}";

        IncludeAllHttpSpans = true;
        await Fixture.TryStartApp(this);
        SetHttpPort(Fixture.HttpPort);

        MockSpan capturedSpan = null;

        // The first throw arms Exception Replay, and a later throw runs the rewritten methods.
        // Nothing reports when the rewrite is done, so poll.
        // Exception Replay captures an exception once, so stop at the first span with captured frames.
        for (var attempt = 1; attempt <= MaxAttempts; attempt++)
        {
            var spans = await SendRequestsAsync(Fixture.Agent, [url]);

            Fixture.Process.HasExited.Should().BeFalse("after request {0}", attempt);

            var erroredSpan = spans.Should().Contain(x => x.Tags != null && x.Tags.ContainsKey(Tags.ErrorStack)).Which;
            erroredSpan.GetTag(Tags.ErrorType).Should().Be(typeof(AbandonedMutexException).FullName);

            Output.WriteLine($"Attempt {attempt}: {ExceptionReplayPhaseTag}={erroredSpan.GetTag(ExceptionReplayPhaseTag)}");
            foreach (var tag in erroredSpan.Tags.Where(tag => tag.Key.EndsWith(NoCaptureReasonTagSuffix, StringComparison.Ordinal)))
            {
                Output.WriteLine($"{tag.Key}={tag.Value}");
            }

            if (erroredSpan.Tags.Keys.Any(key => key.EndsWith(FrameFunctionTagSuffix, StringComparison.Ordinal)))
            {
                capturedSpan = erroredSpan;
                break;
            }

            await Task.Delay(250);
        }

        capturedSpan.Should().NotBeNull("Exception Replay should capture the exception within {0} requests", MaxAttempts);

        var capturedSampleFunctions = new List<string>();
        foreach (var tag in capturedSpan.Tags.Where(tag => tag.Key.EndsWith(FrameFunctionTagSuffix, StringComparison.Ordinal)))
        {
            var className = capturedSpan.GetTag(tag.Key[..^FrameFunctionTagSuffix.Length] + FrameClassNameTagSuffix);
            Output.WriteLine($"Captured {className}.{tag.Value}");
            if (className == SampleClassName)
            {
                capturedSampleFunctions.Add(tag.Value);
            }
        }

        // With state machines, these frames would be captured as MoveNext of <Recursive>d__N and <<Recursive>b__N_0>d
        capturedSampleFunctions.Should()
                               .Contain(RecursiveMethod)
                               .And.Contain(function => function.StartsWith(RecursiveLambdaPrefix, StringComparison.Ordinal));
    }
}

#endif
