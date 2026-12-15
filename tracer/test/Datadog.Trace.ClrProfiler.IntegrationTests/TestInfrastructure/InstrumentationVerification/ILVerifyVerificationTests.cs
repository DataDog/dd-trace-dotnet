// <copyright file="ILVerifyVerificationTests.cs" company="Datadog">
// Unless explicitly stated otherwise all files in this repository are licensed under the Apache 2 License.
// This product includes software developed at Datadog (https://www.datadoghq.com/). Copyright 2017 Datadog, Inc.
// </copyright>

using System;
using System.IO;
using Datadog.InstrumentedAssemblyVerification;
using dnlib.DotNet;
using dnlib.DotNet.Emit;
using dnlib.DotNet.Writer;
using FluentAssertions;
using Xunit;

namespace Datadog.Trace.ClrProfiler.IntegrationTests.TestInfrastructure.InstrumentationVerification;

[Trait("RunOnWindows", "True")]
public class ILVerifyVerificationTests
{
    [Fact]
    public void Verify_ReportsInvalidIlOnlyInTheInstrumentedMethods()
    {
        var folder = Directory.CreateDirectory(Path.Combine(Path.GetTempPath(), Path.GetRandomFileName()));
        try
        {
            // The assembly references the core library this test runs on, mscorlib on .NET Framework,
            // so ILVerify has to resolve it from the framework folder rather than from the assembly folder
            var assemblyPath = Path.Combine(folder.FullName, "IvBroken.dll");
            WriteAssemblyWithStackUnderflows(assemblyPath);
            using var logger = new InstrumentationVerificationLogger(assemblyPath);

            var errors = new ILVerifyVerification(assemblyPath, assemblyPath, [("Samples.Outer/Inner", "Broken()")], logger).Verify();

            errors.Should().ContainSingle()
                  .Which.Should().Contain("[StackUnderflow]").And.Contain("Samples.Outer/Inner::Broken()");
        }
        finally
        {
            folder.Delete(recursive: true);
        }
    }

    [Fact]
    public void Verify_ReportsAnErrorWhenNoInstrumentedMethodIsVerified()
    {
        var folder = Directory.CreateDirectory(Path.Combine(Path.GetTempPath(), Path.GetRandomFileName()));
        try
        {
            var assemblyPath = Path.Combine(folder.FullName, "IvBroken.dll");
            WriteAssemblyWithStackUnderflows(assemblyPath);
            using var logger = new InstrumentationVerificationLogger(assemblyPath);

            var errors = new ILVerifyVerification(assemblyPath, assemblyPath, [("Samples.Outer", "Missing()")], logger).Verify();

            errors.Should().ContainSingle()
                  .Which.Should().Contain("verified none of the 1 instrumented methods").And.NotContain(folder.FullName);
        }
        finally
        {
            folder.Delete(recursive: true);
        }
    }

    private static void WriteAssemblyWithStackUnderflows(string path)
    {
        var module = new ModuleDefUser("IvBroken.dll", Guid.NewGuid(), new AssemblyRefUser(typeof(object).Assembly.GetName())) { Kind = ModuleKind.Dll };
        new AssemblyDefUser("IvBroken", new Version(1, 0, 0, 0)).Modules.Add(module);
        var outer = new TypeDefUser("Samples", "Outer", module.CorLibTypes.Object.TypeDefOrRef) { Attributes = TypeAttributes.Public | TypeAttributes.Abstract | TypeAttributes.Sealed };
        var inner = new TypeDefUser(string.Empty, "Inner", module.CorLibTypes.Object.TypeDefOrRef) { Attributes = TypeAttributes.NestedPublic | TypeAttributes.Abstract | TypeAttributes.Sealed };
        outer.NestedTypes.Add(inner);
        module.Types.Add(outer);

        // The same invalid body in a method that wasn't instrumented, and in one with the same name on the enclosing type.
        // Like instrumented code, the verified method calls Datadog.Trace, which isn't in the assembly folder.
        AddStackUnderflow(outer, "NotInstrumented");
        AddStackUnderflow(outer, "Broken");
        AddStackUnderflow(inner, "Broken", module.Import(typeof(Tracer).GetProperty(nameof(Tracer.Instance)).GetMethod));

        var options = new ModuleWriterOptions(module) { Logger = DummyLogger.NoThrowInstance };
        options.MetadataOptions.Flags |= MetadataFlags.KeepOldMaxStack;
        module.Write(path, options);

        void AddStackUnderflow(TypeDef type, string name, IMethod call = null)
        {
            var method = new MethodDefUser(name, MethodSig.CreateStatic(module.CorLibTypes.Void), MethodImplAttributes.IL | MethodImplAttributes.Managed, MethodAttributes.Public | MethodAttributes.Static)
            {
                Body = new CilBody { KeepOldMaxStack = true, MaxStack = 8 }
            };
            if (call is not null)
            {
                method.Body.Instructions.Add(OpCodes.Call.ToInstruction(call));
                method.Body.Instructions.Add(OpCodes.Pop.ToInstruction());
            }

            method.Body.Instructions.Add(OpCodes.Pop.ToInstruction());
            method.Body.Instructions.Add(OpCodes.Ret.ToInstruction());
            type.Methods.Add(method);
        }
    }
}
