// Unless explicitly stated otherwise all files in this repository are licensed under the Apache 2 License.
// This product includes software developed at Datadog (https://www.datadoghq.com/). Copyright 2022 Datadog, Inc.

#include "gtest/gtest.h"

#include "GarbageCollectionProvider.h"
#include "MetricsRegistry.h"
#include "SampleValueTypeProvider.h"
#include "StopTheWorldGCProvider.h"

#include "shared/src/native-src/dd_memory_resource.hpp"

#include <chrono>
#include <utility>

using namespace std::chrono_literals;

namespace {

std::size_t SuspendOnce(bool shouldQueueSamples)
{
    SampleValueTypeProvider valueTypeProvider;
    StopTheWorldGCProvider provider(valueTypeProvider, nullptr, shouldQueueSamples, shared::pmr::get_default_resource());

    provider.OnSuspension(1ns, 1, 2, 10ms);

    return provider.GetPendingSamplesCount();
}

// returns the number of queued samples and the number of gen2 GCs reported by the metrics
std::pair<std::size_t, double_t> CollectOnce(bool shouldQueueSamples)
{
    SampleValueTypeProvider valueTypeProvider;
    MetricsRegistry metricsRegistry;
    GarbageCollectionProvider provider(valueTypeProvider, nullptr, metricsRegistry, shouldQueueSamples, shared::pmr::get_default_resource());

    provider.OnGarbageCollectionEnd(1, 2, GCReason::AllocSmall, GCType::NonConcurrentGC, true, 10ms, 20ms, 1ns, 0, 0, 0, 0);

    double_t gen2Count = -1;
    for (auto const& [name, value] : metricsRegistry.Collect())
    {
        if (name == "dotnet_gc_gen2_count")
        {
            gen2Count = value;
        }
    }

    return {provider.GetPendingSamplesCount(), gen2Count};
}

} // namespace

TEST(GarbageCollectionProvidersTest, CheckNoSuspensionSampleQueuedWhenQueuingIsDisabled)
{
    ASSERT_EQ(0, SuspendOnce(false));
}

TEST(GarbageCollectionProvidersTest, CheckSuspensionSampleQueuedWhenQueuingIsEnabled)
{
    ASSERT_EQ(1, SuspendOnce(true));
}

TEST(GarbageCollectionProvidersTest, CheckNoGarbageCollectionSampleQueuedWhenQueuingIsDisabled)
{
    auto [pendingSamples, gen2Count] = CollectOnce(false);

    ASSERT_EQ(0, pendingSamples);
    ASSERT_EQ(1, gen2Count);
}

TEST(GarbageCollectionProvidersTest, CheckGarbageCollectionSampleQueuedWhenQueuingIsEnabled)
{
    auto [pendingSamples, gen2Count] = CollectOnce(true);

    ASSERT_EQ(1, pendingSamples);
    ASSERT_EQ(1, gen2Count);
}
