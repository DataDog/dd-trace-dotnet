// <copyright file="ActivityBackedSpanCompatibilityTests.cs" company="Datadog">
// Unless explicitly stated otherwise all files in this repository are licensed under the Apache 2 License.
// This product includes software developed at Datadog (https://www.datadoghq.com/). Copyright 2017 Datadog, Inc.
// </copyright>

// These test targets reference DiagnosticSource 4.7 rather than the runtime's 6+ assembly.
#if NETFRAMEWORK || NETCOREAPP3_1

using System.Threading.Tasks;
using Datadog.Trace.Activity;
using Datadog.Trace.Configuration;
using Datadog.Trace.TestHelpers.TestTracer;
using FluentAssertions;
using Xunit;
using SD = System.Diagnostics;

namespace Datadog.Trace.Tests.Activity;

[Collection(nameof(ActivityTestsCollection))]
public class ActivityBackedSpanCompatibilityTests
{
    [Fact]
    public async Task OlderDiagnosticSourceUsesExistingStorage()
    {
        var settings = new TracerSettings();
        settings.ExperimentalFeaturesEnabled.Add(ActivityBackingStore.FeatureName);
        await using var tracer = TracerHelper.Create(settings);
        var previous = SD.Activity.Current;
        using var scope = (Scope)tracer.StartActive("fallback");
        scope.Span.ActivityBackingStore.Should().BeNull();
        SD.Activity.Current.Should().BeSameAs(previous);
    }
}

#endif
