// Unless explicitly stated otherwise all files in this repository are licensed under the Apache 2 License.
// This product includes software developed at Datadog (https://www.datadoghq.com/). Copyright 2022 Datadog, Inc.

#ifndef NOMINMAX
#define NOMINMAX
#endif

#include "gtest/gtest.h"

#include "CorProfilerCallback.h"
#include "ManagedThreadInfo.h"
#include "ProfilerMockedInterface.h"
#include "RuntimeInfoHelper.h"
#include "shared/src/native-src/string.h"

#if defined(_WINDOWS) && defined(_WIN64)
#include <atomic>
#include <functional>
#include <future>

#include "CallstackProvider.h"
#include "ManagedThreadList.h"
#include "MemoryResourceManager.h"
#include "MetricsRegistry.h"
#include "MockProfilerInfo.h"
#include "StackSamplerLoop.h"
#include "StackSamplerLoopManager.h"
#include "ThreadsCpuManager.h"
#include "profiler/src/ProfilerEngine/Datadog.Profiler.Native.Windows/Windows64BitStackFramesCollector.h"
#endif

#ifdef LINUX
#include <chrono>

#include "ManagedThreadList.h"
#include "MetricsRegistry.h"
#include "OpSysTools.h"
#include "ScopeFinalizer.h"
#include "profiler/src/ProfilerEngine/Datadog.Profiler.Native.Linux/ProfilerSignalManager.h"
#include "profiler/src/ProfilerEngine/Datadog.Profiler.Native.Linux/TimerCreateCpuProfiler.h"
#endif

TEST(ManagedThreadInfoTest, CheckGetProfileThreadId)
{
    auto threadInfo = ManagedThreadInfo::CreateForTest(1);
    ASSERT_EQ(threadInfo->GetProfileThreadId(), "1");
}

TEST(ManagedThreadInfoTest, CheckGetProfileThreadIdWithSetThreadName)
{
    auto threadInfo = ManagedThreadInfo::CreateForTest(42);
    threadInfo->SetThreadName(WStr("Test Thread"));
    ASSERT_EQ(threadInfo->GetProfileThreadId(), "42");
}

TEST(ManagedThreadInfoTest, CheckGetProfileThreadName)
{
    auto threadInfo = ManagedThreadInfo::CreateForTest(1);
    ASSERT_EQ(threadInfo->GetProfileThreadName(), "");
}

TEST(ManagedThreadInfoTest, CheckGetProfileThreadNameWithSetThreadName)
{
    auto threadInfo = ManagedThreadInfo::CreateForTest(1);
    threadInfo->SetThreadName(WStr("Test Thread"));
    ASSERT_EQ(threadInfo->GetProfileThreadName(), "Test Thread");
}

#if defined(_WINDOWS) && defined(_WIN64)
namespace
{
    class BlockingStackCollector : public Windows64BitStackFramesCollector
    {
    public:
        using Windows64BitStackFramesCollector::Windows64BitStackFramesCollector;
        std::function<void()> Walk;
        std::atomic<int> ResumeAttempts{0};

        StackSnapshotResultBuffer* CollectStackSampleImplementation(ManagedThreadInfo*, uint32_t* hr, bool) override
        {
            Walk();
            *hr = E_ABORT;
            return GetStackSnapshotResult();
        }

        void ResumeTargetThreadIfRequiredImplementation(ManagedThreadInfo* thread, bool suspended, uint32_t* hr) override
        {
            Windows64BitStackFramesCollector::ResumeTargetThreadIfRequiredImplementation(thread, suspended, hr);
            EXPECT_EQ(*hr, S_OK);
            ++ResumeAttempts;
        }
    };
}

class WindowsManagedThreadInfoTest : public testing::Test
{
protected:
    class MockThreadAPI : public ManagedThreadInfo::ThreadAPI
    {
    public:
        MOCK_METHOD(DWORD, Suspend, (HANDLE), (const, override));
        MOCK_METHOD(DWORD, Resume, (HANDLE), (const, override));
        MOCK_METHOD(BOOL, GetContext, (HANDLE, CONTEXT*), (const, override));
    };

    testing::StrictMock<MockThreadAPI> Api;
    std::shared_ptr<ManagedThreadInfo> Thread{new ManagedThreadInfo(1, nullptr, Api)};
    HANDLE Handle{nullptr};

    void SetUp() override
    {
        // The mock never suspends a real thread; give ScopedHandle a valid handle to own.
        Handle = ::CreateEventW(nullptr, FALSE, FALSE, nullptr);
        ASSERT_NE(Handle, nullptr);
        Thread->SetOsInfo(1, Handle);
    }

    void ExpectSuspend(BOOL contextResult = TRUE)
    {
        // One suspend is already held by someone else.
        EXPECT_CALL(Api, Suspend(Handle)).WillOnce(testing::Return(1u));
        EXPECT_CALL(Api, GetContext(Handle, testing::_)).WillOnce(testing::Return(contextResult));
    }

    void ExpectResume()
    {
        EXPECT_CALL(Api, Resume(Handle)).WillOnce(testing::Return(2u));
    }
};

TEST_F(WindowsManagedThreadInfoTest, SamplerBalancesItsSuspend)
{
    testing::InSequence order;
    ExpectSuspend();
    ExpectResume();

    ASSERT_TRUE(Thread->Suspend());
    EXPECT_EQ(Thread->Resume(), S_OK);
}

TEST_F(WindowsManagedThreadInfoTest, SamplerDoesNotResumeAgainAfterWatchdog)
{
    using namespace std::chrono_literals;

    testing::NiceMock<MockProfilerInfo> profilerInfo;
    testing::NiceMock<MockConfiguration> config;
    ON_CALL(config, IsWallTimeProfilingEnabled()).WillByDefault(testing::Return(true));
    ON_CALL(config, WalltimeThreadsThreshold()).WillByDefault(testing::Return(1));
    ON_CALL(config, CpuWallTimeSamplingRate()).WillByDefault(testing::Return(10ms));

    ManagedThreadList threads{nullptr};
    ASSERT_TRUE(threads.RegisterThread(Thread));
    threads.GetOrCreate(2); // Give LoopNext a second entry so it can return the first.
    ManagedThreadList hotspots{nullptr};

    std::promise<void> watchdogResumed;
    auto watchdogResume = watchdogResumed.get_future();
    std::promise<void> walkFinished;
    auto walkDone = walkFinished.get_future();
    CallstackProvider callstacks{MemoryResourceManager::GetDefault()};
    BlockingStackCollector collector{&profilerInfo, &config, &callstacks};
    collector.Walk = [&]
    {
        EXPECT_EQ(watchdogResume.wait_for(10s), std::future_status::ready);
        std::shared_ptr<ManagedThreadInfo> removed;
        EXPECT_TRUE(threads.UnregisterThread(Thread->GetClrThreadId(), removed));
        walkFinished.set_value();
    };

    testing::InSequence order;
    ExpectSuspend();
    EXPECT_CALL(Api, Resume(Handle)).WillOnce([&](HANDLE)
    {
        watchdogResumed.set_value();
        return 2u;
    });

    ThreadsCpuManager cpuManager;
    MetricsRegistry metrics;
    StackSamplerLoopManager manager{&profilerInfo, nullptr, nullptr, &cpuManager, &collector, metrics, &config};
    StackSamplerLoop sampler{&profilerInfo, &config, &collector, &manager, &cpuManager,
                             &threads, &hotspots, nullptr, nullptr, metrics};
    manager.SetStackSamplerLoop(&sampler);
    ASSERT_TRUE(manager.Start());
    ASSERT_TRUE(sampler.Start());
    EXPECT_EQ(walkDone.wait_for(15s), std::future_status::ready);
    EXPECT_TRUE(sampler.Stop());
    EXPECT_TRUE(manager.Stop());
    EXPECT_EQ(collector.ResumeAttempts.load(), 2); // Both cleanup paths ran, but only one called Win32.
}

TEST_F(WindowsManagedThreadInfoTest, FailedResumeLeavesTheSuspendForCleanup)
{
    testing::InSequence order;
    ExpectSuspend();
    EXPECT_CALL(Api, Resume(Handle)).WillOnce([](HANDLE)
    {
        ::SetLastError(ERROR_GEN_FAILURE);
        return static_cast<DWORD>(-1);
    });
    ExpectResume();

    ASSERT_TRUE(Thread->Suspend());
    EXPECT_EQ(Thread->Resume(), HRESULT_FROM_WIN32(ERROR_GEN_FAILURE));
    EXPECT_EQ(Thread->Resume(), S_OK);
    EXPECT_EQ(Thread->Resume(), S_OK); // No third Win32 call.
}

TEST_F(WindowsManagedThreadInfoTest, FailedGetContextRollsBackItsSuspend)
{
    testing::InSequence order;
    ExpectSuspend(FALSE);
    ExpectResume();

    EXPECT_FALSE(Thread->Suspend());
}
#endif

TEST(ManagedThreadInfoTest, ShouldDisableSignalProfilingOnlyForNet8FinalizerOnLinuxArm64)
{
    using ::testing::Return;

    testing::NiceMock<MockConfiguration> cpuOnlyConfig;
    EXPECT_CALL(cpuOnlyConfig, IsCpuProfilingEnabled()).WillRepeatedly(Return(true));
    EXPECT_CALL(cpuOnlyConfig, IsWallTimeProfilingEnabled()).WillRepeatedly(Return(false));

    testing::NiceMock<MockConfiguration> wallTimeOnlyConfig;
    EXPECT_CALL(wallTimeOnlyConfig, IsCpuProfilingEnabled()).WillRepeatedly(Return(false));
    EXPECT_CALL(wallTimeOnlyConfig, IsWallTimeProfilingEnabled()).WillRepeatedly(Return(true));

    testing::NiceMock<MockConfiguration> nonSignalConfig;
    EXPECT_CALL(nonSignalConfig, IsCpuProfilingEnabled()).WillRepeatedly(Return(false));
    EXPECT_CALL(nonSignalConfig, IsWallTimeProfilingEnabled()).WillRepeatedly(Return(false));

    RuntimeInfoHelper net6(6, 0, false);
    RuntimeInfoHelper net7(7, 0, false);
    RuntimeInfoHelper net8(8, 0, false);
    RuntimeInfoHelper net9(9, 0, false);
    RuntimeInfoHelper net10(10, 0, false);
    RuntimeInfoHelper net11(11, 0, false);
    RuntimeInfoHelper net48(4, 8, true);
    RuntimeInfoHelper fakeFramework8(8, 0, true);

    const auto finalizerName = WStr(".NET Finalizer");

    EXPECT_TRUE(CorProfilerCallback::ShouldDisableSignalProfiling(&cpuOnlyConfig, net8.GetRuntimeInfo(), finalizerName, true));
    EXPECT_TRUE(CorProfilerCallback::ShouldDisableSignalProfiling(&wallTimeOnlyConfig, net8.GetRuntimeInfo(), finalizerName, true));

    EXPECT_FALSE(CorProfilerCallback::ShouldDisableSignalProfiling(&nonSignalConfig, net8.GetRuntimeInfo(), finalizerName, true));
    EXPECT_FALSE(CorProfilerCallback::ShouldDisableSignalProfiling(nullptr, net8.GetRuntimeInfo(), finalizerName, true));
    EXPECT_FALSE(CorProfilerCallback::ShouldDisableSignalProfiling(&cpuOnlyConfig, nullptr, finalizerName, true));
    EXPECT_FALSE(CorProfilerCallback::ShouldDisableSignalProfiling(&cpuOnlyConfig, net8.GetRuntimeInfo(), finalizerName, false));

    EXPECT_FALSE(CorProfilerCallback::ShouldDisableSignalProfiling(&cpuOnlyConfig, net6.GetRuntimeInfo(), finalizerName, true));
    EXPECT_FALSE(CorProfilerCallback::ShouldDisableSignalProfiling(&cpuOnlyConfig, net7.GetRuntimeInfo(), finalizerName, true));
    EXPECT_FALSE(CorProfilerCallback::ShouldDisableSignalProfiling(&cpuOnlyConfig, net9.GetRuntimeInfo(), finalizerName, true));
    EXPECT_FALSE(CorProfilerCallback::ShouldDisableSignalProfiling(&cpuOnlyConfig, net10.GetRuntimeInfo(), finalizerName, true));
    EXPECT_FALSE(CorProfilerCallback::ShouldDisableSignalProfiling(&cpuOnlyConfig, net11.GetRuntimeInfo(), finalizerName, true));
    EXPECT_FALSE(CorProfilerCallback::ShouldDisableSignalProfiling(&cpuOnlyConfig, net48.GetRuntimeInfo(), finalizerName, true));
    EXPECT_FALSE(CorProfilerCallback::ShouldDisableSignalProfiling(&cpuOnlyConfig, fakeFramework8.GetRuntimeInfo(), finalizerName, true));

    EXPECT_FALSE(CorProfilerCallback::ShouldDisableSignalProfiling(&cpuOnlyConfig, net8.GetRuntimeInfo(), WStr(".NET TP Worker"), true));
    EXPECT_FALSE(CorProfilerCallback::ShouldDisableSignalProfiling(&cpuOnlyConfig, net8.GetRuntimeInfo(), WStr(""), true));
    EXPECT_FALSE(CorProfilerCallback::ShouldDisableSignalProfiling(&cpuOnlyConfig, net8.GetRuntimeInfo(), WStr("Finalizer"), true));
}

#ifdef LINUX
TEST(ManagedThreadInfoTest, DisableSignalProfilingPreventsInterruption)
{
    auto threadInfo = ManagedThreadInfo::CreateForTest(1);
    EXPECT_FALSE(threadInfo->IsSignalProfilingDisabled());
    EXPECT_TRUE(threadInfo->CanBeInterrupted());

    volatile int sharedMem = 0;
    threadInfo->SetSharedMemory(&sharedMem);
    EXPECT_FALSE(threadInfo->CanBeInterrupted());

    threadInfo->SetSharedMemory(nullptr);
    EXPECT_TRUE(threadInfo->CanBeInterrupted());

    threadInfo->DisableSignalProfiling();
    EXPECT_TRUE(threadInfo->IsSignalProfilingDisabled());
    EXPECT_FALSE(threadInfo->CanBeInterrupted());

    threadInfo->SetSharedMemory(&sharedMem);
    EXPECT_FALSE(threadInfo->CanBeInterrupted());

    threadInfo->SetSharedMemory(nullptr);
    EXPECT_FALSE(threadInfo->CanBeInterrupted());
}

TEST(ManagedThreadInfoTest, TimerCreateCpuProfilerSkipsSignalDisabledThread)
{
    using namespace std::chrono_literals;
    using ::testing::Return;

    auto* signalManager = ProfilerSignalManager::Get(SIGPROF);
    ASSERT_NE(signalManager, nullptr);
    auto savedSignalState = signalManager->SaveState();
    signalManager->Reset();
    on_leave
    {
        signalManager->RestoreState(savedSignalState);
    };

    testing::NiceMock<MockConfiguration> mockConfiguration;
    EXPECT_CALL(mockConfiguration, GetCpuProfilingInterval()).WillRepeatedly(Return(10ms));

    ManagedThreadList managedThreadList(nullptr);
    auto preExistingDisabledThread = managedThreadList.GetOrCreate(1);
    preExistingDisabledThread->DisableSignalProfiling();
    managedThreadList.SetThreadOsInfo(1, OpSysTools::GetThreadId(), HANDLE());

    MetricsRegistry metricsRegistry;
    TimerCreateCpuProfiler cpuProfiler(
        &mockConfiguration,
        signalManager,
        &managedThreadList,
        nullptr,
        metricsRegistry,
        nullptr,
        nullptr);

    ASSERT_TRUE(cpuProfiler.Start());
    EXPECT_EQ(preExistingDisabledThread->GetTimerId(), -1);

    auto registeredDisabledThread = std::make_shared<ManagedThreadInfo>(2, nullptr);
    registeredDisabledThread->SetOsInfo(OpSysTools::GetThreadId(), HANDLE());
    registeredDisabledThread->DisableSignalProfiling();

    cpuProfiler.RegisterThread(registeredDisabledThread);
    EXPECT_EQ(registeredDisabledThread->GetTimerId(), -1);

    ASSERT_TRUE(cpuProfiler.Stop());
}
#endif
