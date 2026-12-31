// Unless explicitly stated otherwise all files in this repository are licensed under the Apache 2 License.
// This product includes software developed at Datadog (https://www.datadoghq.com/). Copyright 2022 Datadog, Inc.

#include "gtest/gtest.h"
#include "ClrEventsParser.h"
#include "GCDescReader.h"
#include "ReferenceChainDiagnostics.h"
#include "TypeReferenceTree.h"
#include "VisitedAddressBitmap.h"
#include <sstream>

using namespace std::chrono_literals;
namespace rc = ReferenceChainDiagnostics;

TEST(ReferenceChainDiagnosticsTest, EmitsSingleLineEventsWithOnlyAvailableIdentifiers)
{
    std::ostringstream skipped;
    rc::WriteEvent(skipped, 1ms, "decision", 0, 0, [](auto& out) { out << ",\"decision\":\"disabled\""; });
    EXPECT_EQ("RC_DIAGNOSTIC {\"event\":\"decision\",\"timestampMs\":1.000000,\"gcNumber\":0,"
              "\"decision\":\"disabled\"}", skipped.str());
    std::ostringstream attempt;
    rc::WriteEvent(attempt, 10ns, "sessionStart", -1, 3, [](auto&) {});
    EXPECT_EQ("RC_DIAGNOSTIC {\"event\":\"sessionStart\",\"timestampMs\":0.000010,\"dumpId\":3}", attempt.str());
}

TEST(ReferenceChainDiagnosticsTest, HeapHistoryReportsOnlyPositiveCountsAsJsonIntegers)
{
    GCGlobalHeapPayload payload{};
    payload.PauseMode = 1;
    payload.MemPressure = 65;
    payload.GlobalMechanisms = 2;
    auto serialize = [&](uint32_t count) {
        payload.NumHeaps = count;
        std::ostringstream out;
        rc::WriteEvent(out, 2ms, "heapHistory", 7, 0, [&](auto& fields) { rc::WriteHeapHistory(fields, payload); });
        return out.str();
    };

    EXPECT_EQ("RC_DIAGNOSTIC {\"event\":\"heapHistory\",\"timestampMs\":2.000000,\"gcNumber\":7,"
              "\"heapCount\":4,\"pauseMode\":1,\"memPressure\":65,\"mechanisms\":2}", serialize(4));
    EXPECT_EQ("RC_DIAGNOSTIC {\"event\":\"heapHistory\",\"timestampMs\":2.000000,\"gcNumber\":7,"
              "\"pauseMode\":1,\"memPressure\":65,\"mechanisms\":2}", serialize(0));
}

TEST(ReferenceChainDiagnosticsTest, RetainedStorageRemainsDistinctAcrossSyntheticCleanupEvents)
{
    for (int dump = 1; dump <= 2; dump++)
    {
        rc::StorageTracker storage;
        storage.current.bitmap = 100;
        storage.current.vectors = 10;
        storage.current.tree = 25 * dump;
        storage.Observe();
        storage.ReleaseTraversal();
        std::ostringstream cleanup;
        rc::WriteEvent(cleanup, dump * 1s, "cleanup", dump + 10, dump, [&](auto& out) {
            storage.current.WriteCleanup(out, 64, 2);
        });
        auto expected = dump == 1 ? "\"gcNumber\":11,\"dumpId\":1,\"retainedTrackedBytes\":25,"
                                  : "\"gcNumber\":12,\"dumpId\":2,\"retainedTrackedBytes\":50,";
        EXPECT_NE(std::string::npos, cleanup.str().find(expected));
        EXPECT_NE(std::string::npos, cleanup.str().find("\"cacheBytes\":64,\"cacheEntries\":2}"));
    }
}

TEST(ReferenceChainDiagnosticsTest, PairsExactlyOnceAndKeepsZeroDistinctFromMissing)
{
    rc::Suspension suspension;
    suspension.Begin(0ns, 16);
    suspension.Start(17);
    auto pause = suspension.Restart(17, 0ns, false);
    ASSERT_TRUE(pause);
    EXPECT_EQ(0ns, pause->end - pause->begin);
    EXPECT_FALSE(suspension.Restart(17, 5ms, false));
    suspension.Start(18);
    EXPECT_FALSE(suspension.Restart(18, 6ms, false));
}

TEST(ReferenceChainDiagnosticsTest, RejectsLostReorderedOrAmbiguousBoundaries)
{
    rc::Suspension suspension;
    suspension.Begin(1ms, 19);
    suspension.Start(20);
    suspension.Begin(2ms, 20); // no restart for GC 20
    suspension.Start(21);
    EXPECT_FALSE(suspension.Restart(21, 3ms, false));
    suspension.Begin(5ms, 21);
    suspension.Start(22);
    EXPECT_FALSE(suspension.Restart(23, 6ms, false));
    suspension.Begin(7ms, 23);
    suspension.Start(24);
    EXPECT_FALSE(suspension.Restart(24, 6ms, false));
    suspension.Begin(8ms, 24);
    suspension.Start(25);
    suspension.Start(26);
    EXPECT_FALSE(suspension.Restart(26, 9ms, false));
    suspension.Begin(10ms, 26);
    suspension.Start(27);
    EXPECT_TRUE(suspension.Restart(27, 11ms, false));
}

TEST(ReferenceChainDiagnosticsTest, AdditionalPauseRequiresAnActiveBackgroundCollection)
{
    rc::Suspension suspension;
    suspension.Begin(1ms, 6);
    suspension.Start(7);
    ASSERT_TRUE(suspension.Restart(7, 2ms, true));
    suspension.Begin(3ms, 7, true);
    ASSERT_TRUE(suspension.Restart(7, 4ms, true));
    suspension.Begin(5ms, 8, true);
    EXPECT_FALSE(suspension.Restart(8, 6ms, false));
    suspension.Begin(7ms, 8, true);
    EXPECT_FALSE(suspension.Restart(7, 8ms, true));
    suspension.Begin(9ms, std::nullopt);
    EXPECT_FALSE(suspension.Restart(7, 10ms, true));
    suspension.Begin(11ms, 7);
    EXPECT_FALSE(suspension.Restart(7, 12ms, true)); // missing GCStart, not preparation
    suspension.Begin(13ms, 7, true);
    EXPECT_FALSE(suspension.Start(8, 7));
    EXPECT_FALSE(suspension.Restart(8, 14ms, false));
    suspension.Begin(15ms, 6);
    EXPECT_FALSE(suspension.Start(9, 7)); // neither the previous nor the active background GC
    EXPECT_FALSE(suspension.Restart(9, 16ms, false));
}

TEST(ReferenceChainDiagnosticsTest, ReconcilesDisjointIntervalsWithoutAddingNestedWalkTwice)
{
    rc::Handlers handlers;
    handlers.Add(handlers.nodes, 2ms, 4ms);
    handlers.Add(handlers.edges, 4ms, 5ms);
    handlers.Add(handlers.roots, 7ms, 15ms);
    handlers.Add(handlers.statics, 16ms, 18ms);
    std::ostringstream out;
    handlers.Write(out, rc::Pause{1ms, 21ms}, 6ms);
    EXPECT_EQ(",\"callbacks\":4,\"firstBatchMs\":2,\"lastBatchMs\":18,\"nodeHandlerMs\":2,"
              "\"edgeHandlerMs\":1,\"rootHandlerExclusiveMs\":4,\"walkMs\":6,"
              "\"suspensionMs\":20,\"residualMs\":7", out.str());
}

TEST(ReferenceChainDiagnosticsTest, MissingSuspensionDoesNotEraseHistogramWorkOrInventAPause)
{
    rc::Handlers handlers;
    std::ostringstream disabled;
    handlers.Write(disabled, std::nullopt, 0ns);
    EXPECT_EQ(",\"callbacks\":0", disabled.str());
    handlers.Add(handlers.nodes, 3ms, 8ms);
    std::ostringstream histogram;
    handlers.Write(histogram, std::nullopt, 0ns);
    EXPECT_NE(std::string::npos, histogram.str().find("\"nodeHandlerMs\":5"));
    EXPECT_EQ(std::string::npos, histogram.str().find("suspensionMs"));
    EXPECT_EQ(std::string::npos, histogram.str().find("residualMs"));
}

TEST(ReferenceChainDiagnosticsTest, RefusesOverlappingOutsideOrImpossibleIntervals)
{
    rc::Handlers handlers;
    handlers.Add(handlers.roots, 1ms, 3ms);
    std::ostringstream out;
    handlers.Write(out, rc::Pause{2ms, 4ms}, 1ms);
    handlers.Write(out, rc::Pause{0ms, 4ms}, 3ms);
    handlers.Add(handlers.nodes, 2ms, 4ms);
    handlers.Write(out, rc::Pause{0ms, 4ms}, 1ms);
    EXPECT_EQ(std::string::npos, out.str().find("residualMs"));
}

TEST(ReferenceChainDiagnosticsTest, SlotsIncludeNullsButCallbacksDoNot)
{
    constexpr auto word = static_cast<ptrdiff_t>(sizeof(uintptr_t));
    ptrdiff_t series[] = {-word, word, 1, 0};
    uintptr_t fields[] = {0, 42, 0, 42};
    uint64_t slots = 0;
    uint64_t edges = 0;
    auto countSlot = [&] { ++slots; };
    auto visit = [&](const uintptr_t*, uintptr_t, ULONG) { ++edges; };
    auto object = reinterpret_cast<uintptr_t>(fields);
    auto type = reinterpret_cast<ClassID>(&series[3]);
    GCDesc::EnumerateObjectRefs(type, object, sizeof(fields), visit, countSlot);
    EXPECT_EQ(3u, slots);
    EXPECT_EQ(2u, edges);
    GCDesc::EnumerateObjectRefs(type, object, sizeof(fields), visit);
    EXPECT_EQ(3u, slots);
    EXPECT_EQ(4u, edges);
    series[1] = -1; // malformed offset
    GCDesc::EnumerateObjectRefs(type, object, sizeof(fields), visit, countSlot);
    EXPECT_EQ(3u, slots);
    EXPECT_EQ(4u, edges);

    ptrdiff_t vtSeries[] = {1, word, -1, 0};
    GCDesc::EnumerateVTArrayRefs(reinterpret_cast<ClassID>(&vtSeries[3]), object, 3, visit, countSlot);
    EXPECT_EQ(6u, slots);
    EXPECT_EQ(6u, edges);
    GCDesc::EnumerateVTArrayRefs(reinterpret_cast<ClassID>(&vtSeries[3]), object, 3, visit);
    EXPECT_EQ(6u, slots);
    EXPECT_EQ(8u, edges);
}

TEST(ReferenceChainDiagnosticsTest, SparsePagesIncludeReservedIndexesAndAreNotCountedAgainOnReuse)
{
    rc::StorageTracker storage;
    VisitedAddressBitmap bitmap(2 * VisitedAddressBitmap::PageStorageBytes, true, &storage);
    auto baseline = storage.current.bitmap;
    EXPECT_GT(baseline, 2 * sizeof(void*));
    EXPECT_EQ(0u, bitmap.GetHeapPageSpanBytes());
    bitmap.TryMarkFirstVisit(8);
    bitmap.TryMarkFirstVisit(16);
    bitmap.TryMarkFirstVisit(10 * VisitedAddressBitmap::HeapBytesPerPage);
    bitmap.ClearForRoot();
    bitmap.TryMarkFirstVisit(8);
    EXPECT_EQ(2u, bitmap.GetAllocatedPageCount());
    EXPECT_EQ(11 * VisitedAddressBitmap::HeapBytesPerPage, bitmap.GetHeapPageSpanBytes());
    EXPECT_EQ(baseline + 2 * VisitedAddressBitmap::PageStorageBytes, storage.peak.bitmap);
    EXPECT_EQ(VisitedAddressBitmap::VisitResult::CapacityExceeded, bitmap.TryMarkFirstVisit(2 * VisitedAddressBitmap::HeapBytesPerPage));
    EXPECT_EQ(1u, bitmap.GetCapacityExceededCount());
}

TEST(ReferenceChainDiagnosticsTest, OverflowIndexGrowsOnlyForNewChildren)
{
    rc::StorageTracker storage;
    TypeTreeNode node(1);
    for (int i = 2; i <= 6; i++)
    {
        node.GetOrCreateChild(i, &storage);
    }
    auto before = storage.current.tree;
    EXPECT_GT(before, 5 * sizeof(TypeTreeNode));
    node.GetOrCreateChild(6, &storage);
    EXPECT_EQ(before, storage.current.tree);
}

TEST(ReferenceChainDiagnosticsTest, PeakIncludesTransientCapacityButNeverAddsNonConcurrentMaxima)
{
    rc::StorageTracker storage;
    storage.current.bitmap = 100;
    storage.current.vectors = 80;
    storage.Observe(40);
    storage.current.bitmap = 0;
    storage.current.tree = 120;
    storage.Observe();
    EXPECT_EQ(220u, storage.peak.Total());
    EXPECT_EQ(40u, storage.peak.transient);
    EXPECT_EQ(0u, storage.peak.tree);
    storage.current.vectors = 0; // cleanup: retained tree only
    EXPECT_EQ(120u, storage.current.Total());
    storage = {};
    EXPECT_EQ(0u, storage.peak.Total());
}
