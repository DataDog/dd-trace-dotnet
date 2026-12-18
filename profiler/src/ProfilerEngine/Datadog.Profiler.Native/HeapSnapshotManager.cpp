// Unless explicitly stated otherwise all files in this repository are licensed under the Apache 2 License.
// This product includes software developed at Datadog (https://www.datadoghq.com/). Copyright 2022 Datadog, Inc.

#include "HeapSnapshotManager.h"
#include "INativeThreadList.h"
#include "IRuntimeInfo.h"
#include "OpSysTools.h"
#include "ThreadsCpuManager.h"
#include "TypeReferenceTree.h"
#include "ReferenceChainTraverser.h"
#include "TypeReferenceTreeJsonSerializer.h"
#include "TypeReferenceTreeBinarySerializer.h"
#include "ReferenceChainTypes.h"
#include "ReferenceChainDiagnosticLog.h"
#include "MemoryFaultGuard.h"

#include "Log.h"

#ifndef _WIN32
#include <time.h>
#endif

namespace rc = ReferenceChainDiagnostics;

constexpr const WCHAR* ThreadName = WStr("DD_HeapSnapMgr");

namespace
{
std::optional<rc::Time> ThreadCpu()
{
#ifdef _WIN32
    FILETIME created, exited, kernel, user;
    if (GetThreadTimes(GetCurrentThread(), &created, &exited, &kernel, &user))
    {
        auto ticks = [](FILETIME t) { return (uint64_t{t.dwHighDateTime} << 32) | t.dwLowDateTime; };
        return rc::Time((ticks(kernel) + ticks(user)) * 100);
    }
#elif defined(CLOCK_THREAD_CPUTIME_ID)
    timespec t{};
    if (clock_gettime(CLOCK_THREAD_CPUTIME_ID, &t) == 0)
    {
        return std::chrono::seconds(t.tv_sec) + rc::Time(t.tv_nsec);
    }
#endif
    return std::nullopt;
}

RootCategory GetRootCategory(const GCBulkRootEdgeValue& root)
{
    if (root.Kind == GCRootKind::Stack)
    {
        return RootCategory::Stack;
    }

    if (root.Kind == GCRootKind::Finalizer)
    {
        return RootCategory::Finalizer;
    }

    if (root.Kind == GCRootKind::Handle)
    {
        if ((static_cast<uint32_t>(root.Flags) & static_cast<uint32_t>(GCRootFlags::Pinning)) != 0)
        {
            return RootCategory::Pinning;
        }
        return RootCategory::Handle;
    }

    if (root.Kind == GCRootKind::Other)
    {
        return RootCategory::Other;
    }

    return RootCategory::Unknown;
}
} // namespace

// Constructed under the histogram lock, outside every memory fault guard.
struct HeapSnapshotManager::HandlerTimer
{
    ReferenceChainBenchmarkStats* stats;
    rc::Time rc::Handlers::*group;
    rc::Time start;
    std::optional<rc::Time> cpu;

    HandlerTimer(ReferenceChainBenchmarkStats* stats, rc::Time rc::Handlers::*group) :
        stats(stats), group(group)
    {
        if (stats != nullptr)
        {
            start = rc::Now();
            cpu = ThreadCpu();
        }
    }

    ~HandlerTimer()
    {
        if (stats != nullptr)
        {
            auto end = ThreadCpu();
            if (stats->cpu && cpu && end && *end >= *cpu)
            {
                *stats->cpu += *end - *cpu;
            }
            else
            {
                stats->cpu.reset();
            }
            stats->handlers.Add(stats->handlers.*group, start, rc::Now());
        }
    }
};

HeapSnapshotManager::HeapSnapshotManager(
    IConfiguration* pConfiguration,
    ICorProfilerInfo12* pCorProfilerInfo,
    IFrameStore* pFrameStore,
    CoreLibModuleProvider* pCoreLibModuleProvider,
    IThreadsCpuManager* pThreadsCpuManager,
    MetricsRegistry& metricsRegistry,
    INativeThreadList* pNativeThreadList,
    IRuntimeInfo* pRuntimeInfo) :
    ServiceBase(),
    _session(0),
    _gen2Size(0),
    _lohSize(0),
    _pohSize(0),
    _memPressure(0),
    _pCorProfilerInfo{pCorProfilerInfo},
    _pFrameStore{pFrameStore},
    _pThreadsCpuManager{pThreadsCpuManager},
    _pNativeThreadList{pNativeThreadList},
    _pRuntimeInfo{pRuntimeInfo},
    _runtimeSessionKeywords(0),
    _runtimeSessionVerbosity(0),
    _startTimestamp(0ns),
    _lastTimestamp(0ns),
    _lastOldHeapSize(0),
    _lastMemPressure(0),
    _loopThreadOsId(0),
    _objectCount(0),
    _totalSize(0),
    _duration(0),
    _cachedItemsSize(0),
    _snapshotCooldown(0ns)
{
    _isHeapDumpInProgress.store(false);
    _inducedGCNumber.store(-1);
    _shouldStartHeapDump.store(false);
    _shouldCleanupHeapDumpSession.store(false);
    _memPressureThreshold = pConfiguration->GetHeapSnapshotMemoryPressureThreshold();
    _snapshotCheckInterval = pConfiguration->GetHeapSnapshotCheckInterval();
    _referenceTreeFormat = pConfiguration->GetReferenceTreeFormat();
    _isReferenceChainBenchmarkEnabled = rc::IsEnabled(_referenceTreeFormat);
    if (_isReferenceChainBenchmarkEnabled)
    {
        _diagnostics = std::make_shared<rc::Recorder>();
        _pReferenceChainBenchmarkStats = std::make_unique<ReferenceChainBenchmarkStats>();
        _pReferenceChainBenchmarkStats->histogramOnly = pConfiguration->IsHeapSnapshotSkipTraversal();
    }

    auto testInterval = pConfiguration->GetTestHeapSnapshotInterval();
    _delayFirstSnapshot = (testInterval.count() > 0);
    if (_delayFirstSnapshot)
    {
        _heapDumpInterval = testInterval;
    }
    else
    {
        _heapDumpInterval = std::chrono::duration_cast<std::chrono::seconds>(pConfiguration->GetHeapSnapshotInterval());
    }

    _snapshotCooldown = SnapshotCooldown(_heapDumpInterval);

    _heapSnapshotDurationMetric = metricsRegistry.GetOrRegister<ProxyMetric>("dotnet_heapsnapshot_duration", [this]() {
        return static_cast<double>(_duration);
    });

    _heapSnapshotObjectCountMetric = metricsRegistry.GetOrRegister<ProxyMetric>("dotnet_heapsnapshot_object_count", [this]() {
        return static_cast<double>(_objectCount);
    });

    _heapSnapshotTotalSizeMetric = metricsRegistry.GetOrRegister<ProxyMetric>("dotnet_heapsnapshot_total_size", [this]() {
        return static_cast<double>(_totalSize);
    });

    _heapSnapshotTraversalFaultsMetric = metricsRegistry.GetOrRegister<ProxyMetric>("dotnet_heapsnapshot_traversal_faults", [this]() {
        return static_cast<double>(_lastTraversalFaultCount);
    });


    _pCorProfilerInfo->AddRef();

    // Initialize reference tree and inline VT cache (persisted across dumps)
    _typeReferenceTree = std::make_unique<TypeReferenceTree>();
    _pInlineVTCache = std::make_unique<InlineVTCache>(pCorProfilerInfo, pCoreLibModuleProvider);
}

HeapSnapshotManager::~HeapSnapshotManager()
{
    StopImpl();

    ICorProfilerInfo12* pCorProfilerInfo = _pCorProfilerInfo;
    if (pCorProfilerInfo != nullptr)
    {
        _pCorProfilerInfo = nullptr;
        pCorProfilerInfo->Release();
    }
}

void HeapSnapshotManager::SetRuntimeSessionParameters(uint64_t keywords, uint32_t verbosity)
{
    _runtimeSessionKeywords = keywords;
    _runtimeSessionVerbosity = verbosity;
}

bool HeapSnapshotManager::StartImpl()
{
    _pLoopThread = std::make_unique<std::thread>([this] {
        OpSysTools::SetNativeThreadName(ThreadName);
        MainLoop();
    });

    return true;
}

bool HeapSnapshotManager::StopImpl()
{
    _shutdownRequested = true;

    if (_pLoopThread != nullptr)
    {
        try
        {
            _pLoopThread->join();
            _pLoopThread.reset();
        }
        catch (const std::exception&)
        {
        }
    }

    // NOTE: don't cleanup the session - should be done in the dedicated thread

    return true;
}

void HeapSnapshotManager::MainLoop()
{
    Log::Debug("HeapSnapshotManager::MainLoop started.");

    _loopThreadOsId = OpSysTools::GetThreadId();
    _pThreadsCpuManager->Map(_loopThreadOsId, ThreadName);
    _pNativeThreadList->RegisterThread(_loopThreadOsId);

    while (!_shutdownRequested)
    {
        try
        {
            OpSysTools::Sleep(_snapshotCheckInterval);
            MainLoopIteration();
        }
        catch (const std::runtime_error& re)
        {
            Log::Error("Runtime error in HeapSnapshotManager::MainLoop: ", re.what());
        }
        catch (const std::exception& ex)
        {
            Log::Error("Typed Exception in HeapSnapshotManager::MainLoop: ", ex.what());
        }
        catch (...)
        {
            Log::Error("Unknown Exception in HeapSnapshotManager::MainLoop.");
        }
    }

    Log::Debug("HeapSnapshotManager::MainLoop has ended.");
}

void HeapSnapshotManager::MainLoopIteration()
{
    if (_shouldCleanupHeapDumpSession.load())
    {
        // close the session + start/stop the fake session to reset the keywords/verbosity
        _shouldCleanupHeapDumpSession.store(false);
        bool sessionComplete = CleanupSession();

        // Note: GetClassFromObject/GetObjectSize2 can only be called from within ICorProfilerCallback methods.
        // They fail with CORPROF_E_UNSUPPORTED_CALL_SEQUENCE from another thread, and crash the CLR after a GC.
        // --> Traversal is done during the OnBulkRoot* event handlers (see OnBulkRootEdges/OnBulkRootStaticVar).

        // Conversely, looking for the inline value types of a type may load types: this is
        // forbidden during the dump GC, so the traversal only queued the types it met. The
        // session is now closed (i.e. no callback can run anymore) so they can be inspected
        // here: their references will be attributed to the embedded structs starting with
        // the next snapshot.
        ResolvePendingInlineValueTypes();
        if (auto* stats = _pReferenceChainBenchmarkStats.get())
        {
            std::lock_guard lock(_histogramLock);
            _diagnostics->Emit("cleanup", stats->gcNumber, stats->dumpId, [&](auto& out) {
                out << ",\"complete\":" << (sessionComplete ? "true" : "false");
                stats->storage.current.WriteCleanup(out, _pInlineVTCache->GetMemorySize(), _pInlineVTCache->GetCachedTypeCount());
            });
        }
    }
    else
    if (_shouldStartHeapDump.load())
    {
        _shouldStartHeapDump.store(false);
        StartGCDump();
    }
}

void HeapSnapshotManager::ResolvePendingInlineValueTypes()
{
    if (_pInlineVTCache == nullptr)
    {
        return;
    }

    size_t inspectedCount = _pInlineVTCache->ResolvePendingTypes();
    if (inspectedCount > 0)
    {
        Log::Debug("InlineVTCache: inspected ", inspectedCount, " type(s) met during the last snapshot.");
    }
}

void HeapSnapshotManager::OnModuleUnloaded()
{
    if (_pInlineVTCache != nullptr)
    {
        _pInlineVTCache->OnModuleUnloaded();
    }
}

std::string HeapSnapshotManager::GetAndClearHeapSnapshotText()
{
    // this should be protected by a lock because both the dedicated thread and the exporter thread
    // could call this method at the same time
    // --> We could otherwise create the string when the heap snapshot ends.
    std::lock_guard lock(_histogramLock);

    auto* stats = _pReferenceChainBenchmarkStats.get();
    auto begin = stats ? rc::Now() : 0ns;
    std::string heapSnapshotText = GetHeapSnapshotText();
    _classHistogram.clear();
    _cachedItemsSize.store(0, std::memory_order_relaxed);
    if (stats && !heapSnapshotText.empty())
    {
        stats->storage.current.histogram = _classHistogram.bucket_count() * sizeof(void*);
        auto elapsed = rc::Now() - begin;
        stats->exportSequence++;
        stats->exportInvalid |= !stats->completed || stats->histogramExported || stats->treeExported;
        stats->histogramExported = true;
        // ProfileExporter fetches the two files separately. Do not certify a
        // pair until the second read returns data from this same dump.
        bool expectsTree = !_typeReferenceTree->IsEmpty();
        stats->pendingHistogramDump = expectsTree ? stats->dumpId : 0;
        _diagnostics->Emit("histogramExport", stats->gcNumber, stats->dumpId, [&](auto& out) {
            out << ",\"exportSequence\":" << stats->exportSequence << ",\"exportStatus\":\""
                << (stats->exportInvalid ? "invalid" : expectsTree ? "pending" : "histogramOnly") << "\"";
            out << ",\"exportMs\":" << rc::Ms(elapsed) << ",\"outputBytes\":" << heapSnapshotText.size()
                << ",\"retainedTrackedBytes\":" << stats->storage.current.Total();
        });
    }

    return heapSnapshotText;
}

std::vector<IHeapSnapshotManager::FileEntry> HeapSnapshotManager::GetAndClearReferenceTreeContent()
{
    std::lock_guard lock(_histogramLock);
    std::vector<FileEntry> result;

    if (_typeReferenceTree->IsEmpty())
    {
        return result;
    }

    auto* stats = _pReferenceChainBenchmarkStats.get();
    auto begin = stats ? rc::Now() : 0ns;
    if ((_referenceTreeFormat & ReferenceTreeFormat_Json) != 0)
    {
        auto json = TypeReferenceTreeJsonSerializer::Serialize(*_typeReferenceTree, _pFrameStore);
        result.emplace_back("reference_tree.json",
            std::vector<uint8_t>(json.begin(), json.end()));
    }

    if ((_referenceTreeFormat & ReferenceTreeFormat_Binary) != 0)
    {
        auto bin = TypeReferenceTreeBinarySerializer::Serialize(*_typeReferenceTree, _pFrameStore);
        result.emplace_back("reference_tree.bin", std::move(bin));
    }

    _typeReferenceTree->Clear();
    if (stats)
    {
        stats->storage.current.tree = _typeReferenceTree->_roots.bucket_count() * sizeof(void*);
        auto elapsed = rc::Now() - begin;
        stats->exportInvalid |= !stats->completed || stats->treeExported || stats->pendingHistogramDump != stats->dumpId;
        stats->treeExported = true;
        _diagnostics->Emit("treeExport", stats->gcNumber, stats->dumpId, [&](auto& out) {
            size_t bytes = 0;
            for (const auto& file : result)
            {
                bytes += file.second.size();
            }
            out << ",\"exportSequence\":" << stats->exportSequence << ",\"histogramDumpId\":" << stats->pendingHistogramDump
                << ",\"exportStatus\":\"" << (stats->exportInvalid || !bytes ? "invalid" : "paired") << "\""
                << ",\"exportMs\":" << rc::Ms(elapsed) << ",\"outputBytes\":" << bytes
                << ",\"retainedTrackedBytes\":" << stats->storage.current.Total();
        });
        stats->pendingHistogramDump = 0;
    }
    return result;
}

// NOTE: must be called under the lock
std::string HeapSnapshotManager::GetHeapSnapshotText()
{
    auto count = _classHistogram.size();
    if (count == 0)
    {
        return "";
    }

    std::stringstream ss;
    ss << "[" << std::endl;
    int current = 1;
    int last = static_cast<int>(count);
    for (auto& [classID, entry] : _classHistogram)
    {
        ss << "[\"";
        ss << entry.ClassName << "\","
           << entry.InstanceCount << ","
           << entry.TotalSize;
        ss << "]";
        if (current < last)
        {
            ss << "," << std::endl;
        }
        else
        {
            ss << std::endl;
        }
        current++;
    }
    ss << "]" << std::endl;

    return ss.str();
}

void HeapSnapshotManager::OnDiagnosticRestart(int32_t number, std::optional<rc::Pause> pause)
{
    if (number >= 0 && number == _inducedGCNumber.load() && _pReferenceChainBenchmarkStats)
    {
        std::lock_guard lock(_histogramLock);
        _pReferenceChainBenchmarkStats->pause = pause;
    }
}

void HeapSnapshotManager::OnDiagnosticStaticBatch()
{
    if (_pReferenceChainBenchmarkStats)
    {
        std::lock_guard lock(_histogramLock);
        _pReferenceChainBenchmarkStats->staticBatches++;
    }
}

void HeapSnapshotManager::OnBulkNodes(
    uint32_t index,
    uint32_t count,
    GCBulkNodeValue* pNodes)
{
#ifndef NDEBUG
    // for debugging purpose only
    //std::cout << "OnBulkNodes #" << index << " x" << count  << std::endl;
#endif

    std::lock_guard lock(_histogramLock);

    auto* stats = _pReferenceChainBenchmarkStats.get();
    HandlerTimer timer(stats, &rc::Handlers::nodes);
    if (stats)
    {
        stats->nodeBatches++;
    }
    _objectCount += count;
    for (size_t i = 0; i < count; i++)
    {
        auto size = pNodes[i].Size;
        _totalSize += size;

        // The packed EventPipe field cannot bind to a naturally aligned map key reference.
        const auto typeId = static_cast<ClassID>(pNodes[i].TypeID);
        auto entry = _classHistogram.find(typeId);
        if (entry == _classHistogram.end())
        {
            std::string className;
            if (_pFrameStore->GetTypeName(typeId, className))
            {
                ClassHistogramEntry histogramEntry(std::move(className));
                histogramEntry.InstanceCount = 1;
                histogramEntry.TotalSize = size;
                auto buckets = _classHistogram.bucket_count();
                auto inserted = _classHistogram.emplace(typeId, histogramEntry);
                if (stats && inserted.second)
                {
                    stats->storage.Insert(stats->storage.current.histogram, _classHistogram, buckets,
                                          inserted.first->second.ClassName.capacity());
                }

                // Incrementally track item size
                _cachedItemsSize.fetch_add(histogramEntry.ClassName.capacity(), std::memory_order_relaxed);
            }
            else // should never happen  :^(
            {
            }
        }
        else
        {
            entry->second.InstanceCount++;
            entry->second.TotalSize += size;
        }
    }
}

void HeapSnapshotManager::OnBulkEdges(
    uint32_t index,
    uint32_t count,
    GCBulkEdgeValue* pEdges)
{
#ifndef NDEBUG
    // for debugging purpose only
    //std::cout << "OnBulkEdges #" << index << " x" << count << std::endl;
#endif

    // TODO: should be used to rebuild the reference chain. For more details,
    //       the array of edges is strongly related to the array of nodes received in OnBulkNodes.
    // read https://chnasarre.medium.com/net-gcdump-internals-fcce5d327be7?source=friends_link&sk=3225ff119458adafc0e6935951fcc323
    // NOTE: We're using root-based traversal instead, so this is not needed
    if (auto* stats = _pReferenceChainBenchmarkStats.get())
    {
        std::lock_guard lock(_histogramLock);
        HandlerTimer timer(stats, &rc::Handlers::edges);
        stats->edgeBatches++;
        stats->runtimeEdges += count;
    }
}

void HeapSnapshotManager::OnBulkRootEdges(
    uint32_t index,
    uint32_t count,
    GCBulkRootEdgeValue* pRoots)
{
    // This lock MUST stay above the reference-chain traversal below. The traverser
    // recovers from memory access faults via SEH / siglongjmp, which unwinds WITHOUT
    // running destructors. The fault guard lives entirely inside TraverseFromSingleRoot
    // (below this lock), so recovery never skips this lock_guard's unlock. Never move
    // the guard above this line or a fault would leave _histogramLock held and deadlock
    // the GC.
    std::lock_guard lock(_histogramLock);

    HandlerTimer timer(_pReferenceChainBenchmarkStats.get(), &rc::Handlers::roots);
    if (_pReferenceChainBenchmarkStats)
    {
        _pReferenceChainBenchmarkStats->rootBatches++;
    }
    Log::Debug("OnBulkRootEdges: index=", index, " count=", count);

    uint32_t successCount = 0;
    uint32_t failCount = 0;

    for (size_t i = 0; i < count; i++)
    {
        auto& root = pRoots[i];
        RootCategory category = GetRootCategory(root);
        const auto rootFlags = static_cast<uint32_t>(root.Flags);
        const bool isWeakRoot = (rootFlags & static_cast<uint32_t>(GCRootFlags::WeakRef)) != 0;

        if (_pReferenceChainBenchmarkStats != nullptr)
        {
            _pReferenceChainBenchmarkStats->observedRoots[static_cast<size_t>(category)]++;
            _pReferenceChainBenchmarkStats->ObserveRoot(root.RootedNodeAddress);
            if (isWeakRoot)
            {
                _pReferenceChainBenchmarkStats->weakObserved++;
            }
        }

        // Weak handles do not keep their targets alive, so they are not retention roots.
        if (isWeakRoot)
        {
            continue;
        }

        // GCRootFlags::Interior: address points inside an object, not at the ObjectID header.
        // GetClassFromObject expects a real ObjectID; resolving interior pointers to the containing
        // object is not implemented (would need bulk-node range index or CLR API support).
        if ((rootFlags & static_cast<uint32_t>(GCRootFlags::Interior)) != 0)
        {
            if (_pReferenceChainBenchmarkStats != nullptr)
            {
                _pReferenceChainBenchmarkStats->interiorSkipped++;
            }
            continue;
        }

        // GetClassFromObject/GetObjectSize2 can only be called from within ICorProfilerCallback methods
        // (i.e. NOT from another thread and NOT after a GC)
        ClassID rootClassID;
        if (_pReferenceChainBenchmarkStats != nullptr)
        {
            _pReferenceChainBenchmarkStats->rootGetClassFromObjectCalls++;
        }
        HRESULT hr = _pCorProfilerInfo->GetClassFromObject(root.RootedNodeAddress, &rootClassID);
        if (FAILED(hr))
        {
            if (_pReferenceChainBenchmarkStats != nullptr)
            {
                _pReferenceChainBenchmarkStats->classLookupFailed++;
            }
            failCount++;
            continue;
        }

        SIZE_T layoutSize = 0;
        hr = _pCorProfilerInfo->GetObjectSize2(root.RootedNodeAddress, &layoutSize);
        if (_isReferenceChainBenchmarkEnabled && _pReferenceChainTraverser)
        {
            _pReferenceChainTraverser->RecordRootObjectSizeCall(false, FAILED(hr) || layoutSize == 0);
        }
        if (_pReferenceChainBenchmarkStats != nullptr && (FAILED(hr) || layoutSize == 0))
        {
            _pReferenceChainBenchmarkStats->sizeLookupFailed++;
        }
        if (FAILED(hr))
        {
            failCount++;
            layoutSize = 0;
        }

        successCount++;
        RootInfo rootInfo(root.RootedNodeAddress, category, rootClassID, layoutSize);

        // Traverse the object graph from this root immediately (while still in GC callback context)
        if (_pReferenceChainTraverser)
        {
            if (_pReferenceChainBenchmarkStats != nullptr)
            {
                _pReferenceChainBenchmarkStats->traversalCalls++;
            }
            _pReferenceChainTraverser->TraverseFromSingleRoot(rootInfo);
        }
    }

    Log::Debug("OnBulkRootEdges: batch done, success=", successCount, " failed=", failCount);
}

void HeapSnapshotManager::OnBulkRootStaticVar(const GCBulkRootStaticVarValue& root, const WCHAR* fieldName)
{
    std::lock_guard lock(_histogramLock);
    HandlerTimer timer(_pReferenceChainBenchmarkStats.get(), &rc::Handlers::statics);

    if (_pReferenceChainBenchmarkStats != nullptr)
    {
        _pReferenceChainBenchmarkStats->observedRoots[static_cast<size_t>(RootCategory::StaticVariable)]++;
        _pReferenceChainBenchmarkStats->ObserveRoot(static_cast<uintptr_t>(root.ObjectID));
    }

    // GetObjectSize2 can only be called from within ICorProfilerCallback methods.
    SIZE_T layoutSize = 0;
    HRESULT hr = _pCorProfilerInfo->GetObjectSize2(root.ObjectID, &layoutSize);
    if (_isReferenceChainBenchmarkEnabled && _pReferenceChainTraverser)
    {
        _pReferenceChainTraverser->RecordRootObjectSizeCall(true, FAILED(hr) || layoutSize == 0);
    }
    if (_pReferenceChainBenchmarkStats != nullptr && (FAILED(hr) || layoutSize == 0))
    {
        _pReferenceChainBenchmarkStats->sizeLookupFailed++;
    }
    if (FAILED(hr))
    {
        layoutSize = 0;
        if (Log::IsDebugEnabled())
        {
            std::string typeName;
            _pFrameStore->GetTypeName(static_cast<ClassID>(root.TypeID), typeName);
            Log::Debug("[STATIC_ROOT] GetObjectSize2 failed for field='", shared::ToString(fieldName),
                       "' type='", typeName, "' hr=", hr);
        }
    }

    RootInfo rootInfo(
        static_cast<uintptr_t>(root.ObjectID),
        RootCategory::StaticVariable,
        static_cast<ClassID>(root.TypeID),
        layoutSize,
        fieldName);

    // Traverse the object graph from this root immediately (while still in GC callback context)
    if (_pReferenceChainTraverser)
    {
        if (_pReferenceChainBenchmarkStats != nullptr)
        {
            _pReferenceChainBenchmarkStats->traversalCalls++;
        }
        _pReferenceChainTraverser->TraverseFromSingleRoot(rootInfo);
    }
}

void HeapSnapshotManager::OnGarbageCollectionStart(
    std::chrono::nanoseconds timestamp,
    int32_t number,
    uint32_t generation,
    GCReason reason,
    GCType type)
{
    // waiting for the first induced foreground gen2 collection corresponding to the one
    // triggered by the session creation
    if (_isHeapDumpInProgress.load() && (_inducedGCNumber.load() == -1))
    {
        if ((reason == GCReason::Induced) && (generation == 2) && (type == GCType::NonConcurrentGC))
        {
#ifndef NDEBUG
            // for debugging purpose only
            std::cout << "OnGarbageCollectionStart" << std::endl;
#endif

            _inducedGCNumber.store(number);
            _objectCount = 0;
            _totalSize = 0;
            _duration = 0;
            _startTimestamp = OpSysTools::GetHighPrecisionTimestamp();
            if (auto* stats = _pReferenceChainBenchmarkStats.get())
            {
                std::lock_guard lock(_histogramLock);
                stats->gcNumber = number;
                stats->start = rc::Now();
                _diagnostics->Emit("dumpStart", number, stats->dumpId, [](auto&) {});
            }
        }
    }
}

void HeapSnapshotManager::OnGarbageCollectionEnd(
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
    uint32_t memPressure)
{
    // TODO: store sizes to decide whether or nor a heap snapshot should start
    _gen2Size = gen2Size;
    _lohSize = lohSize;
    _pohSize = pohSize;
    _memPressure = memPressure;

    if (_isHeapDumpInProgress.load())
    {
        if (number == _inducedGCNumber.load())
        {
#ifndef NDEBUG
            // for debugging purpose only
            //std::cout << "OnGarbageCollectionEnd" << std::endl;
#endif

            // the induced GC triggered to generate the heap snapshot has ended
            _inducedGCNumber.store(-1);
            _isHeapDumpInProgress.store(false);

            // keep track of the last metrics
            _lastOldHeapSize = gen2Size + lohSize + pohSize;
            _lastMemPressure = memPressure;

            _lastTimestamp = OpSysTools::GetHighPrecisionTimestamp();
            _duration = static_cast<uint64_t>((_lastTimestamp - _startTimestamp).count() / 1000000);

            OnEndGCDump();

            // NOTE: don't reset object count and duration so it can be used by metrics
            //       --> will be reset when the collection starts
        }
        else if (_isReferenceChainBenchmarkEnabled)
        {
            _diagnostics->Emit("decision", number, 0, [](auto& out) { out << ",\"decision\":\"busy\""; });
        }
    }
    else
    {
        auto decision = StartAsyncSnapshotIfNeeded();
        if (_isReferenceChainBenchmarkEnabled)
        {
            _diagnostics->Emit("decision", number, 0, [&](auto& out) {
                out << ",\"decision\":\"" << decision << "\",\"generation\":" << generation
                    << ",\"reason\":" << static_cast<uint32_t>(reason);
            });
        }
    }
}

// the heuristic to trigger a heap snapshot is the following:
//  - the memory pressure must be greater than the configured threshold
//  - wait for the configured interval since the previous one
const char* HeapSnapshotManager::StartAsyncSnapshotIfNeeded()
{
    // Cannot start a GC dump while one is in progress, pending start, or pending cleanup.
    if (_session != 0 || _shouldStartHeapDump.load() || _shouldCleanupHeapDumpSession.load())
    {
        return "busy";
    }

    auto now = OpSysTools::GetHighPrecisionTimestamp();

    if (!_snapshotCooldown.IsAllowed(now))
    {
        return "cooldown";
    }

    // Note: if the memory pressure is set to 0 in the configuration, a snapshot will be generated at each interval
    //       (used for testing purpose)
    if (_memPressureThreshold > 0)
    {
        if (_memPressure < _memPressureThreshold)
        {
            return "pressure";
        }
    }

    if (_lastTimestamp == 0ns)
    {
        _lastTimestamp = now;

        if (!_delayFirstSnapshot)
        {
            _shouldStartHeapDump.store(true);
            return "requested";
        }
        return "delayFirst";
    }
    else
    {
        auto durationSinceLastSnapshot = now - _lastTimestamp;
        if (durationSinceLastSnapshot < _heapDumpInterval)
        {
            return "interval";
        }
        _shouldStartHeapDump.store(true);
        return "requested";
    }
}

void HeapSnapshotManager::LogRuntimeVersionRangeOnce()
{
    if (_runtimeVersionLogged)
    {
        return;
    }
    _runtimeVersionLogged = true;

    if (_pRuntimeInfo == nullptr)
    {
        return;
    }

    // The CLR version is already computed once by CorProfilerCallback and shared
    // via IRuntimeInfo.
    const bool isDesktop = _pRuntimeInfo->IsDotnetFramework();
    const uint16_t major = _pRuntimeInfo->GetMajorVersion();
    const uint16_t minor = _pRuntimeInfo->GetMinorVersion();

    // The GCDesc reader's MethodTable flag bit and GCDesc encoding have been
    // validated against .NET 6 through 10.
    // Outside that range we do not disable the feature -- the runtime self-test
    // governs actual behavior -- but we record a diagnostic note.
    bool isTestedRange;
    if (isDesktop)  // this should never happen (check done in CorProfilerCallback)
    {
        isTestedRange = false;
    }
    else
    {
        isTestedRange = (major >= 6 && major <= 10);
    }

    Log::Info("HeapSnapshotManager: detected runtime ",
              (isDesktop ? ".NET Framework (desktop CLR)" : ".NET Core/.NET"),
              " version ", major, ".", minor,
              isTestedRange
                  ? ". GCDesc reference-chain reader has been validated for this runtime."
                  : ". This runtime is outside the validated range (.NET 6-10); "
                    "the GCDesc self-test will determine whether reference-chain traversal stays enabled.");
}

void HeapSnapshotManager::StartGCDump()
{
    if (_session != 0)
    {
        if (_isReferenceChainBenchmarkEnabled)
        {
            _diagnostics->Emit("sessionBusy", -1, 0, [](auto&) {});
        }
        // TODO: log a message and probably stop the current session
        return;
    }

    LogRuntimeVersionRangeOnce();

    // The cache outlives a dump, so a module unloaded since the last one leaves it with
    // ClassIDs pointing to freed MethodTables. Dropping them here, before any traversal
    // can look one up, also avoids attributing a freshly loaded type to whatever used
    // to live at the same address.
    if (_pInlineVTCache != nullptr && _pInlineVTCache->DropCacheIfModuleUnloaded())
    {
        Log::Debug("InlineVTCache: cleared after a module unload.");
    }

    bool faultGuardAvailable = MemoryFaultGuard::EnsureInstalled();
    if (!faultGuardAvailable && !_faultGuardUnavailable)
    {
        Log::Error("Reference-chain traversal is skipped for this heap snapshot because "
                   "memory fault recovery is unavailable. Heap class histograms are unaffected.");
    }
    _faultGuardUnavailable = !faultGuardAvailable;

    // reset the class histogram and reference tree
    {
        std::lock_guard lock(_histogramLock);
        auto* stats = _pReferenceChainBenchmarkStats.get();
        if (stats && stats->dumpId && (!_classHistogram.empty() || !_typeReferenceTree->IsEmpty()))
        {
            _diagnostics->Emit("exportInvalid", stats->gcNumber, stats->dumpId, [](auto& out) {
                out << ",\"reason\":\"overwritten\"";
            });
        }
        _classHistogram.clear();
        _typeReferenceTree->Clear();
        if (stats)
        {
            stats->Reset(_classHistogram.bucket_count(), _typeReferenceTree->_roots.bucket_count());
        }

        // Create/reset the traverser so it is ready to process roots during GC callbacks.
        // InlineVTCache is persisted across dumps to avoid re-inspecting types for inline VTs.
        // Visited bitmap pages are allocated lazily up to a fixed per-dump memory budget.
        //
        // If a raw object-header/GCDesc reader previously failed its self-test, do not
        // create the traverser: the reference tree is skipped while the class histogram runs.
        if (!faultGuardAvailable)
        {
            // A skipped dump breaks a streak of dumps that exhausted their fault
            // budgets; otherwise non-consecutive failures could disable traversal.
            _consecutiveFaultyDumps = 0;
            _pReferenceChainTraverser.reset();
        }
        else if (_disableCause != DisableCause::None)
        {
            _pReferenceChainTraverser.reset();
        }
        else
        {
            _pReferenceChainTraverser = std::make_unique<ReferenceChainTraverser>(
                _pCorProfilerInfo, _pFrameStore, *_typeReferenceTree, *_pInlineVTCache,
                ReferenceChainTraverser::DefaultVisitedMemoryLimitBytes,
                _isReferenceChainBenchmarkEnabled, stats ? &stats->storage : nullptr);
        }

        _cachedItemsSize.store(0, std::memory_order_relaxed);
    }

    // creating an EventPipe session with the right keywords/verbosity on the .NET profider triggers a GC heap dump
    // i.e. an induced GC will be started and specific BulkXXX events will be emitted while dumping the surviving objects in the managed heap
    // Read https://chnasarre.medium.com/net-gcdump-internals-fcce5d327be7?source=friends_link&sk=3225ff119458adafc0e6935951fcc323 for more details
    //
    // no need to add TypeKeyword or GCHeapAndTypeNamesKeyword because ICorProfilerInfo allows us
    // to directly get the name of the types
    UINT64 activatedKeywords = 0x900000;    // GCHeapDumpKeyword and ManagedHeapCollectKeyword

    uint32_t verbosity = 5; // verbose verbosity
    COR_PRF_EVENTPIPE_PROVIDER_CONFIG providers[1] =
    {
        COR_PRF_EVENTPIPE_PROVIDER_CONFIG{
            WStr("Microsoft-Windows-DotNETRuntime"),
            activatedKeywords,
            verbosity,
            nullptr},
    };

    // Maybe this is sort of synchronous so we won't get the session before some events might be received.
    // It might also imply that _session won't be set when the induced GC ends; i.e. impossible to cleanup
    // --> clean up in the loop or when the next snapshot is triggered
    auto* stats = _pReferenceChainBenchmarkStats.get();
    if (stats)
    {
        _diagnostics->Emit("sessionStart", -1, stats->dumpId, [](auto&) {});
    }
    _isHeapDumpInProgress.store(true);
    auto begin = stats ? rc::Now() : 0ns;
    auto hr = _pCorProfilerInfo->EventPipeStartSession(1, providers, false, &_session);
    if (stats)
    {
        auto elapsed = rc::Now() - begin;
        _diagnostics->Emit("sessionReturn", -1, stats->dumpId, [&](auto& out) {
            out << ",\"sessionMs\":" << rc::Ms(elapsed) << ",\"hresult\":" << static_cast<int32_t>(hr);
        });
    }
    if (FAILED(hr))
    {
        _session = 0;
        _isHeapDumpInProgress.store(false);
        Log::Error("Failed to start event pipe session with hr=0x", std::hex, hr, std::dec, " for heap snapshot.");
    }
}

void HeapSnapshotManager::LogDumpDiagnostics()
{
    std::lock_guard lock(_histogramLock);
    auto& stats = *_pReferenceChainBenchmarkStats;
    auto* walk = _pReferenceChainTraverser.get();
    auto elapsed = rc::Now() - stats.start;
    stats.completed = true;
    _diagnostics->Emit("dumpEnd", stats.gcNumber, stats.dumpId, [&](auto& out) {
        out << ",\"dumpMs\":" << rc::Ms(elapsed)
            << ",\"nodeBatches\":" << stats.nodeBatches << ",\"edgeBatches\":" << stats.edgeBatches
            << ",\"rootBatches\":" << stats.rootBatches << ",\"staticBatches\":" << stats.staticBatches
            << ",\"mode\":\"" << (stats.histogramOnly || !walk ? "histogram" : "walk") << "\"";
        if (stats.nodeBatches)
        {
            out << ",\"objects\":" << _objectCount << ",\"liveBytes\":" << _totalSize;
        }
        if (stats.edgeBatches)
        {
            out << ",\"runtimeEdges\":" << stats.runtimeEdges;
        }
        if (stats.cpu && stats.handlers.callbacks && stats.handlers.valid)
        {
            out << ",\"callbackCpuMs\":" << rc::Ms(*stats.cpu);
        }
        stats.handlers.Write(out, stats.pause, walk ? walk->GetWalkTime() : 0ns);
        if (walk && !stats.histogramOnly)
        {
            out << ",\"classLookupFailed\":" << stats.classLookupFailed << ",\"sizeLookupFailed\":" << stats.sizeLookupFailed
                << ",\"weakObserved\":" << stats.weakObserved << ",\"interiorSkipped\":" << stats.interiorSkipped;
            walk->WriteDiagnostics(out);
        }
        else
        {
            const char* skipReason = _disableCause == DisableCause::RepeatedFaults ? "repeatedFaults" : "layoutDisabled";
            out << ",\"skipReason\":\"" << (stats.histogramOnly ? "configured" :
                    (_faultGuardUnavailable ? "faultGuard" : skipReason)) << "\"";
        }
        // The inline cache, serializers and exported buffers are not part of
        // this traversal-only high water mark. Never score it as a full peak.
        out << ",\"completePeakAvailable\":false,\"exportInvalid\":" << (stats.exportInvalid ? "true" : "false")
            << ",\"pendingTypes\":" << _pInlineVTCache->GetPendingTypeCount()
            << ",\"cacheBytes\":" << _pInlineVTCache->GetMemorySize();
        const auto& peak = stats.storage.peak;
        out << ",\"peakTrackedBytes\":" << peak.Total() << ",\"bitmapBytes\":" << peak.bitmap
            << ",\"vectorBytes\":" << peak.vectors << ",\"treeBytes\":" << peak.tree
            << ",\"histogramBytes\":" << peak.histogram << ",\"rootIndexBytes\":" << peak.rootIndex
            << ",\"transientBytes\":" << peak.transient;
    });
}

void HeapSnapshotManager::OnEndGCDump()
{
#ifndef NDEBUG
    // for debugging purpose only
    std::cout << _objectCount << " objects for " << _totalSize / (1024 * 1024) << " MB during " << _duration << "ms" << std::endl
              << std::endl;
#endif

    if (_isReferenceChainBenchmarkEnabled)
    {
        LogDumpDiagnostics();
        Log::Debug("Reference chain benchmark heap: duration_ms=", _duration,
                   ", objects=", _objectCount,
                   ", bytes=", _totalSize);

        if (_pReferenceChainBenchmarkStats != nullptr)
        {
            const auto& observed = _pReferenceChainBenchmarkStats->observedRoots;
            Log::Debug("Reference chain benchmark roots observed: stack=", observed[static_cast<size_t>(RootCategory::Stack)],
                       ", static=", observed[static_cast<size_t>(RootCategory::StaticVariable)],
                       ", finalizer=", observed[static_cast<size_t>(RootCategory::Finalizer)],
                       ", handle=", observed[static_cast<size_t>(RootCategory::Handle)],
                       ", pinning=", observed[static_cast<size_t>(RootCategory::Pinning)],
                       ", conditional_weak_table=", observed[static_cast<size_t>(RootCategory::ConditionalWeakTable)],
                       ", com=", observed[static_cast<size_t>(RootCategory::COM)],
                       ", other=", observed[static_cast<size_t>(RootCategory::Other)],
                       ", unknown=", observed[static_cast<size_t>(RootCategory::Unknown)]);

            Log::Debug("Reference chain benchmark root decisions: observed=",
                       _pReferenceChainBenchmarkStats->rootAddresses.size() + _pReferenceChainBenchmarkStats->duplicateAddresses,
                       ", traversal_calls=", _pReferenceChainBenchmarkStats->traversalCalls,
                       ", duplicate_addresses=", _pReferenceChainBenchmarkStats->duplicateAddresses,
                       ", interior_skipped=", _pReferenceChainBenchmarkStats->interiorSkipped,
                       ", weak_observed=", _pReferenceChainBenchmarkStats->weakObserved,
                       ", class_lookup_failed=", _pReferenceChainBenchmarkStats->classLookupFailed,
                       ", size_lookup_failed=", _pReferenceChainBenchmarkStats->sizeLookupFailed,
                       ", root_get_class_calls=", _pReferenceChainBenchmarkStats->rootGetClassFromObjectCalls);
        }
    }

    // Log traversal statistics.
    // Traversal itself was done incrementally during OnBulkRoot* callbacks.
    if (_pReferenceChainTraverser)
    {
        if (_isReferenceChainBenchmarkEnabled)
        {
            // Benchmark stats enumerate the same tree the exporter clears.
            std::lock_guard lock(_histogramLock);
            _pReferenceChainTraverser->LogStats();
        }
        else
        {
            _pReferenceChainTraverser->LogStats();
        }

        _lastTraversalFaultCount = _pReferenceChainTraverser->GetFaultCount();

        // Policy separating the permanent layout-level signal from transient
        // traversal stop reasons:
        //  1. Self-test failure is systemic (our MethodTable/GCDesc model is wrong)
        //     -> disable permanently.
        //  2. Faults that exhausted the budget are data-local -> tolerate a single
        //     bad dump, but disable if it keeps happening dump after dump.
        //  3. Unexpected exceptions or an unavailable fault guard abort only this dump
        //     and do not count as fault-budget exhaustion.
        //  4. Otherwise the dump was clean (or recovered from a few faults) -> reset
        //     the consecutive-faulty-dump counter.
        // In all cases the class histogram is unaffected and continues to be produced.
        if (!_pReferenceChainTraverser->IsGCDescTrusted())
        {
            _disableCause = DisableCause::Layout;
            Log::Warn("Reference-chain traversal has been disabled for the remainder of the process "
                      "because a raw CLR layout reader failed its self-test. "
                      "Heap class histograms are unaffected.");
        }
        else if (_pReferenceChainTraverser->GetStopReason() ==
                 ReferenceChainTraverser::TraversalStopReason::FaultBudgetExhausted)
        {
            _consecutiveFaultyDumps++;
            Log::Warn("Reference-chain traversal was cut short by ", _lastTraversalFaultCount,
                      " memory access fault(s) (", _consecutiveFaultyDumps,
                      " consecutive dump(s)). The reference tree for this dump is partial.");

            if (_consecutiveFaultyDumps >= MaxConsecutiveFaultyDumps)
            {
                _disableCause = DisableCause::RepeatedFaults;
                Log::Warn("Reference-chain traversal has been disabled for the remainder of the process "
                          "after ", MaxConsecutiveFaultyDumps, " consecutive dumps hit the memory access "
                          "fault budget. Heap class histograms are unaffected.");
            }
        }
        else if (_pReferenceChainTraverser->GetStopReason() ==
                 ReferenceChainTraverser::TraversalStopReason::UnexpectedException)
        {
            _consecutiveFaultyDumps = 0;
            Log::Warn("Reference-chain traversal was cut short by an unexpected exception. "
                      "The reference tree for this dump is partial. "
                      "Heap class histograms are unaffected.");
        }
        else if (_pReferenceChainTraverser->GetStopReason() ==
                 ReferenceChainTraverser::TraversalStopReason::FaultGuardUnavailable)
        {
            _consecutiveFaultyDumps = 0;
            _faultGuardUnavailable = true;
            Log::Error("Reference-chain traversal was cut short because memory fault recovery "
                       "became unavailable. Heap class histograms are unaffected.");
        }
        else if (_pReferenceChainTraverser->GetStopReason() ==
                 ReferenceChainTraverser::TraversalStopReason::VisitedMemoryBudgetExhausted)
        {
            _consecutiveFaultyDumps = 0;
            Log::Warn("Reference-chain traversal reached its visited-address memory budget. "
                      "The reference tree for this dump is partial. "
                      "Heap class histograms are unaffected.");
        }
        else
        {
            if (_lastTraversalFaultCount > 0)
            {
                Log::Debug("Reference-chain traversal recovered from ", _lastTraversalFaultCount,
                           " memory access fault(s) this dump.");
            }
            _consecutiveFaultyDumps = 0;
        }

        // Traversal only runs during this dump's GC callbacks. All policy state
        // needed by future dumps has now been copied to the manager, so release
        // the dump-local visited bitmap and traversal stack promptly.
        if (auto* stats = _pReferenceChainBenchmarkStats.get())
        {
            std::lock_guard lock(_histogramLock);
            _pReferenceChainTraverser.reset();
            stats->storage.ReleaseTraversal();
        }
        else
        {
            _pReferenceChainTraverser.reset();
        }
    }

    if (_pInlineVTCache != nullptr && Log::IsDebugEnabled())
    {
        Log::Debug("InlineVTCache memory: ", _pInlineVTCache->GetMemorySize(), " bytes (",
                   _pInlineVTCache->GetEntryCount(), " types with inline VTs)");
    }

    _snapshotCooldown.OnDumpEnd(_lastTimestamp);

    // DEBUG: we cannot stop here the session + start/stop a fake one to reset the keywords/verbosity
    //        because it could deadlock the GC
    _shouldCleanupHeapDumpSession.store(true);
}

bool HeapSnapshotManager::CleanupSession()
{
    auto* stats = _pReferenceChainBenchmarkStats.get();
    bool complete = false;
    if (_session != 0)
    {
        auto begin = stats ? rc::Now() : 0ns;
        auto hr = _pCorProfilerInfo->EventPipeStopSession(_session);
        complete = SUCCEEDED(hr);
        _session = 0;
        if (stats)
        {
            auto elapsed = rc::Now() - begin;
            _diagnostics->Emit("sessionStop", stats->gcNumber, stats->dumpId, [&](auto& out) {
                out << ",\"stopMs\":" << rc::Ms(elapsed) << ",\"hresult\":" << static_cast<int32_t>(hr);
            });
        }
    }
    else
    {
        // TODO: could this happen if the dedicated thread is scheduled BEFORE the GC End callback returns?
    }

    _snapshotCooldown.OnCleanupDone(OpSysTools::GetHighPrecisionTimestamp());

    // Before the fix of https://github.com/dotnet/runtime/issues/121462, it is needed to start
    // and stop a session JUST to reset the keywords/verbosity of the Microsoft-Windows-DotNETRuntime provider
    if (_runtimeSessionKeywords != 0)
    {
        COR_PRF_EVENTPIPE_PROVIDER_CONFIG providers[] = {
            {WStr("Microsoft-Windows-DotNETRuntime"),
             _runtimeSessionKeywords,
             _runtimeSessionVerbosity,
             nullptr}};
        EVENTPIPE_SESSION tempSession = 0;
        if (stats)
        {
            _diagnostics->Emit("resetSessionStart", stats->gcNumber, stats->dumpId, [](auto&) {});
        }
        auto begin = stats ? rc::Now() : 0ns;
        HRESULT hr = _pCorProfilerInfo->EventPipeStartSession(
            1,
            providers,
            false,
            &tempSession);
        bool started = SUCCEEDED(hr) && tempSession != 0;
        if (stats)
        {
            auto elapsed = rc::Now() - begin;
            _diagnostics->Emit("resetSessionReturn", stats->gcNumber, stats->dumpId, [&](auto& out) {
                out << ",\"sessionMs\":" << rc::Ms(elapsed) << ",\"hresult\":" << static_cast<int32_t>(hr)
                    << ",\"started\":" << (started ? "true" : "false");
            });
        }
        if (!started)
        {
            return false;
        }
        begin = stats ? rc::Now() : 0ns;
        hr = _pCorProfilerInfo->EventPipeStopSession(tempSession);
        if (stats)
        {
            auto elapsed = rc::Now() - begin;
            _diagnostics->Emit("resetSessionStop", stats->gcNumber, stats->dumpId, [&](auto& out) {
                out << ",\"stopMs\":" << rc::Ms(elapsed) << ",\"hresult\":" << static_cast<int32_t>(hr);
            });
        }
        complete &= SUCCEEDED(hr);
    }
    return complete;
}

HeapSnapshotManager::MemoryStats HeapSnapshotManager::ComputeMemoryStats() const
{
    std::lock_guard<std::recursive_mutex> lock(_histogramLock);

    MemoryStats stats{};
    stats.baseSize = sizeof(HeapSnapshotManager);
    stats.histogramBuckets = _classHistogram.bucket_count();
    stats.histogramCount = _classHistogram.size();
    stats.histogramMapSize = stats.histogramBuckets * (sizeof(ClassID) + sizeof(ClassHistogramEntry) + sizeof(void*));

    // Calculate memory for each ClassHistogramEntry
    for (const auto& [classId, entry] : _classHistogram)
    {
        stats.histogramEntriesSize += sizeof(ClassHistogramEntry);
        // Add the capacity of the ClassName string
        stats.histogramEntriesSize += entry.ClassName.capacity();
    }

    return stats;
}

size_t HeapSnapshotManager::GetMemorySize() const
{
    std::lock_guard<std::recursive_mutex> lock(_histogramLock);

    size_t totalSize = sizeof(HeapSnapshotManager);

    // Calculate container overhead on-demand
    totalSize += _classHistogram.bucket_count() * (sizeof(ClassID) + sizeof(ClassHistogramEntry) + sizeof(void*));

    // Add cached items size (updated incrementally)
    totalSize += _cachedItemsSize.load(std::memory_order_relaxed);

    return totalSize;
}

void HeapSnapshotManager::LogMemoryBreakdown() const
{
    auto stats = ComputeMemoryStats();

    Log::Debug("HeapSnapshotManager Memory Breakdown:");
    Log::Debug("  Base object size:        ", stats.baseSize, " bytes");
    Log::Debug("  Histogram map storage:   ", stats.histogramMapSize, " bytes (", stats.histogramCount, " entries, ", stats.histogramBuckets, " buckets)");
    Log::Debug("  ClassHistogramEntry:     ", stats.histogramEntriesSize, " bytes");
    Log::Debug("  Total memory:            ", stats.GetTotal(), " bytes (", (stats.GetTotal() / 1024.0), " KB)");
}