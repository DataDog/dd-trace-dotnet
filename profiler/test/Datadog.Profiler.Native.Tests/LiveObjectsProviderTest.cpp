// Unless explicitly stated otherwise all files in this repository are licensed under the Apache 2 License.
// This product includes software developed at Datadog (https://www.datadoghq.com/). Copyright 2022 Datadog, Inc.

#include "gmock/gmock.h"
#include "gtest/gtest.h"

#include "cor.h"
#include "corprof.h"

#include "LiveObjectsProvider.h"
#include "ProfilerMockedInterface.h"
#include "RawAllocationSample.h"
#include "SampleValueTypeProvider.h"

using ::testing::NiceMock;
using ::testing::Return;

TEST(LiveObjectsProviderTest, AllocationWithoutAddressIsNotTracked)
{
    NiceMock<MockConfiguration> configuration;
    // the mock returns 0 by default: with that limit, no allocation is ever tracked
    ON_CALL(configuration, GetHeapHandleLimit()).WillByDefault(Return(4096));
    SampleValueTypeProvider valueTypeProvider;

    // no ICorProfilerInfo13 and no RawSampleTransformer: an allocation without an object must not reach them
    LiveObjectsProvider provider(nullptr, valueTypeProvider, nullptr, &configuration);

    RawAllocationSample rawSample;
    rawSample.Address = 0;
    rawSample.MethodTable = 0x1234;

    provider.OnAllocation(rawSample);

    ASSERT_EQ(0u, provider.GetSamples()->size());
}
