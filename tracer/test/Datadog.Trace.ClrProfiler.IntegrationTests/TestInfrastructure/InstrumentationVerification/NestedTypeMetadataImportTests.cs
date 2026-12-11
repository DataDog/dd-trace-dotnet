// <copyright file="NestedTypeMetadataImportTests.cs" company="Datadog">
// Unless explicitly stated otherwise all files in this repository are licensed under the Apache 2 License.
// This product includes software developed at Datadog (https://www.datadoghq.com/). Copyright 2017 Datadog, Inc.
// </copyright>

using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using Datadog.InstrumentedAssemblyGenerator;
using dnlib.DotNet;
using FluentAssertions;
using Xunit;

namespace Datadog.Trace.ClrProfiler.IntegrationTests.TestInfrastructure.InstrumentationVerification;

public class NestedTypeMetadataImportTests
{
    private const string StateMachineName = "<RunAsync>d__0";
    private const string FieldName = "<>dd_liveDebugger_isReEntryToMoveNext";
    private const string MethodName = "AddedMethod";

    [Fact]
    public void Parse_FieldOfNestedType_KeepsTheEnclosingType()
    {
        var member = MetadataNameParser.Parse(new Token(0x04000010), $"Samples.Outer2/{StateMachineName}.{FieldName}?0x0000001c?0x00000281");

        member.Type.Should().Be($"Samples.Outer2/{StateMachineName}");
        member.MethodOrField.Should().Be(FieldName);
    }

    [Theory]
    [InlineData("Samples.Outer2/<RunAsync>d__0", "Samples.Outer2/<RunAsync>d__0")]
    [InlineData("Samples.Outer1/<RunAsync>d__0", "Samples.Outer1/<RunAsync>d__0")]
    [InlineData("Samples.Outer1", "Samples.Outer1")]
    // A log written before the enclosing type was added names the nested type alone: the first one is taken
    [InlineData("<RunAsync>d__0", "Samples.Outer1/<RunAsync>d__0")]
    [InlineData("Samples.Outer3/<RunAsync>d__0", null)]
    public void FindTypeDef_FindsTheTypeByItsFullName(string typeName, string expectedFullName)
    {
        var type = ProfilerMetadataImporter.FindTypeDef(CreateModuleWithTwoNestedTypesOfTheSameName(), typeName);

        (type?.FullName).Should().Be(expectedFullName);
    }

    [Fact]
    public void Import_MembersAddedToNestedType_AreAddedToTheRightTypeWhenAnotherNestedTypeHasTheSameName()
    {
        var module = CreateModuleWithTwoNestedTypesOfTheSameName();
        var moduleMembersFile = Path.GetTempFileName();
        try
        {
            // The lines the native loader writes for MetadataInterfaces::DefineField and DefineMethod
            File.WriteAllLines(
                moduleMembersFile,
                [$"4000010=Samples.Outer2/{StateMachineName}.{FieldName}?0x0000001c?0x00000281", $"6000010=Samples.Outer2/{StateMachineName}.{MethodName}()"]);
            var key = (module.FullName, module.Mvid);
            var instrumentedTokens = new Dictionary<(string, Guid?), ModuleTokensMapping>
            {
                [key] = new(module.Mvid.Value, module.FullName, () => ModuleTokensMapping.ReadFromFileLinesCreator(moduleMembersFile))
            };
            var context = new InstrumentedAssemblyGeneratorContext(
                [module],
                [module],
                new Dictionary<(string, Guid?), ModuleTokensMapping>(),
                instrumentedTokens,
                Array.Empty<InstrumentedMethod>().ToLookup(m => (m.ModuleName, m.Mvid)),
                []);

            new ProfilerMetadataImporter(context, module, new AssemblyGeneratorArgs(Path.GetTempPath())).Import();

            NestedStateMachine(module, "Outer2").Fields.Select(f => f.Name.String).Should().Equal(FieldName);
            NestedStateMachine(module, "Outer2").Methods.Select(m => m.Name.String).Should().Equal(MethodName);
            NestedStateMachine(module, "Outer1").Fields.Should().BeEmpty();
            NestedStateMachine(module, "Outer1").Methods.Should().BeEmpty();
        }
        finally
        {
            File.Delete(moduleMembersFile);
        }
    }

    private static TypeDef NestedStateMachine(ModuleDef module, string outerName) =>
        module.Types.Single(t => t.Name == outerName).NestedTypes.Single();

    private static ModuleDefMD CreateModuleWithTwoNestedTypesOfTheSameName()
    {
        var module = new ModuleDefUser("Samples.dll", Guid.NewGuid(), new AssemblyRefUser("mscorlib", new Version(4, 0, 0, 0)));
        foreach (var outerName in new[] { "Outer1", "Outer2" })
        {
            var outer = new TypeDefUser("Samples", outerName, module.CorLibTypes.Object.TypeDefOrRef);
            outer.NestedTypes.Add(new TypeDefUser(string.Empty, StateMachineName, module.CorLibTypes.Object.TypeDefOrRef) { Attributes = TypeAttributes.NestedPrivate | TypeAttributes.Sealed });
            module.Types.Add(outer);
        }

        using var stream = new MemoryStream();
        module.Write(stream);
        return ModuleDefMD.Load(stream.ToArray());
    }
}
