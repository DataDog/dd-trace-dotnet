// Unless explicitly stated otherwise all files in this repository are licensed under the Apache 2 License.
// This product includes software developed at Datadog (https://www.datadoghq.com/). Copyright 2022 Datadog, Inc.

#include "gtest/gtest.h"

#include "AdjacentRootReplay.h"
#include "InlineVTCache.h"
#include "MockProfilerInfo.h"
#include "ReferenceChainTraverser.h"
#include "ReferenceChainTypes.h"
#include "TypeReferenceTree.h"
#include "VisitedAddressBitmap.h"
#include "IFrameStore.h"
#include "GCDescReader.h"
#include "MemoryFaultGuard.h"

#include <algorithm>
#include <cstdint>
#include <cstring>
#include <map>
#include <new>
#include <optional>
#include <random>
#include <set>
#include <stdexcept>
#include <unordered_map>
#include <utility>
#include <vector>

#ifdef LINUX
#include <sys/mman.h>
#include <unistd.h>
#endif

#ifdef _WINDOWS
#include <Windows.h>
#endif

thread_local std::vector<ReferenceChainTraverser::TestEdge>* ReferenceChainTraverser::Test_DirectEdges = nullptr;

namespace
{
class NullFrameStore : public IFrameStore
{
public:
    std::pair<bool, FrameInfoView> GetFrame(uintptr_t) override
    {
        return {false, {"", "", "", 0}};
    }
    bool GetTypeName(ClassID, std::string&) override
    {
        return false;
    }
    bool GetTypeName(ClassID, std::string_view&) override
    {
        return false;
    }
    size_t GetMemorySize() const override
    {
        return 0;
    }
    void LogMemoryBreakdown() const override
    {
    }
};

// IsArrayClass S_OK short-circuits GCDesc self-test and inline-VT metadata (returns Pending / no VT info).
class TraversalFaultMockProfiler : public MockProfilerInfo
{
public:
    HRESULT STDMETHODCALLTYPE IsArrayClass(ClassID /*classId*/, CorElementType* pBaseElemType, ClassID* pBaseClassId, ULONG* pRank) override
    {
        if (pBaseElemType != nullptr)
        {
            *pBaseElemType = ELEMENT_TYPE_CLASS;
        }
        if (pBaseClassId != nullptr)
        {
            *pBaseClassId = 0;
        }
        if (pRank != nullptr)
        {
            *pRank = 1;
        }
        return S_OK;
    }
};

// Resolves GetClassFromObject/GetObjectSize2 from an explicit address -> (classID, size)
// map so a multi-object graph can be driven through the traverser. IsArrayClass returns
// S_OK to short-circuit the self-test and inline-VT metadata.
class GraphMockProfiler : public MockProfilerInfo
{
public:
    void AddObject(uintptr_t address, ClassID classID, SIZE_T size)
    {
        _objects[address] = {classID, size};
    }

    HRESULT STDMETHODCALLTYPE GetClassFromObject(ObjectID objectId, ClassID* pClassId) override
    {
        GetClassFromObjectCallCount++;
        auto it = _objects.find(static_cast<uintptr_t>(objectId));
        if (it == _objects.end())
        {
            return E_FAIL;
        }
        if (pClassId != nullptr)
        {
            *pClassId = it->second.first;
        }
        return S_OK;
    }

    size_t GetClassFromObjectCallCount = 0;

    HRESULT STDMETHODCALLTYPE GetObjectSize2(ObjectID objectId, SIZE_T* pcSize) override
    {
        auto it = _objects.find(static_cast<uintptr_t>(objectId));
        if (it == _objects.end())
        {
            return E_FAIL;
        }
        if (pcSize != nullptr)
        {
            *pcSize = it->second.second;
        }
        return S_OK;
    }

    HRESULT STDMETHODCALLTYPE IsArrayClass(ClassID /*classId*/, CorElementType* pBaseElemType, ClassID* pBaseClassId, ULONG* pRank) override
    {
        if (pBaseElemType != nullptr)
        {
            *pBaseElemType = ELEMENT_TYPE_CLASS;
        }
        if (pBaseClassId != nullptr)
        {
            *pBaseClassId = 0;
        }
        if (pRank != nullptr)
        {
            *pRank = 1;
        }
        return S_OK;
    }

private:
    std::unordered_map<uintptr_t, std::pair<ClassID, SIZE_T>> _objects;
};

class LayoutCountingGraphMockProfiler : public GraphMockProfiler
{
public:
    HRESULT STDMETHODCALLTYPE GetClassLayout(
        ClassID,
        COR_FIELD_OFFSET[],
        ULONG,
        ULONG*,
        ULONG*) override
    {
        GetClassLayoutCallCount++;
        return E_FAIL;
    }

    size_t GetClassLayoutCallCount = 0;
};

// Throws from a profiling API call made deep inside the guarded traversal. Stands in for
// anything that is not a memory access fault: std::bad_alloc from our own containers, or
// a CLR exception surfacing through the profiling API.
class ThrowingMockProfiler : public GraphMockProfiler
{
public:
    HRESULT STDMETHODCALLTYPE GetClassFromObject(ObjectID /*objectId*/, ClassID* /*pClassId*/) override
    {
        throw std::bad_alloc();
    }
};

// Drives the GCDesc self-test to a Failed verdict: not an array (IsArrayClass != S_OK),
// the MethodTable flag says "contains pointers", yet the metadata reports zero fields.
// That contradiction is what ValidateAgainstMetadata treats as a layout mismatch.
class SelfTestFailMockProfiler : public MockProfilerInfo
{
public:
    HRESULT STDMETHODCALLTYPE IsArrayClass(ClassID, CorElementType*, ClassID*, ULONG*) override
    {
        return S_FALSE;
    }

    HRESULT STDMETHODCALLTYPE GetClassLayout(ClassID, COR_FIELD_OFFSET[], ULONG, ULONG* pcFieldOffset, ULONG* pulClassSize) override
    {
        if (pcFieldOffset != nullptr)
        {
            *pcFieldOffset = 0; // zero fields contradicts the ContainsPointers flag
        }
        if (pulClassSize != nullptr)
        {
            *pulClassSize = 64;
        }
        return S_OK;
    }
};

#if defined(_WINDOWS)
void* MapInaccessiblePage()
{
    SYSTEM_INFO si{};
    GetSystemInfo(&si);
    const size_t pageSize = si.dwPageSize != 0 ? static_cast<size_t>(si.dwPageSize) : 4096;
    return VirtualAlloc(nullptr, pageSize, MEM_COMMIT | MEM_RESERVE, PAGE_NOACCESS);
}

void UnmapPage(void* p)
{
    if (p != nullptr)
    {
        VirtualFree(p, 0, MEM_RELEASE);
    }
}

// MSVC C2712: __try/__except cannot appear in functions that require C++ object unwinding (e.g. gtest TestBody).
bool SehCatchesNullWrite()
{
    __try
    {
        volatile int* p = nullptr;
        *p = 1;
    }
    __except (EXCEPTION_EXECUTE_HANDLER)
    {
        return true;
    }
    return false;
}
#elif defined(LINUX)
void* MapInaccessiblePage()
{
    const long pageSize = sysconf(_SC_PAGESIZE);
    void* p = mmap(nullptr, static_cast<size_t>(pageSize), PROT_NONE, MAP_PRIVATE | MAP_ANONYMOUS, -1, 0);
    return p == MAP_FAILED ? nullptr : p;
}

void UnmapPage(void* p)
{
    if (p != nullptr)
    {
        const long pageSize = sysconf(_SC_PAGESIZE);
        munmap(p, static_cast<size_t>(pageSize));
    }
}
#endif

// Build a fake MethodTable + GCDesc in storage describing one positive series of
// `refCount` consecutive reference slots immediately after the object header.
ClassID BuildFakeMethodTableWithRefs(std::uint8_t* storage, size_t storageSize, ptrdiff_t refCount, SIZE_T objectSize)
{
    std::memset(storage, 0, storageSize);
    constexpr size_t mtOffset = 2048;
    auto* mtBase = reinterpret_cast<std::uint8_t*>(storage + mtOffset);
    auto* flags = reinterpret_cast<std::uint32_t*>(mtBase);
    *flags = GCDesc::Flag_ContainsPointers;

    auto* mtAsPtr = reinterpret_cast<ptrdiff_t*>(mtBase);
    // series count immediately before MethodTable (mt[-1])
    mtAsPtr[-1] = 1;

    // series[-1] relative to series pointer (series == mtAsPtr - 1, same address as &mtAsPtr[-1])
    auto* seriesBase = reinterpret_cast<GCDesc::GCDescSeries*>(mtAsPtr - 1);
    GCDesc::GCDescSeries& s = seriesBase[-1];
    // rangeSize = encodedSize + objectSize = refCount * sizeof(void*)
    s.encodedSize = refCount * static_cast<ptrdiff_t>(sizeof(void*)) - static_cast<ptrdiff_t>(objectSize);
    s.offset = sizeof(void*);

    return reinterpret_cast<ClassID>(mtBase);
}

// Single-ref-slot fake MethodTable (kept for the existing single-fault tests).
ClassID BuildFakeMethodTableWithOneRefSeries(std::uint8_t* storage, size_t storageSize)
{
    // objectSize 64 with one ref => encodedSize = 8 - 64 = -56 (matches the original helper).
    return BuildFakeMethodTableWithRefs(storage, storageSize, 1, 64);
}

// Fake MethodTable whose ContainsPointers flag is clear: such a type is never scanned.
ClassID BuildFakeMethodTableNoPointers(std::uint8_t* storage, size_t storageSize)
{
    std::memset(storage, 0, storageSize);
    constexpr size_t mtOffset = 2048;
    auto* mtBase = reinterpret_cast<std::uint8_t*>(storage + mtOffset);
    auto* flags = reinterpret_cast<std::uint32_t*>(mtBase);
    *flags = 0;
    return reinterpret_cast<ClassID>(mtBase);
}

// The oracle sees only fixture indices, never addresses, GCDesc, bitmap or tree nodes.
struct GraphObject
{
    size_t type;
    std::vector<size_t> edges;
};

using Graph = std::vector<GraphObject>;
using Path = std::vector<size_t>;

struct ObjectPaths
{
    std::vector<Path> occurrences;
    std::set<size_t> identities;
};

void Expand(const Graph& graph, const Path& path, ObjectPaths& result)
{
    // Pin the legacy boundary independently of MaxTreeDepth: depth 128 still
    // reports its outgoing edges, but their targets won't be expanded.
    if (path.size() > 128)
    {
        return;
    }

    // Claim all siblings before descending, then expand last sibling first.
    // Even a cycle or another slot pointing at the same object counts as an edge.
    std::vector<Path> firstVisits;
    for (size_t target : graph.at(path.back()).edges)
    {
        Path child = path;
        child.push_back(target);
        result.occurrences.push_back(child);
        if (result.identities.insert(target).second)
        {
            firstVisits.push_back(std::move(child));
        }
    }
    for (auto it = firstVisits.rbegin(); it != firstVisits.rend(); ++it)
    {
        Expand(graph, *it, result);
    }
}

ObjectPaths Walk(const Graph& graph, size_t root)
{
    ObjectPaths result{{{root}}, {root}};
    Expand(graph, {root}, result);
    return result;
}

using TypeCounts = std::map<std::pair<RootCategory, Path>, uint64_t>;

void ReadCounts(const TypeTreeNode& node, RootCategory category, Path path, const std::map<ClassID, size_t>& types, TypeCounts& counts)
{
    path.push_back(types.at(node.typeID));
    EXPECT_EQ(node.totalSize, 0u);
    EXPECT_TRUE(counts.emplace(std::make_pair(category, path), node.instanceCount).second);
    node.ForEachChild([&](const TypeTreeNode& child) { ReadCounts(child, category, path, types, counts); });
}

class ReplayGraphProfiler : public GraphMockProfiler
{
public:
    bool failFirstLayout = false;
    size_t layoutCalls = 0;
    size_t failedInspections = 0;

    // Give the runtime self-test an independent, conclusive layout signal.
    HRESULT STDMETHODCALLTYPE IsArrayClass(ClassID, CorElementType*, ClassID*, ULONG*) override
    {
        return S_FALSE;
    }

    HRESULT STDMETHODCALLTYPE GetClassIDInfo2(ClassID, ModuleID*, mdTypeDef*, ClassID*, ULONG32, ULONG32*, ClassID[]) override
    {
        ++failedInspections;
        return E_FAIL;
    }

    HRESULT STDMETHODCALLTYPE GetClassLayout(ClassID, COR_FIELD_OFFSET[], ULONG, ULONG* fields, ULONG* size) override
    {
        ++layoutCalls;
        if (failFirstLayout && layoutCalls == 1)
        {
            return E_FAIL;
        }
        *fields = 1;
        *size = 64;
        return S_OK;
    }
};

// Every fixture type is scannable. Only the first visit to a non-root object
// calls GetObjectSize2, even after class resolution switches to raw headers.
class RecordingGraphProfiler : public ReplayGraphProfiler
{
public:
    RecordingGraphProfiler()
    {
        ReferenceChainTraverser::Test_DirectEdges = &edges;
    }

    ~RecordingGraphProfiler() override
    {
        ReferenceChainTraverser::Test_DirectEdges = nullptr;
    }

    HRESULT STDMETHODCALLTYPE GetObjectSize2(ObjectID objectId, SIZE_T* size) override
    {
        firstVisits.emplace_back(edges.size(), objectId);
        return GraphMockProfiler::GetObjectSize2(objectId, size);
    }

    std::vector<ReferenceChainTraverser::TestEdge> edges;
    std::vector<std::pair<size_t, ObjectID>> firstVisits;
};

void CheckProjection(const Graph& graph, const std::vector<std::pair<size_t, RootCategory>>& roots,
                     ObjectPaths* lastObserved = nullptr, std::optional<size_t> expectedHits = std::nullopt)
{
    // Materialize the same graph independently as fixed-width, null-padded objects.
    size_t slots = 1;
    size_t typeCount = 0;
    for (const auto& object : graph)
    {
        slots = (std::max)(slots, object.edges.size());
        typeCount = (std::max)(typeCount, object.type + 1);
    }

    struct alignas(64) MethodTable
    {
        std::uint8_t storage[4096];
    };
    std::vector<MethodTable> tables(typeCount);
    std::vector<ClassID> classes(typeCount);
    std::map<ClassID, size_t> types;
    const size_t stride = slots + 2;
    const size_t bytes = stride * sizeof(uintptr_t);
    for (size_t i = 0; i < typeCount; ++i)
    {
        auto& storage = tables[i].storage;
        classes[i] = BuildFakeMethodTableWithRefs(storage, sizeof(storage), static_cast<ptrdiff_t>(slots), bytes);
        types.emplace(classes[i], i);
    }

    std::vector<uintptr_t> heap(graph.size() * stride);
    auto address = [&](size_t id) { return reinterpret_cast<uintptr_t>(&heap.at(id * stride)); };
    testing::NiceMock<RecordingGraphProfiler> profiler;
    std::map<uintptr_t, size_t> ids;
    for (size_t id = 0; id < graph.size(); ++id)
    {
        const auto& object = graph[id];
        ids.emplace(address(id), id);
        heap[id * stride] = classes[object.type];
        std::transform(object.edges.begin(), object.edges.end(), heap.begin() + id * stride + 1, address);
        profiler.AddObject(address(id), classes[object.type], bytes);
    }

    ICorProfilerInfo12* info = &profiler;
    NullFrameStore frames;
    TypeReferenceTree tree;
    InlineVTCache cache(info, nullptr);
    ReferenceChainTraverser traverser(info, &frames, tree, cache, VisitedAddressBitmap::PageStorageBytes * 16);
    AdjacentRootReplay replay(traverser);
    TypeReferenceTree controlTree;
    InlineVTCache controlCache(info, nullptr);
    ReferenceChainTraverser control(info, &frames, controlTree, controlCache, VisitedAddressBitmap::PageStorageBytes * 16);
    for (auto type : classes)
    {
        cache.SetNoInlineVTForTests(type);
        controlCache.SetNoInlineVTForTests(type);
    }
    TypeCounts expected;
    size_t peak = 0;
    for (const auto& [root, category] : roots)
    {
        const auto paths = Walk(graph, root);
        peak = (std::max)(peak, paths.identities.size());
        for (auto path : paths.occurrences)
        {
            for (auto& id : path)
            {
                id = graph.at(id).type;
            }
            ++expected[{category, path}];
        }

        RootInfo input{address(root), category, classes[graph[root].type], bytes};
        const auto controlBefore = control.Test_GetObjectsTraversed();
        if (expectedHits)
        {
            control.TraverseFromSingleRoot(input);
            ASSERT_EQ(control.GetStopReason(), ReferenceChainTraverser::TraversalStopReason::None);
            ASSERT_EQ(control.GetFaultCount(), 0u);
            ASSERT_TRUE(control.IsGCDescTrusted());
        }
        profiler.edges.clear();
        profiler.firstVisits.clear();
        const auto hitsBefore = replay.hits;
        const auto expansionsBefore = replay.expansions;
        if (expectedHits)
        {
            replay.Traverse(input);
        }
        else
        {
            traverser.TraverseFromSingleRoot(input);
        }
        ASSERT_EQ(traverser.GetStopReason(), ReferenceChainTraverser::TraversalStopReason::None);
        ASSERT_EQ(traverser.GetFaultCount(), 0u);
        ASSERT_TRUE(traverser.IsGCDescTrusted());
        ASSERT_EQ(traverser.GetVisitedPeakEntryCount(), peak);

        TypeCounts actual;
        for (const auto& [key, entry] : tree._roots)
        {
            ReadCounts(entry->node, key.category, {}, types, actual);
        }
        ASSERT_EQ(actual, expected);

        if (expectedHits)
        {
            TypeCounts baseline;
            for (const auto& [key, entry] : controlTree._roots)
            {
                ReadCounts(entry->node, key.category, {}, types, baseline);
            }
            ASSERT_EQ(actual, baseline);
            const auto controlWork = control.Test_GetObjectsTraversed() - controlBefore;
            ASSERT_GT(controlWork, 0u);
            ASSERT_EQ(replay.expansions - expansionsBefore, replay.hits == hitsBefore ? controlWork : 0u);
        }

        if (replay.hits != hitsBefore)
        {
            ASSERT_EQ(replay.expansions, expansionsBefore);
            ASSERT_TRUE(profiler.edges.empty());
            ASSERT_TRUE(profiler.firstVisits.empty());
            continue;
        }

        // Reconstruct paths from observed edges and the exact edge that claimed
        // each target. No fixture adjacency or type names enter this projection.
        ObjectPaths observed{{{root}}, {root}};
        std::map<size_t, Path> owners{{root, {root}}};
        auto visit = profiler.firstVisits.begin();
        for (const auto& edge : profiler.edges)
        {
            Path path = owners.at(ids.at(edge.parent));
            const auto target = ids.at(edge.target);
            path.push_back(target);
            if (visit != profiler.firstVisits.end() && visit->first == observed.occurrences.size())
            {
                ASSERT_EQ(visit->second, edge.target);
                ASSERT_TRUE(observed.identities.insert(target).second);
                owners.emplace(target, path);
                ++visit;
            }
            observed.occurrences.push_back(std::move(path));
        }
        ASSERT_TRUE(visit == profiler.firstVisits.end());
        ASSERT_EQ(observed.identities, paths.identities);
        ASSERT_EQ(observed.occurrences, paths.occurrences);
        if (lastObserved != nullptr)
        {
            *lastObserved = std::move(observed);
        }
    }
    if (expectedHits)
    {
        ASSERT_EQ(replay.roots, roots.size());
        ASSERT_EQ(replay.hits, *expectedHits);
        ASSERT_LE(replay.peakEntries, AdjacentRootReplay::Capacity);
    }
}

void CheckGraph(Graph graph, const std::vector<std::pair<size_t, RootCategory>>& roots)
{
    ASSERT_NO_FATAL_FAILURE(CheckProjection(graph, roots));

    // A wrong link between two instances of the same type can be invisible
    // after aggregation. Replay the fixture with a distinct type per object so
    // every observed path identifies its actual objects, including revisits.
    for (size_t id = 0; id < graph.size(); ++id)
    {
        graph[id].type = id;
    }
    ASSERT_NO_FATAL_FAILURE(CheckProjection(graph, roots));
}
} // namespace

TEST(ReferenceChainOracleTest, DistinguishesObjectPathsFromAggregatedTypePaths)
{
    // Wrappers 1 and 2 have the same type. Only 2 owns the rare object 4.
    // Both retain hub 3, which points back to the root. Object 5 is unreachable.
    Graph graph{{0, {1, 2, 1}}, {1, {3}}, {1, {3, 4}}, {2, {0}}, {3, {}}, {3, {}}};
    const auto result = Walk(graph, 0);
    EXPECT_EQ(result.occurrences, (std::vector<Path>{{0}, {0, 1}, {0, 2}, {0, 1}, {0, 2, 3}, {0, 2, 4}, {0, 2, 3, 0}, {0, 1, 3}}));
    EXPECT_EQ(result.identities, (std::set<size_t>{0, 1, 2, 3, 4}));
    auto wrongOwner = graph;
    std::swap(wrongOwner[1].edges, wrongOwner[2].edges);
    EXPECT_NE(result.occurrences, Walk(wrongOwner, 0).occurrences);
    ObjectPaths observed;
    ASSERT_NO_FATAL_FAILURE(CheckProjection(graph, {{0, RootCategory::Stack}}, &observed));
    EXPECT_EQ(observed.identities, Walk(wrongOwner, 0).identities);
    EXPECT_NE(observed.occurrences, Walk(wrongOwner, 0).occurrences);
    CheckGraph(graph, {{0, RootCategory::Stack}, {0, RootCategory::Stack}, {1, RootCategory::Handle}, {2, RootCategory::Handle}});
}

TEST(ReferenceChainOracleTest, SmallerSecondRootRediscoversSharedLeaf)
{
    Graph graph{{0, {1, 2, 3}}, {1, {}}, {1, {}}, {1, {}}, {0, {2}}};
    ObjectPaths observed;
    ASSERT_NO_FATAL_FAILURE(CheckProjection(graph, {{0, RootCategory::Stack}, {4, RootCategory::Stack}}, &observed));
    EXPECT_EQ(observed.identities, (std::set<size_t>{4, 2}));
    EXPECT_EQ(observed.occurrences, (std::vector<Path>{{4}, {4, 2}}));
}

TEST(ReferenceChainOracleTest, ImplementsProfilerInfo12)
{
    testing::NiceMock<GraphMockProfiler> profiler;
    ICorProfilerInfo12* info = &profiler;
    EXPECT_EQ(info->EventPipeStopSession(0), E_NOTIMPL);
}

TEST(ReferenceChainOracleTest, CountsAtDepthBoundaryAndDoesNotRediscoverFromShallowerBranch)
{
    Graph graph(131, {0, {}});
    for (size_t i = 0; i < 129; ++i)
    {
        graph[i].edges.push_back(i + 1);
    }
    graph[0].edges.insert(graph[0].edges.begin(), 130);
    graph[130] = {1, {128}};
    const auto result = Walk(graph, 0);
    EXPECT_EQ(result.identities.size(), 130u);
    EXPECT_FALSE(result.identities.contains(129));
    EXPECT_EQ(result.occurrences.back(), (Path{0, 130, 128}));
    CheckGraph(graph, {{0, RootCategory::Stack}, {1, RootCategory::Stack}, {2, RootCategory::Stack}});
}

TEST(ReferenceChainOracleTest, PreservesRareSuffixAmongWideAliases)
{
    Graph graph{{0, std::vector<size_t>(256, 1)}, {1, {}}, {1, {3}}, {2, {}}};
    graph[0].edges.back() = 2;
    CheckGraph(graph, {{0, RootCategory::StaticVariable}});
}

TEST(ReferenceChainOracleTest, MatchesSeededGraphs)
{
    for (uint32_t seed = 0; seed < 1000; ++seed)
    {
        SCOPED_TRACE(seed);
        std::mt19937 random(seed);
        Graph graph(2 + random() % 23);
        for (auto& object : graph)
        {
            object.type = random() % 7;
            object.edges.resize(random() % 9);
            for (auto& target : object.edges)
            {
                target = random() % graph.size();
            }
        }
        ASSERT_NO_FATAL_FAILURE(CheckGraph(graph, {{0, RootCategory::Stack}, {1, RootCategory::Stack}, {0, RootCategory::Handle}}));
    }
}

TEST(AdjacentRootReplayTest, MatchesOracleForEveryPrefixOfSeededStreams)
{
    for (uint32_t seed = 0; seed < 1000; ++seed)
    {
        SCOPED_TRACE(seed);
        std::mt19937 random(seed);
        Graph graph(10 + random() % 14);
        // Eight first visits complete the header self-test. The second root
        // contributes different descendants to the same merged stack node.
        graph[0] = {0, {1, 2, 3, 4, 5, 6, 7, 8, 1}};
        graph[1] = {0, {0, 9}};
        for (size_t i = 2; i < graph.size(); ++i)
        {
            graph[i].type = random() % 7;
            graph[i].edges.resize(random() % 9);
            for (auto& target : graph[i].edges)
            {
                target = random() % graph.size();
            }
        }
        ASSERT_NO_FATAL_FAILURE(CheckProjection(graph, {{0, RootCategory::Stack}, {1, RootCategory::Stack}, {0, RootCategory::Stack}, {0, RootCategory::Stack}, {0, RootCategory::Handle}, {0, RootCategory::Handle}},
                                                nullptr, 3));
    }
}

TEST(AdjacentRootReplayTest, OnlyAdjacentIdenticalRootsHitNotDistinctWrappersOfTheSameHub)
{
    Graph graph(11, {2, {}});
    graph[0] = graph[1] = {0, {2}};
    graph[2] = {1, {3, 4, 5, 6, 7, 8, 9, 10}};
    const std::vector<std::pair<size_t, RootCategory>> sameHub(8, {2, RootCategory::Stack});
    ASSERT_NO_FATAL_FAILURE(CheckProjection(graph, sameHub));
    ASSERT_NO_FATAL_FAILURE(CheckProjection(graph, sameHub, nullptr, 7));
    CheckProjection(graph, {{0, RootCategory::Stack}, {1, RootCategory::Stack}, {0, RootCategory::Stack}}, nullptr, 0);
}

TEST(AdjacentRootReplayTest, DepthLossAndScratchOverflowWalkEveryOccurrence)
{
    const std::vector<std::pair<size_t, RootCategory>> roots{{0, RootCategory::Stack}, {0, RootCategory::Stack}};
    Graph deep(130, {0, {}});
    for (size_t i = 1; i < deep.size(); ++i)
    {
        deep[i - 1].edges.push_back(i);
    }
    ASSERT_NO_FATAL_FAILURE(CheckProjection(deep, roots, nullptr, 0));

    Graph wide(AdjacentRootReplay::Capacity + 1);
    for (size_t i = 1; i < wide.size(); ++i)
    {
        wide[i].type = i;
        wide[0].edges.push_back(i);
    }
    ASSERT_NO_FATAL_FAILURE(CheckProjection(wide, roots, nullptr, 0));
    wide[0].edges.pop_back();
    CheckProjection(wide, roots, nullptr, 1);
}

#ifdef _WINDOWS
TEST(ReferenceChainTraverserFaultTest, SehGuardCatchesAccessViolation)
{
    ASSERT_TRUE(SehCatchesNullWrite());
}
#endif

// Pure VisitedAddressBitmap behaviour: after a possibly-interrupted mark is flagged,
// the next ClearForRoot() must fully reset the bitmap so no stale visited bit leaks.
TEST(ReferenceChainTraverserFaultTest, VisitedBitmapIsFullyResetAfterFault)
{
    VisitedAddressBitmap visited(VisitedAddressBitmap::PageStorageBytes);
    constexpr uintptr_t address = VisitedAddressBitmap::HeapBytesPerPage * 2;

    ASSERT_EQ(
        visited.TryMarkFirstVisit(address),
        VisitedAddressBitmap::VisitResult::FirstVisit);

    visited.MarkPossiblyInconsistent();
    visited.ClearForRoot();

    ASSERT_EQ(visited.Size(), 0u);
    ASSERT_EQ(
        visited.TryMarkFirstVisit(address),
        VisitedAddressBitmap::VisitResult::FirstVisit);
    ASSERT_EQ(
        visited.TryMarkFirstVisit(address),
        VisitedAddressBitmap::VisitResult::AlreadyVisited);

    // The bitmap remains fully usable after the reset.
    ASSERT_EQ(
        visited.TryMarkFirstVisit(address + sizeof(void*)),
        VisitedAddressBitmap::VisitResult::FirstVisit);
}

TEST(ReferenceChainTraverserFaultTest, RawClassReadMasksMethodTableTagBits)
{
    alignas(16) uintptr_t objectHeader = uintptr_t{0x12345678} | (sizeof(void*) == 8 ? 7 : 3);

    EXPECT_EQ(
        GCDesc::GetClassIDFromObject(reinterpret_cast<uintptr_t>(&objectHeader)),
        static_cast<ClassID>(0x12345678));
}

namespace
{
// root -> child through a single reference slot at offset 0. Returns the root's RootInfo;
// rootObj/childObj are owned by the caller.
struct TwoObjectGraph
{
    alignas(64) std::uint8_t rootMt[4096]{};
    alignas(64) std::uint8_t childMt[4096]{};
    alignas(8) std::uint8_t rootObj[64]{};
    alignas(8) std::uint8_t childObj[64]{};

    ClassID rootClass = 0;
    ClassID childClass = 0;

    void Build(GraphMockProfiler& profiler)
    {
        rootClass = BuildFakeMethodTableWithRefs(rootMt, sizeof(rootMt), 1, 64);
        childClass = BuildFakeMethodTableNoPointers(childMt, sizeof(childMt));

        *reinterpret_cast<ClassID*>(rootObj) = rootClass;
        *reinterpret_cast<uintptr_t*>(rootObj + sizeof(void*)) = reinterpret_cast<uintptr_t>(childObj);
        *reinterpret_cast<ClassID*>(childObj) = childClass;
        profiler.AddObject(reinterpret_cast<uintptr_t>(childObj), childClass, 64);
    }

    RootInfo GetRoot() const
    {
        return RootInfo(reinterpret_cast<uintptr_t>(rootObj), RootCategory::Stack, rootClass, 64);
    }
};

class AdjacentRootReplayFixture : public testing::Test
{
protected:
    testing::NiceMock<ReplayGraphProfiler> profiler;
    TwoObjectGraph graph;
    TypeReferenceTree tree;
    InlineVTCache cache{&profiler, nullptr};
    ReferenceChainTraverser traverser{&profiler, nullptr, tree, cache};
    AdjacentRootReplay replay{traverser};

    void SetUp() override
    {
        graph.Build(profiler);
        cache.SetNoInlineVTForTests(graph.rootClass);
    }

    void Warm()
    {
        for (int i = 0; i < 8; ++i)
        {
            traverser.TraverseFromSingleRoot(graph.GetRoot());
        }
        ASSERT_EQ(profiler.GetClassFromObjectCallCount, 8u);
    }
};
} // namespace

TEST_F(AdjacentRootReplayFixture, CountsEachRootAndPreservesFirstStaticField)
{
    const auto root = graph.GetRoot();
    for (int i = 0; i < 8; ++i)
    {
        replay.Traverse(root);
    }
    ASSERT_EQ(replay.hits, 0u); // pending header checks must run
    replay.Traverse(root);
    for (auto name : {"_first", "_second"})
    {
        const auto fieldName = shared::ToWSTRING(name);
        replay.Traverse({root.address, RootCategory::StaticVariable, root.classID, root.layoutSize, fieldName.c_str()});
    }
    ASSERT_EQ(replay.hits, 3u);
    EXPECT_EQ(replay.expansions, 8u);
    EXPECT_EQ(replay.peakEntries, 2u);
    const auto& stack = tree._roots.at({root.classID, RootCategory::Stack})->node;
    EXPECT_EQ(stack.instanceCount, 9u);
    ASSERT_NE(stack.GetChild(graph.childClass), nullptr);
    EXPECT_EQ(stack.GetChild(graph.childClass)->instanceCount, 9u);
    const auto& field = *tree._roots.at({root.classID, RootCategory::StaticVariable});
    EXPECT_EQ(field.fieldName, "_first");
    EXPECT_EQ(field.node.instanceCount, 2u);
    ASSERT_NE(field.node.GetChild(graph.childClass), nullptr);
    EXPECT_EQ(field.node.GetChild(graph.childClass)->instanceCount, 2u);
}

TEST_F(AdjacentRootReplayFixture, ChangedLayoutOrModuleUnloadBreaksAdjacency)
{
    Warm();
    auto root = graph.GetRoot();
    replay.Traverse(root);
    root.layoutSize -= sizeof(void*);
    replay.Traverse(root);
    replay.Traverse(graph.GetRoot());
    cache.OnModuleUnloaded();
    replay.Traverse(graph.GetRoot());
    EXPECT_EQ(replay.hits, 0u);
    const auto& node = tree._roots.at({root.classID, root.category})->node;
    EXPECT_EQ(node.instanceCount, 12u);
    ASSERT_NE(node.GetChild(graph.childClass), nullptr);
    EXPECT_EQ(node.GetChild(graph.childClass)->instanceCount, 11u);
}

TEST_F(AdjacentRootReplayFixture, ChangedDescriptorAtTheSameAddressForcesANewWalk)
{
    Warm();
    const auto root = graph.GetRoot();
    auto* slots = reinterpret_cast<uintptr_t*>(graph.rootObj);
    slots[2] = slots[1];
    replay.Traverse(root);

    // The object, ClassID and size stay fixed. The second slot now counts too.
    BuildFakeMethodTableWithRefs(graph.rootMt, sizeof(graph.rootMt), 2, 64);
    replay.Traverse(root);
    ASSERT_EQ(replay.hits, 0u);
    const auto& node = tree._roots.at({root.classID, root.category})->node;
    ASSERT_NE(node.GetChild(graph.childClass), nullptr);
    EXPECT_EQ(node.GetChild(graph.childClass)->instanceCount, 11u);

    auto* descriptor = reinterpret_cast<GCDesc::GCDescSeries*>(reinterpret_cast<ptrdiff_t*>(root.classID) - 1) - 1;
    descriptor->offset += sizeof(void*);
    replay.Traverse(root);
    ASSERT_EQ(replay.hits, 0u);
    EXPECT_EQ(node.GetChild(graph.childClass)->instanceCount, 12u);
    replay.Traverse(root);
    EXPECT_EQ(replay.hits, 1u);
    EXPECT_EQ(node.GetChild(graph.childClass)->instanceCount, 13u);

    reinterpret_cast<ptrdiff_t*>(root.classID)[-1] = 0;
    replay.Traverse(root);
    EXPECT_EQ(replay.hits, 1u);
    EXPECT_EQ(node.GetChild(graph.childClass)->instanceCount, 13u);
}

TEST_F(AdjacentRootReplayFixture, FailedInspectionCannotCertifyTheNextDump)
{
    cache.Clear();
    ASSERT_EQ(cache.GetInlineVTInfo(graph.rootClass), nullptr);
    ASSERT_EQ(cache.ResolvePendingTypes(), 1u);
    ASSERT_EQ(profiler.failedInspections, 1u);
    // A failed metadata lookup leaves the same cached nullopt as a guarded
    // inspection fault, with no pending entry to distinguish it.
    ASSERT_EQ(cache.GetPendingTypeCount(), 0u);
    ASSERT_EQ(cache.GetCachedTypeCount(), 1u);

    Warm();
    replay.Traverse(graph.GetRoot());
    replay.Traverse(graph.GetRoot());
    EXPECT_EQ(replay.hits, 0u);
    EXPECT_EQ(replay.expansions, 10u);
    EXPECT_EQ(profiler.failedInspections, 1u);
}

TEST_F(AdjacentRootReplayFixture, SuccessfulChildLayoutDoesNotMaskFailedRootLookup)
{
    profiler.failFirstLayout = true;
    uintptr_t objects[9][10]{};
    const auto type = BuildFakeMethodTableWithRefs(graph.rootMt, sizeof(graph.rootMt), 8, sizeof(objects[0]));
    objects[0][0] = type;
    // Eight distinct children complete the independent object-header check.
    for (size_t i = 1; i <= 8; ++i)
    {
        objects[i][0] = type;
        objects[0][i] = reinterpret_cast<uintptr_t>(objects[i]);
        profiler.AddObject(objects[0][i], type, sizeof(objects[i]));
    }
    const RootInfo root{reinterpret_cast<uintptr_t>(objects[0]), RootCategory::Stack, type, sizeof(objects[0])};
    replay.Traverse(root);
    ASSERT_EQ(profiler.layoutCalls, 2u);
    ASSERT_EQ(profiler.GetClassFromObjectCallCount, 8u);
    replay.Traverse(root);
    EXPECT_EQ(replay.hits, 0u);
    EXPECT_EQ(replay.expansions, 18u);
    replay.Traverse(root);
    EXPECT_EQ(replay.hits, 1u);
    EXPECT_EQ(replay.expansions, 18u);
}

TEST_F(AdjacentRootReplayFixture, UnresolvedMetadataDoesNotBecomeAHit)
{
    cache.Clear();
    Warm();
    replay.Traverse(graph.GetRoot());
    replay.Traverse(graph.GetRoot());
    EXPECT_EQ(cache.GetPendingTypeCount(), 1u);
    EXPECT_EQ(replay.hits, 0u);
}

TEST_F(AdjacentRootReplayFixture, FailedSizeIsNotReplayed)
{
    Warm();
    TwoObjectGraph other;
    other.Build(profiler);
    cache.SetNoInlineVTForTests(other.rootClass);
    const auto address = reinterpret_cast<uintptr_t>(other.rootObj);
    *reinterpret_cast<uintptr_t*>(graph.rootObj + sizeof(void*)) = address;
    profiler.AddObject(address, other.rootClass, 0);
    replay.Traverse(graph.GetRoot());
    profiler.AddObject(address, other.rootClass, sizeof(other.rootObj));
    replay.Traverse(graph.GetRoot());
    EXPECT_EQ(replay.hits, 0u);
    const auto& root = tree._roots.at({graph.rootClass, RootCategory::Stack})->node;
    const auto* child = root.GetChild(other.rootClass);
    ASSERT_NE(child, nullptr);
    EXPECT_EQ(child->instanceCount, 2u);
    ASSERT_NE(child->GetChild(other.childClass), nullptr);
    EXPECT_EQ(child->GetChild(other.childClass)->instanceCount, 1u);
}

TEST_F(AdjacentRootReplayFixture, MissingClassBeforeLastHeaderCheckInvalidatesTheWholeRoot)
{
    for (int i = 0; i < 7; ++i)
    {
        traverser.TraverseFromSingleRoot(graph.GetRoot());
    }
    BuildFakeMethodTableWithRefs(graph.rootMt, sizeof(graph.rootMt), 2, 64);
    alignas(8) uintptr_t unknown = graph.childClass;
    auto* slots = reinterpret_cast<uintptr_t*>(graph.rootObj);
    slots[2] = slots[1];
    slots[1] = reinterpret_cast<uintptr_t>(&unknown);
    replay.Traverse(graph.GetRoot()); // unknown fails, second slot completes the self-test
    replay.Traverse(graph.GetRoot()); // raw header lookup now succeeds for both slots
    EXPECT_EQ(replay.hits, 0u);
    const auto& node = tree._roots.at({graph.rootClass, RootCategory::Stack})->node;
    ASSERT_NE(node.GetChild(graph.childClass), nullptr);
    EXPECT_EQ(node.GetChild(graph.childClass)->instanceCount, 10u);
}

TEST_F(AdjacentRootReplayFixture, VisitedBudgetStillStopsTheDump)
{
    ReferenceChainTraverser limited(&profiler, nullptr, tree, cache, VisitedAddressBitmap::PageStorageBytes);
    AdjacentRootReplay trial(limited);
    const auto root = graph.GetRoot();
    // A second page cannot be marked and therefore must never be dereferenced.
    *reinterpret_cast<uintptr_t*>(graph.rootObj + sizeof(void*)) = root.address + VisitedAddressBitmap::HeapBytesPerPage;
    trial.Traverse(root);
    trial.Traverse(root);
    EXPECT_EQ(limited.GetStopReason(), ReferenceChainTraverser::TraversalStopReason::VisitedMemoryBudgetExhausted);
    EXPECT_EQ(trial.hits, 0u);
    EXPECT_EQ(tree._roots.at({root.classID, root.category})->node.instanceCount, 1u);
}

TEST_F(AdjacentRootReplayFixture, RecoveredFaultDoesNotSuppressTheNextWalk)
{
    Warm();
    auto* badPage = MapInaccessiblePage();
    ASSERT_NE(badPage, nullptr);
    *reinterpret_cast<uintptr_t*>(graph.rootObj + sizeof(void*)) = reinterpret_cast<uintptr_t>(badPage);
    replay.Traverse(graph.GetRoot());
    replay.Traverse(graph.GetRoot());
    UnmapPage(badPage);
    EXPECT_EQ(traverser.GetFaultCount(), 2u);
    EXPECT_EQ(replay.hits, 0u);
}

TEST_F(AdjacentRootReplayFixture, InvalidSlotDiscardsEvenTheValidPrefix)
{
    Warm();
    // The first slot is still valid. A second non-null, invalid address
    // must prevent replay even though the first child was already counted.
    BuildFakeMethodTableWithRefs(graph.rootMt, sizeof(graph.rootMt), 2, 64);
    *reinterpret_cast<uintptr_t*>(graph.rootObj + 2 * sizeof(void*)) = 1;
    replay.Traverse(graph.GetRoot());
    replay.Traverse(graph.GetRoot());
    EXPECT_EQ(replay.hits, 0u);
    const auto& node = tree._roots.at({graph.rootClass, RootCategory::Stack})->node;
    ASSERT_NE(node.GetChild(graph.childClass), nullptr);
    EXPECT_EQ(node.GetChild(graph.childClass)->instanceCount, 10u);
}

TEST_F(AdjacentRootReplayFixture, ANewDumpCannotHitThePreviousAddress)
{
    Warm();
    replay.Traverse(graph.GetRoot());
    replay.Traverse(graph.GetRoot());
    ASSERT_EQ(replay.hits, 1u);

    TypeReferenceTree nextTree;
    ReferenceChainTraverser nextTraverser(&profiler, nullptr, nextTree, cache);
    AdjacentRootReplay next(nextTraverser);
    next.Traverse(graph.GetRoot());
    EXPECT_EQ(next.hits, 0u);
    EXPECT_EQ(profiler.GetClassFromObjectCallCount, 9u);
}

// An exception thrown deep inside the guarded traversal must not escape into the EventPipe
// callback that drives the dump, must not be miscounted as a memory access fault, and must
// stop this dump's traversal without distrusting the GCDesc layout model.
TEST(ReferenceChainTraverserFaultTest, ExceptionEscapingTheGuardAbortsTheDumpWithoutCountingAFault)
{
    testing::NiceMock<ThrowingMockProfiler> profiler;
    TwoObjectGraph graph;
    graph.Build(profiler);

    ICorProfilerInfo12* pInfo = &profiler;
    NullFrameStore frameStore;
    TypeReferenceTree tree;
    InlineVTCache vtCache(pInfo, nullptr);
    ReferenceChainTraverser traverser(
        pInfo,
        &frameStore,
        tree,
        vtCache,
        VisitedAddressBitmap::PageStorageBytes * 16);

    EXPECT_NO_THROW(traverser.TraverseFromSingleRoot(graph.GetRoot()));

    EXPECT_FALSE(traverser.WasAbortedByFaults());
    EXPECT_TRUE(traverser.WasAbortedByException());
    EXPECT_EQ(
        traverser.GetStopReason(),
        ReferenceChainTraverser::TraversalStopReason::UnexpectedException);
    EXPECT_EQ(traverser.GetFaultCount(), 0u);
    EXPECT_TRUE(traverser.IsGCDescTrusted());
}

#if defined(DD_TEST)

namespace
{
class ScopedUnavailableFaultGuard
{
public:
    ScopedUnavailableFaultGuard()
    {
        MemoryFaultGuard::SetUnavailableForTests(true);
    }

    ~ScopedUnavailableFaultGuard()
    {
        MemoryFaultGuard::SetUnavailableForTests(false);
    }
};
} // namespace

TEST(ReferenceChainTraverserFaultTest, UnavailableFaultGuardStopsWithoutExecutingTheRead)
{
    ScopedUnavailableFaultGuard unavailable;

    testing::NiceMock<TraversalFaultMockProfiler> profiler;
    ICorProfilerInfo12* pInfo = &profiler;
    NullFrameStore frameStore;
    TypeReferenceTree tree;
    InlineVTCache vtCache(pInfo, nullptr);
    ReferenceChainTraverser traverser(
        pInfo,
        &frameStore,
        tree,
        vtCache,
        VisitedAddressBitmap::PageStorageBytes * 16);

    traverser.Test_FaultReadUnderGuard(nullptr);

    EXPECT_EQ(traverser.GetFaultCount(), 0u);
    EXPECT_FALSE(traverser.WasAbortedByFaults());
    EXPECT_EQ(
        traverser.GetStopReason(),
        ReferenceChainTraverser::TraversalStopReason::FaultGuardUnavailable);
}

TEST(ReferenceChainTraverserFaultTest, CachedInlineValueTypeSizeAvoidsTraversalLayoutCalls)
{
    alignas(64) std::uint8_t rootMt[4096]{};
    alignas(64) std::uint8_t valueTypeMt[4096]{};
    alignas(64) std::uint8_t childMt[4096]{};
    alignas(16) std::uint8_t rootObj[64]{};
    alignas(16) std::uint8_t childObj[16]{};

    ClassID rootClass = BuildFakeMethodTableWithRefs(rootMt, sizeof(rootMt), 1, 64);
    ClassID valueTypeClass = BuildFakeMethodTableWithRefs(valueTypeMt, sizeof(valueTypeMt), 1, sizeof(void*));
    ClassID childClass = BuildFakeMethodTableNoPointers(childMt, sizeof(childMt));
    uintptr_t childAddress = reinterpret_cast<uintptr_t>(childObj);
    *reinterpret_cast<ClassID*>(rootObj) = rootClass;
    *reinterpret_cast<uintptr_t*>(rootObj + sizeof(void*)) = childAddress;
    *reinterpret_cast<ClassID*>(childObj) = childClass;

    testing::NiceMock<LayoutCountingGraphMockProfiler> profiler;
    profiler.AddObject(childAddress, childClass, sizeof(childObj));

    ICorProfilerInfo12* pInfo = &profiler;
    NullFrameStore frameStore;
    TypeReferenceTree tree;
    InlineVTCache vtCache(pInfo, nullptr);
    InlineVTCache::InlineVTInfo valueTypes;
    valueTypes.fields.push_back(
        {static_cast<ULONG>(sizeof(void*)), valueTypeClass, static_cast<ULONG>(sizeof(void*))});
    vtCache.SetInlineVTInfoForTests(rootClass, std::move(valueTypes));

    ReferenceChainTraverser traverser(
        pInfo,
        &frameStore,
        tree,
        vtCache,
        VisitedAddressBitmap::PageStorageBytes * 16);
    RootInfo root(reinterpret_cast<uintptr_t>(rootObj), RootCategory::Stack, rootClass, sizeof(rootObj));
    traverser.TraverseFromSingleRoot(root);

    EXPECT_EQ(profiler.GetClassLayoutCallCount, 0u);

    RootKey key{rootClass, RootCategory::Stack};
    auto rootIt = tree._roots.find(key);
    ASSERT_NE(rootIt, tree._roots.end());
    const TypeTreeNode* valueTypeNode = rootIt->second->node.GetChild(valueTypeClass);
    ASSERT_NE(valueTypeNode, nullptr);
    ASSERT_NE(valueTypeNode->GetChild(childClass), nullptr);
}

TEST(ReferenceChainTraverserFaultTest, TrustedObjectHeaderAvoidsFurtherProfilerClassLookups)
{
    constexpr size_t ChildCount = 10;
    constexpr SIZE_T RootSize = 128;
    alignas(64) std::uint8_t rootMt[4096]{};
    alignas(64) std::uint8_t childMt[4096]{};
    alignas(16) std::uint8_t rootObj[RootSize]{};
    alignas(16) std::uint8_t childObjects[ChildCount][16]{};

    ClassID rootClass = BuildFakeMethodTableWithRefs(rootMt, sizeof(rootMt), ChildCount, RootSize);
    ClassID childClass = BuildFakeMethodTableNoPointers(childMt, sizeof(childMt));
    *reinterpret_cast<ClassID*>(rootObj) = rootClass;

    testing::NiceMock<GraphMockProfiler> profiler;
    for (size_t i = 0; i < ChildCount; i++)
    {
        uintptr_t childAddress = reinterpret_cast<uintptr_t>(childObjects[i]);
        *reinterpret_cast<ClassID*>(childObjects[i]) = childClass;
        *reinterpret_cast<uintptr_t*>(rootObj + ((i + 1) * sizeof(void*))) = childAddress;
        profiler.AddObject(childAddress, childClass, sizeof(childObjects[i]));
    }

    ICorProfilerInfo12* pInfo = &profiler;
    NullFrameStore frameStore;
    TypeReferenceTree tree;
    InlineVTCache vtCache(pInfo, nullptr);
    ReferenceChainTraverser traverser(
        pInfo,
        &frameStore,
        tree,
        vtCache,
        VisitedAddressBitmap::PageStorageBytes * 16);

    traverser.TraverseFromSingleRoot(
        RootInfo(reinterpret_cast<uintptr_t>(rootObj), RootCategory::Stack, rootClass, RootSize));

    EXPECT_TRUE(traverser.IsGCDescTrusted());
    EXPECT_EQ(profiler.GetClassFromObjectCallCount, 8u);

    const TypeTreeNode* childNode = tree._roots.at({rootClass, RootCategory::Stack})->node.GetChild(childClass);
    ASSERT_NE(childNode, nullptr);
    EXPECT_EQ(childNode->instanceCount, ChildCount);
}

TEST(ReferenceChainTraverserFaultTest, InlineVTLookupCacheAvoidsPerObjectMapLookups)
{
    constexpr size_t ChildCount = 10;
    constexpr SIZE_T RootSize = 128;
    alignas(64) std::uint8_t rootMt[4096]{};
    alignas(64) std::uint8_t childMt[4096]{};
    alignas(16) std::uint8_t rootObj[RootSize]{};
    alignas(16) std::uint8_t childObjects[ChildCount][16]{};

    ClassID rootClass = BuildFakeMethodTableWithRefs(rootMt, sizeof(rootMt), ChildCount, RootSize);
    ClassID childClass = BuildFakeMethodTableWithRefs(childMt, sizeof(childMt), 1, sizeof(childObjects[0]));
    *reinterpret_cast<ClassID*>(rootObj) = rootClass;

    testing::NiceMock<GraphMockProfiler> profiler;
    for (size_t i = 0; i < ChildCount; i++)
    {
        uintptr_t childAddress = reinterpret_cast<uintptr_t>(childObjects[i]);
        *reinterpret_cast<ClassID*>(childObjects[i]) = childClass;
        *reinterpret_cast<uintptr_t*>(rootObj + ((i + 1) * sizeof(void*))) = childAddress;
        profiler.AddObject(childAddress, childClass, sizeof(childObjects[i]));
    }

    ICorProfilerInfo12* pInfo = &profiler;
    NullFrameStore frameStore;
    TypeReferenceTree tree;
    InlineVTCache vtCache(pInfo, nullptr);
    ReferenceChainTraverser traverser(
        pInfo,
        &frameStore,
        tree,
        vtCache,
        VisitedAddressBitmap::PageStorageBytes * 16);

    traverser.TraverseFromSingleRoot(
        RootInfo(reinterpret_cast<uintptr_t>(rootObj), RootCategory::Stack, rootClass, RootSize));

    EXPECT_EQ(vtCache.GetLookupCountForTests(), 2u);
}

TEST(ReferenceChainTraverserFaultTest, ObjectHeaderMismatchStopsTraversalWithoutAddingUntrustedTypes)
{
    alignas(64) std::uint8_t rootMt[4096]{};
    alignas(64) std::uint8_t queuedMt[4096]{};
    alignas(64) std::uint8_t expectedMt[4096]{};
    alignas(64) std::uint8_t wrongMt[4096]{};
    alignas(16) std::uint8_t rootObj[64]{};
    alignas(16) std::uint8_t queuedObj[64]{};
    alignas(16) std::uint8_t mismatchedObj[16]{};

    ClassID rootClass = BuildFakeMethodTableWithRefs(rootMt, sizeof(rootMt), 3, sizeof(rootObj));
    ClassID queuedClass = BuildFakeMethodTableWithRefs(queuedMt, sizeof(queuedMt), 1, sizeof(queuedObj));
    ClassID expectedClass = BuildFakeMethodTableNoPointers(expectedMt, sizeof(expectedMt));
    ClassID wrongClass = BuildFakeMethodTableNoPointers(wrongMt, sizeof(wrongMt));
    uintptr_t queuedAddress = reinterpret_cast<uintptr_t>(queuedObj);
    uintptr_t mismatchedAddress = reinterpret_cast<uintptr_t>(mismatchedObj);
    *reinterpret_cast<ClassID*>(rootObj) = rootClass;
    *reinterpret_cast<uintptr_t*>(rootObj + sizeof(void*)) = queuedAddress;
    *reinterpret_cast<uintptr_t*>(rootObj + (2 * sizeof(void*))) = mismatchedAddress;
    *reinterpret_cast<uintptr_t*>(rootObj + (3 * sizeof(void*))) = mismatchedAddress;
    *reinterpret_cast<ClassID*>(queuedObj) = queuedClass;
    *reinterpret_cast<ClassID*>(mismatchedObj) = wrongClass;

    testing::NiceMock<GraphMockProfiler> profiler;
    profiler.AddObject(queuedAddress, queuedClass, sizeof(queuedObj));
    profiler.AddObject(mismatchedAddress, expectedClass, sizeof(mismatchedObj));

    ICorProfilerInfo12* pInfo = &profiler;
    NullFrameStore frameStore;
    TypeReferenceTree tree;
    InlineVTCache vtCache(pInfo, nullptr);
    ReferenceChainTraverser traverser(
        pInfo,
        &frameStore,
        tree,
        vtCache,
        VisitedAddressBitmap::PageStorageBytes * 16);

    traverser.TraverseFromSingleRoot(
        RootInfo(reinterpret_cast<uintptr_t>(rootObj), RootCategory::Stack, rootClass, sizeof(rootObj)));

    EXPECT_FALSE(traverser.IsGCDescTrusted());
    EXPECT_EQ(traverser.GetFaultCount(), 0u);
    EXPECT_EQ(profiler.GetClassFromObjectCallCount, 2u);

    const TypeTreeNode& rootNode = tree._roots.at({rootClass, RootCategory::Stack})->node;
    EXPECT_NE(rootNode.GetChild(queuedClass), nullptr);
    EXPECT_EQ(rootNode.GetChild(expectedClass), nullptr);
    EXPECT_EQ(rootNode.GetChild(wrongClass), nullptr);

    // The queued object must not be scanned after the mismatch. Only the root
    // reached the inline-VT lookup performed for each scanned object.
    EXPECT_EQ(vtCache.GetLookupCountForTests(), 1u);
}

// The guard only recovers from memory access faults, so a C++ exception must pass straight
// through it. On Windows that means the SEH filter no longer swallows exception code
// 0xE06D7363; on Linux it means the "in guarded traversal" flag is cleared while unwinding,
// without which the next fault on this thread would siglongjmp into a dead frame.
TEST(ReferenceChainTraverserFaultTest, ExceptionUnderGuardPropagatesAndLeavesTheGuardUsable)
{
    void* badPage = MapInaccessiblePage();
    ASSERT_NE(badPage, nullptr);

    testing::NiceMock<TraversalFaultMockProfiler> profiler;
    ICorProfilerInfo12* pInfo = &profiler;
    NullFrameStore frameStore;
    TypeReferenceTree tree;
    InlineVTCache vtCache(pInfo, nullptr);
    ReferenceChainTraverser traverser(
        pInfo,
        &frameStore,
        tree,
        vtCache,
        VisitedAddressBitmap::PageStorageBytes * 16);

    EXPECT_THROW(traverser.Test_ThrowUnderGuard(), std::runtime_error);

    // The exception was not mistaken for an unreadable address.
    EXPECT_EQ(traverser.GetFaultCount(), 0u);

    // A real fault afterwards is still recovered rather than crashing the process,
    // which is only true if the guard left no state behind.
    traverser.Test_FaultReadUnderGuard(badPage);
    EXPECT_EQ(traverser.GetFaultCount(), 1u);
    EXPECT_TRUE(traverser.IsGCDescTrusted());

    UnmapPage(badPage);
}

TEST(ReferenceChainTraverserFaultTest, TestFaultReadUnderGuardIncrementsFaultCountButKeepsGCDescTrusted)
{
    void* badPage = MapInaccessiblePage();
    ASSERT_NE(badPage, nullptr);

    testing::NiceMock<TraversalFaultMockProfiler> profiler;
    ICorProfilerInfo12* pInfo = &profiler;
    NullFrameStore frameStore;
    TypeReferenceTree tree;
    InlineVTCache vtCache(pInfo, nullptr);
    ReferenceChainTraverser traverser(
        pInfo,
        &frameStore,
        tree,
        vtCache,
        VisitedAddressBitmap::PageStorageBytes * 16);

    ASSERT_TRUE(traverser.IsGCDescTrusted());
    ASSERT_EQ(traverser.GetFaultCount(), 0u);

    traverser.Test_FaultReadUnderGuard(badPage);

    // A memory access fault is data-level: it is counted but never distrusts GCDesc.
    ASSERT_EQ(traverser.GetFaultCount(), 1u);
    ASSERT_TRUE(traverser.IsGCDescTrusted());
    ASSERT_FALSE(traverser.WasAbortedByFaults());

    UnmapPage(badPage);
}

TEST(ReferenceChainTraverserFaultTest, TraverseFromSingleRootFaultKeepsGCDescTrusted)
{
    void* badPage = MapInaccessiblePage();
    ASSERT_NE(badPage, nullptr);

    alignas(64) std::uint8_t mtStorage[4096]{};
    ClassID fakeClass = BuildFakeMethodTableWithOneRefSeries(mtStorage, sizeof(mtStorage));

    testing::NiceMock<TraversalFaultMockProfiler> profiler;
    ICorProfilerInfo12* pInfo = &profiler;
    NullFrameStore frameStore;
    TypeReferenceTree tree;
    InlineVTCache vtCache(pInfo, nullptr);
    ReferenceChainTraverser traverser(
        pInfo,
        &frameStore,
        tree,
        vtCache,
        VisitedAddressBitmap::PageStorageBytes * 16);

    RootInfo root(reinterpret_cast<uintptr_t>(badPage), RootCategory::Stack, fakeClass, 64);
    ASSERT_TRUE(traverser.IsGCDescTrusted());

    traverser.TraverseFromSingleRoot(root);

    // The root object itself is unreadable, so scanning it faults once. That fault
    // must NOT permanently disable GCDesc traversal.
    ASSERT_EQ(traverser.GetFaultCount(), 1u);
    ASSERT_TRUE(traverser.IsGCDescTrusted());
    ASSERT_FALSE(traverser.WasAbortedByFaults());

    // A later, readable root is still processed (the traverser was not disabled).
    traverser.TraverseFromSingleRoot(root);

    UnmapPage(badPage);
}

TEST(ReferenceChainTraverserFaultTest, TraversalResumesAfterFault)
{
    void* badPage = MapInaccessiblePage();
    ASSERT_NE(badPage, nullptr);

    alignas(64) std::uint8_t rootMt[4096]{};
    alignas(64) std::uint8_t childMt[4096]{};
    alignas(64) std::uint8_t badMt[4096]{};
    alignas(64) std::uint8_t grandChildMt[4096]{};

    // root has two ref slots after its header (childA, then B on the bad page);
    // childA has one ref slot after its header (grandChild); B faults when inspected;
    // grandChild has no pointers (leaf).
    ClassID rootClass = BuildFakeMethodTableWithRefs(rootMt, sizeof(rootMt), 2, 64);
    ClassID childClass = BuildFakeMethodTableWithRefs(childMt, sizeof(childMt), 1, 64);
    ClassID badClass = BuildFakeMethodTableWithRefs(badMt, sizeof(badMt), 1, 64);
    ClassID grandChildClass = BuildFakeMethodTableNoPointers(grandChildMt, sizeof(grandChildMt));

    alignas(16) std::uint8_t rootObj[64]{};
    alignas(16) std::uint8_t childObj[64]{};
    alignas(16) std::uint8_t grandChildObj[16]{};

    uintptr_t childAddr = reinterpret_cast<uintptr_t>(childObj);
    uintptr_t grandChildAddr = reinterpret_cast<uintptr_t>(grandChildObj);
    uintptr_t badAddr = reinterpret_cast<uintptr_t>(badPage);

    *reinterpret_cast<ClassID*>(rootObj) = rootClass;
    *reinterpret_cast<uintptr_t*>(rootObj + sizeof(void*)) = childAddr;
    *reinterpret_cast<uintptr_t*>(rootObj + (2 * sizeof(void*))) = badAddr;
    *reinterpret_cast<ClassID*>(childObj) = childClass;
    *reinterpret_cast<uintptr_t*>(childObj + sizeof(void*)) = grandChildAddr;
    *reinterpret_cast<ClassID*>(grandChildObj) = grandChildClass;

    testing::NiceMock<GraphMockProfiler> profiler;
    profiler.AddObject(childAddr, childClass, 64);
    profiler.AddObject(badAddr, badClass, 64);
    profiler.AddObject(grandChildAddr, grandChildClass, 32);

    ICorProfilerInfo12* pInfo = &profiler;
    NullFrameStore frameStore;
    TypeReferenceTree tree;
    InlineVTCache vtCache(pInfo, nullptr);
    ReferenceChainTraverser traverser(
        pInfo,
        &frameStore,
        tree,
        vtCache,
        VisitedAddressBitmap::PageStorageBytes * 16);

    RootInfo root(reinterpret_cast<uintptr_t>(rootObj), RootCategory::Stack, rootClass, 64);
    traverser.TraverseFromSingleRoot(root);

    // Exactly one object (B) faulted; the traverser stays trusted and not aborted.
    ASSERT_EQ(traverser.GetFaultCount(), 1u);
    ASSERT_TRUE(traverser.IsGCDescTrusted());
    ASSERT_FALSE(traverser.WasAbortedByFaults());

    // The sibling branch (root -> childA -> grandChild) was traversed AFTER the fault,
    // which proves traversal resumed instead of abandoning the whole root.
    RootKey key{rootClass, RootCategory::Stack};
    auto it = tree._roots.find(key);
    ASSERT_NE(it, tree._roots.end());

    const TypeTreeNode& rootNode = it->second->node;
    const TypeTreeNode* childNode = rootNode.GetChild(childClass);
    ASSERT_NE(childNode, nullptr);
    ASSERT_NE(childNode->GetChild(grandChildClass), nullptr);

    UnmapPage(badPage);
}

TEST(ReferenceChainTraverserFaultTest, FaultBudgetStopsDumpWithoutDistrustingGCDesc)
{
    void* badPage = MapInaccessiblePage();
    ASSERT_NE(badPage, nullptr);

    testing::NiceMock<TraversalFaultMockProfiler> profiler;
    ICorProfilerInfo12* pInfo = &profiler;
    NullFrameStore frameStore;
    TypeReferenceTree tree;
    InlineVTCache vtCache(pInfo, nullptr);
    ReferenceChainTraverser traverser(
        pInfo,
        &frameStore,
        tree,
        vtCache,
        VisitedAddressBitmap::PageStorageBytes * 16);

    // Drive enough faults to exhaust the per-dump budget (MaxFaultsPerDump == 16).
    for (int i = 0; i < 16; i++)
    {
        traverser.Test_FaultReadUnderGuard(badPage);
    }

    ASSERT_TRUE(traverser.WasAbortedByFaults());
    ASSERT_EQ(traverser.GetFaultCount(), 16u);
    // Even at the budget, the layout self-test signal is untouched.
    ASSERT_TRUE(traverser.IsGCDescTrusted());

    // Once the budget is exhausted, further guarded reads are skipped (no more faults).
    traverser.Test_FaultReadUnderGuard(badPage);
    ASSERT_EQ(traverser.GetFaultCount(), 16u);

    UnmapPage(badPage);
}

TEST(ReferenceChainTraverserFaultTest, SelfTestFailureStillDisablesPermanently)
{
    alignas(64) std::uint8_t mtStorage[4096]{};
    ClassID fakeClass = BuildFakeMethodTableWithOneRefSeries(mtStorage, sizeof(mtStorage));

    alignas(8) std::uint8_t rootObj[64]{};

    testing::NiceMock<SelfTestFailMockProfiler> profiler;
    ICorProfilerInfo12* pInfo = &profiler;
    NullFrameStore frameStore;
    TypeReferenceTree tree;
    InlineVTCache vtCache(pInfo, nullptr);
    ReferenceChainTraverser traverser(
        pInfo,
        &frameStore,
        tree,
        vtCache,
        VisitedAddressBitmap::PageStorageBytes * 16);

    ASSERT_TRUE(traverser.IsGCDescTrusted());

    // The object is readable (no memory fault), but the GCDesc self-test detects a
    // layout contradiction and disables the reader -- the permanent path, unchanged.
    RootInfo root(reinterpret_cast<uintptr_t>(rootObj), RootCategory::Stack, fakeClass, 64);
    traverser.TraverseFromSingleRoot(root);

    ASSERT_FALSE(traverser.IsGCDescTrusted());
    ASSERT_EQ(traverser.GetFaultCount(), 0u);
    ASSERT_FALSE(traverser.WasAbortedByFaults());
}

#endif
