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
#include "shared/src/native-src/string.h"

#include <chrono>
#include <string>
#include <unordered_map>
#include <vector>

using namespace std::chrono_literals;
using ::testing::_;
using ::testing::NiceMock;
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

TEST(AllocationsProviderTest, AllocationSampledWithoutAddressIsNotCounted)
{
    NiceMock<MockConfiguration> configuration;
    // the mock returns 0 by default: the allocation sampler needs a valid upload interval
    ON_CALL(configuration, GetUploadInterval()).WillByDefault(Return(std::chrono::seconds(10)));
    SampleValueTypeProvider valueTypeProvider;
    MetricsRegistry metricsRegistry;

    // no current managed thread in this test: OnAllocationSampled cannot create a sample or use the null dependencies,
    // so only the metrics show that the failed allocation is skipped
    AllocationsProvider provider(
        false,
        valueTypeProvider,
        nullptr,
        nullptr,
        nullptr,
        nullptr,
        &configuration,
        nullptr,
        true, // queue samples
        metricsRegistry,
        CallstackProvider(MemoryResourceManager::GetDefault()),
        MemoryResourceManager::GetDefault());

    uint64_t const objectSize = 256 * 1024 * 1024;

    // the CLR sends an address of 0 for a sampled allocation that failed
    provider.OnAllocationSampled(1, 0x1234, WStr("System.Byte[]"), 0, objectSize, 0);

    ASSERT_EQ(0u, provider.GetSamples()->size());

    auto metrics = metricsRegistry.Collect();
    ASSERT_FALSE(metrics.empty());
    for (auto const& [name, value] : metrics)
    {
        ASSERT_EQ(0.0, value) << name;
    }

    // control: the same allocation with an address is counted (Collect resets the metrics)
    provider.OnAllocationSampled(1, 0x1234, WStr("System.Byte[]"), 0x5678, objectSize, 0);

    auto collected = metricsRegistry.Collect();
    std::unordered_map<std::string, double_t> counted(collected.begin(), collected.end());
    ASSERT_EQ(1.0, counted["dotnet_allocations_count"]);
    ASSERT_EQ(static_cast<double_t>(objectSize), counted["dotnet_allocations_size_sum"]);
    ASSERT_EQ(static_cast<double_t>(objectSize), counted["dotnet_allocations_size_mean"]);
    ASSERT_EQ(static_cast<double_t>(objectSize), counted["dotnet_allocations_size_max"]);
}
