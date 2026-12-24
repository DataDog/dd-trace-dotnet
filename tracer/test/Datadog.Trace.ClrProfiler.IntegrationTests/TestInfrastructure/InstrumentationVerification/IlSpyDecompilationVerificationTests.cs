// <copyright file="IlSpyDecompilationVerificationTests.cs" company="Datadog">
// Unless explicitly stated otherwise all files in this repository are licensed under the Apache 2 License.
// This product includes software developed at Datadog (https://www.datadoghq.com/). Copyright 2017 Datadog, Inc.
// </copyright>

using System;
using System.IO;
using Datadog.InstrumentedAssemblyVerification;
using dnlib.DotNet;
using dnlib.DotNet.Emit;
using FluentAssertions;
using Xunit;

namespace Datadog.Trace.ClrProfiler.IntegrationTests.TestInfrastructure.InstrumentationVerification;

[Trait("RunOnWindows", "True")]
public class IlSpyDecompilationVerificationTests
{
    [Fact]
    public void Verify_MethodLoadsItsOwnToken_ReportsOnlyTheOtherErrors()
    {
        var folder = Directory.CreateDirectory(Path.Combine(Path.GetTempPath(), Path.GetRandomFileName()));
        try
        {
            var assemblyPath = Path.Combine(folder.FullName, "IvLdToken.dll");
            WriteAssembly(assemblyPath);
            using var logger = new InstrumentationVerificationLogger(assemblyPath);

            var errors = new IlSpyDecompilationVerification(assemblyPath, [("Samples.Target", "Work()")], logger).Verify();

            errors.Should().ContainSingle().Which.Should().Contain("Expected I4, but got O");
        }
        finally
        {
            folder.Delete(recursive: true);
        }
    }

    private static void WriteAssembly(string path)
    {
        var module = new ModuleDefUser("IvLdToken.dll", Guid.NewGuid(), AssemblyRefUser.CreateMscorlibReferenceCLR40()) { Kind = ModuleKind.Dll };
        new AssemblyDefUser("IvLdToken", new Version(1, 0, 0, 0)).Modules.Add(module);
        var type = new TypeDefUser("Samples", "Target", module.CorLibTypes.Object.TypeDefOrRef) { Attributes = TypeAttributes.Public | TypeAttributes.Abstract | TypeAttributes.Sealed };
        module.Types.Add(type);

        var method = new MethodDefUser("Work", MethodSig.CreateStatic(module.CorLibTypes.Void), MethodImplAttributes.IL | MethodImplAttributes.Managed, MethodAttributes.Public | MethodAttributes.Static);
        type.Methods.Add(method);
        var intLocal = new Local(module.CorLibTypes.Int32);
        method.Body = new CilBody
        {
            Variables = { intLocal },
            Instructions =
            {
                OpCodes.Ldtoken.ToInstruction(method),
                OpCodes.Pop.ToInstruction(),
                OpCodes.Ldnull.ToInstruction(),
                OpCodes.Stloc.ToInstruction(intLocal),
                OpCodes.Ret.ToInstruction()
            }
        };
        module.Write(path);
    }
}
