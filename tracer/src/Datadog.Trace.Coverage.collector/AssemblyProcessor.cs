// <copyright file="AssemblyProcessor.cs" company="Datadog">
// Unless explicitly stated otherwise all files in this repository are licensed under the Apache 2 License.
// This product includes software developed at Datadog (https://www.datadoghq.com/). Copyright 2017 Datadog, Inc.
// </copyright>

using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Diagnostics.CodeAnalysis;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Text.RegularExpressions;
using Datadog.Trace.Ci.Configuration;
using Datadog.Trace.Ci.Coverage;
using Datadog.Trace.Ci.Coverage.Attributes;
using Datadog.Trace.Ci.Coverage.Metadata;
using Datadog.Trace.Ci.Coverage.Util;
using Mono.Cecil;
using Mono.Cecil.Cil;
using Mono.Cecil.Pdb;
using CallSite = Mono.Cecil.CallSite;
using FieldAttributes = Mono.Cecil.FieldAttributes;
using MethodAttributes = Mono.Cecil.MethodAttributes;
using MethodBody = Mono.Cecil.Cil.MethodBody;
using TypeAttributes = Mono.Cecil.TypeAttributes;

namespace Datadog.Trace.Coverage.Collector
{
    internal class AssemblyProcessor
    {
        internal const string StagingDirectoryPrefix = ".ddc-";

        /// <summary>
        /// Serializes the rewrites that keep a Windows PDB, so the collector process uses at most one COM Windows PDB writer at a time.
        /// </summary>
        internal static readonly object WindowsPdbWriteLock = new();

        private static readonly string? ExcludeFromCodeCoverageAttributeFullName = typeof(ExcludeFromCodeCoverageAttribute).FullName;
        private static readonly string? AvoidCoverageAttributeFullName = typeof(AvoidCoverageAttribute).FullName;
        private static readonly string? CoveredAssemblyAttributeFullName = typeof(CoveredAssemblyAttribute).FullName;
        private static readonly string? InternalsVisibleToAttributeFullName = typeof(InternalsVisibleToAttribute).FullName;
        private static readonly string? DebuggableAttributeFullName = typeof(DebuggableAttribute).FullName;

        private static readonly object PadLock = new();
        private static readonly Regex NetCorePattern = new(@".NETCoreApp,Version=v(\d.\d)", RegexOptions.Compiled);
        private static readonly Assembly TracerAssembly = typeof(CoverageReporter).Assembly;
        private static readonly string[] IgnoredAssemblies =
        {
            "NUnit3.TestAdapter.dll",
            "xunit.abstractions.dll",
            "xunit.assert.dll",
            "xunit.core.dll",
            "xunit.execution.dotnet.dll",
            "xunit.runner.reporters.netcoreapp10.dll",
            "xunit.runner.utility.netcoreapp10.dll",
            "xunit.runner.visualstudio.dotnetcore.testadapter.dll",
            "Xunit.SkippableFact.dll",
        };

        private static readonly string[] IgnoredAssemblyPrefixes =
        {
            "coverlet.",
        };

        private readonly CoverageSettings _settings;
        private readonly ICollectorLogger _logger;
        private readonly string _assemblyFilePath;
        private readonly bool _enableJitOptimizations;
        private readonly bool _writePortablePdb;
        private readonly CoverageMode _coverageMode;

        private byte[]? _strongNameKeyBlob;

        public AssemblyProcessor(string filePath, CoverageSettings settings, ICollectorLogger? logger = null)
        {
            _settings = settings;
            _logger = logger ?? new ConsoleCollectorLogger();
            _assemblyFilePath = filePath ?? throw new ArgumentNullException(nameof(filePath));
            _enableJitOptimizations = settings.TestOptimization.CodeCoverageEnableJitOptimizations;
            _writePortablePdb = settings.TestOptimization.CodeCoveragePortablePdbEnabled;
            _coverageMode = CoverageMode.LineExecution;
            if (settings.TestOptimization.CodeCoverageMode is { Length: > 0 } strCodeCoverageMode)
            {
                if (Enum.TryParse<CoverageMode>(strCodeCoverageMode, ignoreCase: true, out var coverageMode))
                {
                    _coverageMode = coverageMode;
                }
            }

            if (!File.Exists(_assemblyFilePath))
            {
                throw new FileNotFoundException($"Assembly not found in path: {_assemblyFilePath}");
            }

            if (!File.Exists(Path.ChangeExtension(filePath, ".pdb")))
            {
                Ci.Coverage.Exceptions.PdbNotFoundException.Throw();
            }
        }

        public string FilePath => _assemblyFilePath;

        public bool HasTracerAssemblyCopied { get; private set; }

        public unsafe void Process()
        {
            try
            {
                HasTracerAssemblyCopied = false;
                _logger.Debug($"Processing: {_assemblyFilePath}");

                // Check if the assembly is in the ignored assemblies list.
                var assemblyFileName = Path.GetFileName(_assemblyFilePath);
                if (IsIgnoredAssembly(assemblyFileName))
                {
                    _logger.Debug($"Assembly: {FilePath}, ignored by assembly name.");
                    return;
                }

                // The settings filter only needs the file name, so it applies before anything that can fail, such as reading
                // the assembly, its symbols, the .snk file or the tracer assembly, and an excluded assembly is never recorded
                // as one that couldn't be rewritten.
                if (FiltersHelper.FilteredByAssemblyAndType(_assemblyFilePath, null, _settings.ExcludeFilters))
                {
                    _logger.Debug($"Assembly: {FilePath}, ignored by settings filter.");
                    return;
                }

                using var assemblyResolver = new CoverageAssemblyResolver(_logger, _assemblyFilePath);
                assemblyResolver.AddSearchDirectory(Path.GetDirectoryName(_assemblyFilePath));
                // An assembly whose symbols don't match it is read without them, so the checks below still skip it when it
                // isn't meant to be rewritten, and it fails only where it would be rewritten.
                using var assemblyDefinition = ReadTargetAssembly(_assemblyFilePath, assemblyResolver, out var symbolsMismatch);

                var hasInternalsVisibleAttribute = false;
                foreach (var cAttr in assemblyDefinition.CustomAttributes)
                {
                    var attrFullName = cAttr.Constructor.DeclaringType.FullName;
                    if (attrFullName == AvoidCoverageAttributeFullName || attrFullName == ExcludeFromCodeCoverageAttributeFullName)
                    {
                        _logger.Debug($"Assembly: {FilePath}, ignored.");
                        return;
                    }

                    if (attrFullName == CoveredAssemblyAttributeFullName)
                    {
                        _logger.Debug($"Assembly: {FilePath}, already have coverage information.");
                        return;
                    }

                    if (FiltersHelper.FilteredByAttribute(attrFullName, _settings.ExcludeByAttribute))
                    {
                        _logger.Debug($"Assembly: {FilePath}, ignored by settings attribute filter.");
                        return;
                    }

                    hasInternalsVisibleAttribute |= attrFullName == InternalsVisibleToAttributeFullName;

                    // Enable Jit Optimizations
                    if (_enableJitOptimizations)
                    {
                        // We check for the Debuggable attribute to enable jit optimizations and improve coverage performance.
                        if (attrFullName == DebuggableAttributeFullName)
                        {
                            _logger.Debug("Modifying the DebuggableAttribute to enable jit optimizations");

                            // If the attribute is using the .ctor: DebuggableAttribute(DebuggableAttribute+DebuggingModes)
                            // We change it to `Default (1)` to enable jit optimizations.
                            if (cAttr.ConstructorArguments.Count == 1)
                            {
                                cAttr.ConstructorArguments[0] = new CustomAttributeArgument(cAttr.ConstructorArguments[0].Type, 2);
                            }

                            // If the attribute is using the .ctor: DebuggableAttribute(Boolean, Boolean)
                            // We change the `isJITOptimizerDisabled` second argument to `false` to enable jit optimizations.
                            if (cAttr.ConstructorArguments.Count == 2)
                            {
                                cAttr.ConstructorArguments[1] = new CustomAttributeArgument(cAttr.ConstructorArguments[1].Type, false);
                            }
                        }
                    }
                }

                var module = assemblyDefinition.MainModule;
                _logger.Debug($"Processing module: {module.Name}");

                // Gets the Datadog.Trace target framework
                var tracerTarget = GetTracerTarget(assemblyDefinition);

                if (assemblyDefinition.Name.HasPublicKey)
                {
                    _logger.Debug($"Assembly: {FilePath} is signed.");

                    var snkFilePath = _settings.TestOptimization.CodeCoverageSnkFilePath;
                    _logger.Debug($"Assembly: {FilePath} loading .snk file: {snkFilePath}.");
                    if (!string.IsNullOrWhiteSpace(snkFilePath) && File.Exists(snkFilePath))
                    {
                        _logger.Debug($"{snkFilePath} exists.");
                        _strongNameKeyBlob = File.ReadAllBytes(snkFilePath);
                        _logger.Debug($"{snkFilePath} loaded.");

                        if (!TryGetStrongNamePublicKey(_strongNameKeyBlob, out _))
                        {
                            _logger.Warning($"Assembly: {FilePath}, the .snk file configured in {Configuration.ConfigurationKeys.CIVisibility.CodeCoverageSnkFile} could not be read. Skipping coverage instrumentation to avoid changing the assembly identity.");
                            return;
                        }

                        if (!StrongNameKeyMatchesAssemblyPublicKey(assemblyDefinition.Name, _strongNameKeyBlob))
                        {
                            _logger.Warning($"Assembly: {FilePath}, is signed with a different strong-name key than the .snk file configured in {Configuration.ConfigurationKeys.CIVisibility.CodeCoverageSnkFile}. Skipping coverage instrumentation to avoid changing the assembly identity.");
                            return;
                        }
                    }
                    else if (tracerTarget == TracerTarget.Net461)
                    {
                        _logger.Warning($"Assembly: {FilePath}, is a net461 signed assembly, a .snk file is required ({Configuration.ConfigurationKeys.CIVisibility.CodeCoverageSnkFile} environment variable).");
                        return;
                    }
                    else if (hasInternalsVisibleAttribute)
                    {
                        _logger.Warning($"Assembly: {FilePath}, is a signed assembly with the InternalsVisibleTo attribute. A .snk file is required ({Configuration.ConfigurationKeys.CIVisibility.CodeCoverageSnkFile} environment variable).");
                        return;
                    }
                }

                if (symbolsMismatch is not null)
                {
                    // Unlike missing symbols, which mean the assembly isn't meant to be rewritten, symbols that don't match,
                    // such as a PDB left over from an older build, leave an assembly that should have probes without them.
                    // Failing here records it as uninstrumented instead of skipping it.
                    throw new InvalidOperationException($"The symbols of {_assemblyFilePath} don't match the assembly, so it can't be rewritten for code coverage.", symbolsMismatch);
                }

                // We open the exact datadog assembly to be copied to the target, this is because the AssemblyReference lists
                // differs depends on the target runtime. (netstandard, .NET 5.0 or .NET 4.6.2)
                using var datadogTracerAssembly = AssemblyDefinition.ReadAssembly(GetDatadogTracer(tracerTarget), new ReaderParameters
                {
                    InMemory = true
                });

                var isDirty = false;
                var fileMetadataIndex = 0;

                // Process all types defined in the module
                var moduleTypes = module.GetTypes().ToList();
                var fileDictionaryIndex = new Dictionary<string, FileMetadata>();

                var moduleCoverageMetadataTypeDefinition = datadogTracerAssembly.MainModule.GetType(typeof(ModuleCoverageMetadata).FullName);
                var moduleCoverageMetadataTypeReference = module.ImportReference(moduleCoverageMetadataTypeDefinition);

                var moduleCoverageMetadataImplTypeDef = new TypeDefinition(
                    typeof(ModuleCoverageMetadata).Namespace + ".Target",
                    "ModuleCoverage",
                    TypeAttributes.Class | TypeAttributes.Sealed | TypeAttributes.NotPublic,
                    moduleCoverageMetadataTypeReference);

                var moduleCoverageMetadataImplCtor = new MethodDefinition(
                    ".ctor",
                    MethodAttributes.Public | MethodAttributes.SpecialName | MethodAttributes.HideBySig | MethodAttributes.RTSpecialName,
                    module.TypeSystem.Void);

                // Create metadata instructions list
                var lstMetadataInstructions = new List<Instruction>();

                // Add the .ctor to the metadata type
                moduleCoverageMetadataImplTypeDef.Methods.Add(moduleCoverageMetadataImplCtor);

                var coverageReporterTypeDefinition = datadogTracerAssembly.MainModule.GetType(typeof(CoverageReporter<>).FullName);
                var coverageReporterTypeReference = module.ImportReference(coverageReporterTypeDefinition);
                var reportTypeGenericInstance = new GenericInstanceType(coverageReporterTypeReference);
                reportTypeGenericInstance.GenericArguments.Add(moduleCoverageMetadataImplTypeDef);

                var reportGetCountersMethod = new MethodReference("GetFileCounter", new PointerType(module.TypeSystem.Void), reportTypeGenericInstance)
                {
                    HasThis = false,
                    Parameters =
                    {
                        new ParameterDefinition(module.TypeSystem.Int32) { Name = "fileIndex" }
                    }
                };

                // GenericInstanceMethod? arrayEmptyOfIntMethodReference = null;
                for (var typeIndex = 0; typeIndex < moduleTypes.Count; typeIndex++)
                {
                    var moduleType = moduleTypes[typeIndex];
                    var skipType = false;
                    foreach (var cAttr in moduleType.CustomAttributes)
                    {
                        var attrFullName = cAttr.Constructor.DeclaringType.FullName;
                        if (attrFullName.Contains("TestSDKAutoGeneratedCode"))
                        {
                            // Test SDK adds an empty Type with an empty entrypoint with symbols that never gets executed.
                            skipType = true;
                            break;
                        }

                        if (attrFullName == ExcludeFromCodeCoverageAttributeFullName)
                        {
                            _logger.Debug($"Type: {moduleType.FullName}, ignored by: {ExcludeFromCodeCoverageAttributeFullName}");
                            skipType = true;
                            break;
                        }

                        if (FiltersHelper.FilteredByAttribute(attrFullName, _settings.ExcludeByAttribute))
                        {
                            _logger.Debug($"Type: {moduleType.FullName}, ignored by settings attribute filter");
                            skipType = true;
                            break;
                        }
                    }

                    var filteredTargetType = moduleType;
                    while (filteredTargetType is not null)
                    {
                        if (FiltersHelper.FilteredByAssemblyAndType(module.FileName, filteredTargetType.FullName, _settings.ExcludeFilters))
                        {
                            _logger.Debug($"Type: {filteredTargetType.FullName}, ignored by settings filter");
                            skipType = true;
                            break;
                        }

                        if (!filteredTargetType.IsNested)
                        {
                            break;
                        }

                        // Nested types are skipped if the declaring type is skipped.
                        filteredTargetType = filteredTargetType.DeclaringType;
                    }

                    if (skipType)
                    {
                        continue;
                    }

                    _logger.Debug($"\t{moduleType.FullName}");

                    var moduleTypeMethods = moduleType.Methods;

                    // Process all Methods in the type
                    for (var methodIndex = 0; methodIndex < moduleTypeMethods.Count; methodIndex++)
                    {
                        var moduleTypeMethod = moduleTypeMethods[methodIndex];
                        var skipMethod = false;
                        if (moduleTypeMethod.DebugInformation is null || !moduleTypeMethod.DebugInformation.HasSequencePoints)
                        {
                            _logger.Debug($"\t\t[NO] {moduleTypeMethod.FullName}");
                            continue;
                        }

                        foreach (var cAttr in moduleTypeMethod.CustomAttributes)
                        {
                            var attrFullName = cAttr.Constructor.DeclaringType.FullName;
                            if (FiltersHelper.FilteredByAttribute(attrFullName, _settings.ExcludeByAttribute))
                            {
                                _logger.Debug($"\t\t[NO] {moduleTypeMethod.FullName}, ignored by settings attribute filter");
                                skipMethod = true;
                                break;
                            }

                            if (attrFullName == ExcludeFromCodeCoverageAttributeFullName)
                            {
                                _logger.Debug($"\t\t[NO] {moduleTypeMethod.FullName}, ignored by: {ExcludeFromCodeCoverageAttributeFullName}");
                                skipMethod = true;
                                break;
                            }
                        }

                        if (skipMethod)
                        {
                            continue;
                        }

                        _logger.Debug($"\t\t[YES] {moduleTypeMethod.FullName}.");

                        // Extract body from the method
                        if (moduleTypeMethod.HasBody)
                        {
                            /*** This block rewrites the method body code that looks like this:
                             *
                             *  public static class MyMathClass
                             *  {
                             *      public static int Factorial(int value)
                             *      {
                             *          if (value == 1)
                             *          {
                             *              return 1;
                             *          }
                             *          return value * Factorial(value - 1);
                             *      }
                             *  }
                             *
                             *** To this:
                             *
                             *  using Datadog.Trace.Ci.Coverage;
                             *
                             *  public static int Factorial(int value)
                             *  {
                             *      var counters = CoverageReporter<ModuleCoverage>.GetCounters(5)
                             *      _ = counters[5];
                             *      counters[0]++;
                             *      counters[1]++;
                             *      int result;
                             *      if (value == 1)
                             *      {
                             *          counters[2]++;
                             *          counters[3]++;
                             *          result = 1;
                             *      }
                             *      else
                             *      {
                             *          counters[4]++;
                             *          result = value * Factorial(value - 1);
                             *      }
                             *      counters[5]++;
                             *      return result;
                             *  }
                             */

                            var sequencePoints = moduleTypeMethod.DebugInformation.SequencePoints;
                            var methodBody = moduleTypeMethod.Body;
                            var instructions = methodBody.Instructions;

                            // Step 1 - Select the sequence points to instrument.
                            // Each point is reported against its own document: a method can span several files
                            // (field initializers from another partial declaration, #line directives), and source
                            // exclusions apply to each document.
                            var instructionsByOffset = new Dictionary<int, Instruction>(instructions.Count);
                            foreach (var instruction in instructions)
                            {
                                instructionsByOffset[instruction.Offset] = instruction;
                            }

                            var probes = new List<CoverageProbe>();
                            var methodFiles = new List<FileMetadata>();
                            Dictionary<string, int>? methodFileSlots = null;
                            var hasExcludedDocument = false;
                            foreach (var sequencePoint in sequencePoints)
                            {
                                // Line 0 is a valid visible line in portable PDBs (e.g. VB #ExternalSource), but the
                                // line bitmap is one-based, so there is nothing to report for it.
                                if (sequencePoint.IsHidden || sequencePoint.StartLine <= 0 || sequencePoint.Document?.Url is not { } documentUrl || string.IsNullOrWhiteSpace(documentUrl))
                                {
                                    continue;
                                }

                                methodFileSlots ??= new Dictionary<string, int>();
                                if (!methodFileSlots.TryGetValue(documentUrl, out var slot))
                                {
                                    if (FiltersHelper.FilteredBySourceFile(documentUrl, _settings.ExcludeSourceFiles))
                                    {
                                        slot = -1;
                                    }
                                    else
                                    {
                                        if (!fileDictionaryIndex.TryGetValue(documentUrl, out var fileMetadata))
                                        {
                                            fileMetadata = new FileMetadata(fileMetadataIndex++, documentUrl);
                                            fileDictionaryIndex[documentUrl] = fileMetadata;
                                        }

                                        slot = methodFiles.Count;
                                        methodFiles.Add(fileMetadata);
                                    }

                                    methodFileSlots[documentUrl] = slot;
                                }

                                if (slot < 0)
                                {
                                    hasExcludedDocument = true;
                                    continue;
                                }

                                if (!instructionsByOffset.TryGetValue(sequencePoint.Offset, out var sequencePointInstruction))
                                {
                                    throw new InvalidOperationException($"Sequence point at IL offset {sequencePoint.Offset.ToString(CultureInfo.InvariantCulture)} of {moduleTypeMethod.FullName} does not start an instruction.");
                                }

                                probes.Add(new CoverageProbe(sequencePointInstruction, sequencePoint.StartLine, slot));
                            }

                            if (probes.Count == 0)
                            {
                                if (hasExcludedDocument)
                                {
                                    _logger.Debug($"\t\t[NO] {moduleTypeMethod.FullName}, ignored by settings source filter");
                                }

                                continue;
                            }

                            var instructionsOriginalLength = instructions.Count;
                            if (instructions.Capacity < instructionsOriginalLength * 2)
                            {
                                instructions.Capacity = instructionsOriginalLength * 2;
                            }

                            // Step 2 - Remove Short OpCodes
                            foreach (var instruction in instructions)
                            {
                                RemoveShortOpCodes(instruction);
                            }

                            // Step 3 - Skip probes that repeat the line of the previous probe.
                            // A probe can only be skipped when every path to it passes through the previous probe of the
                            // same line and document, i.e. no branch, switch or exception handler enters the code between
                            // them. Otherwise (e.g. `if (x) throw ...;` when x is false) the line would be lost.
                            var entryPoints = GetControlFlowEntryPoints(methodBody);
                            var originalIndexes = new Dictionary<Instruction, int>(instructions.Count);
                            for (var i = 0; i < instructions.Count; i++)
                            {
                                originalIndexes[instructions[i]] = i;
                            }

                            for (var i = 1; i < probes.Count; i++)
                            {
                                var previousProbe = probes[i - 1];
                                var currentProbe = probes[i];
                                if (previousProbe.Line != currentProbe.Line || previousProbe.FileSlot != currentProbe.FileSlot)
                                {
                                    continue;
                                }

                                var previousIndex = originalIndexes[previousProbe.Instruction];
                                var currentIndex = originalIndexes[currentProbe.Instruction];

                                // Sequence points are ordered by offset; never skip a probe if that does not hold.
                                var hasEntryPoint = currentIndex <= previousIndex;
                                for (var index = previousIndex + 1; index <= currentIndex; index++)
                                {
                                    if (entryPoints.Contains(instructions[index]))
                                    {
                                        hasEntryPoint = true;
                                        break;
                                    }
                                }

                                currentProbe.IsRedundant = !hasEntryPoint;
                            }

                            // Step 4 - Add a counters local per document.
                            // The single-probe optimization keeps the counters pointer on the evaluation stack for the
                            // first instruction, which is only valid when that instruction is reached once, from method
                            // entry: exception regions require an empty stack at try entry, and a branch back to the
                            // first instruction would arrive with a different stack.
                            VariableDefinition[]? countersVariables = null;
                            if (methodBody.HasExceptionHandlers ||
                                probes.Count > 1 ||
                                instructions[0] != probes[0].Instruction ||
                                entryPoints.Contains(instructions[0]))
                            {
                                countersVariables = new VariableDefinition[methodFiles.Count];
                                for (var i = 0; i < countersVariables.Length; i++)
                                {
                                    countersVariables[i] = _coverageMode == CoverageMode.LineExecution
                                                               ? new VariableDefinition(new PointerType(module.TypeSystem.Byte))
                                                               : new VariableDefinition(new PointerType(module.TypeSystem.Int32));
                                    methodBody.Variables.Add(countersVariables[i]);
                                }
                            }

                            // Step 5 - Insert the counter retrievers
                            var prologueIndex = 0;
                            for (var i = 0; i < methodFiles.Count; i++)
                            {
                                instructions.Insert(prologueIndex++, Instruction.Create(OpCodes.Ldc_I4, methodFiles[i].Index));
                                instructions.Insert(prologueIndex++, Instruction.Create(OpCodes.Call, reportGetCountersMethod));
                                if (countersVariables is not null)
                                {
                                    instructions.Insert(prologueIndex++, Instruction.Create(OpCodes.Stloc, countersVariables[i]));
                                }
                            }

                            // Step 6 - Insert line reporter
                            foreach (var probe in probes)
                            {
                                if (probe.IsRedundant)
                                {
                                    continue;
                                }

                                var currentInstruction = probe.Instruction;
                                var countersVariable = countersVariables?[probe.FileSlot];
                                var fileMetadata = methodFiles[probe.FileSlot];
                                var currentInstructionIndex = instructions.IndexOf(currentInstruction);
                                var currentInstructionClone = CloneInstruction(currentInstruction);

                                if (countersVariable is not null)
                                {
                                    currentInstruction.OpCode = OpCodes.Ldloc;
                                    currentInstruction.Operand = countersVariable;
                                }

                                var optIdx = currentInstructionIndex;
                                var indexValue = probe.Line - 1;
                                fileMetadata.Lines.Add(probe.Line);

                                switch (_coverageMode)
                                {
                                    case CoverageMode.LineCallCount:
                                        // Increments items in the counters array (to have the number of times a line was executed)
                                        if (countersVariable is null)
                                        {
                                            if (indexValue == 1)
                                            {
                                                currentInstruction.OpCode = OpCodes.Ldc_I4_4;
                                                currentInstruction.Operand = null;
                                                instructions.Insert(++optIdx, Instruction.Create(OpCodes.Add));
                                            }
                                            else if (indexValue > 1)
                                            {
                                                currentInstruction.OpCode = OpCodes.Ldc_I4;
                                                currentInstruction.Operand = indexValue;
                                                instructions.Insert(++optIdx, Instruction.Create(OpCodes.Conv_I));
                                                instructions.Insert(++optIdx, Instruction.Create(OpCodes.Ldc_I4_4));
                                                instructions.Insert(++optIdx, Instruction.Create(OpCodes.Mul));
                                                instructions.Insert(++optIdx, Instruction.Create(OpCodes.Add));
                                            }

                                            if (indexValue == 0)
                                            {
                                                currentInstruction.OpCode = OpCodes.Dup;
                                                currentInstruction.Operand = null;
                                            }
                                            else
                                            {
                                                instructions.Insert(++optIdx, Instruction.Create(OpCodes.Dup));
                                            }

                                            instructions.Insert(++optIdx, Instruction.Create(OpCodes.Ldind_I4));
                                            instructions.Insert(++optIdx, Instruction.Create(OpCodes.Ldc_I4_1));
                                            instructions.Insert(++optIdx, Instruction.Create(OpCodes.Add));
                                            instructions.Insert(++optIdx, Instruction.Create(OpCodes.Stind_I4));
                                        }
                                        else
                                        {
                                            if (indexValue == 1)
                                            {
                                                instructions.Insert(++optIdx, Instruction.Create(OpCodes.Ldc_I4_4));
                                                instructions.Insert(++optIdx, Instruction.Create(OpCodes.Add));
                                            }
                                            else if (indexValue > 1)
                                            {
                                                instructions.Insert(++optIdx, Instruction.Create(OpCodes.Ldc_I4, indexValue));
                                                instructions.Insert(++optIdx, Instruction.Create(OpCodes.Conv_I));
                                                instructions.Insert(++optIdx, Instruction.Create(OpCodes.Ldc_I4_4));
                                                instructions.Insert(++optIdx, Instruction.Create(OpCodes.Mul));
                                                instructions.Insert(++optIdx, Instruction.Create(OpCodes.Add));
                                            }

                                            instructions.Insert(++optIdx, Instruction.Create(OpCodes.Dup));
                                            instructions.Insert(++optIdx, Instruction.Create(OpCodes.Ldind_I4));
                                            instructions.Insert(++optIdx, Instruction.Create(OpCodes.Ldc_I4_1));
                                            instructions.Insert(++optIdx, Instruction.Create(OpCodes.Add));
                                            instructions.Insert(++optIdx, Instruction.Create(OpCodes.Stind_I4));
                                        }

                                        break;
                                    case CoverageMode.LineExecution:
                                        // Set 1 to items in the counters pointer (to check if the line was executed or not)
                                        if (countersVariable is null)
                                        {
                                            if (indexValue == 1)
                                            {
                                                currentInstruction.OpCode = OpCodes.Ldc_I4_1;
                                                currentInstruction.Operand = null;
                                                instructions.Insert(++optIdx, Instruction.Create(OpCodes.Add));
                                            }
                                            else if (indexValue > 1)
                                            {
                                                currentInstruction.OpCode = OpCodes.Ldc_I4;
                                                currentInstruction.Operand = indexValue;
                                                instructions.Insert(++optIdx, Instruction.Create(OpCodes.Add));
                                            }

                                            if (indexValue == 0)
                                            {
                                                currentInstruction.OpCode = OpCodes.Ldc_I4_1;
                                                currentInstruction.Operand = null;
                                            }
                                            else
                                            {
                                                instructions.Insert(++optIdx, Instruction.Create(OpCodes.Ldc_I4_1));
                                            }

                                            instructions.Insert(++optIdx, Instruction.Create(OpCodes.Stind_I1));
                                        }
                                        else
                                        {
                                            if (indexValue == 1)
                                            {
                                                instructions.Insert(++optIdx, Instruction.Create(OpCodes.Ldc_I4_1));
                                                instructions.Insert(++optIdx, Instruction.Create(OpCodes.Add));
                                            }
                                            else if (indexValue > 1)
                                            {
                                                instructions.Insert(++optIdx, Instruction.Create(OpCodes.Ldc_I4, indexValue));
                                                instructions.Insert(++optIdx, Instruction.Create(OpCodes.Add));
                                            }

                                            instructions.Insert(++optIdx, Instruction.Create(OpCodes.Ldc_I4_1));
                                            instructions.Insert(++optIdx, Instruction.Create(OpCodes.Stind_I1));
                                        }

                                        break;
                                }

                                instructions.Insert(++optIdx, currentInstructionClone);
                            }

                            isDirty = true;
                        }
                    }
                }

                // ****************************************************************************************************
                // Module metadata: Files field
                var fileCoverageMetadataTypeDefinition = datadogTracerAssembly.MainModule.GetType(typeof(FileCoverageMetadata).FullName);
                var fileCoverageMetadataTypeReference = module.ImportReference(fileCoverageMetadataTypeDefinition);
                var moduleCoverageMetadataImplFileMetadataField = new FieldReference("Files", new ArrayType(fileCoverageMetadataTypeReference), moduleCoverageMetadataTypeReference);
                lstMetadataInstructions.Add(Instruction.Create(OpCodes.Ldarg_0));
                lstMetadataInstructions.Add(Instruction.Create(OpCodes.Ldc_I4, fileDictionaryIndex.Count));
                lstMetadataInstructions.Add(Instruction.Create(OpCodes.Newarr, fileCoverageMetadataTypeReference));
                lstMetadataInstructions.Add(Instruction.Create(OpCodes.Stfld, moduleCoverageMetadataImplFileMetadataField));

                // Going through the fileDictionaryIndex to add the FileMetadata to the Files field
                var moduleCoverageMetadataImplFileMetadataCtor = new MethodReference(".ctor", module.TypeSystem.Void, fileCoverageMetadataTypeReference)
                {
                    HasThis = true,
                    Parameters =
                    {
                        new ParameterDefinition(module.TypeSystem.String),
                        new ParameterDefinition(module.TypeSystem.Int32),
                        new ParameterDefinition(module.TypeSystem.Int32),
                        new ParameterDefinition(new ArrayType(module.TypeSystem.Byte))
                    }
                };

                var fileOffset = 0;
                var fileBitmapBuffer = stackalloc byte[512];
                foreach (var fileMetadata in fileDictionaryIndex.Values.OrderBy(v => v.Index))
                {
                    var maxLine = fileMetadata.MaxLine;
                    lstMetadataInstructions.Add(Instruction.Create(OpCodes.Ldarg_0));
                    lstMetadataInstructions.Add(Instruction.Create(OpCodes.Ldfld, moduleCoverageMetadataImplFileMetadataField));
                    lstMetadataInstructions.Add(Instruction.Create(OpCodes.Ldc_I4, fileMetadata.Index));
                    lstMetadataInstructions.Add(Instruction.Create(OpCodes.Ldstr, fileMetadata.FileName));
                    lstMetadataInstructions.Add(Instruction.Create(OpCodes.Ldc_I4, fileOffset));
                    lstMetadataInstructions.Add(Instruction.Create(OpCodes.Ldc_I4, maxLine));

                    // Create file bitmap
                    var fileBitmapSize = FileBitmap.GetSize(maxLine);
                    using var fileBitmap = fileBitmapSize <= 512 ? new FileBitmap(fileBitmapBuffer, fileBitmapSize) : new FileBitmap(new byte[fileBitmapSize]);
                    foreach (var line in fileMetadata.Lines)
                    {
                        fileBitmap.Set(line);
                    }

                    // Create bitmap array and set the values
                    lstMetadataInstructions.Add(Instruction.Create(OpCodes.Ldc_I4, fileBitmap.Size));
                    lstMetadataInstructions.Add(Instruction.Create(OpCodes.Newarr, module.TypeSystem.Byte));
                    var arrayItem = 0;
                    foreach (var bitmapItem in fileBitmap)
                    {
                        lstMetadataInstructions.Add(Instruction.Create(OpCodes.Dup));
                        lstMetadataInstructions.Add(Instruction.Create(OpCodes.Ldc_I4, arrayItem++));
                        lstMetadataInstructions.Add(Instruction.Create(OpCodes.Ldc_I4, (int)bitmapItem));
                        lstMetadataInstructions.Add(Instruction.Create(OpCodes.Stelem_I1));
                    }

                    lstMetadataInstructions.Add(Instruction.Create(OpCodes.Newobj, moduleCoverageMetadataImplFileMetadataCtor));
                    lstMetadataInstructions.Add(Instruction.Create(OpCodes.Stelem_Any, fileCoverageMetadataTypeReference));
                    fileOffset += maxLine;
                }

                var moduleCoverageMetadataImplFileTotalLinesField = new FieldReference("TotalLines", module.TypeSystem.Int32, moduleCoverageMetadataTypeReference);
                lstMetadataInstructions.Add(Instruction.Create(OpCodes.Ldarg_0));
                lstMetadataInstructions.Add(Instruction.Create(OpCodes.Ldc_I4, (int)fileOffset));
                lstMetadataInstructions.Add(Instruction.Create(OpCodes.Stfld, moduleCoverageMetadataImplFileTotalLinesField));

                var moduleCoverageMetadataImplFileCoverageModeField = new FieldReference("CoverageMode", module.TypeSystem.Int32, moduleCoverageMetadataTypeReference);
                lstMetadataInstructions.Add(Instruction.Create(OpCodes.Ldarg_0));
                lstMetadataInstructions.Add(Instruction.Create(OpCodes.Ldc_I4, (int)_coverageMode));
                lstMetadataInstructions.Add(Instruction.Create(OpCodes.Stfld, moduleCoverageMetadataImplFileCoverageModeField));

                // ****************************************************************************************************
                lstMetadataInstructions.Add(Instruction.Create(OpCodes.Ret));

                // Copy metadata instructions to the .ctor
                foreach (var instruction in lstMetadataInstructions)
                {
                    moduleCoverageMetadataImplCtor.Body.Instructions.Add(instruction);
                }

                module.Types.Add(moduleCoverageMetadataImplTypeDef);

                // Change attributes to drop native bits
                if ((module.Attributes & ModuleAttributes.ILLibrary) == ModuleAttributes.ILLibrary)
                {
                    module.Architecture = TargetArchitecture.I386;
                    module.Attributes &= ~ModuleAttributes.ILLibrary;
                    module.Attributes |= ModuleAttributes.ILOnly;
                }

                // Save assembly if we modify it successfully
                if (isDirty)
                {
                    var coveredAssemblyAttributeTypeReference = module.ImportReference(datadogTracerAssembly.MainModule.GetType(typeof(CoveredAssemblyAttribute).FullName));
                    assemblyDefinition.CustomAttributes.Add(new CustomAttribute(new MethodReference(".ctor", module.TypeSystem.Void, coveredAssemblyAttributeTypeReference)
                    {
                        HasThis = true
                    }));

                    _logger.Debug($"Saving assembly: {_assemblyFilePath}");

                    // Create backup for dll and pdb and copy the Datadog.Trace assembly
                    var tracerAssemblyLocation = CopyRequiredAssemblies(assemblyDefinition, tracerTarget);
                    assemblyResolver.SetTracerAssemblyLocation(tracerAssemblyLocation);

                    WriteTargetAssembly(assemblyDefinition, _assemblyFilePath, _strongNameKeyBlob, _writePortablePdb, _logger);
                }

                _logger.Debug($"Done: {_assemblyFilePath} [Modified:{isDirty}]");
            }
            catch (SymbolsNotFoundException)
            {
                Ci.Coverage.Exceptions.PdbNotFoundException.Throw();
            }
            catch (SymbolsNotMatchingException ex)
            {
                // The symbols of the target are checked when it's read, so these come from the rewritten files, and the
                // assembly keeps its original code without probes.
                throw new InvalidOperationException($"Couldn't rewrite {_assemblyFilePath} for code coverage because symbols don't match their assembly.", ex);
            }
        }

        /// <summary>
        /// Reads the target assembly into memory while holding only the target-path read lock.
        /// </summary>
        /// <param name="assemblyFilePath">The assembly path to read.</param>
        /// <param name="assemblyResolver">The resolver used for Cecil metadata resolution.</param>
        /// <returns>The in-memory assembly definition to rewrite.</returns>
        internal static AssemblyDefinition ReadTargetAssembly(string assemblyFilePath, IAssemblyResolver assemblyResolver)
            => ReadTargetAssembly(assemblyFilePath, assemblyResolver, readSymbols: true);

        /// <summary>
        /// Reads the target assembly with its symbols, or without them when they don't match it.
        /// </summary>
        /// <param name="assemblyFilePath">The assembly path to read.</param>
        /// <param name="assemblyResolver">The resolver used for Cecil metadata resolution.</param>
        /// <param name="symbolsMismatch">The error raised by symbols that don't match the assembly, or null if they match.</param>
        /// <returns>The in-memory assembly definition to rewrite.</returns>
        private static AssemblyDefinition ReadTargetAssembly(string assemblyFilePath, IAssemblyResolver assemblyResolver, out SymbolsNotMatchingException? symbolsMismatch)
        {
            try
            {
                symbolsMismatch = null;
                return ReadTargetAssembly(assemblyFilePath, assemblyResolver, readSymbols: true);
            }
            catch (SymbolsNotMatchingException ex)
            {
                symbolsMismatch = ex;
                return ReadTargetAssembly(assemblyFilePath, assemblyResolver, readSymbols: false);
            }
        }

        private static AssemblyDefinition ReadTargetAssembly(string assemblyFilePath, IAssemblyResolver assemblyResolver, bool readSymbols)
        {
            using var assemblyLock = CoverageAssemblyPathLock.EnterRead(assemblyFilePath);
            return AssemblyDefinition.ReadAssembly(assemblyFilePath, new ReaderParameters
            {
                ReadSymbols = readSymbols,
                InMemory = true,
                AssemblyResolver = assemblyResolver,
            });
        }

        /// <summary>
        /// Writes the rewritten target assembly to a staging folder, then replaces the original files while holding the target-path write lock.
        /// </summary>
        /// <param name="assemblyDefinition">The rewritten assembly definition.</param>
        /// <param name="assemblyFilePath">The assembly path to overwrite.</param>
        /// <param name="strongNameKeyBlob">The optional strong-name key used when rewriting signed assemblies.</param>
        /// <param name="writePortablePdb">Whether a Windows PDB is replaced by a portable PDB instead of being rewritten as a Windows PDB.</param>
        internal static void WriteTargetAssembly(AssemblyDefinition assemblyDefinition, string assemblyFilePath, byte[]? strongNameKeyBlob, bool writePortablePdb)
            => WriteTargetAssembly(assemblyDefinition, assemblyFilePath, strongNameKeyBlob, writePortablePdb, static (source, destination, backup) => File.Replace(source, destination, backup), logger: null);

        internal static void WriteTargetAssembly(AssemblyDefinition assemblyDefinition, string assemblyFilePath, byte[]? strongNameKeyBlob, bool writePortablePdb, Action<string, string, string?> replaceFile)
            => WriteTargetAssembly(assemblyDefinition, assemblyFilePath, strongNameKeyBlob, writePortablePdb, replaceFile, logger: null);

        private static void WriteTargetAssembly(AssemblyDefinition assemblyDefinition, string assemblyFilePath, byte[]? strongNameKeyBlob, bool writePortablePdb, ICollectorLogger logger)
            => WriteTargetAssembly(assemblyDefinition, assemblyFilePath, strongNameKeyBlob, writePortablePdb, static (source, destination, backup) => File.Replace(source, destination, backup), logger);

        private static void WriteTargetAssembly(AssemblyDefinition assemblyDefinition, string assemblyFilePath, byte[]? strongNameKeyBlob, bool writePortablePdb, Action<string, string, string?> replaceFile, ICollectorLogger? logger)
        {
            // Without a provider, Cecil writes the symbols in the format it read them from. Its Windows PDB writer is the COM
            // ISymUnmanagedWriter2 (diasymreader), whose Close() has crashed the data collector with access violations, also
            // when assemblies are written one at a time, so by default a Windows PDB is replaced with a portable PDB.
            if (assemblyDefinition.MainModule.SymbolReader?.GetWriterProvider() is not NativePdbWriterProvider)
            {
                WriteStagedTargetAssembly(assemblyDefinition, assemblyFilePath, strongNameKeyBlob, symbolWriterProvider: null, replaceFile, logger);
            }
            else if (writePortablePdb)
            {
                logger?.Debug($"Writing a portable PDB for {assemblyFilePath}, which has a Windows PDB.");
                WriteStagedTargetAssembly(assemblyDefinition, assemblyFilePath, strongNameKeyBlob, new PortablePdbWriterProvider(), replaceFile, logger);
            }
            else
            {
                // A thread waiting here holds no path lock, so the current writer can still read the dependencies it resolves.
                lock (WindowsPdbWriteLock)
                {
                    WriteStagedTargetAssembly(assemblyDefinition, assemblyFilePath, strongNameKeyBlob, symbolWriterProvider: null, replaceFile, logger);
                }
            }
        }

        private static void WriteStagedTargetAssembly(AssemblyDefinition assemblyDefinition, string assemblyFilePath, byte[]? strongNameKeyBlob, ISymbolWriterProvider? symbolWriterProvider, Action<string, string, string?> replaceFile, ICollectorLogger? logger)
        {
            var targetDirectory = Path.GetDirectoryName(assemblyFilePath) ?? string.Empty;
            var stagingDirectory = Path.Combine(targetDirectory, StagingDirectoryPrefix + Path.GetRandomFileName());
            // File.Replace requires the same volume, and Cecil writes the PDB basename into the assembly.
            Directory.CreateDirectory(stagingDirectory);
            var stagedAssemblyPath = Path.Combine(stagingDirectory, Path.GetFileName(assemblyFilePath));
            var stagedSymbolsPath = Path.ChangeExtension(stagedAssemblyPath, ".pdb");
            var assemblyBackupPath = Path.Combine(stagingDirectory, ".assembly.backup");
            var symbolsBackupPath = Path.Combine(stagingDirectory, ".symbols.backup");
            var symbolsPath = Path.ChangeExtension(assemblyFilePath, ".pdb");
            var published = false;

            try
            {
                // The staged files belong to this rewrite and only this thread replaces the target, so nothing before the
                // replacement needs the target-path lock. Cecil reads the target's dependencies through their read locks
                // while it writes; holding the target's write lock across those reads would also make every thread that
                // reads this target wait for them, chaining waits along the dependency graph until the lock times out.
                // Cecil truncates this copy when writing, preserving the original Unix mode bits for publication.
                File.Copy(assemblyFilePath, stagedAssemblyPath);
                assemblyDefinition.Write(stagedAssemblyPath, new WriterParameters
                {
                    WriteSymbols = true,
                    SymbolWriterProvider = symbolWriterProvider,
                    StrongNameKeyBlob = strongNameKeyBlob
                });

                ValidateStagedAssemblyAndSymbols(stagedAssemblyPath);

                // Replacing the files must not overlap a read of the same path.
                using (CoverageAssemblyPathLock.EnterWrite(assemblyFilePath))
                {
                    ReplaceTargetFiles(stagedAssemblyPath, stagedSymbolsPath, assemblyFilePath, symbolsPath, assemblyBackupPath, symbolsBackupPath, replaceFile);
                }

                published = true;
            }
            finally
            {
                TryDeleteStagedFile(stagedAssemblyPath, logger);
                TryDeleteStagedFile(stagedSymbolsPath, logger);
                if (published)
                {
                    TryDeleteStagedFile(assemblyBackupPath, logger);
                    TryDeleteStagedFile(symbolsBackupPath, logger);
                }

                TryDeleteStagingDirectory(stagingDirectory, logger);
            }
        }

        private static void ValidateStagedAssemblyAndSymbols(string stagedAssemblyPath)
        {
            using var stagedAssembly = AssemblyDefinition.ReadAssembly(stagedAssemblyPath, new ReaderParameters { ReadSymbols = true, InMemory = true });
            if (!stagedAssembly.MainModule.HasSymbols)
            {
                throw new InvalidOperationException($"Rewritten symbols could not be read from '{Path.ChangeExtension(stagedAssemblyPath, ".pdb")}'.");
            }
        }

        private static void ReplaceTargetFiles(
            string stagedAssemblyPath,
            string stagedSymbolsPath,
            string assemblyFilePath,
            string symbolsPath,
            string assemblyBackupPath,
            string symbolsBackupPath,
            Action<string, string, string?> replaceFile)
        {
            if (!File.Exists(stagedSymbolsPath))
            {
                throw new InvalidOperationException($"Rewritten symbols were not created at '{stagedSymbolsPath}'.");
            }

            try
            {
                replaceFile(stagedSymbolsPath, symbolsPath, symbolsBackupPath);
                replaceFile(stagedAssemblyPath, assemblyFilePath, assemblyBackupPath);
            }
            catch (Exception publicationException)
            {
                var assemblyRollbackException = TryRestoreBackup(assemblyBackupPath, assemblyFilePath, replaceFile);
                var symbolsRollbackException = TryRestoreBackup(symbolsBackupPath, symbolsPath, replaceFile);
                if (assemblyRollbackException is not null || symbolsRollbackException is not null)
                {
                    var exceptions = new List<Exception> { publicationException };
                    if (assemblyRollbackException is not null)
                    {
                        exceptions.Add(assemblyRollbackException);
                    }

                    if (symbolsRollbackException is not null)
                    {
                        exceptions.Add(symbolsRollbackException);
                    }

                    throw new AggregateException("Failed to publish the rewritten assembly and to restore its original files.", exceptions);
                }

                throw;
            }
        }

        private static Exception? TryRestoreBackup(string backupPath, string targetPath, Action<string, string, string?> replaceFile)
        {
            if (!File.Exists(backupPath))
            {
                return null;
            }

            try
            {
                if (File.Exists(targetPath))
                {
                    replaceFile(backupPath, targetPath, null);
                }
                else
                {
                    File.Move(backupPath, targetPath);
                }

                return null;
            }
            catch (Exception exception)
            {
                return exception;
            }
        }

        private static void TryDeleteStagedFile(string filePath, ICollectorLogger? logger)
        {
            try
            {
                if (File.Exists(filePath))
                {
                    File.Delete(filePath);
                }
            }
            catch (Exception ex)
            {
                logger?.Warning($"Failed to remove coverage rewrite staging file '{filePath}': {ex}");
            }
        }

        private static void TryDeleteStagingDirectory(string directoryPath, ICollectorLogger? logger)
        {
            try
            {
                if (Directory.Exists(directoryPath) && !Directory.EnumerateFileSystemEntries(directoryPath).Any())
                {
                    Directory.Delete(directoryPath);
                }
            }
            catch (Exception ex)
            {
                logger?.Warning($"Failed to remove coverage rewrite staging directory '{directoryPath}': {ex}");
            }
        }

        internal static bool IsIgnoredAssembly(string? assemblyFileName)
        {
            if (assemblyFileName is not { Length: > 0 } fileName)
            {
                return false;
            }

            return Array.Exists(IgnoredAssemblies, ignoredAssembly => string.Equals(fileName, ignoredAssembly, StringComparison.OrdinalIgnoreCase)) ||
                   Array.Exists(IgnoredAssemblyPrefixes, ignoredPrefix => fileName.StartsWith(ignoredPrefix, StringComparison.OrdinalIgnoreCase));
        }

        internal static bool IsIgnoredAssemblyDependencyManifest(string? depsJsonFileName)
        {
            const string depsJsonSuffix = ".deps.json";
            if (depsJsonFileName is not { Length: > 0 } fileName ||
                !fileName.EndsWith(depsJsonSuffix, StringComparison.OrdinalIgnoreCase))
            {
                return false;
            }

            var assemblyFileName = fileName.Substring(0, fileName.Length - depsJsonSuffix.Length) + ".dll";
            return IsIgnoredAssembly(assemblyFileName);
        }

        // Cecil derives the assembly identity from the strong-name public key blob before signing.
        // Mirror that conversion so mismatched configured SNK files are detected before rewriting.
        internal static bool StrongNameKeyMatchesAssemblyPublicKey(AssemblyNameDefinition assemblyName, byte[] strongNameKeyBlob)
        {
            return TryGetStrongNamePublicKey(strongNameKeyBlob, out var publicKey) &&
                   assemblyName.PublicKey is { Length: > 0 } assemblyPublicKey &&
                   assemblyPublicKey.SequenceEqual(publicKey);
        }

        internal static bool TryGetStrongNamePublicKey(byte[]? strongNameKeyBlob, out byte[] publicKey)
        {
            publicKey = Array.Empty<byte>();

            if (strongNameKeyBlob is not { Length: > 20 })
            {
                return false;
            }

            if (IsStrongNamePublicKeyBlob(strongNameKeyBlob))
            {
                publicKey = strongNameKeyBlob;
                return true;
            }

            byte[] capiPublicKeyBlob;
            if (IsCapiPublicKeyBlob(strongNameKeyBlob))
            {
                capiPublicKeyBlob = strongNameKeyBlob;
            }
            else if (!TryGetCapiPublicKeyBlobFromPrivateKey(strongNameKeyBlob, out capiPublicKeyBlob))
            {
                return false;
            }

            publicKey = CreateStrongNamePublicKey(capiPublicKeyBlob);
            return true;
        }

        private static bool IsStrongNamePublicKeyBlob(byte[] blob)
        {
            return blob.Length > 12 &&
                   blob[0] == 0x00 &&
                   blob[12] == 0x06 &&
                   IsCapiPublicKeyBlob(blob, 12);
        }

        private static bool IsCapiPublicKeyBlob(byte[] blob, int offset = 0)
        {
            if (blob.Length < offset + 20 ||
                blob[offset] != 0x06 ||
                blob[offset + 1] != 0x02 ||
                blob[offset + 2] != 0x00 ||
                blob[offset + 3] != 0x00 ||
                ReadUInt32LittleEndian(blob, offset + 8) != 0x31415352)
            {
                return false;
            }

            var bitLength = ReadInt32LittleEndian(blob, offset + 12);
            if (bitLength <= 0 || bitLength % 8 != 0)
            {
                return false;
            }

            var keyLength = bitLength / 8;
            return blob.Length >= offset + 20 + keyLength;
        }

        private static bool TryGetCapiPublicKeyBlobFromPrivateKey(byte[] privateKeyBlob, out byte[] publicKeyBlob)
        {
            publicKeyBlob = Array.Empty<byte>();

            if (privateKeyBlob.Length < 20 ||
                privateKeyBlob[0] != 0x07 ||
                privateKeyBlob[1] != 0x02 ||
                privateKeyBlob[2] != 0x00 ||
                privateKeyBlob[3] != 0x00 ||
                ReadUInt32LittleEndian(privateKeyBlob, 8) != 0x32415352)
            {
                return false;
            }

            var bitLength = ReadInt32LittleEndian(privateKeyBlob, 12);
            if (bitLength <= 0 || bitLength % 8 != 0)
            {
                return false;
            }

            var keyLength = bitLength / 8;
            if (privateKeyBlob.Length < 20 + keyLength)
            {
                return false;
            }

            publicKeyBlob = new byte[20 + keyLength];
            publicKeyBlob[0] = 0x06;
            publicKeyBlob[1] = 0x02;
            publicKeyBlob[5] = 0x24;
            publicKeyBlob[8] = 0x52;
            publicKeyBlob[9] = 0x53;
            publicKeyBlob[10] = 0x41;
            publicKeyBlob[11] = 0x31;
            Buffer.BlockCopy(privateKeyBlob, 12, publicKeyBlob, 12, 8);
            Buffer.BlockCopy(privateKeyBlob, 20, publicKeyBlob, 20, keyLength);
            return true;
        }

        private static byte[] CreateStrongNamePublicKey(byte[] capiPublicKeyBlob)
        {
            var publicKey = new byte[12 + capiPublicKeyBlob.Length];
            Buffer.BlockCopy(capiPublicKeyBlob, 0, publicKey, 12, capiPublicKeyBlob.Length);
            publicKey[1] = 0x24;
            publicKey[4] = 0x04;
            publicKey[5] = 0x80;
            WriteInt32LittleEndian(publicKey, 8, capiPublicKeyBlob.Length);
            return publicKey;
        }

        private static int ReadInt32LittleEndian(byte[] buffer, int offset)
        {
            return (int)ReadUInt32LittleEndian(buffer, offset);
        }

        private static uint ReadUInt32LittleEndian(byte[] buffer, int offset)
        {
            return buffer[offset] |
                   ((uint)buffer[offset + 1] << 8) |
                   ((uint)buffer[offset + 2] << 16) |
                   ((uint)buffer[offset + 3] << 24);
        }

        private static void WriteInt32LittleEndian(byte[] buffer, int offset, int value)
        {
            buffer[offset] = (byte)value;
            buffer[offset + 1] = (byte)(value >> 8);
            buffer[offset + 2] = (byte)(value >> 16);
            buffer[offset + 3] = (byte)(value >> 24);
        }

        private static void RemoveShortOpCodes(Instruction instruction)
        {
            if (instruction.OpCode == OpCodes.Br_S) { instruction.OpCode = OpCodes.Br; }
            if (instruction.OpCode == OpCodes.Brfalse_S) { instruction.OpCode = OpCodes.Brfalse; }
            if (instruction.OpCode == OpCodes.Brtrue_S) { instruction.OpCode = OpCodes.Brtrue; }
            if (instruction.OpCode == OpCodes.Leave_S) { instruction.OpCode = OpCodes.Leave; }
            if (instruction.OpCode == OpCodes.Blt_S) { instruction.OpCode = OpCodes.Blt; }
            if (instruction.OpCode == OpCodes.Blt_Un_S) { instruction.OpCode = OpCodes.Blt_Un; }
            if (instruction.OpCode == OpCodes.Ble_S) { instruction.OpCode = OpCodes.Ble; }
            if (instruction.OpCode == OpCodes.Ble_Un_S) { instruction.OpCode = OpCodes.Ble_Un; }
            if (instruction.OpCode == OpCodes.Bgt_S) { instruction.OpCode = OpCodes.Bgt; }
            if (instruction.OpCode == OpCodes.Bgt_Un_S) { instruction.OpCode = OpCodes.Bgt_Un; }
            if (instruction.OpCode == OpCodes.Bge_S) { instruction.OpCode = OpCodes.Bge; }
            if (instruction.OpCode == OpCodes.Bge_Un_S) { instruction.OpCode = OpCodes.Bge_Un; }
            if (instruction.OpCode == OpCodes.Beq_S) { instruction.OpCode = OpCodes.Beq; }
            if (instruction.OpCode == OpCodes.Bne_Un_S) { instruction.OpCode = OpCodes.Bne_Un; }
        }

        private static Instruction CloneInstruction(Instruction instruction)
        {
            return instruction.Operand switch
            {
                null => Instruction.Create(instruction.OpCode),
                string strOp => Instruction.Create(instruction.OpCode, strOp),
                int intOp => Instruction.Create(instruction.OpCode, intOp),
                long lngOp => Instruction.Create(instruction.OpCode, lngOp),
                byte byteOp => Instruction.Create(instruction.OpCode, byteOp),
                sbyte sbyteOp => Instruction.Create(instruction.OpCode, sbyteOp),
                double dblOp => Instruction.Create(instruction.OpCode, dblOp),
                FieldReference fRefOp => Instruction.Create(instruction.OpCode, fRefOp),
                MethodReference mRefOp => Instruction.Create(instruction.OpCode, mRefOp),
                CallSite callOp => Instruction.Create(instruction.OpCode, callOp),
                Instruction instOp => Instruction.Create(instruction.OpCode, instOp),
                Instruction[] instsOp => Instruction.Create(instruction.OpCode, instsOp),
                VariableDefinition vDefOp => Instruction.Create(instruction.OpCode, vDefOp),
                ParameterDefinition pDefOp => Instruction.Create(instruction.OpCode, pDefOp),
                TypeReference tRefOp => Instruction.Create(instruction.OpCode, tRefOp),
                float sOp => Instruction.Create(instruction.OpCode, sOp),
                _ => throw new Exception($"Instruction: {instruction.OpCode} cannot be cloned.")
            };
        }

        private string GetDatadogTracer(TracerTarget tracerTarget)
        {
            // Get the Datadog.Trace path

            if (string.IsNullOrEmpty(_settings.TracerHome))
            {
                // If tracer home is empty then we try to load the Datadog.Trace.dll in the current folder.
                return "Datadog.Trace.dll";
            }

            var targetFolder = "net461";
            switch (tracerTarget)
            {
                case TracerTarget.Net461:
                    targetFolder = "net461";
                    break;
                case TracerTarget.Netstandard20:
                    targetFolder = "netstandard2.0";
                    break;
                case TracerTarget.Netcoreapp31:
                    targetFolder = "netcoreapp3.1";
                    break;
                case TracerTarget.Net60:
                    targetFolder = "net6.0";
                    break;
            }

            return Path.Combine(_settings.TracerHome, targetFolder, "Datadog.Trace.dll");
        }

        private string CopyRequiredAssemblies(AssemblyDefinition assemblyDefinition, TracerTarget tracerTarget)
        {
            try
            {
                if (_settings.TracerHome is null)
                {
                    _logger.Error("CopyRequiredAssemblies: TracerHome is not set. Cannot copy Datadog.Trace assembly.");
                    return string.Empty;
                }

                // Get the Datadog.Trace path
                string targetFolder = "net461";
                switch (tracerTarget)
                {
                    case TracerTarget.Net461:
                        targetFolder = "net461";
                        break;
                    case TracerTarget.Netstandard20:
                        targetFolder = "netstandard2.0";
                        break;
                    case TracerTarget.Netcoreapp31:
                        targetFolder = "netcoreapp3.1";
                        break;
                    case TracerTarget.Net60:
                        targetFolder = "net6.0";
                        break;
                }

                var datadogTraceDllPath = string.IsNullOrEmpty(_settings.TracerHome) ? "Datadog.Trace.dll" : Path.Combine(_settings.TracerHome, targetFolder, "Datadog.Trace.dll");
                var datadogTracePdbPath = string.IsNullOrEmpty(_settings.TracerHome) ? "Datadog.Trace.pdb" : Path.Combine(_settings.TracerHome, targetFolder, "Datadog.Trace.pdb");

                // Global lock for copying the Datadog.Trace assembly to the output folder
                lock (PadLock)
                {
                    // Copying the Datadog.Trace assembly
                    var assembly = typeof(Tracer).Assembly;
                    var assemblyLocation = assembly.Location;
                    var outputAssemblyDllLocation = Path.Combine(Path.GetDirectoryName(_assemblyFilePath) ?? string.Empty, Path.GetFileName(assemblyLocation));
                    var outputAssemblyPdbLocation = Path.Combine(Path.GetDirectoryName(_assemblyFilePath) ?? string.Empty, Path.GetFileNameWithoutExtension(assemblyLocation) + ".pdb");
                    if (!File.Exists(outputAssemblyDllLocation) ||
                        assembly.GetName().Version >= AssemblyName.GetAssemblyName(outputAssemblyDllLocation).Version)
                    {
                        _logger.Debug($"CopyRequiredAssemblies: Writing ({tracerTarget}) {outputAssemblyDllLocation} ...");

                        if (File.Exists(datadogTraceDllPath))
                        {
                            File.Copy(datadogTraceDllPath, outputAssemblyDllLocation, true);
                        }

                        if (File.Exists(datadogTracePdbPath))
                        {
                            File.Copy(datadogTracePdbPath, outputAssemblyPdbLocation, true);
                        }
                    }

                    HasTracerAssemblyCopied = true;
                    return outputAssemblyDllLocation;
                }
            }
            catch (Exception ex)
            {
                _logger.Error(ex);
            }

            return string.Empty;
        }

        internal TracerTarget GetTracerTarget(AssemblyDefinition assemblyDefinition)
        {
            foreach (var customAttribute in assemblyDefinition.CustomAttributes)
            {
                if (customAttribute.AttributeType.FullName == "System.Runtime.Versioning.TargetFrameworkAttribute")
                {
                    var targetValue = (string)customAttribute.ConstructorArguments[0].Value;
                    _logger.Debug($"GetTracerTarget: TargetValue detected: {targetValue}");

                    if (targetValue.Contains(".NETFramework,Version="))
                    {
                        _logger.Debug($"GetTracerTarget: Returning TracerTarget.Net461 from {targetValue}");
                        return TracerTarget.Net461;
                    }

                    var matchTarget = NetCorePattern.Match(targetValue);
                    if (matchTarget.Success)
                    {
                        _logger.Debug("GetTracerTarget: NetCoreApp pattern detected.");
                        var versionValue = matchTarget.Groups[1].Value;
                        _logger.Debug($"GetTracerTarget: Version value {versionValue}");
                        if (float.TryParse(versionValue, NumberStyles.AllowDecimalPoint, CultureInfo.InvariantCulture, out var version))
                        {
                            _logger.Debug($"GetTracerTarget: Parse result {version.ToString(CultureInfo.InvariantCulture)}");

                            if (version >= 2.0 && version <= 3.0)
                            {
                                _logger.Debug($"GetTracerTarget: Returning TracerTarget.Netstandard20 from {targetValue}");
                                return TracerTarget.Netstandard20;
                            }

                            if (version > 3.0 && version <= 5.0)
                            {
                                _logger.Debug($"GetTracerTarget: Returning TracerTarget.Netcoreapp31 from {targetValue}");
                                return TracerTarget.Netcoreapp31;
                            }

                            if (version > 5.0)
                            {
                                _logger.Debug($"GetTracerTarget: Returning TracerTarget.Net60 from {targetValue}");
                                return TracerTarget.Net60;
                            }
                        }
                    }
                }
            }

            var coreLibrary = assemblyDefinition.MainModule.TypeSystem.CoreLibrary;
            _logger.Debug($"GetTracerTarget: Calculating TracerTarget from: {((AssemblyNameReference)coreLibrary).FullName} in {assemblyDefinition.FullName}");
            switch (coreLibrary.Name)
            {
                case "netstandard" when coreLibrary is AssemblyNameReference coreAsmRef && coreAsmRef.Version.Major == 2:
                case "System.Private.CoreLib":
                case "System.Runtime":
                    _logger.Debug("GetTracerTarget: Returning TracerTarget.Netstandard20");
                    return TracerTarget.Netstandard20;
            }

            _logger.Debug("GetTracerTarget: Returning TracerTarget.Net461");
            return TracerTarget.Net461;
        }

        private static HashSet<Instruction> GetControlFlowEntryPoints(MethodBody methodBody)
        {
            // Instructions that can be reached other than by falling through from the previous instruction.
            var entryPoints = new HashSet<Instruction>();
            foreach (var instruction in methodBody.Instructions)
            {
                switch (instruction.Operand)
                {
                    case Instruction target:
                        entryPoints.Add(target);
                        break;
                    case Instruction[] targets:
                        foreach (var target in targets)
                        {
                            entryPoints.Add(target);
                        }

                        break;
                }
            }

            foreach (var exceptionHandler in methodBody.ExceptionHandlers)
            {
                entryPoints.Add(exceptionHandler.HandlerStart);
                if (exceptionHandler.FilterStart is not null)
                {
                    entryPoints.Add(exceptionHandler.FilterStart);
                }
            }

            return entryPoints;
        }

#pragma warning disable SA1201
        private sealed class CoverageProbe
        {
            public CoverageProbe(Instruction instruction, int line, int fileSlot)
            {
                Instruction = instruction;
                Line = line;
                FileSlot = fileSlot;
            }

            public Instruction Instruction { get; }

            public int Line { get; }

            public int FileSlot { get; }

            public bool IsRedundant { get; set; }
        }

        private readonly struct FileMetadata
        {
            public FileMetadata(int index, string fileName)
            {
                Index = index;
                FileName = fileName;
                Lines = new HashSet<int>();
            }

            public int Index { get; }

            public string FileName { get; }

            public HashSet<int> Lines { get; }

            public int MaxLine => Lines.Max();
        }
    }
}
