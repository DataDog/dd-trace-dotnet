// Unless explicitly stated otherwise all files in this repository are licensed under the Apache 2 License.
// This product includes software developed at Datadog (https://www.datadoghq.com/). Copyright 2022 Datadog, Inc.

#include "gtest/gtest.h"
#include "gmock/gmock.h"

#include "CorProfilerArray.h"

#include <algorithm>
#include <vector>

using namespace testing;

namespace {

constexpr ULONG32 Capacity = 4;
using TestArray = CorProfilerArray<int, Capacity>;

std::vector<int> MakeItems(ULONG32 count)
{
    std::vector<int> values(count);
    for (ULONG32 i = 0; i < count; ++i)
    {
        values[i] = static_cast<int>(100 + i);
    }
    return values;
}

std::vector<int> ToVector(const TestArray::Result& result)
{
    return std::vector<int>(result.items.begin(), result.items.end());
}

// Mimics an ICorProfilerInfo "get array" method: *pcItems is always the number of items the
// runtime has, and the buffer receives at most `cItems` items.
// `insufficientBufferHr` selects how a too small buffer is reported:
// ERROR_INSUFFICIENT_BUFFER (and nothing written) or success with a larger count.
struct FakeRuntime
{
    std::vector<int> items;
    bool insufficientBufferHr = true;
    std::vector<ULONG32> requestedCapacities;

    HRESULT operator()(ULONG32 cItems, ULONG32* pcItems, int* buffer)
    {
        requestedCapacities.push_back(cItems);
        *pcItems = static_cast<ULONG32>(items.size());
        if (cItems < items.size() && insufficientBufferHr)
        {
            return InsufficientBufferHr;
        }

        const auto count = (std::min)(static_cast<size_t>(cItems), items.size());
        std::copy_n(items.begin(), count, buffer);
        return S_OK;
    }
};

} // namespace

TEST(CorProfilerArrayTest, FitsInInlineBuffer_SingleCall)
{
    FakeRuntime runtime{MakeItems(3)};
    TestArray array;

    auto result = array.Query(runtime);

    EXPECT_EQ(S_OK, result.hr);
    EXPECT_TRUE(result.Succeeded());
    EXPECT_THAT(ToVector(result), ElementsAre(100, 101, 102));
    EXPECT_THAT(runtime.requestedCapacities, ElementsAre(Capacity));
}

TEST(CorProfilerArrayTest, ExactlyInlineCapacity_SingleCall)
{
    FakeRuntime runtime{MakeItems(Capacity)};
    TestArray array;

    auto result = array.Query(runtime);

    EXPECT_EQ(S_OK, result.hr);
    EXPECT_EQ(MakeItems(Capacity), ToVector(result));
    EXPECT_THAT(runtime.requestedCapacities, ElementsAre(Capacity));
}

TEST(CorProfilerArrayTest, NoItems_IsEmpty)
{
    FakeRuntime runtime{{}};
    TestArray array;

    auto result = array.Query(runtime);

    EXPECT_EQ(S_OK, result.hr);
    EXPECT_TRUE(result.empty());
    EXPECT_TRUE(result.items.empty());
    EXPECT_THAT(runtime.requestedCapacities, ElementsAre(Capacity));
}

TEST(CorProfilerArrayTest, InsufficientBuffer_RetriesWithReportedSize)
{
    FakeRuntime runtime{MakeItems(10), /*insufficientBufferHr*/ true};
    TestArray array;

    auto result = array.Query(runtime);

    EXPECT_EQ(S_OK, result.hr);
    EXPECT_EQ(MakeItems(10), ToVector(result));
    EXPECT_THAT(runtime.requestedCapacities, ElementsAre(Capacity, 10u));
}

TEST(CorProfilerArrayTest, SuccessWithLargerCount_RetriesWithReportedSize)
{
    FakeRuntime runtime{MakeItems(10), /*insufficientBufferHr*/ false};
    TestArray array;

    auto result = array.Query(runtime);

    EXPECT_EQ(S_OK, result.hr);
    EXPECT_EQ(MakeItems(10), ToVector(result));
    EXPECT_THAT(runtime.requestedCapacities, ElementsAre(Capacity, 10u));
}

TEST(CorProfilerArrayTest, InsufficientBufferWithoutSize_FailsWithoutRetry)
{
    ULONG32 calls = 0;
    TestArray array;

    auto result = array.Query([&](ULONG32, ULONG32* pcItems, int*) {
        ++calls;
        *pcItems = 0;
        return InsufficientBufferHr;
    });

    EXPECT_EQ(InsufficientBufferHr, result.hr);
    EXPECT_FALSE(result.Succeeded());
    EXPECT_EQ(1u, calls);
    EXPECT_TRUE(result.empty());
}

TEST(CorProfilerArrayTest, FirstCallFails_ReturnsErrorWithoutRetry)
{
    ULONG32 calls = 0;
    TestArray array;

    auto result = array.Query([&](ULONG32, ULONG32* pcItems, int*) {
        ++calls;
        *pcItems = 10;
        return E_FAIL;
    });

    EXPECT_EQ(E_FAIL, result.hr);
    EXPECT_FALSE(result.Succeeded());
    EXPECT_EQ(1u, calls);
    EXPECT_TRUE(result.empty());
}

TEST(CorProfilerArrayTest, RetryFails_ReturnsErrorAndIsEmpty)
{
    ULONG32 calls = 0;
    TestArray array;

    auto result = array.Query([&](ULONG32 cItems, ULONG32* pcItems, int*) {
        ++calls;
        *pcItems = 10;
        return cItems < 10 ? InsufficientBufferHr : E_FAIL;
    });

    EXPECT_EQ(E_FAIL, result.hr);
    EXPECT_FALSE(result.Succeeded());
    EXPECT_EQ(2u, calls);
    EXPECT_TRUE(result.empty());
}

TEST(CorProfilerArrayTest, RetryStillInsufficient_ReturnsErrorWithoutThirdCall)
{
    // This is what CoreCLR does when an item is added between the 2 calls: no retry loop
    ULONG32 calls = 0;
    TestArray array;

    auto result = array.Query([&](ULONG32 cItems, ULONG32* pcItems, int*) {
        ++calls;
        *pcItems = cItems + 6;
        return InsufficientBufferHr;
    });

    EXPECT_EQ(InsufficientBufferHr, result.hr);
    EXPECT_FALSE(result.Succeeded());
    EXPECT_EQ(2u, calls);
    EXPECT_TRUE(result.empty());
}

TEST(CorProfilerArrayTest, RetrySucceedsWithLargerCount_FailsInsteadOfReturningAPartialList)
{
    // Not expected from CoreCLR: whatever the runtime reports, we never read past the buffer we gave
    ULONG32 calls = 0;
    TestArray array;

    auto result = array.Query([&](ULONG32 cItems, ULONG32* pcItems, int* buffer) {
        ++calls;
        if (calls == 1)
        {
            *pcItems = 10;
            return InsufficientBufferHr;
        }

        *pcItems = cItems + 5;
        for (ULONG32 i = 0; i < cItems; ++i)
        {
            buffer[i] = static_cast<int>(i);
        }
        return S_OK;
    });

    EXPECT_EQ(InsufficientBufferHr, result.hr);
    EXPECT_FALSE(result.Succeeded());
    EXPECT_EQ(2u, calls);
    EXPECT_TRUE(result.empty());
}

TEST(CorProfilerArrayTest, RetryReportsFewerItems_KeepsOnlyReportedCount)
{
    ULONG32 calls = 0;
    TestArray array;

    auto result = array.Query([&](ULONG32, ULONG32* pcItems, int* buffer) {
        ++calls;
        if (calls == 1)
        {
            *pcItems = 10;
            return InsufficientBufferHr;
        }

        *pcItems = 6;
        for (int i = 0; i < 6; ++i)
        {
            buffer[i] = i;
        }
        return S_OK;
    });

    EXPECT_EQ(S_OK, result.hr);
    EXPECT_THAT(ToVector(result), ElementsAre(0, 1, 2, 3, 4, 5));
}

TEST(CorProfilerArrayTest, Reuse_EachQueryReplacesPreviousResult)
{
    TestArray array;

    // 1: heap
    FakeRuntime tenItems{MakeItems(10)};
    EXPECT_EQ(MakeItems(10), ToVector(array.Query(tenItems)));

    // 2: back to the inline buffer
    FakeRuntime twoItems{MakeItems(2)};
    EXPECT_THAT(ToVector(array.Query(twoItems)), ElementsAre(100, 101));
    EXPECT_THAT(twoItems.requestedCapacities, ElementsAre(Capacity));

    // 3: heap again, with a different size
    FakeRuntime sevenItems{MakeItems(7)};
    EXPECT_EQ(MakeItems(7), ToVector(array.Query(sevenItems)));

    // 4: a failure gives an empty result
    auto failed = array.Query([](ULONG32, ULONG32*, int*) { return E_FAIL; });
    EXPECT_EQ(E_FAIL, failed.hr);
    EXPECT_TRUE(failed.empty());
}
