// <copyright file="InstrumentedMethodBodyReaderTests.cs" company="Datadog">
// Unless explicitly stated otherwise all files in this repository are licensed under the Apache 2 License.
// This product includes software developed at Datadog (https://www.datadoghq.com/). Copyright 2017 Datadog, Inc.
// </copyright>

using System;
using System.IO;
using System.Linq;
using Datadog.InstrumentedAssemblyGenerator;
using dnlib.DotNet;
using dnlib.DotNet.Emit;
using dnlib.IO;
using FluentAssertions;
using Xunit;

namespace Datadog.Trace.ClrProfiler.IntegrationTests.TestInfrastructure.InstrumentationVerification;

[Trait("RunOnWindows", "True")]
public class InstrumentedMethodBodyReaderTests
{
    [Fact]
    public void Read_CalliWithASignatureAddedAtRuntime_ReadsTheRecordedSignature()
    {
        var moduleMembersFile = Path.GetTempFileName();
        try
        {
            // The line the native loader writes for the signature the loader stub calls the native log with
            File.WriteAllText(moduleMembersFile, "11000003=020301081808");
            var module = CreateModule();
            var tokens = new ModuleTokensMapping(module.Mvid.Value, module.FullName, () => ModuleTokensMapping.ReadFromFileLinesCreator(moduleMembersFile));
            // A tiny header, calli 0x11000003, ret
            var code = ByteArrayDataReaderFactory.CreateReader([0x1A, 0x29, 0x03, 0x00, 0x00, 0x11, 0x2A]);
            var reader = new InstrumentedMethodBodyReader(module, code, new MethodDefUser().Parameters, default, context: null, tokens, tokens, []);

            reader.Read().Should().BeTrue();

            var signature = reader.CreateCilBody().Instructions[0].Operand.Should().BeOfType<MethodSig>().Subject;
            signature.CallingConvention.Should().Be(CallingConvention.StdCall);
            signature.Params.Prepend(signature.RetType).Select(t => t.FullName).Should().Equal("System.Void", "System.Int32", "System.IntPtr", "System.Int32");
        }
        finally
        {
            File.Delete(moduleMembersFile);
        }
    }

    private static ModuleDefMD CreateModule()
    {
        using var stream = new MemoryStream();
        new ModuleDefUser("Samples.dll", Guid.NewGuid()).Write(stream);
        return ModuleDefMD.Load(stream.ToArray());
    }
}
