using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Reflection.Metadata;
using System.Reflection.PortableExecutable;
using System.Runtime.InteropServices;
using System.Text;
using ILVerify;
using Internal.TypeSystem;
using Internal.TypeSystem.Ecma;

namespace Datadog.InstrumentedAssemblyVerification
{
    internal class ILVerifyVerification : IVerification
    {
        // These are errors that we don't care much about,
        // or they already existed in the original assembly.
        private readonly List<int> _errorsToExclude = new()
        {
            (int) VerifierError.StackByRef,
            (int) VerifierError.StackUnexpected,
            (int) VerifierError.InitLocals,
            (int) VerifierError.ThrowOrCatchOnlyExceptionType,
            (int) ExceptionStringID.MissingMethod
        };

        private const string CoreLibAssemblyNetCore = "System.Private.CoreLib.dll";
        private const string CoreLibAssemblyNetFramework = "mscorlib.dll";
        private readonly string _assemblyLocation;
        private readonly List<(string type, string method)> _methods;
        private readonly Verifier _verifier;
        private readonly InstrumentationVerificationLogger _logger;
        private readonly bool _isNetFrameworkModule;

        // originalAssemblyLocation is the assembly that was instrumented: its folder has the dependencies
        public ILVerifyVerification(string assemblyLocation, string originalAssemblyLocation, List<(string type, string method)> methods, InstrumentationVerificationLogger logger)
        {
            _logger = logger;
            _assemblyLocation = assemblyLocation;
            _methods = methods;
            // Decided from the original: instrumenting a netstandard module adds a reference to the core library it ran on
            _isNetFrameworkModule = IsNetFrameworkModule(originalAssemblyLocation);

            _verifier =
                new Verifier(
                    new Resolver(_assemblyLocation, originalAssemblyLocation, _isNetFrameworkModule),
                    new VerifierOptions { SanityChecks = true, IncludeMetadataTokensInErrorMessages = true });
        }

        /// <summary>
        /// A module that references mscorlib runs on .NET Framework. While we run on .NET Framework, so does a module that
        /// doesn't reference System.Private.CoreLib (netstandard, portable): the modules we verify ran in this kind of runtime.
        /// </summary>
        private static bool IsNetFrameworkModule(string assemblyLocation)
        {
            using var peReader = new PEReader(File.OpenRead(assemblyLocation));
            var reader = peReader.GetMetadataReader();
            var references = reader.AssemblyReferences.Select(ar => reader.GetString(reader.GetAssemblyReference(ar).Name)).ToList();
            return references.Contains("mscorlib") ||
                   (!AssemblyUtils.IsCoreClr() && !references.Contains("System.Private.CoreLib"));
        }

        public List<string> Verify()
        {
            _logger.Info($"{nameof(ILVerifyVerification)} Verifying {_assemblyLocation} starts");

            using var peReader = new PEReader(File.OpenRead(_assemblyLocation));
            _verifier.SetSystemModuleName(new AssemblyName(_isNetFrameworkModule ? CoreLibAssemblyNetFramework : CoreLibAssemblyNetCore));

            // "GetModule" method is internal, but we need to work around it with Reflection.
            // Not sure why it's like that, as it is needed by anyone trying to consume ILVerify externally :/ 
            var module = (EcmaModule)
                _verifier.GetType()
                         .GetMethod("GetModule", BindingFlags.NonPublic | BindingFlags.Instance)?
                         .Invoke(_verifier, new object[] { peReader });

            if (module == null)
            {
                _logger.Error("Error(s) Verifying " + _assemblyLocation);
                throw new Exception("Failed to get EcmaModule from ILVerifier");
            }

            var errors = VerifyAssembly(peReader, module, _assemblyLocation);

            return errors;
        }

        private List<string> VerifyAssembly(PEReader peReader, EcmaModule module, string path)
        {
            var methodsErrors = VerifyMethods(peReader, module, path, out int verifiedMethodCounter);
            var typesErrors = VerifyTypes(peReader, out int verifiedTypeCounter);
            var errors = methodsErrors.Concat(typesErrors).ToList();
            if (_methods.Count > 0 && verifiedMethodCounter == 0)
            {
                // No path in the error, so the same failure on the original module cancels it out
                errors.Add($"{nameof(ILVerifyVerification)} verified none of the {_methods.Count} instrumented methods");
            }

            if (errors.Count > 0)
            {
                _logger.Error($"{nameof(ILVerifyVerification)} Verifying {path} ended with errors");
            }
            else
            {
                _logger.Info($"{nameof(ILVerifyVerification)} Verifying {path} ended without errors");
            }

            _logger.Debug("--- Verification Stats: ---");
            _logger.Debug($"Types found and verified: {verifiedTypeCounter}");
            _logger.Debug($"Methods found and verified: {verifiedMethodCounter}");

            return errors;
        }

        private List<string> VerifyMethods(PEReader peReader, EcmaModule module, string path, out int verifiedMethodCounter)
        {
            var errors = new List<string>();
            verifiedMethodCounter = 0;
            string moduleName = Path.GetFileName(path);
            MetadataReader metadataReader = peReader.GetMetadataReader();
            var methodsWithoutParameters = new HashSet<string>(_methods.Select(m => m.type + "." + m.method.Substring(0, m.method.IndexOf('('))));
            foreach (var methodHandle in metadataReader.MethodDefinitions)
            {
                string methodName = null;
                try
                {
                    methodName = GetQualifiedMethodName(metadataReader, methodHandle);
                    // verify only instrumented methods (and all their overloads).
                    if (!methodsWithoutParameters.Contains(methodName))
                    {
                        continue;
                    }

                    var results = _verifier.Verify(peReader, methodHandle);
                    foreach (var result in results)
                    {
                        if (!ShouldIgnoreVerificationResult(result) && !IsKnownFalseError(result, methodName, peReader, metadataReader.GetMethodDefinition(methodHandle)))
                        {
                            string error = PrintVerifyMethodsResult(result, module, moduleName);
                            errors.Add(error);
                        }
                    }

                    verifiedMethodCounter++;
                }
                catch (AssemblyResolutionException e)
                {
                    // Expected when a referenced assembly wasn't loaded at the time we captured the information,
                    // but the method is then not verified, so say so
                    _logger.Warn($"{nameof(ILVerifyVerification)} Skipped {methodName}: {e.Message}");
                }
                catch (Exception e)
                {
                    _logger.Error($"{nameof(ILVerifyVerification)} Could not verify {methodName}{Environment.NewLine}{e.ToString()}");
                }
            }

            return errors;
        }

        private string PrintVerifyMethodsResult(VerificationResult result, EcmaModule module, string moduleName)
        {
            var sb = new StringBuilder();
            sb.Append($"{nameof(ILVerifyVerification)} [IL]: [");
            if (result.Code != VerifierError.None)
            {
                sb.Append(result.Code);
            }
            else
            {
                sb.Append(result.ExceptionID);
            }

            sb.Append("]: ");

            sb.Append("[");
            sb.Append(moduleName);
            sb.Append(" : ");

            MetadataReader metadataReader = module.MetadataReader;

            sb.Append(GetTypeFullName(metadataReader, metadataReader.GetMethodDefinition(result.Method).GetDeclaringType()));
            sb.Append("::");
            var method = (EcmaMethod) module.GetMethod(result.Method);
            sb.Append(PrintMethod(method));
            sb.Append("]");

            if (result.Code != VerifierError.None)
            {
                if (result.TryGetArgumentValue("Found", out string found))
                {
                    sb.Append("[found ");
                    sb.Append(found);
                    sb.Append("]");
                }

                if (result.TryGetArgumentValue("Expected", out string expected))
                {
                    sb.Append("[expected ");
                    sb.Append(expected);
                    sb.Append("]");
                }

                if (result.TryGetArgumentValue("Token", out int token))
                {
                    sb.Append("[token  0x");
                    sb.Append(token.ToString("X8"));
                    sb.Append("]");
                }
            }

            sb.Append(" ");
            sb.AppendLine(result.Args == null ?
                              result.Message :
                              String.Format(result.Message, result.Args));

            string error = sb.ToString();

            // We don't want to add offsets to 'errors' because it ill be different between original and instrumented assemblies, so we only log it to help with debugging
            // A failure of ILVerify itself has no offset
            _logger.Error(result.ErrorArguments == null ? error : error + $"at [offset 0x{result.GetArgumentValue<int>("Offset"):X8}]");

            return error;
        }

        private static string PrintMethod(EcmaMethod method)
        {
            var sb = new StringBuilder();

            sb.Append(method.Name);
            sb.Append("(");
            try
            {
                if (method.Signature.Length > 0)
                {
                    bool first = true;
                    foreach (var parameter in method.Signature)
                    {
                        if (first)
                        {
                            first = false;
                        }
                        else
                        {
                            sb.Append(", ");
                        }

                        sb.Append(parameter.ToString());
                    }
                }
            }
            catch
            {
                sb.Append("Error while getting method signature");
            }

            sb.Append(")");
            return sb.ToString();
        }

        private List<string> VerifyTypes(PEReader peReader, out int verifiedTypeCounter)
        {
            var errors = new List<string>();
            verifiedTypeCounter = 0;
            MetadataReader metadataReader = peReader.GetMetadataReader();

            foreach (TypeDefinitionHandle typeHandle in metadataReader.TypeDefinitions)
            {
                // get fully qualified type name
#if DEBUG
                string className = GetQualifiedClassName(metadataReader, typeHandle);
#endif
                IEnumerable<VerificationResult> results;
                try
                {
                    results = _verifier.Verify(peReader, typeHandle).ToList();
                }
                catch (AssemblyResolutionException e)
                {
                    _logger.Warn($"{nameof(ILVerifyVerification)} Skipped type {GetTypeFullName(metadataReader, typeHandle)}: {e.Message}");
                    continue;
                }

                foreach (VerificationResult result in results)
                {
                    if (!ShouldIgnoreVerificationResult(result))
                    {
                        string error = $"{result.Message}: {result.Args}";
                        _logger.Error(error);
                        errors.Add(error);
                    }
                }

                verifiedTypeCounter++;
            }

            return errors;
        }

        /// <summary>
        /// This method returns the fully qualified class name.
        /// </summary>
        private string GetQualifiedClassName(MetadataReader metadataReader, TypeDefinitionHandle typeHandle)
        {
            var typeDef = metadataReader.GetTypeDefinition(typeHandle);
            string typeName = metadataReader.GetString(typeDef.Name);

            string namespaceName = metadataReader.GetString(typeDef.Namespace);
            string assemblyName = metadataReader.GetString(metadataReader.IsAssembly ? metadataReader.GetAssemblyDefinition().Name : metadataReader.GetModuleDefinition().Name);

            var builder = new StringBuilder();
            builder.Append($"[{assemblyName}]");
            if (!string.IsNullOrEmpty(namespaceName))
            {
                builder.Append($"{namespaceName}.");
            }

            builder.Append($"{typeName}");

            return builder.ToString();
        }

        /// <summary>
        /// This method returns the fully qualified method name by concatenating assembly, type and method name.
        /// This method exists to avoid additional assembly resolving, which might be triggered by calling
        /// MethodDesc.ToString().
        /// </summary>
        private static string GetQualifiedMethodName(MetadataReader metadataReader, MethodDefinitionHandle methodHandle)
        {
            var methodDef = metadataReader.GetMethodDefinition(methodHandle);
            return GetTypeFullName(metadataReader, methodDef.GetDeclaringType()) + "." + metadataReader.GetString(methodDef.Name);
        }

        /// <summary>
        /// The type name the way dnlib writes TypeDef.FullName, which is how the instrumented methods are given to us:
        /// "Namespace.Type", and "Namespace.Outer/Nested" for a nested type.
        /// </summary>
        private static string GetTypeFullName(MetadataReader metadataReader, TypeDefinitionHandle typeHandle)
        {
            var typeDef = metadataReader.GetTypeDefinition(typeHandle);
            string namespaceName = metadataReader.GetString(typeDef.Namespace);
            string name = string.IsNullOrEmpty(namespaceName) ? metadataReader.GetString(typeDef.Name) : namespaceName + "." + metadataReader.GetString(typeDef.Name);
            var declaringType = typeDef.GetDeclaringType();
            return declaringType.IsNil ? name : GetTypeFullName(metadataReader, declaringType) + "/" + name;
        }

        private bool ShouldIgnoreVerificationResult(VerificationResult result)
        {
            return _errorsToExclude.Contains((int) result.Code) ||
                   result.ExceptionID != null && _errorsToExclude.Contains((int) result.ExceptionID);
        }

        private static bool IsKnownFalseError(VerificationResult result, string methodName, PEReader peReader, MethodDefinition method)
        {
            switch (result.Code)
            {
                // The loader stub pins a char array to pass it to native code, which is never verifiable
                case VerifierError.ExpectedNumericType:
                    return methodName == "__DDVoidMethodType__.__DDVoidMethodCall__";

                // ILVerify enters a filter that is inside a finally block without the exception on the stack
                case VerifierError.StackUnderflow:
                    int offset = result.GetArgumentValue<int>("Offset");
                    return peReader.GetMethodBody(method.RelativeVirtualAddress).ExceptionRegions.Any(region => region.FilterOffset == offset);

                default:
                    return false;
            }
        }

        private class Resolver : IResolver
        {
            private readonly string[] _directories;
            private readonly Dictionary<string, PEReader> _readers = new(StringComparer.OrdinalIgnoreCase);

            public Resolver(string assemblyLocation, string originalAssemblyLocation, bool isNetFrameworkModule)
            {
                string[] directories = [Path.GetDirectoryName(assemblyLocation), Path.GetDirectoryName(originalAssemblyLocation), GetFrameworkDirectory(isNetFrameworkModule)];
                _directories = directories
                              .Where(directory => !string.IsNullOrEmpty(directory))
                              .Distinct(StringComparer.OrdinalIgnoreCase)
                              .ToArray();
            }

            /// <summary>
            /// The folder of the framework assemblies: the runtime we run on when it's the module's kind of runtime,
            /// else the installed .NET Framework 4 for a .NET Framework module.
            /// </summary>
            private static string GetFrameworkDirectory(bool isNetFrameworkModule)
            {
                if (isNetFrameworkModule == !AssemblyUtils.IsCoreClr())
                {
                    return RuntimeEnvironment.GetRuntimeDirectory();
                }

                string windows = Environment.GetEnvironmentVariable("WINDIR");
                return isNetFrameworkModule && windows != null
                           ? Path.Combine(windows, "Microsoft.NET", Environment.Is64BitProcess ? "Framework64" : "Framework", "v4.0.30319")
                           : null;
            }

            public PEReader Resolve(string simpleName)
            {
                // TODO: we can use "Runtime package store" to resolve modules that doesn't exist in original modules folder
                // https://docs.microsoft.com/en-us/dotnet/core/deploying/runtime-store
                // /usr/local/share/dotnet/store on macOS/Linux and C:/Program Files/dotnet/store on Windows
                foreach (string directory in _directories)
                {
                    string firstCandidate = Path.Combine(directory, simpleName);
                    foreach (string candidate in new[] { firstCandidate, firstCandidate + ".dll", firstCandidate + ".exe", firstCandidate + ".so" })
                    {
                        if (File.Exists(candidate))
                        {
                            return GetReader(candidate);
                        }
                    }
                }

                // Instrumented code calls Datadog.Trace, which is in neither folder but is loaded here
                if (simpleName.StartsWith("Datadog.Trace", StringComparison.OrdinalIgnoreCase))
                {
                    var loaded = AppDomain.CurrentDomain.GetAssemblies()
                                          .FirstOrDefault(assembly => !assembly.IsDynamic &&
                                                                      !string.IsNullOrEmpty(assembly.Location) &&
                                                                      string.Equals(assembly.GetName().Name, simpleName, StringComparison.OrdinalIgnoreCase));
                    if (loaded != null)
                    {
                        return GetReader(loaded.Location);
                    }
                }

                throw new AssemblyResolutionException("Could not resolve assembly " + simpleName);
            }

            // ILVerify identifies a module by its reader: with a second reader, the types of the same assembly no longer match
            private PEReader GetReader(string path)
            {
                if (!_readers.TryGetValue(path, out var reader))
                {
                    _readers[path] = reader = new PEReader(File.OpenRead(path));
                }

                return reader;
            }
        }
    }

    internal class AssemblyResolutionException : Exception
    {
        public AssemblyResolutionException(string message) : base(message)
        {
        }
    }
}
