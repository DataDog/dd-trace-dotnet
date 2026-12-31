// Unless explicitly stated otherwise all files in this repository are licensed under the Apache 2 License.
// This product includes software developed at Datadog (https://www.datadoghq.com/). Copyright 2022 Datadog, Inc.

#pragma once

#include "ManagedFrameText.h"
#include "shared/src/native-src/com_ptr.h"
#include "shared/src/native-src/dd_span.hpp"

#include <optional>
#include <sstream>
#include <tuple>
#include <vector>

// A resolver borrows the profiler interface only. All CLR IDs are local to
// the caller's resolution; JIT callbacks never populate the worker caches.
class ManagedFrameResolver
{
public:
    explicit ManagedFrameResolver(ICorProfilerInfo4* info) : _pCorProfilerInfo(info) {}

    struct Method
    {
        FunctionID Id;
        ClassID Type = 0;
        ModuleID Module = 0;
        mdToken Token = mdTokenNil;
        ULONG32 ArgumentCount = 0;
    };

    struct TypeDesc
    {
        std::string Assembly;
        std::string Namespace;
        std::string Type;
        std::string Parameters;

        std::string FullName() const;
    };

    static constexpr const char* UnknownManagedFrame = "|lm:Unknown-Assembly |ns: |ct:Unknown-Type |cg: |fn:Unknown-Method |fg: |sg:(?)";
    static constexpr const char* UnknownManagedAssembly = "Unknown-Assembly";

    // Split the initial query from formatting so the cache can classify the
    // method and check for an overlapping unload before making more CLR calls.
    bool GetFunctionInfo(Method& method);
    std::vector<ClassID> GetMethodArguments(const Method& method);
    std::optional<ManagedFrameText> Resolve(const Method& method, const std::vector<ClassID>& args, const TypeDesc* cachedType = nullptr);
    bool ResolveType(ClassID classId, TypeDesc& typeDesc);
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

    // Public for tests: decode one element type and append its name to builder.
    PCCOR_SIGNATURE ParseElementType(
        IMetaDataImport* pMDImport,
        PCCOR_SIGNATURE signature,
        const std::vector<std::string>& classTypeArgs,
        shared::span<const ClassID> methodTypeArgs,
        ULONG* elementType,
        std::stringstream& builder,
        mdToken* typeToken);

private:
    ICorProfilerInfo4* _pCorProfilerInfo;

    bool GetMetadataApi(ModuleID moduleId, FunctionID functionId, ComPtr<IMetaDataImport2>& pMetadataImport);
    std::tuple<ULONG, std::string, std::string, mdTypeDef> GetMethodName(
        IMetaDataImport2* pMetadataImport,
        mdMethodDef mdTokenFunc,
        const std::vector<ClassID>& genericParameters);
    bool BuildTypeDesc(
        IMetaDataImport2* pMetadataImport,
        ClassID classId,
        ModuleID moduleId,
        mdTypeDef mdTokenType,
        TypeDesc& typeDesc,
        bool isArray,
        const char* arraySuffix);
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
    std::string GetMethodSignature(IMetaDataImport2* metadata, mdTypeDef type, const Method& method, shared::span<const ClassID> methodTypeArgs);
    static std::tuple<std::string, mdTypeDef, ULONG> GetMethodNameFromMetadata(
        IMetaDataImport2* pMetadataImport,
        mdMethodDef mdTokenFunc);
    static std::pair<std::string, std::string> GetManagedTypeName(ICorProfilerInfo4* pInfo, ClassID classId);
    static void ConcatUnknownGenericType(std::stringstream& builder);
};
