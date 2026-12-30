// Unless explicitly stated otherwise all files in this repository are licensed under the Apache 2 License.
// This product includes software developed at Datadog (https://www.datadoghq.com/). Copyright 2022 Datadog, Inc.

#include "gmock/gmock.h"
#include "gtest/gtest.h"

#include "VisitedAddressBitmap.h"
#include "TypeReferenceTree.h"
#include "TypeReferenceTreeJsonSerializer.h"
#include "TypeReferenceTreeBinarySerializer.h"
#include "IFrameStore.h"

#include <cstdint>
#include <iterator>
#include <set>
#include <sstream>
#include <string>
#include <unordered_map>
#include <vector>

using ::testing::HasSubstr;

// ============================================================================
// Fake IFrameStore for unit tests
// ============================================================================

namespace
{
// The two GetTypeName overloads deliberately return different names, exactly like
// FrameStore does: the std::string one is namespace qualified while the
// std::string_view one is reserved for the allocations recorder and drops the
// namespace. Serializers must use the qualified one so that the type names they
// emit match the ones in the class histogram.
class FakeFrameStore : public IFrameStore
{
public:
    void RegisterType(ClassID classId, const std::string& typeName)
    {
        _typeNames[classId] = typeName;
        _shortTypeNames[classId] = BuildShortName(typeName);
    }

    std::pair<bool, FrameInfoView> GetFrame(uintptr_t instructionPointer) override
    {
        return {false, {"", "", "", 0}};
    }

    bool GetTypeName(ClassID classId, std::string& name) override
    {
        auto it = _typeNames.find(classId);
        if (it != _typeNames.end())
        {
            name = it->second;
            return true;
        }
        return false;
    }

    bool GetTypeName(ClassID classId, std::string_view& name) override
    {
        auto it = _shortTypeNames.find(classId);
        if (it != _shortTypeNames.end())
        {
            name = it->second;
            return true;
        }
        return false;
    }


    // IMemoryFootprintProvider
    size_t GetMemorySize() const override
    {
        return 0;
    }
    void LogMemoryBreakdown() const override
    {
    }

private:
    // Approximates the short name FrameStore caches (Type + Parameters) by dropping
    // everything up to the last dot that precedes the generic parameters.
    //
    // It is only an approximation: FrameStore joins a nested type to its enclosing types
    // with a dot and keeps them in Type, so for "MyApp.Outer.Inner" it returns
    // "Outer.Inner" where this returns "Inner". The tests below only use non-nested
    // names, where the two agree.
    static std::string BuildShortName(const std::string& typeName)
    {
        auto genericStart = typeName.find('<');
        auto searchEnd = (genericStart == std::string::npos) ? typeName.size() : genericStart;
        if (searchEnd == 0)
        {
            return typeName;
        }

        auto lastDot = typeName.rfind('.', searchEnd - 1);
        if (lastDot == std::string::npos)
        {
            return typeName;
        }

        return typeName.substr(lastDot + 1);
    }

private:
    std::unordered_map<ClassID, std::string> _typeNames;
    std::unordered_map<ClassID, std::string> _shortTypeNames;
};

// ============================================================================
// Test helpers
// ============================================================================

// Adds one instance of `classId` under `parent` (creating the child if needed) and returns it.
TypeTreeNode* AddChild(TypeTreeNode* parent, ClassID classId)
{
    TypeTreeNode* child = parent->GetOrCreateChild(classId);
    child->AddInstance();
    return child;
}

// Checks the type, the instance count and the reserved total size (always 0) of a tree node.
::testing::AssertionResult IsNode(const TypeTreeNode* node, ClassID typeId, uint64_t instanceCount)
{
    if (node == nullptr)
    {
        return ::testing::AssertionFailure() << "node is null";
    }

    if (node->typeID != typeId || node->instanceCount != instanceCount || node->totalSize != 0)
    {
        return ::testing::AssertionFailure()
               << "expected {type " << typeId << ", instances " << instanceCount << ", total size 0} but got {type "
               << node->typeID << ", instances " << node->instanceCount << ", total size " << node->totalSize << "}";
    }

    return ::testing::AssertionSuccess();
}

size_t CountOccurrences(const std::string& text, const std::string& needle)
{
    size_t count = 0;
    for (auto pos = text.find(needle); pos != std::string::npos; pos = text.find(needle, pos + 1))
    {
        count++;
    }
    return count;
}

// Every '{' / '[' is closed, and never closed before it is opened.
::testing::AssertionResult IsBalanced(const std::string& json)
{
    int braces = 0;
    int brackets = 0;
    for (char c : json)
    {
        braces += (c == '{') - (c == '}');
        brackets += (c == '[') - (c == ']');
        if (braces < 0 || brackets < 0)
        {
            return ::testing::AssertionFailure() << "Unbalanced closing brace or bracket in: " << json;
        }
    }

    if (braces != 0 || brackets != 0)
    {
        return ::testing::AssertionFailure() << "Unclosed brace or bracket in: " << json;
    }
    return ::testing::AssertionSuccess();
}

// Every name appears in the JSON as a quoted string.
::testing::AssertionResult ContainsTypeNames(const std::string& json, const std::vector<std::string>& typeNames)
{
    for (const auto& typeName : typeNames)
    {
        if (json.find("\"" + typeName + "\"") == std::string::npos)
        {
            return ::testing::AssertionFailure() << "Missing type " << typeName << " in JSON: " << json;
        }
    }
    return ::testing::AssertionSuccess();
}

struct CategoryCode
{
    RootCategory category;
    const char* jsonCode;
};

// One entry per RootCategory, with the code the JSON serializer emits for it.
constexpr CategoryCode AllCategories[] = {
    {RootCategory::Stack, "K"},
    {RootCategory::StaticVariable, "S"},
    {RootCategory::Finalizer, "F"},
    {RootCategory::Handle, "H"},
    {RootCategory::Pinning, "P"},
    {RootCategory::ConditionalWeakTable, "W"},
    {RootCategory::COM, "R"},
    {RootCategory::Other, "O"},
    {RootCategory::Unknown, "?"},
};

static_assert(std::size(AllCategories) == RootCategoryCount, "AllCategories must list every RootCategory value");

// Reads the binary format written by TypeReferenceTreeBinarySerializer.
// The structs mirror the wire layout; the defaults are the values most tests expect.
struct BinHeader
{
    std::string magic = "DDRT";
    uint64_t version = 1;
    uint64_t typeCount = 0;
    uint64_t rootCount = 0;

    bool operator==(const BinHeader&) const = default;
    friend std::ostream& operator<<(std::ostream& os, const BinHeader& h)
    {
        return os << "{magic " << h.magic << ", version " << h.version << ", types " << h.typeCount << ", roots "
                  << h.rootCount << "}";
    }
};

struct BinNode
{
    uint64_t typeIndex = 0;
    uint64_t instanceCount = 1;
    uint64_t totalSize = 0;
    uint64_t childCount = 0;

    bool operator==(const BinNode&) const = default;
    friend std::ostream& operator<<(std::ostream& os, const BinNode& n)
    {
        return os << "{type " << n.typeIndex << ", instances " << n.instanceCount << ", total size " << n.totalSize
                  << ", children " << n.childCount << "}";
    }
};

struct BinRoot
{
    uint64_t typeIndex = 0;
    RootCategory category = RootCategory::Stack;
    uint64_t instanceCount = 1;
    uint64_t totalSize = 0;
    std::string fieldName;
    uint64_t childCount = 0;

    bool operator==(const BinRoot&) const = default;
    friend std::ostream& operator<<(std::ostream& os, const BinRoot& r)
    {
        return os << "{type " << r.typeIndex << ", category " << static_cast<int>(r.category) << ", instances "
                  << r.instanceCount << ", total size " << r.totalSize << ", field '" << r.fieldName << "', children "
                  << r.childCount << "}";
    }
};

class BinReader
{
public:
    explicit BinReader(std::vector<uint8_t> data) : _data(std::move(data)), _pos(0) {}

    uint64_t ReadVarint()
    {
        uint64_t value = 0;
        int shift = 0;
        while (_pos < _data.size() && shift < 64)
        {
            uint8_t byte = _data[_pos++];
            value |= static_cast<uint64_t>(byte & 0x7F) << shift;
            if ((byte & 0x80) == 0)
                return value;
            shift += 7;
        }
        ADD_FAILURE() << "Truncated or malformed varint at pos " << _pos << " (size " << _data.size() << ")";
        return 0;
    }

    uint8_t ReadByte()
    {
        if (_pos >= _data.size())
        {
            ADD_FAILURE() << "ReadByte past end at pos " << _pos << " (size " << _data.size() << ")";
            return 0;
        }
        return _data[_pos++];
    }

    std::string ReadString()
    {
        auto len = static_cast<size_t>(ReadVarint());
        if (_pos + len > _data.size())
        {
            ADD_FAILURE() << "ReadString needs " << len << " bytes at pos " << _pos << " (size " << _data.size() << ")";
            _pos = _data.size();
            return {};
        }
        std::string s(reinterpret_cast<const char*>(_data.data() + _pos), len);
        _pos += len;
        return s;
    }

    std::vector<std::string> ReadStrings(size_t count)
    {
        std::vector<std::string> strings;
        for (size_t i = 0; i < count; i++)
        {
            strings.push_back(ReadString());
        }
        return strings;
    }

    // magic, version, type_count, root_count
    BinHeader ReadHeader()
    {
        BinHeader header;
        if (_pos + 4 > _data.size())
        {
            ADD_FAILURE() << "ReadHeader needs 4 magic bytes at pos " << _pos << " (size " << _data.size() << ")";
            _pos = _data.size();
            return header;
        }
        header.magic.assign(reinterpret_cast<const char*>(_data.data() + _pos), 4);
        _pos += 4;
        header.version = ReadVarint();
        header.typeCount = ReadVarint();
        header.rootCount = ReadVarint();
        return header;
    }

    // type_index, category, ic, ts, field name, child_count
    BinRoot ReadRoot()
    {
        BinRoot root;
        root.typeIndex = ReadVarint();
        root.category = static_cast<RootCategory>(ReadByte());
        root.instanceCount = ReadVarint();
        root.totalSize = ReadVarint();
        root.fieldName = ReadString();
        root.childCount = ReadVarint();
        return root;
    }

    // type_index, ic, ts, child_count
    BinNode ReadNode()
    {
        BinNode node;
        node.typeIndex = ReadVarint();
        node.instanceCount = ReadVarint();
        node.totalSize = ReadVarint();
        node.childCount = ReadVarint();
        return node;
    }

    bool AtEnd() const { return _pos == _data.size(); }

private:
    std::vector<uint8_t> _data;
    size_t _pos;
};

// ============================================================================
// Fixture shared by the tree and serializer tests
// ============================================================================

// Owns the tree under test and the fake frame store that names its types.
class ReferenceChainTestFixture : public ::testing::Test
{
protected:
    // Registers the name of a type and returns its id, so a test can declare and name a type in one line.
    ClassID Register(ClassID classId, const std::string& typeName)
    {
        _frameStore.RegisterType(classId, typeName);
        return classId;
    }

    std::string Json()
    {
        return TypeReferenceTreeJsonSerializer::Serialize(_tree, &_frameStore);
    }

    std::vector<uint8_t> Binary()
    {
        return TypeReferenceTreeBinarySerializer::Serialize(_tree, &_frameStore);
    }

    // Builds MyApp.Root -> MyApp.Middle -> MyApp.Leaf. The JSON and the binary serializers are
    // checked against the same chain.
    void BuildRootMiddleLeafChain()
    {
        TypeTreeNode* root = _tree.AddRoot(Register(100, "MyApp.Root"), RootCategory::Stack);
        TypeTreeNode* middle = AddChild(root, Register(200, "MyApp.Middle"));
        AddChild(middle, Register(300, "MyApp.Leaf"));
    }

    // Builds KnownType -> <type that was never registered in the frame store>.
    void BuildKnownRootWithUnresolvableChild()
    {
        TypeTreeNode* root = _tree.AddRoot(Register(100, "KnownType"), RootCategory::Stack);
        AddChild(root, 999);
    }

    // Builds Dictionary<String,Order> -> Customer, both with namespace-qualified names.
    void BuildQualifiedNamesTree()
    {
        ClassID dictionary = Register(100, QualifiedDictionaryName);
        ClassID customer = Register(200, QualifiedCustomerName);
        AddChild(_tree.AddRoot(dictionary, RootCategory::StaticVariable), customer);
    }

    // Adds one root per RootCategory, of types Type0, Type1...
    void AddOneRootPerCategory()
    {
        for (size_t i = 0; i < RootCategoryCount; i++)
        {
            _tree.AddRoot(Register(100 + i, "Type" + std::to_string(i)), AllCategories[i].category);
        }
    }

    static constexpr const char* QualifiedDictionaryName = "System.Collections.Generic.Dictionary<System.String,MyApp.Order>";
    static constexpr const char* QualifiedCustomerName = "MyApp.Nested.Customer";

    FakeFrameStore _frameStore;
    TypeReferenceTree _tree;
};

class TypeReferenceTreeTest : public ReferenceChainTestFixture
{
};

class TypeReferenceTreeJsonSerializerTest : public ReferenceChainTestFixture
{
};

class TypeReferenceTreeBinarySerializerTest : public ReferenceChainTestFixture
{
};

using VisitResult = VisitedAddressBitmap::VisitResult;

constexpr uintptr_t PageAddress(size_t pageIndex)
{
    return VisitedAddressBitmap::HeapBytesPerPage * pageIndex;
}
} // namespace

// ============================================================================
// VisitedAddressBitmap Tests
// ============================================================================

TEST(VisitedAddressBitmapTest, MarksFirstAndDuplicateVisits)
{
    VisitedAddressBitmap visited(VisitedAddressBitmap::PageStorageBytes);
    constexpr uintptr_t address = 0x1000;

    ASSERT_EQ(visited.TryMarkFirstVisit(address), VisitResult::FirstVisit);
    ASSERT_EQ(visited.TryMarkFirstVisit(address), VisitResult::AlreadyVisited);
    ASSERT_EQ(visited.Size(), 1u);
}

TEST(VisitedAddressBitmapTest, TracksAddressesInSameAndDifferentPages)
{
    VisitedAddressBitmap visited(VisitedAddressBitmap::PageStorageBytes * 2);
    constexpr uintptr_t firstPage = PageAddress(4);
    constexpr uintptr_t samePage = firstPage + sizeof(void*);
    constexpr uintptr_t differentPage = PageAddress(5);

    ASSERT_EQ(visited.TryMarkFirstVisit(firstPage), VisitResult::FirstVisit);
    ASSERT_EQ(visited.TryMarkFirstVisit(samePage), VisitResult::FirstVisit);
    ASSERT_EQ(visited.TryMarkFirstVisit(differentPage), VisitResult::FirstVisit);
    ASSERT_EQ(visited.Size(), 3u);
    ASSERT_EQ(visited.GetAllocatedPageCount(), 2u);
}

TEST(VisitedAddressBitmapTest, ClearForRootStartsNewEpoch)
{
    VisitedAddressBitmap visited(VisitedAddressBitmap::PageStorageBytes);
    constexpr uintptr_t address = PageAddress(8);

    ASSERT_EQ(visited.TryMarkFirstVisit(address), VisitResult::FirstVisit);

    // ClearForRoot is an O(1) logical clear: old-epoch bits are ignored.
    visited.ClearForRoot();

    ASSERT_EQ(visited.Size(), 0u);
    ASSERT_EQ(visited.TryMarkFirstVisit(address), VisitResult::FirstVisit);
    ASSERT_EQ(visited.TryMarkFirstVisit(address), VisitResult::AlreadyVisited);
}

TEST(VisitedAddressBitmapTest, ReusesAllocatedPagesAcrossRoots)
{
    VisitedAddressBitmap visited(VisitedAddressBitmap::PageStorageBytes * 2);
    constexpr uintptr_t firstPage = PageAddress(10);
    constexpr uintptr_t secondPage = PageAddress(11);

    ASSERT_EQ(visited.TryMarkFirstVisit(firstPage), VisitResult::FirstVisit);
    ASSERT_EQ(visited.TryMarkFirstVisit(secondPage), VisitResult::FirstVisit);
    ASSERT_EQ(visited.GetPageAllocationCount(), 2u);

    visited.ClearForRoot();

    ASSERT_EQ(visited.TryMarkFirstVisit(secondPage), VisitResult::FirstVisit);
    ASSERT_EQ(visited.TryMarkFirstVisit(firstPage), VisitResult::FirstVisit);
    ASSERT_EQ(visited.GetPageAllocationCount(), 2u);
    ASSERT_EQ(visited.GetAllocatedPageCount(), 2u);
}

TEST(VisitedAddressBitmapTest, RetainsPeakEntryCountAcrossRoots)
{
    VisitedAddressBitmap visited(VisitedAddressBitmap::PageStorageBytes);
    constexpr uintptr_t page = PageAddress(12);

    ASSERT_EQ(visited.TryMarkFirstVisit(page), VisitResult::FirstVisit);
    ASSERT_EQ(visited.TryMarkFirstVisit(page + sizeof(void*)), VisitResult::FirstVisit);
    ASSERT_EQ(visited.TryMarkFirstVisit(page + (2 * sizeof(void*))), VisitResult::FirstVisit);
    ASSERT_EQ(visited.GetPeakEntryCount(), 3u);

    visited.ClearForRoot();
    ASSERT_EQ(visited.TryMarkFirstVisit(page), VisitResult::FirstVisit);

    ASSERT_EQ(visited.Size(), 1u);
    ASSERT_EQ(visited.GetPeakEntryCount(), 3u);
}

TEST(VisitedAddressBitmapTest, MarkPossiblyInconsistentForcesFullReset)
{
    VisitedAddressBitmap visited(VisitedAddressBitmap::PageStorageBytes * 2);
    constexpr uintptr_t firstPage = PageAddress(14);
    constexpr uintptr_t secondPage = PageAddress(15);

    ASSERT_EQ(visited.TryMarkFirstVisit(firstPage), VisitResult::FirstVisit);
    ASSERT_EQ(visited.TryMarkFirstVisit(secondPage), VisitResult::FirstVisit);

    visited.MarkPossiblyInconsistent();
    visited.ClearForRoot();

    ASSERT_EQ(visited.Size(), 0u);
    ASSERT_EQ(visited.TryMarkFirstVisit(firstPage), VisitResult::FirstVisit);
    ASSERT_EQ(visited.TryMarkFirstVisit(secondPage), VisitResult::FirstVisit);
    ASSERT_EQ(visited.GetPageAllocationCount(), 2u);
}

TEST(VisitedAddressBitmapTest, OnePageBudgetReportsCapacityExceeded)
{
    VisitedAddressBitmap visited(VisitedAddressBitmap::PageStorageBytes);
    constexpr uintptr_t firstPage = PageAddress(16);
    constexpr uintptr_t secondPage = PageAddress(17);

    ASSERT_EQ(visited.TryMarkFirstVisit(firstPage), VisitResult::FirstVisit);
    ASSERT_EQ(visited.TryMarkFirstVisit(firstPage + sizeof(void*)), VisitResult::FirstVisit);
    ASSERT_EQ(visited.TryMarkFirstVisit(secondPage), VisitResult::CapacityExceeded);
    ASSERT_EQ(visited.Size(), 2u);
    ASSERT_EQ(visited.GetAllocatedPageCount(), 1u);
    ASSERT_EQ(visited.GetCapacityExceededCount(), 1u);
}

TEST(VisitedAddressBitmapTest, BenchmarkStatsDistinguishLastPageHitsFromIndexProbes)
{
    VisitedAddressBitmap visited(VisitedAddressBitmap::PageStorageBytes * 2, true);
    constexpr uintptr_t firstPage = PageAddress(18);
    constexpr uintptr_t secondPage = PageAddress(19);

    visited.TryMarkFirstVisit(firstPage);
    visited.TryMarkFirstVisit(firstPage + sizeof(void*));
    visited.TryMarkFirstVisit(secondPage);
    visited.TryMarkFirstVisit(firstPage);

    ASSERT_EQ(visited.GetLastPageHitCount(), 1u);
    ASSERT_EQ(visited.GetPageIndexLookupCount(), 3u);
    ASSERT_GE(visited.GetPageIndexProbeCount(), visited.GetPageIndexLookupCount());
}

TEST(VisitedAddressBitmapTest, BenchmarkStatsAreDisabledByDefault)
{
    VisitedAddressBitmap visited(VisitedAddressBitmap::PageStorageBytes);
    constexpr uintptr_t page = PageAddress(20);

    visited.TryMarkFirstVisit(page);
    visited.TryMarkFirstVisit(page + sizeof(void*));

    ASSERT_EQ(visited.GetLastPageHitCount(), 0u);
    ASSERT_EQ(visited.GetPageIndexLookupCount(), 0u);
    ASSERT_EQ(visited.GetPageIndexProbeCount(), 0u);
}

// ============================================================================
// TypeTreeNode Tests
// ============================================================================

TEST(TypeTreeNodeTest, InitialState)
{
    TypeTreeNode node(100);
    ASSERT_TRUE(IsNode(&node, 100, 0));
    ASSERT_FALSE(node.HasChildren());
}

TEST(TypeTreeNodeTest, AddInstance)
{
    TypeTreeNode node(100);
    node.AddInstance();
    node.AddInstance();

    ASSERT_TRUE(IsNode(&node, 100, 2));
}

TEST(TypeTreeNodeTest, GetOrCreateChildCreatesNew)
{
    TypeTreeNode node(100);
    TypeTreeNode* child = node.GetOrCreateChild(200);

    ASSERT_TRUE(IsNode(child, 200, 0));
    ASSERT_EQ(node.GetChildCount(), 1u);
}

TEST(TypeTreeNodeTest, GetOrCreateChildReturnsExisting)
{
    TypeTreeNode node(100);
    TypeTreeNode* child1 = node.GetOrCreateChild(200);
    child1->AddInstance();

    TypeTreeNode* child2 = node.GetOrCreateChild(200);

    ASSERT_EQ(child1, child2); // Same pointer
    ASSERT_EQ(child2->instanceCount, 1u); // Still has the instance we added
    ASSERT_EQ(node.GetChildCount(), 1u); // Still only one child
}

TEST(TypeTreeNodeTest, MultipleChildrenCreated)
{
    TypeTreeNode node(100);
    TypeTreeNode* childA = node.GetOrCreateChild(200);
    TypeTreeNode* childB = node.GetOrCreateChild(300);

    ASSERT_NE(childA, childB);
    ASSERT_EQ(childA->typeID, 200u);
    ASSERT_EQ(childB->typeID, 300u);
    ASSERT_EQ(node.GetChildCount(), 2u);
}

TEST(TypeTreeNodeTest, OverflowChildrenPreserveInlineChildPointers)
{
    TypeTreeNode node(100);
    TypeTreeNode* firstChild = node.GetOrCreateChild(200);

    node.GetOrCreateChild(201);
    node.GetOrCreateChild(202);
    node.GetOrCreateChild(203);
    TypeTreeNode* firstOverflowChild = node.GetOrCreateChild(204);
    TypeTreeNode* secondOverflowChild = node.GetOrCreateChild(205);

    ASSERT_EQ(node.GetChildCount(), 6u);
    ASSERT_EQ(node.GetOrCreateChild(200), firstChild);
    ASSERT_EQ(node.GetOrCreateChild(204), firstOverflowChild);
    ASSERT_EQ(node.GetOrCreateChild(205), secondOverflowChild);
}

TEST(TypeTreeNodeTest, GetChildReturnsExisting)
{
    TypeTreeNode node(100);
    AddChild(&node, 200);

    ASSERT_TRUE(IsNode(node.GetChild(200), 200, 1));
}

TEST(TypeTreeNodeTest, GetChildReturnsNullForMissing)
{
    TypeTreeNode node(100);
    const TypeTreeNode* child = node.GetChild(999);
    ASSERT_EQ(child, nullptr);
}

TEST_F(TypeReferenceTreeTest, StatisticsGroupNodesByChildFanout)
{
    TypeTreeNode* root = _tree.AddRoot(100, RootCategory::Stack);

    TypeTreeNode* oneChild = root->GetOrCreateChild(200);
    oneChild->GetOrCreateChild(201);

    TypeTreeNode* fiveChildren = root->GetOrCreateChild(300);
    for (ClassID classID = 301; classID <= 305; classID++)
    {
        fiveChildren->GetOrCreateChild(classID);
    }

    auto statistics = _tree.GetStatistics();

    ASSERT_EQ(statistics.nodeCount, 9u);
    ASSERT_EQ(statistics.leafCount, 6u);
    ASSERT_EQ(statistics.children1To4, 2u);
    ASSERT_EQ(statistics.children5To8, 1u);
    ASSERT_EQ(statistics.children9To16, 0u);
    ASSERT_EQ(statistics.children17OrMore, 0u);
    ASSERT_EQ(statistics.maxChildren, 5u);
}

// ============================================================================
// TypeRootNode Tests
// ============================================================================

TEST(TypeRootNodeTest, InitialState)
{
    TypeRootNode root(100, RootCategory::Stack);
    ASSERT_TRUE(IsNode(&root.node, 100, 0));
    ASSERT_EQ(root.category, RootCategory::Stack);
}

TEST(TypeRootNodeTest, AddInstanceUpdatesCounts)
{
    TypeRootNode root(100, RootCategory::Stack);
    root.AddInstance();

    ASSERT_TRUE(IsNode(&root.node, 100, 1));
}

TEST(TypeRootNodeTest, SameTypeDifferentCategoriesCreateSeparateNodes)
{
    TypeRootNode rootStack(100, RootCategory::Stack);
    TypeRootNode rootHandle(100, RootCategory::Handle);
    rootStack.AddInstance();
    rootHandle.AddInstance();

    ASSERT_TRUE(IsNode(&rootStack.node, 100, 1));
    ASSERT_TRUE(IsNode(&rootHandle.node, 100, 1));
}

// ============================================================================
// TypeReferenceTree Tests
// ============================================================================

TEST_F(TypeReferenceTreeTest, InitialStateIsEmpty)
{
    ASSERT_TRUE(_tree.IsEmpty());
}

TEST_F(TypeReferenceTreeTest, AddRootMakesNonEmpty)
{
    TypeTreeNode* node = _tree.AddRoot(100, RootCategory::Stack);

    ASSERT_FALSE(_tree.IsEmpty());
    ASSERT_TRUE(IsNode(node, 100, 1));
}

// Adding a second root to a tree that already has (type 100, Stack): the tree merges it with the first root
// only when both the type and the category are the same.
namespace
{
struct AddRootCase
{
    const char* name;
    ClassID secondType;
    RootCategory secondCategory;
    bool mergesWithFirst;
};

void PrintTo(const AddRootCase& param, std::ostream* os)
{
    *os << param.name;
}

class TypeReferenceTreeAddRootTest : public ::testing::TestWithParam<AddRootCase>
{
};
} // namespace

TEST_P(TypeReferenceTreeAddRootTest, MergesOnlySameTypeAndCategory)
{
    const AddRootCase& param = GetParam();
    TypeReferenceTree tree;

    TypeTreeNode* first = tree.AddRoot(100, RootCategory::Stack);
    TypeTreeNode* second = tree.AddRoot(param.secondType, param.secondCategory);

    ASSERT_EQ(first == second, param.mergesWithFirst);
    ASSERT_TRUE(IsNode(first, 100, param.mergesWithFirst ? 2 : 1));
    ASSERT_TRUE(IsNode(second, param.secondType, param.mergesWithFirst ? 2 : 1));
    ASSERT_EQ(tree._roots.size(), param.mergesWithFirst ? 1u : 2u);
}

INSTANTIATE_TEST_SUITE_P(
    AddRoot,
    TypeReferenceTreeAddRootTest,
    ::testing::Values(
        AddRootCase{"SameTypeDifferentCategoriesCreatesSeparateRoots", 100, RootCategory::Handle, false},
        AddRootCase{"SameTypeSameCategoryMerges", 100, RootCategory::Stack, true},
        AddRootCase{"DifferentTypesCreatesSeparateRoots", 200, RootCategory::Handle, false},
        AddRootCase{"DifferentTypesSameCategoryCreatesSeparateRoots", 200, RootCategory::Stack, false}),
    [](const ::testing::TestParamInfo<AddRootCase>& info) { return std::string(info.param.name); });

TEST_F(TypeReferenceTreeTest, ClearRemovesAll)
{
    _tree.AddRoot(100, RootCategory::Stack);
    _tree.AddRoot(200, RootCategory::Handle);

    _tree.Clear();
    ASSERT_TRUE(_tree.IsEmpty());
    ASSERT_TRUE(_tree._roots.empty());
}

TEST_F(TypeReferenceTreeTest, TreeStructurePreservesPath)
{
    // Simulate: TypeA (root) -> TypeB -> TypeA -> TypeC
    TypeTreeNode* rootA = _tree.AddRoot(100, RootCategory::Stack);
    TypeTreeNode* childB = AddChild(rootA, 200);
    TypeTreeNode* childA2 = AddChild(childB, 100); // TypeA again, at a different position in the tree!
    AddChild(childA2, 300);

    ASSERT_EQ(rootA->GetChildCount(), 1u);

    const TypeTreeNode* b = rootA->GetChild(200);
    ASSERT_TRUE(IsNode(b, 200, 1));
    ASSERT_EQ(b->GetChildCount(), 1u);

    const TypeTreeNode* a2 = b->GetChild(100);
    ASSERT_TRUE(IsNode(a2, 100, 1));
    ASSERT_EQ(a2->GetChildCount(), 1u);

    const TypeTreeNode* c = a2->GetChild(300);
    ASSERT_TRUE(IsNode(c, 300, 1));
    ASSERT_FALSE(c->HasChildren());
}

// ============================================================================
// RootInfo Tests
// ============================================================================

TEST(RootInfoTest, Construction)
{
    RootInfo info(0x1000, RootCategory::Stack, 0, 0);
    ASSERT_EQ(info.address, 0x1000u);
    ASSERT_EQ(info.category, RootCategory::Stack);
}

// ============================================================================
// TypeReferenceTreeJsonSerializer Tests
// ============================================================================

TEST_F(TypeReferenceTreeJsonSerializerTest, EmptyTreeReturnsEmptyJson)
{
    auto json = Json();

    // Should have version and empty roots
    ASSERT_THAT(json, HasSubstr("\"v\":1"));
    ASSERT_THAT(json, HasSubstr("\"r\":[]"));
}

TEST_F(TypeReferenceTreeJsonSerializerTest, NullFrameStoreReturnsEmptyObject)
{
    auto json = TypeReferenceTreeJsonSerializer::Serialize(_tree, nullptr);
    ASSERT_EQ(json, "{}");
}

TEST_F(TypeReferenceTreeJsonSerializerTest, SingleRootSerializes)
{
    _tree.AddRoot(Register(100, "System.String"), RootCategory::Stack);

    auto json = Json();

    // Check version
    ASSERT_THAT(json, HasSubstr("\"v\":1"));

    // Check type table contains System.String
    ASSERT_THAT(json, HasSubstr("\"System.String\""));

    // Check root entry exists with category "K" (stacK / locals)
    ASSERT_THAT(json, HasSubstr("\"c\":\"K\""));

    // Check instance count
    ASSERT_THAT(json, HasSubstr("\"ic\":1"));

    // Check the reserved total-size field remains present and zero
    ASSERT_THAT(json, HasSubstr("\"ts\":0"));
}

TEST_F(TypeReferenceTreeJsonSerializerTest, RootWithChildrenSerializes)
{
    ClassID typeA = Register(100, "MyApp.Order");
    ClassID typeB = Register(200, "MyApp.Customer");

    // Root: typeA (Order) -> child: typeB (Customer)
    TypeTreeNode* rootNode = _tree.AddRoot(typeA, RootCategory::StaticVariable);
    AddChild(rootNode, typeB);

    auto json = Json();

    // Check both types are in the type table
    ASSERT_TRUE(ContainsTypeNames(json, {"MyApp.Order", "MyApp.Customer"}));

    // Check that children array exists
    ASSERT_THAT(json, HasSubstr("\"ch\":["));

    // Check root category "S" (Static)
    ASSERT_THAT(json, HasSubstr("\"c\":\"S\""));
}

TEST_F(TypeReferenceTreeJsonSerializerTest, MultipleRootsSerialize)
{
    _tree.AddRoot(Register(100, "TypeA"), RootCategory::Stack);
    _tree.AddRoot(Register(200, "TypeB"), RootCategory::Handle);

    auto json = Json();

    ASSERT_TRUE(ContainsTypeNames(json, {"TypeA", "TypeB"}));

    // Count roots in the JSON
    ASSERT_GE(CountOccurrences(json, "\"c\":"), 2u);
}

TEST_F(TypeReferenceTreeJsonSerializerTest, JsonEscapingWorks)
{
    // Quotes, backslash, and control chars exercise AppendEscapedJson's slow path.
    _tree.AddRoot(Register(100, "Name\"With\\Quotes\b\f\n\r\t\x01"), RootCategory::Stack);

    auto json = Json();
    ASSERT_THAT(json, HasSubstr("Name\\\"With\\\\Quotes\\b\\f\\n\\r\\t\\u0001"));
    ASSERT_TRUE(IsBalanced(json));
}

TEST_F(TypeReferenceTreeJsonSerializerTest, StaticFieldNameSerializes)
{
    ClassID typeA = Register(100, "System.Collections.Generic.List`1");
    auto fieldName = shared::ToWSTRING("field\"name");
    _tree.AddRoot(typeA, RootCategory::StaticVariable, fieldName.c_str());

    auto json = Json();
    ASSERT_THAT(json, HasSubstr("\"fn\":\"field\\\"name\""));
    ASSERT_TRUE(IsBalanced(json));

    _tree.Clear();
    _tree.AddRoot(typeA, RootCategory::StaticVariable);
    ASSERT_EQ(CountOccurrences(Json(), "\"fn\":"), 0u);
}

TEST_F(TypeReferenceTreeJsonSerializerTest, AllRootCategoriesProduceValidCodes)
{
    AddOneRootPerCategory();

    auto json = Json();

    for (const auto& [category, code] : AllCategories)
    {
        ASSERT_THAT(json, HasSubstr(std::string("\"c\":\"") + code + "\"")) << "Category code " << code << " not found";
    }
}

TEST_F(TypeReferenceTreeJsonSerializerTest, DeepHierarchySerializes)
{
    // Build tree: Root -> Level0 -> Level1 -> Level2
    TypeTreeNode* rootNode = _tree.AddRoot(Register(100, "Root"), RootCategory::Stack);
    TypeTreeNode* l0 = AddChild(rootNode, Register(200, "Level0"));
    TypeTreeNode* l1 = AddChild(l0, Register(300, "Level1"));
    AddChild(l1, Register(400, "Level2"));

    auto json = Json();

    // Verify all types are present
    ASSERT_TRUE(ContainsTypeNames(json, {"Root", "Level0", "Level1", "Level2"}));

    // Verify nested "ch" arrays exist
    ASSERT_GE(CountOccurrences(json, "\"ch\":["), 3u); // Root->L0, L0->L1, L1->L2
}

TEST_F(TypeReferenceTreeJsonSerializerTest, ParentAndChildProduceBalancedJson)
{
    TypeTreeNode* rootNode = _tree.AddRoot(Register(100, "TypeA"), RootCategory::Stack);
    AddChild(rootNode, Register(200, "TypeB"));

    auto json = Json();

    // Verify the JSON starts with { and ends with }
    ASSERT_FALSE(json.empty());
    ASSERT_EQ(json.front(), '{');
    ASSERT_EQ(json.back(), '}');

    ASSERT_TRUE(IsBalanced(json));
}

// Verify that the tree correctly represents A -> B -> A -> C
// (the key scenario that motivated the tree refactoring)
TEST_F(TypeReferenceTreeJsonSerializerTest, SameTypeAtDifferentPositions)
{
    ClassID typeA = Register(100, "TypeA");
    ClassID typeB = Register(200, "TypeB");
    ClassID typeC = Register(300, "TypeC");

    // Build tree: TypeA (root) -> TypeB -> TypeA -> TypeC
    TypeTreeNode* rootA = _tree.AddRoot(typeA, RootCategory::Stack);
    TypeTreeNode* childB = AddChild(rootA, typeB);
    TypeTreeNode* childA2 = AddChild(childB, typeA);
    AddChild(childA2, typeC);

    auto json = Json();

    // All three types must be present
    ASSERT_TRUE(ContainsTypeNames(json, {"TypeA", "TypeB", "TypeC"}));

    // The chain should produce nested "ch" arrays at 3 levels:
    // root A -> ch[B -> ch[A -> ch[C]]]
    ASSERT_GE(CountOccurrences(json, "\"ch\":["), 3u) << "Expected at least 3 nested ch arrays in: " << json;

    ASSERT_TRUE(IsBalanced(json));
}

// A type-level cycle (A -> A -> B) is bounded by the tree's finite structure: the tree is built with
// instance-level cycle detection, so serializing it must terminate.
TEST_F(TypeReferenceTreeJsonSerializerTest, SelfTypeEdgeSerializesAndTerminates)
{
    ClassID typeA = Register(100, "SelfRef");
    ClassID typeB = Register(200, "TypeB");

    // Build a tree: A (root) -> A -> B (simulates A1 -> A2 -> B,
    // where A2 was stopped by VisitedAddressBitmap before cycling back)
    TypeTreeNode* rootA = _tree.AddRoot(typeA, RootCategory::Handle);
    TypeTreeNode* childA = AddChild(rootA, typeA);
    AddChild(childA, typeB);

    auto json = Json();

    ASSERT_FALSE(json.empty());
    ASSERT_TRUE(ContainsTypeNames(json, {"SelfRef", "TypeB"}));
    ASSERT_TRUE(IsBalanced(json));
}

// ============================================================================
// Edge Case: TypeReferenceTree — Merged roots share and merge children
// ============================================================================

// When two root instances of TypeA are added and both have TypeB children,
// the tree merges them: one TypeB child node under root TypeA with combined counts.
TEST_F(TypeReferenceTreeTest, MergedRootsShareChildren)
{
    // First root instance of TypeA
    TypeTreeNode* rootA1 = _tree.AddRoot(100, RootCategory::Stack);
    TypeTreeNode* childB1 = AddChild(rootA1, 200);

    // Second root instance of TypeA (merges into same root node)
    TypeTreeNode* rootA2 = _tree.AddRoot(100, RootCategory::Stack);
    ASSERT_EQ(rootA1, rootA2); // Same root node pointer

    // Adding TypeB child again returns the existing child
    TypeTreeNode* childB2 = AddChild(rootA2, 200);
    ASSERT_EQ(childB1, childB2); // Same child node

    // Verify merged counts
    ASSERT_TRUE(IsNode(rootA1, 100, 2));
    ASSERT_TRUE(IsNode(childB1, 200, 2));
    ASSERT_EQ(rootA1->GetChildCount(), 1u);
}

// When two root instances of TypeA each add different child types,
// the root should have both child types.
TEST_F(TypeReferenceTreeTest, MergedRootsHaveDifferentChildren)
{
    TypeTreeNode* rootA1 = _tree.AddRoot(100, RootCategory::Stack);
    AddChild(rootA1, 200);

    TypeTreeNode* rootA2 = _tree.AddRoot(100, RootCategory::Stack);
    AddChild(rootA2, 300);

    ASSERT_EQ(rootA1->GetChildCount(), 2u);
    ASSERT_NE(rootA1->GetChild(200), nullptr);
    ASSERT_NE(rootA1->GetChild(300), nullptr);
}

// ============================================================================
// Edge Case: TypeReferenceTree — Diamond pattern
// ============================================================================

// Root -> TypeB and Root -> TypeC, both TypeB and TypeC -> TypeD.
// TypeD should appear as a separate child node under both TypeB and TypeC.
TEST_F(TypeReferenceTreeTest, DiamondPattern)
{
    TypeTreeNode* root = _tree.AddRoot(100, RootCategory::Stack);

    TypeTreeNode* childB = AddChild(root, 200);
    TypeTreeNode* childC = AddChild(root, 300);

    // Both B and C have a TypeD child
    TypeTreeNode* dUnderB = AddChild(childB, 400);
    TypeTreeNode* dUnderC = AddChild(childC, 400);

    // TypeD appears as SEPARATE nodes under B and C
    ASSERT_NE(dUnderB, dUnderC);
    ASSERT_TRUE(IsNode(dUnderB, 400, 1));
    ASSERT_TRUE(IsNode(dUnderC, 400, 1));
}

// ============================================================================
// Edge Case: TypeReferenceTree — Shared object visited from multiple parents
// ============================================================================

// Simulates what the traverser produces for the SharedReferences scenario:
// Root -> List<SharedHolder> -> SharedHolder[] -> SharedHolder -> SharedPayload
// Root -> List<SharedPayload> -> SharedPayload[] -> SharedPayload  (first visit)
//
// Because SharedPayload is visited first via _sharedPayloads, it's already in the
// visited bitmap when reached via SharedHolder. The traverser still records the
// type-level edge SharedHolder -> SharedPayload using the object's MethodTable ClassID.
TEST_F(TypeReferenceTreeTest, SharedObjectEdgeRecordedFromMultipleParents)
{
    ClassID typeRoot = 1;
    ClassID typeListPayload = 2;
    ClassID typePayloadArray = 3;
    ClassID typePayload = 4;
    ClassID typeListHolder = 5;
    ClassID typeHolderArray = 6;
    ClassID typeHolder = 7;

    TypeTreeNode* root = _tree.AddRoot(typeRoot, RootCategory::Stack);

    // Path 1 (visited first): Root -> List<Payload> -> Payload[] -> Payload
    TypeTreeNode* listPayload = AddChild(root, typeListPayload);
    TypeTreeNode* payloadArr = AddChild(listPayload, typePayloadArray);
    TypeTreeNode* payloadUnderArr = AddChild(payloadArr, typePayload);

    // Path 2: Root -> List<Holder> -> Holder[] -> Holder -> Payload (revisit)
    TypeTreeNode* listHolder = AddChild(root, typeListHolder);
    TypeTreeNode* holderArr = AddChild(listHolder, typeHolderArray);
    TypeTreeNode* holder = AddChild(holderArr, typeHolder);

    // The traverser records the type edge even though the Payload object was
    // already visited. Simulate that by adding a Payload child under Holder.
    TypeTreeNode* payloadUnderHolder = AddChild(holder, typePayload);

    // Payload appears as a SEPARATE tree node under both parents, each with the correct type and count
    ASSERT_NE(payloadUnderArr, payloadUnderHolder);
    ASSERT_TRUE(IsNode(payloadUnderArr, typePayload, 1));
    ASSERT_TRUE(IsNode(payloadUnderHolder, typePayload, 1));

    // Holder has Payload as a child
    ASSERT_TRUE(IsNode(holder->GetChild(typePayload), typePayload, 1));
}

// ============================================================================
// Edge Case: TypeReferenceTree — Self-referencing type chain (linked list)
// ============================================================================

// A linked list: A1 -> A2 -> A3 -> null
// At the type level: TypeA -> TypeA -> TypeA (each level is a distinct node)
TEST_F(TypeReferenceTreeTest, SelfReferencingTypeChain)
{
    TypeTreeNode* rootA = _tree.AddRoot(100, RootCategory::Stack);
    TypeTreeNode* a2 = AddChild(rootA, 100);
    TypeTreeNode* a3 = AddChild(a2, 100);

    // All three are distinct nodes despite having the same typeID
    ASSERT_NE(rootA, a2);
    ASSERT_NE(a2, a3);
    ASSERT_NE(rootA, a3);

    // Each has the correct structure
    ASSERT_EQ(rootA->GetChildCount(), 1u);
    ASSERT_EQ(a2->GetChildCount(), 1u);
    ASSERT_FALSE(a3->HasChildren());

    ASSERT_EQ(rootA->typeID, 100u);
    ASSERT_EQ(a2->typeID, 100u);
    ASSERT_EQ(a3->typeID, 100u);
}

// ============================================================================
// Edge Case: TypeReferenceTree — Deep chain at MaxTreeDepth levels
// ============================================================================

TEST_F(TypeReferenceTreeTest, DeepChainBeyondMaxTreeDepth)
{
    // The tree structure itself has no depth limit (only the traverser does).
    // Verify we can build a chain deeper than MaxTreeDepth.
    TypeTreeNode* current = _tree.AddRoot(1, RootCategory::Stack);

    for (uint32_t depth = 1; depth <= MaxTreeDepth + 10; depth++)
    {
        current = AddChild(current, static_cast<ClassID>(depth + 1));
    }

    // The tree should be fully built (no limit in the tree structure)
    ASSERT_FALSE(current->HasChildren());
    ASSERT_EQ(current->instanceCount, 1u);
}

// ============================================================================
// Edge Case: TypeReferenceTree — Wide tree with many children
// ============================================================================

TEST_F(TypeReferenceTreeTest, WideTreeWithManyChildren)
{
    TypeTreeNode* root = _tree.AddRoot(1, RootCategory::Stack);

    const int childCount = 50;
    for (int i = 0; i < childCount; i++)
    {
        AddChild(root, static_cast<ClassID>(100 + i));
    }

    ASSERT_EQ(root->GetChildCount(), static_cast<size_t>(childCount));

    for (int i = 0; i < childCount; i++)
    {
        ASSERT_TRUE(IsNode(root->GetChild(static_cast<ClassID>(100 + i)), static_cast<ClassID>(100 + i), 1));
    }
}

// ============================================================================
// Edge Case: Serializer — Leaf root omits children array
// ============================================================================

TEST_F(TypeReferenceTreeJsonSerializerTest, LeafRootOmitsChildrenArray)
{
    _tree.AddRoot(Register(100, "LeafType"), RootCategory::Stack);

    auto json = Json();

    ASSERT_THAT(json, HasSubstr("\"LeafType\""));
    ASSERT_THAT(json, HasSubstr("\"ic\":1"));

    // No "ch" key should be present since there are no children
    ASSERT_THAT(json, ::testing::Not(HasSubstr("\"ch\""))) << "Leaf root should not have children array";
}

// ============================================================================
// Edge Case: Serializer — Unresolvable type name
// ============================================================================

TEST_F(TypeReferenceTreeJsonSerializerTest, UnresolvableTypeIsNamedQuestionMark)
{
    BuildKnownRootWithUnresolvableChild();

    auto json = Json();

    // The unresolvable type is not skipped: it takes a type table slot like any other,
    // named "?". Asserting the whole table also catches a missing separator, which a
    // brace-balance check would not.
    ASSERT_THAT(json, HasSubstr("\"tt\":[\"KnownType\",\"?\"]"));

    // ...and the child node points at that slot rather than at the known type.
    ASSERT_THAT(json, HasSubstr("\"ch\":[{\"t\":1,"));
}

// ============================================================================
// Serializer — a node's type index is the position of its name in the type table
// ============================================================================

// A linear chain keeps the registration order deterministic (the children maps are
// unordered), so the DFS registration order can be asserted exactly. Nothing else
// checks that a "t" index and the type table agree: swapping them would still produce
// structurally valid output.
TEST_F(TypeReferenceTreeJsonSerializerTest, NodeTypeIndexMatchesTypeTablePosition)
{
    BuildRootMiddleLeafChain();

    ASSERT_EQ(
        Json(),
        "{\"v\":1,\"tt\":[\"MyApp.Root\",\"MyApp.Middle\",\"MyApp.Leaf\"],"
        "\"r\":[{\"t\":0,\"c\":\"K\",\"ic\":1,\"ts\":0,"
        "\"ch\":[{\"t\":1,\"ic\":1,"
        "\"ch\":[{\"t\":2,\"ic\":1}]}]}]}");
}

// ============================================================================
// Edge Case: Serializer — Wide tree with many children types
// ============================================================================

TEST_F(TypeReferenceTreeJsonSerializerTest, WideTreeWithManyChildrenSerializes)
{
    TypeTreeNode* root = _tree.AddRoot(Register(1, "Root"), RootCategory::Handle);

    const int childCount = 20;
    std::vector<std::string> childNames;
    for (int i = 0; i < childCount; i++)
    {
        childNames.push_back("Child" + std::to_string(i));
        AddChild(root, Register(100 + i, childNames.back()));
    }

    auto json = Json();

    // Verify all child types are present, and that there is a "ch" array with entries
    ASSERT_TRUE(ContainsTypeNames(json, childNames));
    ASSERT_THAT(json, HasSubstr("\"ch\":["));
    ASSERT_TRUE(IsBalanced(json));
}

// ============================================================================
// Edge Case: Serializer — Diamond pattern serializes correctly
// ============================================================================

TEST_F(TypeReferenceTreeJsonSerializerTest, DiamondPatternSerializes)
{
    ClassID typeRoot = Register(1, "Root");
    ClassID typeB = Register(2, "TypeB");
    ClassID typeC = Register(3, "TypeC");
    ClassID typeD = Register(4, "TypeD");

    TypeTreeNode* root = _tree.AddRoot(typeRoot, RootCategory::Stack);
    TypeTreeNode* b = AddChild(root, typeB);
    TypeTreeNode* c = AddChild(root, typeC);

    // D under B, and D under C (separate node, same type)
    AddChild(b, typeD);
    AddChild(c, typeD);

    auto json = Json();

    // All types present
    ASSERT_TRUE(ContainsTypeNames(json, {"Root", "TypeB", "TypeC", "TypeD"}));

    // The type table has TypeD once, but it is referenced by two nodes.
    // Verify 3 "ch" arrays: Root->children, B->children, C->children
    ASSERT_EQ(CountOccurrences(json, "\"ch\":["), 3u) << "Expected 3 ch arrays (Root, B, C). JSON: " << json;

    ASSERT_TRUE(IsBalanced(json));
}

// ============================================================================
// Edge Case: Serializer — Large instance counts serialize correctly
// ============================================================================

TEST_F(TypeReferenceTreeJsonSerializerTest, LargeInstanceCountsSerialize)
{
    ClassID typeA = Register(100, "HeavyType");

    // Add many instances to simulate large counts
    for (uint64_t i = 0; i < 1000; i++)
    {
        _tree.AddRoot(typeA, RootCategory::Stack);
    }

    auto json = Json();

    // Verify the large instance count and reserved total-size field
    ASSERT_THAT(json, HasSubstr("\"ic\":1000"));
    ASSERT_THAT(json, HasSubstr("\"ts\":0"));
}

// ============================================================================
// Edge Case: Serializer — Same type with multiple categories emits separate roots
// ============================================================================

TEST_F(TypeReferenceTreeJsonSerializerTest, SameTypeWithMultipleCategoriesEmitsSeparateRoots)
{
    ClassID typeA = Register(100, "MultiCatType");

    _tree.AddRoot(typeA, RootCategory::Handle);
    _tree.AddRoot(typeA, RootCategory::Stack);

    auto json = Json();
    ASSERT_THAT(json, HasSubstr("\"c\":\"H\""));
    ASSERT_THAT(json, HasSubstr("\"c\":\"K\""));
    ASSERT_EQ(CountOccurrences(json, "\"c\":"), 2u);
    ASSERT_THAT(json, HasSubstr("\"tt\":[\"MultiCatType\"]"));
}

// ============================================================================
// Edge Case: Serializer — Zero instance count is omitted from child nodes
// ============================================================================

TEST_F(TypeReferenceTreeJsonSerializerTest, ZeroInstanceCountOmittedFromJson)
{
    TypeTreeNode* root = _tree.AddRoot(Register(100, "ParentType"), RootCategory::Stack);

    // Create a child but never call AddInstance (ic=0, ts=0)
    root->GetOrCreateChild(Register(200, "EmptyChild"));

    auto json = Json();

    // The child node should exist but without "ic" or "ts" keys
    // (the serializer only emits these if > 0)
    ASSERT_TRUE(ContainsTypeNames(json, {"EmptyChild"}));

    // The child should be: {"t":INDEX} (no ic, no ts, no ch); here it is the second type of the table.
    ASSERT_THAT(json, HasSubstr("\"ch\":[{\"t\":1}]"));
    ASSERT_TRUE(IsBalanced(json));
}

// ============================================================================
// Edge Case: Serializer — Self-referencing chain serializes without recursion
// ============================================================================

TEST_F(TypeReferenceTreeJsonSerializerTest, SelfReferencingChainSerializes)
{
    ClassID typeNode = Register(100, "LinkedNode");

    // Simulate a linked list: Node1 -> Node2 -> Node3
    // At the type level: LinkedNode (root) -> LinkedNode -> LinkedNode
    TypeTreeNode* root = _tree.AddRoot(typeNode, RootCategory::Stack);
    TypeTreeNode* level2 = AddChild(root, typeNode);
    AddChild(level2, typeNode);

    auto json = Json();

    ASSERT_TRUE(ContainsTypeNames(json, {"LinkedNode"}));

    // Should have 2 nested "ch" arrays (root->level2, level2->level3)
    ASSERT_EQ(CountOccurrences(json, "\"ch\":["), 2u) << "Expected 2 nested ch arrays. JSON: " << json;

    // Verify no infinite recursion and balanced JSON
    ASSERT_TRUE(IsBalanced(json));
}

// ============================================================================
// Edge Case: Serializer — Merged children from multiple root traversals
// ============================================================================

TEST_F(TypeReferenceTreeJsonSerializerTest, MergedChildrenCountsSerialize)
{
    ClassID typeRoot = Register(100, "RootType");
    ClassID typeChild = Register(200, "ChildType");

    // First root traversal: Root -> Child (count=1)
    TypeTreeNode* root1 = _tree.AddRoot(typeRoot, RootCategory::Stack);
    TypeTreeNode* child1 = AddChild(root1, typeChild);

    // Second root traversal of same type: Root -> Child (count=1)
    TypeTreeNode* root2 = _tree.AddRoot(typeRoot, RootCategory::Stack);
    TypeTreeNode* child2 = AddChild(root2, typeChild);

    // child1 and child2 are the same node (merged)
    ASSERT_EQ(child1, child2);

    auto json = Json();

    // Root and child each serialize ic=2; the root's reserved ts field remains zero.
    ASSERT_THAT(json, HasSubstr("\"ic\":2"));
    ASSERT_TRUE(IsBalanced(json));
}

// ============================================================================
// Edge Case: Serializer — Only unresolvable types produces minimal JSON
// ============================================================================

TEST_F(TypeReferenceTreeJsonSerializerTest, AllUnresolvableTypesStillProduceRoots)
{
    // No types registered in the frame store
    _tree.AddRoot(100, RootCategory::Stack);
    _tree.AddRoot(200, RootCategory::Handle);

    auto json = Json();

    ASSERT_THAT(json, HasSubstr("\"v\":1"));

    // Roots whose type name cannot be resolved are NOT dropped: each type still gets its
    // own table slot, named "?", and both roots are emitted. Only the names are lost.
    ASSERT_THAT(json, HasSubstr("\"tt\":[\"?\",\"?\"]"));
    ASSERT_THAT(json, HasSubstr("\"c\":\"K\""));
    ASSERT_THAT(json, HasSubstr("\"c\":\"H\""));
    ASSERT_THAT(json, ::testing::Not(HasSubstr("\"r\":[]")));
}

// ============================================================================
// TypeReferenceTreeBinarySerializer Tests
// ============================================================================

TEST_F(TypeReferenceTreeBinarySerializerTest, NullFrameStoreReturnsEmpty)
{
    auto bin = TypeReferenceTreeBinarySerializer::Serialize(_tree, nullptr);
    ASSERT_TRUE(bin.empty());
}

TEST_F(TypeReferenceTreeBinarySerializerTest, EmptyTreeHasMagicAndZeroCounts)
{
    BinReader reader(Binary());

    ASSERT_EQ(reader.ReadHeader(), (BinHeader{.typeCount = 0, .rootCount = 0}));
    ASSERT_TRUE(reader.AtEnd());
}

TEST_F(TypeReferenceTreeBinarySerializerTest, SingleRootRoundTrip)
{
    _tree.AddRoot(Register(100, "System.String"), RootCategory::Stack);

    BinReader reader(Binary());

    ASSERT_EQ(reader.ReadHeader(), (BinHeader{.typeCount = 1, .rootCount = 1}));
    ASSERT_EQ(reader.ReadStrings(1), (std::vector<std::string>{"System.String"}));
    ASSERT_EQ(reader.ReadRoot(), (BinRoot{.typeIndex = 0, .category = RootCategory::Stack}));
    ASSERT_TRUE(reader.AtEnd());
}

TEST_F(TypeReferenceTreeBinarySerializerTest, RootWithChildrenRoundTrip)
{
    ClassID typeA = Register(100, "MyApp.Order");
    ClassID typeB = Register(200, "MyApp.Customer");

    TypeTreeNode* rootNode = _tree.AddRoot(typeA, RootCategory::StaticVariable);
    AddChild(rootNode, typeB);

    BinReader reader(Binary());

    ASSERT_EQ(reader.ReadHeader(), (BinHeader{.typeCount = 2, .rootCount = 1}));
    ASSERT_EQ(reader.ReadStrings(2), (std::vector<std::string>{"MyApp.Order", "MyApp.Customer"}));

    // Root, then its child (inline DFS)
    ASSERT_EQ(
        reader.ReadRoot(),
        (BinRoot{.typeIndex = 0, .category = RootCategory::StaticVariable, .childCount = 1}));
    ASSERT_EQ(reader.ReadNode(), (BinNode{.typeIndex = 1}));
    ASSERT_TRUE(reader.AtEnd());
}

TEST_F(TypeReferenceTreeBinarySerializerTest, UnresolvableTypeIsNamedQuestionMark)
{
    BuildKnownRootWithUnresolvableChild();

    BinReader reader(Binary());

    // type_count: the unresolvable type still gets a slot
    ASSERT_EQ(reader.ReadHeader(), (BinHeader{.typeCount = 2, .rootCount = 1}));
    ASSERT_EQ(reader.ReadStrings(2), (std::vector<std::string>{"KnownType", "?"}));

    ASSERT_EQ(reader.ReadRoot(), (BinRoot{.typeIndex = 0, .category = RootCategory::Stack, .childCount = 1}));
    ASSERT_EQ(reader.ReadNode(), (BinNode{.typeIndex = 1})); // the child's type_index -> "?"
    ASSERT_TRUE(reader.AtEnd());
}

// Binary counterpart of NodeTypeIndexMatchesTypeTablePosition: a node's type index must
// resolve to that node's own name in the string table.
TEST_F(TypeReferenceTreeBinarySerializerTest, NodeTypeIndexMatchesStringTablePosition)
{
    BuildRootMiddleLeafChain();

    BinReader reader(Binary());

    ASSERT_EQ(reader.ReadHeader(), (BinHeader{.typeCount = 3, .rootCount = 1}));
    auto stringTable = reader.ReadStrings(3);
    ASSERT_EQ(stringTable, (std::vector<std::string>{"MyApp.Root", "MyApp.Middle", "MyApp.Leaf"}));

    auto root = reader.ReadRoot();
    ASSERT_EQ(root.category, RootCategory::Stack);
    ASSERT_EQ(root.childCount, 1u);
    ASSERT_EQ(stringTable.at(root.typeIndex), "MyApp.Root");

    auto middle = reader.ReadNode();
    ASSERT_EQ(middle.childCount, 1u);
    ASSERT_EQ(stringTable.at(middle.typeIndex), "MyApp.Middle");

    auto leaf = reader.ReadNode();
    ASSERT_EQ(leaf.childCount, 0u);
    ASSERT_EQ(stringTable.at(leaf.typeIndex), "MyApp.Leaf");

    ASSERT_TRUE(reader.AtEnd());
}

// Same ClassID at multiple tree positions must reuse one string-table slot (RegisterType inserted==false).
TEST_F(TypeReferenceTreeBinarySerializerTest, SameTypeAtDifferentPositionsReusesStringTableSlot)
{
    ClassID typeA = Register(100, "TypeA");
    ClassID typeB = Register(200, "TypeB");
    ClassID typeC = Register(300, "TypeC");

    TypeTreeNode* rootA = _tree.AddRoot(typeA, RootCategory::Stack);
    TypeTreeNode* childB = AddChild(rootA, typeB);
    TypeTreeNode* childA2 = AddChild(childB, typeA);
    AddChild(childA2, typeC);

    BinReader reader(Binary());

    ASSERT_EQ(reader.ReadHeader(), (BinHeader{.typeCount = 3, .rootCount = 1}));
    auto stringTable = reader.ReadStrings(3);
    ASSERT_EQ(stringTable, (std::vector<std::string>{"TypeA", "TypeB", "TypeC"}));

    auto root = reader.ReadRoot();
    ASSERT_EQ(root.childCount, 1u);
    ASSERT_EQ(stringTable.at(root.typeIndex), "TypeA");

    auto middle = reader.ReadNode();
    ASSERT_EQ(middle.childCount, 1u);
    ASSERT_EQ(stringTable.at(middle.typeIndex), "TypeB");

    auto nestedA = reader.ReadNode();
    ASSERT_EQ(nestedA.childCount, 1u);
    ASSERT_EQ(stringTable.at(nestedA.typeIndex), "TypeA");
    ASSERT_EQ(nestedA.typeIndex, root.typeIndex);

    auto leaf = reader.ReadNode();
    ASSERT_EQ(leaf.childCount, 0u);
    ASSERT_EQ(stringTable.at(leaf.typeIndex), "TypeC");

    ASSERT_TRUE(reader.AtEnd());
}

TEST_F(TypeReferenceTreeBinarySerializerTest, AllRootCategoriesRoundTrip)
{
    AddOneRootPerCategory();

    BinReader reader(Binary());

    auto header = reader.ReadHeader();
    ASSERT_EQ(header, (BinHeader{.typeCount = RootCategoryCount, .rootCount = RootCategoryCount}));
    reader.ReadStrings(header.typeCount);

    std::set<uint8_t> seenCategories;
    for (size_t i = 0; i < header.rootCount; i++)
    {
        seenCategories.insert(static_cast<uint8_t>(reader.ReadRoot().category));
    }

    for (uint8_t i = 0; i < static_cast<uint8_t>(RootCategoryCount); i++)
    {
        ASSERT_TRUE(seenCategories.count(i) > 0) << "Missing category ordinal " << static_cast<int>(i);
    }
}

TEST_F(TypeReferenceTreeBinarySerializerTest, DeepHierarchyRoundTrip)
{
    const int depth = 5;
    TypeTreeNode* current = _tree.AddRoot(Register(100, "Level0"), RootCategory::Stack);
    for (int i = 1; i <= depth; i++)
    {
        current = AddChild(current, Register(100 + i, "Level" + std::to_string(i)));
    }

    BinReader reader(Binary());

    auto header = reader.ReadHeader();
    ASSERT_EQ(header, (BinHeader{.typeCount = static_cast<uint64_t>(depth + 1), .rootCount = 1}));
    reader.ReadStrings(header.typeCount);

    // Root node
    ASSERT_EQ(reader.ReadRoot().childCount, 1u);

    for (int i = 1; i <= depth; i++)
    {
        ASSERT_EQ(reader.ReadNode().childCount, (i < depth) ? 1u : 0u) << "Unexpected child count at level " << i;
    }

    ASSERT_TRUE(reader.AtEnd());
}

TEST_F(TypeReferenceTreeBinarySerializerTest, LargeInstanceCountEncodesCorrectly)
{
    ClassID typeA = Register(100, "HeavyType");

    for (uint64_t i = 0; i < 1000; i++)
        _tree.AddRoot(typeA, RootCategory::Stack);

    BinReader reader(Binary());
    ASSERT_EQ(reader.ReadHeader(), (BinHeader{.typeCount = 1, .rootCount = 1}));
    reader.ReadStrings(1);

    auto root = reader.ReadRoot();
    ASSERT_EQ(root.instanceCount, 1000u);
    ASSERT_EQ(root.totalSize, 0u);
}

TEST_F(TypeReferenceTreeBinarySerializerTest, BinarySmallerThanJson)
{
    for (int i = 0; i < 50; i++)
    {
        ClassID typeId = Register(100 + i, "Namespace.Type" + std::to_string(i));
        TypeTreeNode* root = _tree.AddRoot(typeId, RootCategory::Stack);

        for (int j = 0; j < 3; j++)
        {
            AddChild(root, Register(1000 + i * 10 + j, "Child" + std::to_string(i) + "_" + std::to_string(j)));
        }
    }

    auto json = Json();
    auto bin = Binary();

    ASSERT_GT(json.size(), bin.size())
        << "Binary (" << bin.size() << " bytes) should be smaller than JSON (" << json.size() << " bytes)";
}

TEST_F(TypeReferenceTreeBinarySerializerTest, StaticFieldNameRoundTrip)
{
    ClassID typeA = Register(100, "System.Collections.Generic.List`1");
    auto fieldName = shared::ToWSTRING("_staticOrders");
    _tree.AddRoot(typeA, RootCategory::StaticVariable, fieldName.c_str());

    BinReader reader(Binary());
    ASSERT_EQ(reader.ReadHeader(), (BinHeader{.typeCount = 1, .rootCount = 1}));
    reader.ReadStrings(1);

    ASSERT_EQ(reader.ReadRoot().fieldName, "_staticOrders");
}

TEST_F(TypeReferenceTreeBinarySerializerTest, BothFormatsKeepFirstNamedStaticAndCountAllRoots)
{
    const auto type = Register(100, "App.Cache");
    _tree.AddRoot(type, RootCategory::StaticVariable);
    _tree.AddRoot(type, RootCategory::StaticVariable, shared::ToWSTRING("_first").c_str());
    _tree.AddRoot(type, RootCategory::StaticVariable, shared::ToWSTRING("_second").c_str());

    EXPECT_EQ(Json(), R"({"v":1,"tt":["App.Cache"],"r":[{"t":0,"c":"S","ic":3,"ts":0,"fn":"_first"}]})");
    BinReader reader(Binary());
    ASSERT_EQ(reader.ReadHeader(), (BinHeader{.typeCount = 1, .rootCount = 1}));
    reader.ReadStrings(1);
    auto root = reader.ReadRoot();
    EXPECT_EQ(root.instanceCount, 3u);
    EXPECT_EQ(root.fieldName, "_first");
}

// The type names must stay namespace qualified so they can be matched against the
// ones emitted in histogram.json for the same snapshot.
TEST_F(TypeReferenceTreeBinarySerializerTest, TypeNamesAreNamespaceQualified)
{
    BuildQualifiedNamesTree();

    BinReader reader(Binary());

    ASSERT_EQ(reader.ReadHeader(), (BinHeader{.typeCount = 2, .rootCount = 1}));
    ASSERT_EQ(reader.ReadStrings(2), (std::vector<std::string>{QualifiedDictionaryName, QualifiedCustomerName}));
}

TEST_F(TypeReferenceTreeJsonSerializerTest, TypeNamesAreNamespaceQualified)
{
    BuildQualifiedNamesTree();

    ASSERT_THAT(
        Json(),
        HasSubstr(std::string("\"tt\":[\"") + QualifiedDictionaryName + "\",\"" + QualifiedCustomerName + "\"]"));
}
