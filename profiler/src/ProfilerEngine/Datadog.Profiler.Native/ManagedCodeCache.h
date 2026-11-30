// Unless explicitly stated otherwise all files in this repository are licensed under the Apache 2 License.
// This product includes software developed at Datadog (https://www.datadoghq.com/). Copyright 2022 Datadog, Inc.

#pragma once

#include <atomic>
#include <cstddef>
#include <memory>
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
    UINT_PTR startAddress;
    UINT_PTR endAddress;  // Inclusive
    FunctionID functionId;
    // true when the range was registered from DynamicMethodJITCompilationFinished
    // (IL stubs, DynamicMethod/LCG)
    bool isDynamic = false;

    // For binary search
    bool operator<(const CodeRange& other) const {
        return startAddress < other.startAddress;
    }

    // Check if IP is within this range
    bool contains(UINT_PTR ip) const {
        return ip >= startAddress && ip <= endAddress;
    }
};


struct ModuleCodeRange {
    UINT_PTR startAddress;
    UINT_PTR endAddress; // Inclusive
    bool isRemoved = false;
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

// Thread-safe cache for managed code address ranges
//
// STRATEGY: Event-Driven Multi-Version Caching
// ============================================
// Tier 1, OSR, and ReJIT native code versions live in explicit
// NativeCodeVersionNode entries in the CLR and do NOT update
// MethodDesc::GetNativeCode(). Consequently, ICorProfilerInfo2::GetCodeInfo2
// only ever returns the initial Tier 0 / R2R version.
//
// Therefore, on .NET Core 2.1+ (when ICorProfilerInfo9 is available), during
// JITCompilationFinished and ReJITCompilationFinished we query
// ICorProfilerInfo9::GetNativeCodeStartAddresses(functionId, rejitId, ...)
// followed by ICorProfilerInfo9::GetCodeInfo4(codeStart, ...) to cache every
// native code version (Tier 0, Tier 1, OSR, and ReJIT). Calling GetCodeInfo4
// synchronously in JIT/ReJIT callbacks is safe because the CLR holds the
// thread in preemptive mode and GetCodeInfo4 is GC_NOTRIGGER.
//
// Dynamic methods (DynamicMethodJITCompilationFinished), the R2R fallback path
// in GetFunctionInfo (which runs on the frame-resolution thread outside JIT
// callbacks), and runtimes without ICorProfilerInfo9 (.NET Framework 4.x)
// continue to use GetCodeInfo2.
//
// .NET Framework limitation: ICorProfilerInfo9 is unavailable on .NET Framework
// (max is ICorProfilerInfo8 in 4.7.2+), so regular JIT/NGen methods work via
// GetCodeInfo2, but ReJIT ranges are not cached. To support ReJIT on .NET
// Framework, fall back to ICorProfilerInfo4::GetCodeInfo3(functionId, rejitId)
// inside ReJITCompilationFinished only (it is synchronous and declared
// GC_TRIGGERS / kP2EETriggers on .NET Framework and .NET Core 2.1-9.0).
//
// Exact duplicate ranges (e.g. Tier 0 re-reported alongside Tier 1) are
// skipped. Ranges for unloaded collectible modules and dynamic methods are
// evicted immediately during ModuleUnloadStarted and DynamicMethodUnloaded via
// a non-signal side index, while overlapping ranges are also replaced on insert
// as defense-in-depth on address reuse.
class ManagedCodeCache {
public:
    static constexpr FunctionID InvalidFunctionId = -1;

    struct FunctionInfo {
        FunctionID FunctionId;
        bool IsDynamic;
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
    void RemoveFunction(FunctionID functionId);
    void AddModule(ModuleID moduleId);
    std::vector<FunctionID> RemoveModule(ModuleID moduleId);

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
    // and useAllVersions is true) or fall back to GetCodeInfo2.
    std::vector<CodeRange> GetCodeRanges(FunctionID functionId, ReJITID rejitId, bool isDynamic, bool useAllVersions);
    std::vector<CodeRange> GetCodeRangesV2(FunctionID functionId, bool isDynamic);
    
    // Append new ranges to the cache, skipping exact duplicates and replacing
    // stale overlapping ranges on address reuse.
    void AddFunctionRangesToCache(std::vector<CodeRange> newRanges);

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
    std::vector<ModuleID> GetFunctionModules(FunctionID functionId);
    void CollectClassModules(ClassID classId, int depth, std::vector<ModuleID>& modules);
    void InsertCodeRangeAcrossPages(const CodeRange& range);
    void EraseFunctionsFromPages(const std::vector<uint64_t>& sortedPages, const std::unordered_set<FunctionID>& funcsToRemove);
    static void UpsertCodeRangeInPage(std::vector<CodeRange>& ranges, const CodeRange& range);
    static void PurgeOverlappingRangesFromPage(std::vector<CodeRange>& ranges, const CodeRange& range);

    std::optional<bool> IsManagedImpl(std::uintptr_t ip) const noexcept;

    // Map from page number -> page entry (with its own lock)
    PagesMap _pagesMap;
    std::vector<ModuleCodeRange> _modulesCodeRanges;
    mutable CodeCacheMutex _modulesMutex;
    
    // Coarse lock ONLY for modifying the map structure itself
    // (adding/removing pages, not modifying page contents)
    mutable CodeCacheMutex _pagesMutex;

    // Non-signal side index for ModuleUnloadStarted / DynamicMethodUnloaded eviction.
    // Never acquired on signal-handler read paths (IsManaged).
    // Lock hierarchy when combined with cache locks:
    //   _unloadIndexMutex -> ScopedProfilerSignalBlocker -> _pagesMutex -> PageEntry::lock (ascending)
    std::mutex _unloadIndexMutex;
    std::unordered_map<FunctionID, std::vector<uint64_t>> _functionPages;
    std::unordered_map<FunctionID, std::vector<ModuleID>> _functionModules;
    std::unordered_map<ModuleID, std::unordered_set<FunctionID>> _moduleFunctions;
    
    // Non-owning profiler interfaces (lifetime managed by CorProfilerCallback):
    // ICorProfilerInfo4 is available in .NET Framework 4.5+;
    // ICorProfilerInfo9 (.NET Core 2.1+) is optional and used to enumerate all native code versions.
    ICorProfilerInfo4* _profilerInfo;
    ICorProfilerInfo9* _profilerInfo9 = nullptr;

    // Counts how many times IsManaged failed to acquire a lock within the timeout
    // (signal-handler read path backing off instead of blocking).
    std::shared_ptr<CounterMetric> _lockFailureMetric;

    ManagedCodeCache(ICorProfilerInfo4* pProfilerInfo, ICorProfilerInfo9* pProfilerInfo9, MetricsRegistry& metricsRegistry);

    std::optional<FunctionInfo> GetFunctionInfoImpl(std::uintptr_t ip) const noexcept;
    std::optional<bool> IsCodeInR2RModule(std::uintptr_t ip, bool signalSafe) const noexcept;
    std::optional<FunctionID> GetFunctionFromIP_Original(std::uintptr_t ip) noexcept;
    void AddFunctionImpl(FunctionID functionId, ReJITID rejitId, bool isDynamic, bool useAllVersions);
};

// Compile-time checks for signal-safety
static_assert(std::is_trivially_copyable_v<CodeRange>,
              "CodeRange must be trivially copyable for signal-safe access");
static_assert(std::is_trivially_copyable_v<FunctionID>,
              "FunctionID must be trivially copyable");
