// <copyright file="ILVerifyVerificationTests.cs" company="Datadog">
// Unless explicitly stated otherwise all files in this repository are licensed under the Apache 2 License.
// This product includes software developed at Datadog (https://www.datadoghq.com/). Copyright 2017 Datadog, Inc.
// </copyright>

using System;
using System.Collections.Generic;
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
    [Theory]
    [InlineData("Samples.Outer/Inner", "Broken()", "[StackUnderflow]: [IvSample.dll : Samples.Outer/Inner::Broken()]")]
    [InlineData("Samples.Outer", "Missing()", "verified none of the 1 instrumented methods")]
    [InlineData("Samples.Outer", "CallsPointer()", "[IvSample.dll : Samples.Outer::CallsPointer()] ImportCalli not implemented")]
    public void Verify_ChecksOnlyTheInstrumentedMethods(string type, string method, string expectedError)
    {
        Verify(type, method).Should().ContainSingle()
                            .Which.Should().Contain(expectedError).And.NotContain(Path.GetTempPath());
    }

    [Theory]
    [InlineData("Samples.Outer", "FilterInsideFinally()")]
    [InlineData("__DDVoidMethodType__", "__DDVoidMethodCall__()")]
    public void Verify_AcceptsTheCodeWeGenerate(string type, string method)
    {
        Verify(type, method).Should().BeEmpty();
    }

    private static List<string> Verify(string type, string method)
    {
        var folder = Directory.CreateDirectory(Path.Combine(Path.GetTempPath(), Path.GetRandomFileName()));
        try
        {
            // The assembly references the core library this test runs on, mscorlib on .NET Framework,
            // so ILVerify has to resolve it from the framework folder rather than from the assembly folder
            var assemblyPath = Path.Combine(folder.FullName, "IvSample.dll");
            WriteAssembly(assemblyPath);
            using var logger = new InstrumentationVerificationLogger(assemblyPath);

            return new ILVerifyVerification(assemblyPath, assemblyPath, [(type, method)], logger).Verify();
        }
        finally
        {
            folder.Delete(recursive: true);
        }
    }

    private static void WriteAssembly(string path)
    {
        var module = new ModuleDefUser("IvSample.dll", Guid.NewGuid(), new AssemblyRefUser(typeof(object).Assembly.GetName())) { Kind = ModuleKind.Dll };
        new AssemblyDefUser("IvSample", new Version(1, 0, 0, 0)).Modules.Add(module);
        var outer = new TypeDefUser("Samples", "Outer", module.CorLibTypes.Object.TypeDefOrRef) { Attributes = TypeAttributes.Public | TypeAttributes.Abstract | TypeAttributes.Sealed };
        var inner = new TypeDefUser(string.Empty, "Inner", module.CorLibTypes.Object.TypeDefOrRef) { Attributes = TypeAttributes.NestedPublic | TypeAttributes.Abstract | TypeAttributes.Sealed };
        var loaderStub = new TypeDefUser(string.Empty, "__DDVoidMethodType__", module.CorLibTypes.Object.TypeDefOrRef) { Attributes = TypeAttributes.Public | TypeAttributes.Abstract | TypeAttributes.Sealed };
        outer.NestedTypes.Add(inner);
        module.Types.Add(outer);
        module.Types.Add(loaderStub);

        // The same invalid body in a method that wasn't instrumented, and in one with the same name on the enclosing type.
        // Like instrumented code, the verified method calls Datadog.Trace, which isn't in the assembly folder.
        AddMethod(outer, "NotInstrumented", OpCodes.Pop.ToInstruction());
        AddMethod(outer, "Broken", OpCodes.Pop.ToInstruction());
        AddMethod(inner, "Broken", OpCodes.Call.ToInstruction(module.Import(typeof(Tracer).GetProperty(nameof(Tracer.Instance)).GetMethod)), OpCodes.Pop.ToInstruction(), OpCodes.Pop.ToInstruction());
        AddMethod(outer, "CallsPointer", OpCodes.Calli.ToInstruction(MethodSig.CreateStatic(module.CorLibTypes.Void)));

        // The loader stub takes the address of a char array's first element
        var body = AddMethod(loaderStub, "__DDVoidMethodCall__", OpCodes.Ldloc_0.ToInstruction(), OpCodes.Ldc_I4_0.ToInstruction(), OpCodes.Ldelema.ToInstruction(module.CorLibTypes.Char.TypeDefOrRef), OpCodes.Conv_U.ToInstruction(), OpCodes.Pop.ToInstruction());
        body.Variables.Add(new Local(new SZArraySig(module.CorLibTypes.Char)));

        // CallTarget runs its end method in a finally block, inside a try block with a filter
        var endFinally = OpCodes.Endfinally.ToInstruction();
        var innerTry = OpCodes.Leave_S.ToInstruction(endFinally);
        var filter = OpCodes.Pop.ToInstruction();
        var handler = OpCodes.Pop.ToInstruction();
        body = AddMethod(outer, "FilterInsideFinally", innerTry, filter, OpCodes.Ldc_I4_1.ToInstruction(), OpCodes.Endfilter.ToInstruction(), handler, OpCodes.Leave_S.ToInstruction(endFinally), endFinally);
        var ret = body.Instructions[body.Instructions.Count - 1];
        var outerTry = OpCodes.Leave_S.ToInstruction(ret);
        body.Instructions.Insert(0, outerTry);
        body.ExceptionHandlers.Add(new ExceptionHandler(ExceptionHandlerType.Filter) { TryStart = innerTry, TryEnd = filter, FilterStart = filter, HandlerStart = handler, HandlerEnd = endFinally });
        body.ExceptionHandlers.Add(new ExceptionHandler(ExceptionHandlerType.Finally) { TryStart = outerTry, TryEnd = innerTry, HandlerStart = innerTry, HandlerEnd = ret });

        var options = new ModuleWriterOptions(module) { Logger = DummyLogger.NoThrowInstance };
        options.MetadataOptions.Flags |= MetadataFlags.KeepOldMaxStack;
        module.Write(path, options);

        CilBody AddMethod(TypeDef type, string name, params Instruction[] instructions)
        {
            var method = new MethodDefUser(name, MethodSig.CreateStatic(module.CorLibTypes.Void), MethodImplAttributes.IL | MethodImplAttributes.Managed, MethodAttributes.Public | MethodAttributes.Static)
            {
                Body = new CilBody(initLocals: true, [.. instructions, OpCodes.Ret.ToInstruction()], [], []) { KeepOldMaxStack = true, MaxStack = 8 }
            };
            type.Methods.Add(method);
            return method.Body;
        }
    }
}
