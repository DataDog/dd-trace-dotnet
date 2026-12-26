// Unless explicitly stated otherwise all files in this repository are licensed under the Apache 2 License.
// This product includes software developed at Datadog (https://www.datadoghq.com/). Copyright 2022 Datadog, Inc.

#ifdef LINUX

#include "profiler/src/ProfilerEngine/Datadog.Profiler.Native.Linux/LibrariesInfoCache.h"
#include "profiler/src/ProfilerEngine/Datadog.Profiler.Native.Linux/LinuxStackFramesCollector.h"
#include "profiler/src/ProfilerEngine/Datadog.Profiler.Native.Linux/ProfilerSignalManager.h"

#ifdef ARM64
#include "HybridUnwinder.h"
#include "ManagedCodeCache.h"
#include "MockProfilerInfo.h"
#else
#include "Backtrace2Unwinder.h"
#endif
#include "CallstackProvider.h"
#include "ManagedThreadInfo.h"
#include "MemoryResourceManager.h"
#include "OpSysTools.h"
#include "ScopeFinalizer.h"
#include "StackSnapshotResultBuffer.h"

#include "ProfilerMockedInterface.h"


#include "gtest/gtest-death-test.h"
#include "gtest/gtest.h"

#include <condition_variable>
#include <future>
#include <mutex>
#include <signal.h>
#include <sys/syscall.h>
#include <thread>
#include <unistd.h>
#define _GNU_SOURCE
#include <dlfcn.h>

#define UNW_LOCAL_ONLY
#include <libunwind.h>

using namespace std::literals;
using ::testing::Return;

// This global variable and function are use defined/declared for the test only
// In production, those symbols will be defined in the Wrapper library
unsigned long long inside_wrapped_functions = 0;
extern "C" unsigned long long dd_inside_wrapped_functions()
{
    return inside_wrapped_functions;
}

extern "C" void (*volatile dd_notify_libraries_cache_update)() = nullptr;

#define ASSERT_DURATION_LE(secs, stmt)                                            \
    {                                                                             \
        std::promise<bool> completed;                                             \
        auto stmt_future = completed.get_future();                                \
        auto _dd_timeoutThread = std::thread([&](std::promise<bool>& completed) { \
            stmt;                                                                 \
            completed.set_value(true);                                            \
        },                                                                        \
                                             std::ref(completed));                \
                                                                                  \
        if (stmt_future.wait_for(secs) == std::future_status::timeout)            \
        {                                                                         \
            StopTest();                                                           \
            _dd_timeoutThread.join();                                             \
            GTEST_FATAL_FAILURE_("       timed out (> " #secs                     \
                                 " seconds). Check code for infinite loops");     \
        }                                                                         \
        else                                                                      \
        {                                                                         \
            _dd_timeoutThread.join();                                             \
        }                                                                         \
    }

class SignalHandlerForTest
{
public:
    SignalHandlerForTest()
    {
        _forwardCall = false;
        _handlerType = 0;
        EXPECT_EQ(sigaction(SIGUSR1, nullptr, &_oldAction), 0);
    }

    ~SignalHandlerForTest()
    {
        EXPECT_EQ(sigaction(SIGUSR1, &_oldAction, nullptr), 0);
        _forwardCall = false;
        _oldAction = {};
    }

    void InstallSignalHandler(int handlerType, std::function<void()>&& callback, bool forwardCall = false)
    {
        _handlerType = handlerType;
        _forwardCall = forwardCall;
        _callback = std::move(callback);

        struct sigaction action;
        action.sa_flags = _handlerType;
        if (_handlerType == SA_SIGINFO)
        {
            action.sa_sigaction = SignalHandlerForTest::Handler2;
        }
        else
        {
            action.sa_handler = SignalHandlerForTest::Handler;
        }
        EXPECT_EQ(sigaction(SIGUSR1, &action, &_oldAction), 0) << "Unable to setup Test handler.";
    }

    static std::unique_ptr<SignalHandlerForTest> _instance;

private:
    static void Handler(int code)
    {
        EXPECT_NE(_instance.get(), nullptr) << "Static instance of SignalHandlerForTest is not set";
        _instance->HandleSignal(code, nullptr, nullptr);
    }

    static void Handler2(int code, siginfo_t* info, void* context)
    {
        EXPECT_NE(_instance.get(), nullptr) << "Static instance of SignalHandlerForTest is not set";
        _instance->HandleSignal(code, info, context);
    }

    void HandleSignal(int code, siginfo_t* info, void* context)
    {
        _callback();
        if (_forwardCall)
        {
            if ((_oldAction.sa_flags & SA_SIGINFO) == 0)
            {
                _oldAction.sa_handler(code);
            }
            else
            {
                _oldAction.sa_sigaction(code, info, context);
            }
        }
    }

    bool _forwardCall;
    struct sigaction _oldAction;
    int _handlerType;
    std::function<void()> _callback;
};

std::unique_ptr<SignalHandlerForTest> SignalHandlerForTest::_instance = nullptr;

class LinuxStackFramesCollectorFixture : public ::testing::Test
{
public:
    LinuxStackFramesCollectorFixture() = default;

    void SetUp() override
    {
        // save the default action to ensure that each tests
        // starts with it.
        sigaction(SIGUSR1, nullptr, &_oldAction);

        _isStopped = false;

        _stopWorker = false;
        _workerThread = std::make_unique<WorkerThread>(_stopWorker);

#ifdef ARM64
        _pMockProfilerInfo = std::make_unique<testing::NiceMock<MockProfilerInfo>>();
        _pManagedCodeCache = std::make_unique<ManagedCodeCache>(_pMockProfilerInfo.get(), _metricsRegistry);
        ASSERT_TRUE(_pManagedCodeCache->Initialize());
        _pUnwinder = std::make_unique<HybridUnwinder>(_pManagedCodeCache.get());
#else
        _pUnwinder = std::make_unique<Backtrace2Unwinder>();
#endif

        ResetCallbackState();

        _processId = OpSysTools::GetProcId();
        SignalHandlerForTest::_instance = std::make_unique<SignalHandlerForTest>();
        inside_wrapped_functions = 0;

        _librariesInfoCache = std::make_unique<LibrariesInfoCache>(&_configuration, MemoryResourceManager::GetDefault(), _metricsRegistry);
        _librariesInfoCache->Start();
    }

    void TearDown() override
    {
        StopTest();
        _workerThread.reset();

        GetSignalManager()->Reset();

        SignalHandlerForTest::_instance.reset();
        sigaction(SIGUSR1, &_oldAction, nullptr);
        inside_wrapped_functions = 0;
        _librariesInfoCache->Stop();
        _librariesInfoCache.reset();
        _pUnwinder.reset();
#ifdef ARM64
        _pManagedCodeCache.reset();
        _pMockProfilerInfo.reset();
#endif
    }

    void StopTest()
    {
        if (_isStopped)
            return;

        _isStopped = true;
        _stopWorker = true;
    }

    static void SimulateInsideWrappedFunctions()
    {
        inside_wrapped_functions = 1; // do not profile
    }

    void SendSignal()
    {
        ResetCallbackState();
        EXPECT_EQ(syscall(SYS_tgkill, _processId, _workerThread->GetThreadId(), SIGUSR1), 0) << "Unable to send signal to thread";
    }

    void InstallHandler(int handlerType = 0, bool chain = false)
    {
        SignalHandlerForTest::_instance->InstallSignalHandler(
            handlerType, [this]() { _callbackCalledPromise.set_value(); }, chain);
    }

    bool WasCallbackCalled()
    {
        return _callbackCalledFuture.wait_for(100ms) != std::future_status::timeout;
    }

    void ResetCallbackState()
    {
        std::promise<void>().swap(_callbackCalledPromise);
        _callbackCalledFuture = _callbackCalledPromise.get_future();
    }

    ManagedThreadInfo* GetWorkerThreadInfo()
    {
        return _workerThread->GetThreadInfo();
    }

    void ValidateCallstack(const Callstack& callstack)
    {
        // Disable this check due to flackyness
        // Libunwind randomly fails with unw_backtrace2 (from a signal handler)
        // but unw_backtrace
        // Keep this for now for documentation.
#if 0
        const auto& expectedCallstack = _workerThread->GetExpectedCallStack();

        const auto expectedNbFrames = expectedCallstack.Size();
        const auto collectedNbFrames = callstack.Size();

        EXPECT_GE(expectedNbFrames, 2);
        EXPECT_GE(collectedNbFrames, 2);

        auto callstackView = callstack.Data();
        auto expectedCallstackView = expectedCallstack.Data();

        EXPECT_EQ(callstackView[collectedNbFrames - 1], expectedCallstackView[expectedNbFrames - 1]);
        EXPECT_EQ(callstackView[collectedNbFrames - 2], expectedCallstackView[expectedNbFrames - 2]);
#endif
    }

    static ProfilerSignalManager* GetSignalManager()
    {
        return ProfilerSignalManager::Get(SIGUSR1);
    }

    static LinuxStackFramesCollector CreateStackFramesCollector(ProfilerSignalManager* signalManager, IConfiguration* configuration, CallstackProvider* p, MetricsRegistry& metricsRegistry, IUnwinder* pUnwinder)
    {
        return LinuxStackFramesCollector(signalManager, configuration, p, metricsRegistry, pUnwinder);
    }

    IUnwinder* GetUnwinder()
    {
        return _pUnwinder.get();
    }

private:
    class WorkerThread
    {
    public:
        WorkerThread(const std::atomic<bool>& stopWorker) :
            _stopWorker(stopWorker),
            _workerThreadIdPromise(),
            _workerThreadIdFuture{_workerThreadIdPromise.get_future()},
            _callstack{shared::span<std::uintptr_t>(_framesBuffer.data(), _framesBuffer.size())},
            _threadInfo(std::make_shared<ManagedThreadInfo>((ThreadID)0, nullptr))

        {
            _worker = std::thread(&WorkerThread::Work, this);
            InitializeThreadInfo();
        }

        ~WorkerThread()
        {
            _worker.join();
        }

        pid_t GetThreadId()
        {
            return _workerThreadIdFuture.get();
        }

        const Callstack& GetExpectedCallStack() const
        {
            return _callstack;
        }

        ManagedThreadInfo* GetThreadInfo()
        {
            return _threadInfo.get();
        }

    private:
        void Work()
        {
            ManagedThreadInfo::CurrentThreadInfo = _threadInfo;
            // Get the callstack
            auto buffer = _callstack.AsSpan();
            auto nb = unw_backtrace((void**)buffer.data(), buffer.size());
            _callstack.SetCount(nb);

            _workerThreadIdPromise.set_value(OpSysTools::GetThreadId());
            while (!_stopWorker.load())
            {
                // do nothing
            }
        }

        void InitializeThreadInfo()
        {
            _threadInfo->SetOsInfo((DWORD)GetThreadId(), (HANDLE)0);

            pthread_attr_t attr;
            if (pthread_getattr_np(pthread_self(), &attr) == 0)
            {
                void* stackAddr;
                size_t stackSize;
                if (pthread_attr_getstack(&attr, &stackAddr, &stackSize) == 0)
                {
                    auto stackBase = reinterpret_cast<std::uintptr_t>(stackAddr);
                    auto stackEnd = stackBase + stackSize;
                    _threadInfo->SetStackBounds(stackBase, stackEnd);
                }
                pthread_attr_destroy(&attr);
            }
        }

        const std::atomic<bool>& _stopWorker;
        std::promise<pid_t> _workerThreadIdPromise;
        std::shared_future<pid_t> _workerThreadIdFuture;
        std::thread _worker;
        static constexpr std::uint8_t MaxFrames = 20;
        std::array<std::uintptr_t, MaxFrames> _framesBuffer;
        Callstack _callstack;
        std::shared_ptr<ManagedThreadInfo> _threadInfo;
    };

    bool _isStopped;
    struct sigaction _oldAction;
    pid_t _processId;
    std::atomic<bool> _stopWorker;
    std::promise<void> _callbackCalledPromise;
    std::future<void> _callbackCalledFuture;
    std::unique_ptr<WorkerThread> _workerThread;
    testing::NiceMock<MockConfiguration> _configuration;
    MetricsRegistry _metricsRegistry;
    std::unique_ptr<LibrariesInfoCache> _librariesInfoCache;
#ifdef ARM64
    std::unique_ptr<testing::NiceMock<MockProfilerInfo>> _pMockProfilerInfo;
    std::unique_ptr<ManagedCodeCache> _pManagedCodeCache;
#endif
    std::unique_ptr<IUnwinder> _pUnwinder;
};


TEST_F(LinuxStackFramesCollectorFixture, CheckSamplingThreadCollectCallStack)
{
    auto* signalManager = GetSignalManager();

    testing::NiceMock<MockConfiguration> configuration;

    CallstackProvider p(MemoryResourceManager::GetDefault());
    MetricsRegistry metricsRegistry;
    auto collector = CreateStackFramesCollector(signalManager, &configuration, &p, metricsRegistry, GetUnwinder());

    auto* threadInfo = GetWorkerThreadInfo();

    std::uint32_t hr;
    StackSnapshotResultBuffer* buffer;

    collector.PrepareForNextCollection();
    ASSERT_DURATION_LE(100ms, buffer = collector.CollectStackSample(threadInfo, &hr));
    EXPECT_EQ(hr, S_OK);

    auto callstack = buffer->GetCallstack();

    ValidateCallstack(callstack);
}

TEST_F(LinuxStackFramesCollectorFixture, CheckSamplingThreadCollectCallStackWithOldWay)
{
    auto* signalManager = GetSignalManager();

    testing::NiceMock<MockConfiguration> configuration;

    CallstackProvider p(MemoryResourceManager::GetDefault());
    MetricsRegistry metricsRegistry;
    auto collector = CreateStackFramesCollector(signalManager, &configuration, &p, metricsRegistry, GetUnwinder());

    auto* threadInfo = GetWorkerThreadInfo();

    std::uint32_t hr;
    StackSnapshotResultBuffer* buffer;

    collector.PrepareForNextCollection();
    ASSERT_DURATION_LE(100ms, buffer = collector.CollectStackSample(threadInfo, &hr));
    EXPECT_EQ(hr, S_OK);

    auto callstack = buffer->GetCallstack();

    ValidateCallstack(callstack);
}

TEST_F(LinuxStackFramesCollectorFixture, CheckCollectionAbortIfInPthreadCreateCall)
{
    SimulateInsideWrappedFunctions();

    auto* signalManager = GetSignalManager();

    testing::NiceMock<MockConfiguration> configuration;

    CallstackProvider p(MemoryResourceManager::GetDefault());
    MetricsRegistry metricsRegistry;
    auto collector = CreateStackFramesCollector(signalManager, &configuration, &p, metricsRegistry, GetUnwinder());

    auto* threadInfo = GetWorkerThreadInfo();

    std::uint32_t hr;
    StackSnapshotResultBuffer* buffer;

    collector.PrepareForNextCollection();
    ASSERT_DURATION_LE(100ms, buffer = collector.CollectStackSample(threadInfo, &hr));
    EXPECT_EQ(hr, E_FAIL);
    EXPECT_EQ(buffer->GetFramesCount(), 0);
}

TEST_F(LinuxStackFramesCollectorFixture, MustNotCollectIfUnknownThreadId)
{
    auto* signalManager = GetSignalManager();

    testing::NiceMock<MockConfiguration> configuration;

    CallstackProvider p(MemoryResourceManager::GetDefault());
    MetricsRegistry metricsRegistry;
    auto collector = CreateStackFramesCollector(signalManager, &configuration, &p, metricsRegistry, GetUnwinder());

    // Unknown thread
    auto threadInfo = ManagedThreadInfo((ThreadID)0, nullptr);
    threadInfo.SetOsInfo(0, (HANDLE)0);

    std::uint32_t hr;
    StackSnapshotResultBuffer* buffer;
    collector.PrepareForNextCollection();
    ASSERT_DURATION_LE(100ms, buffer = collector.CollectStackSample(&threadInfo, &hr));

    EXPECT_EQ(hr, E_FAIL);
    EXPECT_EQ(buffer->GetFramesCount(), 0);
}

TEST_F(LinuxStackFramesCollectorFixture, CheckProfilerSignalHandlerIsRestoredIfAnotherHandlerReplacedIt)
{
    // 1st setup the signal handler
    auto* signalManager = GetSignalManager();

    testing::NiceMock<MockConfiguration> configuration;

    CallstackProvider p(MemoryResourceManager::GetDefault());
    MetricsRegistry metricsRegistry;
    auto collector = CreateStackFramesCollector(signalManager, &configuration, &p, metricsRegistry, GetUnwinder());

    // Validate the profiler is working correctly
    auto* threadInfo = GetWorkerThreadInfo();

    std::uint32_t hr;
    StackSnapshotResultBuffer* buffer;

    collector.PrepareForNextCollection();

    ASSERT_DURATION_LE(100ms, buffer = collector.CollectStackSample(threadInfo, &hr));
    EXPECT_EQ(hr, S_OK);

    auto callstack = buffer->GetCallstack();

    ValidateCallstack(callstack);

    // 2nd install test handler
    InstallHandler();

    // The profiler must not work
    collector.PrepareForNextCollection();
    ASSERT_DURATION_LE(3s, buffer = collector.CollectStackSample(threadInfo, &hr));
    EXPECT_EQ(hr, E_FAIL);

    // .. but the other handler yes
    EXPECT_TRUE(WasCallbackCalled());

    // Reset to validate that the profiler will not call the test handler
    ResetCallbackState();
    collector.PrepareForNextCollection();
    ASSERT_DURATION_LE(100ms, buffer = collector.CollectStackSample(threadInfo, &hr));
    EXPECT_EQ(hr, S_OK);

    callstack = buffer->GetCallstack();

    ValidateCallstack(callstack);

    // now the custmer handler must not work
    EXPECT_FALSE(WasCallbackCalled());

    SendSignal();
    EXPECT_TRUE(WasCallbackCalled());
}

TEST_F(LinuxStackFramesCollectorFixture, CheckProfilerHandlerIsInstalledCorrectlyIfSignalWasAlreadyInstalled)
{
    // 1st installed the test handler
    InstallHandler(SA_SIGINFO);

    // validate it's working
    SendSignal();
    EXPECT_TRUE(WasCallbackCalled()) << "Test handler was not called.";

    // Reset to validate that the profiler will not call the test handler
    ResetCallbackState();

    // 2nd install profiler handler
    auto* signalManager = GetSignalManager();

    testing::NiceMock<MockConfiguration> configuration;

    CallstackProvider p(MemoryResourceManager::GetDefault());
    MetricsRegistry metricsRegistry;
    auto collector = CreateStackFramesCollector(signalManager, &configuration, &p, metricsRegistry, GetUnwinder());

    std::uint32_t hr;
    StackSnapshotResultBuffer* buffer;
    auto* threadInfo = GetWorkerThreadInfo();

    // validate it's working
    collector.PrepareForNextCollection();
    ASSERT_DURATION_LE(100ms, buffer = collector.CollectStackSample(threadInfo, &hr));

    EXPECT_EQ(hr, S_OK);

    auto callstack = buffer->GetCallstack();

    ValidateCallstack(callstack);

    EXPECT_FALSE(WasCallbackCalled()) << "Test handler was called.";

    // 3rd check Test handler still working
    SendSignal();
    EXPECT_TRUE(WasCallbackCalled()) << "Test handler was not called.";
}

TEST_F(LinuxStackFramesCollectorFixture, CheckProfilerHandlerIsInstalledCorrectlyIfSignalWasAlreadyInstalled2)
{
    // 1st installed the test handler
    InstallHandler();

    // validate it's working
    SendSignal();
    EXPECT_TRUE(WasCallbackCalled()) << "Test handler was not called.";

    // Reset to validate that the profiler will not call the test handler
    ResetCallbackState();

    // 2nd install profiler handler
    auto* signalManager = GetSignalManager();

    testing::NiceMock<MockConfiguration> configuration;

    CallstackProvider p(MemoryResourceManager::GetDefault());
    MetricsRegistry metricsRegistry;
    auto collector = CreateStackFramesCollector(signalManager, &configuration, &p, metricsRegistry, GetUnwinder());

    std::uint32_t hr;
    StackSnapshotResultBuffer* buffer;
    auto* threadInfo = GetWorkerThreadInfo();

    // validate it's working
    collector.PrepareForNextCollection();
    ASSERT_DURATION_LE(100ms, buffer = collector.CollectStackSample(threadInfo, &hr));

    EXPECT_EQ(hr, S_OK);

    auto callstack = buffer->GetCallstack();

    ValidateCallstack(callstack);

    EXPECT_FALSE(WasCallbackCalled()) << "Test handler was called.";

    // 3rd check Test handler still working
    SendSignal();
    EXPECT_TRUE(WasCallbackCalled()) << "Test handler was not called.";
}

TEST_F(LinuxStackFramesCollectorFixture, CheckProfilerHandlerIsInstalledCorrectlyIfSignalWasAlreadyInstalledOnDifferentHandler)
{
    // 1st installed Test handler
    InstallHandler(SA_SIGINFO);

    // validate it's
    SendSignal();
    EXPECT_TRUE(WasCallbackCalled()) << "Test handler was not called.";

    // Reset to validate that the profiler will not call the Test handler
    ResetCallbackState();

    // 2nd install profiler handler
    auto* signalManager = GetSignalManager();

    testing::NiceMock<MockConfiguration> configuration;

    CallstackProvider p(MemoryResourceManager::GetDefault());
    MetricsRegistry metricsRegistry;
    auto collector = CreateStackFramesCollector(signalManager, &configuration, &p, metricsRegistry, GetUnwinder());

    std::uint32_t hr;
    StackSnapshotResultBuffer* buffer;

    auto* threadInfo = GetWorkerThreadInfo();

    // validate it's working
    collector.PrepareForNextCollection();
    ASSERT_DURATION_LE(100ms, buffer = collector.CollectStackSample(threadInfo, &hr));

    EXPECT_EQ(hr, S_OK);

    auto callstack = buffer->GetCallstack();

    ValidateCallstack(callstack);

    EXPECT_FALSE(WasCallbackCalled());

    // 3rd check Test handler still working
    SendSignal();
    EXPECT_TRUE(WasCallbackCalled()) << "Test handler was not called.";
}

TEST_F(LinuxStackFramesCollectorFixture, CheckNoCrashIfPreviousHandlerWasMarkedAsIgnored)
{
    testing::FLAGS_gtest_death_test_style = "threadsafe";

    struct sigaction currentAction;
    EXPECT_EQ(sigaction(SIGUSR1, nullptr, &currentAction), 0) << "Unable to get current action.";
    currentAction.sa_handler = SIG_IGN;
    EXPECT_EQ(sigaction(SIGUSR1, &currentAction, nullptr), 0) << "Unable to update the current action with SIG_IGN handler";

    // create collector to setup profiler signal handler
    auto* signalManager = GetSignalManager();

    testing::NiceMock<MockConfiguration> configuration;

    CallstackProvider p(MemoryResourceManager::GetDefault());
    MetricsRegistry metricsRegistry;
    auto collector = CreateStackFramesCollector(signalManager, &configuration, &p, metricsRegistry, GetUnwinder());

    EXPECT_EQ(sigaction(SIGUSR1, nullptr, &currentAction), 0) << "Unable to get current action.";
    EXPECT_NE(currentAction.sa_handler, SIG_DFL);
    EXPECT_NE(currentAction.sa_handler, SIG_IGN);

    SendSignal();
    // Use _exit so the death-test child skips parent GMock atexit leak verification
    EXPECT_EXIT(_exit(WasCallbackCalled() ? 1 : 0), testing::ExitedWithCode(0), "");
}

TEST_F(LinuxStackFramesCollectorFixture, CheckThatProfilerHandlerAndOtherHandlerStopCallingEachOther)
{
    // 1st setup the other handler so the profiler get a pointer to it
    InstallHandler(SA_SIGINFO);

    // 2nd setup the signal handler (which will points to the custom handler)
    auto* signalManager = GetSignalManager();

    testing::NiceMock<MockConfiguration> configuration;

    CallstackProvider p(MemoryResourceManager::GetDefault());
    MetricsRegistry metricsRegistry;
    auto collector = CreateStackFramesCollector(signalManager, &configuration, &p, metricsRegistry, GetUnwinder());

    // 3rd now point to the profiler handler
    InstallHandler(SA_SIGINFO, true);

    // Validate the profiler is still working correctly
    auto* threadInfo = GetWorkerThreadInfo();

    std::uint32_t hr;
    StackSnapshotResultBuffer* buffer;
    collector.PrepareForNextCollection();
    ASSERT_DURATION_LE(100ms, buffer = collector.CollectStackSample(threadInfo, &hr));

    EXPECT_EQ(hr, S_OK);
    auto callstack = buffer->GetCallstack();
    ValidateCallstack(callstack);

    SendSignal();
    // here I do not know if the stack collection was done
    EXPECT_TRUE(WasCallbackCalled()) << "Test handler was not called.";
}

TEST_F(LinuxStackFramesCollectorFixture, CheckNoCrashIfNoPreviousHandlerInstalled)
{
    testing::FLAGS_gtest_death_test_style = "threadsafe";

    struct sigaction currentAction;
    EXPECT_EQ(sigaction(SIGUSR1, nullptr, &currentAction), 0) << "Unable to get current action.";
    EXPECT_EQ(currentAction.sa_handler, SIG_DFL) << "Current handler is not the default one";

    // create collector to setup profiler signal handler
    auto* signalManager = GetSignalManager();

    testing::NiceMock<MockConfiguration> configuration;

    CallstackProvider p(MemoryResourceManager::GetDefault());
    MetricsRegistry metricsRegistry;
    auto collector = CreateStackFramesCollector(signalManager, &configuration, &p, metricsRegistry, GetUnwinder());

    EXPECT_EQ(sigaction(SIGUSR1, nullptr, &currentAction), 0) << "Unable to get current action.";
    EXPECT_NE(currentAction.sa_handler, SIG_DFL);
    EXPECT_NE(currentAction.sa_handler, SIG_IGN);

    SendSignal();
    // Use _exit so the death-test child skips parent GMock atexit leak verification
    EXPECT_EXIT(_exit(WasCallbackCalled() ? 1 : 0), testing::ExitedWithCode(0), "");
}

TEST_F(LinuxStackFramesCollectorFixture, CheckTheProfilerStopWorkingIfSignalHandlerKeepsChanging)
{
    auto* signalManager = GetSignalManager();

    testing::NiceMock<MockConfiguration> configuration;

    CallstackProvider p(MemoryResourceManager::GetDefault());
    MetricsRegistry metricsRegistry;
    auto collector = CreateStackFramesCollector(signalManager, &configuration, &p, metricsRegistry, GetUnwinder());

    auto* threadInfo = GetWorkerThreadInfo();
    std::uint32_t hr;
    StackSnapshotResultBuffer* buffer;

    {
        collector.PrepareForNextCollection();
        // validate it's working
        ASSERT_DURATION_LE(100ms, buffer = collector.CollectStackSample(threadInfo, &hr));
        EXPECT_EQ(hr, S_OK);

        auto callstack = buffer->GetCallstack();
        ValidateCallstack(callstack);
    }

    InstallHandler(SA_SIGINFO);

    {
        // profiler handler was replaced, so the signal will be lost and we will return after 2s
        collector.PrepareForNextCollection();
        ASSERT_DURATION_LE(3s, buffer = collector.CollectStackSample(threadInfo, &hr));
        EXPECT_EQ(hr, E_FAIL);

        // At this point, the profiler restored its handler, ensure it's working as expected
        collector.PrepareForNextCollection();
        ASSERT_DURATION_LE(100ms, buffer = collector.CollectStackSample(threadInfo, &hr));
        EXPECT_EQ(hr, S_OK);
    }

    // replace the handler again
    ResetCallbackState();
    InstallHandler(SA_SIGINFO);

    {
        // profiler handler was replaced, so the signal will be lost and we will return after 2s
        collector.PrepareForNextCollection();
        ASSERT_DURATION_LE(3s, buffer = collector.CollectStackSample(threadInfo, &hr));
        EXPECT_EQ(hr, E_FAIL);

        ResetCallbackState();

        // At this point, we stop restoring the profiler signal handler and stop profiling
        collector.PrepareForNextCollection();
        ASSERT_DURATION_LE(100ms, buffer = collector.CollectStackSample(threadInfo, &hr));
        EXPECT_EQ(hr, E_FAIL);
    }
}

TEST_F(LinuxStackFramesCollectorFixture, AllowSelfCollectWhenSignalProfilingDisabled)
{
    auto* signalManager = GetSignalManager();
    testing::NiceMock<MockConfiguration> configuration;

    CallstackProvider p(MemoryResourceManager::GetDefault());
    MetricsRegistry metricsRegistry;
    auto collector = CreateStackFramesCollector(signalManager, &configuration, &p, metricsRegistry, GetUnwinder());

    // Install a custom SIGUSR1 handler after collector setup so any SIGUSR1 sent would trigger WasCallbackCalled().
    InstallHandler(SA_SIGINFO);

    // Self-collection (synchronous unwinding on the current thread, e.g. ExceptionsProvider) must still work.
    auto selfThreadInfo = ManagedThreadInfo::CreateForTest(OpSysTools::GetThreadId());
    pthread_attr_t attr;
    if (pthread_getattr_np(pthread_self(), &attr) == 0)
    {
        void* stackAddr = nullptr;
        size_t stackSize = 0;
        if (pthread_attr_getstack(&attr, &stackAddr, &stackSize) == 0)
        {
            auto stackBase = reinterpret_cast<std::uintptr_t>(stackAddr);
            selfThreadInfo->SetStackBounds(stackBase, stackBase + stackSize);
        }
        pthread_attr_destroy(&attr);
    }
    selfThreadInfo->DisableSignalProfiling();

    std::uint32_t hr = E_FAIL;
    collector.PrepareForNextCollection();
    auto* buffer = collector.CollectStackSample(selfThreadInfo.get(), &hr);
    EXPECT_EQ(hr, S_OK);
    EXPECT_GT(buffer->GetFramesCount(), 0);
    EXPECT_FALSE(WasCallbackCalled());
}

TEST_F(LinuxStackFramesCollectorFixture, ConsecutiveCollectionsCompleteWithoutLostWakeups)
{
    auto* signalManager = GetSignalManager();
    testing::NiceMock<MockConfiguration> configuration;

    CallstackProvider p(MemoryResourceManager::GetDefault());
    MetricsRegistry metricsRegistry;
    auto collector = CreateStackFramesCollector(signalManager, &configuration, &p, metricsRegistry, GetUnwinder());

    auto* threadInfo = GetWorkerThreadInfo();

    constexpr int Iterations = 500;
    ASSERT_DURATION_LE(5s, {
        for (int i = 0; i < Iterations; ++i)
        {
            std::uint32_t hr = E_FAIL;
            collector.PrepareForNextCollection();
            auto* buffer = collector.CollectStackSample(threadInfo, &hr);
            EXPECT_EQ(hr, S_OK) << "Sample failed at iteration " << i;
            EXPECT_NE(buffer, nullptr);
        }
    });
}

TEST_F(LinuxStackFramesCollectorFixture, DoesNotDeadlockWhenSamplerThreadReceivesSigUsr1DuringCollection)
{
    auto* signalManager = GetSignalManager();
    testing::NiceMock<MockConfiguration> configuration;

    CallstackProvider p(MemoryResourceManager::GetDefault());
    MetricsRegistry metricsRegistry;
    auto collector = CreateStackFramesCollector(signalManager, &configuration, &p, metricsRegistry, GetUnwinder());

    // Target a dead/non-existent OS thread ID so SendSignal fails and logs while the walk is active,
    // widening the window where a mutex-based implementation holds s_stackWalkInProgressMutex with
    // s_pInstanceCurrentlyStackWalking != nullptr, alongside real collections against the live worker.
    auto missingThread = ManagedThreadInfo((ThreadID)0, nullptr);
    missingThread.SetOsInfo(99999999, (HANDLE)0);
    auto* workerInfo = GetWorkerThreadInfo();

    const auto runCollections = [&]() {
        const auto pid = OpSysTools::GetProcId();
        const auto samplerTid = OpSysTools::GetThreadId();
        std::atomic<bool> stopBombarding{false};

        std::thread sigUsr1Sender([&]() {
            while (!stopBombarding.load(std::memory_order_relaxed))
            {
                syscall(SYS_tgkill, pid, samplerTid, SIGUSR1);
            }
        });

        on_leave
        {
            stopBombarding.store(true, std::memory_order_relaxed);
            if (sigUsr1Sender.joinable())
            {
                sigUsr1Sender.join();
            }
        };

        for (int i = 0; i < 30; ++i)
        {
            std::uint32_t hr = S_OK;
            collector.PrepareForNextCollection();
            collector.CollectStackSample(&missingThread, &hr);
            EXPECT_EQ(hr, E_FAIL);

            collector.PrepareForNextCollection();
            auto* buffer = collector.CollectStackSample(workerInfo, &hr);
            EXPECT_EQ(hr, S_OK) << "Sample failed at iteration " << i;
            EXPECT_NE(buffer, nullptr);
        }
    };

    // Run in a subprocess with its own kernel alarm so a self-deadlock terminates the child
    // instead of hanging the parent test runner on thread join.
    testing::FLAGS_gtest_death_test_style = "threadsafe";
    EXPECT_EXIT(
        {
            alarm(20);
            runCollections();
            _exit(testing::Test::HasFailure() ? 1 : 0);
        },
        testing::ExitedWithCode(0), "");
}

TEST_F(LinuxStackFramesCollectorFixture, SignalAfterCollectorDestructionIsIgnoredSafely)
{
    auto* signalManager = GetSignalManager();
    testing::NiceMock<MockConfiguration> configuration;

    CallstackProvider p(MemoryResourceManager::GetDefault());
    MetricsRegistry metricsRegistry;
    auto* workerInfo = GetWorkerThreadInfo();

    {
        auto collector = CreateStackFramesCollector(signalManager, &configuration, &p, metricsRegistry, GetUnwinder());
        std::uint32_t hr = E_FAIL;
        collector.PrepareForNextCollection();
        auto* buffer = collector.CollectStackSample(workerInfo, &hr);
        EXPECT_EQ(hr, S_OK);
        EXPECT_NE(buffer, nullptr);
    }

    // Deliver SIGUSR1 to both the worker thread and the current thread after the collector
    // has been destroyed; the static slot is Idle so the handler must ignore both safely.
    const auto pid = OpSysTools::GetProcId();
    EXPECT_EQ(syscall(SYS_tgkill, pid, workerInfo->GetOsThreadId(), SIGUSR1), 0);
    EXPECT_EQ(syscall(SYS_tgkill, pid, OpSysTools::GetThreadId(), SIGUSR1), 0);

    // A subsequent collector instance must reuse the static handshake cleanly.
    auto nextCollector = CreateStackFramesCollector(signalManager, &configuration, &p, metricsRegistry, GetUnwinder());
    std::uint32_t hr = E_FAIL;
    nextCollector.PrepareForNextCollection();
    auto* buffer = nextCollector.CollectStackSample(workerInfo, &hr);
    EXPECT_EQ(hr, S_OK);
    EXPECT_NE(buffer, nullptr);
}

#endif
