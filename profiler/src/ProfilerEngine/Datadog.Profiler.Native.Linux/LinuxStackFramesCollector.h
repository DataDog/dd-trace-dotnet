// Unless explicitly stated otherwise all files in this repository are licensed under the Apache 2 License.
// This product includes software developed at Datadog (https://www.datadoghq.com/). Copyright 2022 Datadog, Inc.

#pragma once

// from dotnet coreclr includes
#include "cor.h"
#include "corprof.h"
// end

#include "CounterMetric.h"
#include "MetricsRegistry.h"
#include "StackFramesCollectorBase.h"

#include <atomic>
#include <cstdint>
#include <memory>
#include <mutex>
#include <semaphore.h>
#include <signal.h>
#include <unordered_map>

class IManagedThreadList;
class ProfilerSignalManager;
class ProfilerSignalManager;
class IConfiguration;
class CallstackProvider;
class DiscardMetrics;
class IUnwinder;

class LinuxStackFramesCollector : public StackFramesCollectorBase
{
public:
    explicit LinuxStackFramesCollector(
        ProfilerSignalManager* signalManager,
        IConfiguration const* configuration,
        CallstackProvider* callstackProvider,
        MetricsRegistry& metricsRegistry,
        IUnwinder* pUnwinder);
    ~LinuxStackFramesCollector() override;

    LinuxStackFramesCollector(LinuxStackFramesCollector const&) = delete;
    LinuxStackFramesCollector& operator=(LinuxStackFramesCollector const&) = delete;

protected:
    // Linux collector is different from Windows:
    // There is no notion to Suspend/Resume a thread and to have an external thread walk the suspended thread.
    // The thread that will call CollectStackSample(..), will send a signal to the target thread and then
    // wait until the target thread finished walking its callstack.
    // So, for ResumeThread and SuspendThread are No Ops for this collector, and we defer to the respective baseclass No-Op methods.

    StackSnapshotResultBuffer* CollectStackSampleImplementation(ManagedThreadInfo* pThreadInfo,
                                                                uint32_t* pHR,
                                                                bool selfCollect) override;

private:
    class ErrorStatistics
    {
    public:
        void Add(std::int32_t errorCode);
        void Log();

    private:
        //                 v- error code v- # of errors
        std::unordered_map<std::int32_t, std::int32_t> _stats;
    };

private:
    enum class WalkState : std::uint8_t
    {
        Idle = 0,
        WaitingForSignal = 1,
        Unwinding = 2,
        TimedOutWaiting = 3,
    };

    // Process-lifetime static storage for the signal handshake so signal handlers
    // atomically claim a generation- and thread-specific slot before dereferencing
    // any collector instance, and never touch destroyed collector or semaphore memory.
    struct SignalWalkSlot
    {
        // Encodes (generation << 34) | (WalkState << 32) | uint32_t(expectedThreadId).
        std::atomic<std::uint64_t> state{0};
        std::atomic<LinuxStackFramesCollector*> collector{nullptr};
        std::atomic<std::int32_t> lastErrorCode{0};
        sem_t semaphore{};
        std::atomic<bool> semaphoreInitialized{false};
        std::once_flag semaphoreInitOnce{};
        std::atomic<std::uint32_t> nextGeneration{0};
    };

    static constexpr std::uint32_t kGenerationMask = (1u << 30) - 1u;

    static_assert(std::atomic<std::uint64_t>::is_always_lock_free,
                  "SignalWalkSlot::state must be lock-free for async-signal-safe access");
    static_assert(sizeof(pid_t) <= sizeof(std::uint32_t),
                  "pid_t must fit in 32 bits of SignalWalkSlot::state");

    static constexpr std::uint64_t MakeWalkState(WalkState state, std::uint32_t generation, pid_t threadId) noexcept
    {
        return (static_cast<std::uint64_t>(generation & kGenerationMask) << 34) |
               (static_cast<std::uint64_t>(state) << 32) |
               static_cast<std::uint64_t>(static_cast<std::uint32_t>(threadId));
    }

    static constexpr WalkState ExtractWalkState(std::uint64_t encoded) noexcept
    {
        return static_cast<WalkState>((encoded >> 32) & 0x3u);
    }

    static constexpr std::uint32_t ExtractGeneration(std::uint64_t encoded) noexcept
    {
        return static_cast<std::uint32_t>((encoded >> 34) & kGenerationMask);
    }

    static constexpr pid_t ExtractThreadId(std::uint64_t encoded) noexcept
    {
        return static_cast<pid_t>(static_cast<std::uint32_t>(encoded & 0xFFFFFFFFu));
    }

    static void NotifyStackWalkCompleted(std::uint32_t generation, std::int32_t resultErrorCode);
    static bool ResolveAfterTimeoutOrSendFailure(std::uint32_t generation, pid_t threadId);
    static bool WaitForSemaphore(sem_t* semaphore, std::chrono::seconds timeout);
    static void WaitForSemaphoreUninterruptible(sem_t* semaphore);
    void UpdateErrorStats(std::int32_t errorCode);
    static bool ShouldLogStats();
    bool CanCollect(int32_t threadId, siginfo_t* info, void* ucontext) const;
    std::int32_t CollectStack(void* ctx);
    void MarkAsInterrupted();

    pid_t _processId;
    ProfilerSignalManager* _signalManager;


private:
    static bool CollectStackSampleSignalHandler(int sig, siginfo_t* info, void* ucontext);

    static SignalWalkSlot s_walkSlot;

    std::int32_t CollectCallStackCurrentThread(void* ctx);

    ErrorStatistics _errorStatistics;
    std::shared_ptr<CounterMetric> _samplingRequest;

    std::shared_ptr<DiscardMetrics> _discardMetrics;
    IUnwinder* _pUnwinder;
};
