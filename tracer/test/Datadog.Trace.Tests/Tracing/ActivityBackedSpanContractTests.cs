// <copyright file="ActivityBackedSpanContractTests.cs" company="Datadog">
// Unless explicitly stated otherwise all files in this repository are licensed under the Apache 2 License.
// This product includes software developed at Datadog (https://www.datadoghq.com/). Copyright 2017 Datadog, Inc.
// </copyright>

// Older test targets reference DiagnosticSource 4.7 and cannot exercise Activity storage.
#if NET6_0_OR_GREATER

using Xunit;
using Xunit.Abstractions;

namespace Datadog.Trace.Tests;

/// <summary>
/// Runs the unchanged Span contracts against Activity storage, including constructor-only spans.
/// </summary>
[Collection(nameof(ActivityTestsCollection))]
[Trait("SpanStorage", "Activity")]
public class ActivityBackedSpanContractTests(ITestOutputHelper output) : SpanTests(output, useActivityStorage: true)
{
}

#endif
