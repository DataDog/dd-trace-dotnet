// <copyright file="LocalCSharpAnalyzerVerifier.cs" company="Datadog">
// Unless explicitly stated otherwise all files in this repository are licensed under the Apache 2 License.
// This product includes software developed at Datadog (https://www.datadoghq.com/). Copyright 2017 Datadog, Inc.
// </copyright>

using Microsoft.CodeAnalysis.Diagnostics;
using Microsoft.CodeAnalysis.Testing;

namespace Datadog.Trace.Tools.Analyzers.Tests.Verifiers;

internal sealed class LocalCSharpAnalyzerVerifier<TAnalyzer>
    : AnalyzerVerifier<TAnalyzer, LocalCSharpAnalyzerTest<TAnalyzer>, DefaultVerifier>
    where TAnalyzer : DiagnosticAnalyzer, new()
{
}
