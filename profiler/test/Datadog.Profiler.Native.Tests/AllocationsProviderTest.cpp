// Unless explicitly stated otherwise all files in this repository are licensed under the Apache 2 License.
// This product includes software developed at Datadog (https://www.datadoghq.com/). Copyright 2022 Datadog, Inc.

#include "gmock/gmock.h"
#include "gtest/gtest.h"

#include "AllocationsProvider.h"
#include "CallstackProvider.h"
#include "MemoryResourceManager.h"
#include "MetricsRegistry.h"
#include "ProfilerMockedInterface.h"
#include "SampleValueTypeProvider.h"

#include "shared/src/native-src/string.h"

#include <chrono>
#include <string>
#include <unordered_map>

using ::testing::NiceMock;
using ::testing::Return;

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
