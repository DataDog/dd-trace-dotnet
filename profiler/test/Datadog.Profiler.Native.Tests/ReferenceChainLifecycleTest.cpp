// Unless explicitly stated otherwise all files in this repository are licensed under the Apache 2 License.
// This product includes software developed at Datadog (https://www.datadoghq.com/). Copyright 2022 Datadog, Inc.

#ifndef NOMINMAX
#define NOMINMAX
#endif

#include "ClrEventsParser.h"
#include "HeapSnapshotManager.h"
#include "MockProfilerInfo.h"
#include "ProfilerMockedInterface.h"
#include "ReferenceChainDiagnosticLog.h"
#include "ReferenceChainTraverser.h"
#include "gmock/gmock.h"
#include <future>

using namespace std::chrono_literals;
using testing::HasSubstr;
using testing::Not;
using testing::Return;
namespace rc = ReferenceChainDiagnostics;

namespace {
class Frames final : public IFrameStore
{
public:
    std::pair<bool, FrameInfoView> GetFrame(uintptr_t) override
    {
        return {};
    }
    bool GetTypeName(ClassID, std::string& name) override
    {
        name = "Node";
        return true;
    }
    bool GetTypeName(ClassID, std::string_view& name) override
    {
        name = "Node";
        return true;
    }
    size_t GetMemorySize() const override
    {
        return 0;
    }
    void LogMemoryBreakdown() const override
    {
    }
};

struct Node
{
    ClassID type;
    Node* next;
};

class Runtime final : public MockProfilerInfo
{
public:
    HRESULT resetStart = S_OK;
    HRESULT resetStop = S_OK;
    bool invalidLayout = false;
    int resets = 0;

    STDMETHOD(EventPipeStartSession)(UINT32, COR_PRF_EVENTPIPE_PROVIDER_CONFIG providers[], BOOL, EVENTPIPE_SESSION* session) override
    {
        if (providers[0].keywords == 0x900000)
        {
            *session = 1;
            return S_OK;
        }
        resets++;
        *session = SUCCEEDED(resetStart) ? 2 : 0;
        return resetStart;
    }

    STDMETHOD(EventPipeStopSession)(EVENTPIPE_SESSION session) override
    {
        return session == 1 ? S_OK : resetStop;
    }
    STDMETHOD(GetClassFromObject)(ObjectID address, ClassID* type) override
    {
        *type = reinterpret_cast<Node*>(address)->type;
        return S_OK;
    }
    STDMETHOD(GetObjectSize2)(ObjectID, SIZE_T* size) override
    {
        *size = sizeof(Node);
        return S_OK;
    }
    STDMETHOD(GetClassLayout)(ClassID, COR_FIELD_OFFSET[], ULONG, ULONG* fields, ULONG* size) override
    {
        *fields = invalidLayout ? 0 : 1;
        *size = sizeof(Node);
        return S_OK;
    }
};
} // namespace

// No runtime or live objects. Feed the parser synchronous EventPipe payloads;
// step the manager's normal scheduling loop explicitly, without wall-clock waits.
class ReferenceChainLifecycleTest : public testing::Test
{
protected:
    testing::NiceMock<MockConfiguration> config;
    Runtime runtime;
    Frames frames;
    std::unique_ptr<MetricsRegistry> metrics;
    std::vector<std::string> rows;
    std::unique_ptr<HeapSnapshotManager> manager;
    std::unique_ptr<ClrEventsParser> parser;
    const bool previousDebugLogging = Log::IsDebugEnabled();
    ptrdiff_t layout[4] = {-static_cast<ptrdiff_t>(sizeof(void*)), sizeof(void*), 1, GCDesc::Flag_ContainsPointers};
    std::array<Node, MaxTreeDepth + 1> nodes{};

    void SetUp() override
    {
        Log::SetDebugEnabled(true);
    }

    void TearDown() override
    {
        Finish();
        Log::SetDebugEnabled(previousDebugLogging);
    }

    void Init(bool snapshots, bool histogram, uint32_t format = 5)
    {
        ON_CALL(config, GetReferenceTreeFormat()).WillByDefault(Return(format));
        ON_CALL(config, IsHeapSnapshotSkipTraversal()).WillByDefault(Return(histogram));
        if (snapshots)
        {
            metrics = std::make_unique<MetricsRegistry>();
            manager = std::make_unique<HeapSnapshotManager>(&config, &runtime, &frames, nullptr, nullptr, *metrics, nullptr, nullptr);
        }
        parser = std::make_unique<ClrEventsParser>(nullptr, nullptr, nullptr, &config, manager.get());
        const bool enabled = Log::IsDebugEnabled() && (format & ReferenceTreeFormat_BenchmarkDiagnostics) != 0;
        EXPECT_EQ(enabled, parser->_diagnostics != nullptr);
        if (manager != nullptr)
        {
            EXPECT_EQ(manager->_diagnostics, parser->_diagnostics);
            EXPECT_EQ(enabled, manager->_pReferenceChainBenchmarkStats != nullptr);
        }
        if (parser->_diagnostics != nullptr)
        {
            parser->_diagnostics = std::make_shared<rc::Recorder>([this](const std::string& row) { rows.push_back(row); });
            if (manager != nullptr)
            {
                manager->_diagnostics = parser->_diagnostics;
            }
        }
        parser->Register(manager.get());
        for (size_t i = 0; i < nodes.size(); i++)
        {
            nodes[i] = {reinterpret_cast<ClassID>(&layout[3]), i + 1 == nodes.size() ? nullptr : &nodes[i + 1]};
        }
    }

    void Finish()
    {
        parser.reset();
        manager.reset(); // joins the diagnostic worker before reading rows
    }

    template <typename T>
    void Send(DWORD id, const T& payload, DWORD version = 1)
    {
        parser->ParseEvent(1ms, version, ClrEventsParser::KEYWORD_GC, id, sizeof(payload), reinterpret_cast<LPCBYTE>(&payload));
    }

    void Begin(uint32_t number, uint32_t reason = GCReason::Induced)
    {
        Send(9, GCSuspendEEBeginV1Payload{COR_PRF_SUSPEND_FOR_GC, number - 1, 1});
        Send(1, GCStartPayload{number, 2, reason, GCType::NonConcurrentGC}, 2);
    }

    void End(uint32_t number)
    {
        Send(2, GCEndPayload{number, 2});
        Send(3, uint16_t{1});
    }

    void Tick()
    {
        manager->MainLoopIteration();
    }

    void CheckReleased()
    {
        EXPECT_EQ(nullptr, manager->_pReferenceChainTraverser.get());
        if (auto* stats = manager->_pReferenceChainBenchmarkStats.get())
        {
            EXPECT_EQ(0u, stats->storage.current.bitmap);
            EXPECT_EQ(0u, stats->storage.current.vectors);
        }
    }

    void Request(uint32_t number)
    {
        Begin(number, GCReason::AllocSmall);
        End(number);
        Tick();
        if (auto* walk = manager->_pReferenceChainTraverser.get())
        {
            EXPECT_EQ(manager->_diagnostics != nullptr, walk->_benchmarkStats != nullptr);
            EXPECT_EQ(manager->_diagnostics != nullptr, walk->_storage != nullptr);
            EXPECT_EQ(Log::IsDebugEnabled(), walk->_logTraversalDuration);
        }
    }

    void Bulk()
    {
        struct
        {
            GCBulkNodePayload header;
            GCBulkNodeValue node;
        } batch{{0, 1, 1}, {reinterpret_cast<uintptr_t>(&nodes[0]), sizeof(Node), nodes[0].type, 1}};
        struct
        {
            GCBulkRootEdgePayload header;
            GCBulkRootEdgeValue root;
        } roots{{0, 1, 1}, {batch.node.Address, GCRootKind::Stack, GCRootFlags::None, 0}};
        Send(EVENT_GC_BULK_NODE, batch);
        Send(EVENT_GC_BULK_ROOT_EDGE, roots);
    }

    void ExhaustFaultBudget()
    {
        auto* walk = manager->_pReferenceChainTraverser.get();
        ASSERT_NE(nullptr, walk);
        for (uint32_t i = 0; i < ReferenceChainTraverser::MaxFaultsPerDump; i++)
        {
            walk->OnTraversalFault();
        }
    }

    std::string Row(const std::string& event, size_t index = 0)
    {
        for (const auto& row : rows)
        {
            if (row.find("\"event\":\"" + event + "\"") != std::string::npos && index-- == 0)
            {
                return row;
            }
        }
        ADD_FAILURE() << "Missing " << event;
        return {};
    }
};

TEST_F(ReferenceChainLifecycleTest, RejectsUnrelatedMismatchedAndMalformedSuspensionsDuringBackgroundGc)
{
    Init(false, false);
    Send(9, GCSuspendEEBeginV1Payload{COR_PRF_SUSPEND_FOR_GC, 7, 1});
    Send(1, GCStartPayload{8, 2, GCReason::AllocSmall, GCType::BackgroundGC}, 2);
    Send(3, uint16_t{1});
    Send(9, GCSuspendEEBeginV1Payload{COR_PRF_SUSPEND_FOR_INPROC_DEBUGGER, 8, 1});
    Send(3, uint16_t{1});
    Send(9, GCSuspendEEBeginV1Payload{COR_PRF_SUSPEND_FOR_GC, 9, 1});
    Send(3, uint16_t{1});
    Send(9, uint16_t{1});
    Send(3, uint16_t{1});
    Send(9, GCSuspendEEBeginV1Payload{COR_PRF_SUSPEND_FOR_GC_PREP, 8, 1});
    Send(3, uint16_t{1});
    Finish();
    EXPECT_THAT(Row("restartEnd"), HasSubstr("\"suspensionMs\":"));
    for (size_t i = 1; i < 4; i++)
    {
        EXPECT_THAT(Row("restartEnd", i), Not(HasSubstr("suspensionMs")));
        EXPECT_THAT(Row("restartEnd", i), Not(HasSubstr("gcNumber")));
    }
    EXPECT_THAT(Row("restartEnd", 4), HasSubstr("\"suspensionMs\":"));
}

TEST_F(ReferenceChainLifecycleTest, UsesGcStartForForegroundPausesAndRestoredBackgroundIndexForPreparation)
{
    Init(false, false);
    Send(9, GCSuspendEEBeginV1Payload{COR_PRF_SUSPEND_FOR_GC, 7, 1});
    Send(1, GCStartPayload{8, 2, GCReason::AllocSmall, GCType::BackgroundGC}, 2);
    Send(3, uint16_t{1});
    for (uint32_t number : {9u, 10u})
    {
        Send(9, GCSuspendEEBeginV1Payload{COR_PRF_SUSPEND_FOR_GC, 8, 1});
        Send(1, GCStartPayload{number, 0, GCReason::AllocSmall, GCType::ForegroundGC}, 2);
        Send(2, GCEndPayload{number, 0});
        Send(3, uint16_t{1});
    }
    Send(9, GCSuspendEEBeginV1Payload{COR_PRF_SUSPEND_FOR_GC_PREP, 8, 1});
    Send(3, uint16_t{1});
    Finish();
    size_t index = 0;
    for (int number : {8, 9, 10, 8})
    {
        auto id = "\"gcNumber\":" + std::to_string(number) + ",";
        EXPECT_THAT(Row("suspendBegin", index), HasSubstr(id));
        EXPECT_THAT(Row("restartEnd", index), HasSubstr(id));
        EXPECT_THAT(Row("restartEnd", index), HasSubstr("\"suspensionMs\":"));
        ++index;
    }
}

TEST_F(ReferenceChainLifecycleTest, AggregatesPackedNodeKeysAcrossInsertionAndLookup)
{
    Init(true, true);
    Request(1);
    Begin(2);
    struct alignas(ClassID) Batch
    {
        GCBulkNodePayload header;
        GCBulkNodeValue values[2];
    } batch{{0, 2, 1}, {{1, 24, nodes[0].type, 0}, {2, 32, nodes[0].type, 0}}};
    static_assert((offsetof(Batch, values) + offsetof(GCBulkNodeValue, TypeID)) % alignof(ClassID) != 0);
    Send(EVENT_GC_BULK_NODE, batch);
    End(2);
    Tick();
    EXPECT_THAT(manager->GetAndClearHeapSnapshotText(), HasSubstr("[\"Node\",2,56]"));
    Finish();
    EXPECT_THAT(Row("suspendBegin", 1), HasSubstr("\"gcNumber\":2,"));
    EXPECT_THAT(Row("dumpEnd"), HasSubstr("\"residualMs\":"));
}

TEST_F(ReferenceChainLifecycleTest, BenchmarkBitWithoutDebugLoggingSkipsDiagnosticsButStillExports)
{
    Log::SetDebugEnabled(false);
    Init(false, false);
    Begin(1);
    End(1);
    Finish();

    Init(true, false);
    Request(1);
    Begin(2);
    Bulk();
    End(2);
    Tick();
    EXPECT_FALSE(manager->GetAndClearHeapSnapshotText().empty());
    EXPECT_FALSE(manager->GetAndClearReferenceTreeContent().empty());
    Finish();
    EXPECT_TRUE(rows.empty());
}

TEST_F(ReferenceChainLifecycleTest, HeapStatsReportPinnedObjectsAndHandlesButOnlyV2HasPoh)
{
    Init(false, false);
    Begin(1);
    GCHeapStatsV1Payload v1{};
    v1.PinnedObjectCount = 2;
    v1.GCHandleCount = 3;
    Send(4, v1);
    End(1);
    Begin(2);
    GCHeapStatsV2Payload v2{};
    v2.PinnedObjectCount = 4;
    v2.GCHandleCount = 5;
    v2.GenerationSize4 = 6;
    Send(4, v2, 2);
    End(2);
    Finish();
    EXPECT_THAT(Row("heapStats"), HasSubstr("\"pinnedObjects\":2,\"handles\":3"));
    EXPECT_THAT(Row("heapStats"), Not(HasSubstr("pohBytes")));
    EXPECT_THAT(Row("heapStats", 1), HasSubstr("\"pinnedObjects\":4,\"handles\":5"));
    EXPECT_THAT(Row("heapStats", 1), HasSubstr("\"pohBytes\":6"));
}

TEST_F(ReferenceChainLifecycleTest, DisabledControlSeparatesInducedAndPressureDecisions)
{
    Init(false, false);
    for (auto reason : {1u, 7u, 9u, 10u})
    {
        Begin(reason, reason);
        End(reason);
    }
    Finish();
    EXPECT_THAT(Row("gcStart"), HasSubstr("\"induced\":true"));
    EXPECT_THAT(Row("gcStart", 1), HasSubstr("\"induced\":true"));
    EXPECT_THAT(Row("gcStart", 2), HasSubstr("\"induced\":false,\"memoryPressure\":true"));
    EXPECT_THAT(Row("gcStart", 3), HasSubstr("\"induced\":true"));
    EXPECT_THAT(Row("decision", 3), HasSubstr("\"decision\":\"disabled\""));
}

TEST_F(ReferenceChainLifecycleTest, PressureDecisionIsVisibleWithoutOpeningASession)
{
    ON_CALL(config, GetHeapSnapshotMemoryPressureThreshold()).WillByDefault(Return(90u));
    Init(true, false);
    Request(1);
    Finish();
    EXPECT_THAT(Row("decision"), HasSubstr("\"decision\":\"pressure\""));
    EXPECT_THAT(rows, Not(testing::Contains(HasSubstr("\"event\":\"sessionStart\""))));
}

TEST_F(ReferenceChainLifecycleTest, HistogramAndMissingBeginDoNotRequireATreeOrInventAPause)
{
    Init(true, true);
    Request(1);
    Send(1, GCStartPayload{2, 2, GCReason::Induced, GCType::NonConcurrentGC}, 2); // missing suspend begin
    Bulk();
    End(2);
    Tick();
    EXPECT_FALSE(manager->GetAndClearHeapSnapshotText().empty());
    EXPECT_TRUE(manager->GetAndClearReferenceTreeContent().empty());
    Finish();
    EXPECT_THAT(Row("dumpEnd"), HasSubstr("\"skipReason\":\"configured\""));
    EXPECT_THAT(Row("dumpEnd"), Not(HasSubstr("suspensionMs")));
    EXPECT_THAT(Row("histogramExport"), HasSubstr("\"exportStatus\":\"histogramOnly\""));
    EXPECT_EQ(0, runtime.resets);
    EXPECT_THAT(Row("cleanup"), HasSubstr("\"complete\":true"));
}

TEST_F(ReferenceChainLifecycleTest, ResetsCountersAndPreservesOutputAcrossCleanupAndDiagnosticsModes)
{
    std::string histogram;
    std::vector<IHeapSnapshotManager::FileEntry> tree;
    for (auto format : {5u, 1u})
    {
        Init(true, false, format);
        for (uint32_t i : {1u, 3u})
        {
            Request(i);
            Begin(i + 1);
            Bulk();
            End(i + 1);
            CheckReleased();
            if (i == 3)
            {
                Tick();
            }
            auto actualHistogram = manager->GetAndClearHeapSnapshotText();
            auto actualTree = manager->GetAndClearReferenceTreeContent();
            ASSERT_FALSE(actualHistogram.empty());
            ASSERT_FALSE(actualTree.empty());
            if (tree.empty())
            {
                histogram = actualHistogram;
                tree = actualTree;
            }
            EXPECT_EQ(histogram, actualHistogram);
            EXPECT_EQ(tree, actualTree);
            if (i == 1)
            {
                Tick();
            }
        }
        Finish();
        if (format == 1)
        {
            EXPECT_TRUE(rows.empty());
            continue;
        }
        for (size_t i = 0; i < 2; i++)
        {
            auto dump = Row("dumpEnd", i);
            EXPECT_THAT(dump, HasSubstr("\"dumpId\":" + std::to_string(i + 1)));
            EXPECT_THAT(dump, HasSubstr("\"acceptedRoots\":1,"));
            EXPECT_THAT(dump, HasSubstr("\"slots\":" + std::to_string(MaxTreeDepth) + ","));
            EXPECT_THAT(dump, HasSubstr("\"edges\":" + std::to_string(MaxTreeDepth) + ","));
            EXPECT_THAT(dump, HasSubstr("\"depthLoss\":1,"));
            EXPECT_THAT(dump, HasSubstr("\"residualMs\":"));
            EXPECT_THAT(dump, HasSubstr("\"completePeakAvailable\":false"));
            EXPECT_THAT(Row("treeExport", i), HasSubstr("\"exportStatus\":\"paired\""));
        }
        rows.clear();
    }
}

TEST_F(ReferenceChainLifecycleTest, ReportsResetFailuresAndSuccessfulResetSeparately)
{
    Init(true, true);
    manager->SetRuntimeSessionParameters(1, 5);
    for (uint32_t i : {1u, 3u, 5u})
    {
        runtime.resetStart = i == 1 ? E_FAIL : S_OK;
        runtime.resetStop = i == 3 ? E_FAIL : S_OK;
        Request(i);
        Begin(i + 1);
        End(i + 1);
        Tick();
    }
    Finish();
    EXPECT_EQ(3, runtime.resets);
    EXPECT_THAT(Row("resetSessionStart", 2), HasSubstr("\"dumpId\":3"));
    EXPECT_THAT(Row("resetSessionReturn"), HasSubstr("\"started\":false"));
    EXPECT_THAT(Row("resetSessionReturn", 1), HasSubstr("\"sessionMs\":"));
    EXPECT_THAT(Row("resetSessionStop"), HasSubstr("\"hresult\":-"));
    EXPECT_THAT(Row("resetSessionStop", 1), HasSubstr("\"stopMs\":"));
    EXPECT_THAT(Row("cleanup"), HasSubstr("\"complete\":false"));
    EXPECT_THAT(Row("cleanup", 1), HasSubstr("\"complete\":false"));
    EXPECT_THAT(Row("cleanup", 2), HasSubstr("\"complete\":true"));
}

TEST_F(ReferenceChainLifecycleTest, EarlyAndCrossDumpExportsInvalidateBothSides)
{
    Init(true, false);
    Request(1);
    Begin(2);
    Bulk();
    EXPECT_FALSE(manager->GetAndClearHeapSnapshotText().empty());
    Bulk();
    End(2);
    Tick();
    EXPECT_FALSE(manager->GetAndClearHeapSnapshotText().empty());
    Request(3);
    Begin(4);
    Bulk();
    End(4);
    EXPECT_FALSE(manager->GetAndClearReferenceTreeContent().empty());
    Tick();
    Finish();
    EXPECT_THAT(Row("histogramExport"), HasSubstr("\"exportStatus\":\"invalid\""));
    EXPECT_THAT(Row("dumpEnd"), HasSubstr("\"exportInvalid\":true"));
    EXPECT_THAT(Row("exportInvalid"), HasSubstr("\"dumpId\":1"));
    EXPECT_THAT(Row("treeExport"), HasSubstr("\"dumpId\":2"));
    EXPECT_THAT(Row("treeExport"), HasSubstr("\"histogramDumpId\":1,\"exportStatus\":\"invalid\""));
}

TEST_F(ReferenceChainLifecycleTest, LayoutFailureSkipsTheNextWalk)
{
    Init(true, false);
    runtime.invalidLayout = true;
    Request(1);
    Begin(2);
    Bulk();
    End(2);
    Tick();
    Request(3);
    Begin(4);
    End(4);
    Tick();
    Finish();
    EXPECT_THAT(Row("dumpEnd", 1), HasSubstr("\"skipReason\":\"layoutDisabled\""));
}

TEST_F(ReferenceChainLifecycleTest, ConsecutiveFaultStopsAreNotReportedAsLayoutFailures)
{
    Init(true, false);
    for (uint32_t i : {1u, 3u, 5u, 7u})
    {
        Request(i);
        Begin(i + 1);
        if (i < 7)
        {
            ExhaustFaultBudget();
        }
        End(i + 1);
        Tick();
    }
    Finish();
    EXPECT_THAT(Row("dumpEnd", 3), HasSubstr("\"skipReason\":\"repeatedFaults\""));
}

TEST(ReferenceChainRecorderTest, StopDrainsPublishedRecordsAndIgnoresLateCallbacks)
{
    std::vector<std::string> rows;
    auto recorder = std::make_unique<rc::Recorder>([&](const std::string& row) { rows.push_back(row); });
    recorder->Emit("before", 1, 0, [](auto&) {});
    recorder->Stop();
    ASSERT_EQ(1u, rows.size());
    EXPECT_THAT(rows.front(), HasSubstr("\"event\":\"before\""));
    recorder->Emit("late", 1, 0, [](auto&) { ADD_FAILURE() << "Unexpected producer after shutdown"; });
    recorder->Stop();
    EXPECT_EQ(1u, rows.size());
}

TEST(ReferenceChainRecorderTest, StopReportsUnfinishedReservationsWithoutWaitingForProducers)
{
    std::vector<std::string> rows;
    auto recorder = std::make_unique<rc::Recorder>([&](const std::string& row) { rows.push_back(row); });
    recorder->Emit("unfinished", 1, 0, [&](auto& out) {
        recorder->Emit("behind", 1, 0, [](auto&) {});
        recorder->Stop();
        out << ",\"late\":true";
    });
    ASSERT_EQ(1u, rows.size());
    EXPECT_THAT(rows.front(), HasSubstr("\"event\":\"dropped\""));
    EXPECT_THAT(rows.front(), HasSubstr("\"records\":2"));
}

TEST(ReferenceChainRecorderTest, OverlappingProducersPublishEveryReservationBelowCapacity)
{
    constexpr size_t ProducerCount = 3;
    constexpr size_t RecordsPerProducer = 64;
    constexpr size_t Total = ProducerCount * RecordsPerProducer;
    static_assert(Total + 1 < rc::Recorder::Capacity);
    std::vector<std::string> rows;
    {
        auto recorder = std::make_unique<rc::Recorder>([&](const std::string& row) { rows.push_back(row); });
        std::promise<void> entered;
        std::promise<void> release;
        auto wait = release.get_future();
        std::thread first([&] {
            recorder->Emit("first", 0, 0, [&](auto&) {
                entered.set_value();
                wait.wait_for(60s);
            });
        });
        auto ready = entered.get_future().wait_for(30s);
        std::array<std::future<void>, ProducerCount> producers;
        for (size_t i = 0; i < producers.size(); ++i)
        {
            producers[i] = std::async(std::launch::async, [&, i] {
                for (size_t j = 0; j < RecordsPerProducer; ++j)
                {
                    recorder->Emit("queued", 0, 0, [&](auto& out) { out << ",\"index\":" << (i * RecordsPerProducer + j); });
                }
            });
        }
        const auto deadline = std::chrono::steady_clock::now() + 30s;
        for (auto& producer : producers)
        {
            EXPECT_EQ(std::future_status::ready, producer.wait_until(deadline));
        }
        release.set_value();
        first.join();
        EXPECT_EQ(std::future_status::ready, ready);
        for (auto& producer : producers)
        {
            producer.get();
        }
    }
    ASSERT_EQ(Total + 1, rows.size());
    EXPECT_THAT(rows.front(), HasSubstr("\"event\":\"first\""));
    for (size_t i = 0; i < Total; ++i)
    {
        EXPECT_THAT(rows, testing::Contains(HasSubstr("\"index\":" + std::to_string(i) + "}")));
    }
}

TEST(ReferenceChainRecorderTest, FailedReservationsDoNotBlockLaterRecords)
{
    std::vector<std::string> rows;
    {
        auto recorder = std::make_unique<rc::Recorder>([&](const std::string& row) { rows.push_back(row); });
        recorder->Emit("overflow", 1, 0, [](auto& out) {
            for (int i = 0; i < 113; ++i)
            {
                out << i;
            }
        });
        recorder->Emit("failure", 1, 0, [](auto&) { throw 1; });
        recorder->Emit("after", 1, 0, [](auto&) {});
    }
    EXPECT_THAT(rows, testing::Contains(HasSubstr("\"event\":\"after\"")));
    EXPECT_THAT(rows, testing::Contains(HasSubstr("\"event\":\"dropped\"")));
    EXPECT_THAT(rows, Not(testing::Contains(HasSubstr("\"event\":\"overflow\""))));
    EXPECT_THAT(rows, Not(testing::Contains(HasSubstr("\"event\":\"failure\""))));
}

TEST(ReferenceChainRecorderTest, BlockedWriterDoesNotHoldProducersAndOverflowIsReported)
{
    std::promise<void> entered;
    std::promise<void> release;
    auto wait = release.get_future();
    std::vector<std::string> rows;
    {
        auto recorder = std::make_unique<rc::Recorder>([&](const std::string& row) {
            if (rows.empty())
            {
                entered.set_value();
                wait.wait();
            }
            rows.push_back(row);
        });
        recorder->Emit("first", 1, 0, [](auto&) {});
        auto ready = entered.get_future().wait_for(30s);
        if (ready == std::future_status::ready)
        {
            for (size_t i = 0; i < rc::Recorder::Capacity; i++)
            {
                recorder->Emit("queued", 1, 0, [](auto&) {});
            }
        }
        release.set_value();
        ASSERT_EQ(std::future_status::ready, ready);
    }
    EXPECT_EQ(rc::Recorder::Capacity + 1, rows.size());
    EXPECT_THAT(rows, testing::Contains(HasSubstr("\"records\":1")));
}
