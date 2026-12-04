// <copyright file="AspNetCoreMinimalApisBaggageTests.cs" company="Datadog">
// Unless explicitly stated otherwise all files in this repository are licensed under the Apache 2 License.
// This product includes software developed at Datadog (https://www.datadoghq.com/). Copyright 2017 Datadog, Inc.
// </copyright>

#if NET6_0_OR_GREATER
#pragma warning disable SA1402 // File may only contain a single class
#pragma warning disable SA1649 // File name must match first type name
using System.Collections.Generic;
using System.Net;
using System.Net.Http;
using System.Threading.Tasks;
using Datadog.Trace.Configuration;
using Datadog.Trace.TestHelpers;
using FluentAssertions;
using Xunit;
using Xunit.Abstractions;

namespace Datadog.Trace.ClrProfiler.IntegrationTests.AspNetCore
{
    public class AspNetCoreMinimalApisBaggageSafeFlowTests : AspNetCoreMinimalApisBaggageTests
    {
        public AspNetCoreMinimalApisBaggageSafeFlowTests(AspNetCoreTestFixture fixture, ITestOutputHelper output)
            : base(fixture, output, legacyFlow: false, AspNetCoreFeatureFlags.None)
        {
        }
    }

    public class AspNetCoreMinimalApisBaggageLegacyFlowTests : AspNetCoreMinimalApisBaggageTests
    {
        public AspNetCoreMinimalApisBaggageLegacyFlowTests(AspNetCoreTestFixture fixture, ITestOutputHelper output)
            : base(fixture, output, legacyFlow: true, AspNetCoreFeatureFlags.None)
        {
        }
    }

    public abstract class AspNetCoreMinimalApisBaggageTests : AspNetCoreMvcTestBase
    {
        private readonly bool _legacyFlow;

        protected AspNetCoreMinimalApisBaggageTests(AspNetCoreTestFixture fixture, ITestOutputHelper output, bool legacyFlow, AspNetCoreFeatureFlags flags)
            : base("AspNetCoreMinimalApis", fixture, output, flags)
        {
            _legacyFlow = legacyFlow;
            SetEnvironmentVariable(ConfigurationKeys.FeatureFlags.OpenTelemetryEnabled, "true");
            SetEnvironmentVariable("SAMPLE_OTEL_BAGGAGE_LEGACY_FLOW", legacyFlow ? "true" : "false");
        }

        [SkippableFact]
        [Trait("Category", "EndToEnd")]
        [Trait("RunOnWindows", "True")]
        [Trait("SupportsInstrumentationVerification", "True")]
        public async Task OtelBaggageExecutionContextIntegration()
        {
            SetInstrumentationVerification();
            await Fixture.TryStartApp(this);

            using var request = Fixture.CreateRequest(HttpMethod.Get, "/otel-baggage/execution-context");
            (await Fixture.SendHttpRequest(request)).Should().Be(HttpStatusCode.OK);

            var spans = await Fixture.Agent.WaitForSpansAsync(1, operationName: "BaggageFlow");
            var span = spans.Should().ContainSingle().Which;
            span.GetTag("baggage.same-reference").Should().Be(_legacyFlow.ToString());

            // These test results are strongly tied to the series of baggage operations in OtelBaggageFlowController.
            // These assertions must remain in sync with the controller updates, but the output is deterministic and should
            // require few updates, if any.
            var expectedBaggage = new Dictionary<string, string>
            {
                ["initial"] = "parent=1",
                ["set"] = "parent=1,set=2",
                ["set-items"] = "items=3,parent=1,set=2",
                ["remove"] = "items=3,parent=1",
                ["explicit-empty"] = "only=4",
                ["clear"] = string.Empty,
                ["parent"] = "parent=1",
                ["child"] = "child=2,parent=1",
                ["after-child-async"] = _legacyFlow ? "child=2,parent=1" : "parent=1",
                ["forked-parent"] = "parent=1",
                ["forked-child-before-write"] = _legacyFlow ? "after-fork=3,parent=1" : "parent=1",
                ["forked-child-after-write"] = _legacyFlow ? "after-fork=3,forked=4,parent=1" : "forked=4,parent=1",
                ["parent-after-forked-child-completes"] = _legacyFlow ? "after-fork=3,forked=4,parent=1" : "after-fork=3,parent=1",
            };

            foreach (var step in expectedBaggage)
            {
                span.GetTag($"baggage.{step.Key}.datadog").Should().Be(step.Value, $"Datadog baggage at {step.Key}");
                span.GetTag($"baggage.{step.Key}.otel").Should().Be(step.Value, $"OpenTelemetry baggage at {step.Key}");
            }

            VerifyInstrumentation(Fixture.Process);
        }
    }
}
#endif
