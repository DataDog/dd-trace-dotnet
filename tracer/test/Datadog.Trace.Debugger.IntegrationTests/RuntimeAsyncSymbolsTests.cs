// <copyright file="RuntimeAsyncSymbolsTests.cs" company="Datadog">
// Unless explicitly stated otherwise all files in this repository are licensed under the Apache 2 License.
// This product includes software developed at Datadog (https://www.datadoghq.com/). Copyright 2017 Datadog, Inc.
// </copyright>

#if NET11_0_OR_GREATER

using System;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Runtime.Loader;
using Datadog.Trace.Debugger.Symbols;
using Datadog.Trace.Debugger.Symbols.Model;
using Datadog.Trace.TestHelpers;
using FluentAssertions;
using Samples.Probes.TestRuns.SmokeTests;
using Xunit;
using Xunit.Abstractions;

namespace Datadog.Trace.Debugger.IntegrationTests;

// Tests such as LineProbeResolverTest look up source files in every loaded assembly, so they must not run
// while the second copy of Samples.Probes.TestRuns is loaded.
[CollectionDefinition(nameof(RuntimeAsyncSymbolsTests), DisableParallelization = true)]
[Collection(nameof(RuntimeAsyncSymbolsTests))]
public class RuntimeAsyncSymbolsTests : TestHelper
{
    public RuntimeAsyncSymbolsTests(ITestOutputHelper output)
        : base("Probes", Path.Combine("test", "test-applications", "debugger"), output)
    {
        // Built with DD_RuntimeAsync=true, see Samples.Probes.csproj
        EnvironmentHelper.ArtifactsPivotSuffix = "_runtime_async";
    }

    [SkippableFact]
    [Trait("RunOnWindows", "True")]
    public void AsyncMethodIsAnnotatedAsyncInBothBuilds()
    {
        GetAnnotations(typeof(AsyncInstanceMethod).Assembly).Should().Contain("async");

        var contextReference = CheckRuntimeAsyncBuild(Path.Combine(EnvironmentHelper.GetSampleApplicationOutputDirectory(), "Samples.Probes.TestRuns.dll"));
        for (var i = 0; contextReference.IsAlive && i < 10; i++)
        {
            GC.Collect();
            GC.WaitForPendingFinalizers();
        }

        contextReference.IsAlive.Should().BeFalse();
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static WeakReference CheckRuntimeAsyncBuild(string path)
    {
        var context = new AssemblyLoadContext(nameof(RuntimeAsyncSymbolsTests), isCollectible: true);
        try
        {
            var runtimeAsyncAssembly = context.LoadFromAssemblyPath(path);
            var runtimeAsyncMethod = runtimeAsyncAssembly.GetType(typeof(AsyncInstanceMethod).FullName)
                                                         .GetMethod(nameof(AsyncInstanceMethod.Method));
            runtimeAsyncMethod.MethodImplementationFlags.Should().HaveFlag(MethodImplAttributes.Async);

            GetAnnotations(runtimeAsyncAssembly).Should().Contain("async");
        }
        finally
        {
            context.Unload();
        }

        return new WeakReference(context);
    }

    private static string[] GetAnnotations(Assembly assembly)
    {
        using var extractor = SymbolExtractor.Create(assembly);
        extractor.Should().NotBeNull();
        var classScope = extractor.GetClassSymbols(typeof(AsyncInstanceMethod).FullName);
        classScope.Should().NotBeNull();
        var method = classScope.Value.Scopes.Single(s => s.ScopeType == ScopeType.Method && s.Name == nameof(AsyncInstanceMethod.Method));
        return method.LanguageSpecifics?.Annotations?.ToArray() ?? [];
    }
}

#endif
