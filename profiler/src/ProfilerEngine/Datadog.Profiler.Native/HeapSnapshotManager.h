// Unless explicitly stated otherwise all files in this repository are licensed under the Apache 2 License.
// This product includes software developed at Datadog (https://www.datadoghq.com/). Copyright 2022 Datadog, Inc.

#pragma once

#include <thread>
#include <array>
#include <memory>
#include <unordered_map>
#include <unordered_set>
#include <chrono>

#include "IHeapSnapshotManager.h"
#include "IConfiguration.h"
#include "IFrameStore.h"
#include "IGarbageCollectionsListener.h"
#include "IGCDumpListener.h"
#include "ServiceBase.h"
#include "MetricsRegistry.h"
#include "ProxyMetric.h"
#include "InlineVTCache.h"
#include "ReferenceChainTypes.h"
#include "SnapshotCooldown.h"

#include "corprof.h"

// forward declarations
class CoreLibModuleProvider;
class IThreadsCpuManager;
class INativeThreadList;
class IRuntimeInfo;
class TypeReferenceTree;
class ReferenceChainTraverser;

using namespace std::chrono_literals;


class ClassHistogramEntry
{
public:
    ClassHistogramEntry(std::string&& className)
        :
        InstanceCount(0),
        TotalSize(0),
        ClassName(std::move(className))
    {
    }

public:
    std::string ClassName;
    uint64_t InstanceCount;
    uint64_t TotalSize;
};

class HeapSnapshotManager
    :
    public IHeapSnapshotManager,
    public IGarbageCollectionsListener,
    public IGCDumpListener,
    public ServiceBase
{
#ifdef DD_TEST
    friend class ReferenceChainLifecycleTest;
#endif
public:
    HeapSnapshotManager(
        IConfiguration* pConfiguration,
        ICorProfilerInfo12* pProfilerInfo,
        IFrameStore* pFrameStore,
        CoreLibModuleProvider* pCoreLibModuleProvider,
        IThreadsCpuManager* pThreadsCpuManager,
        MetricsRegistry& metricsRegistry,
        INativeThreadList* pNativeThreadList,
        IRuntimeInfo* pRuntimeInfo);

    // Inherited via IHeapSnapshotManager
    void SetRuntimeSessionParameters(uint64_t keywords, uint32_t verbosity) override;
    std::string GetAndClearHeapSnapshotText() override;

    // used for debugging purpose
    std::string GetHeapSnapshotText();

    // Called from ModuleUnloadStarted: the types met during a dump are inspected after it,
    // so their ClassIDs must not be trusted once the module defining them is gone.
    void OnModuleUnloaded();

    // Reference tree output (separate from histogram)
    std::vector<FileEntry> GetAndClearReferenceTreeContent() override;

    ~HeapSnapshotManager();

    // IMemoryFootprintProvider
    size_t GetMemorySize() const override;
    void LogMemoryBreakdown() const override;

protected:
    // inherited via IService
    const char* GetName() override
    {
        return "HeapSnapshotManager";
    }

    // Inherited via IGarbageCollectionsListener
    void OnGarbageCollectionStart(
        std::chrono::nanoseconds timestamp,
        int32_t number,
        uint32_t generation,
        GCReason reason,
        GCType type) override;
    void OnGarbageCollectionEnd(
        int32_t number,
        uint32_t generation,
        GCReason reason,
        GCType type,
        bool isCompacting,
        std::chrono::nanoseconds pauseDuration,
        std::chrono::nanoseconds totalDuration, // from start to end (includes pauses)
        std::chrono::nanoseconds endTimestamp,  // end of GC
        uint64_t gen2Size,
        uint64_t lohSize,
        uint64_t pohSize,
        uint32_t memPressure) override;

    // inherited via IGCDumpListener
    std::shared_ptr<ReferenceChainDiagnostics::Recorder> GetDiagnosticRecorder() const override { return _diagnostics; }
    void OnDiagnosticRestart(int32_t number, std::optional<ReferenceChainDiagnostics::Pause> pause) override;
    void OnDiagnosticStaticBatch() override;
    void OnBulkNodes(
        uint32_t index,
        uint32_t count,
        GCBulkNodeValue* pNodes) override;
    void OnBulkEdges(
        uint32_t index,
        uint32_t count,
        GCBulkEdgeValue* pEdges) override;
    void OnBulkRootEdges(
        uint32_t index,
        uint32_t count,
        GCBulkRootEdgeValue* pRoots) override;
    void OnBulkRootStaticVar(
        const GCBulkRootStaticVarValue& root,
        const WCHAR* fieldName) override;

    // Inherited via ServiceBase
    bool StartImpl() override;
    bool StopImpl() override;

private:
    struct MemoryStats
    {
        size_t baseSize;
        size_t histogramMapSize;
        size_t histogramCount;
        size_t histogramBuckets;
        size_t histogramEntriesSize;

        size_t GetTotal() const
        {
            return baseSize + histogramMapSize + histogramEntriesSize;
        }
    };

    struct HandlerTimer;
    struct ReferenceChainBenchmarkStats
    {
        std::array<uint64_t, RootCategoryCount> observedRoots{};
        uint64_t traversalCalls = 0;
        uint64_t duplicateAddresses = 0;
        uint64_t interiorSkipped = 0;
        uint64_t weakObserved = 0;
        uint64_t classLookupFailed = 0;
        uint64_t sizeLookupFailed = 0;
        uint64_t rootGetClassFromObjectCalls = 0;
        std::unordered_set<uintptr_t> rootAddresses;
        uint64_t dumpId = 0;
        int32_t gcNumber = -1;
        bool histogramOnly = false;
        bool completed = false;
        bool exportInvalid = false;
        bool histogramExported = false;
        bool treeExported = false;
        uint64_t exportSequence = 0;
        uint64_t pendingHistogramDump = 0;
        uint64_t nodeBatches = 0;
        uint64_t edgeBatches = 0;
        uint64_t rootBatches = 0;
        uint64_t staticBatches = 0;
        uint64_t runtimeEdges = 0;
        ReferenceChainDiagnostics::Time start{};
        ReferenceChainDiagnostics::Handlers handlers;
        std::optional<ReferenceChainDiagnostics::Time> cpu;
        std::optional<ReferenceChainDiagnostics::Pause> pause;
        ReferenceChainDiagnostics::StorageTracker storage;

        void ObserveRoot(uintptr_t address)
        {
            auto buckets = rootAddresses.bucket_count();
            if (rootAddresses.insert(address).second)
            {
                storage.Insert(storage.current.rootIndex, rootAddresses, buckets);
            }
            else
            {
                duplicateAddresses++;
            }
        }

        void Reset(size_t histogramBuckets, size_t treeBuckets)
        {
            dumpId++;
            gcNumber = -1;
            completed = exportInvalid = histogramExported = treeExported = false;
            nodeBatches = edgeBatches = rootBatches = staticBatches = runtimeEdges = 0;
            handlers = {};
            cpu = 0ns;
            pause.reset();
            storage = {};
            storage.current.histogram = histogramBuckets * sizeof(void*);
            storage.current.tree = treeBuckets * sizeof(void*);
            storage.current.rootIndex = rootAddresses.bucket_count() * sizeof(void*);
            storage.Observe();
            observedRoots.fill(0);
            traversalCalls = 0;
            duplicateAddresses = 0;
            interiorSkipped = 0;
            weakObserved = 0;
            classLookupFailed = 0;
            sizeLookupFailed = 0;
            rootGetClassFromObjectCalls = 0;
            rootAddresses.clear();
        }
    };

    MemoryStats ComputeMemoryStats() const;

    // Incremental memory tracking: track sum of item sizes
    mutable std::atomic<size_t> _cachedItemsSize;

private:
    void MainLoop();
    void MainLoopIteration();
    void StartGCDump();
    void OnEndGCDump();
    bool CleanupSession();
    const char* StartAsyncSnapshotIfNeeded();
    void LogDumpDiagnostics();

    // Inspects the types met during the last traversal: MUST NOT be called while a dump is
    // in progress because it may load types (see InlineVTCache::ResolvePendingTypes).
    void ResolvePendingInlineValueTypes();

    // Logs (once) the detected runtime type/version and whether it falls within
    // the range the GCDesc reader has been validated against. This is a soft
    // signal for diagnostics only; it never disables the feature.
    void LogRuntimeVersionRangeOnce();

private:
    std::chrono::seconds _heapDumpInterval;
    std::chrono::milliseconds _snapshotCheckInterval;
    uint32_t _memPressureThreshold;
    uint32_t _referenceTreeFormat;
    bool _isReferenceChainBenchmarkEnabled;
    std::shared_ptr<ReferenceChainDiagnostics::Recorder> _diagnostics;
    std::unique_ptr<ReferenceChainBenchmarkStats> _pReferenceChainBenchmarkStats;
    bool _delayFirstSnapshot;
    uint64_t _runtimeSessionKeywords;
    uint32_t _runtimeSessionVerbosity;

    uint64_t _gen2Size;
    uint64_t _lohSize;
    uint64_t _pohSize;
    uint32_t _memPressure;

    // metrics related to the last heap snapshot
    uint64_t _objectCount;
    uint64_t _totalSize;
    uint64_t _duration;
    std::shared_ptr<ProxyMetric> _heapSnapshotDurationMetric;
    std::shared_ptr<ProxyMetric> _heapSnapshotObjectCountMetric;
    std::shared_ptr<ProxyMetric> _heapSnapshotTotalSizeMetric;
    std::shared_ptr<ProxyMetric> _heapSnapshotTraversalFaultsMetric;

    ICorProfilerInfo12* _pCorProfilerInfo;
    IFrameStore* _pFrameStore;
    IThreadsCpuManager* _pThreadsCpuManager;
    INativeThreadList* _pNativeThreadList;
    IRuntimeInfo* _pRuntimeInfo;

    std::unique_ptr<std::thread> _pLoopThread;
    DWORD _loopThreadOsId;
    volatile bool _shutdownRequested = false;

    // session used to trigger a heap dump
    // TODO: check if we need to synchronize the update of this field from different threads
    EVENTPIPE_SESSION _session;

    // set to true when a heap dump is requested by starting an EventPipe session
    std::atomic<bool> _isHeapDumpInProgress;

    // set to true when the criterias are met after a GC
    // --> will trigger a heap dump in the dedicated thread to avoid triggering a GC from the GC callback
    std::atomic<bool> _shouldStartHeapDump;

    // set to true after the heap dump GC ends
    // --> taken into account in the dedicated thread to avoid triggering a gc from the GC callback
    // see https://github.com/dotnet/runtime/issues/121462 for more details
    std::atomic<bool> _shouldCleanupHeapDumpSession;

    // id of the induced GC triggering a heap dump
    std::atomic<int32_t> _inducedGCNumber;

    // keep track of each type instances count and size during heap snapshot
    std::unordered_map<ClassID, ClassHistogramEntry> _classHistogram;
    // mutable to allow locking in const methods (e.g., GetMemorySize, LogMemoryBreakdown)
    mutable std::recursive_mutex _histogramLock;

    // Reference chain tracking
    std::unique_ptr<TypeReferenceTree> _typeReferenceTree;
    std::unique_ptr<ReferenceChainTraverser> _pReferenceChainTraverser;

    // Set once a raw object-header/GCDesc reader fails its runtime self-test
    // during a dump, or once memory access faults exhaust the budget on several
    // consecutive dumps.
    // When set, subsequent dumps skip reference-chain traversal entirely (no
    // traverser is created) while the class histogram continues to work.
    enum class DisableCause { None, Layout, RepeatedFaults };
    DisableCause _disableCause = DisableCause::None;

    // Transient platform capability signal, kept separate from _disableCause:
    // Linux may retry signal-handler installation at the next dump.
    bool _faultGuardUnavailable = false;

    // Consecutive dumps whose traversal was cut short by memory access faults.
    // A single bad dump is treated as transient; a run of them is not.
    static constexpr uint32_t MaxConsecutiveFaultyDumps = 3;
    uint32_t _consecutiveFaultyDumps = 0;

    // Fault count from the most recent dump's traversal, surfaced as a metric.
    uint32_t _lastTraversalFaultCount = 0;

    // Ensures the runtime version range diagnostic is logged at most once.
    bool _runtimeVersionLogged = false;

    // Persisted across heap dumps to avoid re-inspecting types for inline VT fields.
    std::unique_ptr<InlineVTCache> _pInlineVTCache;

    std::chrono::nanoseconds _startTimestamp;

    // timestamp of the last heap snapshot
    std::chrono::nanoseconds _lastTimestamp;

    SnapshotCooldown _snapshotCooldown;

    // TODO: see if we should also try to detect old heap size growth before triggering a heap snapshot
    uint64_t _lastOldHeapSize; // gen2 + loh + poh

    // TODO: see if we should also try to detect memory pressure growth before triggering a heap snapshot
    //       instead of only using the configured threshold
    uint64_t _lastMemPressure;
};
