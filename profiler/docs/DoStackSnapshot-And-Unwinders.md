# DoStackSnapshot and stack unwinders on Linux

This document compares three ways to collect a .NET call stack on Linux:

1. CoreCLR `ICorProfilerInfo2::DoStackSnapshot` (section 1), and why it cannot run inside a
   POSIX signal handler (section 2).
2. `open-telemetry/opentelemetry-ebpf-profiler`, which unwinds native and .NET frames from the
   kernel with eBPF (section 3).
3. `Datadog.Profiler.Native.Linux`, which unwinds from `SIGPROF`/`SIGUSR1` handlers with
   `libunwind` (section 4), followed by a comparison matrix.

The follow-up design (signal-safe unwinding, `ICorProfilerInfo16` candidates, `cDAC`
evaluation) is in [SignalSafe-Unwinding-V2-Design.md](SignalSafe-Unwinding-V2-Design.md).

**Source versions.** Every symbol below was checked against:

| Repository | Commit |
| --- | --- |
| `dotnet/runtime` | [`607c73da`][rt] (`main`) |
| `open-telemetry/opentelemetry-ebpf-profiler` | [`0a250cdc`][ot] (`main`) |
| `DataDog/dd-trace-dotnet` | `master` at the time of this document |

CoreCLR paths are relative to `src/coreclr/`. Line numbers are not given because they move
often; search for the symbol name.

**Contents**

- [1. How `DoStackSnapshot` works](#1-how-dostacksnapshot-works)
- [2. Why `DoStackSnapshot` cannot run in a signal handler](#2-why-dostacksnapshot-cannot-run-in-a-signal-handler)
- [3. How `opentelemetry-ebpf-profiler` unwinds .NET](#3-how-opentelemetry-ebpf-profiler-unwinds-net)
- [4. How `Datadog.Profiler.Native.Linux` unwinds, and comparison](#4-how-datadogprofilernativelinux-unwinds-and-comparison)
- [Appendix: stack layout](#appendix-stack-layout-with-native-managed-and-explicit-frames)

---

## 1. How `DoStackSnapshot` works

### 1.1 Call flow

```mermaid
flowchart TD
    P["Profiler calls<br/>ICorProfilerInfo2::DoStackSnapshot"] --> DSS["ProfToEEInterfaceImpl::DoStackSnapshot<br/>vm/proftoeeinterfaceimpl.cpp"]
    DSS -->|"preconditions, hijack lock,<br/>optional SuspendThread"| H["DoStackSnapshotHelper<br/>PAL_TRY + SetProfilerFilterContext"]
    H --> W["ProfilerStackWalkFramesWrapper"]
    W --> SWF["Thread::StackWalkFrames<br/>vm/stackwalk.cpp"]
    SWF --> SWFX["Thread::StackWalkFramesEx"]
    SWFX --> INIT["StackFrameIterator::Init<br/>UnhijackThread, GetScanFlags"]
    INIT --> LOOP{"IsValid?"}
    LOOP -->|yes| CB["ProfilerStackWalkCallback<br/>calls the profiler callback"]
    CB --> NEXT["StackFrameIterator::Next / NextRaw"]
    NEXT --> LOOP
    LOOP -->|no| DONE["SWA_DONE / SWA_FAILED / SWA_ABORT<br/>mapped to HRESULT"]

    NEXT -->|"SFITER_FRAMELESS_METHOD"| UW["EECodeManager::UnwindStackFrame<br/>vm/eetwain.cpp"]
    UW --> VUC["Thread::VirtualUnwindCallFrame"]
    VUC -->|"RUNTIME_FUNCTION found"| RVU["RtlVirtualUnwind<br/>unwinder/amd64, unwinder/arm64<br/>OOPStackUnwinder"]
    VUC -->|"no RUNTIME_FUNCTION"| LEAF["Thread::VirtualUnwindLeafCallFrame<br/>x64: pop [RSP], arm64: LR"]
    NEXT -->|"SFITER_FRAME_FUNCTION"| FR["Frame::UpdateRegDisplay<br/>InlinedCallFrame, TransitionFrame"]
    NEXT -->|"ProcessIp"| CI["EECodeInfo::Init<br/>vm/jitinterface.cpp"]
    CI --> FCR["ExecutionManager::FindCodeRange<br/>vm/codeman.cpp"]
    FCR --> JCM["IJitManager::JitCodeToMethodInfo"]
    JCM -->|JIT| NIB["EECodeGenManager::FindMethodCode<br/>nibble map"]
    JCM -->|R2R| R2R["ReadyToRunJitManager::JitCodeToMethodInfo<br/>RUNTIME_FUNCTION binary search"]
```

The entry point is `ProfToEEInterfaceImpl::DoStackSnapshot` in
[`vm/proftoeeinterfaceimpl.cpp`][proftoee]. Its contract is `NOTHROW`, `GC_NOTRIGGER`,
`MODE_ANY`, `EE_THREAD_NOT_REQUIRED`, `DISABLED(CAN_TAKE_LOCK)` and `CANNOT_RETAKE_LOCK`. The
source comment says it plainly: the call "is allowed asynchronously, however it does take
locks".

Before it walks, `DoStackSnapshot` checks, in order:

1. `g_fEEStarted`, `CORProfilerStackSnapshotEnabled()` (`COR_PRF_ENABLE_STACK_SNAPSHOT`), and
   `infoFlags` (only `COR_PRF_SNAPSHOT_REGISTER_CONTEXT`, plus `COR_PRF_SNAPSHOT_X86_OPTIMIZED`
   on x86).
2. `IsManagedThread(pThreadToSnapshot)` and `IsGarbageCollectorFullyInitialized()`.
3. `Thread::TryAcquireHijackLock` on the target, so that no GC thread hijacks a return address
   during the walk (`CORPROF_E_STACKSNAPSHOT_UNSAFE` if it fails).
4. `ThreadSuspend::SysIsSuspendInProgress()` for cross-thread walks from a VM thread.
5. `Thread::IsInForbidSuspendRegion()` on the target (it holds the `ExecutionManager` writer
   lock or a similar region).
6. Cross-thread only: suspension (see 1.2), then `GetSafelyRedirectableThreadContext` and
   sanity checks on the context (the topmost explicit `Frame` must not be below `SP`).
7. If there is a seed context, `IsContextInManagedCode` (`ExecutionManager::IsManagedCode`):
   a seed in native code returns `CORPROF_E_STACKSNAPSHOT_UNMANAGED_CTX`.
8. Exception state: an unseeded walk during an unwind that has not reached managed code
   fails, and `TEF_InconsistentExceptionState` fails.

Then it calls `DoStackSnapshotHelper` with the flags `HANDLESKIPPEDFRAMES | FUNCTIONSONLY |
NOTIFY_ON_U2M_TRANSITIONS | THREAD_EXECUTING_MANAGED_CODE | PROFILER_DO_STACK_SNAPSHOT |
ALLOW_INVALID_OBJECTS`, plus `ALLOW_ASYNC_STACK_WALK` and `THREAD_IS_SUSPENDED` for
cross-thread walks. The call is wrapped in `AVInRuntimeImplOkayHolder`.

`DoStackSnapshotHelper` uses `PAL_TRY`/`PAL_EXCEPT` (not `EX_TRY`) to swallow access
violations from a bogus seed. If there is a seed, it calls
`Thread::SetProfilerFilterContext(pctxSeed)` before the walk and `SetProfilerFilterContext(NULL)`
after it. `ProfilerStackWalkFramesWrapper` calls `Thread::StackWalkFrames` with
`ProfilerStackWalkCallback` and maps `SWA_DONE`, `SWA_ABORT` and `SWA_FAILED` to `S_OK`,
`CORPROF_E_STACKSNAPSHOT_ABORTED` and `E_FAIL`.

`ProfilerStackWalkCallback` reports each `CrawlFrame` to the profiler. It skips exception
handling helpers and `IsNoMetadata()` methods (`DynamicMethod`/LCG), and reports a native
marker (`IsNativeMarker()`, an unmanaged-to-managed transition) with `FunctionID` 0, so the
profiler can walk the native block itself.

### 1.2 The four walk modes

| Mode | How it is selected | Seed | Stack walk flags | Linux |
| --- | --- | --- | --- | --- |
| A. Current thread, unseeded | `thread == 0` or the current thread, `pbContext == NULL` | none: `Thread::StackWalkFrames` zeroes the `CONTEXT` and `FillRegDisplay` starts from the explicit `Frame` chain (`Thread::m_pFrame`) | sync | supported |
| B. Current thread, seeded | current thread, `pbContext != NULL` | `SetProfilerFilterContext(pctxSeed)`; `StackWalkFrames` sees `GetProfilerFilterContext() != NULL` and calls `InitRegDisplay` with it. The seed must be in managed code. It is dropped when the thread is in preemptive mode (the `Frame` chain is better) | sync | supported |
| C. Cross-thread, OS-suspended | another thread, `fProfilerRequestedRuntimeSuspend == false` | `Thread::SuspendThread(TRUE)` (one try), then `GetSafelyRedirectableThreadContext` gives a default seed | `ALLOW_ASYNC_STACK_WALK \| THREAD_IS_SUSPENDED` | **compiled out**: needs `PLATFORM_SUPPORTS_SAFE_THREADSUSPEND`, which [`inc/switches.h`][switches] defines only when `!TARGET_UNIX`. On Linux this path returns `E_NOTIMPL` |
| D. Cross-thread, after `SuspendRuntime` | another thread, the profiler called `ICorProfilerInfo10::SuspendRuntime` (`ThreadSuspend::SuspendEE(SUSPEND_FOR_PROFILER)` sets `g_profControlBlock.fProfilerRequestedRuntimeSuspend`) | none unless given; threads are at GC-safe points | `ALLOW_ASYNC_STACK_WALK` only | supported |

On Linux, a sampling profiler therefore has only modes A and B (from the sampled thread
itself) and mode D (stop the world, then walk). Mode C, the usual Windows sampling model, does
not exist on Linux: the comment in [`vm/threads.h`][threadsh] (`DISABLE_THREADSUSPEND`) says
`SuspendThread` "is dangerous on non-Windows platforms, as it can lead to deadlocks".

### 1.3 `Thread::StackWalkFrames` and `StackFrameIterator`

In [`vm/stackwalk.cpp`][stackwalk]:

- `Thread::StackWalkFrames` asserts `THREAD_IS_SUSPENDED` implies `ALLOW_ASYNC_STACK_WALK`,
  builds the `REGDISPLAY` (from the profiler filter context, the debugger filter context, or a
  zeroed context), and calls `Thread::StackWalkFramesEx`.
- `Thread::StackWalkFramesEx` sets the TLS `t_pStackWalkerWalkingThread`
  (`SET_THREAD_TYPE_STACKWALKER`), runs `StackFrameIterator::Init`, then loops
  `MakeStackwalkerCallback` and `StackFrameIterator::Next`.
- `StackFrameIterator::Init` calls `pThread->UnhijackThread()` under `FEATURE_HIJACK`
  ("We can't crawl the stack of a thread that currently has a hijack pending"), reads
  `ExecutionManager::GetScanFlags()` into `m_scanFlag`, and calls `ProcessIp` on the start IP.
- `StackFrameIterator::NextRaw` is a state machine on `m_frameState`:
  - `SFITER_FRAMELESS_METHOD` (managed code): unwind one managed frame with
    `m_crawl.GetCodeManager()->UnwindStackFrame(...)`, passing `SpeculativeStackwalk` when
    `PROFILER_DO_STACK_SNAPSHOT` is set. For profiler walks, `FAIL_IF_SPECULATIVE_WALK` turns
    an out-of-stack `SP` into `SWA_FAILED` instead of an assert.
  - `SFITER_FRAME_FUNCTION` (explicit `Frame`): read `Frame::GetReturnAddress()`, call
    `ProcessIp`, and if the return address is managed, call `Frame::UpdateRegDisplay` to
    restore the managed caller's registers from the `Frame`. If the `Frame` has
    `FRAME_ATTR_RESUMABLE` and `THREAD_IS_SUSPENDED` is set, the walk **aborts with
    `SWA_FAILED`** ("we can't proceed without risking deadlock").
  - `SFITER_SKIPPED_FRAME_FUNCTION`, `SFITER_NATIVE_MARKER_FRAME`,
    `SFITER_INITIAL_NATIVE_CONTEXT`: bookkeeping for `Frame`s skipped over by a managed
    unwind, and for the native marker reported at a U2M transition.
- `StackFrameIterator::ProcessIp` calls `m_crawl.codeInfo.Init(Ip, m_scanFlag)` and sets
  `isFrameless` from `EECodeInfo::IsValid()`.

### 1.4 Code lookup: `EECodeInfo::Init` and `ExecutionManager::FindCodeRange`

`EECodeInfo::Init(PCODE, ScanFlag)` is in [`vm/jitinterface.cpp`][jitinterface]. It calls
`ExecutionManager::FindCodeRange(codeAddress, scanFlag)` and then
`pRS->_pjit->JitCodeToMethodInfo(...)`.

In [`vm/codeman.cpp`][codeman]:

- `ExecutionManager::GetScanFlags` returns `ScanReaderLock` when the thread has a profiler
  filter context ("If this thread is hijacked by a profiler and crawling its own stack, we do
  need to take the lock"), and when it is in preemptive mode. It returns `ScanNoReaderLock` in
  cooperative mode or on the suspension thread.
- `ExecutionManager::FindCodeRange` with `ScanNoReaderLock` reads the `RangeSectionMap` as if
  the reader lock were held. With `ScanReaderLock` it calls
  `ExecutionManager::FindCodeRangeWithLock`.
- `FindCodeRangeWithLock` first tries a lock-free `GetRangeSection`. The `RangeSectionMap`
  ([`vm/codeman.h`][codemanh]) marks collectible levels and fragments with a sentinel bit:
  reading them sets `RangeSectionLockState::NeedsLock`, and the lookup is retried under
  `ExecutionManager::ReaderLockHolder`. Non-collectible code is read without any lock.
- JIT code: `EECodeGenManager::FindMethodCode(RangeSection*, PCODE)` reads the nibble map
  (`HeapList::pHdrMap`): one DWORD per 256 bytes of code, 8 nibbles of 32 bytes each. In this
  version a DWORD can also be an encoded pointer to the method start (`IsPointer` /
  `DecodePointer`), so the lookup reads at most two DWORDs. `EEJitManager::JitCodeToMethodInfo`
  then reads the `CodeHeader` just before the method start.
- ReadyToRun code: `ReadyToRunJitManager::JitCodeToMethodInfo` binary-searches the image's
  `RUNTIME_FUNCTION` table, maps cold to hot code, and calls
  `ReadyToRunInfo::GetMethodDescForEntryPoint`, which reads `m_entryPointToMethodDescMap`
  (a `PtrHashMap` in async mode, protected by `EbrCollector` critical regions, see
  [`vm/ebr.cpp`][ebr]).

### 1.5 Managed frame unwinding

`EECodeManager::UnwindStackFrame(PREGDISPLAY, EECodeInfo*, unsigned)` in
[`vm/eetwain.cpp`][eetwain] calls `Thread::VirtualUnwindCallFrame(pRD, pCodeInfo)` on every
64-bit target. The `SpeculativeStackwalk` flag is declared in [`inc/eetwain.h`][eetwainh]
("seeded by an untrusted source (e.g., sampling profiler)"), but this function does not read
it outside the x86 code paths.

`Thread::VirtualUnwindCallFrame(T_CONTEXT*, ...)` in [`vm/stackwalk.cpp`][stackwalk]:

- gets the `RUNTIME_FUNCTION` from `EECodeInfo::GetFunctionEntry()` and the base from
  `EECodeInfo::GetUnwindInfoBase()` (on Unix there is no `RtlLookupFunctionEntry`: JIT and R2R
  code carry Windows-style `RUNTIME_FUNCTION`/`UNWIND_INFO` even on Linux);
- calls `RtlVirtualUnwind` (x64) or `RtlVirtualUnwindWithSpForPacSign` (arm64). On x64,
  [`vm/amd64/excepcpu.h`][excepcpu] redirects it to the wrapper in
  [`vm/amd64/excepamd64.cpp`][excepamd64], which calls `RtlVirtualUnwind_Unsafe` (or the
  breakpoint-aware `RtlVirtualUnwind_Worker` when a debugger is attached).
  `RtlVirtualUnwind_Unsafe` in [`unwinder/amd64/unwinder.cpp`][unw-amd64] calls
  `OOPStackUnwinderAMD64::VirtualUnwind`, which detects epilogs (`UnwindEpilogue`) and
  replays prolog codes backwards (`UnwindPrologue`). The arm64 version is
  [`unwinder/arm64/unwinder.cpp`][unw-arm64]. Both derive from `OOPStackUnwinder`
  ([`unwinder/baseunwinder.h`][unw-base]), the same code the DAC uses out of process;
- falls back to `Thread::VirtualUnwindLeafCallFrame` when there is no `RUNTIME_FUNCTION`:
  `RIP = [RSP]; RSP += 8` on x64, `PC = LR` on arm64.

Because the unwind data is exact (prolog and epilog codes), the managed part of the walk is
correct at any instruction, including prologs, epilogs and leaf methods.

### 1.6 Explicit `Frame` transitions

Managed code does not unwind into native code. When a managed method calls native code
(P/Invoke, FCall/HCall helpers, stubs), the runtime pushes an explicit `Frame`
([`vm/frames.h`][framesh]) on the machine stack and links it into `Thread::m_pFrame`:

- `InlinedCallFrame`: inline P/Invoke. The JIT (or `JIT_PInvokeBegin` /
  `JIT_PInvokeEnd` in [`vm/amd64/pinvokestubs.S`][pinvokestubs] for R2R) stores
  `m_pCallSiteSP`, `m_pCalleeSavedFP`, `m_pCallerReturnAddress`, then
  `pFrame->m_Next = pThread->m_pFrame; pThread->m_pFrame = pFrame;`, then sets
  `m_fPreemptiveGCDisabled = 0`. `InlinedCallFrame::FrameHasActiveCall` tests
  `m_pCallerReturnAddress != 0`.
- `TransitionFrame` and subclasses (for example `PrestubMethodFrame`): stubs that save the
  callee-saved registers (`UpdateRegDisplayFromCalleeSavedRegisters` in
  [`vm/amd64/cgenamd64.cpp`][cgenamd64]).
- `FaultingExceptionFrame`, `SoftwareExceptionFrame`, `HijackFrame`, `ResumableFrame`
  (`FRAME_ATTR_RESUMABLE`), and others.

When the iterator reaches an IP that is not managed, it does not unwind the native frames.
It jumps to the next explicit `Frame` (`m_crawl.pFrame`), and `Frame::UpdateRegDisplay`
restores the managed caller's `IP`, `SP` and callee-saved registers. The native frames in
between are reported as one native marker. See the
[appendix](#appendix-stack-layout-with-native-managed-and-explicit-frames) for the layout.

### 1.7 Native frames and `PAL_VirtualUnwind` on Unix

`DoStackSnapshot` itself does not call `PAL_VirtualUnwind`: it never walks native frames.
`PAL_VirtualUnwind` ([`pal/src/exception/seh-unwind.cpp`][sehunwind]) is used on nearby
paths:

- `Thread::VirtualUnwindToFirstManagedCallFrame` ([`vm/stackwalk.cpp`][stackwalk]) loops
  `PAL_VirtualUnwind` until `ExecutionManager::IsManagedCode` is true. It is used by
  exception dispatch ([`vm/exceptionhandling.cpp`][exceptionhandling], [`vm/excep.cpp`][excep])
  and `EEPolicy` fatal-error paths.
- `Frame::UpdateFloatingPointRegisters_Impl` and
  `InlinedCallFrame::UpdateFloatingPointRegisters_Impl` ([`vm/frames.cpp`][framescpp]) call it
  when the walk has `UNWIND_FLOATS`. `DoStackSnapshot` does not set that flag.
- A profiler that samples from a signal handler has a `ucontext_t` that usually points into
  native code (libc, `libcoreclr.so`, the profiler). Mode B rejects such a seed, so the
  profiler must first unwind to the first managed frame itself, which is the same work as
  `PAL_VirtualUnwind`.

`PAL_VirtualUnwind(CONTEXT*)` does one native step:

1. If `PC` is `g_SEHProcessExceptionReturnAddress` or `g_InvokeActivationHandlerReturnAddress`,
   copy the saved hardware-exception or activation context from a local of the handler frame
   (`g_hardware_exception_context_locvar_offset`, `g_inject_activation_context_locvar_offset`)
   and return. This crosses the signal trampoline that `libunwind` cannot cross on some
   systems.
2. Adjust `PC` (`+1` for `CONTEXT_EXCEPTION_ACTIVE`, `-1` with LLVM `libunwind`).
3. `unw_getcontext`, `WinContextToUnwindContext`, `unw_init_local`, `WinContextToUnwindCursor`.
4. `unw_step`, then `unw_is_signal_frame` to set `CONTEXT_EXCEPTION_ACTIVE` or
   `CONTEXT_UNWOUND_TO_CALL`, then `UnwindContextToWinContext`.

The bundled HP `libunwind` ([`src/native/external/libunwind`][libunwind]) resolves unwind
info with `dwarf_find_proc_info` (`src/dwarf/Gfind_proc_info-lsb.c`), which blocks all signals
with `SIGPROCMASK` and calls `as->iterate_phdr_function`, that is `dl_iterate_phdr` for the
local address space (`src/x86_64/Ginit.c`).

---

## 2. Why `DoStackSnapshot` cannot run in a signal handler

A `SIGPROF` (timer) or `SIGUSR1` (wall time) handler runs on the sampled thread, between two
arbitrary instructions of whatever that thread was running: application code, JIT code,
`libcoreclr.so`, libc, the dynamic linker, or another signal handler. POSIX allows only
async-signal-safe functions there: no locks the interrupted code may hold, no heap
allocation, no non-reentrant global or thread-local state.

`DoStackSnapshot` on the current thread (modes A and B, the only sampling modes on Linux)
breaks this rule in four groups of ways.

### 2.1 Hazard map

```mermaid
flowchart LR
    SIG["SIGPROF / SIGUSR1 handler<br/>on the sampled thread"] --> DSS["DoStackSnapshot<br/>mode A or B"]

    subgraph LOCKS ["(a) Locks and spin-yields"]
        L1["Thread::TryAcquireHijackLock<br/>m_hijackLock CAS"]
        L2["ExecutionManager::ReaderLockHolder<br/>YIELD_WHILE writer lock"]
        L3["FindCodeRangeWithLock<br/>collectible RangeSection"]
        L4["UnwindInfoTable SRWLOCK<br/>Windows x64 only"]
        L5["Thread::SuspendThread LogLock<br/>mode C, Windows only"]
    end

    subgraph PAL ["(b) PAL and libunwind"]
        U1["PAL_VirtualUnwind"] --> U2["unw_step"]
        U2 --> U3["dwarf_find_proc_info<br/>dl_iterate_phdr loader lock"]
        U4["lazy TLS: __tls_get_addr<br/>may malloc"]
    end

    subgraph STATE ["(c) Thread state mutation"]
        S1["SetProfilerFilterContext"]
        S2["StackFrameIterator::Init<br/>UnhijackThread"]
        S3["SET_THREAD_TYPE_STACKWALKER<br/>t_CantAllocCount, EBR depth"]
    end

    subgraph RACE ["(d) Mid-instruction races"]
        R1["prolog / epilog<br/>FP not set or restored"]
        R2["m_pFrame push / pop<br/>not atomic"]
        R3["resumable Frame<br/>SWA_FAILED"]
        R4["DeleteRange on<br/>collectible code"]
    end

    DSS --> LOCKS
    DSS --> STATE
    DSS --> RACE
    DSS -. "seed in native code:<br/>profiler must unwind first" .-> PAL
```

### 2.2 (a) Locks and spin-yields

| Location | What it does | Why it fails in a handler |
| --- | --- | --- |
| `Thread::TryAcquireHijackLock` / `Thread::EnterHijackLock` ([`vm/threads.h`][threadsh]) | `InterlockedCompareExchange(&m_hijackLock, TRUE, FALSE)`, released by `HijackLockHolder` | Non-blocking, so it does not deadlock. But on Linux, `Thread::HijackThread` ([`vm/threadsuspend.cpp`][threadsuspend]) runs **on the target thread itself**, in the activation signal handler (`inject_activation_handler` in [`pal/src/exception/signal.cpp`][signalcpp] -> `HandleSuspensionForInterruptedThread`). A profiler signal that lands inside it fails with `CORPROF_E_STACKSNAPSHOT_UNSAFE`: the sample is lost exactly during GC suspension. |
| `ExecutionManager::ReaderLockHolder::ReaderLockHolder` ([`vm/codeman.cpp`][codeman]) | `IncCantAllocCount()`, `InterlockedIncrement(&m_dwReaderCount)`, then `YIELD_WHILE(m_dwWriterLock != 0)` (`minipal_switch_to_thread`, [`vm/spinlock.h`][spinlock]) | Unbounded spin and yield inside the handler. If the interrupted thread holds the writer lock (`ExecutionManager::WriterLockHolder`, taken by `DeleteRange` and range-section cleanup), it can never release it: deadlock. `DoStackSnapshot` guards this with `IsInForbidSuspendRegion()` (the writer holder calls `Thread::IncForbidSuspendThread` first), but only for this one lock. |
| `ExecutionManager::FindCodeRangeWithLock` | Takes `ReaderLockHolder` when `GetRangeSection` returns `RangeSectionLockState::NeedsLock` (collectible `AssemblyLoadContext` ranges) | Seeded walks always use `ScanReaderLock` (`GetScanFlags` checks `GetProfilerFilterContext()`), so every collectible IP on the stack hits the spin above. |
| `UnwindInfoTable` (`FlushGateHolder`, `AcquireSRWLockShared`/`Exclusive(&m_flushLock)` in [`vm/codeman.cpp`][codeman]) | Publishes JIT unwind info to the OS | Compiled only for `TARGET_AMD64 && TARGET_WINDOWS`; the Linux versions of `PublishUnwindInfoForMethod`/`UnpublishUnwindInfoForMethod` are empty. Listed for completeness: it is not a Linux hazard. |
| `Thread::SuspendThread` ([`vm/threadsuspend.cpp`][threadsuspend]) | `StateHolder<MyEnterLogLock, MyLeaveLogLock>` (log lock), `ForbidSuspendThreadHolder`, `m_dwThreadHandleBeingUsed` counter, loops with `minipal_switch_to_thread` | Mode C only. Compiled out on Unix (`DISABLE_THREADSUSPEND`). It is the reason mode C cannot be "moved" into a signal handler either. |

### 2.3 (b) PAL and `libunwind` non-reentrancy

`DoStackSnapshot` cannot start from a native IP, so a signal-time caller has to unwind native
frames first, with `PAL_VirtualUnwind` or its own `libunwind`:

- `PAL_VirtualUnwind` -> `unw_init_local` -> `unw_step` -> `dwarf_find_proc_info` ->
  `dl_iterate_phdr`. glibc's `dl_iterate_phdr` takes the dynamic-linker lock
  (`dl_load_write_lock`). If the signal interrupted `dlopen`, `dlclose`, `dl_iterate_phdr`
  (C++ exception unwinding, `libgcc`), or the loader, the handler deadlocks. `libunwind` blocks
  signals around the call (`SIGPROCMASK(SIG_SETMASK, &unwi_full_mask, ...)` in
  `dwarf_find_proc_info`), which protects the next level, not the interrupted one.
- `libunwind` caches (`unw_flush_cache`, per-address-space caches) and its global lock
  (`lock_acquire` in `include/libunwind_i.h`) are not reentrant.
- Lazy TLS: `libcoreclr.so` is loaded with `dlopen`, so its `thread_local` variables
  (`t_CurrentThreadInfo` in [`vm/threads.cpp`][threadscpp], `t_CantAllocCount`, the
  `EbrThreadData t_pThreadData` in [`vm/ebr.cpp`][ebr]) use the dynamic TLS model. The first
  access on a thread goes through `__tls_get_addr`, which may call `malloc`. For a thread that
  already ran managed code these blocks exist, but a handler on a thread that never touched
  them (for example a native thread) may allocate.

### 2.4 (c) Thread state mutation

| Location | Mutation | Hazard |
| --- | --- | --- |
| `Thread::SetProfilerFilterContext` ([`vm/threads.h`][threadsh]), called by `DoStackSnapshotHelper` | Plain store to `m_pProfilerFilterContext` (a pointer to the handler's stack), reset to `NULL` after the walk | If the handler interrupted a stack walk of the same thread (GC, exception dispatch, another `DoStackSnapshot`), the outer walk now sees a profiler filter context it did not set (`Thread::StackWalkFrames` asserts `!fProfilerHasInitialContext \|\| PROFILER_DO_STACK_SNAPSHOT`), and the reset to `NULL` erases a seed that the outer walk owns. `ExecutionManager::GetScanFlags` also changes its answer. The `DoStackSnapshot` comment warns that "a GC that interrupts the profiler's stackwalk will end up using the profiler's (potentially bogus) filter context". |
| `StackFrameIterator::Init` -> `Thread::UnhijackThread` ([`vm/threadsuspend.cpp`][threadsuspend]) | Writes the saved return address back on the stack (`*m_ppvHJRetAddrPtr = m_pvHJRetAddr`), clears `TS_Hijacked` with `InterlockedAnd`, and calls `STRESS_LOG2` | The GC suspension protocol owns the hijack. Undoing it from the target's own signal handler races with the suspending thread, which expects the thread to trip the hijack. With the stress log on, `STRESS_LOG2` may allocate a new per-thread log chunk. |
| `Thread::StackWalkFramesEx` | `SET_THREAD_TYPE_STACKWALKER(this)` writes TLS `t_pStackWalkerWalkingThread`; `StackFrameIterator::Init` runs `BEGIN_FORBID_TYPELOAD()` | Save/restore pairs on TLS. Safe only if the nested walk always restores before the outer code continues, which is true for a handler but invisible to the runtime's own invariants (debug `m_ulForbidTypeLoad` is "restored" by `DoStackSnapshot` for this reason). |
| `ReaderLockHolder` -> `IncCantAllocCount` ([`inc/clrhost.h`][clrhost]) | `t_CantAllocCount++` (TLS, not atomic) | A read-modify-write on TLS that the interrupted code may be in the middle of. |
| `EbrCollector::EnterCriticalRegion` ([`vm/ebr.cpp`][ebr]), from `PtrHashMap` lookups during R2R `JitCodeToMethodInfo` | `pData->m_criticalDepth++`, then on depth 1 publish `m_localEpoch` with `ACTIVE_FLAG` | Not signal-reentrant. If the handler lands between `m_criticalDepth++` and the epoch store, the nested lookup sees depth 2, does not publish its epoch, and reads hash buckets that the collector may free. |

### 2.5 (d) Mid-instruction asynchronous interrupts

A signal handler sees the thread between any two instructions. Several runtime structures are
only consistent at call boundaries:

- **Prologs and epilogs.** The managed unwinder itself is exact (1.5). The problem is the
  seed: a sampled `ucontext_t` in native code must be unwound to managed code first, and the
  code that does it (frame-pointer walks, or `.eh_frame` without async unwind tables) is wrong
  between `push rbp` and `mov rbp, rsp`, and after `pop rbp` (x64), or before `stp x29, x30`
  and after `ldp x29, x30` (arm64). The result is a skipped caller or a wrong seed.
- **`Thread::m_pFrame` push and pop are not atomic.** In `JIT_PInvokeBegin`
  ([`vm/amd64/pinvokestubs.S`][pinvokestubs]) the `InlinedCallFrame` fields, `m_Next`,
  `Thread::m_pFrame`, and `m_fPreemptiveGCDisabled` are separate stores. `JIT_PInvokeEnd` sets
  `m_fPreemptiveGCDisabled = 1`, checks `g_TrapReturningThreads`, then restores
  `m_pFrame = m_Next`. The JIT emits the same sequence inline. An interrupt between these
  stores sees a frame that is linked but not active, active but not linked, or a cooperative
  thread whose `m_pFrame` still points at the P/Invoke frame. The cross-thread sanity checks
  (`pFrame < SP`, preemptive mode in managed code) exist because of such states, and they run
  only in mode C.
- **`THREAD_IS_SUSPENDED` aborts on resumable frames.** In `StackFrameIterator::NextRaw`,
  a `Frame` with `FRAME_ATTR_RESUMABLE` (redirected or hijacked threads) under
  `THREAD_IS_SUSPENDED` returns `SWA_FAILED`, because unwinding through it "may take a lock".
  Any signal-time design that marks the walk as asynchronous inherits this abort, and the
  frames it aborts on are exactly those present during GC suspension.
- **Concurrent `DeleteRange` on collectible code.** `ExecutionManager::DeleteRange`, called by
  `EECodeGenManager::DeleteCodeHeap` when a collectible `LoaderAllocator` is freed, removes the
  `RangeSection` and runs `CleanupRangeSections` under `WriterLockHolder`.
  `FindCodeRangeWithLock` releases `ReaderLockHolder` when it returns, but the caller keeps
  using the `RangeSection`, its `HeapList`, the nibble map and the `CodeHeader`. The runtime
  keeps them alive through the EE suspension protocol (cooperative threads are stopped), which
  an interrupt at an arbitrary instruction does not take part in.

### 2.6 Summary

`DoStackSnapshot` is designed for synchronous callers (modes A and B from a profiler callback)
and for stopped threads (mode C on Windows, mode D everywhere). On Linux, the only way to use
it for sampling is mode D (`SuspendRuntime`, which stops every thread at a GC-safe point and
biases the samples), or a hijack that redirects the target to a safe point before walking.
That is why `Datadog.Profiler.Native.Linux` unwinds by hand (section 4), and why the follow-up
design studies a signal-safe API (see
[SignalSafe-Unwinding-V2-Design.md](SignalSafe-Unwinding-V2-Design.md)).

---

## 3. How `opentelemetry-ebpf-profiler` unwinds .NET

`opentelemetry-ebpf-profiler` samples from a `perf_event` eBPF program. The kernel interrupts
the thread, the eBPF program unwinds its user stack with `bpf_probe_read_user`, and a
user-space Go agent prepares the data the eBPF code needs and symbolizes the result. Nothing
runs in the target process. See [`doc/internals.md`][ot-internals] for the general design.

### 3.1 Pipeline

```mermaid
flowchart TB
    subgraph US ["User space: Go host agent"]
        PM["Process manager<br/>reads /proc/PID/maps"] --> SDP["Stack delta provider<br/>.eh_frame of ELF files"]
        PM --> LDR["interpreter/dotnet loader<br/>matches .../X.Y.Z/libcoreclr.so"]
        LDR --> SYM["ELF symbols g_dacTable,<br/>DotNetRuntimeContractDescriptor"]
        SYM --> VMD["dotnetData.newVMData<br/>offsets: hardcoded or cDAC JSON"]
        VMD --> SYNC["dotnetInstance.SynchronizeMappings<br/>walk RangeSectionMap or list"]
        SYNC --> ADD["dotnetInstance.addRange<br/>JIT heap: mapBase + pHdrMap<br/>R2R module, stub kind"]
        PE["pe.go: PE / R2R parser<br/>0x8664, 0xfd1d: 12-byte RUNTIME_FUNCTION<br/>0xaa64, 0xd11d: 8-byte"] --> SYMB["dotnetInstance.Symbolize<br/>R2R RVA or JIT IL offset"]
    end

    subgraph MAPS ["eBPF maps"]
        PPM["pid_page_to_mapping_info<br/>LPM: file_id, bias, unwinder"]
        SD["exe_id_to_N_stack_deltas<br/>StackDeltaPair, StackDeltaPageDesc"]
        UIA["unwind_info_array<br/>UnwindInfo"]
    end

    subgraph K ["Kernel: eBPF programs"]
        E["perf_event/native_tracer_entry"] --> CT["collect_trace<br/>PerCPURecord"]
        CT --> N["multi/unwind_native<br/>get_stack_delta: page desc + bsearch<br/>CFA = reg + offset"]
        N -->|"next PC in .NET range"| D6["multi/unwind_dotnet<br/>.NET 6 to 9, 6 frames"]
        N -->|"ExecutionManager contract v2"| D10["multi/unwind_dotnet10<br/>.NET 10, 9 frames"]
        D6 --> ONE["unwind_one_dotnet_frame"]
        D10 --> ONE
        ONE --> STUB{"leaf stub?"}
        STUB -->|"yes"| LS["arm64: PC = LR<br/>x64: PC = [SP], SP += 8"]
        STUB -->|"no"| FP["unwinder_unwind_frame_pointer<br/>read [FP], [FP+8]"]
        FP -->|JIT| NM["dotnet_find_code_start or<br/>dotnet10_find_code_start"]
        NM --> CH["read RealCodeHeader*<br/>at code_start - 8"]
        CH --> PUSH["push_dotnet: code header + pc offset"]
        LS --> PUSH
        FP -->|"R2R"| PUSH
        PUSH -->|"next PC native"| N
        N --> STOP["unwind_stop<br/>send trace"]
    end

    ADD --> PPM
    SDP --> SD
    SDP --> UIA
    PPM -.-> CT
    PPM -.-> N
    SD -.-> N
    UIA -.-> N
    STOP --> SYMB
```

### 3.2 (a) User space: process manager and .NET interpreter handler

**Runtime detection.** `loader` in [`interpreter/dotnet/dotnet.go`][ot-dotnet] matches
`/(\d+)\.(\d+).(\d+)/libcoreclr.so$` and accepts `6.0.0 <= version < 11.0.0`. It reads two ELF
symbols of `libcoreclr.so`:

- `g_dacTable`: the DAC global table. `dotnetInstance.getDacSlot` reads slots from it (4-byte
  slots on .NET 6, 8-byte slots later), for example `ExecutionManagerCodeRangeList` and the
  stub managers (`PrecodeStubManager`, `StubLinkStubManager`, `ThunkHeapStubManager`,
  `DelegateInvokeStubManager`, `VirtualCallStubManagerManager`).
- `DotNetRuntimeContractDescriptor` (optional, present from .NET 9): the cDAC descriptor.
  `dotnetData.newVMData` in [`interpreter/dotnet/data.go`][ot-data] checks the magic
  `0x0043414443434e44` (`DNCCDAC\0`), reads the JSON descriptor (at most 64 KiB), and
  unmarshals type offsets, globals and contract versions. Before .NET 9, or for missing
  fields, it uses offsets hardcoded per major version (`RangeSection`, `CodeHeapListNode`,
  `RealCodeHeader.MethodDesc`, `MethodDesc`, `MethodDescChunk`, `Module.SimpleName`,
  `PatchpointInfo`, ...).

**Code ranges.** `dotnetInstance.SynchronizeMappings` in
[`interpreter/dotnet/instance.go`][ot-instance] walks the code range structures with remote
memory reads (`walkRangeSectionList` for .NET 6 and 7, `walkRangeSectionMap` and its levels
for .NET 8+). For each `RangeSection`, `addRangeSection`:

- JIT code heap: follows the `HeapList` (`CodeHeapListNode.MapBase`, `.HeaderMap`,
  `.StartAddress`, `.EndAddress`, `.Next`) and calls
  `addRange(lowAddress, highAddress, mapBase, hdrMap)`.
- Stub range list: reads the `RangeList` type and calls `addRange` with the stub kind
  (`codeStubPrecode`, `codeStubFixupPrecode`, `codeStubVirtualCallDispatch`, ...).
- R2R module: maps the `Module*` to the PE file (`getPEInfoByAddress`) and calls `addRange`
  with `codeReadyToRun`.

`addRange` splits the range into LPM prefixes (`lpm.CalculatePrefixList`) and calls
`ebpf.UpdatePidInterpreterMapping(pid, prefix, unwinder, FileID(stubTypeOrHdrMap), mapBase)`.
This fills `pid_page_to_mapping_info` with:

- `file_id`: the nibble map address (`pHdrMap`) for JIT heaps, or a small code type (`< 0x100`)
  for R2R and stubs. Stub kinds with no frame (`precode`, `fixup precode`, `link`, `thunk`,
  `delegate invoke`, `VC/vtable`) get `codeFlagLeaf` (`0x80`).
- `bias`: `mapBase` (the base the nibble map is relative to), or the range start.
- unwinder: `ProgUnwindDotnet10` when the cDAC `ExecutionManager` contract is `>= 2`
  (.NET 10), else `ProgUnwindDotnet`.

**PE and ReadyToRun parsing.** [`interpreter/dotnet/pe.go`][ot-pe] parses PE files to
symbolize. `peParser.parsePE` accepts `IMAGE_FILE_MACHINE_AMD64` (`0x8664`),
`IMAGE_FILE_MACHINE_I386`, `IMAGE_FILE_MACHINE_ARM64` (`0xaa64`), and two undocumented
machine values seen in .NET's own DLLs: `imageFileMachineDotnetX64` (`0xfd1d`) and
`imageFileMachineDotnetARM64` (`0xd11d`). `parseR2R` walks the `READYTORUN_SECTION` array, and
`parseR2RMethodDefs` reads the `RuntimeFunctions` table with a stride of
`r2rRuntimeFunctionSize = 12` (x64: `StartRVA`, `EndRVA`, `GCInfo`) or
`r2rRuntimeFunctionSizeARM64 = 8` (arm64: `StartRVA`, `UnwindData`), to map a code RVA to a
`MethodDef`.

**Native stack deltas.** The stack delta provider ([`doc/internals.md`][ot-internals]) turns
the `.eh_frame` of each ELF file (`libcoreclr.so`, `libclrjit.so`, libc, ...) into sorted
`StackDelta` entries (`addrLow`, `unwindInfo` index) in
[`support/ebpf/types.h`][ot-types]. They are stored as `StackDeltaPair` elements in the
`exe_id_to_<N>_stack_deltas` hash-of-maps (`N` from 8 to 23 is the log2 size), indexed by
`StackDeltaPageDesc` (one per 64 KiB page), located through `exe_id_to_stackdelta_meta`. The
`UnwindInfo` records (`baseReg`, `param`, `auxBaseReg`, `auxParam`, flags) are shared in
`unwind_info_array`.

### 3.3 (b) Kernel: entry, native unwinding and tail calls

- `native_tracer_entry` (`SEC("perf_event/native_tracer_entry")`,
  [`support/ebpf/native_stack_trace.ebpf.c`][ot-native]) gets the PID/TID and calls
  `collect_trace` ([`support/ebpf/tracemgmt.h`][ot-tracemgmt]), which fills the per-CPU
  `PerCPURecord` (trace, `UnwindState` with `pc`, `sp`, `fp`, `lr`, and a scratch union
  that includes `DotnetUnwindScratchSpace`).
- `resolve_unwind_mapping` looks up `pid_page_to_mapping_info` for the current `PC` and sets
  `text_section_id`, `text_section_bias`, `text_section_offset` and the next unwinder.
- `unwind_native` (`SEC("multi/unwind_native")`) loops `NATIVE_FRAMES_PER_PROGRAM` times:
  `push_native`, then `unwind_one_frame` ([`support/ebpf/native_stack_trace.h`][ot-native-h]),
  which calls `get_stack_delta` (page descriptor, then a bounded binary search of
  `StackDeltaPair` entries) and applies the `UnwindInfo`: `CFA = baseReg + param`, then
  `RA`/`FP` from the CFA. Then `get_next_unwinder_after_native_frame` picks the next program.
- Unwinders change with `record_tail_call` (`bpf_tail_call` into `perf_progs`). The tail call
  budget is about 29 (`ERR_MAX_TAIL_CALLS`), so each program unwinds several frames per call:
  `DOTNET_FRAMES_PER_PROGRAM = 6` and `DOTNET10_FRAMES_PER_PROGRAM = 9` in
  [`support/ebpf/dotnet_tracer.ebpf.c`][ot-dotnet-ebpf].
- `unwind_dotnet` and `unwind_dotnet10` both call `unwind_dotnet_core`, which calls
  `unwinder_analyze_frame_pointer` and then loops `unwind_one_dotnet_frame`, with
  `dotnet_find_code_start` or `dotnet10_find_code_start` as the code start finder.
- Back in native code (for example `libcoreclr.so` calling JIT code), the native `.eh_frame`
  rules of the runtime are of the form `CFA = FP + n`, so they restore `SP` from `FP` even
  after a frame-pointer step, where arm64 leaves `sp = 0`.

### 3.4 (c) Stepping a .NET frame

`unwind_one_dotnet_frame`:

1. `unwinder_check_frame_size(state, DOTNET_MAX_FRAME_LENGTH)` (8 KiB): `FP` must be in
   `[fp_bound, fp_bound + 8192)`, so the FP chain grows linearly.
2. `type = text_section_id`, `code_start = text_section_bias`.
3. **Leaf stub** (`type < 0x100` and `DOTNET_CODE_FLAG_LEAF`): the stub has no frame.
   - arm64: `PC = LR` (fails if `lr_invalid`, that is, if this is not the first frame).
   - x64: `bpf_probe_read_user(&state->pc, 8, sp)`, then `SP += 8`.
   - Then `unwinder_mark_nonleaf_frame` and push.
4. **Frame pointer** otherwise: `unwinder_unwind_frame_pointer` reads `[FP]` and `[FP+8]` with
   `bpf_probe_read_user`. On x64 it sets `SP = FP + 16`; on arm64 it sets `SP = 0` (no
   assumption). `normalize_pac_ptr` strips pointer authentication bits on arm64. The source
   comment: "Unwind with frame pointer. On Linux the frame pointers are always on", and
   "FIXME: Early prologue and epilogue may skip a frame".
5. R2R (`type < 0x100`, no leaf flag): push `code_start` (range base) and the PC offset; user
   space turns it into an RVA.
6. JIT (`type >= 0x100`, the nibble map address): find the method start, then read the
   `RealCodeHeader*` at `code_start - 8` (`USE_INDIRECT_CODEHEADER`), check it is a plausible
   user address, and push `(code_header_ptr << 5) + DOTNET_CODE_JIT` with `pc - code_start`.

**Nibble map, .NET 6 to 9: `dotnet_find_code_start`.** Mirrors the old
`EEJitManager::FindMethodCode`. Each 32-bit entry covers 8 nibbles of 32 bytes (256 bytes of
code). A nibble value `n != 0` means "a method starts at bucket start + `(n - 1) * 4`". The
method start can be any distance before the PC, so the code reads up to 128 entries
(`DotnetUnwindScratchSpace.map`, 32 KiB of code) into the scratch buffer with a single
`bpf_probe_read_user`, checks the current entry, then scans backwards over 64-bit pairs for
the first non-zero entry, in a loop the verifier can bound. If it finds nothing, it returns
`ERR_DOTNET_CODE_TOO_LARGE`: methods larger than about 32 KiB, or PCs far from their method
start, are not symbolized (an error frame is pushed). This is
[dotnet/runtime#93550](https://github.com/dotnet/runtime/issues/93550).

**Nibble map, .NET 10: `dotnet10_find_code_start`.** Mirrors
`EECodeGenManager::FindMethodCode` of .NET 10 (the version in section 1.4). A DWORD is either
a nibble bucket or an encoded pointer (`DOTNET10_IS_POINTER(val)`: low nibble `> 8`;
`DOTNET10_DECODE_POINTER`). The runtime writes pointer DWORDs over the body of large methods,
so the start is always in the current DWORD or the previous one. The eBPF code reads exactly
two DWORDs (`u32[2]`) and follows the runtime steps: `#2` pointer, `#3` nibble at or before
the offset (`DOTNET10_ADDR2OFFS`), `#4` an earlier nibble in the same DWORD, `#5.1`/`#5.2`/`#5.4`
the previous DWORD as pointer or nibble. There is no size limit, and fewer instructions per
frame, hence 9 frames per program instead of 6.

**Symbolization.** In user space, `dotnetInstance.Symbolize` decodes the frame:
- `codeReadyToRun`: `peInfo.resolveR2RMethodName` maps the RVA to a method with the R2R
  tables.
- `codeJIT`: `getMethod(codeHeaderPtr)` reads `RealCodeHeader` (`MethodDesc`, `DebugInfo`),
  then `readMethod` decodes the `MethodDesc`/`MethodDescChunk` token and module
  ([`interpreter/dotnet/method.go`][ot-method]); `mapPCOffsetToILOffset` maps the native
  offset to an IL offset with the debug info bounds. Dynamic methods use `mcDynamic`.
- Stub kinds: a synthetic frame name (`stubFrameName`).

### 3.5 (d) Known limitations

From the code and the comments in [`interpreter/dotnet/dotnet.go`][ot-dotnet] and
[`support/ebpf/dotnet_tracer.ebpf.c`][ot-dotnet-ebpf]:

- **Prolog and epilog frame drops.** Pure FP unwinding before `FP` is set up (prolog) or after
  it is restored (epilog) reads the caller's frame record, so the immediate caller is skipped
  ("FIXME: Early prologue and epilogue may skip a frame").
- **OSR duplicate frames.** An OSR method keeps the Tier0 frame below its own frame record, so
  the FP chain shows the method twice ("support On-Stack-Replacement (OSR): if OSR happened,
  currently a duplicate frame is shown").
- **Large methods before .NET 10.** `ERR_DOTNET_CODE_TOO_LARGE` beyond about 32 KiB from the
  method start (128 nibble map entries).
- **IL without a backing PE file.** "support for loaded IL code without backing PE DLL:
  Reflection.Emit, Assembly.Load(byte[])" is a TODO: the method cannot be named from a PE
  file.
- **Hardcoded VM offsets per major version.** `newVMData` hardcodes offsets for .NET 6, 7, 8
  and some .NET 9/10 globals, and rejects versions `>= 11.0.0`. The cDAC descriptor removes
  most of this from .NET 9, but the eBPF code still hardcodes the `CodeHeader` layout
  (`code_start - 8`) and both nibble map formats.
- **No inlining.** Inlined methods are not reported
  ([dotnet/runtime#96473](https://github.com/dotnet/runtime/issues/96473)), and Release
  modules have coarse IL offsets.
- **Privileges.** Loading eBPF programs needs root or `CAP_BPF` + `CAP_PERFMON` (or
  `CAP_SYS_ADMIN`), and Linux 5.10 or newer.

---

## 4. How `Datadog.Profiler.Native.Linux` unwinds, and comparison

### 4.1 Pipeline

```mermaid
flowchart TB
    subgraph TRIG ["Triggers"]
        T1["TimerCreateCpuProfiler<br/>timer_create per thread, SIGEV_THREAD_ID<br/>SIGPROF on thread CPU time"]
        T2["LinuxStackFramesCollector<br/>sampler thread: tgkill SIGUSR1<br/>then wait up to 2 s"]
    end

    T1 --> H1["TimerCreateCpuProfiler::Collect<br/>TryAcquireLock on ManagedThreadInfo"]
    T2 --> H2["CollectStackSampleSignalHandler<br/>CanCollect: thread id, si_pid"]
    H1 --> GUARD{"dd_inside_wrapped_functions?<br/>SIGSEGV in uc_sigmask?"}
    H2 --> GUARD
    GUARD -->|"yes"| DISC["discard sample<br/>InsideWrappedFunction / InSegvHandler"]
    GUARD -->|"no"| SEL{"architecture"}

    subgraph X64 ["x64: Backtrace2Unwinder"]
        B1["unw_backtrace2<br/>UNW_INIT_SIGNAL_FRAME"] --> B2["libunwind fast trace<br/>.eh_frame for native code"]
        B2 --> B3["no proc info for JIT / R2R:<br/>frame pointer fallback"]
    end

    subgraph A64 ["arm64: HybridUnwinder"]
        H3["unw_init_local2<br/>UNW_INIT_SIGNAL_FRAME"] --> H4["UnwindNativeFrames: unw_step<br/>until ManagedCodeCache::IsManaged"]
        H4 -->|"managed IP"| H5["UnwindManagedFrames<br/>FP chain: [FP], [FP+8]<br/>IsValidFp, up to 8 native frames"]
        H4 -->|"UNW_STEP_FALLBACK_LR_NO_PROC_INFO<br/>or step error"| H6["stop"]
    end

    SEL -->|x64| B1
    SEL -->|arm64| H3

    B2 -. "iterate_phdr_function" .-> LIC["LibrariesInfoCache::DlIteratePhdr<br/>cached dl_phdr_info, shared_lock"]
    H4 -. "iterate_phdr_function,<br/>get_proc_name" .-> LIC
    H4 -.-> MCC["ManagedCodeCache::IsManaged<br/>500 us timed shared lock"]
    H5 -.-> MCC

    B3 --> OUT["Callstack: IPs only"]
    H5 --> OUT
    OUT --> RES["outside the handler:<br/>FrameStore resolves IPs<br/>ICorProfilerInfo, ManagedCodeCache"]
```

### 4.2 Components

All paths are under `profiler/src/ProfilerEngine/`.

- **`TimerCreateCpuProfiler`** ([`Datadog.Profiler.Native.Linux/TimerCreateCpuProfiler.cpp`][dd-timer]).
  `RegisterThreadImpl` calls `syscall(__NR_timer_create, ...)` with a per-thread CPU clock and
  `SIGEV_THREAD_ID`, so the kernel sends `SIGPROF` to the thread that consumed CPU.
  `CollectStackSampleSignalHandler` -> `Collect` gets `ManagedThreadInfo::CurrentThreadInfo`,
  takes the per-thread lock with `TryAcquireLock` only (`StackWalkLock`: "Do not call lock
  while being in the signal handler"), runs `CanCollect`, saves `errno`, gets a raw sample from
  a ring buffer (`_pProvider->GetRawSample()`), and calls
  `_pUnwinder->Unwind(ctx, rawCpuSample->Stack, stackBase, stackEnd, recorder)`.
- **`LinuxStackFramesCollector`** ([`Datadog.Profiler.Native.Linux/LinuxStackFramesCollector.cpp`][dd-collector]),
  wall time. The sampler thread takes `s_stackWalkInProgressMutex`, sets
  `s_pInstanceCurrentlyStackWalking`, sends `SIGUSR1` with `ProfilerSignalManager::SendSignal`
  (`tgkill`), and waits on a condition variable for up to 2 s. The handler
  (`CollectStackSampleSignalHandler`) takes the same mutex (the sampler released it in
  `wait_for`), checks `CanCollect` (thread id, `si_pid`, not in a `SIGSEGV` handler), calls
  `CollectCallStackCurrentThread`, then `NotifyStackWalkCompleted`.
- **`Backtrace2Unwinder`** (x64, [`Datadog.Profiler.Native.Linux/Backtrace2Unwinder.cpp`][dd-bt2]):
  one call to `unw_backtrace2(buffer, size, context, UNW_INIT_SIGNAL_FRAME)` from
  `DataDog/libunwind`. Native frames use `.eh_frame`. JIT and R2R code have no `.eh_frame`, so
  `libunwind` falls back to the `RBP` chain there.
- **`HybridUnwinder`** (arm64, [`Datadog.Profiler.Native.Linux/HybridUnwinder.cpp`][dd-hybrid]):
  - `UnwindNativeFrames`: `unw_get_reg(UNW_REG_IP)`, rejects IPs below `0x4000`, asks
    `ManagedCodeCache::IsManaged(ip)`, and calls `unw_step` until the IP is managed. It stops
    when `unw_get_cursor_snapshot` reports `UNW_STEP_FALLBACK_LR_NO_PROC_INFO` (an unsafe LR
    guess) or on a step error.
  - `UnwindManagedFrames`: walks the FP chain (`ip = [fp + 8]`, `fp = [fp]`). `IsValidFp`
    checks alignment, the stack bounds (`stackBase`, `stackEnd`) and monotonic growth. Up to
    8 consecutive non-managed IPs are skipped (the .NET 9/10 throw helpers), unknown IPs are
    recorded as `FrameStore::FakeUnknownIP`. The leaf case is a TODO in the code: "we may
    duplicate top frame in some cases".
- **`LibrariesInfoCache`** ([`Datadog.Profiler.Native.Linux/LibrariesInfoCache.cpp`][dd-libcache]).
  A worker thread (`DD_LibsCache`) copies the `dl_phdr_info` list with the real
  `dl_iterate_phdr`, and `StartImpl` registers `LibrariesInfoCache::DlIteratePhdr` with
  `unw_set_iterate_phdr_function`. In the signal handler, `libunwind` iterates the cached list
  under `std::shared_lock` instead of taking the loader lock. On arm64 it also replaces
  `get_proc_name` with a cached binary search. The cache is refreshed when the wrapper reports
  `dlopen`/`dlclose` (`dd_notify_libraries_cache_update`), or every second without the
  wrapper. `UpdateCache` never allocates while holding `_cacheLock`.
- **`Datadog.Linux.ApiWrapper`** ([`Datadog.Linux.ApiWrapper/functions_to_wrap.c`][dd-wrapper]),
  loaded with `LD_PRELOAD`. It wraps `dl_iterate_phdr`, `dlopen`, `dladdr`, `pthread_create`,
  `pthread_attr_init`, `pthread_getattr_default_np`, `pthread_setattr_default_np` and `fork`,
  and increments one byte of the TLS counter `functions_entered_counter` while inside them.
  `dd_inside_wrapped_functions()` returns that counter plus the "app is crashing" flag. Both
  handlers discard the sample (`DiscardReason::InsideWrappedFunction`) when it is not zero:
  this avoids the `dl_iterate_phdr` deadlock described in the file header, at the cost of the
  sample.
- **`ManagedCodeCache`** ([`Datadog.Profiler.Native/ManagedCodeCache.h`][dd-mcc-h],
  [`.cpp`][dd-mcc]). Filled from `JITCompilationFinished`, `ReJITCompilationFinished`,
  `DynamicMethodJITCompilationFinished` and `ModuleLoadFinished` callbacks (`ModuleUnloadFinished`
  removes a module), outside signal handlers. `IsManaged(ip)` answers "is this IP JIT or R2R code" in the handler. On Linux the
  locks are `ReaderWriterSpinningMutex` (atomics only); `IsManaged` uses a timed acquire
  (`SignalLockTimeout = 500 us`) and returns `std::nullopt` on timeout, and writers block the
  profiler signals with `ScopedProfilerSignalBlocker` (`pthread_sigmask`).

The unwinder is chosen in `CorProfilerCallback` ([`Datadog.Profiler.Native/CorProfilerCallback.cpp`][dd-cpc])
and `InitializeUnwinder` ([`Datadog.Profiler.Native.Linux/OsSpecificApi.cpp`][dd-osapi]):
`HybridUnwinder` under `ARM64`, `Backtrace2Unwinder` otherwise. The handler only stores IPs;
`FrameStore` resolves them to functions later, on a profiler thread.

### 4.3 Remaining gaps

- **Dynamic-linker activity.** Samples are dropped while the thread is inside a wrapped
  function (`InsideWrappedFunction`), which is frequent at startup and during exception
  unwinding (`libgcc` calls `dl_iterate_phdr`).
- **Leaf, prolog and epilog frames in managed code.** Both unwinders use the FP chain in
  managed code (x64 through `libunwind`'s fallback, arm64 directly), so they have the same
  prolog/epilog caller drop as `opentelemetry-ebpf-profiler`, and `HybridUnwinder` may
  duplicate the top frame in leaf methods.
- **Stubs.** Precode, fixup precode and other stubs have no frame record and no `.eh_frame`;
  a sample in a stub can lose or misattribute the caller.
- **Lock timeouts.** `ManagedCodeCache::IsManaged` gives up after 500 us under JIT write
  pressure, and the walk stops (`FailedIsManaged`).
- **Fault safety.** Memory reads are direct: `IsValidFp` bounds checks protect the FP walk,
  and `CanCollect` skips samples taken inside a `SIGSEGV` handler, but there is no fault
  recovery like `bpf_probe_read_user`.

### 4.4 Comparison matrix

| | CoreCLR `DoStackSnapshot` | `opentelemetry-ebpf-profiler` | `Datadog.Profiler.Native.Linux` |
| --- | --- | --- | --- |
| **Execution context** | In process. On Linux: the thread itself (modes A, B) or any thread after `SuspendRuntime` (mode D). No OS-suspended cross-thread mode | Kernel `perf_event` eBPF program on the interrupted thread; Go agent out of process | In process, in a `SIGPROF` or `SIGUSR1` handler on the sampled thread |
| **Async-signal safety** | No: locks, `libunwind` for native seeds, thread state writes (section 2) | Not applicable: no code runs in the target; eBPF is verified and bounded | Mostly: try-locks and timed spin locks, cached `dl_phdr_info`, discards inside wrapped loader functions; the `SIGUSR1` path uses a `std::mutex` shared only with the sampler thread |
| **Kernel privileges** | None | Root or `CAP_BPF` + `CAP_PERFMON` (or `CAP_SYS_ADMIN`), Linux >= 5.10 | None (`LD_PRELOAD` of the wrapper) |
| **Native/managed transitions** | Exact on the managed side: explicit `Frame` chain (`InlinedCallFrame`, `TransitionFrame`); native frames are one marker with `FunctionID` 0 | Native via precomputed `.eh_frame` stack deltas, managed via FP; transitions are seen as real machine frames, no `Frame` chain needed | Native via `libunwind` and `.eh_frame`, managed via FP; arm64 detects the switch with `ManagedCodeCache::IsManaged`; up to 8 native frames skipped inside managed code |
| **Prolog / epilog / leaf accuracy** | Exact for managed frames (`RUNTIME_FUNCTION`/`UNWIND_INFO`, epilog detection); leaf without unwind info via `VirtualUnwindLeafCallFrame` | Caller dropped in prolog/epilog (FP only); leaf stubs handled with `LR` (arm64) or `[SP]` (x64) | Caller dropped in prolog/epilog; arm64 may duplicate the top frame in leaf methods; stubs not handled |
| **R2R and collectible ALC** | Both: R2R through `ReadyToRunJitManager`, collectible ranges through `ReaderLockHolder` | R2R ranges and PE `RUNTIME_FUNCTION` tables; collectible JIT heaps are found when `SynchronizeMappings` runs, with a delay | R2R and JIT ranges from profiler callbacks (`ModuleLoadFinished`, `ModuleUnloadFinished`); IPs resolved after the sample |
| **Inlining / OSR visibility** | One frame per real method; inlinees not reported; `IsNoMetadata` (LCG) frames skipped | No inlinees; OSR shows a duplicate frame | No inlinees; OSR frames resolved by IP, FP chain may show the Tier0 frame record too |
| **Bad-pointer fault safety** | `PAL_TRY`/`PAL_EXCEPT` + `AVInRuntimeImplOkayHolder`, relies on the PAL `SIGSEGV` handler | Fault-safe by design: `bpf_probe_read_user` returns an error | Bounds checks only (`IsValidFp`, stack bounds); a bad read crashes the process |
| **.NET version maintenance** | None: part of the runtime | High: hardcoded offsets for .NET 6 to 8, cDAC descriptor from .NET 9, two nibble map programs, version gate `< 11.0.0` | Low: relies on frame pointers and the stable `ICorProfilerInfo` callbacks |

---

## Appendix: stack layout with native, managed and explicit frames

The stack below is a managed thread on x64 that called a P/Invoke, which called back into
managed code through a reverse P/Invoke stub, and is now running native code in
`libcoreclr.so` from a JIT helper. The stack grows down: the top of the diagram is the
most recent frame. `Thread::m_pFrame` points at the most recent explicit `Frame`, and each
`Frame` points at the older one with `m_Next`.

```mermaid
flowchart TB
    subgraph STACK ["Machine stack, most recent at the top"]
        direction TB
        N2["native: libcoreclr.so helper<br/>frame pointer optional, .eh_frame"]
        TF["TransitionFrame in a stub<br/>saved callee-saved registers,<br/>return address into JIT code"]
        M3["managed JIT: Callback<br/>RBP frame record: saved RBP, return address"]
        RV["reverse P/Invoke stub<br/>U2M transition"]
        N1["native: libfoo.so<br/>.eh_frame only"]
        ICF["InlinedCallFrame inside Caller's frame<br/>m_pCallSiteSP, m_pCalleeSavedFP,<br/>m_pCallerReturnAddress"]
        M2["managed R2R: Caller<br/>RBP frame record"]
        M1["managed JIT: Main<br/>RBP frame record"]
        N0["native: host, libcoreclr.so entry"]
    end

    THR["Thread::m_pFrame"] --> TF
    TF -- "m_Next" --> ICF
    ICF -- "m_Next" --> FT["FRAME_TOP"]

    M3 -. "FP chain" .-> M2
    M2 -. "FP chain" .-> M1

    DSSW["DoStackSnapshot:<br/>Frame chain jumps over native"] --> TF
    OTW["ebpf-profiler and HybridUnwinder:<br/>FP for managed, .eh_frame for native"] --> M3
```

How each unwinder walks it:

- **`DoStackSnapshot`** starts at the seed or at `Thread::m_pFrame`. `TransitionFrame`
  restores the registers of `Callback`, `Callback` is unwound with its `UNWIND_INFO`, the
  reverse P/Invoke boundary is reported as a native marker, then the `InlinedCallFrame`
  (active: `m_pCallerReturnAddress != 0`) gives `Caller`'s `SP`, `FP` and return address. It
  never reads `libfoo.so` frames.
- **`opentelemetry-ebpf-profiler`** walks every machine frame: `.eh_frame` stack deltas for
  `libcoreclr.so` and `libfoo.so`, FP for `Callback`, `Caller` and `Main`, and the stub
  rules for frameless stubs. It does not read `Frame` objects.
- **`HybridUnwinder`** uses `libunwind` until the first managed IP (`Callback`), then follows
  the FP chain. The reverse P/Invoke and `libfoo.so` frames are crossed only if their code
  keeps `FP` (up to 8 non-managed frames), otherwise the walk stops at `Callback`.
  **`Backtrace2Unwinder`** lets `libunwind` handle the whole stack (`.eh_frame` for native,
  `RBP` fallback for managed).

<!-- dotnet/runtime at 607c73da -->
[rt]: https://github.com/dotnet/runtime/tree/607c73da6652f6614c07829ff1e54934fec77771
[proftoee]: https://github.com/dotnet/runtime/blob/607c73da6652f6614c07829ff1e54934fec77771/src/coreclr/vm/proftoeeinterfaceimpl.cpp
[stackwalk]: https://github.com/dotnet/runtime/blob/607c73da6652f6614c07829ff1e54934fec77771/src/coreclr/vm/stackwalk.cpp
[codeman]: https://github.com/dotnet/runtime/blob/607c73da6652f6614c07829ff1e54934fec77771/src/coreclr/vm/codeman.cpp
[codemanh]: https://github.com/dotnet/runtime/blob/607c73da6652f6614c07829ff1e54934fec77771/src/coreclr/vm/codeman.h
[jitinterface]: https://github.com/dotnet/runtime/blob/607c73da6652f6614c07829ff1e54934fec77771/src/coreclr/vm/jitinterface.cpp
[eetwain]: https://github.com/dotnet/runtime/blob/607c73da6652f6614c07829ff1e54934fec77771/src/coreclr/vm/eetwain.cpp
[eetwainh]: https://github.com/dotnet/runtime/blob/607c73da6652f6614c07829ff1e54934fec77771/src/coreclr/inc/eetwain.h
[threadsh]: https://github.com/dotnet/runtime/blob/607c73da6652f6614c07829ff1e54934fec77771/src/coreclr/vm/threads.h
[threadscpp]: https://github.com/dotnet/runtime/blob/607c73da6652f6614c07829ff1e54934fec77771/src/coreclr/vm/threads.cpp
[threadsuspend]: https://github.com/dotnet/runtime/blob/607c73da6652f6614c07829ff1e54934fec77771/src/coreclr/vm/threadsuspend.cpp
[switches]: https://github.com/dotnet/runtime/blob/607c73da6652f6614c07829ff1e54934fec77771/src/coreclr/inc/switches.h
[spinlock]: https://github.com/dotnet/runtime/blob/607c73da6652f6614c07829ff1e54934fec77771/src/coreclr/vm/spinlock.h
[clrhost]: https://github.com/dotnet/runtime/blob/607c73da6652f6614c07829ff1e54934fec77771/src/coreclr/inc/clrhost.h
[ebr]: https://github.com/dotnet/runtime/blob/607c73da6652f6614c07829ff1e54934fec77771/src/coreclr/vm/ebr.cpp
[framesh]: https://github.com/dotnet/runtime/blob/607c73da6652f6614c07829ff1e54934fec77771/src/coreclr/vm/frames.h
[framescpp]: https://github.com/dotnet/runtime/blob/607c73da6652f6614c07829ff1e54934fec77771/src/coreclr/vm/frames.cpp
[cgenamd64]: https://github.com/dotnet/runtime/blob/607c73da6652f6614c07829ff1e54934fec77771/src/coreclr/vm/amd64/cgenamd64.cpp
[pinvokestubs]: https://github.com/dotnet/runtime/blob/607c73da6652f6614c07829ff1e54934fec77771/src/coreclr/vm/amd64/pinvokestubs.S
[excepcpu]: https://github.com/dotnet/runtime/blob/607c73da6652f6614c07829ff1e54934fec77771/src/coreclr/vm/amd64/excepcpu.h
[excepamd64]: https://github.com/dotnet/runtime/blob/607c73da6652f6614c07829ff1e54934fec77771/src/coreclr/vm/amd64/excepamd64.cpp
[exceptionhandling]: https://github.com/dotnet/runtime/blob/607c73da6652f6614c07829ff1e54934fec77771/src/coreclr/vm/exceptionhandling.cpp
[excep]: https://github.com/dotnet/runtime/blob/607c73da6652f6614c07829ff1e54934fec77771/src/coreclr/vm/excep.cpp
[unw-base]: https://github.com/dotnet/runtime/blob/607c73da6652f6614c07829ff1e54934fec77771/src/coreclr/unwinder/baseunwinder.h
[unw-amd64]: https://github.com/dotnet/runtime/blob/607c73da6652f6614c07829ff1e54934fec77771/src/coreclr/unwinder/amd64/unwinder.cpp
[unw-arm64]: https://github.com/dotnet/runtime/blob/607c73da6652f6614c07829ff1e54934fec77771/src/coreclr/unwinder/arm64/unwinder.cpp
[sehunwind]: https://github.com/dotnet/runtime/blob/607c73da6652f6614c07829ff1e54934fec77771/src/coreclr/pal/src/exception/seh-unwind.cpp
[signalcpp]: https://github.com/dotnet/runtime/blob/607c73da6652f6614c07829ff1e54934fec77771/src/coreclr/pal/src/exception/signal.cpp
[libunwind]: https://github.com/dotnet/runtime/tree/607c73da6652f6614c07829ff1e54934fec77771/src/native/external/libunwind

<!-- open-telemetry/opentelemetry-ebpf-profiler at 0a250cdc -->
[ot]: https://github.com/open-telemetry/opentelemetry-ebpf-profiler/tree/0a250cdc1999c7dc9b1ecbe7dbaca66927343c6e
[ot-internals]: https://github.com/open-telemetry/opentelemetry-ebpf-profiler/blob/0a250cdc1999c7dc9b1ecbe7dbaca66927343c6e/doc/internals.md
[ot-native]: https://github.com/open-telemetry/opentelemetry-ebpf-profiler/blob/0a250cdc1999c7dc9b1ecbe7dbaca66927343c6e/support/ebpf/native_stack_trace.ebpf.c
[ot-native-h]: https://github.com/open-telemetry/opentelemetry-ebpf-profiler/blob/0a250cdc1999c7dc9b1ecbe7dbaca66927343c6e/support/ebpf/native_stack_trace.h
[ot-dotnet-ebpf]: https://github.com/open-telemetry/opentelemetry-ebpf-profiler/blob/0a250cdc1999c7dc9b1ecbe7dbaca66927343c6e/support/ebpf/dotnet_tracer.ebpf.c
[ot-tracemgmt]: https://github.com/open-telemetry/opentelemetry-ebpf-profiler/blob/0a250cdc1999c7dc9b1ecbe7dbaca66927343c6e/support/ebpf/tracemgmt.h
[ot-types]: https://github.com/open-telemetry/opentelemetry-ebpf-profiler/blob/0a250cdc1999c7dc9b1ecbe7dbaca66927343c6e/support/ebpf/types.h
[ot-dotnet]: https://github.com/open-telemetry/opentelemetry-ebpf-profiler/blob/0a250cdc1999c7dc9b1ecbe7dbaca66927343c6e/interpreter/dotnet/dotnet.go
[ot-pe]: https://github.com/open-telemetry/opentelemetry-ebpf-profiler/blob/0a250cdc1999c7dc9b1ecbe7dbaca66927343c6e/interpreter/dotnet/pe.go
[ot-data]: https://github.com/open-telemetry/opentelemetry-ebpf-profiler/blob/0a250cdc1999c7dc9b1ecbe7dbaca66927343c6e/interpreter/dotnet/data.go
[ot-instance]: https://github.com/open-telemetry/opentelemetry-ebpf-profiler/blob/0a250cdc1999c7dc9b1ecbe7dbaca66927343c6e/interpreter/dotnet/instance.go
[ot-method]: https://github.com/open-telemetry/opentelemetry-ebpf-profiler/blob/0a250cdc1999c7dc9b1ecbe7dbaca66927343c6e/interpreter/dotnet/method.go

<!-- dd-trace-dotnet (relative links) -->
[dd-timer]: ../src/ProfilerEngine/Datadog.Profiler.Native.Linux/TimerCreateCpuProfiler.cpp
[dd-collector]: ../src/ProfilerEngine/Datadog.Profiler.Native.Linux/LinuxStackFramesCollector.cpp
[dd-bt2]: ../src/ProfilerEngine/Datadog.Profiler.Native.Linux/Backtrace2Unwinder.cpp
[dd-hybrid]: ../src/ProfilerEngine/Datadog.Profiler.Native.Linux/HybridUnwinder.cpp
[dd-libcache]: ../src/ProfilerEngine/Datadog.Profiler.Native.Linux/LibrariesInfoCache.cpp
[dd-osapi]: ../src/ProfilerEngine/Datadog.Profiler.Native.Linux/OsSpecificApi.cpp
[dd-wrapper]: ../src/ProfilerEngine/Datadog.Linux.ApiWrapper/functions_to_wrap.c
[dd-mcc-h]: ../src/ProfilerEngine/Datadog.Profiler.Native/ManagedCodeCache.h
[dd-mcc]: ../src/ProfilerEngine/Datadog.Profiler.Native/ManagedCodeCache.cpp
[dd-cpc]: ../src/ProfilerEngine/Datadog.Profiler.Native/CorProfilerCallback.cpp
