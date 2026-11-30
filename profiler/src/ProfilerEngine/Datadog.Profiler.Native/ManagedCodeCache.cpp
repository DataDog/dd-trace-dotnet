// Unless explicitly stated otherwise all files in this repository are licensed under the Apache 2 License.
// This product includes software developed at Datadog (https://www.datadoghq.com/). Copyright 2022 Datadog, Inc.

#include "ManagedCodeCache.h"

#include "Configuration.h"
#include "CounterMetric.h"
#include "MetricsRegistry.h"

#include <algorithm>
#include <chrono>
#include <set>
#include <variant>

#ifndef _WINDOWS
#include <pthread.h>
#include <signal.h>
#endif

#include "Log.h"

// Maximum time the signal-handler read path waits to acquire a cache lock
// before giving up and returning std::nullopt.
static constexpr auto SignalLockTimeout = std::chrono::microseconds(500);

namespace {

void AddUniqueModule(std::vector<ModuleID>& modules, ModuleID moduleId)
{
    if (moduleId != 0 && std::find(modules.begin(), modules.end(), moduleId) == modules.end())
    {
        modules.push_back(moduleId);
    }
}

// RAII guard that blocks the profiler signals (SIGPROF for the timer_create CPU
// profiler, SIGUSR1 for wall-time stack collection) for the duration of a cache
// write. This guarantees the writing thread cannot be interrupted by a profiler
// signal whose handler would try to acquire a reader lock on the same mutex,
// which would otherwise deadlock. The signals are deferred (not dropped) and
// delivered once the previous mask is restored.
class ScopedProfilerSignalBlocker
{
public:
#ifndef _WINDOWS
    ScopedProfilerSignalBlocker()
    {
        sigset_t toBlock;
        sigemptyset(&toBlock);
        sigaddset(&toBlock, SIGPROF);
        sigaddset(&toBlock, SIGUSR1);
        pthread_sigmask(SIG_BLOCK, &toBlock, &_previous);
    }

    ~ScopedProfilerSignalBlocker()
    {
        pthread_sigmask(SIG_SETMASK, &_previous, nullptr);
    }

private:
    sigset_t _previous;
#else
    ScopedProfilerSignalBlocker() = default;
    ~ScopedProfilerSignalBlocker() = default;
#endif

    ScopedProfilerSignalBlocker(const ScopedProfilerSignalBlocker&) = delete;
    ScopedProfilerSignalBlocker& operator=(const ScopedProfilerSignalBlocker&) = delete;
    ScopedProfilerSignalBlocker(ScopedProfilerSignalBlocker&&) = delete;
    ScopedProfilerSignalBlocker& operator=(ScopedProfilerSignalBlocker&&) = delete;
};

} // namespace

template <typename Container, typename Value>
std::optional<typename Container::value_type> FindRange(Container const& container, Value const& value)
{
    auto it = std::lower_bound(container.begin(), container.end(), value,
    [](const typename Container::value_type& range, const Value& value) -> bool {
        return range.startAddress <= value;
    });

    if (it == container.cbegin())
    {
        return std::nullopt;
    }

    --it;
    return it->contains(value) ? std::optional{*it} : std::nullopt;
}

// PE32 and PE64 have different optional headers, which complexify the logic to fetch them
// This struct contains the common fields between the two types of headers
struct IMAGE_NT_HEADERS_GENERIC
{
    DWORD Signature;
    IMAGE_FILE_HEADER FileHeader;
    WORD    Magic;
};

// HRESULT_FROM_WIN32(ERROR_INSUFFICIENT_BUFFER) = 0x8007007A
static constexpr HRESULT InsufficientBufferHr = static_cast<HRESULT>(0x8007007A);
#ifdef _WINDOWS
static_assert(InsufficientBufferHr == HRESULT_FROM_WIN32(ERROR_INSUFFICIENT_BUFFER),
              "InsufficientBufferHr must match HRESULT_FROM_WIN32(ERROR_INSUFFICIENT_BUFFER)");
#endif

ManagedCodeCache::ManagedCodeCache(ICorProfilerInfo9* pProfilerInfo, MetricsRegistry& metricsRegistry)
    : ManagedCodeCache(pProfilerInfo, pProfilerInfo, metricsRegistry)
{
}

ManagedCodeCache::ManagedCodeCache(ICorProfilerInfo4* pProfilerInfo, MetricsRegistry& metricsRegistry)
    : ManagedCodeCache(pProfilerInfo, nullptr, metricsRegistry)
{
}

ManagedCodeCache::ManagedCodeCache(ICorProfilerInfo4* pProfilerInfo, ICorProfilerInfo9* pProfilerInfo9, MetricsRegistry& metricsRegistry)
    : _profilerInfo(pProfilerInfo),
      _profilerInfo9(pProfilerInfo9),
      _lockFailureMetric(metricsRegistry.GetOrRegister<CounterMetric>("dotnet_managed_code_cache_lock_failures"))
{
}

bool ManagedCodeCache::Initialize()
{
    if (_profilerInfo == nullptr)
    {
        Log::Error("Failed to initialize ManagedCodeCache: profiler info interface is null");
        return false;
    }

    Log::Info("ManagedCodeCache initialized successfully");
    return true;
}

std::optional<bool> ManagedCodeCache::IsCodeInR2RModule(std::uintptr_t ip, bool signalSafe) const noexcept
{
    // IsCodeInR2RModule can be called in a signal handler or not.
    // If it's called in a signal handler, we use a time-based acquire so the
    // handler waits a bounded amount of time for a writer on another thread
    // instead of failing immediately (and never blocks indefinitely).
    // If it's called not in a signal handler, we use a plain blocking shared lock.
    auto moduleLock = [](CodeCacheMutex& mutex, bool signalSafe) {
        if (signalSafe)
        {
            return std::shared_lock<CodeCacheMutex>(mutex, SignalLockTimeout);
        }
        return std::shared_lock<CodeCacheMutex>(mutex);
    }(_modulesMutex, signalSafe);

    if (!moduleLock.owns_lock())
    {
        return std::nullopt;
    }

    auto moduleCodeRange = FindRange(_modulesCodeRanges, ip);
    if (!moduleCodeRange.has_value())
    {
        return {false};
    }

    if (moduleCodeRange->isRemoved)
    {
        // No print, can be called in a signal handler
        // LogOnce(Debug, "ManagedCodeCache::IsCodeInR2RModule: Module code range was removed for ip: 0x", std::hex, ip);
        return {false};
    }

    return {moduleCodeRange->contains(ip)};
}

// must not be called in a signal handler (GetFunctionFromIP is not signal-safe)
// nor by a managed thread (is that really a valid constraint?)
std::optional<ManagedCodeCache::FunctionInfo> ManagedCodeCache::GetFunctionInfo(std::uintptr_t ip) noexcept
{
    auto info = GetFunctionInfoImpl(ip);
    if (info.has_value())
    {
        return info;
    }

    // Level 2: Check if the IP is within a module code range

    auto isR2r = IsCodeInR2RModule(ip, false);
    // GetFunctionInfo is NOT signal-safe: we pass signalSafe=false, so
    // IsCodeInR2RModule takes the shared lock unconditionally and always
    // returns an engaged optional. The !has_value() guard below is defence
    // in depth in case IsCodeInR2RModule ever grows a new failure path.
    if (!isR2r.has_value() || !isR2r.value())
    {
        // if it has value `false`, just return InvalidFunctionId
        return FunctionInfo{InvalidFunctionId, false};
    }

    auto functionId = GetFunctionFromIP_Original(ip);
    if (functionId.has_value() && functionId.value() != InvalidFunctionId) {
        // We found a function id and we can add it synchronously to our cache.
        // Precompiled (R2R/NGEN) code is never dynamic: a dynamic method only exists at runtime.
        // Stay on GetCodeInfo2 here (useAllVersions=false): GetFunctionInfo runs on the
        // frame-resolution thread outside JIT/ReJIT callbacks, where GetCodeInfo4 must not be called.
        AddFunctionImpl(functionId.value(), /*rejitId*/ 0, /*isDynamic*/ false, /*useAllVersions*/ false);
        return FunctionInfo{functionId.value(), false};
    }
    // If we arrive here, it means that the call to GetFunctionFromIP_Original possibly crashed.
    // Possible reason: race against the CLR unloading the module containing the function.
    // On Windows, we catch the exception and return nullopt.
    // On Linux, we cannot do anything, we'll never get there.

    if (!functionId.has_value())
    {
        return std::nullopt;
    }
    return FunctionInfo{functionId.value(), false};
}

std::optional<FunctionID> ManagedCodeCache::GetFunctionFromIP_Original(std::uintptr_t ip) noexcept
{
    if (_profilerInfo == nullptr)
    {
        return std::optional<FunctionID>(InvalidFunctionId);
    }

    FunctionID functionId;

    // On Windows, the call to GetFunctionFromIP can crash:
    // We may end up in a situation where the module containing that symbol was just unloaded.
    // For linux, we use the custom GetFunctionFromIP based on the code cache

    // Cannot return while in __try/__except (compilation error)
    // We need a flag to know if an access violation exception was raised.
    bool wasAccessViolationRaised = false;
#ifdef _WINDOWS
    __try
    {
#endif
        if (SUCCEEDED(_profilerInfo->GetFunctionFromIP((LPCBYTE)ip, &functionId)))
        {
            return {functionId};
        }
#ifdef _WINDOWS
    }
    __except (EXCEPTION_EXECUTE_HANDLER)
    {
        // we could return a fake function id to display a good'ish callstack shape
        // add a metric ?
        wasAccessViolationRaised = true;
    }
#endif

    if (wasAccessViolationRaised)
    {
        return std::nullopt;
    }
    return std::optional<FunctionID>(InvalidFunctionId);
}

std::optional<ManagedCodeCache::FunctionInfo> ManagedCodeCache::GetFunctionInfoImpl(std::uintptr_t ip) const noexcept
{
    uint64_t page = GetPageNumber(static_cast<UINT_PTR>(ip));

    // Level 1: Find the page (shared lock on map structure)
    std::shared_lock<CodeCacheMutex> mapLock(_pagesMutex);
    auto pageIt = _pagesMap.find(page);
    if (pageIt == _pagesMap.end())
    {
        return std::nullopt;  // No code on this page
    }

    // Level 2: Binary search within the page's ranges (shared lock on page)
    std::shared_lock<CodeCacheMutex> pageLock(pageIt->second.lock);
    auto range = FindRange(pageIt->second.ranges, static_cast<UINT_PTR>(ip));

    if (range.has_value())
    {
        return FunctionInfo{range->functionId, range->isDynamic};
    }

    return std::nullopt;
}

// can be called in a signal handler
std::optional<bool> ManagedCodeCache::IsManaged(std::uintptr_t ip) const noexcept
{
    // Best effort to identify an instruction pointer. When called from a signal
    // handler, IsManagedImpl uses a time-based lock acquire (bounded wait) and
    // returns std::nullopt if a lock cannot be acquired within the timeout.
    auto result = IsManagedImpl(ip);
    if (!result.has_value())
    {
        // Lock could not be acquired within the timeout: record it. Incr() is an
        // atomic increment, so this is safe to call from a signal handler.
        _lockFailureMetric->Incr();
    }
    return result;
}

std::optional<bool> ManagedCodeCache::IsManagedImpl(std::uintptr_t ip) const noexcept
{
    uint64_t page = GetPageNumber(static_cast<UINT_PTR>(ip));
    
    {
        // Level 1: Find the page (shared lock on map structure)
        std::shared_lock<CodeCacheMutex> mapLock(_pagesMutex, SignalLockTimeout);
        if (!mapLock.owns_lock())
        {
            return std::nullopt;
        }
        auto pageIt = _pagesMap.find(page);
        if (pageIt != _pagesMap.end())
        {
            // Level 2: Binary search within the page's ranges (shared lock on page)
            std::shared_lock<CodeCacheMutex> pageLock(pageIt->second.lock, SignalLockTimeout);
            if (!pageLock.owns_lock())
            {
                return std::nullopt;
            }
            auto range = FindRange(pageIt->second.ranges, static_cast<UINT_PTR>(ip));
            if (range.has_value())
            {
                return std::optional{true};
            }
        }
    }

    // Page not found or IP not in any JIT-compiled range: check R2R modules
    return IsCodeInR2RModule(ip, true);
}

void ManagedCodeCache::AddFunction(FunctionID functionId, ReJITID rejitId, bool isDynamic)
{
    AddFunctionImpl(functionId, rejitId, isDynamic, /*useAllVersions*/ true);
}

void ManagedCodeCache::AddFunction(FunctionID functionId, bool isDynamic)
{
    AddFunction(functionId, /*rejitId*/ 0, isDynamic);
}

// Maybe rename this into OnJitCompilation
void ManagedCodeCache::AddFunctionImpl(FunctionID functionId, ReJITID rejitId, bool isDynamic, bool useAllVersions)
{
    auto ranges = GetCodeRanges(functionId, rejitId, isDynamic, useAllVersions);

    if (ranges.empty())
    {
        return;
    }

    std::vector<ModuleID> ownerModules;
    if (!isDynamic)
    {
        ownerModules = GetFunctionModules(functionId);
    }

    std::lock_guard<std::mutex> unloadIndexLock(_unloadIndexMutex);

    auto& pages = _functionPages[functionId];
    for (const auto& range : ranges)
    {
        const uint64_t startPage = GetPageNumber(range.startAddress);
        const uint64_t endPage = GetPageNumber(range.endAddress);
        for (uint64_t page = startPage; page <= endPage; ++page)
        {
            auto it = std::lower_bound(pages.begin(), pages.end(), page);
            if (it == pages.end() || *it != page)
            {
                pages.insert(it, page);
            }
        }
    }

    if (!ownerModules.empty())
    {
        auto& funcModules = _functionModules[functionId];
        for (ModuleID modId : ownerModules)
        {
            AddUniqueModule(funcModules, modId);
            _moduleFunctions[modId].insert(functionId);
        }
    }

    // The write is performed synchronously. AddFunctionRangesToCache blocks the
    // profiler signals while it holds the writer locks, so the calling (managed)
    // thread cannot be interrupted into a signal handler that would try to take a
    // reader lock on the same mutex (which would otherwise deadlock).
    AddFunctionRangesToCache(std::move(ranges));
}

void ManagedCodeCache::RemoveFunction(FunctionID functionId)
{
    std::lock_guard<std::mutex> unloadIndexLock(_unloadIndexMutex);

    auto pagesIt = _functionPages.find(functionId);
    if (pagesIt == _functionPages.end())
    {
        return;
    }

    std::vector<uint64_t> affectedPages = std::move(pagesIt->second);
    _functionPages.erase(pagesIt);

    auto fmIt = _functionModules.find(functionId);
    if (fmIt != _functionModules.end())
    {
        for (ModuleID modId : fmIt->second)
        {
            auto modIt = _moduleFunctions.find(modId);
            if (modIt != _moduleFunctions.end())
            {
                modIt->second.erase(functionId);
                if (modIt->second.empty())
                {
                    _moduleFunctions.erase(modIt);
                }
            }
        }
        _functionModules.erase(fmIt);
    }

    if (!affectedPages.empty())
    {
        std::unordered_set<FunctionID> singleFunc{functionId};
        EraseFunctionsFromPages(affectedPages, singleFunc);
    }
}

std::vector<ModuleID> ManagedCodeCache::GetFunctionModules(FunctionID functionId)
{
    std::vector<ModuleID> modules;
    if (_profilerInfo == nullptr)
    {
        return modules;
    }

    constexpr int MaxTypeArgDepth = 8;
    constexpr ULONG32 StackTypeArgsCapacity = 8;

    ClassID classId = 0;
    ModuleID moduleId = 0;
    ULONG32 numMethodTypeArgs = 0;

    HRESULT hr = _profilerInfo->GetFunctionInfo2(
        functionId,
        /*clrFrameInfo*/ 0,
        &classId,
        &moduleId,
        /*pToken*/ nullptr,
        /*cTypeArgs*/ 0,
        &numMethodTypeArgs,
        /*typeArgs*/ nullptr);

    if (FAILED(hr))
    {
        if (SUCCEEDED(_profilerInfo->GetFunctionInfo(functionId, &classId, &moduleId, nullptr)))
        {
            AddUniqueModule(modules, moduleId);
            if (classId != 0)
            {
                CollectClassModules(classId, /*depth*/ 0, modules);
            }
        }
        return modules;
    }

    AddUniqueModule(modules, moduleId);

    if (classId != 0)
    {
        CollectClassModules(classId, /*depth*/ 0, modules);
    }

    if (numMethodTypeArgs > 0)
    {
        ClassID stackArgs[StackTypeArgsCapacity];
        std::vector<ClassID> heapArgs;
        ClassID* argsPtr = stackArgs;
        ULONG32 capacity = StackTypeArgsCapacity;
        if (numMethodTypeArgs > StackTypeArgsCapacity)
        {
            heapArgs.resize(numMethodTypeArgs);
            argsPtr = heapArgs.data();
            capacity = numMethodTypeArgs;
        }

        ULONG32 fetchedArgs = 0;
        if (SUCCEEDED(_profilerInfo->GetFunctionInfo2(
                functionId, 0, nullptr, nullptr, nullptr, capacity, &fetchedArgs, argsPtr)))
        {
            const ULONG32 count = (std::min)(fetchedArgs, capacity);
            for (ULONG32 i = 0; i < count && count <= 1024; ++i)
            {
                if (argsPtr[i] != 0)
                {
                    CollectClassModules(argsPtr[i], /*depth*/ 0, modules);
                }
            }
        }
    }

    (void)MaxTypeArgDepth;
    return modules;
}

void ManagedCodeCache::CollectClassModules(ClassID classId, int depth, std::vector<ModuleID>& modules)
{
    constexpr int MaxTypeArgDepth = 8;
    constexpr ULONG32 StackTypeArgsCapacity = 8;

    if (classId == 0 || depth > MaxTypeArgDepth || _profilerInfo == nullptr)
    {
        return;
    }

    CorElementType baseElemType = ELEMENT_TYPE_END;
    ClassID baseClassId = 0;
    ULONG rank = 0;
    if (_profilerInfo->IsArrayClass(classId, &baseElemType, &baseClassId, &rank) == S_OK)
    {
        if (baseClassId != 0 && baseClassId != classId)
        {
            CollectClassModules(baseClassId, depth + 1, modules);
        }
        return;
    }

    ModuleID classModuleId = 0;
    ClassID parentClassId = 0;
    ULONG32 numClassTypeArgs = 0;
    HRESULT hr = _profilerInfo->GetClassIDInfo2(
        classId, &classModuleId, nullptr, &parentClassId, 0, &numClassTypeArgs, nullptr);
    if (FAILED(hr))
    {
        if (SUCCEEDED(_profilerInfo->GetClassIDInfo(classId, &classModuleId, nullptr)))
        {
            AddUniqueModule(modules, classModuleId);
        }
        return;
    }

    AddUniqueModule(modules, classModuleId);

    if (numClassTypeArgs > 0)
    {
        ClassID stackArgs[StackTypeArgsCapacity];
        std::vector<ClassID> heapArgs;
        ClassID* argsPtr = stackArgs;
        ULONG32 capacity = StackTypeArgsCapacity;
        if (numClassTypeArgs > StackTypeArgsCapacity)
        {
            heapArgs.resize(numClassTypeArgs);
            argsPtr = heapArgs.data();
            capacity = numClassTypeArgs;
        }

        ULONG32 fetchedArgs = 0;
        if (SUCCEEDED(_profilerInfo->GetClassIDInfo2(
                classId, nullptr, nullptr, nullptr, capacity, &fetchedArgs, argsPtr)))
        {
            const ULONG32 count = (std::min)(fetchedArgs, capacity);
            for (ULONG32 i = 0; i < count && count <= 1024; ++i)
            {
                if (argsPtr[i] != 0 && argsPtr[i] != classId)
                {
                    CollectClassModules(argsPtr[i], depth + 1, modules);
                }
            }
        }
    }
}

// Maybe rename this into OnModuleLoaded
void ManagedCodeCache::AddModule(ModuleID moduleId)
{
    auto moduleCodeRanges = GetModuleCodeRanges(moduleId);

    if (moduleCodeRanges.empty())
    {
        Log::Debug("ManagedCodeCache::AddModule: No module code ranges found for module id: ", moduleId);
        return;
    }

    if (Log::IsDebugEnabled())
    {
        std::stringstream ss;
        for (auto &range : moduleCodeRanges)
        {
            ss << std::hex << "Range: [0x" << range.startAddress << " - 0x" << range.endAddress  << "], " << std::endl;
        }
        Log::Debug("ManagedCodeCache::AddModule: Module code ranges for module id: ", moduleId, " are: ", ss.str());
    }

    // The write is performed synchronously. AddModuleRangesToCache blocks the
    // profiler signals while it holds the writer lock, so the calling (managed)
    // thread cannot be interrupted into a signal handler that would try to take a
    // reader lock on the same mutex (which would otherwise deadlock).
    AddModuleRangesToCache(std::move(moduleCodeRanges));
}

std::vector<FunctionID> ManagedCodeCache::RemoveModule(ModuleID moduleId)
{
    auto moduleCodeRanges = GetModuleCodeRanges(moduleId);
    if (!moduleCodeRanges.empty())
    {
        // Block profiler signals while holding the writer lock so this thread cannot
        // be interrupted into a signal handler that would deadlock on the same mutex.
        ScopedProfilerSignalBlocker signalBlocker;
        std::unique_lock<CodeCacheMutex> moduleLock(_modulesMutex);
        for (auto const& range : moduleCodeRanges)
        {
            auto it = std::find_if(_modulesCodeRanges.begin(), _modulesCodeRanges.end(),
             [&range](const ModuleCodeRange& r) {
                return r.startAddress == range.startAddress && r.endAddress == range.endAddress;
            });
            if (it != _modulesCodeRanges.end())
            {
                it->isRemoved = true;
            }
        }
    }

    std::vector<FunctionID> unloadedFunctions;
    std::lock_guard<std::mutex> unloadIndexLock(_unloadIndexMutex);

    auto modIt = _moduleFunctions.find(moduleId);
    if (modIt == _moduleFunctions.end())
    {
        return unloadedFunctions;
    }

    std::unordered_set<FunctionID> funcsToRemove = std::move(modIt->second);
    _moduleFunctions.erase(modIt);

    unloadedFunctions.reserve(funcsToRemove.size());
    std::vector<uint64_t> affectedPages;

    for (FunctionID funcId : funcsToRemove)
    {
        unloadedFunctions.push_back(funcId);

        auto pagesIt = _functionPages.find(funcId);
        if (pagesIt != _functionPages.end())
        {
            for (uint64_t page : pagesIt->second)
            {
                auto insertIt = std::lower_bound(affectedPages.begin(), affectedPages.end(), page);
                if (insertIt == affectedPages.end() || *insertIt != page)
                {
                    affectedPages.insert(insertIt, page);
                }
            }
            _functionPages.erase(pagesIt);
        }

        auto fmIt = _functionModules.find(funcId);
        if (fmIt != _functionModules.end())
        {
            for (ModuleID otherModId : fmIt->second)
            {
                if (otherModId == moduleId)
                {
                    continue;
                }
                auto otherIt = _moduleFunctions.find(otherModId);
                if (otherIt != _moduleFunctions.end())
                {
                    otherIt->second.erase(funcId);
                    if (otherIt->second.empty())
                    {
                        _moduleFunctions.erase(otherIt);
                    }
                }
            }
            _functionModules.erase(fmIt);
        }
    }

    if (!affectedPages.empty())
    {
        EraseFunctionsFromPages(affectedPages, funcsToRemove);
    }

    return unloadedFunctions;
}

void ManagedCodeCache::EraseFunctionsFromPages(
    const std::vector<uint64_t>& sortedPages,
    const std::unordered_set<FunctionID>& funcsToRemove)
{
    ScopedProfilerSignalBlocker signalBlocker;
    std::shared_lock<CodeCacheMutex> mapLock(_pagesMutex);

    std::vector<PagesMap::iterator> pageIters;
    std::vector<std::unique_lock<CodeCacheMutex>> pageLocks;
    pageIters.reserve(sortedPages.size());
    pageLocks.reserve(sortedPages.size());

    for (uint64_t page : sortedPages)
    {
        auto pageIt = _pagesMap.find(page);
        if (pageIt != _pagesMap.end())
        {
            pageIters.push_back(pageIt);
            pageLocks.emplace_back(pageIt->second.lock);
        }
    }

    for (auto pageIt : pageIters)
    {
        auto& ranges = pageIt->second.ranges;
        ranges.erase(
            std::remove_if(ranges.begin(), ranges.end(),
                [&funcsToRemove](const CodeRange& r) {
                    return funcsToRemove.find(r.functionId) != funcsToRemove.end();
                }),
            ranges.end());
    }
}

std::vector<CodeRange> ManagedCodeCache::GetCodeRangesV2(FunctionID functionId, bool isDynamic)
{
    std::vector<CodeRange> result;
    if (_profilerInfo == nullptr)
    {
        return result;
    }

    constexpr ULONG32 MAX_CODE_INFOS = 8;
    COR_PRF_CODE_INFO codeInfos[MAX_CODE_INFOS];
    ULONG32 nbCodeInfos = 0;

    // For each code version of the function, there are at most 2 code ranges:
    // hot and cold.
    // For safety, we pass MAX_CODE_INFOS(8), even though we know it's 2.
    HRESULT hr = _profilerInfo->GetCodeInfo2(functionId, MAX_CODE_INFOS, &nbCodeInfos, codeInfos);

    if (FAILED(hr) || nbCodeInfos == 0)
    {
        return result;  // No code ranges
    }

    const ULONG32 count = (std::min)(nbCodeInfos, MAX_CODE_INFOS);
    result.reserve(count);
    for (ULONG32 i = 0; i < count; i++)
    {
        if (codeInfos[i].size == 0)
        {
            continue;
        }
        result.emplace_back(
            codeInfos[i].startAddress,
            codeInfos[i].startAddress + codeInfos[i].size - 1,
            functionId,
            isDynamic);
    }

    return result;
}

std::vector<CodeRange> ManagedCodeCache::GetCodeRanges(FunctionID functionId, ReJITID rejitId, bool isDynamic, bool useAllVersions)
{
    if (_profilerInfo9 == nullptr || isDynamic || !useAllVersions)
    {
        return rejitId == 0 ? GetCodeRangesV2(functionId, isDynamic) : std::vector<CodeRange>{};
    }

    constexpr ULONG32 STACK_CODE_STARTS = 16;
    UINT_PTR stackCodeStarts[STACK_CODE_STARTS];
    ULONG32 nbCodeStarts = 0;

    HRESULT hr = _profilerInfo9->GetNativeCodeStartAddresses(
        functionId,
        rejitId,
        STACK_CODE_STARTS,
        &nbCodeStarts,
        stackCodeStarts);

    std::vector<UINT_PTR> heapCodeStarts;
    const UINT_PTR* codeStartsPtr = stackCodeStarts;
    ULONG32 codeStartsCount = 0;

    if (hr == InsufficientBufferHr || (SUCCEEDED(hr) && nbCodeStarts > STACK_CODE_STARTS))
    {
        if (nbCodeStarts > 0)
        {
            heapCodeStarts.resize(nbCodeStarts);
            nbCodeStarts = 0;
            hr = _profilerInfo9->GetNativeCodeStartAddresses(
                functionId,
                rejitId,
                static_cast<ULONG32>(heapCodeStarts.size()),
                &nbCodeStarts,
                heapCodeStarts.data());
            if (SUCCEEDED(hr))
            {
                codeStartsPtr = heapCodeStarts.data();
                codeStartsCount = (std::min)(nbCodeStarts, static_cast<ULONG32>(heapCodeStarts.size()));
            }
        }
    }
    else if (SUCCEEDED(hr))
    {
        codeStartsCount = (std::min)(nbCodeStarts, STACK_CODE_STARTS);
    }

    if (FAILED(hr) || codeStartsCount == 0)
    {
        return rejitId == 0 ? GetCodeRangesV2(functionId, isDynamic) : std::vector<CodeRange>{};
    }

    std::vector<CodeRange> result;
    result.reserve(codeStartsCount * 2);

    constexpr ULONG32 MAX_CODE_INFOS = 8;
    COR_PRF_CODE_INFO stackCodeInfos[MAX_CODE_INFOS];
    std::vector<COR_PRF_CODE_INFO> heapCodeInfos;
    bool anyCodeInfo4Succeeded = false;

    for (ULONG32 startIdx = 0; startIdx < codeStartsCount; ++startIdx)
    {
        const UINT_PTR codeStart = codeStartsPtr[startIdx];
        if (codeStart == 0)
        {
            continue;
        }

        ULONG32 nbCodeInfos = 0;
        HRESULT infoHr = _profilerInfo9->GetCodeInfo4(codeStart, MAX_CODE_INFOS, &nbCodeInfos, stackCodeInfos);

        const COR_PRF_CODE_INFO* codeInfosPtr = stackCodeInfos;
        ULONG32 codeInfosCount = 0;

        if (infoHr == InsufficientBufferHr || (SUCCEEDED(infoHr) && nbCodeInfos > MAX_CODE_INFOS))
        {
            if (nbCodeInfos > 0)
            {
                heapCodeInfos.resize(nbCodeInfos);
                nbCodeInfos = 0;
                infoHr = _profilerInfo9->GetCodeInfo4(
                    codeStart,
                    static_cast<ULONG32>(heapCodeInfos.size()),
                    &nbCodeInfos,
                    heapCodeInfos.data());
                if (SUCCEEDED(infoHr))
                {
                    codeInfosPtr = heapCodeInfos.data();
                    codeInfosCount = (std::min)(nbCodeInfos, static_cast<ULONG32>(heapCodeInfos.size()));
                }
            }
        }
        else if (SUCCEEDED(infoHr))
        {
            codeInfosCount = (std::min)(nbCodeInfos, MAX_CODE_INFOS);
        }

        if (FAILED(infoHr))
        {
            continue;
        }

        anyCodeInfo4Succeeded = true;
        for (ULONG32 i = 0; i < codeInfosCount; ++i)
        {
            if (codeInfosPtr[i].size == 0)
            {
                continue;
            }
            result.emplace_back(
                codeInfosPtr[i].startAddress,
                codeInfosPtr[i].startAddress + codeInfosPtr[i].size - 1,
                functionId,
                isDynamic);
        }
    }

    if (result.empty() && !anyCodeInfo4Succeeded && rejitId == 0)
    {
        return GetCodeRangesV2(functionId, isDynamic);
    }

    return result;
}

void ManagedCodeCache::UpsertCodeRangeInPage(std::vector<CodeRange>& ranges, const CodeRange& range)
{
    // Ranges in each page are kept sorted by startAddress and pairwise non-overlapping.
    auto it = std::lower_bound(ranges.begin(), ranges.end(), range);
    if (it != ranges.end() &&
        it->startAddress == range.startAddress &&
        it->endAddress == range.endAddress &&
        it->functionId == range.functionId &&
        it->isDynamic == range.isDynamic)
    {
        return;
    }

    // Find the contiguous span of existing ranges that overlap [range.startAddress, range.endAddress].
    auto firstOverlap = it;
    if (it != ranges.begin() && std::prev(it)->endAddress >= range.startAddress)
    {
        firstOverlap = std::prev(it);
    }

    auto lastOverlap = firstOverlap;
    while (lastOverlap != ranges.end() && lastOverlap->startAddress <= range.endAddress)
    {
        ++lastOverlap;
    }

    auto insertPos = (firstOverlap != lastOverlap) ? ranges.erase(firstOverlap, lastOverlap) : it;
    ranges.insert(insertPos, range);
}

void ManagedCodeCache::PurgeOverlappingRangesFromPage(std::vector<CodeRange>& ranges, const CodeRange& range)
{
    auto it = std::lower_bound(ranges.begin(), ranges.end(), range);
    auto firstOverlap = it;
    if (it != ranges.begin() && std::prev(it)->endAddress >= range.startAddress)
    {
        firstOverlap = std::prev(it);
    }

    auto lastOverlap = firstOverlap;
    while (lastOverlap != ranges.end() && lastOverlap->startAddress <= range.endAddress)
    {
        ++lastOverlap;
    }

    if (firstOverlap != lastOverlap)
    {
        ranges.erase(firstOverlap, lastOverlap);
    }
}

void ManagedCodeCache::InsertCodeRangeAcrossPages(const CodeRange& range)
{
    const uint64_t startPage = GetPageNumber(range.startAddress);
    const uint64_t endPage = GetPageNumber(range.endAddress);

    // Ensure all pages in [startPage, endPage] exist in _pagesMap before taking page locks.
    // Lock hierarchy: _pagesMutex -> PageEntry::lock in strictly ascending page order.
    bool missingPages = false;
    {
        std::shared_lock<CodeCacheMutex> mapLock(_pagesMutex);
        for (uint64_t page = startPage; page <= endPage; ++page)
        {
            if (_pagesMap.find(page) == _pagesMap.end())
            {
                missingPages = true;
                break;
            }
        }
    }

    if (missingPages)
    {
        std::unique_lock<CodeCacheMutex> mapWriteLock(_pagesMutex);
        for (uint64_t page = startPage; page <= endPage; ++page)
        {
            _pagesMap.try_emplace(page);
        }
    }

    std::shared_lock<CodeCacheMutex> mapLock(_pagesMutex);

    uint64_t minPage = startPage;
    uint64_t maxPage = endPage;

    std::vector<std::pair<uint64_t, PagesMap::iterator>> targetPages;
    std::vector<std::unique_lock<CodeCacheMutex>> pageLocks;

    while (true)
    {
        targetPages.clear();
        pageLocks.clear();

        const size_t spanCount = static_cast<size_t>(maxPage - minPage + 1);
        targetPages.reserve(spanCount);
        pageLocks.reserve(spanCount);

        for (uint64_t page = minPage; page <= maxPage; ++page)
        {
            auto pageIt = _pagesMap.find(page);
            if (pageIt != _pagesMap.end())
            {
                targetPages.emplace_back(page, pageIt);
                pageLocks.emplace_back(pageIt->second.lock);
            }
        }

        uint64_t neededMinPage = minPage;
        uint64_t neededMaxPage = maxPage;

        for (const auto& [page, pageIt] : targetPages)
        {
            if (page < startPage || page > endPage)
            {
                continue;
            }

            const auto& ranges = pageIt->second.ranges;
            auto it = std::lower_bound(ranges.begin(), ranges.end(), range);
            auto firstOverlap = it;
            if (it != ranges.begin() && std::prev(it)->endAddress >= range.startAddress)
            {
                firstOverlap = std::prev(it);
            }

            for (auto ov = firstOverlap; ov != ranges.end() && ov->startAddress <= range.endAddress; ++ov)
            {
                if (ov->startAddress == range.startAddress &&
                    ov->endAddress == range.endAddress &&
                    ov->functionId == range.functionId &&
                    ov->isDynamic == range.isDynamic)
                {
                    continue;
                }

                neededMinPage = (std::min)(neededMinPage, GetPageNumber(ov->startAddress));
                neededMaxPage = (std::max)(neededMaxPage, GetPageNumber(ov->endAddress));
            }
        }

        if (neededMinPage == minPage && neededMaxPage == maxPage)
        {
            break;
        }

        pageLocks.clear();
        minPage = neededMinPage;
        maxPage = neededMaxPage;
    }

    for (const auto& [page, pageIt] : targetPages)
    {
        if (page < startPage || page > endPage)
        {
            PurgeOverlappingRangesFromPage(pageIt->second.ranges, range);
        }
        else
        {
            UpsertCodeRangeInPage(pageIt->second.ranges, range);
        }
    }
}

void ManagedCodeCache::AddFunctionRangesToCache(std::vector<CodeRange> newRanges)
{
    // Block profiler signals for the whole write so this thread cannot be
    // interrupted into a signal handler that would deadlock on the same mutex.
    ScopedProfilerSignalBlocker signalBlocker;

    for (const auto& range : newRanges)
    {
        InsertCodeRangeAcrossPages(range);
    }
}

void ManagedCodeCache::AddModuleRangesToCache(std::vector<ModuleCodeRange> moduleCodeRanges)
{
    // Block profiler signals for the whole write so this thread cannot be
    // interrupted into a signal handler that would deadlock on the same mutex.
    ScopedProfilerSignalBlocker signalBlocker;

    std::unique_lock<CodeCacheMutex> moduleLock(_modulesMutex);
    for (const auto& moduleCodeRange : moduleCodeRanges)
    {
        auto insertPos = std::upper_bound(
            _modulesCodeRanges.begin(),
            _modulesCodeRanges.end(),
            moduleCodeRange,
            [](const ModuleCodeRange& range, const ModuleCodeRange& other) {
                return range.startAddress < other.startAddress;
            });
        _modulesCodeRanges.insert(insertPos, moduleCodeRange);
    }
}

std::vector<ModuleCodeRange> ManagedCodeCache::GetModuleCodeRanges(ModuleID moduleId)
{
    std::vector<ModuleCodeRange> result;
    if (_profilerInfo == nullptr)
    {
        return result;
    }

    UINT_PTR baseLoadAddress = 0;
    DWORD moduleFlags;
    HRESULT hr = _profilerInfo->GetModuleInfo2(
        moduleId, reinterpret_cast<LPCBYTE*>(&baseLoadAddress), 0, NULL, NULL, NULL, &moduleFlags);

    if (FAILED(hr))
        return result;

    // We only register NGEN/R2R modules
    if ((moduleFlags & COR_PRF_MODULE_NGEN) != COR_PRF_MODULE_NGEN)
        return result;

    result.reserve(2);

    // PE parsing
    auto dosHeader = reinterpret_cast<PIMAGE_DOS_HEADER>(baseLoadAddress);

    if (dosHeader->e_magic != IMAGE_DOS_SIGNATURE)
    {
        return result;
    }

    UINT_PTR ntHeadersAddress = baseLoadAddress + dosHeader->e_lfanew;
    auto ntHeaders = reinterpret_cast<IMAGE_NT_HEADERS_GENERIC*>(ntHeadersAddress);

    if (ntHeaders->Signature != IMAGE_NT_SIGNATURE)
    {
        return result;
    }

    UINT_PTR sectionHeaderAddress = ntHeadersAddress 
        + sizeof(DWORD) + sizeof(IMAGE_FILE_HEADER) 
        + ntHeaders->FileHeader.SizeOfOptionalHeader;

    auto sectionHeaders = reinterpret_cast<PIMAGE_SECTION_HEADER>(sectionHeaderAddress);

    for (int i = 0; i < ntHeaders->FileHeader.NumberOfSections; i++)
    {
        if (sectionHeaders[i].Characteristics & IMAGE_SCN_MEM_EXECUTE)
        {
            UINT_PTR codeStart = baseLoadAddress + sectionHeaders[i].VirtualAddress;
            UINT_PTR codeEnd = codeStart + sectionHeaders[i].Misc.VirtualSize - 1;
            result.emplace_back(codeStart, codeEnd);
        }
    }
    return result;
}
