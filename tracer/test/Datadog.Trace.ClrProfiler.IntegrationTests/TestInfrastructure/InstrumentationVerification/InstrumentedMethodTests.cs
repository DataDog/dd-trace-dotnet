// <copyright file="InstrumentedMethodTests.cs" company="Datadog">
// Unless explicitly stated otherwise all files in this repository are licensed under the Apache 2 License.
// This product includes software developed at Datadog (https://www.datadoghq.com/). Copyright 2017 Datadog, Inc.
// </copyright>

using System.IO;
using System.Linq;
using Datadog.InstrumentedAssemblyGenerator;
using FluentAssertions;
using Xunit;

namespace Datadog.Trace.ClrProfiler.IntegrationTests.TestInfrastructure.InstrumentationVerification;

[Trait("RunOnWindows", "True")]
public class InstrumentedMethodTests
{
    [Fact]
    public void ReadFromFile_MethodRewrittenTwice_ReadsTheLocalsOfTheLastRewrite()
    {
        const string method = "{99BBCCDE-ACE4-45F4-999A-626AA2B8E232}@2000004@6000003@Samples.dll@Samples.Target@Work@0x0000000e@0x00000008";
        var methodFile = Path.GetTempFileName();
        try
        {
            File.WriteAllLines(methodFile, [$"{method}@0x00000008@1", $"{method}@0x00000008,0x0000000e@1"]);

            InstrumentedMethod.ReadFromFile(methodFile).Locals.Select(l => l.Name).Should().Equal("0x00000008", "0x0000000e");
        }
        finally
        {
            File.Delete(methodFile);
        }
    }
}
