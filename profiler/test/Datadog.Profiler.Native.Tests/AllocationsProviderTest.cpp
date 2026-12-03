// Unless explicitly stated otherwise all files in this repository are licensed under the Apache 2 License.
// This product includes software developed at Datadog (https://www.datadoghq.com/). Copyright 2022 Datadog, Inc.

#include "gmock/gmock.h"
#include "gtest/gtest.h"

#include "AllocationsProvider.h"
#include "CallstackProvider.h"
#include "IManagedThreadList.h"
#include "ISampledAllocationsListener.h"
#include "MemoryResourceManager.h"
#include "MetricsRegistry.h"
#include "ProfilerMockedInterface.h"
#include "SampleValueTypeProvider.h"

#include "shared/src/native-src/dd_memory_resource.hpp"

#include <chrono>
#include <vector>

using namespace std::chrono_literals;
using ::testing::_;
using ::testing::Return;

namespace {

class MockSampledAllocationsListener : public ISampledAllocationsListener
{
public:
    MOCK_METHOD(void, OnAllocation, (RawAllocationSample& rawSample), (override));
};

class MockManagedThreadList : public IManagedThreadList
{
public:
    MOCK_METHOD(bool, RegisterThread, (std::shared_ptr<ManagedThreadInfo>& pThreadInfo), (override));
    MOCK_METHOD(bool, UnregisterThread, (ThreadID clrThreadId, std::shared_ptr<ManagedThreadInfo>& ppThreadInfo), (override));
    MOCK_METHOD(bool, SetThreadOsInfo, (ThreadID clrThreadId, DWORD osThreadId, HANDLE osThreadHandle), (override));
    MOCK_METHOD(bool, SetThreadName, (ThreadID clrThreadId, const shared::WSTRING& threadName), (override));
    MOCK_METHOD(uint32_t, Count, (), (override));
    MOCK_METHOD(uint32_t, GetHighCountAndReset, (), (override));
    MOCK_METHOD(uint32_t, GetLowCountAndReset, (), (override));
    MOCK_METHOD(uint32_t, CreateIterator, (), (override));
    MOCK_METHOD(std::shared_ptr<ManagedThreadInfo>, LoopNext, (uint32_t iterator), (override));
    MOCK_METHOD(std::shared_ptr<ManagedThreadInfo>, GetOrCreate, (ThreadID clrThreadId), (override));
    MOCK_METHOD(bool, TryGetThreadInfo, (uint32_t osThreadId, std::shared_ptr<ManagedThreadInfo>& ppThreadInfo), (override));
    MOCK_METHOD(void, ForEach, (std::function<void(ManagedThreadInfo*)> callback), (override));
    MOCK_METHOD(size_t, GetMemorySize, (), (const override));
    MOCK_METHOD(void, LogMemoryBreakdown, (), (const override));
};

// Replays allocations (as for .NET Framework events) and returns the number of queued samples.
// With classId = 0 and an unknown thread, neither the frame store nor ICorProfilerInfo4 is used.
std::size_t ReplayAllocations(bool shouldQueueSamples, ISampledAllocationsListener* pListener, std::vector<uintptr_t> const& stack = {1, 2, 3}, int count = 1)
{
    auto [configuration, mockConfiguration] = CreateConfiguration();
    EXPECT_CALL(mockConfiguration, AllocationSampleLimit()).WillRepeatedly(Return(0));
    EXPECT_CALL(mockConfiguration, GetUploadInterval()).WillRepeatedly(Return(60s));
    EXPECT_CALL(mockConfiguration, IsAllocationRecorderEnabled()).WillRepeatedly(Return(false));

    MockManagedThreadList threadList;
    EXPECT_CALL(threadList, TryGetThreadInfo(_, _)).WillRepeatedly(Return(false));

    SampleValueTypeProvider valueTypeProvider;
    MetricsRegistry metricsRegistry;
    AllocationsProvider provider(
        false,
        valueTypeProvider,
        nullptr,
        &threadList,
        nullptr,
        nullptr,
        configuration.get(),
        pListener,
        shouldQueueSamples,
        metricsRegistry,
        CallstackProvider(MemoryResourceManager::GetDefault()),
        shared::pmr::get_default_resource());

    for (int i = 0; i < count; i++)
    {
        provider.OnAllocation(1ns, 42, 0, 0, "System.String", 100 * 1024, stack);
    }

    return provider.GetPendingSamplesCount();
}

} // namespace

TEST(AllocationsProviderTest, CheckNoSampleQueuedWhenQueuingIsDisabled)
{
    MockSampledAllocationsListener listener;
    EXPECT_CALL(listener, OnAllocation(_)).Times(1);

    ASSERT_EQ(0, ReplayAllocations(false, &listener));
}

TEST(AllocationsProviderTest, CheckSampleQueuedWhenQueuingIsEnabledWithListener)
{
    MockSampledAllocationsListener listener;
    EXPECT_CALL(listener, OnAllocation(_)).Times(1);

    ASSERT_EQ(1, ReplayAllocations(true, &listener));
}

TEST(AllocationsProviderTest, CheckSampleQueuedWhenQueuingIsEnabledWithoutListener)
{
    ASSERT_EQ(1, ReplayAllocations(true, nullptr));
}

TEST(AllocationsProviderTest, CheckEmptyStackSamplesAreDropped)
{
    MockSampledAllocationsListener listener;
    EXPECT_CALL(listener, OnAllocation(_)).Times(0);

    ASSERT_EQ(0, ReplayAllocations(true, &listener, {}, 3));
}
