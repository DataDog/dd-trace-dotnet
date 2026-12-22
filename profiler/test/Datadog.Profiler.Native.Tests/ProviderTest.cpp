// Unless explicitly stated otherwise all files in this repository are licensed under the Apache 2 License.
// This product includes software developed at Datadog (https://www.datadoghq.com/). Copyright 2022 Datadog, Inc.

#include "gtest/gtest.h"

#include <chrono>
#include <cstdint>
#include <memory>
#include <sstream>
#include <string>
#include <variant>
#include <vector>

#include "AppDomainStoreHelper.h"
#include "CallstackProvider.h"
#include "CpuTimeProvider.h"
#include "FrameStoreHelper.h"
#include "IAppDomainStore.h"
#include "IFrameStore.h"
#include "MemoryResourceManager.h"
#include "OpSysTools.h"
#include "ProfilerMockedInterface.h"
#include "RawCpuSample.h"
#include "RawSampleTransformer.h"
#include "RawWallTimeSample.h"
#include "RuntimeIdStoreHelper.h"
#include "SampleValueTypeProvider.h"
#include "ScopedSampleValuesCount.h"
#include "WallTimeProvider.h"

#include "shared/src/native-src/dd_memory_resource.hpp"

using namespace std::chrono_literals;

namespace {
class ProviderTest : public ::testing::Test
{
protected:
    RawWallTimeSample GetWallTimeRawSample(
        std::chrono::nanoseconds timeStamp,
        std::chrono::nanoseconds duration,
        AppDomainID appDomainId,
        std::uint64_t traceId,
        std::uint64_t spanId,
        size_t frameCount)
    {
        RawWallTimeSample raw;
        raw.Timestamp = timeStamp;
        raw.Duration = duration;
        raw.AppDomainId = appDomainId;
        raw.LocalRootSpanId = traceId;
        raw.SpanId = spanId;
        raw.Stack = CreateCallstack(frameCount);
        raw.ThreadInfo = nullptr;

        return raw;
    }

    RawCpuSample GetRawCpuSample(
        std::chrono::nanoseconds timeStamp,
        std::chrono::nanoseconds duration,
        AppDomainID appDomainId,
        std::uint64_t traceId,
        std::uint64_t spanId,
        size_t frameCount)
    {
        RawCpuSample raw;
        raw.Timestamp = timeStamp;
        raw.Duration = duration;
        raw.AppDomainId = appDomainId;
        raw.LocalRootSpanId = traceId;
        raw.SpanId = spanId;
        raw.Stack = CreateCallstack(frameCount);
        raw.ThreadInfo = nullptr;

        return raw;
    }

    static void AssertSampleLabels(
        Sample const& sample,
        std::int64_t expectedPid,
        std::string const& expectedAppDomainName)
    {
        for (auto const& label : sample.GetLabels())
        {
            std::visit(
                LabelsVisitor{
                    [expectedPid](NumericLabel const& numericLabel) {
                        auto const& [name, value] = numericLabel;
                        if (name == Sample::ProcessIdLabel)
                        {
                            ASSERT_EQ(expectedPid, value);
                        }
                        else
                        {
                            FAIL() << name;
                        }
                    },
                    [&expectedAppDomainName](StringLabel const& stringLabel) {
                        auto const& [name, value] = stringLabel;
                        if (name == Sample::AppDomainNameLabel)
                        {
                            ASSERT_EQ(expectedAppDomainName, value);
                        }
                        else if ((name == Sample::ThreadIdLabel) || (name == Sample::ThreadNameLabel))
                        {
                            // can't test thread info
                        }
                        else
                        {
                            FAIL() << name;
                        }
                    },
                },
                label);
        }
    }

    static void AssertSampleFrames(
        Sample const& sample,
        std::vector<std::string> const& expectedModules,
        std::vector<std::string> const& expectedFrames)
    {
        auto const& frames = sample.GetCallstack();
        ASSERT_LE(frames.size(), expectedModules.size());
        ASSERT_LE(frames.size(), expectedFrames.size());

        for (size_t currentFrame = 0; currentFrame < frames.size(); currentFrame++)
        {
            ASSERT_EQ(expectedModules[currentFrame], frames[currentFrame].ModuleName);
            ASSERT_EQ(expectedFrames[currentFrame], frames[currentFrame].Frame);
        }
    }

private:
    Callstack CreateCallstack(size_t frameCount)
    {
        auto stack = _callstackProvider.Get();
        for (size_t i = 0; i < frameCount; i++)
        {
            stack.Add(i + 1); // instruction pointers start at 1 (convention in this test)
        }

        return stack;
    }

    CallstackProvider _callstackProvider{MemoryResourceManager::GetDefault()};
};

class WallTimeProviderTest : public ProviderTest
{
};

class CpuTimeProviderTest : public ProviderTest
{
};
} // namespace

TEST_F(WallTimeProviderTest, CheckNoMissingSample)
{
    ScopedSampleValuesCount valuesCount(1);

    // collect samples and check none are missing on the provider side (just count)
    auto frameStore = FrameStoreHelper(true, "Frame", 1);
    auto appDomainStore = AppDomainStoreHelper(2);
    auto valueTypeProvider = SampleValueTypeProvider();
    testing::NiceMock<MockRuntimeIdStore> runtimeIdStore;

    std::string expectedRuntimeId = "MyRid";
    EXPECT_CALL(runtimeIdStore, GetId(::testing::_)).WillRepeatedly(::testing::Return(expectedRuntimeId.c_str()));

    RawSampleTransformer rawSampleTransformer{&frameStore, &appDomainStore, &runtimeIdStore};
    WallTimeProvider provider(valueTypeProvider, &rawSampleTransformer, shared::pmr::get_default_resource());
    provider.Start();

    // check the number of samples: 3 here
    provider.Add(RawWallTimeSample());
    provider.Add(RawWallTimeSample());
    provider.Add(RawWallTimeSample());

    auto samples = provider.GetSamples();
    ASSERT_EQ(3, samples->size());

    provider.Stop();
}

TEST_F(WallTimeProviderTest, CheckAppDomainInfoAndRuntimeId)
{
    ScopedSampleValuesCount valuesCount(1);

    // add samples and check their appdomain, and pid labels
    // Note: thread labels cannot be checked because ThreadInfo is nullptr
    auto frameStore = FrameStoreHelper(true, "Frame", 1);
    auto appDomainStore = AppDomainStoreHelper(2);
    auto valueTypeProvider = SampleValueTypeProvider();
    testing::NiceMock<MockRuntimeIdStore> runtimeIdStore;

    std::string firstExpectedRuntimeId = "MyRid";
    EXPECT_CALL(runtimeIdStore, GetId(static_cast<AppDomainID>(1))).WillRepeatedly(::testing::Return(firstExpectedRuntimeId.c_str()));

    std::string secondExpectedRuntimeId = "OtherRid";
    EXPECT_CALL(runtimeIdStore, GetId(static_cast<AppDomainID>(2))).WillRepeatedly(::testing::Return(secondExpectedRuntimeId.c_str()));

    RawSampleTransformer rawSampleTransformer{&frameStore, &appDomainStore, &runtimeIdStore};
    WallTimeProvider provider(valueTypeProvider, &rawSampleTransformer, shared::pmr::get_default_resource());
    provider.Start();

    std::vector<size_t> expectedAppDomainId{1, 2, 2, 1};
    //                                                       V-- check the appdomains are correct
    provider.Add(GetWallTimeRawSample(0ns, 0ns, static_cast<AppDomainID>(expectedAppDomainId[0]), 0, 0, 1));
    provider.Add(GetWallTimeRawSample(0ns, 0ns, static_cast<AppDomainID>(expectedAppDomainId[1]), 0, 0, 2));
    provider.Add(GetWallTimeRawSample(0ns, 0ns, static_cast<AppDomainID>(expectedAppDomainId[2]), 0, 0, 3));
    provider.Add(GetWallTimeRawSample(0ns, 0ns, static_cast<AppDomainID>(expectedAppDomainId[3]), 0, 0, 4));

    auto samples = provider.GetSamples();
    provider.Stop();

    size_t currentSample = 0;
    auto sample = std::make_shared<Sample>(0ns, std::string_view{}, 10);

    std::int64_t expectedPid = OpSysTools::GetProcId();
    while (samples->MoveNext(sample))
    {
        const auto& currentRuntimeId = sample->GetRuntimeId();
        if (expectedAppDomainId[currentSample] == 1)
        {
            ASSERT_EQ(currentRuntimeId, firstExpectedRuntimeId);
        }
        else
        {
            ASSERT_EQ(currentRuntimeId, secondExpectedRuntimeId);
        }

        std::stringstream builder;
        builder << "AD_" << expectedAppDomainId[currentSample];
        std::string expectedAppDomainName(builder.str());

        ASSERT_NO_FATAL_FAILURE(AssertSampleLabels(*sample, expectedPid, expectedAppDomainName));

        currentSample++;
    }

    ASSERT_EQ(expectedAppDomainId.size(), currentSample);
}

TEST_F(WallTimeProviderTest, CheckFrames)
{
    ScopedSampleValuesCount valuesCount(1);

    // add samples and check their frames
    auto frameStore = FrameStoreHelper(true, "Frame", 4);
    auto appDomainStore = AppDomainStoreHelper(1);
    auto valueTypeProvider = SampleValueTypeProvider();
    testing::NiceMock<MockRuntimeIdStore> runtimeIdStore;

    std::string expectedRuntimeId = "MyRid";
    EXPECT_CALL(runtimeIdStore, GetId(static_cast<AppDomainID>(1))).WillRepeatedly(::testing::Return(expectedRuntimeId.c_str()));

    RawSampleTransformer rawSampleTransformer{&frameStore, &appDomainStore, &runtimeIdStore};
    WallTimeProvider provider(valueTypeProvider, &rawSampleTransformer, shared::pmr::get_default_resource());
    provider.Start();

    //                                                                 V-- check the frames are correct
    provider.Add(GetWallTimeRawSample(0ns, 0ns, static_cast<AppDomainID>(1), 0, 0, 1));
    provider.Add(GetWallTimeRawSample(0ns, 0ns, static_cast<AppDomainID>(1), 0, 0, 2));
    provider.Add(GetWallTimeRawSample(0ns, 0ns, static_cast<AppDomainID>(1), 0, 0, 3));
    provider.Add(GetWallTimeRawSample(0ns, 0ns, static_cast<AppDomainID>(1), 0, 0, 4));

    auto samples = provider.GetSamples();
    provider.Stop();

    std::vector<std::string> expectedFrames =
        {
            "Frame #1",
            "Frame #2",
            "Frame #3",
            "Frame #4",
        };

    std::vector<std::string> expectedModules =
        {
            "module #1",
            "module #2",
            "module #3",
            "module #4",
        };

    auto sample = std::make_shared<Sample>(0ns, std::string_view{}, 10);

    size_t currentSample = 0;
    while (samples->MoveNext(sample))
    {
        ASSERT_EQ(sample->GetCallstack().size(), currentSample + 1);
        ASSERT_NO_FATAL_FAILURE(AssertSampleFrames(*sample, expectedModules, expectedFrames));
        currentSample++;
    }

    ASSERT_EQ(4u, currentSample);
}

TEST_F(WallTimeProviderTest, CheckValuesAndTimestamp)
{
    ScopedSampleValuesCount valuesCount(1);

    // add samples and check their values and timestamps
    auto frameStore = FrameStoreHelper(true, "Frame", 1);
    auto appDomainStore = AppDomainStoreHelper(1);
    auto valueTypeProvider = SampleValueTypeProvider();
    testing::NiceMock<MockRuntimeIdStore> runtimeIdStore;

    std::string expectedRuntimeId = "MyRid";
    EXPECT_CALL(runtimeIdStore, GetId(::testing::_)).WillRepeatedly(::testing::Return(expectedRuntimeId.c_str()));

    RawSampleTransformer rawSampleTransformer{&frameStore, &appDomainStore, &runtimeIdStore};
    WallTimeProvider provider(valueTypeProvider, &rawSampleTransformer, shared::pmr::get_default_resource());
    provider.Start();

    //                                V-----V-- check these values are correct
    provider.Add(GetWallTimeRawSample(1000ns, 10ns, static_cast<AppDomainID>(1), 0, 0, 1));
    provider.Add(GetWallTimeRawSample(2000ns, 20ns, static_cast<AppDomainID>(1), 0, 0, 1));
    provider.Add(GetWallTimeRawSample(3000ns, 30ns, static_cast<AppDomainID>(1), 0, 0, 1));
    provider.Add(GetWallTimeRawSample(4000ns, 40ns, static_cast<AppDomainID>(1), 0, 0, 1));

    auto samples = provider.GetSamples();
    provider.Stop();

    auto currentSample = 1ns;
    auto sample = std::make_shared<Sample>(0ns, std::string_view{}, 10);

    while (samples->MoveNext(sample))
    {
        ASSERT_EQ(currentSample * 1000, sample->GetTimeStamp());

        auto values = sample->GetValues();
        ASSERT_EQ(values.size(), 1);
        for (size_t current = 0; current < values.size(); current++)
        {
            ASSERT_EQ(currentSample * 10, std::chrono::nanoseconds(values[current]));
        }

        currentSample++;
    }

    ASSERT_EQ(5ns, currentSample);
}

TEST_F(CpuTimeProviderTest, CheckValuesAndTimestamp)
{
    ScopedSampleValuesCount valuesCount(2);

    // add samples and check their values and timestamps
    auto frameStore = FrameStoreHelper(true, "Frame", 1);
    auto appDomainStore = AppDomainStoreHelper(1);
    auto valueTypeProvider = SampleValueTypeProvider();
    RuntimeIdStoreHelper runtimeIdStore;

    RawSampleTransformer rawSampleTransformer{&frameStore, &appDomainStore, &runtimeIdStore};
    CpuTimeProvider provider(valueTypeProvider, &rawSampleTransformer, shared::pmr::get_default_resource());
    provider.Start();

    //                           V-----V-- check these values are correct
    provider.Add(GetRawCpuSample(1000ns, 10ns, static_cast<AppDomainID>(1), 0, 0, 1));
    provider.Add(GetRawCpuSample(2000ns, 20ns, static_cast<AppDomainID>(1), 0, 0, 1));
    provider.Add(GetRawCpuSample(3000ns, 30ns, static_cast<AppDomainID>(1), 0, 0, 1));
    provider.Add(GetRawCpuSample(4000ns, 40ns, static_cast<AppDomainID>(1), 0, 0, 1));

    auto samples = provider.GetSamples();
    ASSERT_EQ(4, samples->size());
    provider.Stop();

    auto currentSample = 1ns;
    auto sample = std::make_shared<Sample>(0ns, std::string_view{}, 10);

    while (samples->MoveNext(sample))
    {
        ASSERT_EQ(currentSample * 1000, sample->GetTimeStamp());

        auto values = sample->GetValues();
        ASSERT_EQ(values.size(), 2);
        ASSERT_EQ(currentSample * 10, std::chrono::nanoseconds(values[0]));
        ASSERT_GT(values[1], 0);

        currentSample++;
    }
}
