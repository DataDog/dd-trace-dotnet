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
        std::atomic<int> CollectorResumeCalls{0};
        std::atomic<int> FailedCollectorResumeCalls{0};

        StackSnapshotResultBuffer* CollectStackSampleImplementation(ManagedThreadInfo*, uint32_t* hr, bool) override
        {
            auto* snapshot = GetStackSnapshotResult();
            *hr = Walk(*snapshot);
            return snapshot;
        }

        void ResumeTargetThreadIfRequiredImplementation(ManagedThreadInfo* thread, bool suspended, uint32_t* hr) override
        {
            Windows64BitStackFramesCollector::ResumeTargetThreadIfRequiredImplementation(thread, suspended, hr);
            ++CollectorResumeCalls;
            if (FAILED(*hr))
            {
                ++FailedCollectorResumeCalls;
            }
        }
    };
}

class StackSamplerLoopTest : public testing::Test
{
protected:
    static constexpr DWORD Win32ResumeFailed = static_cast<DWORD>(-1);

    testing::NiceMock<MockProfilerInfo> ProfilerInfo;
    MockWindowsThread Target{&ProfilerInfo};

    void SetUp() override
    {
        ASSERT_NE(Target.Handle, nullptr);
    }

    void ExpectOneWin32Suspend(DWORD previousCount)
    {
        EXPECT_CALL(Target.Api, Suspend(Target.Handle)).Times(1).WillOnce(testing::Return(previousCount));
        EXPECT_CALL(Target.Api, GetContext(Target.Handle, testing::_)).WillOnce(testing::Return(TRUE));
    }

    auto UnblockWalkOnWatchdogResume(DWORD previousCount)
    {
        return [this, previousCount](HANDLE)
        {
            _watchdogResumeAttempted.set_value();
            if (previousCount == Win32ResumeFailed)
            {
                ::SetLastError(ERROR_GEN_FAILURE);
            }
            return previousCount;
        };
    }

    void RunUntilDone(ManagedThreadList& threads, TestStackCollector& collector,
                      ICollector<RawWallTimeSample>& wallTimeSamples, IConfiguration& config,
                      std::future<void>& walkDone)
    {
        ManagedThreadList hotspots{nullptr};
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
        ASSERT_TRUE(Target.Thread->TryAcquireLock());
        Target.Thread->ReleaseLock();
    }

    void RunOneWalk(HRESULT walkResult, int expectedCollectorResumes, std::optional<std::uintptr_t> frame = std::nullopt,
                    bool blocked = false, int expectedFailedCollectorResumes = 0)
    {
        testing::NiceMock<MockConfiguration> config;
        ON_CALL(config, IsWallTimeProfilingEnabled()).WillByDefault(testing::Return(true));
        ON_CALL(config, WalltimeThreadsThreshold()).WillByDefault(testing::Return(1));
        ON_CALL(config, CpuWallTimeSamplingRate()).WillByDefault(testing::Return(10ms));

        ManagedThreadList threads{nullptr};
        ASSERT_TRUE(threads.RegisterThread(Target.Thread));
        threads.GetOrCreate(2); // LoopNext needs a second entry to return the first.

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

        RunUntilDone(threads, collector, wallTimeSamples, config, walkDone);
        EXPECT_EQ(collector.CollectorResumeCalls.load(), expectedCollectorResumes);
        EXPECT_EQ(collector.FailedCollectorResumeCalls.load(), expectedFailedCollectorResumes);
    }

private:
    std::promise<void> _watchdogResumeAttempted;
};

TEST_F(StackSamplerLoopTest, SamplerResumesAfterNormalWalk)
{
    testing::InSequence order;
    ExpectOneWin32Suspend(/*previousCount=*/0u);
    EXPECT_CALL(Target.Api, Resume(Target.Handle)).Times(1).WillOnce(testing::Return(1u));

    RunOneWalk(S_OK, /*expectedCollectorResumes=*/1, /*frame=*/0x1234);
}

TEST_F(StackSamplerLoopTest, SamplerResumesAfterFailedWalk)
{
    testing::InSequence order;
    ExpectOneWin32Suspend(/*previousCount=*/0u);
    EXPECT_CALL(Target.Api, Resume(Target.Handle)).Times(1).WillOnce(testing::Return(1u));

    RunOneWalk(E_FAIL, /*expectedCollectorResumes=*/1);
}

TEST_F(StackSamplerLoopTest, SamplerDoesNotCallWin32ResumeAfterWatchdogSucceeds)
{
    testing::InSequence order;
    // Another suspension is already held when the sampler starts.
    ExpectOneWin32Suspend(/*previousCount=*/1u);
    // The watchdog reaches Win32 and releases the profiler's suspension.
    EXPECT_CALL(Target.Api, Resume(Target.Handle))
        .Times(1)
        .WillOnce(UnblockWalkOnWatchdogResume(/*previousCount=*/2u));

    // The sampler enters the collector's resume path too, but must not reach Win32.
    RunOneWalk(E_ABORT, /*expectedCollectorResumes=*/2, std::nullopt, /*blocked=*/true);
}

TEST_F(StackSamplerLoopTest, SamplerResumesAfterWatchdogResumeFails)
{
    testing::InSequence order;
    ExpectOneWin32Suspend(/*previousCount=*/0u);
    // Two Win32 attempts, but only sampler cleanup releases the suspension.
    EXPECT_CALL(Target.Api, Resume(Target.Handle))
        .Times(2)
        .WillOnce(UnblockWalkOnWatchdogResume(Win32ResumeFailed))
        .WillOnce(testing::Return(1u));

    RunOneWalk(E_FAIL, /*expectedCollectorResumes=*/2, std::nullopt, /*blocked=*/true, /*expectedFailedCollectorResumes=*/1);
}

TEST_F(StackSamplerLoopTest, SamplerRecoversLeftoverSuspendBeforeResampling)
{
    {
        testing::InSequence apiOrder;
        // Pass 1: suspend succeeds, walk runs, cleanup resume fails.
        ExpectOneWin32Suspend(/*previousCount=*/1u);
        EXPECT_CALL(Target.Api, Resume(Target.Handle)).Times(1).WillOnce([](HANDLE)
        {
            ::SetLastError(ERROR_GEN_FAILURE);
            return Win32ResumeFailed;
        });

        // Pass 2: Suspend() releases the leftover suspension instead of calling SuspendThread again.
        EXPECT_CALL(Target.Api, Resume(Target.Handle)).Times(1).WillOnce(testing::Return(2u));

        // Pass 3: once balanced, normal sampling resumes.
        ExpectOneWin32Suspend(/*previousCount=*/1u);
        EXPECT_CALL(Target.Api, Resume(Target.Handle)).Times(1).WillOnce(testing::Return(2u));
    }

    testing::NiceMock<MockConfiguration> config;
    ON_CALL(config, IsWallTimeProfilingEnabled()).WillByDefault(testing::Return(true));
    ON_CALL(config, WalltimeThreadsThreshold()).WillByDefault(testing::Return(1));
    ON_CALL(config, CpuWallTimeSamplingRate()).WillByDefault(testing::Return(10ms));

    ManagedThreadList threads{nullptr};
    ASSERT_TRUE(threads.RegisterThread(Target.Thread));
    auto skipped = threads.GetOrCreate(2);
    HANDLE skippedHandle = ::CreateEventW(nullptr, FALSE, FALSE, nullptr);
    ASSERT_NE(skippedHandle, nullptr);
    skipped->SetOsInfo(2, skippedHandle);
    *skipped->GetTraceContextPointer() = {0, 1, 1};

    std::promise<void> walkFinished;
    auto walkDone = walkFinished.get_future();
    int walks = 0;
    CallstackProvider callstacks{MemoryResourceManager::GetDefault()};
    TestStackCollector collector{&ProfilerInfo, &config, &callstacks};
    collector.Walk = [&](StackSnapshotResultBuffer& snapshot)
    {
        ++walks;
        if (walks == 1)
        {
            EXPECT_TRUE(snapshot.AddFrame(0x1111));
            return S_OK;
        }

        EXPECT_TRUE(snapshot.AddFrame(0x2222));
        std::shared_ptr<ManagedThreadInfo> removed;
        EXPECT_TRUE(threads.UnregisterThread(Target.Thread->GetClrThreadId(), removed));
        walkFinished.set_value();
        return S_OK;
    };

    testing::StrictMock<MockWallTimeCollector> wallTimeSamples;
    {
        testing::InSequence sampleOrder;
        EXPECT_CALL(wallTimeSamples, Add(testing::_))
            .Times(1)
            .WillOnce([](RawWallTimeSample&& sample)
            {
                ASSERT_EQ(sample.Stack.Size(), 1u);
                EXPECT_EQ(sample.Stack.AsSpan()[0], 0x1111u);
            });
        EXPECT_CALL(wallTimeSamples, Add(testing::_))
            .Times(1)
            .WillOnce([](RawWallTimeSample&& sample)
            {
                ASSERT_EQ(sample.Stack.Size(), 1u);
                EXPECT_EQ(sample.Stack.AsSpan()[0], 0x2222u);
            });
    }

    RunUntilDone(threads, collector, wallTimeSamples, config, walkDone);
    EXPECT_EQ(walks, 2);
    EXPECT_EQ(collector.CollectorResumeCalls.load(), 2);
    EXPECT_EQ(collector.FailedCollectorResumeCalls.load(), 1);
}

#endif
