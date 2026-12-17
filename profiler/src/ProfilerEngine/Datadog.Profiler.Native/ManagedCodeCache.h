// Unless explicitly stated otherwise all files in this repository are licensed under the Apache 2 License.
// This product includes software developed at Datadog (https://www.datadoghq.com/). Copyright 2022 Datadog, Inc.

#pragma once

#include <atomic>
#include <cstddef>
#include <memory>
#include <string>
#include <vector>
#include <unordered_map>
#include <unordered_set>
#include <optional>
#include <shared_mutex>
#include <mutex>
#include <set>
#include <algorithm>


#include "cor.h"
#include "corprof.h"

#ifndef _WINDOWS
#include "ReaderWriterSpinningMutex.hpp"
#endif

class CounterMetric;
class MetricsRegistry;

// The cache read paths can run inside the profiler's signal handlers (SIGPROF for
// the timer_create CPU profiler, SIGUSR1 for wall-time stack collection). The timed
// acquire of std::shared_timed_mutex lowers to pthread_rwlock_timedrdlock, which
// POSIX does not list as async-signal-safe. ReaderWriterSpinningMutex implements the
// same SharedTimedMutex requirements using only atomics, so it can be used with
// std::shared_lock/std::unique_lock unchanged.
// Windows has no signal-based sampling, so the standard type is used there.
#ifdef _WINDOWS
using CodeCacheMutex = std::shared_timed_mutex;
#else
using CodeCacheMutex = ReaderWriterSpinningMutex;
#endif

// Represents a single contiguous code range
struct CodeRange {
    UINT_PTR startAddress = 0;
    UINT_PTR endAddress = 0;  // Inclusive
    FunctionID functionId = 0;
    // true when the range was registered from DynamicMethodJITCompilationFinished
    // (IL stubs, DynamicMethod/LCG)
    bool isDynamic = false;
    // Never pass this range's FunctionID to the CLR outside the JIT callback.
    bool useSnapshot = false;
    bool metadataUnavailable = false;

    // For binary search
    bool operator<(const CodeRange& other) const {
        return startAddress < other.startAddress;
    }

    bool operator==(const CodeRange& other) const = default;

    // Check if IP is within this range
    bool contains(UINT_PTR ip) const {
        return ip >= startAddress && ip <= endAddress;
    }
};


struct ModuleCodeRange {
    UINT_PTR startAddress = 0;
    UINT_PTR endAddress = 0; // Inclusive
    bool isRemoved = false;
    ModuleID moduleId = 0;
    // For binary search
    bool operator<(const ModuleCodeRange& other) const {
        return startAddress < other.startAddress;
    }
    
    // Check if IP is within this range
    bool contains(std::uintptr_t ip) const {
        return ip >= startAddress && ip <= endAddress;
    }
};

class IConfiguration;

struct ManagedFrameText
{
    std::string ModuleName;
    std::string Frame;
    // Only a noncollectible definition can be used for deferred PDB lookup.
    ModuleID DebugModule = 0;
    mdMethodDef DebugMethod = mdMethodDefNil;
};

// Thread-safe cache for managed code address ranges
//
// STRATEGY: Event-Driven Multi-Version Caching
// ============================================
// Tier 1, OSR, and ReJIT native code versions live in explicit
// NativeCodeVersionNode entries in the CLR and do NOT update
// MethodDesc::GetNativeCode(). Consequently, ICorProfilerInfo2::GetCodeInfo2
// only ever returns the initial native code version (initial JIT or R2R/NGen).
//
// Therefore, on .NET Core 2.1+ (when ICorProfilerInfo9 is available), during
// JITCompilationFinished and ReJITCompilationFinished we query
// ICorProfilerInfo9::GetNativeCodeStartAddresses(functionId, rejitId, ...)
// followed by ICorProfilerInfo9::GetCodeInfo4(codeStart, ...) to cache every
// native code version (Tier 0, Tier 1, OSR, and ReJIT). In CoreCLR (.NET 6),
// GetCodeInfo4 is declared GC_TRIGGERS (kP2EETriggers, matching the Microsoft
// docs), but the only helper it calls (GetCodeInfoFromCodeStart) is declared
// GC_NOTRIGGER (and GetCodeInfo4 itself was updated to GC_NOTRIGGER in newer
// CoreCLR).
//
// Dynamic methods (DynamicMethodJITCompilationFinished), the R2R fallback path
// in GetFunctionInfo (outside callbacks, where synchronous GetCodeInfo4 returns
// CORPROF_E_UNSUPPORTED_CALL_SEQUENCE), and runtimes without ICorProfilerInfo9
// (.NET Framework 4.x) use GetCodeInfo2. On .NET 5-10, GetCodeInfo2 fails with
// CORPROF_E_FUNCTION_NOT_COMPILED for precompiled R2R P/Invoke stubs
// (NDirectMethodDesc has no NativeCodeSlot); GetFunctionInfo then caches the
// sampled [ip, ip] point range from GetFunctionFromIP so repeated samples at
// that IP hit the cache.
//
// .NET Framework limitation: ICorProfilerInfo9 is unavailable on .NET Framework
// (max is ICorProfilerInfo8 in 4.7.2+), so regular JIT/NGen methods work via
// GetCodeInfo2, but ReJIT ranges are not cached. To support ReJIT on .NET
// Framework, fall back to ICorProfilerInfo4::GetCodeInfo3(functionId, rejitId)
// inside ReJITCompilationFinished only (it is synchronous and declared
// GC_TRIGGERS / kP2EETriggers).
//
// Exact duplicate ranges (e.g. Tier 0 re-reported alongside Tier 1) are
// skipped, while overlapping ranges are replaced on insert when an address is
// reused by a later JIT compilation. Unloaded JIT and dynamic-method ranges
// are not evicted on unload; they remain cached until overwritten on address
// reuse.
class ManagedCodeCache {
public:
    static constexpr FunctionID InvalidFunctionId = -1;

    struct FunctionInfo {
        FunctionID FunctionId;
        bool IsDynamic;
        bool IsUnloaded = false;
        std::shared_ptr<const ManagedFrameText> Snapshot = {};
        bool IsUnavailable = false;
    };

    ManagedCodeCache(ICorProfilerInfo9* pProfilerInfo, MetricsRegistry& metricsRegistry);
    ManagedCodeCache(ICorProfilerInfo4* pProfilerInfo, MetricsRegistry& metricsRegistry);
    ManagedCodeCache(std::nullptr_t, MetricsRegistry& metricsRegistry) = delete;
    ~ManagedCodeCache() = default;

    ManagedCodeCache(const ManagedCodeCache&) = delete;
    ManagedCodeCache& operator=(const ManagedCodeCache&) = delete;
    ManagedCodeCache(ManagedCodeCache&&) = delete;
    ManagedCodeCache& operator=(ManagedCodeCache&&) = delete;

    // Signal-safe lookup methods (no allocation)
    [[nodiscard]] std::optional<bool> IsManaged(std::uintptr_t ip) const noexcept;

    // Not signal-safe
    [[nodiscard]] std::optional<FunctionInfo> GetFunctionInfo(std::uintptr_t ip) noexcept;

    // isDynamic is true only when called from DynamicMethodJITCompilationFinished
    void AddFunction(FunctionID functionId, ReJITID rejitId, bool isDynamic);
    void AddFunction(FunctionID functionId, bool isDynamic);
    void AddModule(ModuleID moduleId);
    void RemoveModule(ModuleID moduleId);

    bool Initialize();

private:
    // Each page has its own data + lock for fine-grained concurrency
    struct PageEntry {
        std::vector<CodeRange> ranges;  // Sorted by startAddress
        mutable CodeCacheMutex lock;  // Reader-writer lock (timed for signal-handler reads)
        
        PageEntry() = default;
        
        // Needed for map operations (can't copy mutex)
        PageEntry(PageEntry&& other) noexcept 
            : ranges(std::move(other.ranges)) {}
        
        PageEntry& operator=(PageEntry&& other) noexcept {
            ranges = std::move(other.ranges);
            return *this;
        }
        
        // Delete copy operations
        PageEntry(const PageEntry&) = delete;
        PageEntry& operator=(const PageEntry&) = delete;
    };
        
    using PagesMap = std::unordered_map<uint64_t, PageEntry>;

    // Partition address space into 64KB pages for faster lookup
    static constexpr size_t PAGE_SHIFT = 16;  // 64KB pages (size = 1ULL << 16 = 65536)
    
    // Helper: Get page number for an address
    static uint64_t GetPageNumber(UINT_PTR address) {
        return address >> PAGE_SHIFT;
    }
    
    // Query the runtime for code ranges for all native versions (when ICorProfilerInfo9 is available
    // and !isDynamic) or fall back to GetCodeInfo2 (when rejitId == 0).
    std::vector<CodeRange> GetCodeRanges(FunctionID functionId, ReJITID rejitId, bool isDynamic);
    std::vector<CodeRange> GetCodeRangesFromCodeInfo4(FunctionID functionId, ReJITID rejitId);
    std::vector<CodeRange> GetCodeRangesFromCodeInfo2(FunctionID functionId, bool isDynamic);
    
    // Append new ranges to the cache, skipping exact duplicates and replacing
    // stale overlapping ranges on address reuse.
    void AddFunctionRangesToCache(std::vector<CodeRange> newRanges);

    // Existing pages, in ascending order, and their locks (same order).
    struct LockedPages {
        std::vector<std::pair<uint64_t, PagesMap::iterator>> pages;
        std::vector<std::unique_lock<CodeCacheMutex>> locks;
    };

    LockedPages GetPagesAffectedByInsertion(const CodeRange& range);

// Expose the helpers below to tests without duplicating the declarations.
#ifdef DD_TEST
public:
#endif
    void AddModuleRangesToCache(std::vector<ModuleCodeRange> moduleCodeRanges);
#ifdef DD_TEST
    // Test-only hooks to simulate signal-handler contention. IsManaged uses
    // a time-based acquire on these two mutexes and returns std::nullopt when
    // ownership cannot be acquired within the timeout. Holding an exclusive lock
    // on either mutex from another thread deterministically reproduces that
    // "contended" state.
    std::unique_lock<CodeCacheMutex> LockPagesMutexExclusiveForTest()
    {
        return std::unique_lock<CodeCacheMutex>(_pagesMutex);
    }
    std::unique_lock<CodeCacheMutex> LockModulesMutexExclusiveForTest()
    {
        return std::unique_lock<CodeCacheMutex>(_modulesMutex);
    }
    // Supply mock metadata without implementing the full IMetaDataImport2 interface.
    void SetFrameNameForTest(UINT_PTR start, std::string frame)
    {
        std::unique_lock lock(_modulesMutex);
        auto& text = _snapshots.at(start).text;
        auto copy = std::make_shared<ManagedFrameText>(*text);
        copy->Frame = std::move(frame);
        text = std::move(copy);
    }
    size_t GetPageRangeCountForTest(std::uintptr_t ip) const
    {
        uint64_t page = GetPageNumber(static_cast<UINT_PTR>(ip));
        std::shared_lock<CodeCacheMutex> mapLock(_pagesMutex);
        auto pageIt = _pagesMap.find(page);
        if (pageIt == _pagesMap.end())
        {
            return 0;
        }
        std::shared_lock<CodeCacheMutex> pageLock(pageIt->second.lock);
        return pageIt->second.ranges.size();
    }
private:
#endif
    std::vector<ModuleCodeRange> GetModuleCodeRanges(ModuleID moduleId);
    void InsertCodeRange(const CodeRange& range, bool preserveExisting = false);
    static void UpsertCodeRangeInPage(std::vector<CodeRange>& ranges, const CodeRange& range);
    static void RemoveCodeRangesFromPage(std::vector<CodeRange>& ranges, const CodeRange& range);

    std::optional<bool> IsManagedImpl(std::uintptr_t ip) const noexcept;

    // Map from page number -> page entry (with its own lock)
    PagesMap _pagesMap;
    std::vector<ModuleCodeRange> _modulesCodeRanges;
    mutable CodeCacheMutex _modulesMutex;

    // Protected by _modulesMutex. Only the symbolizer reads these; the
    // signal handler still sees the original, trivially copyable ranges.
    struct Snapshot
    {
        std::vector<ModuleID> modules;
        std::shared_ptr<const ManagedFrameText> text;
    };
    std::unordered_set<ModuleID> _nonCollectibleModules;
    // An unrelated unload should not scan every live generic method.
    std::unordered_set<ModuleID> _snapshotModules;
    std::unordered_map<UINT_PTR, Snapshot> _snapshots;
    // Only active callbacks need to remember concurrent unload notifications.
    // Access to both the list and the recorded IDs is under _modulesMutex.
    struct PendingJit
    {
        explicit PendingJit(ManagedCodeCache& cache);
        ~PendingJit();
        ManagedCodeCache& cache;
        std::unordered_set<ModuleID> unloaded;
    };
    std::vector<PendingJit*> _pendingJits;
    void PublishJit(FunctionID functionId, std::vector<CodeRange>& ranges);
    std::vector<ModuleID> GetDependencies(FunctionID functionId, ModuleID module, ClassID type, ULONG32 methodArgs);
    
    // Coarse lock ONLY for modifying the map structure itself
    // (adding/removing pages, not modifying page contents)
    mutable CodeCacheMutex _pagesMutex;
    
    // Non-owning profiler interfaces (lifetime managed by CorProfilerCallback):
    // ICorProfilerInfo4 is available in .NET Framework 4.5+;
    // ICorProfilerInfo9 (.NET Core 2.1+) is optional and used to enumerate all native code versions.
    ICorProfilerInfo4* _profilerInfo;
    ICorProfilerInfo9* _profilerInfo9 = nullptr;

    // Counts how many times IsManaged failed to acquire a lock within the timeout
    // (signal-handler read path backing off instead of blocking).
    std::shared_ptr<CounterMetric> _lockFailureMetric;

    // Counts failed ICorProfilerInfo code-range queries (GetNativeCodeStartAddresses,
    // GetCodeInfo4, GetCodeInfo2). A fallback (GetCodeInfo2 for rejitId == 0, or [ip, ip]
    // in GetFunctionInfo) may still cache the default version or sampled IP.
    std::shared_ptr<CounterMetric> _codeInfoFailureMetric;

    ManagedCodeCache(ICorProfilerInfo4* pProfilerInfo, ICorProfilerInfo9* pProfilerInfo9, MetricsRegistry& metricsRegistry);

    std::optional<FunctionInfo> GetFunctionInfoImpl(std::uintptr_t ip) const noexcept;
    std::optional<bool> IsCodeInR2RModule(std::uintptr_t ip, bool signalSafe) const noexcept;
    std::optional<FunctionID> GetFunctionFromIP_Original(std::uintptr_t ip) noexcept;
};

// Compile-time checks for signal-safety
static_assert(std::is_trivially_copyable_v<CodeRange>,
              "CodeRange must be trivially copyable for signal-safe access");
static_assert(std::is_trivially_copyable_v<FunctionID>,
              "FunctionID must be trivially copyable");
