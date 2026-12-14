#include "debugger_rejit_preprocessor.h"

#include "debugger_constants.h"
#include "debugger_method_rewriter.h"
#include "debugger_rejit_handler_module_method.h"
#include "logger.h"
#include "debugger_probes_tracker.h"

#include <algorithm>

namespace debugger
{

// DebuggerRejitPreprocessor

DebuggerRejitPreprocessor::DebuggerRejitPreprocessor(CorProfiler* corProfiler,
                                                     std::shared_ptr<RejitHandler> rejit_handler) :
    RejitPreprocessor(corProfiler, rejit_handler, RejitterPriority::Critical)
{
}

ULONG DebuggerRejitPreprocessor::PreprocessLineProbes(
    const std::vector<ModuleIDWithLifetime>& modules, const std::vector<std::shared_ptr<LineProbeDefinition>>& lineProbes,
    std::vector<RejitRequest>& rejitRequests)
{
    if (m_rejit_handler->IsShutdownRequested())
    {
        return 0;
    }

    auto corProfilerInfo = m_rejit_handler->GetCorProfilerInfo();
    auto pCorAssemblyProperty = m_rejit_handler->GetCorAssemblyProperty();
    auto enable_by_ref_instrumentation = m_rejit_handler->GetEnableByRefInstrumentation();
    auto enable_calltarget_state_by_ref = m_rejit_handler->GetEnableCallTargetStateByRef();
    std::vector<RejitRequest> ngenInlinerRequests;

    for (const auto& moduleWithLifetime : modules)
    {
        auto moduleLifetime = moduleWithLifetime.TryAcquire();
        if (!moduleLifetime.has_value())
        {
            continue;
        }

        const auto module = moduleWithLifetime.id;
        const ModuleInfo& moduleInfo = GetModuleInfo(corProfilerInfo, module);
        if (!moduleInfo.IsValid())
        {
            continue;
        }

        std::vector<MethodIdentifier> moduleRejitRequests;
        Logger::Debug("Requesting Rejit for Module: ", moduleInfo.assembly.name);

        ComPtr<IUnknown> metadataInterfaces;
        ComPtr<IMetaDataImport2> metadataImport;
        ComPtr<IMetaDataEmit2> metadataEmit;
        ComPtr<IMetaDataAssemblyImport> assemblyImport;
        ComPtr<IMetaDataAssemblyEmit> assemblyEmit;
        std::unique_ptr<AssemblyMetadata> assemblyMetadata = nullptr;

        Logger::Debug("  Loading Assembly Metadata...");
        auto hr = corProfilerInfo->GetModuleMetaData(moduleInfo.id, ofRead | ofWrite, IID_IMetaDataImport2,
                                                     metadataInterfaces.GetAddressOf());
        if (hr != S_OK)
        {
            Logger::Warn("CallTarget_RequestRejitForModule failed to get metadata interface for ", moduleInfo.id, " ",
                         moduleInfo.assembly.name);
            break;
        }

        metadataImport = metadataInterfaces.As<IMetaDataImport2>(IID_IMetaDataImport);
        metadataEmit = metadataInterfaces.As<IMetaDataEmit2>(IID_IMetaDataEmit);
        assemblyImport = metadataInterfaces.As<IMetaDataAssemblyImport>(IID_IMetaDataAssemblyImport);
        assemblyEmit = metadataInterfaces.As<IMetaDataAssemblyEmit>(IID_IMetaDataAssemblyEmit);
        assemblyMetadata = std::make_unique<AssemblyMetadata>(GetAssemblyImportMetadata(assemblyImport));
        Logger::Debug("  Assembly Metadata loaded for: ", assemblyMetadata->name, "(", assemblyMetadata->version.str(),
                      ").");

        WCHAR moduleName[MAX_PACKAGE_NAME];
        ULONG nSize;
        GUID analyzingModuleMvid;
        hr = metadataImport->GetScopeProps(moduleName, MAX_PACKAGE_NAME, &nSize, &analyzingModuleMvid);

        if (FAILED(hr))
        {
            // TODO Log
            continue;
        }

        for (const auto& lineProbe : lineProbes)
        {
            if (lineProbe->mvid != analyzingModuleMvid)
            {
                continue;
            }

            const auto methodDef = lineProbe->methodId;

            const auto caller = GetFunctionInfo(metadataImport, methodDef);
            if (!caller.IsValid())
            {
                Logger::Warn("    * Skipping ", shared::TokenStr(&methodDef), ": the methoddef is not valid!");
                continue;
            }

            // We create a new function info into the heap from the caller functionInfo in the stack, to
            // be used later in the ReJIT process
            auto functionInfo = FunctionInfo(caller);
            auto hr = functionInfo.method_signature.TryParse();
            if (FAILED(hr))
            {
                Logger::Warn("    * Skipping ", functionInfo.method_signature.str(), ": the method signature cannot be parsed.");
                continue;
            }

            auto moduleHandler = GetOrAddModule(moduleInfo.id);
            if (moduleHandler == nullptr)
            {
                Logger::Warn("Module handler is null, this only happens if the RejitHandler has been shutdown.");
                break;
            }
            const auto metadataCreated = moduleHandler->CreateModuleMetadataIfNotExists([&]() {
                Logger::Debug("Creating ModuleMetadata...");

                return std::make_unique<ModuleMetadata>(metadataImport, metadataEmit, assemblyImport, assemblyEmit,
                                                        moduleInfo.assembly.name, moduleInfo.assembly.app_domain_id,
                                                        pCorAssemblyProperty, enable_by_ref_instrumentation,
                                                        enable_calltarget_state_by_ref);
            });

            if (metadataCreated)
            {
                Logger::Debug("ReJIT handler stored metadata for ", moduleInfo.id, " ", moduleInfo.assembly.name,
                             " AppDomain ", moduleInfo.assembly.app_domain_id, " ",
                             moduleInfo.assembly.app_domain_name);
            }

            RejitHandlerModuleMethodCreatorFunc creator =
                [=, functionInfo = functionInfo](const mdMethodDef method, RejitHandlerModule* moduleInScope) {
                    return CreateMethod(method, moduleInScope, functionInfo);
                };

            RejitHandlerModuleMethodUpdaterFunc updater = [=, request = lineProbe](RejitHandlerModuleMethod* method) {
                UpdateMethodInternal(method, request);
            };

            moduleHandler->CreateMethodIfNotExists(methodDef, creator, updater);

            moduleRejitRequests.emplace_back(MethodIdentifier(moduleInfo.id, methodDef));
        }

        rejitRequests.reserve(rejitRequests.size() + moduleRejitRequests.size());
        for (const auto& request : moduleRejitRequests)
        {
            rejitRequests.emplace_back(moduleWithLifetime, request.methodToken);
        }

        if (!moduleRejitRequests.empty())
        {
            GetNGenInlinerRejitRequestsForNewMethods(module, ngenInlinerRequests);
        }
    }

    const auto rejitCount = (ULONG) rejitRequests.size();
    rejitRequests.insert(rejitRequests.end(), ngenInlinerRequests.begin(), ngenInlinerRequests.end());

    return rejitCount;
}

void DebuggerRejitPreprocessor::EnqueuePreprocessLineProbes(
    const std::vector<ModuleID>& modulesVector, const std::vector<std::shared_ptr<LineProbeDefinition>>& lineProbes,
    std::shared_ptr<std::promise<std::vector<RejitRequest>>> promise)
{
    EnqueuePreprocessLineProbes(m_rejit_handler->GetModulesWithLifetime(modulesVector), lineProbes, promise);
}

void DebuggerRejitPreprocessor::EnqueuePreprocessLineProbes(
    const std::vector<ModuleIDWithLifetime>& modules, const std::vector<std::shared_ptr<LineProbeDefinition>>& lineProbes,
    std::shared_ptr<std::promise<std::vector<RejitRequest>>> promise)
{
    std::vector<RejitRequest> rejitRequests;

    if (m_rejit_handler->IsShutdownRequested())
    {
        if (promise != nullptr)
        {
            promise->set_value(rejitRequests);
        }

        return;
    }

    if (modules.empty() || lineProbes.empty())
    {
        if (promise != nullptr)
        {
            promise->set_value(rejitRequests);
        }

        return;
    }

    Logger::Debug("RejitHandler::EnqueuePreprocessRejitRequests");

    std::function<void()> action = [=, capturedModules = modules, definitions = lineProbes,
                                    localRejitRequests = rejitRequests, localPromise = promise]() mutable {
        // Process modules for rejit
        const auto rejitCount = PreprocessLineProbes(capturedModules, definitions, localRejitRequests);

        // Resolve promise
        if (localPromise != nullptr)
        {
            localPromise->set_value(localRejitRequests);
        }
    };

    std::function<void()> abandon = [localPromise = promise, rejitRequests]() {
        if (localPromise != nullptr)
        {
            localPromise->set_value(rejitRequests);
        }
    };

    // Enqueue
    m_rejit_handler->Enqueue(std::make_unique<RejitWorkItem>(std::move(action), std::move(abandon)));
}

void DebuggerRejitPreprocessor::ProcessTypesForRejit(
    std::vector<MethodIdentifier>& rejitRequests, const ModuleInfo& moduleInfo, ComPtr<IMetaDataImport2> metadataImport,
    ComPtr<IMetaDataEmit2> metadataEmit, ComPtr<IMetaDataAssemblyImport> assemblyImport,
    ComPtr<IMetaDataAssemblyEmit> assemblyEmit, const std::shared_ptr<MethodProbeDefinition>& definition,
    const MethodReference& targetMethod)
{
    const auto instrumentationTargetTypeName = definition->target_method.type.name;

    // Is full name requested?
    auto nameParts = shared::Split(instrumentationTargetTypeName, '.');

    if (nameParts.size() > 1)
    {
        mdTypeDef typeDef = mdTypeDefNil;
        if (FindTypeDefByName(instrumentationTargetTypeName, moduleInfo.assembly.name, metadataImport, typeDef))
        {
            ProcessTypeDefAndLocalFunctionsForRejit(definition, metadataImport, metadataEmit, assemblyImport,
                                                    assemblyEmit, moduleInfo, typeDef, rejitRequests);
        }

        return;
    }

    // We received a single identifier as the class name. Find every class that has this name, while searching through
    // all namespaces, and also taking into account the possibility that it's a nested class.
    const auto asAnyNamespace = shared::ToString(WStr(".") + instrumentationTargetTypeName);
    const auto asNestedType = shared::ToString(WStr("+") + instrumentationTargetTypeName);

    // Enumerate the types of the module
    auto typeDefEnum = EnumTypeDefs(metadataImport);
    auto typeDefIterator = typeDefEnum.begin();
    for (; typeDefIterator != typeDefEnum.end(); typeDefIterator = ++typeDefIterator)
    {
        auto typeDef = *typeDefIterator;
        const auto typeInfo = GetTypeInfo(metadataImport, typeDef);

        if (typeInfo.name == instrumentationTargetTypeName ||
            EndsWith(shared::ToString(typeInfo.name), asAnyNamespace) ||
            EndsWith(shared::ToString(typeInfo.name), asNestedType))
        {
            // Now that we found the type, look for the methods within that type we want to instrument
            ProcessTypeDefAndLocalFunctionsForRejit(definition, metadataImport, metadataEmit, assemblyImport,
                                                    assemblyEmit, moduleInfo, typeDef, rejitRequests);
        }
    }
}

void DebuggerRejitPreprocessor::ProcessTypeDefAndLocalFunctionsForRejit(
    const std::shared_ptr<MethodProbeDefinition>& definition, ComPtr<IMetaDataImport2>& metadataImport,
    ComPtr<IMetaDataEmit2>& metadataEmit, ComPtr<IMetaDataAssemblyImport>& assemblyImport,
    ComPtr<IMetaDataAssemblyEmit>& assemblyEmit, const ModuleInfo& moduleInfo, mdTypeDef typeDef,
    std::vector<MethodIdentifier>& rejitRequests)
{
    const auto rejitRequestsBefore = rejitRequests.size();
    RejitPreprocessor::ProcessTypeDefForRejit(definition, metadataImport, metadataEmit, assemblyImport, assemblyEmit,
                                              moduleInfo, typeDef, rejitRequests);

    // Symbol Database exposes C# local functions as methods of their type, under their source name
    // (e.g. Program.GetProduct). They are only looked up when no method of the type matched the probe, so a method
    // with that name takes precedence (and probes on regular methods, e.g. Exception Replay ones, pay nothing more).
    const auto& localFunctionName = definition->target_method.method_name;
    if (rejitRequests.size() != rejitRequestsBefore || !IsLocalFunctionSourceName(localFunctionName))
    {
        return;
    }

    // Local functions that capture nothing, only `this`, or only locals that no lambda captures are emitted on the
    // type itself
    ProcessLocalFunctionsOfType(definition, metadataImport, metadataEmit, assemblyImport, assemblyEmit, moduleInfo,
                                typeDef, rejitRequests);

    // Local functions that share captured locals with a lambda are emitted on a compiler-generated closure class
    // (e.g. "<>c__DisplayClass0_0") nested in the type. Compiler-generated type names always start with '<'.
    for (auto nestedTypeDef : EnumTypeDefs(metadataImport))
    {
        mdTypeDef enclosingTypeDef = mdTypeDefNil;
        if (metadataImport->GetNestedClassProps(nestedTypeDef, &enclosingTypeDef) != S_OK ||
            enclosingTypeDef != typeDef)
        {
            continue;
        }

        WCHAR typeName[kNameMaxSize]{};
        ULONG typeNameLength = 0;
        DWORD typeFlags = 0;
        mdToken typeExtends = mdTokenNil;
        if (FAILED(metadataImport->GetTypeDefProps(nestedTypeDef, typeName, kNameMaxSize, &typeNameLength, &typeFlags,
                                                   &typeExtends)) ||
            typeName[0] != WStr('<'))
        {
            continue;
        }

        ProcessLocalFunctionsOfType(definition, metadataImport, metadataEmit, assemblyImport, assemblyEmit,
                                    moduleInfo, nestedTypeDef, rejitRequests);
    }
}

void DebuggerRejitPreprocessor::ProcessLocalFunctionsOfType(const std::shared_ptr<MethodProbeDefinition>& definition,
                                                            ComPtr<IMetaDataImport2>& metadataImport,
                                                            ComPtr<IMetaDataEmit2>& metadataEmit,
                                                            ComPtr<IMetaDataAssemblyImport>& assemblyImport,
                                                            ComPtr<IMetaDataAssemblyEmit>& assemblyEmit,
                                                            const ModuleInfo& moduleInfo, mdTypeDef ownerTypeDef,
                                                            std::vector<MethodIdentifier>& rejitRequests)
{
    const auto& localFunctionName = definition->target_method.method_name;
    std::vector<shared::WSTRING> localFunctionMethodNames;
    auto enumMethods = trace::Enumerator<mdMethodDef>(
        [&metadataImport, ownerTypeDef](HCORENUM* ptr, mdMethodDef arr[], ULONG max, ULONG* cnt) -> HRESULT {
            return metadataImport->EnumMethods(ptr, ownerTypeDef, arr, max, cnt);
        },
        [&metadataImport](HCORENUM ptr) -> void { metadataImport->CloseEnum(ptr); });

    for (auto methodDef : enumMethods)
    {
        WCHAR methodName[kNameMaxSize]{};
        ULONG methodNameLength = 0;
        mdTypeDef methodTypeDef = mdTypeDefNil;
        DWORD methodAttributes = 0;
        PCCOR_SIGNATURE methodSignature = nullptr;
        ULONG methodSignatureLength = 0;
        ULONG methodRva = 0;
        DWORD methodImplFlags = 0;
        if (FAILED(metadataImport->GetMethodProps(methodDef, &methodTypeDef, methodName, kNameMaxSize,
                                                  &methodNameLength, &methodAttributes, &methodSignature,
                                                  &methodSignatureLength, &methodRva, &methodImplFlags)) ||
            methodName[0] != WStr('<'))
        {
            continue;
        }

        // ProcessTypeDefForRejit enumerates every method with that name, so overloads must not add it twice
        shared::WSTRING metadataName(methodName);
        if (IsLocalFunctionNamed(metadataName, localFunctionName) &&
            std::find(localFunctionMethodNames.begin(), localFunctionMethodNames.end(), metadataName) ==
                localFunctionMethodNames.end())
        {
            localFunctionMethodNames.push_back(std::move(metadataName));
        }
    }

    // Enqueue through the regular path, which keeps the probe definition (and its source name) as is
    for (const auto& localFunctionMethodName : localFunctionMethodNames)
    {
        Logger::Debug("    * Method probe target ", definition->target_method.type.name, ".", localFunctionName,
                      " is the name of local function ", localFunctionMethodName);
        RejitPreprocessor::ProcessTypeDefForRejit(definition, metadataImport, metadataEmit, assemblyImport,
                                                  assemblyEmit, moduleInfo, ownerTypeDef, rejitRequests,
                                                  &localFunctionMethodName);
    }
}

bool DebuggerRejitPreprocessor::IsLocalFunctionSourceName(const shared::WSTRING& name)
{
    return !name.empty() && name != tracemethodintegration_wildcardmethodname &&
           name.find_first_of(WStr("<>|")) == shared::WSTRING::npos;
}

bool DebuggerRejitPreprocessor::IsLocalFunctionNamed(const shared::WSTRING& methodName,
                                                     const shared::WSTRING& localFunctionName)
{
    // Roslyn emits a local function as "<{containing member}>g__{local function name}|{unique id}",
    // e.g. "<<Main>$>g__GetProduct|0_0" for a local function declared in top-level statements.
    // Keep in sync with SymbolExtractor.TryGetLocalFunctionName, which produces the names probes use.
    static const shared::WSTRING localFunctionMarker = WStr(">g__");
    if (!IsLocalFunctionSourceName(localFunctionName) || methodName.empty() || methodName[0] != WStr('<'))
    {
        return false;
    }

    const auto idSeparator = methodName.rfind(WStr('|'));
    const auto markerAndNameLength = localFunctionMarker.size() + localFunctionName.size();
    // The containing member name between '<' and the marker must not be empty
    if (idSeparator == shared::WSTRING::npos || idSeparator < markerAndNameLength + 2)
    {
        return false;
    }

    const auto markerStart = idSeparator - markerAndNameLength;
    return methodName.compare(markerStart, localFunctionMarker.size(), localFunctionMarker) == 0 &&
           methodName.compare(markerStart + localFunctionMarker.size(), localFunctionName.size(),
                              localFunctionName) == 0;
}

shared::WSTRING DebuggerRejitPreprocessor::GetSymbolDatabaseTypeName(const TypeInfo& type)
{
    // Bounded, as malformed metadata can nest types in a cycle
    auto name = type.name;
    auto depth = 0;
    for (const auto* enclosingType = type.parent_type.get(); enclosingType != nullptr && depth < kMaxEnclosingTypes;
         enclosingType = enclosingType->parent_type.get(), depth++)
    {
        name = enclosingType->name + WStr("+") + name;
    }

    return name;
}

bool DebuggerRejitPreprocessor::IsLocalFunctionSignatureMatch(const std::vector<shared::WSTRING>& parameterTypes,
                                                              const std::vector<shared::WSTRING>& expectedTypes,
                                                              const shared::WSTRING& thisTypeName,
                                                              bool isClosureClassMethod)
{
    // Roslyn passes the locals a local function captures (and no lambda does) as trailing by-ref parameters of a
    // compiler-generated struct (e.g. "<>c__DisplayClass0_0&"). They are not part of the signature the user sees.
    auto userParameterCount = parameterTypes.size();
    while (userParameterCount > 0)
    {
        // e.g. "Samples.Handlers+<>c__DisplayClass0_0&", or "Samples.Handlers+<>c__DisplayClass0_0`1[System.Int32]&"
        const auto& parameterType = parameterTypes[userParameterCount - 1];
        if (parameterType.empty() || parameterType.back() != WStr('&'))
        {
            break;
        }

        const auto separator = parameterType.find_last_of(WStr(".+"), parameterType.find(WStr('[')));
        const auto simpleNameIndex = separator == shared::WSTRING::npos ? 0 : separator + 1;
        if (parameterType[simpleNameIndex] != WStr('<'))
        {
            break;
        }

        userParameterCount--;
    }

    // An instance local function shows `this` as its declaring type, except when it is an instance method of a closure
    // class that does not capture the user's `this`
    const auto mayShowThis = !thisTypeName.empty() && !expectedTypes.empty() &&
                             (expectedTypes[0] == thisTypeName || expectedTypes[0] == WStr("_"));
    const size_t minThisOffset = !thisTypeName.empty() && !isClosureClassMethod ? 1 : 0;
    const size_t maxThisOffset = mayShowThis ? 1 : 0;
    for (size_t thisOffset = minThisOffset; thisOffset <= maxThisOffset; thisOffset++)
    {
        if (expectedTypes.size() - thisOffset != userParameterCount)
        {
            continue;
        }

        auto isMatch = true;
        for (size_t i = 0; i < userParameterCount; i++)
        {
            const auto& expectedType = expectedTypes[i + thisOffset];
            if (parameterTypes[i] != expectedType && expectedType != WStr("_"))
            {
                isMatch = false;
                break;
            }
        }

        if (isMatch)
        {
            return true;
        }
    }

    return false;
}

const MethodReference&
DebuggerRejitPreprocessor::GetTargetMethod(const std::shared_ptr<MethodProbeDefinition>& methodProbe)
{
    return methodProbe->target_method;
}

const bool DebuggerRejitPreprocessor::GetIsDerived(const std::shared_ptr<MethodProbeDefinition>& methodProbe)
{
    return false; // TODO
}

const bool DebuggerRejitPreprocessor::GetIsInterface(const std::shared_ptr<MethodProbeDefinition>& methodProbe)
{
    return false; // TODO
}

const bool
DebuggerRejitPreprocessor::GetIsExactSignatureMatch(const std::shared_ptr<MethodProbeDefinition>& methodProbe)
{
    return methodProbe->is_exact_signature_match;
}

const bool DebuggerRejitPreprocessor::GetIsEnabled(const std::shared_ptr<MethodProbeDefinition>& definition)
{
    return true;
}
const bool DebuggerRejitPreprocessor::SupportsSelectiveEnablement()
{
    return false;
}

bool DebuggerRejitPreprocessor::CheckExactSignatureMatch(ComPtr<IMetaDataImport2>& metadataImport,
    const FunctionInfo& functionInfo, const MethodReference& targetMethod)
{
    if (IsLocalFunctionNamed(functionInfo.name, targetMethod.method_name))
    {
        // The probe signature is the one Symbol Database shows for the local function, not the compiled one
        std::vector<shared::WSTRING> parameterTypes;
        for (const auto& argument : functionInfo.method_signature.GetMethodArguments())
        {
            parameterTypes.push_back(argument.GetTypeTokName(metadataImport));
        }

        // A local function emitted on a closure class is declared in the type the closure class is nested in
        const auto& methodType = functionInfo.type;
        const auto isClosureClassMethod =
            !methodType.name.empty() && methodType.name[0] == WStr('<') && methodType.parent_type != nullptr;
        const auto isInstanceMethod = functionInfo.method_signature.CallingConvention() & IMAGE_CEE_CS_CALLCONV_HASTHIS;
        const auto& declaringType = isClosureClassMethod ? *methodType.parent_type : methodType;
        const auto thisTypeName = isInstanceMethod ? GetSymbolDatabaseTypeName(declaringType) : shared::WSTRING();
        if (!IsLocalFunctionSignatureMatch(parameterTypes, targetMethod.signature_types, thisTypeName,
                                           isClosureClassMethod))
        {
            Logger::Debug("    * Skipping ", functionInfo.type.name, ".", functionInfo.name,
                          ": the local function doesn't have the right arguments.");
            return false;
        }

        return true;
    }

    const auto numOfArgs = functionInfo.method_signature.NumberOfArguments();
    const auto isStatic = !(functionInfo.method_signature.CallingConvention() & IMAGE_CEE_CS_CALLCONV_HASTHIS);
    const auto thisArg = isStatic ? 0 : 1;
    const auto numOfArgsTargetMethod = targetMethod.signature_types.size();

    // Compare if the current mdMethodDef contains the same number of arguments as the
    // instrumentation target
    if (numOfArgs != numOfArgsTargetMethod - thisArg)
    {
        Logger::Debug("    * Skipping ", functionInfo.type.name, ".", functionInfo.name,
                      ": the methoddef doesn't have the right number of arguments (", numOfArgs, " arguments).");
        return false;
    }

    // Compare each mdMethodDef argument type to the instrumentation target
    bool argumentsMismatch = false;
    const auto& methodArguments = functionInfo.method_signature.GetMethodArguments();

    Logger::Debug("    * Comparing signature for method: ", functionInfo.type.name, ".", functionInfo.name);
    for (unsigned int i = 0; i < numOfArgs && (i + thisArg) < numOfArgsTargetMethod; i++)
    {
        const auto argumentTypeName = methodArguments[i].GetTypeTokName(metadataImport);
        const auto integrationArgumentTypeName = targetMethod.signature_types[i + thisArg];
        Logger::Debug("        -> ", argumentTypeName, " = ", integrationArgumentTypeName);
        if (argumentTypeName != integrationArgumentTypeName && integrationArgumentTypeName != WStr("_"))
        {
            argumentsMismatch = true;
            break;
        }
    }
    if (argumentsMismatch)
    {
        Logger::Debug("    * Skipping ", targetMethod.method_name,
                      ": the methoddef doesn't have the right type of arguments.");
        return false;
    }

    return true;
}


const std::unique_ptr<RejitHandlerModuleMethod>
DebuggerRejitPreprocessor::CreateMethod(const mdMethodDef methodDef, RejitHandlerModule* module,
                                        const FunctionInfo& functionInfo,
                                        const std::shared_ptr<MethodProbeDefinition>& methodProbe)
{
    auto faultTolerantRewriter = std::make_unique<fault_tolerant::FaultTolerantRewriter>(m_corProfiler, std::make_unique<DebuggerMethodRewriter>(m_corProfiler), m_rejit_handler);
    return std::make_unique<DebuggerRejitHandlerModuleMethod>(methodDef, module, functionInfo, std::move(faultTolerantRewriter));
}

const std::unique_ptr<RejitHandlerModuleMethod>
DebuggerRejitPreprocessor::CreateMethod(const mdMethodDef methodDef, RejitHandlerModule* module,
                                        const FunctionInfo& functionInfo) const
{
    auto faultTolerantRewriter = std::make_unique<fault_tolerant::FaultTolerantRewriter>(m_corProfiler, std::make_unique<DebuggerMethodRewriter>(m_corProfiler), m_rejit_handler);
    return std::make_unique<DebuggerRejitHandlerModuleMethod>(methodDef, module, functionInfo, std::move(faultTolerantRewriter));
}

void DebuggerRejitPreprocessor::UpdateMethod(RejitHandlerModuleMethod* methodHandler, const std::shared_ptr<MethodProbeDefinition>& methodProbe)
{
    UpdateMethodInternal(methodHandler, methodProbe);
}

void DebuggerRejitPreprocessor::UpdateMethodInternal(RejitHandlerModuleMethod* methodHandler, const std::shared_ptr<ProbeDefinition>& probe)
{
    const auto debuggerMethodHandler = dynamic_cast<DebuggerRejitHandlerModuleMethod*>(methodHandler);

    if (debuggerMethodHandler == nullptr)
    {
        Logger::Warn("Tried to place Debugger Probe on a method that have been instrumented already be the Tracer/Ci "
                     "instrumentation.",
                     "ProbeId: ", probe->probeId);
        ProbesMetadataTracker::Instance()->SetErrorProbeStatus(probe->probeId,
                                                               invalid_probe_method_already_instrumented);
        return;
    }

    debuggerMethodHandler->AddProbe(probe);
    ProbesMetadataTracker::Instance()->AddMethodToProbe(
        probe->probeId, debuggerMethodHandler->GetModule()->GetModuleId(), debuggerMethodHandler->GetMethodDef());

    // Only the oldest span probe on a method is applied, so report an extra one as an error.
    if (std::dynamic_pointer_cast<SpanProbeOnMethodDefinition>(probe) != nullptr)
    {
        const auto appliedSpanProbe = debuggerMethodHandler->GetAppliedSpanProbe();
        if (appliedSpanProbe != nullptr && appliedSpanProbe->probeId != probe->probeId)
        {
            Logger::Info("Span probe ", probe->probeId, " is not applied: span probe ", appliedSpanProbe->probeId,
                         " is already on methodDef: ", debuggerMethodHandler->GetMethodDef());
            ProbesMetadataTracker::Instance()->SetErrorProbeStatus(probe->probeId, span_probe_already_on_method);
        }
    }
}

void DebuggerRejitPreprocessor::EnqueueNewMethod(const std::shared_ptr<MethodProbeDefinition>& definition,
                                                 ComPtr<IMetaDataImport2>& metadataImport,
                                                 ComPtr<IMetaDataEmit2>& metadataEmit, const ModuleInfo& moduleInfo,
                                                 mdTypeDef typeDef, std::vector<MethodIdentifier>& rejitRequests,
                                                 unsigned methodDef, const FunctionInfo& functionInfo,
                                                 RejitHandlerModule* moduleHandler)
{
    auto [hr, newMethodDef, newFunctionInfo] = 
        PickMethodToRejit(metadataImport, metadataEmit, typeDef, methodDef, functionInfo);
    if (hr != S_OK)
    {
        return;
    }

    RejitPreprocessor::EnqueueNewMethod(definition, metadataImport, metadataEmit, moduleInfo, typeDef, rejitRequests, newMethodDef, newFunctionInfo, moduleHandler);

    Logger::Debug("    * Enqueue for ReJIT [ModuleId=", moduleInfo.id, ", MethodDef=", shared::TokenStr(&methodDef),
                     ", AppDomainId=", moduleHandler->GetModuleMetadata()->app_domain_id,
                     ", Assembly=", moduleHandler->GetModuleMetadata()->assemblyName, ", Type=", newFunctionInfo.type.name,
                     ", Method=", newFunctionInfo.name, "(", newFunctionInfo.method_signature.NumberOfArguments(), " params), Signature=", newFunctionInfo.signature.str(), "]");
}

HRESULT DebuggerRejitPreprocessor::GetMoveNextMethodFromKickOffMethod(const ComPtr<IMetaDataImport2>& metadataImport, mdTypeDef typeDef, mdMethodDef methodDef, 
                                                                      const FunctionInfo& function, mdMethodDef& moveNextMethod, mdTypeDef& nestedAsyncClassOrStruct) 
{
    // TODO: We might consider rewriting this code using CustomAttributeParser [AsyncStateMachine(typeof(<X>d__1))]

    moveNextMethod = mdMethodDefNil;
    nestedAsyncClassOrStruct = mdTypeDefNil;
    bool hasAsyncAttribute;
    auto hr = HasAsyncStateMachineAttribute(metadataImport, methodDef, hasAsyncAttribute);
    IfFailRet(hr);

    if (!hasAsyncAttribute)
    {
        return hr;
    }

    const auto generatedTypeName = ToWSTRING("<") + function.name + ToWSTRING(">");
    const auto typeDefEnum = EnumTypeDefs(metadataImport);
    auto typeDefIterator = typeDefEnum.begin();
    for (; typeDefIterator != typeDefEnum.end(); typeDefIterator = ++typeDefIterator)
    {
        nestedAsyncClassOrStruct = *typeDefIterator;
        const auto typeInfo = GetTypeInfo(metadataImport, nestedAsyncClassOrStruct);

        // search for a state machine compiler generated type
        if (!StartsWith(shared::ToString(typeInfo.name), ToString(generatedTypeName)))
        {
            // not a compiler generated type
            continue;
        }

        // check if it is a nested type and the parent is our type
        mdTypeDef parentType;
        if (metadataImport->GetNestedClassProps(nestedAsyncClassOrStruct, &parentType) != S_OK || parentType != typeDef)
        {
            // not a nested type or it is nested but the parent type is different from what we are looking for
            continue;
        }

        bool isImplementStateMAchineInterface;
        // check if the nested type implement the IAsyncStateMachine interface
        hr = DebuggerMethodRewriter::IsTypeImplementIAsyncStateMachine(metadataImport, nestedAsyncClassOrStruct, isImplementStateMAchineInterface);
        if (FAILED(hr))
        {
            Logger::Error("DebuggerRejitPreprocessor::GetMoveNextMethodFromKickOffMethod: failed in call to DebuggerMethodRewriter::IsTypeImplementIAsyncStateMachine");
            return  hr;
        }

        if (isImplementStateMAchineInterface)
        {
            // only one method called "MoveNext" exists in the state machine so no need to include the signature
            const COR_SIGNATURE* moveNextSig{};
            hr = metadataImport->FindMethod(nestedAsyncClassOrStruct, WStr("MoveNext"), moveNextSig,
                                            0, &moveNextMethod);
            if (FAILED(hr))
            {
                Logger::Error("DebuggerRejitPreprocessor::GetMoveNextMethodFromKickOffMethod: failed to call metadataImport->FindMethod for MoveNext method");
                return  hr;
            }
        }

        if (moveNextMethod != mdMethodDefNil)
        {
            // we found the correct nested type and MoveNext method
            break;
        }
    }
    return S_OK;
}

std::tuple<HRESULT, mdMethodDef, FunctionInfo> DebuggerRejitPreprocessor::TransformKickOffToMoveNext(
                                                    const ComPtr<IMetaDataImport2>& metadataImport, const ComPtr<IMetaDataEmit2>& metadataEmit,
                                                    mdMethodDef moveNextMethod, mdTypeDef nestedAsyncClassOrStruct)
{
    // save the MoveNext method and create a function info for it
    auto caller = GetFunctionInfo(metadataImport, moveNextMethod);
    if (!caller.IsValid())
    {
        Logger::Error("DebuggerRejitPreprocessor::TransformKickOffToMoveNext: The MethodDef: ",
                      shared::TokenStr(&moveNextMethod), " is not valid!");
        return {E_FAIL, mdMethodDefNil, FunctionInfo()};
    }

    const auto hr = caller.method_signature.TryParse();
    if (FAILED(hr))
    {
        Logger::Error(
                    "    * DebuggerRejitPreprocessor::TransformKickOffToMoveNext: [MethodDef=", shared::TokenStr(&moveNextMethod),
                    ", Type=", caller.type.name, ", Method=", caller.name, "]", ": could not parse method signature.");
        Logger::Debug("    Method signature is: ", caller.method_signature.str());
        return {hr, mdMethodDefNil, FunctionInfo()};
    }

    return {S_OK, moveNextMethod, FunctionInfo(caller)};
}

/**
 * \brief In certain cases, the method that we have in our hand (methodDef, typeDef and functionInfo) is not what we need to instrument,
 * e.g. in async method we have the kickoff method but we need to instrument the MoveNext method,
 * In the future, this may be applicable to other cases (e.g. if the user is trying to instrument an abstract method,
 * we should actually instrument the methods that override and implement it, etc etc).
 */
std::tuple<HRESULT, mdMethodDef, FunctionInfo> DebuggerRejitPreprocessor::PickMethodToRejit(const ComPtr<IMetaDataImport2>& metadataImport,
                                                                                            const ComPtr<IMetaDataEmit2>& metadataEmit,
                                                                                            mdTypeDef typeDef, mdMethodDef methodDef,
                                                                                            const FunctionInfo& functionInfo) const
{
    mdMethodDef moveNextMethod;
    mdTypeDef nestedAsyncClassOrStruct;
    HRESULT hr = GetMoveNextMethodFromKickOffMethod(metadataImport, typeDef, methodDef, functionInfo, moveNextMethod, nestedAsyncClassOrStruct);
    if (FAILED(hr))
    {
        Logger::Error("DebuggerRejitPreprocessor::TransformMethodToRejit: GetMoveNextMethodFromKickOffMethod method failed");
        return {hr, mdMethodDefNil, FunctionInfo()};
    }

    if (moveNextMethod == mdMethodDefNil)
    {
        Logger::Debug("DebuggerRejitPreprocessor::TransformMethodToRejit: MoveNextMethod didn't found. Assuming it's a non-async method");
        return {S_OK, methodDef, functionInfo};
    }

    return TransformKickOffToMoveNext(metadataImport, metadataEmit, moveNextMethod, nestedAsyncClassOrStruct);
}

bool DebuggerRejitPreprocessor::ShouldSkipModule(const ModuleInfo& moduleInfo, const std::shared_ptr<MethodProbeDefinition>& methodProbe)
{
    return false;
}

} // namespace debugger