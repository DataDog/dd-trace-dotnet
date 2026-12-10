// Unless explicitly stated otherwise all files in this repository are licensed under the Apache 2 License.
// This product includes software developed at Datadog, Inc. Copyright 2026 Datadog, Inc.

#if defined(_WINDOWS) && defined(_WIN64)

#include <atomic>
#include <functional>
#include <future>
#include <optional>

#include "CallstackProvider.h"
#include "ICollector.h"
#include "ManagedThreadList.h"
#include "MemoryResourceManager.h"
#include "MetricsRegistry.h"
#include "MockProfilerInfo.h"
#include "MockWindowsThread.h"
#include "ProfilerMockedInterface.h"
#include "RawWallTimeSample.h"
#include "StackSamplerLoop.h"
#include "StackSamplerLoopManager.h"
#include "ThreadsCpuManager.h"
#include "profiler/src/ProfilerEngine/Datadog.Profiler.Native.Windows/Windows64BitStackFramesCollector.h"

using namespace std::chrono_literals;

namespace
{
    class MockWallTimeCollector : public ICollector<RawWallTimeSample>
    {
    public:
        MOCK_METHOD(void, Add, (RawWallTimeSample&&), (override));
    };

    class TestStackCollector : public Windows64BitStackFramesCollector
    {
    public:
        using Windows64BitStackFramesCollector::Windows64BitStackFramesCollector;
        std::function<HRESULT(StackSnapshotResultBuffer&)> Walk;
        std::atomic<int> ResumeCalls{0};
        std::atomic<int> FailedResumeCalls{0};

        StackSnapshotResultBuffer* CollectStackSampleImplementation(ManagedThreadInfo*, uint32_t* hr, bool) override
        {
            auto* snapshot = GetStackSnapshotResult();
            *hr = Walk(*snapshot);
            return snapshot;
        }

        void ResumeTargetThreadIfRequiredImplementation(ManagedThreadInfo* thread, bool suspended, uint32_t* hr) override
        {
            Windows64BitStackFramesCollector::ResumeTargetThreadIfRequiredImplementation(thread, suspended, hr);
            ++ResumeCalls;
            if (FAILED(*hr))
            {
                ++FailedResumeCalls;
            }
        }
    };
}

class StackSamplerLoopTest : public testing::Test
{
protected:
    static constexpr DWORD ResumeFailed = static_cast<DWORD>(-1);

    testing::NiceMock<MockProfilerInfo> ProfilerInfo;
    MockWindowsThread Target{&ProfilerInfo};

    void SetUp() override
    {
        ASSERT_NE(Target.Handle, nullptr);
    }

    void ExpectSuspend(DWORD previousCount)
    {
        EXPECT_CALL(Target.Api, Suspend(Target.Handle)).WillOnce(testing::Return(previousCount));
        EXPECT_CALL(Target.Api, GetContext(Target.Handle, testing::_)).WillOnce(testing::Return(TRUE));
    }

    void ExpectWatchdogResume(DWORD previousCount)
    {
        EXPECT_CALL(Target.Api, Resume(Target.Handle))
            .Times(1)
            .WillOnce([this, previousCount](HANDLE)
            {
                _watchdogResumeAttempted.set_value();
                if (previousCount == ResumeFailed)
                {
                    ::SetLastError(ERROR_GEN_FAILURE);
                }
                return previousCount;
            });
    }

    void RunOneWalk(HRESULT walkResult, int expectedCollectorResumes, std::optional<std::uintptr_t> frame = std::nullopt,
                    bool blocked = false, int expectedFailedResumes = 0)
    {
        testing::NiceMock<MockConfiguration> config;
        ON_CALL(config, IsWallTimeProfilingEnabled()).WillByDefault(testing::Return(true));
        ON_CALL(config, WalltimeThreadsThreshold()).WillByDefault(testing::Return(1));
        ON_CALL(config, CpuWallTimeSamplingRate()).WillByDefault(testing::Return(10ms));

        ManagedThreadList threads{nullptr};
        ASSERT_TRUE(threads.RegisterThread(Target.Thread));
        threads.GetOrCreate(2); // LoopNext needs a second entry to return the first.
        ManagedThreadList hotspots{nullptr};

        auto watchdogResume = _watchdogResumeAttempted.get_future();
        std::promise<void> walkFinished;
        auto walkDone = walkFinished.get_future();
        CallstackProvider callstacks{MemoryResourceManager::GetDefault()};
        TestStackCollector collector{&ProfilerInfo, &config, &callstacks};
        collector.Walk = [&](StackSnapshotResultBuffer& snapshot)
        {
            if (blocked)
            {
                // Simulate the walk returning after the watchdog's attempt.
                EXPECT_EQ(watchdogResume.wait_for(10s), std::future_status::ready);
            }
            if (frame.has_value())
            {
                EXPECT_TRUE(snapshot.AddFrame(*frame));
            }
            std::shared_ptr<ManagedThreadInfo> removed;
            EXPECT_TRUE(threads.UnregisterThread(Target.Thread->GetClrThreadId(), removed));
            walkFinished.set_value();
            return walkResult;
        };

        testing::StrictMock<MockWallTimeCollector> wallTimeSamples;
        if (frame.has_value())
        {
            EXPECT_CALL(wallTimeSamples, Add(testing::_))
                .Times(1)
                .WillOnce([this, frame](RawWallTimeSample&& sample)
                {
                    ASSERT_EQ(sample.Stack.Size(), 1u);
                    EXPECT_EQ(sample.Stack.AsSpan()[0], *frame);
                    EXPECT_EQ(sample.ThreadInfo.get(), Target.Thread.get());
                    EXPECT_GT(sample.Duration, 0ns);
                });
        }
        else
        {
            EXPECT_CALL(wallTimeSamples, Add(testing::_)).Times(0);
        }

        ThreadsCpuManager cpuManager;
        MetricsRegistry metrics;
        StackSamplerLoopManager manager{&ProfilerInfo, nullptr, nullptr, &cpuManager, &collector, metrics, &config};
        StackSamplerLoop sampler{&ProfilerInfo, &config, &collector, &manager, &cpuManager,
                                 &threads, &hotspots, &wallTimeSamples, nullptr, metrics};
        manager.SetStackSamplerLoop(&sampler);
        ASSERT_TRUE(manager.Start());
        ASSERT_TRUE(sampler.Start());
        EXPECT_EQ(walkDone.wait_for(15s), std::future_status::ready);
        EXPECT_TRUE(sampler.Stop());
        EXPECT_TRUE(manager.Stop());
        EXPECT_EQ(collector.ResumeCalls.load(), expectedCollectorResumes);
        EXPECT_EQ(collector.FailedResumeCalls.load(), expectedFailedResumes);
        ASSERT_TRUE(Target.Thread->TryAcquireLock());
        Target.Thread->ReleaseLock();
    }

private:
    std::promise<void> _watchdogResumeAttempted;
};

TEST_F(StackSamplerLoopTest, SamplerResumesAfterNormalWalk)
{
    testing::InSequence order;
    ExpectSuspend(/*previousCount=*/0u);
    EXPECT_CALL(Target.Api, Resume(Target.Handle)).Times(1).WillOnce(testing::Return(1u));

    RunOneWalk(S_OK, /*expectedCollectorResumes=*/1, /*frame=*/0x1234);
}

TEST_F(StackSamplerLoopTest, SamplerResumesAfterFailedWalk)
{
    testing::InSequence order;
    ExpectSuspend(/*previousCount=*/0u);
    EXPECT_CALL(Target.Api, Resume(Target.Handle)).Times(1).WillOnce(testing::Return(1u));

    RunOneWalk(E_FAIL, /*expectedCollectorResumes=*/1);
}

TEST_F(StackSamplerLoopTest, SamplerDoesNotResumeAgainAfterWatchdog)
{
    testing::InSequence order;
    // Another suspension is already held when the sampler starts.
    ExpectSuspend(/*previousCount=*/1u);
    ExpectWatchdogResume(2u); // The only call to ThreadAPI::Resume.

    // Both watchdog and sampler enter the collector's resume path.
    RunOneWalk(E_ABORT, /*expectedCollectorResumes=*/2, std::nullopt, /*blocked=*/true);
}

TEST_F(StackSamplerLoopTest, SamplerResumesAfterWatchdogResumeFails)
{
    testing::InSequence order;
    ExpectSuspend(/*previousCount=*/0u);
    ExpectWatchdogResume(ResumeFailed);
    // Sampler cleanup releases the same suspension.
    EXPECT_CALL(Target.Api, Resume(Target.Handle)).Times(1).WillOnce(testing::Return(1u));

    RunOneWalk(E_FAIL, /*expectedCollectorResumes=*/2, std::nullopt, /*blocked=*/true, /*expectedFailedResumes=*/1);
}

#endif
