// <copyright file="ClassHierarchyBases.cs" company="Datadog">
// Unless explicitly stated otherwise all files in this repository are licensed under the Apache 2 License.
// This product includes software developed at Datadog (https://www.datadoghq.com/). Copyright 2017 Datadog, Inc.
// </copyright>

namespace Datadog.Trace.Tests.Debugger.SymbolsTests;

// Base classes of TestSamples.ClassHierarchy, kept out of the TestSamples namespace so they get no approval files of their own
internal static class ClassHierarchyBases
{
    internal class Middle : GenericBase<int>
    {
    }

    internal class GenericBase<T>
    {
    }
}
