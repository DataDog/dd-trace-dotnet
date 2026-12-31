#include "dataflow.h"
#include "iast_util.h"
#include "module_info.h"
#include "method_info.h"
#include "method_analyzers.h"
#include "dataflow_aspects.h"
#include "dataflow_il_rewriter.h"
#include "aspect_filter_factory.h"
#include "../cor_profiler.h"
#include "../function_control_wrapper.h"
#include <fstream>
#include <chrono>
#include "../../../../shared/src/native-src/com_ptr.h"
#include "../environment_variables_util.h"

using namespace std::chrono;

namespace iast
{
static std::vector<WSTRING> _domainIncludeFilters = {
};
static std::vector<WSTRING> _domainExcludeFilters = {
    WStr("DD*"), 
    WStr("DataDog*"),
};
static std::vector<WSTRING> _assemblyIncludeFilters = {
};
static std::vector<WSTRING> _assemblyExcludeFilters = {
    WStr("System*"),
    WStr("Datadog.*"),
    WStr("Kudu*"),
    WStr("Microsoft*"),
    WStr("MSBuild"),
    WStr("dotnet"),
    WStr("netstandard"),
    WStr("AspNet.*"),
    WStr("msvcm90*"),
    WStr("Mono.*"),
    WStr("NuGet.*"),
    WStr("PCRE.*"),
    WStr("Antlr*"),
    WStr("Azure.Messaging.ServiceBus*"),
    WStr("PostSharp"),
    WStr("SMDiagnostics"),
    WStr("testhost"),
    WStr("WebGrease"),
    WStr("YamlDotNet"),
    WStr("EnvSettings*"),
    WStr("EntityFramework*"),
    WStr("linq2db*"),
    WStr("Newtonsoft.Json*"),
    WStr("log4net*"),
    WStr("Autofac*"),
    WStr("StackExchange*"),
    WStr("BundleTransformer*"),
    WStr("LibSassHost*"),
    WStr("ClearScript*"),
    WStr("NewRelic*"),
    WStr("AppDynamics*"),
    WStr("NProfiler*"),
    WStr("KTJdotnetTls*"),
    WStr("KTJUniDC*"),
    WStr("Dynatrace*"),
    WStr("oneagent*"),
    WStr("CommandLine"),
    WStr("Moq"),
    WStr("Castle.Core"),
    WStr("MiniProfiler*"),
    WStr("MySql*"),
    WStr("Serilog*"),
    WStr("ServiceStack*"),
    WStr("mscorlib"),
    WStr("Xunit.*"),
    WStr("xunit.*"),
    WStr("FluentAssertions"),
    WStr("NUnit3.TestAdapter"),
    WStr("nunit.*"),
    WStr("vstest.console"),
    WStr("testhost.*"),
    WStr("Oracle.ManagedDataAccess"),
    WStr("DelegateDecompiler*"),
    WStr("FluentValidation*"),
    WStr("NHibernate*"),
    WStr("Npgsql*"),
    WStr("Grpc.Net.Client"),
    WStr("Amazon.Runtime*"),
    WStr("App.Metrics.Concurrency*"),
    WStr("AWSSDK.SimpleEmail"),
    WStr("AWSSDK.Core"),
    WStr("MailKit"),
    WStr("MimeKit"),
    WStr("FSharp.*"),
};
static std::vector<WSTRING> _methodIncludeFilters = {
    WStr("System.Web.Mvc.ControllerActionInvoker::InvokeAction*"),
    WStr("System.Web.Mvc.Async.AsyncControllerActionInvoker*"),
    WStr("System.Web.Http.Controllers.ReflectedHttpActionDescriptor::ExecuteAsync*"),
    WStr("System.Net.Http.HttpRequestMessage*"),
    WStr("System.ServiceModel.Dispatcher*"),
    WStr("MongoDB.Bson.Serialization.Serializers.StringSerializer*"),
};
static std::vector<WSTRING> _methodExcludeFilters = {
    WStr("DataDog*"),
    WStr("System.Web.Mvc*"),
    WStr("System.Web.PrefixContainer*"),
    WStr("Microsoft.ClearScript*"),
    WStr("JavaScriptEngineSwitcher*"),
    WStr("IBM.Tivoli*"),
    WStr("Dynatrace*"),
    WStr("Microsoft.AspNetCore.Razor.Tools*"),
    WStr("Microsoft.Extensions.CommandLineUtils*"),
    WStr("System.Net.Http*"),
    WStr("System.ServiceModel*"),
    WStr("System.Web.Http*"),
    WStr("MongoDB.*"),
    WStr("JetBrains*"),
    WStr("RestSharp.Extensions.StringExtensions::UrlEncode*"),
};
static std::vector<WSTRING> _methodAttributeIncludeFilters = {
    WStr("DelegateDecompiler.ComputedAttribute"),
};
static std::vector<WSTRING> _methodAttributeExcludeFilters = {
};

ModuleAspects::ModuleAspects(Dataflow* dataflow, ModuleInfo* module)
{
    this->_module = module;

    // Determine aspects which apply to this module
    for (auto const& a : dataflow->_aspects)
    {
        auto aspectReference = a->GetAspectReference(this);
        if (aspectReference)
        {
            _aspects.push_back(aspectReference);
        }
    }
}
ModuleAspects::~ModuleAspects()
{
    DEL_MAP_VALUES(_filters);
    DEL_VEC_VALUES(_aspects);
}
AspectFilter* ModuleAspects::GetFilter(DataflowAspectFilterValue filterValue)
{
    if (filterValue == DataflowAspectFilterValue::None)
    {
        return nullptr;
    }
    auto value = _filters.find(filterValue);
    if (value != _filters.end())
    {
        return value->second;
    }
    auto res = GetAspectFilter(filterValue, this);
    _filters[filterValue] = res;
    return res;
}

//--------------------

Dataflow::Dataflow(ICorProfilerInfo* profiler, std::shared_ptr<RejitHandler> rejitHandler,
                   std::vector<ModuleID> moduleIds, const RuntimeInformation& runtimeInfo) :
    Rejitter(rejitHandler, RejitterPriority::Low, false)
{
    m_runtimeType = runtimeInfo.runtime_type;
    m_runtimeVersion = VersionInfo{runtimeInfo.major_version, runtimeInfo.minor_version, runtimeInfo.build_version, 0};
    trace::Logger::Info("Dataflow::Dataflow -> Detected runtime version : ", m_runtimeVersion.ToString());

    this->_setILOnJit = trace::IsEditAndContinueEnabled();
    if (this->_setILOnJit)
    {
        trace::Logger::Info(
            "Dataflow detected Edit and Continue feature (COMPLUS_ForceEnc != 0) : Enabling SetILCode in JIT event.");
    }

    HRESULT hr = profiler->QueryInterface(__uuidof(ICorProfilerInfo3), (void**) &_profiler);
    if (FAILED(hr))
    {
        _profiler = nullptr;
        trace::Logger::Error("Dataflow::Dataflow -> Something very wrong happened, as QI on ICorProfilerInfo3 failed. "
                             "Disabling Dataflow. HRESULT : ",
                             Hex(hr));
        return;
    }

    // Modules already loaded when Dataflow is created never get another ModuleLoadFinished, so
    // remember them here and resolve them from the next ModuleLoaded. They cannot be resolved
    // now: this constructor runs on a managed thread (the RegisterIastAspects P/Invoke), outside
    // any profiler callback, where GetAssemblyInfo fails with CORPROF_E_UNSUPPORTED_CALL_SEQUENCE.
    // If no further module ever loads, they are resolved on demand from the JIT callbacks.
    _preLoadedModuleIds = std::move(moduleIds);
}

Dataflow::~Dataflow()
{
    REL(_profiler);
}

void Dataflow::LoadAspects(WCHAR** aspects, size_t aspectsLength, UINT32 enabledCategories, UINT32 platform)
{
    CSGUARD(_cs);

    if (_aspects.size() == 0)
    {
        // Init aspects
        DBG("Dataflow::LoadAspects -> Processing aspects... ", aspectsLength, " Enabled categories: ", enabledCategories, " Platform: ", platform);

        if (aspectsLength > 10)
        {
            _aspects.reserve(aspectsLength); // We know the max number of aspects we are going to have, so reserve the space to avoid vector resizes
            _aspectClasses.reserve(aspectsLength / 10); // We don't know exactly the number of aspects which are class aspects, but 1/10 is a fine approach
        }

        DataflowAspectClass* aspectClass = nullptr;
        for (size_t x = 0; x < aspectsLength; x++)
        {
            WSTRING line = aspects[x];
            if (BeginsWith(line, WStr("[AspectClass(")))
            {
                aspectClass = new DataflowAspectClass(this, line, enabledCategories);
                if (!aspectClass->IsValid())
                {
                    DEL(aspectClass);
                }
                else
                {
                    _aspectClasses.push_back(aspectClass);
                }
                continue;
            }
            if (BeginsWith(line, WStr("  [Aspect")) && aspectClass != nullptr)
            {
                auto aspect = new DataflowAspect(aspectClass, line, platform);
                if (!aspect->IsValid())
                {
                    DEL(aspect);
                }
                else
                {
                    _aspects.push_back(aspect);
                }
            }
        }

        LoadSecurityControls();

        auto moduleAspects = _moduleAspects;
        _moduleAspects.clear();
        DEL_MAP_VALUES(moduleAspects);

        trace::Logger::Info("Dataflow::LoadAspects -> read ", _aspects.size(), " aspects");
        m_rejitHandler->RegisterRejitter(this);
    }
}

void Dataflow::LoadSecurityControls()
{
    auto securityControlsConfig = shared::GetEnvironmentValue(environment::security_controls_configuration);
    if (!securityControlsConfig.empty())
    {
        DataflowAspectClass* aspectClass = nullptr;

        DBG("Dataflow::LoadSecurityControls -> Processing Security Controls Config... ", securityControlsConfig);
        auto securityControls = shared::Split(securityControlsConfig, ';');
        for (auto const& securityControlLine : securityControls)
        {
            auto securityControl = shared::Trim(securityControlLine);
            if (securityControl.size() == 0 || securityControl[0] == '#')
            {
                continue;
            }

            auto parts = shared::Split(securityControl, ':');
            if (parts.size() < 5)
            {
                trace::Logger::Warn("Dataflow::LoadSecurityControls -> Detected invalid Security Control: ",
                                    securityControl);
                continue;
            }

            int part = -1;
            SecurityControlType securityControlType = SecurityControlType::Unknown;
            if ((int) parts.size() > ++part) // Security control kind
            {
                securityControlType = ParseSecurityControlType(parts[part]);
            }
            if (securityControlType == SecurityControlType::Unknown)
            {
                trace::Logger::Warn("Dataflow::LoadSecurityControls -> Detected invalid Security Control type: ",
                                    parts[part], " in ",
                                    securityControl);
                continue;
            }

            UINT32 secureMarks = 0;
            if ((int) parts.size() > ++part) // Vulnerability type
            {
                for (auto const& vulnPart : Split(shared::ToString(parts[part]), ","))
                {
                    auto vuln = ParseVulnerabilityType(shared::ToString(vulnPart));
                    if (vuln == VulnerabilityType::None)
                    {
                        trace::Logger::Warn(
                            "Dataflow::LoadSecurityControls -> Detected invalid Security Control vulnerability type: ",
                            vulnPart, " in ",
                            securityControl);
                        continue;
                    }

                    secureMarks |= (UINT32) vuln;
                }
            }
            if (secureMarks == 0)
            {
                trace::Logger::Warn(
                    "Dataflow::LoadSecurityControls -> Detected invalid Security Control vulnerability types: ",
                    securityControl);
                continue;
            }

            auto targetAssembly = parts[++part];
            auto targetType = parts[++part];
            auto targetMethodPart = parts[++part];

            std::vector<int> parameterIndexes(5);
            if ((int) parts.size() > ++part) // Parameter indexes
            {
                for (auto const& paramPart : Split(shared::ToString(parts[part]), ","))
                {
                    int param = -1;
                    if (!TryParseInt(paramPart, &param))
                    {
                        trace::Logger::Warn(
                            "Dataflow::LoadSecurityControls -> Detected invalid Security Control parameter index: ",
                            paramPart, " in ",
                            securityControl);
                        continue;
                    }
                    parameterIndexes.push_back(param);
                }
            }

            if (parameterIndexes.empty())
            {
                parameterIndexes.push_back(0);
            }

            WSTRING targetMethod, targetParams;
            SplitType(targetMethodPart, nullptr, nullptr, &targetMethod, &targetParams);

            if (aspectClass == nullptr)
            {
                aspectClass = new SecurityControlAspectClass(this);
                _aspectClasses.push_back(aspectClass);
                DBG("Dataflow::LoadSecurityControls -> Created AspectClass");
            }

            auto aspect = new SecurityControlAspect(aspectClass, secureMarks, securityControlType, targetAssembly,
                                                    targetType, targetMethod, targetParams, parameterIndexes);

            if (Logger::IsDebugEnabled())
            {
                auto params = iast::Join(parameterIndexes, ",");
                Logger::Debug("Dataflow::LoadSecurityControls -> Created Aspect: ", (int) securityControlType,
                              "  ", targetAssembly, " | ", targetType, " :: ", targetMethod, "  ", targetParams,
                              " [", params, "]");
            }

            _aspects.push_back(aspect);
        }

        DBG("Dataflow::LoadSecurityControls -> Exit");
    }
}


HRESULT Dataflow::AppDomainShutdown(AppDomainID appDomainId)
{
    CSGUARD(_cs);
    auto it = _appDomains.find(appDomainId);
    if (it != _appDomains.end())
    {
        // The entry is null when resolution failed and the failure was cached; don't dereference it.
        if (it->second != nullptr)
        {
            DBG("Dataflow::AppDomainShutdown -> AppDomainId = ", Hex((ULONG) appDomainId), " [ ", it->second->Name,
                " ] ");
        }
        else
        {
            DBG("Dataflow::AppDomainShutdown -> AppDomainId = ", Hex((ULONG) appDomainId), " (Not resolved)");
        }
        DEL(it->second);
        _appDomains.erase(appDomainId);
        return S_OK;
    }
    return S_FALSE;
}

HRESULT Dataflow::ModuleLoaded(const trace::ModuleIDWithLifetime& module, ModuleInfo** pModuleInfo)
{
    auto moduleLifetime = module.TryAcquire();
    if (!moduleLifetime.has_value())
    {
        return S_FALSE;
    }

    const auto moduleId = module.id;
    CSGUARD(_cs);
    // Resolve the modules that were already loaded when Dataflow was created. This is the first
    // safe opportunity to do so: we are inside ModuleLoadFinished, the profiler-callback context
    // the profiling API requires for these calls.
    if (_preLoadedModuleIds.size() > 0)
    {
        for (auto const& id : _preLoadedModuleIds)
        {
            GetModuleInfo(id);
        }
        _preLoadedModuleIds.clear();
    }

    GetModuleInfo(moduleId);
    return S_OK;
}

HRESULT Dataflow::ModuleUnloaded(ModuleID moduleId)
{
    CSGUARD(_cs);
    {
        auto it = _moduleAspects.find(moduleId);
        if (it != _moduleAspects.end())
        {
            auto moduleAspects = it->second;
            DEL(moduleAspects);
        }
        _moduleAspects.erase(moduleId);
    }
    {
        auto it = _modules.find(moduleId);
        if (it != _modules.end())
        {
            // The entry is null when resolution failed and the failure was cached; don't dereference it.
            if (it->second != nullptr)
            {
                DBG("Dataflow::ModuleUnloaded -> ModuleID = ", Hex((ULONG) moduleId), " [ ",
                    it->second->_appDomain.Name, " ] ", it->second->_name);
            }
            else
            {
                DBG("Dataflow::ModuleUnloaded -> ModuleID = ", Hex((ULONG) moduleId), " (Not resolved)");
            }
            DEL(it->second);
        }
        else
        {
            DBG("Dataflow::ModuleUnloaded -> ModuleID = ", Hex((ULONG) moduleId), " (Not found)");
        }
        _modules.erase(moduleId);
    }
    // Drop it from the pending preload list too. Otherwise the drain would later call
    // GetModuleInfo2 on a ModuleID the runtime has already torn down.
    if (!_preLoadedModuleIds.empty())
    {
        _preLoadedModuleIds.erase(std::remove(_preLoadedModuleIds.begin(), _preLoadedModuleIds.end(), moduleId),
                                  _preLoadedModuleIds.end());
    }

    return S_OK;
}

// Read-only metadata, for every module we resolve.
//
// Deliberately ofRead and not ofRead|ofWrite: asking for write access forces the runtime to
// materialize a writable copy of that module's metadata, swapping out the PEImage the running code
// was built against. Doing that to a module we only ever read is at best wasted work -- most modules
// we resolve are excluded from instrumentation -- and at worst fatal: we read Datadog.Trace.dll's
// metadata to resolve aspects while its own code is running, and making it writable faulted the
// runtime in PEAssembly::HasPEImage (APPSEC-69538). Write access is acquired separately, and only
// for the modules we actually rewrite. See GetModuleEmitInterfaces.
HRESULT Dataflow::GetModuleImportInterfaces(ModuleID moduleId, IMetaDataImport2** ppMetadataImport,
                                            IMetaDataAssemblyImport** ppAssemblyImport)
{
    HRESULT hr = S_OK;
    if (hr == S_OK)
    {
        IUnknown* piUnk = nullptr;
        hr = _profiler->GetModuleMetaData(moduleId, ofRead, IID_IMetaDataImport2, &piUnk);
        if (hr == S_OK)
        {
            hr = piUnk->QueryInterface(IID_IMetaDataImport2, (void**) ppMetadataImport);
            REL(piUnk);
        }
    }
    if (hr == S_OK)
    {
        IUnknown* piUnk = nullptr;
        hr = _profiler->GetModuleMetaData(moduleId, ofRead, IID_IMetaDataAssemblyImport, &piUnk);
        if (hr == S_OK)
        {
            hr = piUnk->QueryInterface(IID_IMetaDataAssemblyImport, (void**) ppAssemblyImport);
            REL(piUnk);
        }
    }
    return hr;
}

// Writable metadata, acquired lazily by ModuleInfo::EnsureEmitInterfaces the first time we emit into
// a module. Callers reach this from the JIT/ReJIT callbacks, which is where the rest of the tracer
// asks for write access too, and only for modules being instrumented.
HRESULT Dataflow::GetModuleEmitInterfaces(ModuleID moduleId, IMetaDataEmit2** ppMetadataEmit,
                                          IMetaDataAssemblyEmit** ppAssemblyEmit)
{
    HRESULT hr = S_OK;
    if (hr == S_OK)
    {
        IUnknown* piUnk = nullptr;
        hr = _profiler->GetModuleMetaData(moduleId, ofRead | ofWrite, IID_IMetaDataEmit2, &piUnk);
        if (hr == S_OK)
        {
            hr = piUnk->QueryInterface(IID_IMetaDataEmit2, (void**) ppMetadataEmit);
            REL(piUnk);
        }
    }
    if (hr == S_OK)
    {
        IUnknown* piUnk = nullptr;
        hr = _profiler->GetModuleMetaData(moduleId, ofRead | ofWrite, IID_IMetaDataAssemblyEmit, &piUnk);
        if (hr == S_OK)
        {
            hr = piUnk->QueryInterface(IID_IMetaDataAssemblyEmit, (void**) ppAssemblyEmit);
            REL(piUnk);
        }
    }
    return hr;
}

bool Dataflow::IsAppDomainExcluded(const WSTRING& appDomainName, MatchResult* includedMatch, MatchResult* excludedMatch)
{
    return IsExcluded(_domainIncludeFilters, _domainExcludeFilters, appDomainName, includedMatch, excludedMatch);
}
bool Dataflow::IsAssemblyExcluded(const WSTRING& assemblyName, MatchResult* includedMatch, MatchResult* excludedMatch)
{
    return IsExcluded(_assemblyIncludeFilters, _assemblyExcludeFilters, assemblyName, includedMatch, excludedMatch);
}
bool Dataflow::IsMethodExcluded(const WSTRING& methodSignature, MatchResult* includedMatch, MatchResult* excludedMatch)
{
    return IsExcluded(_methodIncludeFilters, _methodExcludeFilters, methodSignature, includedMatch, excludedMatch);
}
bool Dataflow::IsMethodAttributeExcluded(const WSTRING& attributeName, MatchResult* includedMatch,
                                         MatchResult* excludedMatch)
{
    return IsExcluded(_methodAttributeIncludeFilters, _methodAttributeExcludeFilters, attributeName, includedMatch,
                      excludedMatch);
}
bool Dataflow::HasMethodAttributeExclusions()
{
    return _methodAttributeExcludeFilters.size() > 0;
}

ICorProfilerInfo* Dataflow::GetCorProfilerInfo()
{
    return _profiler;
}

AppDomainInfo* Dataflow::GetAppDomain(AppDomainID id)
{
    CSGUARD(_cs);
    auto found = _appDomains.find(id);
    if (found != _appDomains.end())
    {
        return found->second;
    }

    HRESULT hr = S_OK;
    WCHAR wszAppDomainName[256];
    ULONG cchAppDomainName;
    ProcessID pProcID;
    BOOL fShared = FALSE;

    hr = _profiler->GetAppDomainInfo(id, 256, &cchAppDomainName, wszAppDomainName, &pProcID);
    if (FAILED(hr))
    {
        trace::Logger::Error("Dataflow::GetAppDomain -> GetAppDomainInfo failed for AppDomainId ", id);
        _appDomains[id] = nullptr; // Cache the failure so it is reported and attempted only once
        return nullptr;
    }

    AppDomainInfo* info = new AppDomainInfo(id, wszAppDomainName, IsAppDomainExcluded(wszAppDomainName));
    _appDomains[id] = info;

    return info;
}
// Resolves a module through the profiling API on a cache miss. Every caller is either a profiler
// callback (ModuleLoaded) or reached from one (the JIT callbacks), which is the context the
// profiling API requires: GetAssemblyInfo is synchronous-only and fails outside a callback.
ModuleInfo* Dataflow::GetModuleInfo(ModuleID id)
{
    CSGUARD(_cs);
    if (_profiler == nullptr)
    {
        return nullptr;
    }

    auto found = _modules.find(id);
    if (found != _modules.end())
    {
        return found->second;
    }

    // Datadog.Trace.dll is resolved while its own code runs, and querying it through the profiling API then
    // faulted inside the runtime (APPSEC-72301). Its ModuleLoadFinished already captured everything we need.
    const auto loadInfo = GetProfilerAssemblyLoadInfo(id);
    if (loadInfo.has_value())
    {
        return CreateModuleInfo(id, loadInfo->path, loadInfo->assembly.id, loadInfo->assembly.name,
                                loadInfo->assembly.app_domain_id);
    }

    // Retrieve module information if not found
    const int pathLen = 2048;
    LPCBYTE pbBaseLoadAddr;
    ULONG pathOut;
    WCHAR wszName[pathLen];
    WCHAR wszPath[pathLen];
    AssemblyID assemblyId;
    AppDomainID appDomainId;
    ModuleID modIDDummy;

    DWORD dwModuleFlags;
    pathOut = 0;
    HRESULT hr = _profiler->GetModuleInfo2(id, &pbBaseLoadAddr, pathLen, &pathOut, wszPath, &assemblyId, &dwModuleFlags);
    if (FAILED(hr))
    {
        trace::Logger::Error("Dataflow::GetModuleInfo -> GetModuleInfo2 failed for ModuleId ", id, " hr:", Hex(hr));
        _modules[id] = nullptr; // Cache the failure so it is reported and attempted only once
        return nullptr;
    }
    if ((dwModuleFlags & COR_PRF_MODULE_WINDOWS_RUNTIME) != 0)
    {
        _modules[id] = nullptr;
        return nullptr;
    } // Ignore any Windows Runtime modules.  We cannot obtain writeable metadata interfaces on them or instrument their IL

    pathOut = 0;
    hr = _profiler->GetAssemblyInfo(assemblyId, pathLen, &pathOut, wszName, &appDomainId, &modIDDummy);
    if (FAILED(hr))
    {
        trace::Logger::Error("Dataflow::GetModuleInfo -> GetAssemblyInfo failed for ModuleId ", id, " AssemblyId ",
                             assemblyId, " hr:", Hex(hr));
        _modules[id] = nullptr; // Cache the failure so it is reported and attempted only once
        return nullptr;
    }

    return CreateModuleInfo(id, WSTRING(wszPath), assemblyId, WSTRING(wszName), appDomainId);
}

ModuleInfo* Dataflow::CreateModuleInfo(ModuleID id, const WSTRING& path, AssemblyID assemblyId, const WSTRING& name,
                                       AppDomainID appDomainId)
{
    AppDomainInfo* appDomain = GetAppDomain(appDomainId);
    if (appDomain == nullptr)
    {
        trace::Logger::Error("Dataflow::CreateModuleInfo -> GetAppDomain failed for AppDomainId ", appDomainId);
        _modules[id] = nullptr; // Cache the failure so it is reported and attempted only once
        return nullptr;
    }

    ModuleInfo* moduleInfo = new ModuleInfo(this, appDomain, id, path, assemblyId, name);
    DBG("Dataflow::CreateModuleInfo -> Loaded Module ", shared::ToString(moduleInfo->GetModuleFullName()));

    _modules[id] = moduleInfo;
    return moduleInfo;
}

std::optional<trace::ModuleInfo> Dataflow::GetProfilerAssemblyLoadInfo(ModuleID moduleId)
{
    if (trace::profiler == nullptr)
    {
        return std::nullopt;
    }

    return trace::profiler->GetProfilerAssemblyLoadInfo(moduleId);
}

ModuleInfo* Dataflow::GetAspectsModule(AppDomainID id)
{
    CSGUARD(_cs);
    ModuleID moduleId = trace::profiler->GetProfilerAssemblyModuleId(id);

    if (moduleId > 0)
    {
        return ResolveAspectsModule(moduleId);
    }

    return nullptr;
}

ModuleInfo* Dataflow::ResolveAspectsModule(ModuleID moduleId)
{
    CSGUARD(_cs);
    // Already resolved modules skip the lifetime lookup below.
    auto found = _modules.find(moduleId);
    if (found != _modules.end())
    {
        return found->second;
    }

    // The profiler forgets Datadog.Trace.dll's ModuleID only after ModuleUnloadStarted invalidated its lifetime, so
    // a JIT callback can still hand us an ID the runtime is tearing down. Not cached: the ID can be reused.
    if (m_rejitHandler == nullptr || m_rejitHandler->GetModuleWithLifetime(moduleId).lifetime == nullptr)
    {
        DBG("Dataflow::ResolveAspectsModule -> ModuleID = ", Hex((ULONG) moduleId), " is not a loaded module");
        return nullptr;
    }

    // Read once: unload erases the load info without Dataflow's lock, and falling back to the profiling API then
    // would query the unloading module.
    const auto loadInfo = GetProfilerAssemblyLoadInfo(moduleId);
    if (_profiler == nullptr || !loadInfo.has_value())
    {
        DBG("Dataflow::ResolveAspectsModule -> ModuleID = ", Hex((ULONG) moduleId), " has no load-time info");
        return nullptr;
    }

    return CreateModuleInfo(moduleId, loadInfo->path, loadInfo->assembly.id, loadInfo->assembly.name,
                            loadInfo->assembly.app_domain_id);
}

MethodInfo* Dataflow::GetMethodInfo(ModuleID moduleId, mdMethodDef methodId)
{
    CSGUARD(_cs);
    auto module = GetModuleInfo(moduleId);
    if (module)
    {
        return module->GetMethodInfo(methodId);
    }
    return nullptr;
}

bool Dataflow::IsInlineEnabled(ModuleID calleeModuleId, mdToken calleeMethodId)
{
    std::vector<RejitRequest> rejitRequests;
    const auto module = m_rejitHandler->GetModuleWithLifetime(calleeModuleId);
    auto method = JITProcessMethod(calleeModuleId, calleeMethodId, nullptr, &module, &rejitRequests);
    m_rejitHandler->RequestRejit(rejitRequests);
    if (method)
    {
        return method->IsInlineEnabled();
    }
    return true;
}
bool Dataflow::JITCompilationStarted(const trace::ModuleIDWithLifetime& module, mdToken methodId)
{
    std::vector<RejitRequest> rejitRequests;
    MethodInfo* method;
    {
        auto moduleLifetime = module.TryAcquire();
        if (!moduleLifetime.has_value())
        {
            return false;
        }

        method = JITProcessMethod(module.id, methodId, nullptr, &module, &rejitRequests);
    }

    m_rejitHandler->RequestRejit(rejitRequests);
    return method != nullptr;
}
MethodInfo* Dataflow::JITProcessMethod(ModuleID moduleId, mdToken methodId,
                                      trace::FunctionControlWrapper* pFunctionControl,
                                      const trace::ModuleIDWithLifetime* moduleWithLifetime,
                                      std::vector<RejitRequest>* deferredRejitRequests)
{
    CSGUARD(_cs);
    MethodInfo* method = nullptr;
    auto module = GetModuleInfo(moduleId);
    if (module && !module->IsExcluded())
    {
        method = module->GetMethodInfo(methodId);
        if (method && !method->IsExcluded())
        {
            if (pFunctionControl || !method->IsProcessed())
            {
                method->SetProcessed();
                RewriteMethod(method, pFunctionControl, moduleWithLifetime, deferredRejitRequests);
            }
        }
    }
    return method;
}

bool IsCandidate(unsigned opcode)
{
    return (opcode == CEE_CALL || opcode == CEE_CALLI || opcode == CEE_CALLVIRT || opcode == CEE_NEWOBJ);
}

HRESULT SetILFunctionBody(MethodInfo* method, ICorProfilerFunctionControl* pFunctionControl, ULONG size, LPCBYTE pBody)
{
    return method->SetMethodIL(size, pBody, pFunctionControl);
}
HRESULT Dataflow::RewriteMethod(MethodInfo* method, trace::FunctionControlWrapper* pFunctionControl,
                                const trace::ModuleIDWithLifetime* moduleWithLifetime,
                                std::vector<RejitRequest>* deferredRejitRequests)
{
    HRESULT hr = S_OK;

    CSGUARD(_cs);

    if (!pFunctionControl)
    {
        MethodAnalyzers::ProcessMethod(method);
    }

    auto module = method->GetModuleInfo();
    auto moduleAspectRefs = GetAspects(module);
    if (moduleAspectRefs.size() > 0)
    {
        bool written = false;
        ILRewriter* rewriter;
        hr = method->GetILRewriter(&rewriter, (ICorProfilerInfo*) pFunctionControl);
        if (SUCCEEDED(hr))
        {
            DataflowContext context = {rewriter, rewriter->GetILList()->m_pNext, false};

            for (; context.instruction != rewriter->GetILList(); context.instruction = context.instruction->m_pNext)
            {
                if (IsCandidate(context.instruction->m_opcode))
                {
                    // Instrument instruction
                    written |= InstrumentInstruction(context, moduleAspectRefs);
                    if (context.aborted)
                    {
                        break;
                    }
                }
            }
            if (!pFunctionControl && written && !_setILOnJit)
            {
                // We are in JIT event. If _setILOnJit is false, we abort the commit and request a rejit
                context.aborted = true;
            }
            method->SetInstrumented(written);
            method->CommitILRewriter(context.aborted);
        }

        if (written)
        {
            if (pFunctionControl)
            {
                hr = method->ApplyFinalInstrumentation((ICorProfilerFunctionControl*) pFunctionControl);
            }
            else if (_setILOnJit)
            {
                hr = method->ApplyFinalInstrumentation();
            }
            else
            {
                DBG("Dataflow::RewriteMethod -> REJIT requested for ", method->GetKey());
                deferredRejitRequests->emplace_back(*moduleWithLifetime, method->GetMemberId());
            }
        }
    }

    return hr;
}

std::vector<DataflowAspectReference*> Dataflow::GetAspects(ModuleInfo* module)
{
    auto value = _moduleAspects.find(module->_id);
    if (value != _moduleAspects.end())
    {
        return value->second->_aspects;
    }
    auto res = new ModuleAspects(this, module);
    _moduleAspects[module->_id] = res;
    return res->_aspects;
}

bool Dataflow::InstrumentInstruction(DataflowContext& context, std::vector<DataflowAspectReference*>& aspects)
{
    for (auto const& aspect : aspects)
    {
        if (aspect->Apply(context))
        {
            return true;
        }
    }
    return false;
}

void Dataflow::Shutdown()
{
}
RejitHandlerModule* Dataflow::GetOrAddModule(ModuleID moduleId)
{
    return nullptr;
}
bool Dataflow::HasModuleAndMethod(ModuleID moduleId, mdMethodDef methodDef)
{
    return false;
}
void Dataflow::RemoveModule(ModuleID moduleId)
{
}
void Dataflow::AddNGenInlinerModule(ModuleID moduleId, std::vector<trace::RejitRequest>& rejitRequests)
{
}
void Dataflow::GetNGenInlinerRejitRequests(std::vector<trace::RejitRequest>& rejitRequests)
{
}

HRESULT Dataflow::RejitMethod(trace::FunctionControlWrapper& functionControl)
{
    auto method = JITProcessMethod(functionControl.GetModuleId(), functionControl.GetMethodId(), &functionControl);
    if (method && method->IsWritten())
    {
        return S_OK;
    }
    return S_FALSE;
}


} // namespace iast
