// <copyright file="LocalReferenceAssembliesTests.cs" company="Datadog">
// Unless explicitly stated otherwise all files in this repository are licensed under the Apache 2 License.
// This product includes software developed at Datadog (https://www.datadoghq.com/). Copyright 2017 Datadog, Inc.
// </copyright>

using FluentAssertions;
using Xunit;

namespace Datadog.Trace.Tools.Analyzers.Tests.Verifiers;

public class LocalReferenceAssembliesTests
{
    [Fact]
    public void EmptyReferenceAssemblies_HasNoNuGetPackages()
    {
        LocalReferenceAssemblies.Empty.ReferenceAssemblyPackage.Should().BeNull();
        LocalReferenceAssemblies.Empty.Packages.Should().BeEmpty();
    }

    [Fact]
    public void HostReferences_ContainsRuntimeAssembliesWithoutTestHostOrDatadogAssemblies()
    {
        LocalReferenceAssemblies.HostReferences.Should().NotBeEmpty();
        LocalReferenceAssemblies.HostReferences.Should().NotContain(
            r => r.Display != null &&
                 (r.Display.Contains("Datadog.Trace") ||
                  r.Display.Contains("Microsoft.CodeAnalysis") ||
                  r.Display.Contains("xunit")));
    }
}
