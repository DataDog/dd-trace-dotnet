// Unless explicitly stated otherwise all files in this repository are licensed under the Apache 2 License.
// This product includes software developed at Datadog (https://www.datadoghq.com/). Copyright 2022 Datadog, Inc.

#pragma once

#include <atomic>
#include <memory>
#include <mutex>
#include <optional>
#include <unordered_map>
#include <string>
#include <vector>
#include "IFrameStore.h"
#include "IDebugInfoStore.h"

#include "shared/src/native-src/com_ptr.h"

class IConfiguration;
class ManagedCodeCache;

class FrameStore : public IFrameStore
{
private:
    const std::string UnknownManagedFrame = "|lm:Unknown-Assembly |ns: |ct:Unknown-Type |cg: |fn:Unknown-Method |fg: |sg:(?)";
    const std::string UnknownManagedType = "|lm:Unknown-Assembly |ns: |ct:Unknown-Type |cg: ";
    const std::string UnknownManagedAssembly = "Unknown-Assembly";

private:
    class TypeDesc
    {
    public:
        std::string Assembly;
        std::string Namespace;
        std::string Type;
        std::string Parameters;
    };


// For tests, some IPs are not valid, so we need to fake them
// Since addresses less than 4K are not valid, we use them as fake IPs
public:
    static const uintptr_t FakeUnknownIP = 0;
    static const uintptr_t FakeLockContentionIP = 1;
    static const uintptr_t FakeAllocationIP = 2;
    static const uintptr_t UnknownFrameTypeIP = 3;
    // !!  If you add more fake IPs, update this and add new strings in FrameStore.cpp  !!
    static const uintptr_t MaxFakeIP = 4;

public:
    FrameStore(
        ICorProfilerInfo4* pCorProfilerInfo,
        IConfiguration* pConfiguration,
        IDebugInfoStore* pDebugInfoStore,
        ManagedCodeCache* pManagedCodeCache);

public:
    std::pair<bool, FrameInfoView> GetFrame(uintptr_t instructionPointer) override;
    static std::shared_ptr<const ManagedFrameText> CaptureFrame(ICorProfilerInfo4* info, FunctionID functionId, ModuleID debugModule, mdMethodDef token);
    bool GetTypeName(ClassID classId, std::string& name) override;
    bool GetTypeName(ClassID classId, std::string_view& name) override;

    // Memory measurement (IMemoryFootprintProvider)
    size_t GetMemorySize() const override;
    void LogMemoryBreakdown() const override;

private:
    explicit FrameStore(ICorProfilerInfo4* info);
    std::optional<std::pair<HRESULT, FunctionID>> GetFunctionFromIP(uintptr_t instructionPointer);

    bool GetFunctionInfo(
        FunctionID functionId,
        mdToken& mdTokenFunc,
        ClassID& classId,
        ModuleID& moduleId,
        ULONG32& genericParametersCount,
        std::unique_ptr<ClassID[]>& genericParameters
        );
    bool GetMetadataApi(ModuleID moduleId, FunctionID functionId, ComPtr<IMetaDataImport2>& pMetadataImport);
    std::tuple<ULONG, std::string, std::string, mdTypeDef> GetMethodName(
        FunctionID functionId,
        IMetaDataImport2* pMetadataImport,
        mdMethodDef mdTokenFunc,
        ULONG32 genericParametersCount,
        ClassID* genericParameters
        );
    bool BuildTypeDesc(
        IMetaDataImport2* pMetadataImport,
        ClassID classId,
        ModuleID moduleId,
        mdTypeDef mdTokenType,
        TypeDesc& typeDesc,
        bool isArray,
        const char* arraySuffix);
    bool GetTypeDesc(ClassID classId, TypeDesc*& typeDesc);
    bool GetCachedTypeDesc(ClassID classId, TypeDesc*& typeDesc);
    FrameInfoView GetManagedFrame(FunctionID functionId);
    std::pair <std::string_view, std::string_view> GetNativeFrame(uintptr_t instructionPointer);

public:   // global helpers
    static bool GetAssemblyName(ICorProfilerInfo4* pInfo, ModuleID moduleId, std::string& assemblyName);

    // Param rows are optional. Look up the signature position (1-based);
    // sequence zero, if present, describes the return value.
    template <typename Metadata>
    static bool TryGetParameterName(Metadata* metadata, mdMethodDef method, ULONG position, WCHAR (&name)[260])
    {
        mdParamDef param;
        ULONG sequence = 0;
        ULONG length = 0;
        return metadata->GetParamForMethodIndex(method, position, &param) == S_OK &&
               metadata->GetParamProps(param, nullptr, &sequence, name, 260, &length, nullptr, nullptr, nullptr, nullptr) == S_OK &&
               sequence == position && length > 1 && length <= 260 && name[length - 1] == 0;
    }
    // public for tests: decodes one element type from a signature blob and appends its name to builder
    PCCOR_SIGNATURE ParseElementType(
        IMetaDataImport* pMDImport,
        PCCOR_SIGNATURE signature,
        std::vector<std::string>& classTypeArgs,
        ClassID* methodTypeArgs,
        ULONG* elementType,
        std::stringstream& builder,
        mdToken* typeToken);

private:  // global helpers
    static void FixTrailingGeneric(WCHAR* name);
    static std::string GetTypeNameFromMetadata(IMetaDataImport2* pMetadata, mdTypeDef mdTokenType);
    static std::pair<std::string, std::string> GetTypeWithNamespace(
        IMetaDataImport2* pMetadata,
        mdTypeDef mdTokenType);
    static std::string FormatGenericTypeParameters(IMetaDataImport2* pMetadata, mdTypeDef mdTokenType);
    static std::string FormatGenericParameters(
        ICorProfilerInfo4* pInfo,
        ULONG32 numGenericTypeArgs,
        ClassID* genericTypeArgs);
    static std::tuple<std::string, std::string, std::string> GetManagedTypeName(
        ICorProfilerInfo4* pInfo,
        IMetaDataImport2* pMetadata,
        ModuleID moduleId,
        ClassID classId,
        mdTypeDef mdTokenType,
        bool isArray,
        const char* arraySuffix);
    std::string GetMethodSignature(
        ICorProfilerInfo4* pInfo,
        IMetaDataImport2* pMetadataImport,
        mdTypeDef mdTokenType,
        FunctionID functionId,
        mdMethodDef mdTokenFunc
        );
    static std::tuple<std::string, mdTypeDef, ULONG> GetMethodNameFromMetadata(
        IMetaDataImport2* pMetadataImport,
        mdMethodDef mdTokenFunc
        );
    static std::pair<std::string, std::string> GetManagedTypeName(ICorProfilerInfo4* pInfo, ClassID classId);
    static void ConcatUnknownGenericType(std::stringstream& builder);

private:
    struct MemoryStats
    {
        size_t baseSize;
        size_t methodsCacheSize;
        size_t methodsCount;
        size_t methodsBuckets;
        size_t typesCacheSize;
        size_t typesCount;
        size_t typesBuckets;
        size_t nativeFramesCacheSize;
        size_t nativeFramesCount;
        size_t nativeFramesBuckets;
        size_t fullTypeNamesCacheSize;
        size_t fullTypeNamesCount;
        size_t fullTypeNamesBuckets;

        size_t GetTotal() const
        {
            return baseSize + methodsCacheSize + typesCacheSize + nativeFramesCacheSize + fullTypeNamesCacheSize;
        }
    };

    MemoryStats ComputeMemoryStats() const;

    // Incremental memory tracking: track sum of all item sizes across all caches
    // Container overhead is calculated on-demand in GetMemorySize()
    mutable std::atomic<size_t> _cachedItemsSize;

private:
    struct FrameInfo
    {
    public:
        std::string ModuleName;
        std::string Frame;
        std::string_view Filename;
        std::uint32_t StartLine;

        operator FrameInfoView() const
        {
            return {ModuleName, Frame, Filename, StartLine};
        }
    };

    ICorProfilerInfo4* _pCorProfilerInfo;
    IDebugInfoStore* _pDebugInfoStore;

    // mutable to allow locking in const methods (e.g., GetMemorySize, LogMemoryBreakdown)
    mutable std::mutex _methodsLock;
    mutable std::mutex _nativeLock;

    // frame relate caches functions
    std::unordered_map<FunctionID, FrameInfo> _methods;
    mutable std::mutex _typesLock;
    std::unordered_map<ClassID, TypeDesc> _types;
    std::unordered_map<std::string, std::string> _framePerNativeModule;

    // for allocation recorder
    mutable std::mutex _fullTypeNamesLock;
    std::unordered_map<ClassID, std::string> _fullTypeNames;

    ManagedCodeCache* _pManagedCodeCache;
    // TODO: dump stats about caches size at the end of the application

    // TODO: would it be needed to have a cache (moduleId + mdTypeDef) -> TypeDesc?
};
