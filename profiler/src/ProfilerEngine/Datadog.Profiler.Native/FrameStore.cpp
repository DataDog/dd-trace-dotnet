// Unless explicitly stated otherwise all files in this repository are licensed under the Apache 2 License.
// This product includes software developed at Datadog (https://www.datadoghq.com/). Copyright 2022 Datadog, Inc.

#include "FrameStore.h"

#include "Log.h"
#include "ManagedCodeCache.h"

FrameStore::FrameStore(ICorProfilerInfo4* pCorProfilerInfo,
    IConfiguration* pConfiguration,
    IDebugInfoStore* debugInfoStore,
    ManagedCodeCache* pManagedCodeCache) :
    _pCorProfilerInfo{pCorProfilerInfo},
    _pDebugInfoStore{debugInfoStore},
    _pManagedCodeCache{pManagedCodeCache},
    _cachedItemsSize(0)
{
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
    static const std::string UnloadedFrame("|lm:Unknown-Assembly |ns: |ct:Unknown-Type |cg: |fn:UnloadedFrame |fg: |sg:(?)");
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
            return { true, {FakeModuleName, ManagedFrameResolver::UnknownManagedFrame, "", 0} };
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

        if (functionInfo->IsUnavailable)
        {
            return {true, {NotResolvedModuleName, NotResolvedFrame, {}, 0}};
        }
        if (functionInfo->IsUnloaded)
        {
            return {true, {UnloadedModuleName, UnloadedFrame, {}, 0}};
        }
        if (auto text = functionInfo->Snapshot)
        {
            auto debug = text->DebugModule && text->DebugMethod && _pDebugInfoStore
                           ? _pDebugInfoStore->Get(text->DebugModule, text->DebugMethod)
                           : SymbolDebugInfo{};
            return {true, {text->ModuleName, text->Frame, debug.File, debug.StartLine, text}};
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

    auto frameInfo = GetManagedFrame(functionId.value());
    return {true, frameInfo};
}

FrameInfoView FrameStore::GetManagedFrame(FunctionID functionId)
{
    {
        std::lock_guard<std::mutex> lock(_methodsLock);

        // Look into the cache first
        auto element = _methods.find(functionId);
        if (element != _methods.end())
        {
            return element->second;
        }
    }

    ManagedFrameResolver resolver(_pCorProfilerInfo);
    ManagedFrameResolver::Method method{functionId};
    if (!resolver.GetFunctionInfo(method))
    {
        return {ManagedFrameResolver::UnknownManagedAssembly, ManagedFrameResolver::UnknownManagedFrame, {}, 0};
    }

    TypeDesc* type = nullptr;
    GetCachedTypeDesc(method.Type, type);
    auto text = resolver.Resolve(method, resolver.GetMethodArguments(method), type);
    if (!text)
    {
        return {ManagedFrameResolver::UnknownManagedAssembly, ManagedFrameResolver::UnknownManagedFrame, {}, 0};
    }

    auto debug = text->DebugModule && _pDebugInfoStore ? _pDebugInfoStore->Get(text->DebugModule, text->DebugMethod) : SymbolDebugInfo{};
    std::lock_guard<std::mutex> lock(_methodsLock);
    auto [it, inserted] = _methods.emplace(functionId, FrameInfo{std::move(text->ModuleName), std::move(text->Frame), debug.File, debug.StartLine});
    if (inserted)
    {
        _cachedItemsSize.fetch_add(it->second.ModuleName.capacity() + it->second.Frame.capacity(), std::memory_order_relaxed);
    }
    return it->second;
}

bool FrameStore::GetTypeName(ClassID classId, std::string& name)
{
    TypeDesc* pTypeDesc = nullptr;
    if (!GetTypeDesc(classId, pTypeDesc))
    {
        return false;
    }

    name = pTypeDesc->FullName();
    return true;
}

// FOR ALLOCATIONS RECORDER ONLY
//
// This method is supposed to return a string_view over a string in the types cache
// It is used by the allocations recorder to avoid duplicating type name strings
// For example if 4 instances of MyType are allocated, the string_view for these 4 allocations
// will point to the same "MyType" string.
// This is why it is needed to get a pointer to the TypeDesc held by the cache
bool FrameStore::GetTypeName(ClassID classId, std::string_view& name)
{
    std::lock_guard<std::mutex> lock(_fullTypeNamesLock);

    auto typeEntry = _fullTypeNames.find(classId);
    if (typeEntry != _fullTypeNames.end())
    {
        // ensure that the string_view is pointing to the string in the cache
        name = {typeEntry->second.data(), typeEntry->second.size()};
        return true;
    }

    TypeDesc* pTypeDesc = nullptr;
    if (!GetTypeDesc(classId, pTypeDesc))
    {
        return false;
    }

    // ensure that the string_view is pointing to the string in the cache
    auto& entry = _fullTypeNames[classId];
    entry = pTypeDesc->Type + pTypeDesc->Parameters;
    name = {entry.data(), entry.size()};

    // Incrementally track item size
    _cachedItemsSize.fetch_add(entry.capacity(), std::memory_order_relaxed);

    return true;
}

bool FrameStore::GetCachedTypeDesc(ClassID classId, TypeDesc*& typeDesc)
{
    if (classId != 0)
    {
        std::lock_guard<std::mutex> lock(_typesLock);

        auto typeEntry = _types.find(classId);
        if (typeEntry != _types.end())
        {
            typeDesc = &typeEntry->second;
            return true;
        }
    }

    return false;
}

bool FrameStore::GetTypeDesc(ClassID classId, TypeDesc*& pTypeDesc)
{
    if (GetCachedTypeDesc(classId, pTypeDesc))
    {
        return true;
    }

    TypeDesc type;
    if (!ManagedFrameResolver(_pCorProfilerInfo).ResolveType(classId, type))
    {
        return false;
    }

    std::lock_guard<std::mutex> lock(_typesLock);
    auto [it, inserted] = _types.emplace(classId, std::move(type));
    pTypeDesc = &it->second;
    if (inserted)
    {
        size_t itemSize = pTypeDesc->Assembly.capacity() + pTypeDesc->Namespace.capacity() +
                          pTypeDesc->Type.capacity() + pTypeDesc->Parameters.capacity();
        _cachedItemsSize.fetch_add(itemSize, std::memory_order_relaxed);
    }
    return true;
}

FrameStore::MemoryStats FrameStore::ComputeMemoryStats() const
{
    MemoryStats stats{};
    stats.baseSize = sizeof(FrameStore);

    // Calculate memory for _methods cache
    {
        std::lock_guard<std::mutex> lock(_methodsLock);
        stats.methodsBuckets = _methods.bucket_count();
        stats.methodsCount = _methods.size();
        stats.methodsCacheSize = stats.methodsBuckets * (sizeof(FunctionID) + sizeof(FrameInfo) + sizeof(void*));
        for (const auto& [key, frameInfo] : _methods)
        {
            stats.methodsCacheSize += frameInfo.ModuleName.capacity();
            stats.methodsCacheSize += frameInfo.Frame.capacity();
            // Filename is a string_view, no additional memory
        }
    }

    // Calculate memory for _types cache
    {
        std::lock_guard<std::mutex> lock(_typesLock);
        stats.typesBuckets = _types.bucket_count();
        stats.typesCount = _types.size();
        stats.typesCacheSize = stats.typesBuckets * (sizeof(ClassID) + sizeof(TypeDesc) + sizeof(void*));
        for (const auto& [key, typeDesc] : _types)
        {
            stats.typesCacheSize += typeDesc.Assembly.capacity();
            stats.typesCacheSize += typeDesc.Namespace.capacity();
            stats.typesCacheSize += typeDesc.Type.capacity();
            stats.typesCacheSize += typeDesc.Parameters.capacity();
        }
    }

    // Calculate memory for _framePerNativeModule cache
    {
        std::lock_guard<std::mutex> lock(_nativeLock);
        stats.nativeFramesBuckets = _framePerNativeModule.bucket_count();
        stats.nativeFramesCount = _framePerNativeModule.size();
        stats.nativeFramesCacheSize = stats.nativeFramesBuckets * (sizeof(std::string) + sizeof(std::string) + sizeof(void*));
        for (const auto& [key, value] : _framePerNativeModule)
        {
            stats.nativeFramesCacheSize += key.capacity();
            stats.nativeFramesCacheSize += value.capacity();
        }
    }

    // Calculate memory for _fullTypeNames cache
    {
        std::lock_guard<std::mutex> lock(_fullTypeNamesLock);
        stats.fullTypeNamesBuckets = _fullTypeNames.bucket_count();
        stats.fullTypeNamesCount = _fullTypeNames.size();
        stats.fullTypeNamesCacheSize = stats.fullTypeNamesBuckets * (sizeof(ClassID) + sizeof(std::string) + sizeof(void*));
        for (const auto& [key, value] : _fullTypeNames)
        {
            stats.fullTypeNamesCacheSize += value.capacity();
        }
    }

    return stats;
}

size_t FrameStore::GetMemorySize() const
{
    size_t totalSize = sizeof(FrameStore);

    // Calculate container overhead on-demand
    {
        std::lock_guard<std::mutex> lock(_methodsLock);
        totalSize += _methods.bucket_count() * (sizeof(FunctionID) + sizeof(FrameInfo) + sizeof(void*));
    }

    {
        std::lock_guard<std::mutex> lock(_typesLock);
        totalSize += _types.bucket_count() * (sizeof(ClassID) + sizeof(TypeDesc) + sizeof(void*));
    }

    {
        std::lock_guard<std::mutex> lock(_nativeLock);
        totalSize += _framePerNativeModule.bucket_count() * (sizeof(std::string) * 2 + sizeof(void*));
    }

    {
        std::lock_guard<std::mutex> lock(_fullTypeNamesLock);
        totalSize += _fullTypeNames.bucket_count() * (sizeof(ClassID) + sizeof(std::string) + sizeof(void*));
    }

    // Add cached items size (updated incrementally at add time)
    totalSize += _cachedItemsSize.load(std::memory_order_relaxed);

    return totalSize;
}

void FrameStore::LogMemoryBreakdown() const
{
    auto stats = ComputeMemoryStats();

    Log::Debug("FrameStore Memory Breakdown:");
    Log::Debug("  Base object size:        ", stats.baseSize, " bytes");
    Log::Debug("  Methods cache:           ", stats.methodsCacheSize, " bytes (", stats.methodsCount, " entries, ", stats.methodsBuckets, " buckets)");
    Log::Debug("  Types cache:             ", stats.typesCacheSize, " bytes (", stats.typesCount, " entries, ", stats.typesBuckets, " buckets)");
    Log::Debug("  Native frames cache:     ", stats.nativeFramesCacheSize, " bytes (", stats.nativeFramesCount, " entries, ", stats.nativeFramesBuckets, " buckets)");
    Log::Debug("  Full type names cache:   ", stats.fullTypeNamesCacheSize, " bytes (", stats.fullTypeNamesCount, " entries, ", stats.fullTypeNamesBuckets, " buckets)");
    Log::Debug("  Total memory:            ", stats.GetTotal(), " bytes (", (stats.GetTotal() / 1024.0), " KB)");
}
