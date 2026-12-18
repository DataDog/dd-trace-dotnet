// Unless explicitly stated otherwise all files in this repository are licensed under the Apache 2 License.
// This product includes software developed at Datadog (https://www.datadoghq.com/). Copyright 2022 Datadog, Inc.

#include "FrameStore.h"

#include "Log.h"
#include "ManagedCodeCache.h"
#include "ManagedFrameRepository.h"

#include <cassert>

FrameStore::FrameStore(ICorProfilerInfo4* pCorProfilerInfo,
    ManagedFrameRepository* pManagedFrameRepository,
    ManagedCodeCache* pManagedCodeCache) :
    _pCorProfilerInfo{pCorProfilerInfo},
    _pManagedFrameRepository{pManagedFrameRepository},
    _pManagedCodeCache{pManagedCodeCache}
{
    assert(_pManagedFrameRepository != nullptr);

    if (_pManagedCodeCache == nullptr)
    {
        Log::Info("FrameStore will not rely on ManagedCodeCache to resolve function IDs.");
    }
    else
    {
        Log::Info("FrameStore will rely on ManagedCodeCache to resolve function IDs.");
    }
}

std::optional<std::pair<HRESULT, FunctionID>> FrameStore::GetFunctionFromIP(uintptr_t instructionPointer)
{
    HRESULT hr;
    FunctionID functionId;

    // On Windows, the call to GetFunctionFromIP can crash:
    // We may end up in a situation where the module containing that symbol was just unloaded.
    // For linux, we do not have solution yet.
#ifdef _WINDOWS
    // Cannot return while in __try/__except (compilation error)
    // We need a flag to know if an access violation exception was raised.
    bool wasAccessViolationRaised = false;
    __try
    {
#endif
        hr = _pCorProfilerInfo->GetFunctionFromIP((LPCBYTE)instructionPointer, &functionId);
#ifdef _WINDOWS
    }
    __except (EXCEPTION_EXECUTE_HANDLER)
    {
        wasAccessViolationRaised = true;
    }

    if (wasAccessViolationRaised)
    {
        return std::nullopt;
    }
#endif

    return {{hr, functionId}};
}

std::pair<bool, FrameInfoView> FrameStore::GetFrame(uintptr_t instructionPointer)
{
    static const std::string NotResolvedModuleName("NotResolvedModule");
    static const std::string NotResolvedFrame("|lm:Unknown-Assembly |ns: |ct:Unknown-Type |cg: |fn:NotResolvedFrame |fg: |sg:(?)");
    static const std::string UnloadedModuleName("UnloadedModule");
    static const std::string FakeModuleName("FakeModule");

    static const std::string FakeContentionFrame("|lm:Unknown-Assembly |ns: |ct:Unknown-Type |cg: |fn:lock-contention |fg: |sg:(?)");
    static const std::string FakeAllocationFrame("|lm:Unknown-Assembly |ns: |ct:Unknown-Type |cg: |fn:allocation |fg: |sg:(?)");
    static const std::string UnknownFrameType("|lm:Unknown-Assembly |ns: |ct:Unknown-Type |cg: |fn:Unknown-Frame-Type |fg: |sg:(?)");

    // check for fake IPs used in tests
    if (instructionPointer < MaxFakeIP)
    {
        // switch/case does not support compile-time constants
        if (instructionPointer == FrameStore::FakeLockContentionIP)
        {
            return { true, {FakeModuleName, FakeContentionFrame, "", 0} };
        }
        else if (instructionPointer == FrameStore::FakeAllocationIP)
        {
            return { true, {FakeModuleName, FakeAllocationFrame, "", 0} };
        }
        else if (instructionPointer == FrameStore::UnknownFrameTypeIP)
        {
            // We log it only when it debug to identify truncated callstack
            // Example: during tests
            const auto recordFrame = Log::IsDebugEnabled();
            return { recordFrame, {FakeModuleName, UnknownFrameType, "", 0} };
        }
        else
        {
            return { true, {FakeModuleName, _pManagedFrameRepository->UnknownManagedFrame, "", 0} };
        }
    }

    HRESULT hr;
    std::optional<FunctionID> functionId;
    if (_pManagedCodeCache == nullptr)
    {
        std::optional<std::pair<HRESULT, FunctionID>> result = GetFunctionFromIP(instructionPointer);
        if (!result.has_value())
        {
            // Windows-only: GetFunctionFromIP was wrapped in __try/__except and caught an
            // SEH exception coming out of the CLR. Surface the frame as resolved
            // (isResolved=true) so the existing Windows pipeline keeps its placeholder
            // frame rather than silently dropping it.
            return {true, {NotResolvedModuleName, NotResolvedFrame, "", 0}};
        }
        std::tie(hr, functionId) = result.value();
        if (FAILED(hr))
        {
            // IP is not in managed ranges (native frame). Return isResolved=false so
            // RawSampleTransformer drops it from the final callstack.
            return {false, {NotResolvedModuleName, NotResolvedFrame, "", 0}};
        }
    }
    else
    {
        auto functionInfo = _pManagedCodeCache->GetFunctionInfo(instructionPointer);

        if (!functionInfo.has_value())
        {
            // Windows-only: the ICorProfilerInfo::GetFunctionFromIP call inside
            // ManagedCodeCache was wrapped in __try/__except and caught an SEH
            // exception from the CLR. Keep isResolved=true so the Windows pipeline
            // preserves the placeholder frame (legacy semantic).
            return {true, {NotResolvedModuleName, NotResolvedFrame, "", 0}};
        }

        if (functionInfo->FunctionId == ManagedCodeCache::InvalidFunctionId)
        {
            // IP is not in managed ranges (native frame). Return isResolved=false so
            // RawSampleTransformer drops it from the final callstack.
            return {false, {NotResolvedModuleName, NotResolvedFrame, "", 0}};
        }

        if (functionInfo->IsDynamic)
        {
            // Dynamic methods (IL stubs, DynamicMethod/LCG) have no metadata token,
            // so the metadata path below can never give them a name.
            // Return isResolved=false to drop the frame instead of showing a
            // misleading "unknown method" placeholder.
            return {false, {NotResolvedModuleName, NotResolvedFrame, "", 0}};
        }

        functionId = functionInfo->FunctionId;
    }

    auto frameInfo = _pManagedFrameRepository->GetManagedFrame(functionId.value());
    return {true, frameInfo};
}

bool FrameStore::GetTypeName(ClassID classId, std::string& name)
{
    return _pManagedFrameRepository->GetTypeName(classId, name);
}

bool FrameStore::GetTypeName(ClassID classId, std::string_view& name)
{
    return _pManagedFrameRepository->GetTypeName(classId, name);
}

size_t FrameStore::GetMemorySize() const
{
    size_t totalSize = sizeof(FrameStore) + _pManagedFrameRepository->GetMemorySize();
    {
        std::lock_guard<std::mutex> lock(_nativeLock);
        totalSize += _framePerNativeModule.bucket_count() * (sizeof(std::string) * 2 + sizeof(void*));
    }
    return totalSize;
}

void FrameStore::LogMemoryBreakdown() const
{
    auto stats = _pManagedFrameRepository->ComputeMemoryStats();
    size_t nativeFramesBuckets;
    size_t nativeFramesCount;
    size_t nativeFramesCacheSize;
    {
        std::lock_guard<std::mutex> lock(_nativeLock);
        nativeFramesBuckets = _framePerNativeModule.bucket_count();
        nativeFramesCount = _framePerNativeModule.size();
        nativeFramesCacheSize = nativeFramesBuckets * (sizeof(std::string) + sizeof(std::string) + sizeof(void*));
        for (const auto& [key, value] : _framePerNativeModule)
        {
            nativeFramesCacheSize += key.capacity();
            nativeFramesCacheSize += value.capacity();
        }
    }

    const auto total = sizeof(FrameStore) + stats.GetTotal() + nativeFramesCacheSize;
    Log::Debug("FrameStore Memory Breakdown:");
    Log::Debug("  Base object size:        ", sizeof(FrameStore) + stats.baseSize, " bytes");
    Log::Debug("  Methods cache:           ", stats.methodsCacheSize, " bytes (", stats.methodsCount, " entries, ", stats.methodsBuckets, " buckets)");
    Log::Debug("  Types cache:             ", stats.typesCacheSize, " bytes (", stats.typesCount, " entries, ", stats.typesBuckets, " buckets)");
    Log::Debug("  Native frames cache:     ", nativeFramesCacheSize, " bytes (", nativeFramesCount, " entries, ", nativeFramesBuckets, " buckets)");
    Log::Debug("  Full type names cache:   ", stats.fullTypeNamesCacheSize, " bytes (", stats.fullTypeNamesCount, " entries, ", stats.fullTypeNamesBuckets, " buckets)");
    Log::Debug("  Total memory:            ", total, " bytes (", (total / 1024.0), " KB)");
}
