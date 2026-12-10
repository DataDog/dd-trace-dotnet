// Unless explicitly stated otherwise all files in this repository are licensed under the Apache 2 License.
// This product includes software developed at Datadog (https://www.datadoghq.com/). Copyright 2022 Datadog, Inc.

#include "ManagedThreadInfo.h"
#include "shared/src/native-src/string.h"

#include <chrono>

#if defined(_WINDOWS) && defined(_WIN64)
#include "Log.h"
#endif

using namespace std::chrono_literals;

std::atomic<std::uint32_t> ManagedThreadInfo::s_nextProfilerThreadInfoId{1};
thread_local std::shared_ptr<ManagedThreadInfo> ManagedThreadInfo::CurrentThreadInfo{nullptr};

std::uint32_t ManagedThreadInfo::GenerateProfilerThreadInfoId()
{
    std::uint32_t newId = s_nextProfilerThreadInfoId.fetch_add(1);
    while (newId >= MaxProfilerThreadInfoId)
    {
        newId = s_nextProfilerThreadInfoId.compare_exchange_strong(newId, 1)
                    ? 1
                    : s_nextProfilerThreadInfoId.fetch_add(1);
    }

    return newId;
}

#if defined(_WINDOWS) && defined(_WIN64)
const ManagedThreadInfo::ThreadAPI& ManagedThreadInfo::GetDefaultThreadAPI()
{
    class Win32ThreadAPI final : public ThreadAPI
    {
    public:
        DWORD Suspend(HANDLE thread) const override { return ::SuspendThread(thread); }
        DWORD Resume(HANDLE thread) const override { return ::ResumeThread(thread); }
        BOOL GetContext(HANDLE thread, CONTEXT* context) const override { return ::GetThreadContext(thread, context); }
    };

    static const Win32ThreadAPI threadAPI;
    return threadAPI;
}

ManagedThreadInfo::ManagedThreadInfo(ThreadID clrThreadId, ICorProfilerInfo4* pCorProfilerInfo) :
    ManagedThreadInfo(clrThreadId, pCorProfilerInfo, GetDefaultThreadAPI())
{
}

ManagedThreadInfo::ManagedThreadInfo(ThreadID clrThreadId, ICorProfilerInfo4* pCorProfilerInfo, const ThreadAPI& threadAPI) :
#else
ManagedThreadInfo::ManagedThreadInfo(ThreadID clrThreadId, ICorProfilerInfo4* pCorProfilerInfo) :
#endif
    _profilerThreadInfoId{GenerateProfilerThreadInfoId()},
    _clrThreadId(clrThreadId),
    _osThreadId{0},
    _osThreadHandle{nullptr},
    _lastSampleHighPrecisionTimestamp{0ns},
    _cpuConsumption{0ms},
    _timestamp{0ns},
    _deadlockTotalCount{0},
    _deadlockInPeriodCount{0},
    _deadlockDetectionPeriod{0},
#if defined(_WINDOWS) && defined(_WIN64)
    _threadAPI{threadAPI},
#endif
    _isThreadDestroyed{false},
    _traceContext{},
#ifdef LINUX
    _sharedMemoryArea{nullptr},
    _timerId{-1},
    _isSignalProfilingDisabled{false},
#endif
    _info{pCorProfilerInfo},
    _blockingThreadId{0},
    _waitStartTimestamp{0ns},
    _contentionType{ContentionType::Unknown}
{
}

#if defined(_WINDOWS) && defined(_WIN64)
bool ManagedThreadInfo::Suspend()
{
    if (_suspendedThreadHandle != nullptr)
    {
        // A previous Resume() failed, so the profiler still owns a suspension on
        // this thread. Try once to release it and defer sampling on this pass
        // instead of stacking another suspend (do not log while it may stay suspended).
        Resume();
        return false;
    }

    auto handle = GetOsThreadHandle();
    if (_threadAPI.Suspend(handle) == static_cast<DWORD>(-1))
    {
        auto error = ::GetLastError();
        Log::Info("ManagedThreadInfo::Suspend: SuspendThread failed for OS thread ", GetOsThreadId(), ", Win32 error=", error);
        return false;
    }

    _suspendedThreadHandle = handle;

    // SuspendThread is asynchronous. GetThreadContext waits for the suspension
    // to take effect: https://devblogs.microsoft.com/oldnewthing/20150205-00/?p=44743
    CONTEXT context;
    context.ContextFlags = CONTEXT_INTEGER;
    if (_threadAPI.GetContext(handle, &context))
    {
        return true;
    }

    // This walk has not been published to the watchdog. Roll back directly.
    Resume();
    return false;
}

HRESULT ManagedThreadInfo::Resume()
{
    // No separate lock is needed: the watchdog holds _watcherActivityLock through
    // its Resume. The sampler must call NotifyCollectionEnd() before resuming a
    // published walk: it takes that same lock and clears _collectionStartNs, so
    // it either waits for the watchdog's Resume or prevents a later intervention.
    // Recovery and rollback in Suspend() run before NotifyCollectionStart(), so no walk is active.
    if (_suspendedThreadHandle == nullptr)
    {
        return S_OK;
    }

    if (_threadAPI.Resume(_suspendedThreadHandle) == static_cast<DWORD>(-1))
    {
        auto hr = HRESULT_FROM_WIN32(::GetLastError());
        return FAILED(hr) ? hr : E_FAIL;
    }

    // Zero clears stale ownership; a positive count consumed exactly one
    // suspension. Any remaining suspensions belong to someone else.
    _suspendedThreadHandle = nullptr;
    return S_OK;
}
#endif
