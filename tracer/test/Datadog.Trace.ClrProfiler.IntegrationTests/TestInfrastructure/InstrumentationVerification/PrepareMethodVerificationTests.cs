// <copyright file="PrepareMethodVerificationTests.cs" company="Datadog">
// Unless explicitly stated otherwise all files in this repository are licensed under the Apache 2 License.
// This product includes software developed at Datadog (https://www.datadoghq.com/). Copyright 2017 Datadog, Inc.
// </copyright>

using System.IO;
using Datadog.InstrumentedAssemblyVerification;
using FluentAssertions;
using Xunit;

namespace Datadog.Trace.ClrProfiler.IntegrationTests.TestInfrastructure.InstrumentationVerification;

[Trait("RunOnWindows", "True")]
public class PrepareMethodVerificationTests
{
    [Fact]
    public void Verify_SetsIsNetCoreForAnAssemblyOfTheRuntimeWeRunOn()
    {
        var logFolder = Directory.CreateDirectory(Path.Combine(Path.GetTempPath(), Path.GetRandomFileName()));
        try
        {
            var assemblyLocation = typeof(PrepareMethodVerificationTests).Assembly.Location;
            using var logger = new InstrumentationVerificationLogger(Path.Combine(logFolder.FullName, Path.GetFileName(assemblyLocation)));
            var verification = new PrepareMethodVerification(assemblyLocation, [], logger);

            verification.Verify();

#if NETFRAMEWORK
            verification.IsNetCore.Should().BeFalse();
#else
            verification.IsNetCore.Should().BeTrue();
#endif
        }
        finally
        {
            logFolder.Delete(recursive: true);
        }
    }
}
