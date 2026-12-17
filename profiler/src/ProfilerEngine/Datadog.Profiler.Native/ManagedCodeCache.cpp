// Unless explicitly stated otherwise all files in this repository are licensed under the Apache 2 License.
// This product includes software developed at Datadog (https://www.datadoghq.com/). Copyright 2022 Datadog, Inc.

#include "ManagedCodeCache.h"

#include "Configuration.h"
#include "CorProfilerArray.h"
#include "CounterMetric.h"
#include "HResultConverter.h"
#include "ManagedFrameResolver.h"
#include "MetricsRegistry.h"

#include <algorithm>
#include <chrono>
#include <mutex>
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
      _lockFailureMetric(metricsRegistry.GetOrRegister<CounterMetric>("dotnet_managed_code_cache_lock_failures")),
      _codeInfoFailureMetric(metricsRegistry.GetOrRegister<CounterMetric>("dotnet_managed_code_cache_code_info_failures"))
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
    if (functionId.has_value() && functionId.value() != InvalidFunctionId)
    {
        // We found a function id and we can add it synchronously to our cache.
        // Precompiled (R2R/NGEN) code is never dynamic.
        auto ranges = GetCodeRangesFromCodeInfo2(functionId.value(), /*isDynamic*/ false);
        if (ranges.empty())
        {
            // On .NET 5-10, R2R P/Invoke stubs (NDirectMethodDesc) have no NativeCodeSlot,
            // so GetCodeInfo2 returns CORPROF_E_FUNCTION_NOT_COMPILED even though
            // GetFunctionFromIP resolved `ip`. Cache [ip, ip] to avoid repeated CLR calls.
            const auto exactIp = static_cast<UINT_PTR>(ip);
            ranges.emplace_back(exactIp, exactIp, functionId.value(), /*isDynamic*/ false);
        }
        AddFunctionRangesToCache(std::move(ranges));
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

    if (!range)
    {
        return std::nullopt;
    }
    if (range->metadataUnavailable)
    {
        return FunctionInfo{range->functionId, false, false, {}, true};
    }
    if (!range->useSnapshot)
    {
        return FunctionInfo{range->functionId, range->isDynamic};
    }

    // Pin the text, never the CLR ID. A concurrent unload can erase the
    // snapshot without waiting for the sample to finish using its strings.
    pageLock.unlock();
    mapLock.unlock();
    std::shared_lock lock(_modulesMutex);
    auto it = _snapshots.find(range->startAddress);
    if (it == _snapshots.end())
    {
        return FunctionInfo{range->functionId, false, true};
    }
    return FunctionInfo{range->functionId, false, false, it->second.text};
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

ManagedCodeCache::PendingJit::PendingJit(ManagedCodeCache& cache) : cache(cache)
{
    ScopedProfilerSignalBlocker blocker;
    std::unique_lock lock(cache._modulesMutex);
    cache._pendingJits.push_back(this);
}

ManagedCodeCache::PendingJit::~PendingJit()
{
    ScopedProfilerSignalBlocker blocker;
    std::unique_lock lock(cache._modulesMutex);
    std::erase(cache._pendingJits, this);
}

// Follow the visible generic argument graph once per ClassID. A missing
// ClassID (e.g. a shared class on .NET 8) is not evidence of any owner.
std::vector<ModuleID> ManagedCodeCache::GetDependencies(ModuleID module, ClassID type, std::vector<ClassID> work)
{
    std::vector<ModuleID> modules{module};
    work.push_back(type);
    std::unordered_set<ClassID> seen;
    while (!work.empty())
    {
        auto current = work.back();
        work.pop_back();
        if (current == 0 || !seen.insert(current).second)
        {
            continue;
        }
        ModuleID owner = 0;
        ULONG32 count = 0;
        if (FAILED(_profilerInfo->GetClassIDInfo2(current, &owner, nullptr, nullptr, 0, &count, nullptr)))
        {
            continue;
        }
        if (owner && std::find(modules.begin(), modules.end(), owner) == modules.end())
        {
            modules.push_back(owner);
        }
        if (count)
        {
            auto offset = work.size();
            work.resize(offset + count);
            if (FAILED(_profilerInfo->GetClassIDInfo2(current, &owner, nullptr, nullptr, count, &count, work.data() + offset)))
            {
                work.resize(offset);
            }
        }
    }
    return modules;
}

void ManagedCodeCache::PublishJit(FunctionID functionId, std::vector<CodeRange>& ranges)
{
    // On CoreCLR, the prestub frame roots the method's loader allocator.
    // Check overlapping unloads as well: a recycled ModuleID must not turn
    // an old lookup into a lazy publication for a different module.
    PendingJit pending(*this);
    ManagedFrameResolver resolver(_profilerInfo);
    ManagedFrameResolver::Method method{functionId};
    if (!resolver.GetFunctionInfo(method))
    {
        // No owner to check. Retain recognition without retrying this ID or
        // replacing newer code when an unload interrupted the lookup.
        ScopedProfilerSignalBlocker blocker;
        std::shared_lock lock(_modulesMutex);
        for (auto& range : ranges)
        {
            range.metadataUnavailable = true;
            InsertCodeRange(range, !pending.unloaded.empty());
        }
        return;
    }

    bool stableDefinition;
    {
        std::shared_lock lock(_modulesMutex);
        if (pending.unloaded.contains(method.Module))
        {
            return;
        }
        stableDefinition = _nonCollectibleModules.contains(method.Module);
    }

    // The definition alone is insufficient: List<S>.Add lives in CoreLib
    // but its native code can disappear with a collectible value type S.
    ModuleID classModule = 0;
    ULONG32 classArgs = 0;
    bool plain = method.Type != 0 && SUCCEEDED(_profilerInfo->GetClassIDInfo2(method.Type, &classModule, nullptr, nullptr, 0, &classArgs, nullptr)) &&
                 classModule == method.Module && classArgs == 0 && method.ArgumentCount == 0;
    Snapshot snapshot;
    if (!plain || !stableDefinition)
    {
        auto args = resolver.GetMethodArguments(method);
        snapshot.modules = GetDependencies(method.Module, classArgs ? method.Type : 0, args);
        {
            std::shared_lock lock(_modulesMutex);
            for (auto owner : snapshot.modules)
            {
                if (pending.unloaded.contains(owner))
                {
                    return;
                }
            }
        }
        auto text = resolver.Resolve(method, args);
        if (!text)
        {
            text.emplace(ManagedFrameResolver::UnknownManagedAssembly, ManagedFrameResolver::UnknownManagedFrame);
        }
        // Only a permanent definition is safe for a later debug lookup.
        text->DebugModule = stableDefinition ? method.Module : 0;
        text->DebugMethod = method.Token;
        snapshot.text = std::make_shared<ManagedFrameText>(std::move(*text));
    }

    ScopedProfilerSignalBlocker blocker;
    std::unique_lock lock(_modulesMutex);
    if (pending.unloaded.contains(method.Module) ||
        std::any_of(snapshot.modules.begin(), snapshot.modules.end(), [&](auto id) { return pending.unloaded.contains(id); }))
    {
        return;
    }
    _snapshotModules.insert(snapshot.modules.begin(), snapshot.modules.end());
    for (auto& range : ranges)
    {
        if (snapshot.text)
        {
            range.useSnapshot = true;
            _snapshots.insert_or_assign(range.startAddress, snapshot);
        }
        InsertCodeRange(range);
    }
}

void ManagedCodeCache::AddFunction(FunctionID functionId, ReJITID rejitId, bool isDynamic)
{
    auto ranges = GetCodeRanges(functionId, rejitId, isDynamic);

    if (ranges.empty())
    {
        return;
    }

    if (isDynamic)
    {
        AddFunctionRangesToCache(std::move(ranges));
    }
    else
    {
        PublishJit(functionId, ranges);
    }
}

void ManagedCodeCache::AddFunction(FunctionID functionId, bool isDynamic)
{
    AddFunction(functionId, /*rejitId*/ 0, isDynamic);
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

void ManagedCodeCache::RemoveModule(ModuleID moduleId)
{
    // Block profiler signals while holding the writer lock so this thread cannot
    // be interrupted into a signal handler that would deadlock on the same mutex.
    ScopedProfilerSignalBlocker signalBlocker;
    std::unique_lock<CodeCacheMutex> moduleLock(_modulesMutex);
    for (auto pending : _pendingJits)
    {
        pending->unloaded.insert(moduleId);
    }
    _nonCollectibleModules.erase(moduleId);
    if (_snapshotModules.erase(moduleId))
    {
        std::erase_if(_snapshots, [moduleId](auto const& entry) {
            auto const& modules = entry.second.modules;
            return std::find(modules.begin(), modules.end(), moduleId) != modules.end();
        });
    }
    for (auto& range : _modulesCodeRanges)
    {
        if (range.moduleId == moduleId)
        {
            range.isRemoved = true;
        }
    }
}

namespace {

// For each native code version of a function, there are at most 2 code ranges: hot and cold.
// The inline buffers below are sized with a margin; more ranges are still handled (heap retry).
constexpr ULONG32 InlineCodeInfos = 8;
constexpr ULONG32 InlineCodeStarts = 16;

// Appends one CodeRange per non-empty COR_PRF_CODE_INFO
void AppendCodeRanges(std::vector<CodeRange>& ranges, shared::span<const COR_PRF_CODE_INFO> codeInfos, FunctionID functionId, bool isDynamic)
{
    for (const auto& codeInfo : codeInfos)
    {
        if (codeInfo.size == 0)
        {
            continue;
        }
        ranges.emplace_back(
            codeInfo.startAddress,
            codeInfo.startAddress + codeInfo.size - 1,
            functionId,
            isDynamic);
    }
}

// Ranges in a page are sorted by startAddress and pairwise non-overlapping.
// Returns the contiguous [first, last) subrange overlapping [range.startAddress, range.endAddress]
// (when empty, `first` is the sorted insertion position for `range`).
template <typename Ranges>
auto FindOverlappingRanges(Ranges& ranges, const CodeRange& range)
{
    auto it = std::lower_bound(ranges.begin(), ranges.end(), range);
    auto first = it;
    if (it != ranges.begin() && std::prev(it)->endAddress >= range.startAddress)
    {
        first = std::prev(it);
    }

    auto last = first;
    while (last != ranges.end() && last->startAddress <= range.endAddress)
    {
        ++last;
    }

    return std::make_pair(first, last);
}

} // namespace

// Initial native code version only (initial JIT, R2R/NGen, or dynamic method), via ICorProfilerInfo2::GetCodeInfo2
std::vector<CodeRange> ManagedCodeCache::GetCodeRangesFromCodeInfo2(FunctionID functionId, bool isDynamic)
{
    std::vector<CodeRange> result;
    if (_profilerInfo == nullptr)
    {
        return result;
    }

    CorProfilerArray<COR_PRF_CODE_INFO, InlineCodeInfos> codeInfosBuffer;
    auto codeInfos = codeInfosBuffer.Query([&](ULONG32 cItems, ULONG32* pcItems, COR_PRF_CODE_INFO* items) {
        return _profilerInfo->GetCodeInfo2(functionId, cItems, pcItems, items);
    });

    if (!codeInfos.Succeeded()) [[unlikely]]
    {
        _codeInfoFailureMetric->Incr();
        LogOnce(Debug, "ManagedCodeCache: GetCodeInfo2 failed for function id ", functionId, ": ", HResultConverter::ToStringWithCode(codeInfos.hr),
                " (first failure only, see dotnet_managed_code_cache_code_info_failures).");
        return result;
    }

    result.reserve(codeInfos.items.size());
    AppendCodeRanges(result, codeInfos.items, functionId, isDynamic);
    return result;
}

// All native code versions (Tier 0, Tier 1, OSR, ReJIT), via ICorProfilerInfo9
std::vector<CodeRange> ManagedCodeCache::GetCodeRangesFromCodeInfo4(FunctionID functionId, ReJITID rejitId)
{
    CorProfilerArray<UINT_PTR, InlineCodeStarts> codeStartsBuffer;
    auto codeStarts = codeStartsBuffer.Query([&](ULONG32 cItems, ULONG32* pcItems, UINT_PTR* items) {
        return _profilerInfo9->GetNativeCodeStartAddresses(functionId, rejitId, cItems, pcItems, items);
    });

    if (!codeStarts.Succeeded())
    {
        _codeInfoFailureMetric->Incr();
        LogOnce(Warn, "ManagedCodeCache: GetNativeCodeStartAddresses failed for function id ", functionId, " (rejit id ", rejitId, "): ", HResultConverter::ToStringWithCode(codeStarts.hr),
                ". Its native code may not be resolved to a managed frame.");
        return {};
    }

    if (codeStarts.empty())
    {
        if (Log::IsDebugEnabled())
        {
            Log::Debug("ManagedCodeCache: GetNativeCodeStartAddresses returned no native code version for function id ", functionId, " (rejit id ", rejitId, ").");
        }
        return {};
    }

    std::vector<CodeRange> result;
    result.reserve(codeStarts.items.size() * 2);

    // Declared outside of the loop to reuse its heap buffer, if it was needed
    CorProfilerArray<COR_PRF_CODE_INFO, InlineCodeInfos> codeInfosBuffer;

    for (const UINT_PTR codeStart : codeStarts.items)
    {
        if (codeStart == 0)
        {
            continue;
        }

        auto codeInfos = codeInfosBuffer.Query([&](ULONG32 cItems, ULONG32* pcItems, COR_PRF_CODE_INFO* items) {
            return _profilerInfo9->GetCodeInfo4(codeStart, cItems, pcItems, items);
        });

        if (!codeInfos.Succeeded())
        {
            // This native code version will be missing from the cache
            _codeInfoFailureMetric->Incr();
            LogOnce(Warn, "ManagedCodeCache: GetCodeInfo4 failed for function id ", functionId, " (rejit id ", rejitId, ", code start 0x", std::hex, codeStart, std::dec, "): ", HResultConverter::ToStringWithCode(codeInfos.hr),
                    ". This native code version may not be resolved to a managed frame.");
            continue;
        }

        AppendCodeRanges(result, codeInfos.items, functionId, /*isDynamic*/ false);
    }

    if (result.empty() && Log::IsDebugEnabled())
    {
        Log::Debug("ManagedCodeCache: no non-empty code range returned by GetCodeInfo4 for the ", codeStarts.items.size(), " native code version(s) of function id ", functionId,
                   " (rejit id ", rejitId, ").");
    }

    return result;
}

std::vector<CodeRange> ManagedCodeCache::GetCodeRanges(FunctionID functionId, ReJITID rejitId, bool isDynamic)
{
    if (_profilerInfo9 == nullptr)
    {
        LogOnce(Info, "ManagedCodeCache: ICorProfilerInfo9 is not available, only the default native code version of each method is cached (GetCodeInfo2). "
                      "Code from other tiers (tier-1, OSR) and from ReJIT will not be resolved to a managed frame.");
    }
    else if (!isDynamic)
    {
        auto ranges = GetCodeRangesFromCodeInfo4(functionId, rejitId);
        if (!ranges.empty())
        {
            return ranges;
        }
    }

    // A ReJIT version has no default (GetCodeInfo2) equivalent: nothing to fall back to
    return rejitId == 0 ? GetCodeRangesFromCodeInfo2(functionId, isDynamic) : std::vector<CodeRange>{};
}

void ManagedCodeCache::UpsertCodeRangeInPage(std::vector<CodeRange>& ranges, const CodeRange& range)
{
    auto [firstOverlap, lastOverlap] = FindOverlappingRanges(ranges, range);
    if (firstOverlap != lastOverlap && *firstOverlap == range)
    {
        return;
    }

    auto insertPos = (firstOverlap != lastOverlap) ? ranges.erase(firstOverlap, lastOverlap) : firstOverlap;
    ranges.insert(insertPos, range);
}

void ManagedCodeCache::RemoveCodeRangesFromPage(std::vector<CodeRange>& ranges, const CodeRange& range)
{
    auto [firstOverlap, lastOverlap] = FindOverlappingRanges(ranges, range);
    if (firstOverlap != lastOverlap)
    {
        ranges.erase(firstOverlap, lastOverlap);
    }
}

// Returns the existing pages that inserting `range` can modify, write-locked: the locks are released when the
// returned object is destroyed.
//
// These are the pages of `range`, and the pages of the cached ranges that overlap it. A range is stored
// in every page it touches, so a stale overlapping range (address reuse) that extends beyond the pages of
// `range` has to be removed from those pages too: otherwise they would keep a fragment of it.
//
// The page locks are taken in ascending page order, to avoid deadlocks between writers. Adding a page
// below the ones already locked is only possible by releasing everything and locking again from the
// lowest page, hence the loop. The span of pages only grows, so the loop ends.
//
// Preconditions: the caller holds _pagesMutex (shared, so that the pages stay in the map), and all the
// pages of `range` exist.
ManagedCodeCache::LockedPages ManagedCodeCache::GetPagesAffectedByInsertion(const CodeRange& range)
{
    const uint64_t startPage = GetPageNumber(range.startAddress);
    const uint64_t endPage = GetPageNumber(range.endAddress);

    uint64_t minPage = startPage;
    uint64_t maxPage = endPage;

    LockedPages locked;

    while (true)
    {
        locked.pages.clear();
        locked.locks.clear();

        const size_t spanCount = static_cast<size_t>(maxPage - minPage + 1);
        locked.pages.reserve(spanCount);
        locked.locks.reserve(spanCount);

        for (uint64_t page = minPage; page <= maxPage; ++page)
        {
            auto pageIt = _pagesMap.find(page);
            if (pageIt != _pagesMap.end())
            {
                locked.pages.emplace_back(page, pageIt);
                locked.locks.emplace_back(pageIt->second.lock);
            }
        }

        // Look for overlapping ranges in the pages of `range`: an overlapping range is stored in at
        // least one of them. Grow the span to the pages of the overlapping ranges.
        uint64_t neededMinPage = minPage;
        uint64_t neededMaxPage = maxPage;

        for (const auto& [page, pageIt] : locked.pages)
        {
            if (page < startPage || page > endPage)
            {
                continue;
            }

            auto [firstOverlap, lastOverlap] = FindOverlappingRanges(pageIt->second.ranges, range);
            for (auto ov = firstOverlap; ov != lastOverlap; ++ov)
            {
                if (*ov == range)
                {
                    continue;
                }

                neededMinPage = (std::min)(neededMinPage, GetPageNumber(ov->startAddress));
                neededMaxPage = (std::max)(neededMaxPage, GetPageNumber(ov->endAddress));
            }
        }

        // we reach stability so stop the loop
        if (neededMinPage == minPage && neededMaxPage == maxPage)
        {
            return locked;
        }

        locked.locks.clear();
        minPage = neededMinPage;
        maxPage = neededMaxPage;
    }
}

void ManagedCodeCache::InsertCodeRange(const CodeRange& range, bool preserveExisting)
{
    const uint64_t startPage = GetPageNumber(range.startAddress);
    const uint64_t endPage = GetPageNumber(range.endAddress);

    // Ensure all pages in [startPage, endPage] exist in _pagesMap before taking page locks.
    {
        std::unique_lock<CodeCacheMutex> mapWriteLock(_pagesMutex);
        for (uint64_t page = startPage; page <= endPage; ++page)
        {
            _pagesMap.try_emplace(page);
        }
    }

    std::shared_lock<CodeCacheMutex> mapLock(_pagesMutex);

    // All the page locks are held until the end of the function: the pages are updated as a whole.
    LockedPages affectedPages = GetPagesAffectedByInsertion(range);

    if (preserveExisting)
    {
        for (const auto& [page, pageIt] : affectedPages.pages)
        {
            auto [first, last] = FindOverlappingRanges(pageIt->second.ranges, range);
            if (first != last)
            {
                return;
            }
        }
    }

    for (const auto& [page, pageIt] : affectedPages.pages)
    {
        if (page < startPage || page > endPage)
        {
            RemoveCodeRangesFromPage(pageIt->second.ranges, range);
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
        InsertCodeRange(range);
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
    DWORD moduleFlags = 0;
    HRESULT hr = _profilerInfo->GetModuleInfo2(
        moduleId, reinterpret_cast<LPCBYTE*>(&baseLoadAddress), 0, NULL, NULL, NULL, &moduleFlags);

    if (FAILED(hr) || (moduleFlags & COR_PRF_MODULE_COLLECTIBLE))
        return result;

    {
        ScopedProfilerSignalBlocker blocker;
        std::unique_lock lock(_modulesMutex);
        _nonCollectibleModules.insert(moduleId);
    }

    // We only register NGEN/R2R modules
    if (baseLoadAddress == 0 || (moduleFlags & COR_PRF_MODULE_NGEN) != COR_PRF_MODULE_NGEN)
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
            result.emplace_back(codeStart, codeEnd, false, moduleId);
        }
    }
    return result;
}
