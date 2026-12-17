// Unless explicitly stated otherwise all files in this repository are licensed under the Apache 2 License.
// This product includes software developed at Datadog (https://www.datadoghq.com/). Copyright 2022 Datadog, Inc.

#pragma once

#include <atomic>
#include <memory>
#include <mutex>
#include <optional>
#include <unordered_map>
#include <string>
#include "IFrameStore.h"
#include "IDebugInfoStore.h"
#include "ManagedFrameResolver.h"

class IConfiguration;
class ManagedCodeCache;

class FrameStore : public IFrameStore
{
private:
    using TypeDesc = ManagedFrameResolver::TypeDesc;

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
    bool GetTypeName(ClassID classId, std::string& name) override;
    bool GetTypeName(ClassID classId, std::string_view& name) override;

    // Memory measurement (IMemoryFootprintProvider)
    size_t GetMemorySize() const override;
    void LogMemoryBreakdown() const override;

private:
    std::optional<std::pair<HRESULT, FunctionID>> GetFunctionFromIP(uintptr_t instructionPointer);

    bool GetTypeDesc(ClassID classId, TypeDesc*& typeDesc);
    bool GetCachedTypeDesc(ClassID classId, TypeDesc*& typeDesc);
    FrameInfoView GetManagedFrame(FunctionID functionId);
    std::pair <std::string_view, std::string_view> GetNativeFrame(uintptr_t instructionPointer);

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
