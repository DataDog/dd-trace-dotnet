#pragma once
#include "../../../../shared/src/native-src/pal.h"
#include "iast_util.h"
#include "aspect.h"
#include "../clr_helpers.h"
#include "../rejit_handler.h"
#include "../rejit_preprocessor.h"

#include <optional>

namespace trace
{
    class FunctionControlWrapper;
}

namespace iast
{
    class CorProfiler;
    class AppDomainInfo;
    class ModuleInfo;
    class MethodInfo;
    class DataflowAspectClass;
    class DataflowAspect;
    class DataflowAspectReference;
    class ILRewriter;
    struct ILInstr;
    enum class DataflowAspectFilterValue;
    class AspectFilter;
    struct DataflowContext;

    struct RewriteMethodResponse
    {
        ULONG newMethodBodyLen = 0;
        LPCBYTE newMethodBody = nullptr;
    };

    class ModuleAspects
    {
    public:
        ModuleInfo* _module;
        std::vector<DataflowAspectReference*> _aspects;

    private:
        std::unordered_map<DataflowAspectFilterValue, AspectFilter*> _filters;

    public:
        ModuleAspects(Dataflow* dataflow, ModuleInfo* module);
        virtual ~ModuleAspects();

        AspectFilter* GetFilter(DataflowAspectFilterValue filterValue);
    };

    class Dataflow : public trace::Rejitter
    {
        friend class ModuleInfo;
        friend class ModuleAspects;
    public:
        Dataflow(ICorProfilerInfo* profiler, std::shared_ptr<RejitHandler> rejitHandler, std::vector<ModuleID> moduleIds,
                 const RuntimeInformation& runtimeInfo);
        virtual ~Dataflow();
    private:
        CS _cs;
        ICorProfilerInfo3* _profiler = nullptr;
        COR_PRF_RUNTIME_TYPE m_runtimeType = COR_PRF_DESKTOP_CLR;
        VersionInfo m_runtimeVersion = VersionInfo{4, 0, 0, 0};

        std::vector<ModuleID> _preLoadedModuleIds;
        std::map<ModuleID, ModuleInfo*> _modules;
        std::map<AppDomainID, AppDomainInfo*> _appDomains;

        void LoadSecurityControls();
        ModuleInfo* CreateModuleInfo(ModuleID id, const WSTRING& path, AssemblyID assemblyId, const WSTRING& name,
                                     AppDomainID appDomainId);
    protected:
        bool _setILOnJit = false;

        std::vector<DataflowAspectClass*> _aspectClasses;
        std::vector<DataflowAspect*> _aspects;
        std::map<ModuleID, ModuleAspects*> _moduleAspects;

        HRESULT RewriteMethod(MethodInfo* method, trace::FunctionControlWrapper* pFunctionControl = nullptr,
                              const trace::ModuleIDWithLifetime* module = nullptr,
                              std::vector<trace::RejitRequest>* deferredRejitRequests = nullptr);
        MethodInfo* JITProcessMethod(ModuleID moduleId, mdToken methodId,
                                     trace::FunctionControlWrapper* pFunctionControl = nullptr,
                                     const trace::ModuleIDWithLifetime* module = nullptr,
                                     std::vector<trace::RejitRequest>* deferredRejitRequests = nullptr);

        std::vector<DataflowAspectReference*> GetAspects(ModuleInfo* module);
        static bool InstrumentInstruction(DataflowContext& context, std::vector<DataflowAspectReference*>& aspects);

        // Datadog.Trace.dll's module info as captured in its ModuleLoadFinished; nullopt for any other module.
        virtual std::optional<trace::ModuleInfo> GetProfilerAssemblyLoadInfo(ModuleID moduleId);
        ModuleInfo* ResolveAspectsModule(ModuleID moduleId);

    public:
        HRESULT AppDomainShutdown(AppDomainID appDomainId);
        HRESULT ModuleLoaded(const trace::ModuleIDWithLifetime& module, ModuleInfo** pModuleInfo = nullptr);
        HRESULT ModuleUnloaded(ModuleID moduleId);

        void LoadAspects(WCHAR** aspects, size_t aspectsLength, UINT32 enabledCategories, UINT32 platform);

        ICorProfilerInfo* GetCorProfilerInfo();

        // Split in two on purpose: only the modules we rewrite get their metadata opened for writing.
        HRESULT GetModuleImportInterfaces(ModuleID moduleID, IMetaDataImport2** ppMetadataImport,
                                         IMetaDataAssemblyImport** ppAssemblyImport);
        HRESULT GetModuleEmitInterfaces(ModuleID moduleID, IMetaDataEmit2** ppMetadataEmit,
                                        IMetaDataAssemblyEmit** ppAssemblyEmit);

        bool IsAppDomainExcluded(const WSTRING& appDomainName, MatchResult* includedMatch = nullptr,
                                 MatchResult* excludedMatch = nullptr);
        bool IsAssemblyExcluded(const WSTRING& assemblyName, MatchResult* includedMatch = nullptr,
                                MatchResult* excludedMatch = nullptr);
        bool IsMethodExcluded(const WSTRING& methodSignature, MatchResult* includedMatch = nullptr,
                              MatchResult* excludedMatch = nullptr);
        bool IsMethodAttributeExcluded(const WSTRING& attributeName, MatchResult* includedMatch = nullptr,
                              MatchResult* excludedMatch = nullptr);
        bool HasMethodAttributeExclusions();

        AppDomainInfo* GetAppDomain(AppDomainID id);
        ModuleInfo* GetModuleInfo(ModuleID moduleId);
        ModuleInfo* GetAspectsModule(AppDomainID id);
        MethodInfo* GetMethodInfo(ModuleID moduleId, mdMethodDef methodId);

        bool IsInlineEnabled(ModuleID calleeModuleId, mdToken calleeMethodId);
        bool JITCompilationStarted(const trace::ModuleIDWithLifetime& module, mdToken methodId);

    public:
        void Shutdown() override;
        RejitHandlerModule* GetOrAddModule(ModuleID moduleId) override;
        bool HasModuleAndMethod(ModuleID moduleId, mdMethodDef methodDef) override;
        void RemoveModule(ModuleID moduleId) override;
        void AddNGenInlinerModule(ModuleID moduleId, std::vector<trace::RejitRequest>& rejitRequests) override;
        void GetNGenInlinerRejitRequests(std::vector<trace::RejitRequest>& rejitRequests) override;

        HRESULT RejitMethod(trace::FunctionControlWrapper& functionControl) override;
    };
} // namespace iast