// Unless explicitly stated otherwise all files in this repository are licensed under the Apache 2 License.
// This product includes software developed at Datadog (https://www.datadoghq.com/). Copyright 2022 Datadog, Inc.

#pragma once

#include "gmock/gmock.h"

#include "cor.h"
#include "corprof.h"

#include <algorithm>
#include <atomic>
#include <unordered_map>
#include <utility>
#include <vector>

// Mock ICorProfilerInfo9 with the methods that ManagedCodeCache actually uses
class MockProfilerInfo : public ICorProfilerInfo9 {
public:
    MockProfilerInfo() = default;
    virtual ~MockProfilerInfo() = default;

    void SetFunctionInfo(FunctionID functionId, ModuleID moduleId, ClassID classId = 0, std::vector<ClassID> typeArgs = {})
    {
        _functionInfos[functionId] = {moduleId, classId, std::move(typeArgs)};
    }

    void SetClassInfo(ClassID classId, ModuleID moduleId, std::vector<ClassID> typeArgs = {})
    {
        _classInfos[classId] = {moduleId, std::move(typeArgs)};
    }

    void SetArrayClass(ClassID arrayClassId, ClassID elementClassId, CorElementType elemType = ELEMENT_TYPE_CLASS, ULONG rank = 1)
    {
        _arrayClasses[arrayClassId] = {elementClassId, elemType, rank};
    }

    // IUnknown
    STDMETHOD(QueryInterface)(REFIID riid, void** ppvObject) override {
        if (ppvObject == nullptr)
        {
            return E_POINTER;
        }

        *ppvObject = nullptr;
        return E_NOINTERFACE;
    }
    STDMETHOD_(ULONG, AddRef)() override { return ++_refCount; }
    STDMETHOD_(ULONG, Release)() override {
        ULONG count = --_refCount;
        if (count == 0) delete this;
        return count;
    }

    // Mocked methods (5 total - only what ManagedCodeCache uses)
    MOCK_METHOD(HRESULT, GetFunctionFromIP,
        (LPCBYTE ip, FunctionID* pFunctionId),
        (override, Calltype(STDMETHODCALLTYPE)));

    MOCK_METHOD(HRESULT, GetCodeInfo2,
        (FunctionID functionId, ULONG32 cCodeInfos, ULONG32* pcCodeInfos,
         COR_PRF_CODE_INFO codeInfos[]),
        (override, Calltype(STDMETHODCALLTYPE)));

    MOCK_METHOD(HRESULT, GetModuleInfo2,
        (ModuleID moduleId, LPCBYTE* ppBaseLoadAddress, ULONG cchName,
         ULONG* pcchName, WCHAR szName[], AssemblyID* pAssemblyId,
         DWORD* pdwModuleFlags),
        (override, Calltype(STDMETHODCALLTYPE)));

    MOCK_METHOD(HRESULT, GetNativeCodeStartAddresses,
        (FunctionID functionID, ReJITID reJitId, ULONG32 cCodeStartAddresses,
         ULONG32* pcCodeStartAddresses, UINT_PTR codeStartAddresses[]),
        (override, Calltype(STDMETHODCALLTYPE)));

    MOCK_METHOD(HRESULT, GetCodeInfo4,
        (UINT_PTR pNativeCodeStartAddress, ULONG32 cCodeInfos, ULONG32* pcCodeInfos,
         COR_PRF_CODE_INFO codeInfos[]),
        (override, Calltype(STDMETHODCALLTYPE)));

    // All other ICorProfilerInfo4 methods - stub with E_NOTIMPL (unless configured via Set* helpers)
    STDMETHOD(GetClassIDInfo)(ClassID classId, ModuleID* pModuleId, mdTypeDef* pTypeDefToken) override {
        auto it = _classInfos.find(classId);
        if (it == _classInfos.end())
        {
            return E_NOTIMPL;
        }
        if (pModuleId != nullptr)
        {
            *pModuleId = it->second.moduleId;
        }
        if (pTypeDefToken != nullptr)
        {
            *pTypeDefToken = 0x02000001;
        }
        return S_OK;
    }
    STDMETHOD(GetFunctionInfo)(FunctionID functionId, ClassID* pClassId, ModuleID* pModuleId, mdToken* pToken) override {
        auto it = _functionInfos.find(functionId);
        if (it == _functionInfos.end())
        {
            return E_NOTIMPL;
        }
        if (pClassId != nullptr)
        {
            *pClassId = it->second.classId;
        }
        if (pModuleId != nullptr)
        {
            *pModuleId = it->second.moduleId;
        }
        if (pToken != nullptr)
        {
            *pToken = 0x06000001;
        }
        return S_OK;
    }
    STDMETHOD(SetEventMask)(DWORD dwEvents) override { return E_NOTIMPL; }
    STDMETHOD(SetEnterLeaveFunctionHooks)(FunctionEnter* pFuncEnter, FunctionLeave* pFuncLeave, FunctionTailcall* pFuncTailcall) override { return E_NOTIMPL; }
    STDMETHOD(SetFunctionIDMapper)(FunctionIDMapper* pFunc) override { return E_NOTIMPL; }
    STDMETHOD(GetTokenAndMetaDataFromFunction)(FunctionID functionId, REFIID riid, IUnknown** ppImport, mdToken* pToken) override { return E_NOTIMPL; }
    STDMETHOD(GetModuleInfo)(ModuleID moduleId, LPCBYTE* ppBaseLoadAddress, ULONG cchName, ULONG* pcchName, WCHAR szName[], AssemblyID* pAssemblyId) override { return E_NOTIMPL; }
    STDMETHOD(GetModuleMetaData)(ModuleID moduleId, DWORD dwOpenFlags, REFIID riid, IUnknown** ppOut) override { return E_NOTIMPL; }
    STDMETHOD(GetILFunctionBody)(ModuleID moduleId, mdMethodDef methodId, LPCBYTE* ppMethodHeader, ULONG* pcbMethodSize) override { return E_NOTIMPL; }
    STDMETHOD(GetILFunctionBodyAllocator)(ModuleID moduleId, IMethodMalloc** ppMalloc) override { return E_NOTIMPL; }
    STDMETHOD(SetILFunctionBody)(ModuleID moduleId, mdMethodDef methodid, LPCBYTE pbNewILMethodHeader) override { return E_NOTIMPL; }
    STDMETHOD(GetAppDomainInfo)(AppDomainID appDomainId, ULONG cchName, ULONG* pcchName, WCHAR szName[], ProcessID* pProcessId) override { return E_NOTIMPL; }
    STDMETHOD(GetAssemblyInfo)(AssemblyID assemblyId, ULONG cchName, ULONG* pcchName, WCHAR szName[], AppDomainID* pAppDomainId, ModuleID* pModuleId) override { return E_NOTIMPL; }
    STDMETHOD(SetFunctionReJIT)(FunctionID functionId) override { return E_NOTIMPL; }
    STDMETHOD(ForceGC)() override { return E_NOTIMPL; }
    STDMETHOD(SetILInstrumentedCodeMap)(FunctionID functionId, BOOL fStartJit, ULONG cILMapEntries, COR_IL_MAP rgILMapEntries[]) override { return E_NOTIMPL; }
    STDMETHOD(GetInprocInspectionInterface)(IUnknown** ppicd) override { return E_NOTIMPL; }
    STDMETHOD(GetInprocInspectionIThisThread)(IUnknown** ppicd) override { return E_NOTIMPL; }
    STDMETHOD(GetThreadContext)(ThreadID threadId, ContextID* pContextId) override { return E_NOTIMPL; }
    STDMETHOD(BeginInprocDebugging)(BOOL fThisThreadOnly, DWORD* pdwProfilerContext) override { return E_NOTIMPL; }
    STDMETHOD(EndInprocDebugging)(DWORD dwProfilerContext) override { return E_NOTIMPL; }
    STDMETHOD(GetILToNativeMapping)(FunctionID functionId, ULONG32 cMap, ULONG32* pcMap, COR_DEBUG_IL_TO_NATIVE_MAP map[]) override { return E_NOTIMPL; }

    // ICorProfilerInfo2
    STDMETHOD(DoStackSnapshot)(ThreadID thread, StackSnapshotCallback* callback, ULONG32 infoFlags, void* clientData, BYTE* context, ULONG32 contextSize) override { return E_NOTIMPL; }
    STDMETHOD(SetEnterLeaveFunctionHooks2)(FunctionEnter2* pFuncEnter, FunctionLeave2* pFuncLeave, FunctionTailcall2* pFuncTailcall) override { return E_NOTIMPL; }
    STDMETHOD(GetFunctionInfo2)(FunctionID funcId, COR_PRF_FRAME_INFO frameInfo, ClassID* pClassId, ModuleID* pModuleId, mdToken* pToken, ULONG32 cTypeArgs, ULONG32* pcTypeArgs, ClassID typeArgs[]) override {
        (void)frameInfo;
        auto it = _functionInfos.find(funcId);
        if (it == _functionInfos.end())
        {
            return E_NOTIMPL;
        }
        if (pClassId != nullptr)
        {
            *pClassId = it->second.classId;
        }
        if (pModuleId != nullptr)
        {
            *pModuleId = it->second.moduleId;
        }
        if (pToken != nullptr)
        {
            *pToken = 0x06000001;
        }
        const ULONG32 total = static_cast<ULONG32>(it->second.typeArgs.size());
        if (pcTypeArgs != nullptr)
        {
            *pcTypeArgs = total;
        }
        if (typeArgs != nullptr)
        {
            const ULONG32 count = (std::min)(cTypeArgs, total);
            for (ULONG32 i = 0; i < count; ++i)
            {
                typeArgs[i] = it->second.typeArgs[i];
            }
        }
        return S_OK;
    }
    STDMETHOD(GetStringLayout)(ULONG* pBufferLengthOffset, ULONG* pStringLengthOffset, ULONG* pBufferOffset) override { return E_NOTIMPL; }
    STDMETHOD(GetClassLayout)(ClassID classID, COR_FIELD_OFFSET rFieldOffset[], ULONG cFieldOffset, ULONG* pcFieldOffset, ULONG* pulClassSize) override { return E_NOTIMPL; }
    STDMETHOD(GetClassIDInfo2)(ClassID classId, ModuleID* pModuleId, mdTypeDef* pTypeDefToken, ClassID* pParentClassId, ULONG32 cNumTypeArgs, ULONG32* pcNumTypeArgs, ClassID typeArgs[]) override {
        auto it = _classInfos.find(classId);
        if (it == _classInfos.end())
        {
            return E_NOTIMPL;
        }
        if (pModuleId != nullptr)
        {
            *pModuleId = it->second.moduleId;
        }
        if (pTypeDefToken != nullptr)
        {
            *pTypeDefToken = 0x02000001;
        }
        if (pParentClassId != nullptr)
        {
            *pParentClassId = 0;
        }
        const ULONG32 total = static_cast<ULONG32>(it->second.typeArgs.size());
        if (pcNumTypeArgs != nullptr)
        {
            *pcNumTypeArgs = total;
        }
        if (typeArgs != nullptr)
        {
            const ULONG32 count = (std::min)(cNumTypeArgs, total);
            for (ULONG32 i = 0; i < count; ++i)
            {
                typeArgs[i] = it->second.typeArgs[i];
            }
        }
        return S_OK;
    }
    STDMETHOD(GetCodeInfo)(FunctionID functionId, LPCBYTE* pStart, ULONG* pcSize) override { return E_NOTIMPL; }
    STDMETHOD(GetEventMask)(DWORD* pdwEvents) override { return E_NOTIMPL; }
    STDMETHOD(GetHandleFromThread)(ThreadID threadId, HANDLE* phThread) override { return E_NOTIMPL; }
    STDMETHOD(GetObjectSize)(ObjectID objectId, ULONG* pcSize) override { return E_NOTIMPL; }
    STDMETHOD(IsArrayClass)(ClassID classId, CorElementType* pBaseElemType, ClassID* pBaseClassId, ULONG* pcRank) override {
        auto it = _arrayClasses.find(classId);
        if (it == _arrayClasses.end())
        {
            return E_NOTIMPL;
        }
        if (pBaseElemType != nullptr)
        {
            *pBaseElemType = it->second.elemType;
        }
        if (pBaseClassId != nullptr)
        {
            *pBaseClassId = it->second.elementClassId;
        }
        if (pcRank != nullptr)
        {
            *pcRank = it->second.rank;
        }
        return S_OK;
    }
    STDMETHOD(GetThreadInfo)(ThreadID threadId, DWORD* pdwWin32ThreadId) override { return E_NOTIMPL; }
    STDMETHOD(GetCurrentThreadID)(ThreadID* pThreadId) override { return E_NOTIMPL; }
    STDMETHOD(GetClassFromObject)(ObjectID objectId, ClassID* pClassId) override { return E_NOTIMPL; }
    STDMETHOD(GetClassFromToken)(ModuleID moduleId, mdTypeDef typeDef, ClassID* pClassId) override { return E_NOTIMPL; }
    STDMETHOD(GetFunctionFromToken)(ModuleID moduleId, mdToken token, FunctionID* pFunctionId) override { return E_NOTIMPL; }
    STDMETHOD(EnumModuleFrozenObjects)(ModuleID moduleId, ICorProfilerObjectEnum** ppEnum) override { return E_NOTIMPL; }
    STDMETHOD(GetArrayObjectInfo)(ObjectID objectId, ULONG32 cDimensions, ULONG32 pDimensionSizes[], int pDimensionLowerBounds[], BYTE** ppData) override { return E_NOTIMPL; }
    STDMETHOD(GetBoxClassLayout)(ClassID classId, ULONG32* pBufferOffset) override { return E_NOTIMPL; }
    STDMETHOD(GetThreadAppDomain)(ThreadID threadId, AppDomainID* pAppDomainId) override { return E_NOTIMPL; }
    STDMETHOD(GetRVAStaticAddress)(ClassID classId, mdFieldDef fieldToken, void** ppAddress) override { return E_NOTIMPL; }
    STDMETHOD(GetAppDomainStaticAddress)(ClassID classId, mdFieldDef fieldToken, AppDomainID appDomainId, void** ppAddress) override { return E_NOTIMPL; }
    STDMETHOD(GetThreadStaticAddress)(ClassID classId, mdFieldDef fieldToken, ThreadID threadId, void** ppAddress) override { return E_NOTIMPL; }
    STDMETHOD(GetContextStaticAddress)(ClassID classId, mdFieldDef fieldToken, ContextID contextId, void** ppAddress) override { return E_NOTIMPL; }
    STDMETHOD(GetStaticFieldInfo)(ClassID classId, mdFieldDef fieldToken, COR_PRF_STATIC_TYPE* pFieldInfo) override { return E_NOTIMPL; }
    STDMETHOD(GetGenerationBounds)(ULONG cObjectRanges, ULONG* pcObjectRanges, COR_PRF_GC_GENERATION_RANGE ranges[]) override { return E_NOTIMPL; }
    STDMETHOD(GetObjectGeneration)(ObjectID objectId, COR_PRF_GC_GENERATION_RANGE* range) override { return E_NOTIMPL; }
    STDMETHOD(GetNotifiedExceptionClauseInfo)(COR_PRF_EX_CLAUSE_INFO* pinfo) override { return E_NOTIMPL; }

    // ICorProfilerInfo3
    STDMETHOD(EnumJITedFunctions)(ICorProfilerFunctionEnum** ppEnum) override { return E_NOTIMPL; }
    STDMETHOD(RequestProfilerDetach)(DWORD dwExpectedCompletionMilliseconds) override { return E_NOTIMPL; }
    STDMETHOD(SetFunctionIDMapper2)(FunctionIDMapper2* pFunc, void* clientData) override { return E_NOTIMPL; }
    STDMETHOD(GetStringLayout2)(ULONG* pStringLengthOffset, ULONG* pBufferOffset) override { return E_NOTIMPL; }
    STDMETHOD(SetEnterLeaveFunctionHooks3)(FunctionEnter3* pFuncEnter3, FunctionLeave3* pFuncLeave3, FunctionTailcall3* pFuncTailcall3) override { return E_NOTIMPL; }
    STDMETHOD(SetEnterLeaveFunctionHooks3WithInfo)(FunctionEnter3WithInfo* pFuncEnter3WithInfo, FunctionLeave3WithInfo* pFuncLeave3WithInfo, FunctionTailcall3WithInfo* pFuncTailcall3WithInfo) override { return E_NOTIMPL; }
    STDMETHOD(GetFunctionEnter3Info)(FunctionID functionId, COR_PRF_ELT_INFO eltInfo, COR_PRF_FRAME_INFO* pFrameInfo, ULONG* pcbArgumentInfo, COR_PRF_FUNCTION_ARGUMENT_INFO* pArgumentInfo) override { return E_NOTIMPL; }
    STDMETHOD(GetFunctionLeave3Info)(FunctionID functionId, COR_PRF_ELT_INFO eltInfo, COR_PRF_FRAME_INFO* pFrameInfo, COR_PRF_FUNCTION_ARGUMENT_RANGE* pRetvalRange) override { return E_NOTIMPL; }
    STDMETHOD(GetFunctionTailcall3Info)(FunctionID functionId, COR_PRF_ELT_INFO eltInfo, COR_PRF_FRAME_INFO* pFrameInfo) override { return E_NOTIMPL; }
    STDMETHOD(EnumModules)(ICorProfilerModuleEnum** ppEnum) override { return E_NOTIMPL; }
    STDMETHOD(GetRuntimeInformation)(USHORT* pClrInstanceId, COR_PRF_RUNTIME_TYPE* pRuntimeType, USHORT* pMajorVersion, USHORT* pMinorVersion, USHORT* pBuildNumber, USHORT* pQFEVersion, ULONG cchVersionString, ULONG* pcchVersionString, WCHAR szVersionString[]) override { return E_NOTIMPL; }
    STDMETHOD(GetThreadStaticAddress2)(ClassID classId, mdFieldDef fieldToken, AppDomainID appDomainId, ThreadID threadId, void** ppAddress) override { return E_NOTIMPL; }
    STDMETHOD(GetAppDomainsContainingModule)(ModuleID moduleId, ULONG32 cAppDomainIds, ULONG32* pcAppDomainIds, AppDomainID appDomainIds[]) override { return E_NOTIMPL; }
    STDMETHOD(GetClassFromTokenAndTypeArgs)(ModuleID moduleId, mdTypeDef typeDef, ULONG32 cTypeArgs, ClassID typeArgs[], ClassID* pClassId) override { return E_NOTIMPL; }
    STDMETHOD(GetFunctionFromTokenAndTypeArgs)(ModuleID moduleId, mdMethodDef funcDef, ClassID classId, ULONG32 cTypeArgs, ClassID typeArgs[], FunctionID* pFunctionId) override { return E_NOTIMPL; }

    // ICorProfilerInfo4
    STDMETHOD(EnumThreads)(ICorProfilerThreadEnum** ppEnum) override { return E_NOTIMPL; }
    STDMETHOD(InitializeCurrentThread)() override { return E_NOTIMPL; }
    STDMETHOD(RequestReJIT)(ULONG cFunctions, ModuleID moduleIds[], mdMethodDef methodIds[]) override { return E_NOTIMPL; }
    STDMETHOD(RequestRevert)(ULONG cFunctions, ModuleID moduleIds[], mdMethodDef methodIds[], HRESULT status[]) override { return E_NOTIMPL; }
    STDMETHOD(GetCodeInfo3)(FunctionID functionId, ReJITID reJitId, ULONG32 cCodeInfos, ULONG32* pcCodeInfos, COR_PRF_CODE_INFO codeInfos[]) override { return E_NOTIMPL; }
    STDMETHOD(GetFunctionFromIP2)(LPCBYTE ip, FunctionID* pFunctionId, ReJITID* pReJitId) override { return E_NOTIMPL; }
    STDMETHOD(GetReJITIDs)(FunctionID functionId, ULONG cReJitIds, ULONG* pcReJitIds, ReJITID reJitIds[]) override { return E_NOTIMPL; }
    STDMETHOD(GetILToNativeMapping2)(FunctionID functionId, ReJITID reJitId, ULONG32 cMap, ULONG32* pcMap, COR_DEBUG_IL_TO_NATIVE_MAP map[]) override { return E_NOTIMPL; }
    STDMETHOD(EnumJITedFunctions2)(ICorProfilerFunctionEnum** ppEnum) override { return E_NOTIMPL; }
    STDMETHOD(GetObjectSize2)(ObjectID objectId, SIZE_T* pcSize) override { return E_NOTIMPL; }

    // ICorProfilerInfo5
    STDMETHOD(GetEventMask2)(DWORD* pdwEventsLow, DWORD* pdwEventsHigh) override { return E_NOTIMPL; }
    STDMETHOD(SetEventMask2)(DWORD dwEventsLow, DWORD dwEventsHigh) override { return E_NOTIMPL; }

    // ICorProfilerInfo6
    STDMETHOD(EnumNgenModuleMethodsInliningThisMethod)(ModuleID inlinersModuleId, ModuleID inlineeModuleId, mdMethodDef inlineeMethodId, BOOL* incompleteData, ICorProfilerMethodEnum** ppEnum) override { return E_NOTIMPL; }

    // ICorProfilerInfo7
    STDMETHOD(ApplyMetaData)(ModuleID moduleId) override { return E_NOTIMPL; }
    STDMETHOD(GetInMemorySymbolsLength)(ModuleID moduleId, DWORD* pCountSymbolBytes) override { return E_NOTIMPL; }
    STDMETHOD(ReadInMemorySymbols)(ModuleID moduleId, DWORD symbolsReadOffset, BYTE* pSymbolBytes, DWORD countSymbolBytes, DWORD* pCountSymbolBytesRead) override { return E_NOTIMPL; }

    // ICorProfilerInfo8
    STDMETHOD(IsFunctionDynamic)(FunctionID functionId, BOOL* isDynamic) override { return E_NOTIMPL; }
    STDMETHOD(GetFunctionFromIP3)(LPCBYTE ip, FunctionID* functionId, ReJITID* pReJitId) override { return E_NOTIMPL; }
    STDMETHOD(GetDynamicFunctionInfo)(FunctionID functionId, ModuleID* moduleId, PCCOR_SIGNATURE* ppvSig, ULONG* pbSig, ULONG cchName, ULONG* pcchName, WCHAR wszName[]) override { return E_NOTIMPL; }

    // ICorProfilerInfo9
    STDMETHOD(GetILToNativeMapping3)(UINT_PTR pNativeCodeStartAddress, ULONG32 cMap, ULONG32* pcMap, COR_DEBUG_IL_TO_NATIVE_MAP map[]) override { return E_NOTIMPL; }

private:
    struct FunctionInfoEntry
    {
        ModuleID moduleId = 0;
        ClassID classId = 0;
        std::vector<ClassID> typeArgs;
    };

    struct ClassInfoEntry
    {
        ModuleID moduleId = 0;
        std::vector<ClassID> typeArgs;
    };

    struct ArrayClassEntry
    {
        ClassID elementClassId = 0;
        CorElementType elemType = ELEMENT_TYPE_CLASS;
        ULONG rank = 1;
    };

    std::atomic<ULONG> _refCount{1};
    std::unordered_map<FunctionID, FunctionInfoEntry> _functionInfos;
    std::unordered_map<ClassID, ClassInfoEntry> _classInfos;
    std::unordered_map<ClassID, ArrayClassEntry> _arrayClasses;
};
