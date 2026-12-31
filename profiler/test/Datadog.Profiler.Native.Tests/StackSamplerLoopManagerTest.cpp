// Unless explicitly stated otherwise all files in this repository are licensed under the Apache 2 License.
// This product includes software developed at Datadog (https://www.datadoghq.com/). Copyright 2022 Datadog, Inc.

#include <atomic>
#include <future>

#include "gmock/gmock.h"
#include "gtest/gtest.h"

#include "CallstackProvider.h"
#include "CorProfilerCallback.h"
#include "IThreadsCpuManager.h"
#include "ManagedThreadList.h"
#include "MemoryResourceManager.h"
#include "MetricsRegistry.h"
#include "MockProfilerInfo.h"
#include "ProfilerMockedInterface.h"
#include "ScopeFinalizer.h"
#include "StackFramesCollectorBase.h"
#include "StackSamplerLoop.h"
#include "StackSamplerLoopManager.h"
#include "ThreadsCpuManager.h"

using namespace std::chrono_literals;
using ::testing::Return;

// These tests cover the fix for a shutdown-time SEGV in StackSamplerLoop::CodeHotspotIteration():
// StackSamplerLoop used to be a private implementation detail owned and started/stopped by
// StackSamplerLoopManager via an ad hoc, asynchronous sequence (started from inside a freshly-
// spawned watcher thread, with no synchronization back to the caller). If CorProfilerCallback::
// Shutdown()'s early, explicit Stop() call raced ahead of that async start, it silently no-opped
// (StackSamplerLoop's one-shot ServiceBase CAS guard rejected it), and the sampler thread went on
// to start anyway - running unsupervised, after shutdown had already begun destroying the
// ManagedThreadList instances it depends on.
//
// The fix promotes StackSamplerLoop to its own independently-registered IService, so
// CorProfilerCallback's existing, already-correct StartServices()/StopServices() forward/reverse
// loops govern its lifecycle directly instead of relying on StackSamplerLoopManager to get an
// internal call sequence right by hand. These tests exercise that lifecycle directly, without
// needing a full CorProfilerCallback.

class StackSamplerLoopTestAccess
{
public:
    static bool IsLoopThreadPublished(StackSamplerLoop const& loop)
    {
        return loop._pLoopThread != nullptr;
    }

    static std::unique_ptr<std::thread> SpawnUnpublishedMainLoop(
        StackSamplerLoop& loop,
        std::promise<void> loopReadyPromise,
        std::future<void> loopThreadPublished)
    {
        return std::make_unique<std::thread>(
            [&loop, promise = std::move(loopReadyPromise), published = std::move(loopThreadPublished)]() mutable {
                loop.MainLoop(std::move(promise), std::move(published));
            });
    }

    static void PublishLoopThread(
        StackSamplerLoop& loop,
        std::unique_ptr<std::thread> loopThread,
        std::promise<void>& loopThreadPublishedPromise)
    {
        loop._pLoopThread = std::move(loopThread);
        loopThreadPublishedPromise.set_value();
    }

    static void RequestShutdownAndRelease(
        StackSamplerLoop& loop,
        std::promise<void>& loopThreadPublishedPromise)
    {
        loop._shutdownRequested = true;
        loopThreadPublishedPromise.set_value();
    }

    static bool StopPublishedMainLoop(StackSamplerLoop& loop)
    {
        return loop.StopImpl();
    }
};

namespace
{
    // Wall-time/CPU profiling are disabled in every test below, so StackSamplerLoop's background
    // thread never selects a target thread to sample - CollectOneThreadStackSample() (the only
    // place that would dereference the StackFramesCollectorBase*/collector pointers) is never
    // reached. That makes it safe to pass nullptr for those collector-related dependencies here;
    // this test is about start/stop lifecycle ordering, not stack-walking.
    void StubOutSamplingConfig(MockConfiguration& config)
    {
        ON_CALL(config, IsWallTimeProfilingEnabled()).WillByDefault(Return(false));
        ON_CALL(config, IsCpuProfilingEnabled()).WillByDefault(Return(false));
        ON_CALL(config, IsInternalMetricsEnabled()).WillByDefault(Return(false));
        ON_CALL(config, WalltimeThreadsThreshold()).WillByDefault(Return(0));
        ON_CALL(config, CpuThreadsThreshold()).WillByDefault(Return(0));
        ON_CALL(config, CodeHotspotsThreadsThreshold()).WillByDefault(Return(0));
        // Avoid a tight busy-spin in StackSamplerLoop::MainLoop() (OpSysTools::Sleep(0ns)) between
        // the Start() and Stop() calls each test issues.
        ON_CALL(config, CpuWallTimeSamplingRate()).WillByDefault(Return(std::chrono::milliseconds(50)));
    }

    void ConfigureImmediateWallTimeSampling(
        MockConfiguration& config,
        MockProfilerInfo& profilerInfo,
        ManagedThreadList& managedThreadList)
    {
        StubOutSamplingConfig(config);
        ON_CALL(config, IsWallTimeProfilingEnabled()).WillByDefault(Return(true));
        ON_CALL(config, WalltimeThreadsThreshold()).WillByDefault(Return(1));
        ON_CALL(config, CpuWallTimeSamplingRate()).WillByDefault(Return(0ns));

        auto targetThread = std::make_shared<ManagedThreadInfo>(1, &profilerInfo);
#ifdef _WINDOWS
        HANDLE osThreadHandle = ::CreateEventW(nullptr, FALSE, FALSE, nullptr);
        ASSERT_NE(osThreadHandle, nullptr);
#else
        HANDLE osThreadHandle = reinterpret_cast<HANDLE>(1);
#endif
        targetThread->SetOsInfo(1, osThreadHandle); // ManagedThreadInfo takes ownership via ScopedHandle.
        ASSERT_TRUE(managedThreadList.RegisterThread(targetThread));
        managedThreadList.GetOrCreate(2); // LoopNext needs a second entry to return the first.
    }

    class SignalingThreadsCpuManager : public IThreadsCpuManager
    {
    public:
        explicit SignalingThreadsCpuManager(std::promise<void>& mappedPromise) :
            _mappedPromise{mappedPromise}
        {
        }

        void Map(DWORD threadOSId, const WCHAR* name) override
        {
            _inner.Map(threadOSId, name);
            if (!_signaled.exchange(true))
            {
                _mappedPromise.set_value();
            }
        }

        void LogCpuTimes() override
        {
            _inner.LogCpuTimes();
        }

        size_t GetMemorySize() const override
        {
            return _inner.GetMemorySize();
        }

        void LogMemoryBreakdown() const override
        {
            _inner.LogMemoryBreakdown();
        }

    private:
        ThreadsCpuManager _inner;
        std::promise<void>& _mappedPromise;
        std::atomic<bool> _signaled{false};
    };

    class FirstSampleSignalingCollector : public StackFramesCollectorBase
    {
    public:
        FirstSampleSignalingCollector(
            IConfiguration const* configuration,
            CallstackProvider* callstackProvider,
            std::promise<void>& firstSamplePromise) :
            StackFramesCollectorBase(configuration, callstackProvider),
            _firstSamplePromise{firstSamplePromise}
        {
        }

        void SetStackSamplerLoop(StackSamplerLoop const* loop)
        {
            _pLoop = loop;
        }

        bool WasLoopThreadPublishedOnFirstSample() const
        {
            return _wasLoopThreadPublishedOnFirstSample.load();
        }

    protected:
        StackSnapshotResultBuffer* CollectStackSampleImplementation(
            ManagedThreadInfo* pThreadInfo,
            uint32_t* pHR,
            bool selfCollect) override
        {
            if (!_signaled.exchange(true))
            {
                if (_pLoop != nullptr)
                {
                    _wasLoopThreadPublishedOnFirstSample.store(
                        StackSamplerLoopTestAccess::IsLoopThreadPublished(*_pLoop));
                }

                _firstSamplePromise.set_value();
            }

            *pHR = S_OK;
            return GetStackSnapshotResult();
        }

    private:
        std::promise<void>& _firstSamplePromise;
        StackSamplerLoop const* _pLoop{nullptr};
        std::atomic<bool> _signaled{false};
        std::atomic<bool> _wasLoopThreadPublishedOnFirstSample{false};
    };
}

TEST(StackSamplerLoopManagerTest, StartFailsCleanlyWhenStackSamplerLoopWasNeverWiredIn)
{
    testing::NiceMock<MockProfilerInfo> profilerInfo;
    testing::NiceMock<MockConfiguration> config;
    ThreadsCpuManager threadsCpuManager;
    MetricsRegistry metricsRegistry;

    StackSamplerLoopManager manager(
        &profilerInfo, nullptr /*clrLifetime*/,
        &threadsCpuManager, nullptr /*stackFramesCollector*/, metricsRegistry, &config);

    // SetStackSamplerLoop() is deliberately never called. Before the fix, a mistake like this
    // (e.g. dropping the wiring call in a future refactor of CorProfilerCallback::
    // InitializeServices()) would let RunWatcher() spawn a watcher thread that immediately
    // dereferences a null StackSamplerLoop* - a SIGSEGV on every single startup. StartImpl()'s
    // safety-net check must turn that into a clean, logged Start() failure instead.
    ASSERT_FALSE(manager.Start());
    ASSERT_FALSE(manager.IsStarted());
}

// A zero watcher start timeout means "do not wait for the watcher thread": Start() must fail without
// creating it. This is what the integration tests rely on to reach the delayed-start failure path
// deterministically - a small-but-nonzero timeout would race the readiness handshake (SCP-1413).
TEST(StackSamplerLoopManagerTest, StartFailsWithoutWaitingWhenWatcherStartTimeoutIsZero)
{
    testing::NiceMock<MockProfilerInfo> profilerInfo;
    testing::NiceMock<MockConfiguration> config;
    StubOutSamplingConfig(config);
    config.WatcherStartTimeout = 0ms;

    ThreadsCpuManager threadsCpuManager;
    ManagedThreadList managedThreadList(nullptr);
    ManagedThreadList codeHotspotThreadList(nullptr);
    MetricsRegistry metricsRegistry;

    StackSamplerLoopManager manager(
        &profilerInfo, nullptr, &threadsCpuManager, nullptr, metricsRegistry, &config);

    StackSamplerLoop stackSamplerLoop(
        &profilerInfo, &config, nullptr, &manager, &threadsCpuManager,
        &managedThreadList, &codeHotspotThreadList, nullptr, nullptr, metricsRegistry);

    // wired in correctly, so this is not the StartFailsCleanlyWhenStackSamplerLoopWasNeverWiredIn case
    manager.SetStackSamplerLoop(&stackSamplerLoop);

    ASSERT_FALSE(manager.Start());
    ASSERT_FALSE(manager.IsStarted());
}

TEST(StackSamplerLoopManagerTest, StackSamplerLoopStartsAndStopsIndependentlyOfTheManager)
{
    testing::NiceMock<MockProfilerInfo> profilerInfo;
    testing::NiceMock<MockConfiguration> config;
    StubOutSamplingConfig(config);

    ThreadsCpuManager threadsCpuManager;
    ManagedThreadList managedThreadList(nullptr);
    ManagedThreadList codeHotspotThreadList(nullptr);
    MetricsRegistry metricsRegistry;

    // The manager is only constructed here because StackSamplerLoop's constructor requires a
    // StackSamplerLoopManager* to notify - it is never Start()ed. Being able to Start()/Stop() the
    // sampler on its own, without the manager's watcher running at all, is exactly the
    // independence this fix is meant to provide (previously, StackSamplerLoop had no lifecycle of
    // its own to test - it was entirely internal to StackSamplerLoopManager).
    StackSamplerLoopManager manager(
        &profilerInfo, nullptr, &threadsCpuManager, nullptr, metricsRegistry, &config);

    StackSamplerLoop stackSamplerLoop(
        &profilerInfo, &config, nullptr /*stackFramesCollector*/, &manager,
        &threadsCpuManager, &managedThreadList, &codeHotspotThreadList,
        nullptr /*wallTimeCollector*/, nullptr /*cpuTimeCollector*/, metricsRegistry);

    ASSERT_TRUE(stackSamplerLoop.Start());
    ASSERT_TRUE(stackSamplerLoop.IsStarted());
    ASSERT_TRUE(stackSamplerLoop.Stop());
    ASSERT_FALSE(stackSamplerLoop.IsStarted());
}

TEST(StackSamplerLoopManagerTest, FullLifecycleMatchesStartServicesAndStopServicesOrdering)
{
    testing::NiceMock<MockProfilerInfo> profilerInfo;
    testing::NiceMock<MockConfiguration> config;
    StubOutSamplingConfig(config);

    ThreadsCpuManager threadsCpuManager;
    ManagedThreadList managedThreadList(nullptr);
    ManagedThreadList codeHotspotThreadList(nullptr);
    MetricsRegistry metricsRegistry;

    StackSamplerLoopManager manager(
        &profilerInfo, nullptr, &threadsCpuManager, nullptr, metricsRegistry, &config);

    StackSamplerLoop stackSamplerLoop(
        &profilerInfo, &config, nullptr, &manager, &threadsCpuManager,
        &managedThreadList, &codeHotspotThreadList, nullptr, nullptr, metricsRegistry);

    manager.SetStackSamplerLoop(&stackSamplerLoop);

    // Mirrors CorProfilerCallback::InitializeServices()'s registration order and
    // StartServices()'s plain forward loop: StackSamplerLoopManager is registered (and thus
    // started) before StackSamplerLoop.
    //
    // manager.Start() spawns the watcher thread and blocks - via a std::promise/std::future
    // handshake bounded by IConfiguration::GetWatcherStartTimeout() (2s by default, configurable via
    // DD_INTERNAL_PROFILING_WATCHER_START_TIMEOUT) -
    // until that thread actually signals it's running, not merely constructed. If that
    // synchronization were broken (e.g. reverted to a bare std::make_unique<std::thread>(...)
    // with no wait), this call would still "succeed" as far as the type system is concerned; what
    // a bug there would actually produce is either this assertion failing once the watcher never
    // signals and the 2s timeout elapses, or a flaky downstream failure under scheduler
    // contention - which is exactly the class of bug that caused the original crash. A clean,
    // prompt pass here is the signal that the handshake is intact.
    ASSERT_TRUE(manager.Start());

    // StackSamplerLoop::Start() is no longer triggered asynchronously from inside the watcher
    // thread - it's called directly, synchronously, by whoever starts the services in sequence
    // (StartServices() in production, this test here). That's the structural fix: there is no
    // longer an async gap in which a Stop() call could race ahead of it.
    ASSERT_TRUE(stackSamplerLoop.Start());
    ASSERT_TRUE(stackSamplerLoop.IsStarted());

    // Mirrors StopServices()'s existing REVERSE loop: StackSamplerLoop (registered later) is
    // stopped before StackSamplerLoopManager (registered earlier). This keeps the watcher alive
    // while the sampler's background thread is being joined (preserving the deadlock-rescue
    // behavior), and guarantees the sampler is fully stopped before anything it depends on
    // (ManagedThreadList/CodeHotspotsThreadList, both registered even earlier in production) can
    // be destroyed.
    ASSERT_TRUE(stackSamplerLoop.Stop());
    ASSERT_FALSE(stackSamplerLoop.IsStarted());

    ASSERT_TRUE(manager.Stop());
    ASSERT_FALSE(manager.IsStarted());
}

TEST(StackSamplerLoopManagerTest, FirstSampleRunsAfterLoopThreadIsPublished)
{
    testing::NiceMock<MockProfilerInfo> profilerInfo;
    testing::NiceMock<MockConfiguration> config;
    ThreadsCpuManager threadsCpuManager;
    ManagedThreadList managedThreadList(nullptr);
    ManagedThreadList codeHotspotThreadList(nullptr);
    MetricsRegistry metricsRegistry;

    ASSERT_NO_FATAL_FAILURE(
        ConfigureImmediateWallTimeSampling(config, profilerInfo, managedThreadList));

    std::promise<void> firstSamplePromise;
    std::future<void> firstSampleFuture = firstSamplePromise.get_future();
    CallstackProvider callstackProvider(MemoryResourceManager::GetDefault());
    FirstSampleSignalingCollector collector(&config, &callstackProvider, firstSamplePromise);

    StackSamplerLoopManager manager(
        &profilerInfo, nullptr, &threadsCpuManager, &collector, metricsRegistry, &config);

    StackSamplerLoop stackSamplerLoop(
        &profilerInfo, &config, &collector, &manager, &threadsCpuManager,
        &managedThreadList, &codeHotspotThreadList, nullptr, nullptr, metricsRegistry);

    collector.SetStackSamplerLoop(&stackSamplerLoop);
    manager.SetStackSamplerLoop(&stackSamplerLoop);

    ASSERT_TRUE(manager.Start());
    ASSERT_TRUE(stackSamplerLoop.Start());

    EXPECT_EQ(firstSampleFuture.wait_for(10s), std::future_status::ready);
    EXPECT_TRUE(collector.WasLoopThreadPublishedOnFirstSample());

    ASSERT_TRUE(stackSamplerLoop.Stop());
    ASSERT_TRUE(manager.Stop());
}

TEST(StackSamplerLoopManagerTest, MainLoopBlocksSamplingUntilLoopThreadIsPublished)
{
    testing::NiceMock<MockProfilerInfo> profilerInfo;
    testing::NiceMock<MockConfiguration> config;
    ThreadsCpuManager watcherCpuManager;
    std::promise<void> samplerMappedPromise;
    std::future<void> samplerMappedFuture = samplerMappedPromise.get_future();
    SignalingThreadsCpuManager samplerCpuManager(samplerMappedPromise);
    ManagedThreadList managedThreadList(nullptr);
    ManagedThreadList codeHotspotThreadList(nullptr);
    MetricsRegistry metricsRegistry;

    ASSERT_NO_FATAL_FAILURE(
        ConfigureImmediateWallTimeSampling(config, profilerInfo, managedThreadList));

    std::promise<void> firstSamplePromise;
    std::future<void> firstSampleFuture = firstSamplePromise.get_future();
    CallstackProvider callstackProvider(MemoryResourceManager::GetDefault());
    FirstSampleSignalingCollector collector(&config, &callstackProvider, firstSamplePromise);

    StackSamplerLoopManager manager(
        &profilerInfo, nullptr, &watcherCpuManager, &collector, metricsRegistry, &config);

    StackSamplerLoop stackSamplerLoop(
        &profilerInfo, &config, &collector, &manager, &samplerCpuManager,
        &managedThreadList, &codeHotspotThreadList, nullptr, nullptr, metricsRegistry);

    collector.SetStackSamplerLoop(&stackSamplerLoop);
    manager.SetStackSamplerLoop(&stackSamplerLoop);

    ASSERT_TRUE(manager.Start());

    std::promise<void> loopReadyPromise;
    std::future<void> loopReadyFuture = loopReadyPromise.get_future();
    std::promise<void> loopThreadPublishedPromise;
    bool publishedPromiseSignaled = false;

    std::unique_ptr<std::thread> unpublishedThread = StackSamplerLoopTestAccess::SpawnUnpublishedMainLoop(
        stackSamplerLoop,
        std::move(loopReadyPromise),
        loopThreadPublishedPromise.get_future());

    on_leave
    {
        if (!publishedPromiseSignaled)
        {
            StackSamplerLoopTestAccess::RequestShutdownAndRelease(stackSamplerLoop, loopThreadPublishedPromise);
        }
        if (unpublishedThread != nullptr && unpublishedThread->joinable())
        {
            unpublishedThread->join();
        }
        StackSamplerLoopTestAccess::StopPublishedMainLoop(stackSamplerLoop);
        manager.Stop();
    };

    ASSERT_EQ(loopReadyFuture.wait_for(10s), std::future_status::ready);
    ASSERT_EQ(samplerMappedFuture.wait_for(10s), std::future_status::ready);
    ASSERT_FALSE(StackSamplerLoopTestAccess::IsLoopThreadPublished(stackSamplerLoop));
    ASSERT_EQ(firstSampleFuture.wait_for(50ms), std::future_status::timeout);

    publishedPromiseSignaled = true;
    StackSamplerLoopTestAccess::PublishLoopThread(
        stackSamplerLoop,
        std::move(unpublishedThread),
        loopThreadPublishedPromise);
    ASSERT_TRUE(StackSamplerLoopTestAccess::IsLoopThreadPublished(stackSamplerLoop));

    EXPECT_EQ(firstSampleFuture.wait_for(10s), std::future_status::ready);
    EXPECT_TRUE(collector.WasLoopThreadPublishedOnFirstSample());

    ASSERT_TRUE(StackSamplerLoopTestAccess::StopPublishedMainLoop(stackSamplerLoop));
    ASSERT_TRUE(manager.Stop());
}

TEST(StackSamplerLoopManagerTest, MainLoopExitsWithoutSamplingWhenShutdownRequestedBeforePublication)
{
    testing::NiceMock<MockProfilerInfo> profilerInfo;
    testing::NiceMock<MockConfiguration> config;
    ThreadsCpuManager watcherCpuManager;
    std::promise<void> samplerMappedPromise;
    std::future<void> samplerMappedFuture = samplerMappedPromise.get_future();
    SignalingThreadsCpuManager samplerCpuManager(samplerMappedPromise);
    ManagedThreadList managedThreadList(nullptr);
    ManagedThreadList codeHotspotThreadList(nullptr);
    MetricsRegistry metricsRegistry;

    ASSERT_NO_FATAL_FAILURE(
        ConfigureImmediateWallTimeSampling(config, profilerInfo, managedThreadList));

    std::promise<void> firstSamplePromise;
    std::future<void> firstSampleFuture = firstSamplePromise.get_future();
    CallstackProvider callstackProvider(MemoryResourceManager::GetDefault());
    FirstSampleSignalingCollector collector(&config, &callstackProvider, firstSamplePromise);

    StackSamplerLoopManager manager(
        &profilerInfo, nullptr, &watcherCpuManager, &collector, metricsRegistry, &config);

    StackSamplerLoop stackSamplerLoop(
        &profilerInfo, &config, &collector, &manager, &samplerCpuManager,
        &managedThreadList, &codeHotspotThreadList, nullptr, nullptr, metricsRegistry);

    collector.SetStackSamplerLoop(&stackSamplerLoop);
    manager.SetStackSamplerLoop(&stackSamplerLoop);

    ASSERT_TRUE(manager.Start());

    std::promise<void> loopReadyPromise;
    std::future<void> loopReadyFuture = loopReadyPromise.get_future();
    std::promise<void> loopThreadPublishedPromise;
    bool publishedPromiseSignaled = false;

    std::unique_ptr<std::thread> unpublishedThread = StackSamplerLoopTestAccess::SpawnUnpublishedMainLoop(
        stackSamplerLoop,
        std::move(loopReadyPromise),
        loopThreadPublishedPromise.get_future());

    on_leave
    {
        if (!publishedPromiseSignaled)
        {
            StackSamplerLoopTestAccess::RequestShutdownAndRelease(stackSamplerLoop, loopThreadPublishedPromise);
        }
        if (unpublishedThread != nullptr && unpublishedThread->joinable())
        {
            unpublishedThread->join();
        }
        manager.Stop();
    };

    ASSERT_EQ(loopReadyFuture.wait_for(10s), std::future_status::ready);
    ASSERT_EQ(samplerMappedFuture.wait_for(10s), std::future_status::ready);
    ASSERT_FALSE(StackSamplerLoopTestAccess::IsLoopThreadPublished(stackSamplerLoop));

    publishedPromiseSignaled = true;
    StackSamplerLoopTestAccess::RequestShutdownAndRelease(stackSamplerLoop, loopThreadPublishedPromise);
    unpublishedThread->join();

    EXPECT_EQ(firstSampleFuture.wait_for(0s), std::future_status::timeout);

    ASSERT_TRUE(manager.Stop());
}

TEST(StackSamplerLoopManagerTest, NeedsStackSamplerLoopOnlyWhenWallTimeOrManualCpuEnabled)
{
    auto makeConfig = [](bool wallTime, bool cpu, CpuProfilerType cpuType) {
        auto config = std::make_unique<testing::NiceMock<MockConfiguration>>();
        ON_CALL(*config, IsWallTimeProfilingEnabled()).WillByDefault(Return(wallTime));
        ON_CALL(*config, IsCpuProfilingEnabled()).WillByDefault(Return(cpu));
        ON_CALL(*config, GetCpuProfilerType()).WillByDefault(Return(cpuType));
        return config;
    };

    EXPECT_FALSE(CorProfilerCallback::NeedsStackSamplerLoop(nullptr));

    auto disabledManual = makeConfig(false, false, CpuProfilerType::ManualCpuTime);
    EXPECT_FALSE(CorProfilerCallback::NeedsStackSamplerLoop(disabledManual.get()));

    auto manualCpuOnly = makeConfig(false, true, CpuProfilerType::ManualCpuTime);
    EXPECT_TRUE(CorProfilerCallback::NeedsStackSamplerLoop(manualCpuOnly.get()));

    auto wallTimeOnly = makeConfig(true, false, CpuProfilerType::ManualCpuTime);
    EXPECT_TRUE(CorProfilerCallback::NeedsStackSamplerLoop(wallTimeOnly.get()));

    auto wallTimeAndManualCpu = makeConfig(true, true, CpuProfilerType::ManualCpuTime);
    EXPECT_TRUE(CorProfilerCallback::NeedsStackSamplerLoop(wallTimeAndManualCpu.get()));

#ifdef LINUX
    auto disabledTimerCreate = makeConfig(false, false, CpuProfilerType::TimerCreate);
    EXPECT_FALSE(CorProfilerCallback::NeedsStackSamplerLoop(disabledTimerCreate.get()));

    auto timerCreateCpuOnly = makeConfig(false, true, CpuProfilerType::TimerCreate);
    EXPECT_FALSE(CorProfilerCallback::NeedsStackSamplerLoop(timerCreateCpuOnly.get()));

    auto wallTimeOnlyTimerCreate = makeConfig(true, false, CpuProfilerType::TimerCreate);
    EXPECT_TRUE(CorProfilerCallback::NeedsStackSamplerLoop(wallTimeOnlyTimerCreate.get()));

    auto wallTimeAndTimerCreate = makeConfig(true, true, CpuProfilerType::TimerCreate);
    EXPECT_TRUE(CorProfilerCallback::NeedsStackSamplerLoop(wallTimeAndTimerCreate.get()));
#endif
}
