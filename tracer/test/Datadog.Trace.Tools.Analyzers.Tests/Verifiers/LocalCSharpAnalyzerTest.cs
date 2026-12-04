// <copyright file="LocalCSharpAnalyzerTest.cs" company="Datadog">
// Unless explicitly stated otherwise all files in this repository are licensed under the Apache 2 License.
// This product includes software developed at Datadog (https://www.datadoghq.com/). Copyright 2017 Datadog, Inc.
// </copyright>

using System.Threading;
using System.Threading.Tasks;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp.Testing;
using Microsoft.CodeAnalysis.Diagnostics;
using Microsoft.CodeAnalysis.Testing;
using Microsoft.CodeAnalysis.Testing.Model;

namespace Datadog.Trace.Tools.Analyzers.Tests.Verifiers;

internal sealed class LocalCSharpAnalyzerTest<TAnalyzer> : CSharpAnalyzerTest<TAnalyzer, DefaultVerifier>
    where TAnalyzer : DiagnosticAnalyzer, new()
{
    public LocalCSharpAnalyzerTest()
    {
        ReferenceAssemblies = LocalReferenceAssemblies.Empty;
    }

    protected override async Task<Solution> CreateSolutionAsync(ProjectId projectId, EvaluatedProjectState projectState, CancellationToken cancellationToken)
    {
        var solution = await base.CreateSolutionAsync(projectId, projectState, cancellationToken).ConfigureAwait(false);
        return solution.AddMetadataReferences(projectId, LocalReferenceAssemblies.HostReferences);
    }
}
