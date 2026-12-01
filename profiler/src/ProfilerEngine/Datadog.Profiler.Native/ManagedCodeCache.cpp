// Unless explicitly stated otherwise all files in this repository are licensed under the Apache 2 License.
// This product includes software developed at Datadog (https://www.datadoghq.com/). Copyright 2022 Datadog, Inc.

#include "ManagedCodeCache.h"

#include "Configuration.h"
#include "CorProfilerArray.h"
#include "CounterMetric.h"
#include "HResultConverter.h"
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
#include "OpSysTools.h"

#include <atomic>
#include <unordered_map>

// PROF-16975 experiment: is GetCodeInfo2's result tied to the calling context?
namespace prof16975 {
thread_local bool t_inJitCallback = false;     // set by AddFunction (only called from JIT/ReJIT/DynamicMethod callbacks)
thread_local HRESULT t_lastCodeInfo2Hr = S_OK; // last GetCodeInfo2 HRESULT on this thread
std::mutex g_mutex;
std::unordered_map<FunctionID, HRESULT> g_callbackHr; // fid -> GetCodeInfo2 HRESULT seen inside a callback
std::atomic<int> g_logBudget{400};
bool CanLog() { return g_logBudget.fetch_sub(1, std::memory_order_relaxed) > 0; }
} // namespace prof16975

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
    if (functionId.has_value() && functionId.value() != InvalidFunctionId) {
        // We found a function id and we can add it synchronously to our cache.
        // Precompiled (R2R/NGEN) code is never dynamic: a dynamic method only exists at runtime.
        // Stay on GetCodeInfo2 here (useAllVersions=false): GetFunctionInfo runs on the
        // frame-resolution thread outside JIT/ReJIT callbacks, where GetCodeInfo4 must not be called.
        prof16975::t_lastCodeInfo2Hr = S_OK;
        AddFunctionImpl(functionId.value(), /*rejitId*/ 0, /*isDynamic*/ false, /*useAllVersions*/ false);
        if (FAILED(prof16975::t_lastCodeInfo2Hr) && prof16975::CanLog())
        {
            DiagnoseLazyCodeInfo2Failure(ip, functionId.value(), prof16975::t_lastCodeInfo2Hr);
        }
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
    prof16975::t_inJitCallback = true;
    if (rejitId == 0 && !isDynamic && _profilerInfo != nullptr)
    {
        // Same call as the lazy path, for the same FunctionID, but from inside the callback.
        // Tier-1/OSR JITCompilationFinished is raised for R2R methods too, so lazy-path fids can show up here.
        ULONG32 count = 0;
        HRESULT hr = _profilerInfo->GetCodeInfo2(functionId, 0, &count, nullptr);
        {
            std::lock_guard<std::mutex> lock(prof16975::g_mutex);
            prof16975::g_callbackHr[functionId] = hr;
        }
        if (FAILED(hr) && prof16975::CanLog())
        {
            Log::Info("[PROF-16975] GetCodeInfo2 caller=callback inCallback=1 tid=", OpSysTools::GetThreadId(),
                      " fid=0x", std::hex, functionId, std::dec, " hr=", HResultConverter::ToStringWithCode(hr));
        }
    }
    AddFunctionImpl(functionId, rejitId, isDynamic, /*useAllVersions*/ true);
    prof16975::t_inJitCallback = false;
}

void ManagedCodeCache::DiagnoseLazyCodeInfo2Failure(std::uintptr_t ip, FunctionID functionId, HRESULT hr)
{
    // Token / module / generic arity, to name the method and spot shared generics
    ClassID classId = 0;
    ModuleID moduleId = 0;
    mdToken token = 0;
    ULONG32 typeArgs = 0;
    HRESULT fiHr = _profilerInfo->GetFunctionInfo2(functionId, 0, &classId, &moduleId, &token, 0, &typeArgs, nullptr);

    // Did the tracer ReJIT this method (CallTarget)?
    ULONG rejitCount = 0;
    HRESULT rjHr = _profilerInfo->GetReJITIDs(functionId, 0, &rejitCount, nullptr);

    // Does any native code version exist, and does one of them contain the sampled IP?
    HRESULT nsHr = E_NOTIMPL;
    ULONG32 nbStarts = 0;
    int gci4Ok = 0;
    bool ipInVersion = false;
    if (_profilerInfo9 != nullptr)
    {
        UINT_PTR starts[16] = {};
        nsHr = _profilerInfo9->GetNativeCodeStartAddresses(functionId, 0, 16, &nbStarts, starts);
        for (ULONG32 i = 0; SUCCEEDED(nsHr) && i < std::min<ULONG32>(nbStarts, 16); i++)
        {
            COR_PRF_CODE_INFO infos[8] = {};
            ULONG32 nbInfos = 0;
            if (SUCCEEDED(_profilerInfo9->GetCodeInfo4(starts[i], 8, &nbInfos, infos)))
            {
                gci4Ok++;
                for (ULONG32 j = 0; j < std::min<ULONG32>(nbInfos, 8); j++)
                {
                    ipInVersion |= ip >= infos[j].startAddress && ip < infos[j].startAddress + infos[j].size;
                }
            }
        }
    }

    // Does the CLR still map the IP to the same FunctionID?
    FunctionID again = 0;
    HRESULT againHr = _profilerInfo->GetFunctionFromIP(reinterpret_cast<LPCBYTE>(ip), &again);

    HRESULT callbackHr = S_FALSE; // S_FALSE = this fid was never seen in a JIT callback
    {
        std::lock_guard<std::mutex> lock(prof16975::g_mutex);
        auto it = prof16975::g_callbackHr.find(functionId);
        if (it != prof16975::g_callbackHr.end())
        {
            callbackHr = it->second;
        }
    }

    Log::Info("[PROF-16975] GetCodeInfo2 caller=lazy inCallback=", prof16975::t_inJitCallback ? 1 : 0,
              " tid=", OpSysTools::GetThreadId(), " ip=0x", std::hex, ip, " fid=0x", functionId,
              " module=0x", moduleId, " token=0x", token, std::dec, " typeArgs=", typeArgs, " (", HResultConverter::ToStringWithCode(fiHr), ")",
              " hr=", HResultConverter::ToStringWithCode(hr),
              " callbackHr=", HResultConverter::ToStringWithCode(callbackHr),
              " rejitIds=", rejitCount, " (", HResultConverter::ToStringWithCode(rjHr), ")",
              " nativeStarts=", nbStarts, " (", HResultConverter::ToStringWithCode(nsHr), ")",
              " gci4Ok=", gci4Ok, " ipInVersion=", ipInVersion ? 1 : 0,
              " fromIpAgain=0x", std::hex, again, std::dec, " (", HResultConverter::ToStringWithCode(againHr), ")");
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

    // The write is performed synchronously. AddFunctionRangesToCache blocks the
    // profiler signals while it holds the writer locks, so the calling (managed)
    // thread cannot be interrupted into a signal handler that would try to take a
    // reader lock on the same mutex (which would otherwise deadlock).
    AddFunctionRangesToCache(std::move(ranges));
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
    auto moduleCodeRanges = GetModuleCodeRanges(moduleId);
    if (moduleCodeRanges.empty())
    {
        return;
    }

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

} // namespace

// Default native code version only (Tier 0 or ReadyToRun), via ICorProfilerInfo2::GetCodeInfo2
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
    prof16975::t_lastCodeInfo2Hr = codeInfos.hr;

    if (!codeInfos.Succeeded()) [[unlikely]]
    {
        _codeInfoFailureMetric->Incr();
        LogOnce(Debug, "ManagedCodeCache: GetCodeInfo2 failed for function id ", functionId, ": ", HResultConverter::ToStringWithCode(codeInfos.hr),
                ". Its native code may not be resolved to a managed frame (first failure only, see dotnet_managed_code_cache_code_info_failures).");
        return result;
    }

    result.reserve(codeInfos.items.size());
    AppendCodeRanges(result, codeInfos.items, functionId, isDynamic);
    return result;
}

std::vector<CodeRange> ManagedCodeCache::GetCodeRanges(FunctionID functionId, ReJITID rejitId, bool isDynamic, bool useAllVersions)
{
    auto fallback = [&]() {
        // A ReJIT version has no default (GetCodeInfo2) equivalent: nothing to fall back to
        return rejitId == 0 ? GetCodeRangesFromCodeInfo2(functionId, isDynamic) : std::vector<CodeRange>{};
    };

    // Each of these conditions is a permanent property of the runtime or of the function: it is
    // logged once, so the logs tell which native code versions can be missing from the cache.
    if (_profilerInfo9 == nullptr)
    {
        LogOnce(Info, "ManagedCodeCache: ICorProfilerInfo9 is not available, only the default native code version of each method is cached (GetCodeInfo2). "
                      "Code from other tiers (tier-1, OSR) and from ReJIT will not be resolved to a managed frame.");
        return fallback();
    }

    if (isDynamic || !useAllVersions)
    {
        return fallback();
    }

    CorProfilerArray<UINT_PTR, InlineCodeStarts> codeStartsBuffer;
    auto codeStarts = codeStartsBuffer.Query([&](ULONG32 cItems, ULONG32* pcItems, UINT_PTR* items) {
        return _profilerInfo9->GetNativeCodeStartAddresses(functionId, rejitId, cItems, pcItems, items);
    });

    if (!codeStarts.Succeeded())
    {
        _codeInfoFailureMetric->Incr();
        LogOnce(Warn, "ManagedCodeCache: GetNativeCodeStartAddresses failed for function id ", functionId, " (rejit id ", rejitId, "): ", HResultConverter::ToStringWithCode(codeStarts.hr),
                ". Its native code may not be resolved to a managed frame.");
        return fallback();
    }

    if (codeStarts.empty())
    {
        if (Log::IsDebugEnabled())
        {
            Log::Debug("ManagedCodeCache: GetNativeCodeStartAddresses returned no native code version for function id ", functionId, " (rejit id ", rejitId, ").");
        }
        return fallback();
    }

    std::vector<CodeRange> result;
    result.reserve(codeStarts.items.size() * 2);

    // Declared outside of the loop to reuse its heap buffer, if it was needed
    CorProfilerArray<COR_PRF_CODE_INFO, InlineCodeInfos> codeInfosBuffer;
    bool anyCodeInfo4Succeeded = false;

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

        anyCodeInfo4Succeeded = true;
        AppendCodeRanges(result, codeInfos.items, functionId, isDynamic);
    }

    if (result.empty() && !anyCodeInfo4Succeeded)
    {
        if (Log::IsDebugEnabled())
        {
            Log::Debug("ManagedCodeCache: GetCodeInfo4 failed for all the ", codeStarts.items.size(), " native code version(s) of function id ", functionId,
                       " (rejit id ", rejitId, "), falling back to GetCodeInfo2.");
        }
        return fallback();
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

void ManagedCodeCache::RemoveCodeRangesFromPage(std::vector<CodeRange>& ranges, const CodeRange& range)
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

void ManagedCodeCache::InsertCodeRange(const CodeRange& range)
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
