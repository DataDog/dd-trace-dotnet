// Unless explicitly stated otherwise all files in this repository are licensed under the Apache 2 License.
// This product includes software developed at Datadog (https://www.datadoghq.com/). Copyright 2022 Datadog, Inc.

#include "LinuxStackFramesCollector.h"

#include <cassert>
#include <chrono>
#include <errno.h>
#include <iomanip>
// No need to add UNW_LOCAL_ONLY here, we do not call unw_backtraceXX here.
#include <libunwind.h>
#include <time.h>
#include <ucontext.h>
#include <unordered_map>

#include "CallstackProvider.h"
#include "DiscardMetrics.h"
#include "IConfiguration.h"
#include "IUnwinder.h"
#include "Log.h"
#include "ManagedThreadInfo.h"
#include "OpSysTools.h"
#include "ProfilerSignalManager.h"
#include "ScopeFinalizer.h"
#include "StackSnapshotResultBuffer.h"

using namespace std::chrono_literals;

std::atomic<LinuxStackFramesCollector*> LinuxStackFramesCollector::s_pInstanceCurrentlyStackWalking = nullptr;
std::atomic<pid_t> LinuxStackFramesCollector::s_expectedThreadId{0};

LinuxStackFramesCollector::LinuxStackFramesCollector(
    ProfilerSignalManager* signalManager,
    IConfiguration const* const configuration,
    CallstackProvider* callstackProvider,
    MetricsRegistry& metricsRegistry,
    IUnwinder* pUnwinder) :
    StackFramesCollectorBase(configuration, callstackProvider),
    _lastStackWalkErrorCode{0},
    _walkState{WalkState::Idle},
    _stackWalkSemaphore{},
    _semaphoreInitialized{false},
    _processId{OpSysTools::GetProcId()},
    _signalManager{signalManager},
    _errorStatistics{},
    _pUnwinder{pUnwinder}
{
    if (sem_init(&_stackWalkSemaphore, 0, 0) == 0)
    {
        _semaphoreInitialized = true;
    }
    else
    {
        Log::Error("LinuxStackFramesCollector: failed to initialize semaphore: ", strerror(errno));
    }

    if (_signalManager != nullptr)
    {
        _signalManager->RegisterHandler(LinuxStackFramesCollector::CollectStackSampleSignalHandler);
    }

    // For now have one metric for both walltime and cpu (naive)
    _samplingRequest = metricsRegistry.GetOrRegister<CounterMetric>("dotnet_walltime_cpu_sampling_requests");
    _discardMetrics = metricsRegistry.GetOrRegister<DiscardMetrics>("dotnet_walltime_cpu_sample_discarded");
}

LinuxStackFramesCollector::~LinuxStackFramesCollector()
{
    if (_semaphoreInitialized)
    {
        sem_destroy(&_stackWalkSemaphore);
    }

    _errorStatistics.Log();
}

bool LinuxStackFramesCollector::ShouldLogStats()
{
    static std::time_t PreviousPrintTimestamp = 0;
    static const std::int64_t TimeIntervalInSeconds = 600; // print stats every 10min

    time_t currentTime;
    time(&currentTime);

    if (currentTime == static_cast<time_t>(-1))
    {
        return false;
    }

    if (currentTime - PreviousPrintTimestamp < TimeIntervalInSeconds)
    {
        return false;
    }

    PreviousPrintTimestamp = currentTime;

    return true;
}

void LinuxStackFramesCollector::UpdateErrorStats(std::int32_t errorCode)
{
    if (Log::IsDebugEnabled())
    {
        _errorStatistics.Add(errorCode);
        if (ShouldLogStats())
        {
            _errorStatistics.Log();
        }
    }
}


StackSnapshotResultBuffer* LinuxStackFramesCollector::CollectStackSampleImplementation(ManagedThreadInfo* pThreadInfo,
                                                                                       uint32_t* pHR,
                                                                                       bool selfCollect)
{
    long errorCode;

    if (selfCollect)
    {
        // In case we are self-unwinding, we do not want to be interrupted by the signal-based profilers (walltime and cpu)
        // This will crashing in libunwind (accessing a memory area  which was unmapped)
        // This lock is acquired by the signal-based profiler (see StackSamplerLoop->StackSamplerLoopManager)
        pThreadInfo->AcquireLock();

        on_leave
        {
            pThreadInfo->ReleaseLock();
        };

        errorCode = CollectCallStackCurrentThread(nullptr);
    }
    else
    {
        if (!_semaphoreInitialized || _signalManager == nullptr || !_signalManager->IsHandlerInPlace())
        {
            *pHR = E_FAIL;
            return GetStackSnapshotResult();
        }

        const auto threadId = static_cast<::pid_t>(pThreadInfo->GetOsThreadId());

        s_pInstanceCurrentlyStackWalking.store(this, std::memory_order_relaxed);
        _walkState.store(WalkState::WaitingForSignal, std::memory_order_relaxed);
        s_expectedThreadId.store(threadId, std::memory_order_release);

        on_leave
        {
            s_expectedThreadId.store(0, std::memory_order_release);
            s_pInstanceCurrentlyStackWalking.store(nullptr, std::memory_order_release);
        };

        _samplingRequest->Incr();
        errorCode = _signalManager->SendSignal(threadId);

        if (errorCode == -1)
        {
            Log::Warn("LinuxStackFramesCollector::CollectStackSampleImplementation:"
                      " Unable to send signal USR1 to thread with threadId=",
                      threadId, ". Error code: ", strerror(errno));
            ResolveAfterTimeoutOrSendFailure();
        }
        else
        {
            bool completed = WaitForSemaphore(&_stackWalkSemaphore, 2s);
            if (!completed)
            {
                completed = ResolveAfterTimeoutOrSendFailure();
            }

            if (!completed)
            {
                _lastStackWalkErrorCode.store(E_ABORT, std::memory_order_relaxed);

                if (!_signalManager->CheckSignalHandler())
                {
                    _lastStackWalkErrorCode.store(E_FAIL, std::memory_order_relaxed);
                    Log::Info("Profiler signal handler was replaced but we failed or stopped at restoring it. We won't be able to collect callstacks.");
                    *pHR = E_FAIL;
                    return GetStackSnapshotResult();
                }
            }

            errorCode = _lastStackWalkErrorCode.load(std::memory_order_acquire);
        }
    }

    // errorCode domain values
    // * < 0 : libunwind error codes
    // * > 0 : other errors (ex: failed to create frame while walking the stack)
    // * == 0 : success
    if (errorCode < 0)
    {
        UpdateErrorStats(errorCode);
    }

    *pHR = (errorCode == 0) ? S_OK : E_FAIL;

    return GetStackSnapshotResult();
}

void LinuxStackFramesCollector::NotifyStackWalkCompleted(std::int32_t resultErrorCode)
{
    _lastStackWalkErrorCode.store(resultErrorCode, std::memory_order_release);
    _walkState.store(WalkState::Idle, std::memory_order_release);
    sem_post(&_stackWalkSemaphore);
}

bool LinuxStackFramesCollector::WaitForSemaphore(sem_t* semaphore, std::chrono::seconds timeout)
{
    struct timespec deadline;
    if (clock_gettime(CLOCK_REALTIME, &deadline) != 0)
    {
        return false;
    }

    deadline.tv_sec += timeout.count();

    while (true)
    {
        if (sem_timedwait(semaphore, &deadline) == 0)
        {
            return true;
        }

        if (errno == EINTR)
        {
            continue;
        }

        return false;
    }
}

void LinuxStackFramesCollector::WaitForSemaphoreUninterruptible(sem_t* semaphore)
{
    while (sem_wait(semaphore) == -1 && errno == EINTR)
    {
    }
}

bool LinuxStackFramesCollector::ResolveAfterTimeoutOrSendFailure()
{
    while (true)
    {
        auto expected = WalkState::WaitingForSignal;
        if (_walkState.compare_exchange_strong(expected, WalkState::Idle, std::memory_order_acq_rel, std::memory_order_acquire))
        {
            // Claimed before any signal handler started unwinding (or after a non-matching handler returned it to WaitingForSignal).
            return false;
        }

        if (expected == WalkState::Unwinding)
        {
            if (_walkState.compare_exchange_strong(expected, WalkState::TimedOutWaiting, std::memory_order_acq_rel, std::memory_order_acquire))
            {
                // A signal handler owns the walk right now and is guaranteed to call sem_post before releasing pCollector.
                WaitForSemaphoreUninterruptible(&_stackWalkSemaphore);
                return true;
            }

            // State transitioned concurrently (either back to WaitingForSignal or to Idle); re-check.
            continue;
        }

        // expected == WalkState::Idle: the handler already completed and posted the semaphore.
        WaitForSemaphoreUninterruptible(&_stackWalkSemaphore);
        return true;
    }
}

// This symbol is defined in the Datadog.Linux.ApiWrapper. It allows us to check if the thread to be profiled
// contains a frame of a function that might cause a deadlock.
extern "C" unsigned long long dd_inside_wrapped_functions() __attribute__((weak));

std::int32_t LinuxStackFramesCollector::CollectCallStackCurrentThread(void* ctx)
{
    if (dd_inside_wrapped_functions != nullptr && dd_inside_wrapped_functions() != 0)
    {
        _discardMetrics->Incr<DiscardReason::InsideWrappedFunction>();
        return E_ABORT;
    }

    try
    {
        // Collect data for TraceContext tracking:
        TryApplyTraceContextDataFromCurrentCollectionThreadToSnapshot();

        return CollectStack(ctx);
    }
    catch (...)
    {
        return E_ABORT;
    }
}

inline std::int32_t LinuxStackFramesCollector::CollectStack(void* ctx)
{
    auto& callstack = CallStack();
    std::uintptr_t stackBase = 0;
    std::uintptr_t stackEnd = 0;
    auto* threadInfo = _pCurrentCollectionThreadInfo;
    if (threadInfo)
    {
        std::tie(stackBase, stackEnd) = threadInfo->GetStackBounds();
    }
    auto count = _pUnwinder->Unwind(ctx, callstack, stackBase, stackEnd, _recorder);

    if (count == 0)
    {
        _discardMetrics->Incr<DiscardReason::EmptyBacktrace>();
        return E_FAIL;
    }

    return S_OK;
}


bool IsInSigSegvHandler(void* context)
{
    auto* ctx = reinterpret_cast<ucontext_t*>(context);

    // If SIGSEGV is part of the sigmask set, it means that the thread was executing
    // the SIGSEGV signal handler (or someone blocks SIGSEGV signal for this thread,
    // but that less likely)
    return sigismember(&(ctx->uc_sigmask), SIGSEGV) == 1;
}

bool LinuxStackFramesCollector::CanCollect(int32_t threadId, siginfo_t* info, void* context) const
{
    // This is a workaround to prevent libunwind from unwinding 2 signal frames and potentially crashing.
    // Current crash occurs in libcoreclr.so, while reading the Elf header.
    if (IsInSigSegvHandler(context))
    {
        _discardMetrics->Incr<DiscardReason::InSegvHandler>();
        return false;
    }

    auto* currentThreadInfo = _pCurrentCollectionThreadInfo;
    if (currentThreadInfo == nullptr)
    {
        _discardMetrics->Incr<DiscardReason::UnknownThread>();
        return false;
    }

    if (currentThreadInfo->GetOsThreadId() != threadId)
    {
        _discardMetrics->Incr<DiscardReason::WrongManagedThread>();
        return false;
    }

    // on OSX, processId can be equal to 0. https://sourcegraph.com/github.com/dotnet/runtime/-/blob/src/coreclr/pal/src/exception/signal.cpp?L818:5&subtree=true
    // Since the profiler does not run on OSX, we leave it like this.
    if (info->si_pid != _processId)
    {
        _discardMetrics->Incr<DiscardReason::ExternalSignal>();
        return false;
    }

    return true;
}

void LinuxStackFramesCollector::MarkAsInterrupted()
{
    auto* currentThreadInfo = _pCurrentCollectionThreadInfo;

    if (currentThreadInfo != nullptr)
    {
        currentThreadInfo->MarkAsInterrupted();
    }
}

bool LinuxStackFramesCollector::CollectStackSampleSignalHandler(int signal, siginfo_t* info, void* context)
{
    // Libunwind can overwrite the value of errno - save it beforehand and restore it at the end
    auto oldErrno = errno;

    bool success = false;

    const auto currentThreadId = OpSysTools::GetThreadId();
    if (s_expectedThreadId.load(std::memory_order_acquire) != currentThreadId)
    {
        errno = oldErrno;
        return false;
    }

    LinuxStackFramesCollector* pCollector = s_pInstanceCurrentlyStackWalking.load(std::memory_order_acquire);

    if (pCollector != nullptr)
    {
        auto expected = WalkState::WaitingForSignal;
        if (pCollector->_walkState.compare_exchange_strong(expected, WalkState::Unwinding, std::memory_order_acq_rel, std::memory_order_acquire))
        {
            pCollector->MarkAsInterrupted();

            // There can be a race:
            // The sampling thread has sent the signal and is waiting, but another SIGUSR1 signal was sent
            // by another thread and is handled before the one sent by the sampling thread.
            if (pCollector->CanCollect(currentThreadId, info, context))
            {
                // In case it's the thread we want to sample, just get its callstack
                auto errorCode = pCollector->CollectCallStackCurrentThread(context);
                pCollector->NotifyStackWalkCompleted(errorCode);
                success = true;
            }
            else
            {
                // Not our target thread/signal. Hand the slot back so the sampling thread keeps waiting
                // for the real signal, unless the sampler already timed out waiting for us.
                auto unwinding = WalkState::Unwinding;
                if (!pCollector->_walkState.compare_exchange_strong(unwinding, WalkState::WaitingForSignal, std::memory_order_acq_rel, std::memory_order_acquire))
                {
                    pCollector->_lastStackWalkErrorCode.store(E_ABORT, std::memory_order_release);
                    pCollector->_walkState.store(WalkState::Idle, std::memory_order_release);
                    sem_post(&pCollector->_stackWalkSemaphore);
                }
            }
        }
    }

    errno = oldErrno;
    return success;
}

void LinuxStackFramesCollector::ErrorStatistics::Add(std::int32_t errorCode)
{
    auto& value = _stats[errorCode];
    value++;
}

void LinuxStackFramesCollector::ErrorStatistics::Log()
{
    if (!_stats.empty())
    {
        std::stringstream ss;
        ss << std::setfill(' ') << std::setw(13) << "# occurrences"
           << " | "
           << "Error message\n";
        for (auto& errorCodeAndStats : _stats)
        {
            ss << std::setfill(' ') << std::setw(10) << errorCodeAndStats.second << "  |  " << unw_strerror(errorCodeAndStats.first) << " (" << errorCodeAndStats.first << ")\n";
        }

        Log::Info("LinuxStackFramesCollector::CollectStackSampleImplementation: The sampler thread encoutered errors in the interval\n",
                  ss.str());
        _stats.clear();
    }
}