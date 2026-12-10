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
#include "MockWindowsThread.h"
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


#if defined(_WINDOWS) && defined(_WIN64)
class WindowsManagedThreadInfoTest : public testing::Test
{
protected:
    MockWindowsThread Target;

    void SetUp() override
    {
        ASSERT_NE(Target.Handle, nullptr);
    }
};

TEST_F(WindowsManagedThreadInfoTest, ReleasesOnlyItsOwnSuspend)
{
    testing::InSequence order;
    // SuspendThread returns the previous count: someone else already holds one suspend.
    EXPECT_CALL(Target.Api, Suspend(Target.Handle)).WillOnce(testing::Return(1u));
    EXPECT_CALL(Target.Api, GetContext(Target.Handle, testing::_)).WillOnce(testing::Return(TRUE));
    ASSERT_TRUE(Target.Thread->Suspend());

    // Our suspend raised the count to two. ResumeThread reports that count before decrementing it.
    EXPECT_CALL(Target.Api, Resume(Target.Handle)).Times(1).WillOnce(testing::Return(2u));
    EXPECT_EQ(Target.Thread->Resume(), S_OK);
    ASSERT_TRUE(testing::Mock::VerifyAndClearExpectations(&Target.Api));

    EXPECT_CALL(Target.Api, Resume(Target.Handle)).Times(0);
    Target.Thread->Resume();
}

TEST_F(WindowsManagedThreadInfoTest, FailedSuspendDoesNotRequireResume)
{
    EXPECT_CALL(Target.Api, Suspend(Target.Handle)).WillOnce(testing::Return(static_cast<DWORD>(-1)));
    EXPECT_CALL(Target.Api, Resume(Target.Handle)).Times(0);

    ASSERT_FALSE(Target.Thread->Suspend());
    Target.Thread->Resume();
}

TEST_F(WindowsManagedThreadInfoTest, FailedResumeLeavesTheSuspendForCleanup)
{
    testing::InSequence order;
    EXPECT_CALL(Target.Api, Suspend(Target.Handle)).WillOnce(testing::Return(0u));
    EXPECT_CALL(Target.Api, GetContext(Target.Handle, testing::_)).WillOnce(testing::Return(TRUE));
    EXPECT_CALL(Target.Api, Resume(Target.Handle)).Times(1).WillOnce([](HANDLE)
    {
        ::SetLastError(ERROR_GEN_FAILURE);
        return static_cast<DWORD>(-1);
    });
    EXPECT_CALL(Target.Api, Resume(Target.Handle)).Times(1).WillOnce(testing::Return(1u));

    ASSERT_TRUE(Target.Thread->Suspend());
    EXPECT_EQ(Target.Thread->Resume(), HRESULT_FROM_WIN32(ERROR_GEN_FAILURE));
    EXPECT_EQ(Target.Thread->Resume(), S_OK);
    ASSERT_TRUE(testing::Mock::VerifyAndClearExpectations(&Target.Api));

    EXPECT_CALL(Target.Api, Resume(Target.Handle)).Times(0);
    Target.Thread->Resume();
}

TEST_F(WindowsManagedThreadInfoTest, FailedGetContextRollsBackItsSuspend)
{
    testing::InSequence order;
    EXPECT_CALL(Target.Api, Suspend(Target.Handle)).WillOnce(testing::Return(0u));
    EXPECT_CALL(Target.Api, GetContext(Target.Handle, testing::_)).WillOnce(testing::Return(FALSE));
    EXPECT_CALL(Target.Api, Resume(Target.Handle)).Times(1).WillOnce(testing::Return(1u));

    ASSERT_FALSE(Target.Thread->Suspend());
    ASSERT_TRUE(testing::Mock::VerifyAndClearExpectations(&Target.Api));

    EXPECT_CALL(Target.Api, Resume(Target.Handle)).Times(0);
    Target.Thread->Resume();
}

TEST_F(WindowsManagedThreadInfoTest, DoesNotResumeAgainIfWin32ReportsNoSuspends)
{
    testing::InSequence order;
    EXPECT_CALL(Target.Api, Suspend(Target.Handle)).WillOnce(testing::Return(0u));
    EXPECT_CALL(Target.Api, GetContext(Target.Handle, testing::_)).WillOnce(testing::Return(TRUE));
    ASSERT_TRUE(Target.Thread->Suspend());

    // ResumeThread returns the previous suspend count. Zero means no suspend was left to release.
    EXPECT_CALL(Target.Api, Resume(Target.Handle)).Times(1).WillOnce(testing::Return(0u));
    EXPECT_EQ(Target.Thread->Resume(), S_OK);
    ASSERT_TRUE(testing::Mock::VerifyAndClearExpectations(&Target.Api));

    EXPECT_CALL(Target.Api, Resume(Target.Handle)).Times(0);
    Target.Thread->Resume();
}

TEST_F(WindowsManagedThreadInfoTest, FailedRollbackPreservesOwnershipWhileResumeKeepsFailing)
{
    auto failResume = [](HANDLE)
    {
        ::SetLastError(ERROR_GEN_FAILURE);
        return static_cast<DWORD>(-1);
    };

    {
        testing::InSequence order;
        EXPECT_CALL(Target.Api, Suspend(Target.Handle)).Times(1).WillOnce(testing::Return(1u));
        EXPECT_CALL(Target.Api, GetContext(Target.Handle, testing::_)).Times(1).WillOnce(testing::Return(FALSE));
        EXPECT_CALL(Target.Api, Resume(Target.Handle)).Times(1).WillOnce(failResume);
        ASSERT_FALSE(Target.Thread->Suspend());
        ASSERT_TRUE(testing::Mock::VerifyAndClearExpectations(&Target.Api));
    }

    // A later sampling attempt tries ResumeThread once, does not stack another SuspendThread,
    // and preserves ownership when Windows continues to reject the resume.
    EXPECT_CALL(Target.Api, Suspend(Target.Handle)).Times(0);
    EXPECT_CALL(Target.Api, GetContext(Target.Handle, testing::_)).Times(0);
    EXPECT_CALL(Target.Api, Resume(Target.Handle)).Times(1).WillOnce(failResume);
    ASSERT_FALSE(Target.Thread->Suspend());
    ASSERT_TRUE(testing::Mock::VerifyAndClearExpectations(&Target.Api));

    EXPECT_CALL(Target.Api, Resume(Target.Handle)).Times(1).WillOnce(testing::Return(2u));
    EXPECT_EQ(Target.Thread->Resume(), S_OK);
    ASSERT_TRUE(testing::Mock::VerifyAndClearExpectations(&Target.Api));

    EXPECT_CALL(Target.Api, Resume(Target.Handle)).Times(0);
    EXPECT_EQ(Target.Thread->Resume(), S_OK);
}

TEST_F(WindowsManagedThreadInfoTest, FailedRollbackReleasesOnlyProfilerSuspendBeforeNextSample)
{
    {
        testing::InSequence order;
        // Someone else already holds one suspend; our suspend raises the count to two.
        EXPECT_CALL(Target.Api, Suspend(Target.Handle)).Times(1).WillOnce(testing::Return(1u));
        EXPECT_CALL(Target.Api, GetContext(Target.Handle, testing::_)).Times(1).WillOnce(testing::Return(FALSE));
        EXPECT_CALL(Target.Api, Resume(Target.Handle)).Times(1).WillOnce([](HANDLE)
        {
            ::SetLastError(ERROR_GEN_FAILURE);
            return static_cast<DWORD>(-1);
        });
        ASSERT_FALSE(Target.Thread->Suspend());
        ASSERT_TRUE(testing::Mock::VerifyAndClearExpectations(&Target.Api));
    }

    // The next sampling attempt releases only our outstanding increment and defers sampling.
    EXPECT_CALL(Target.Api, Suspend(Target.Handle)).Times(0);
    EXPECT_CALL(Target.Api, GetContext(Target.Handle, testing::_)).Times(0);
    EXPECT_CALL(Target.Api, Resume(Target.Handle)).Times(1).WillOnce(testing::Return(2u));
    ASSERT_FALSE(Target.Thread->Suspend());
    ASSERT_TRUE(testing::Mock::VerifyAndClearExpectations(&Target.Api));

    // Ownership is now clear, so another Resume() does not consume the external suspend.
    EXPECT_CALL(Target.Api, Resume(Target.Handle)).Times(0);
    EXPECT_EQ(Target.Thread->Resume(), S_OK);
    ASSERT_TRUE(testing::Mock::VerifyAndClearExpectations(&Target.Api));

    // Subsequent sampling works normally with 1:1 suspend/resume balance.
    {
        testing::InSequence order;
        EXPECT_CALL(Target.Api, Suspend(Target.Handle)).Times(1).WillOnce(testing::Return(1u));
        EXPECT_CALL(Target.Api, GetContext(Target.Handle, testing::_)).Times(1).WillOnce(testing::Return(TRUE));
        EXPECT_CALL(Target.Api, Resume(Target.Handle)).Times(1).WillOnce(testing::Return(2u));
        ASSERT_TRUE(Target.Thread->Suspend());
        EXPECT_EQ(Target.Thread->Resume(), S_OK);
    }
}
#endif
