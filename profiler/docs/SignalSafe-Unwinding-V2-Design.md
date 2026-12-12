# Signal-Safe Unwinding V2: cDAC, CoreCLR Reuse, and Three Unwinding Candidates

This document answers one question: what should CoreCLR expose so that the Linux profiler can
walk managed stacks from inside a `SIGPROF` / `SIGUSR1` handler? It studies the `cDAC`
(`StackWalk` contract), how `ClrMD` uses it, and which CoreCLR C++ parts can be reused. It then
specifies three candidates:

- **Candidate A, `DoStackSnapshotSignalSafe`** (execution API): the CLR walks the stack inside
  the signal handler.
- **Candidate B, `GetCodeUnwindInfo`** (unwind-data API): the CLR gives per-code-version unwind
  data outside signals. The profiler unwinds by hand (B1) or feeds `DataDog/libunwind` (B2).
- **Candidate C, "B-lite"** (frame-pointer walk, inspired by `opentelemetry-ebpf-profiler`): the
  profiler walks the `FP` chain, classifies IPs with coarse code ranges taken from CoreCLR, and
  fixes frame 0 outside the signal. No `UNWIND_INFO` interpretation and no per-method cache.

The companion document [DoStackSnapshot-And-Unwinders.md](DoStackSnapshot-And-Unwinders.md)
(added by [PROF-17183](https://datadoghq.atlassian.net/browse/PROF-17183)) describes
`DoStackSnapshot` v1, its signal hazards, `opentelemetry-ebpf-profiler`, and the current
`Datadog.Profiler.Native.Linux` unwinders. This document does not repeat that material.

## Contents

- [0. Sources and conventions](#0-sources-and-conventions)
- [1. cDAC architecture and ClrMD integration](#1-cdac-architecture-and-clrmd-integration)
- [2. Reuse matrix: cDAC vs CoreCLR C++ internals](#2-reuse-matrix-cdac-vs-coreclr-c-internals)
- [3. Candidate A: DoStackSnapshotSignalSafe](#3-candidate-a-dostacksnapshotsignalsafe)
- [4. Candidate B: GetCodeUnwindInfo](#4-candidate-b-getcodeunwindinfo)
- [5. Candidate C: frame-pointer walk with CoreCLR code ranges (B-lite)](#5-candidate-c-frame-pointer-walk-with-coreclr-code-ranges-b-lite)
- [6. Comparison, scoping, and benchmark plan](#6-comparison-scoping-and-benchmark-plan)
- [Appendix A. API Proposal draft: Candidate A](#appendix-a-api-proposal-draft-candidate-a)
- [Appendix B. API Proposal draft: Candidate B](#appendix-b-api-proposal-draft-candidate-b)
- [Appendix C. API Proposal draft: Candidate C](#appendix-c-api-proposal-draft-candidate-c)

## 0. Sources and conventions

| Repository | Revision | Citation prefix |
|---|---|---|
| `dotnet/runtime` | `607c73da665` (2026-12-11, `main`) | `runtime:` |
| `DataDog/dd-trace-dotnet` | `d89223ca76` (`master`) | `dd:` |
| `microsoft/clrmd` | `main` (`ClrInfo.cs` last changed in `a2d396b9`, 2026-10-28) | `clrmd:` |
| `DataDog/libunwind` | branches `gleocadie/v1.8.3-custom-1` and `-custom-4` (the files cited are identical) | `libunwind:` |
| `open-telemetry/opentelemetry-ebpf-profiler` | `0a250cdc` (`main`, same pin as [DoStackSnapshot-And-Unwinders.md](DoStackSnapshot-And-Unwinders.md)) | `otel:` |

A citation is `prefix:path:line`. `cdac/` is short for `runtime:src/native/managed/cdac/`.
`StackWalk/` is short for
`cdac/Microsoft.Diagnostics.DataContractReader.Contracts/Contracts/StackWalk/`.

Facts checked against the sources that differ from the ticket's assumptions:

- `dd-trace-dotnet` `master` pins `DataDog/libunwind` **`v1.8.3-custom-4`**, not `custom-1`
  (`dd:build/cmake/FindLibunwind.cmake:1`). The libunwind code cited below is the same in both.
- `_U_dyn_register` takes a **`pthread_mutex_t`**, not a `pthread_rwlock_t`
  (`libunwind:include/libunwind_i.h:209-210`, `src/mi/dyn-register.c`). Readers walk the list
  with no lock at all (`src/mi/Gfind_dynamic_proc_info.c`, `local_find_proc_info`).
- `PInvokeCalliFrame` no longer exists in the VM. It is absent from
  `runtime:src/coreclr/vm/FrameTypes.h:8-39`. Only the cDAC keeps a data type for it
  (`cdac/Microsoft.Diagnostics.DataContractReader.Contracts/DataType.cs:197`).
- `libunwind-lib` is a `dd-trace-dotnet` target (`dd:build/cmake/FindLibunwind.cmake:74`). In
  `dotnet/runtime` the target is `libunwind`, an OBJECT library
  (`runtime:src/native/external/libunwind_extras/CMakeLists.txt:116`).
- There is no CMake target that builds `mscordaccore_universal`. It is built by MSBuild
  (`runtime:src/native/managed/compile-native.proj:13`). CMake only has the `cdac_api` header
  target (`cdac/cmake/CMakeLists.txt:1-2`).
- Cross-thread `DoStackSnapshot` returns `E_NOTIMPL` on Linux, because
  `PLATFORM_SUPPORTS_SAFE_THREADSUSPEND` is only defined on Windows
  (`runtime:src/coreclr/inc/switches.h:73-79`, `runtime:src/coreclr/vm/proftoeeinterfaceimpl.cpp:8659-8661`).
- `ClrMD`'s `Migrating4.md` says `CreateRuntime()` tries the cDAC automatically. The code on
  `main` only tries entries of kind `Dac` (`clrmd:src/Microsoft.Diagnostics.Runtime/ClrInfo.cs:191`).
  See [1.4](#14-how-clrmd-40-uses-the-cdac).

## 1. cDAC architecture and ClrMD integration

```mermaid
flowchart TB
    subgraph Tools["Diagnostic tools (out of process)"]
        SOS["SOS / dotnet-dump"]
        CLRMD["ClrMD 4.x<br/>DataTarget, ClrInfo.DebuggingLibraries"]
        TESTS["cDAC tests and cdac-dump-inspect<br/>ClrMdDumpHost, DumpHelpers"]
    end
    subgraph Legacy["Legacy DAC: libmscordaccore.so (C++)"]
        CLRDATA["CLRDataCreateInstance<br/>daccess.cpp:6555"]
        CDACCPP["CDAC::Create<br/>cdac.cpp:120"]
    end
    subgraph Universal["mscordaccore_universal (C#, NativeAOT shared library)"]
        ENTRY["Entrypoints.cs<br/>cdac_reader_init, CLRDataCreateInstance"]
        SOSIMPL["SOSDacImpl<br/>ISOSDacInterface*, IXCLRDataProcess<br/>Lock ApiLock"]
        TARGET["ContractDescriptorTarget<br/>Dictionary caches, VirtualReadException"]
        CONTRACTS["Contracts: Thread, ExecutionManager,<br/>StackWalk_1, FrameIterator, AMD64/ARM64Unwinder"]
    end
    subgraph Runtime["Target process: libcoreclr.so"]
        DESC["DotNetRuntimeContractDescriptor<br/>JSON + pointer_data"]
        STATE["Runtime state: Thread::m_pFrame,<br/>RangeSectionMap, code headers"]
    end
    SOS -->|"DOTNET_ENABLE_CDAC=1"| CLRDATA
    CLRDATA --> CDACCPP
    CDACCPP -->|"cdac_reader_init / create_sos_interface"| ENTRY
    CLRMD -->|"CDac DebugLibraryInfo path, CLRDataCreateInstance export"| ENTRY
    TESTS -->|"DataTarget.LoadDump + ContractDescriptorTarget.Create"| TARGET
    ENTRY --> SOSIMPL
    SOSIMPL --> CONTRACTS
    CONTRACTS --> TARGET
    TARGET -->|"read callbacks"| DESC
    TARGET -->|"read callbacks"| STATE
```

### 1.1 Contract descriptor: lock-free offsets and global addresses

The runtime exports one static, read-only structure that tells any reader where things are.

- The layout is `DotNetRuntimeContractDescriptor { magic, flags, descriptor_size, descriptor,
  pointer_data_count, pad0, pointer_data }` (`runtime:docs/design/datacontracts/contract-descriptor.md:21-30`).
  The magic is `DNCCDAC\0` (`:33`). The `descriptor` is a UTF-8 JSON string (`:46-48`). The C
  symbol must be exported as `DotNetRuntimeContractDescriptor` (`:97-104`).
- The C++ definition is generated from
  `runtime:src/coreclr/debug/datadescriptor-shared/contract-descriptor.c.in:16-26`, exported with
  `visibility("default")` (`:6-10`). The CoreCLR instance is produced by
  `generate_data_descriptors(... CONTRACT_NAME "DotNetRuntimeContractDescriptor" ... EXPORT_VISIBLE)`
  (`runtime:src/coreclr/vm/datadescriptor/CMakeLists.txt:19-23`).
- **Offsets come from `cdac_data<T>`.** The primary template is empty
  (`runtime:src/coreclr/inc/cdacdata.h:27-30`). A type grants access with
  `friend struct ::cdac_data<Thread>;` (`runtime:src/coreclr/vm/threads.h:3838`). The
  specialization holds `static constexpr` offsets, for example
  `Frame = offsetof(Thread, m_pFrame)` (`threads.h:3850`). The data descriptor lists the field:
  `CDAC_TYPE_FIELD(Thread, T_POINTER, Frame, cdac_data<Thread>::Frame)`
  (`runtime:src/coreclr/vm/datadescriptor/datadescriptor.inc:43`).
- **The JSON is built at compile time.** `datadescriptor.cpp` compiles the `.inc` into a
  `BlobDataDescriptor` object (magic `DACBLOB`,
  `runtime:src/coreclr/debug/datadescriptor-shared/datadescriptor.cpp:251,317-318`).
  `cdac-build-tool` reads that blob and writes the JSON string into the descriptor
  (`runtime:src/coreclr/clrdatadescriptors.cmake:3,33,57`).
- **Global addresses use an index.** A value written as `[n]` is an index into `pointer_data`
  (`runtime:docs/design/datacontracts/data_descriptor.md:290-301`). The array is
  `constexpr`-initialized (`runtime:src/coreclr/debug/datadescriptor-shared/contractpointerdata.cpp:7-16`).

Result: a reader never calls into the runtime and never takes a runtime lock to learn an offset
or a global address. The data is constant for the life of the process. This is the one cDAC
piece that is directly useful in a signal handler (see [2](#2-reuse-matrix-cdac-vs-coreclr-c-internals)),
but only as **data parsed once at startup**, not through the C# reader.

### 1.2 `mscordaccore_universal`: NativeAOT library bridged to the SOS COM interfaces

- The project sets `<NeedsAotPublish>true</NeedsAotPublish>`
  (`cdac/mscordaccore_universal/mscordaccore_universal.csproj:3`), which imports
  `native-library.props` (`runtime:src/native/managed/Directory.Build.props:8`) with
  `PublishAot=true` and `SelfContained=true` (`runtime:src/native/managed/native-library.props:3-9`).
  `compile-native.proj` builds it as a shared library (`NativeLibKind=shared`, `:4`, `:13`, `:26`)
  under the `tools.cdac` subset (`runtime:eng/Subsets.props:469-474`).
- **Exports** (`cdac/mscordaccore_universal/Entrypoints.cs`):
  - `cdac_reader_init` (`:34`) wraps the native read/write/context callbacks in managed lambdas,
    calls `ContractDescriptorTarget.Create` (`:104`), and allocates
    `GCHandle.Alloc(new CdacHandle(target, new Lock()))` (`:150`).
  - `cdac_reader_create_sos_interface` (`:184`) returns
    `new Legacy.SOSDacImpl(target, legacyImpl, ApiLock)` (`:203`).
  - `CLRDataCreateInstance` (`:329`) is the entry point used by `ClrMD`. It finds the descriptor
    through `ICLRContractLocator.GetContractDescriptor`
    (`cdac/Microsoft.Diagnostics.DataContractReader.Legacy/Entrypoints/EntrypointHelpers.cs:80-85`).
  - Every export catches `Exception` and returns `ex.HResult` (for example `Entrypoints.cs:154`).
- **The COM bridge** is `SOSDacImpl`, a `[GeneratedComClass]` that implements `ISOSDacInterface`
  to `ISOSDacInterface19`
  (`cdac/Microsoft.Diagnostics.DataContractReader.Legacy/SOSDacImpl.cs:32-37`), plus
  `IXCLRDataProcess` (`SOSDacImpl.IXCLRDataProcess.cs:23`). Each method takes
  `_apiLock.EnterScope()` and maps exceptions to `HRESULT`s (for example `GetThreadStoreData`,
  `SOSDacImpl.cs:4576`). The file has 165 `EnterScope` calls and 113 `catch (Exception)` blocks.
- **The legacy DAC loads it on request.** `CLRDataCreateInstance`
  (`runtime:src/coreclr/debug/daccess/daccess.cpp:6555`) reads `DOTNET_ENABLE_CDAC` (`:6578`),
  finds `DotNetRuntimeContractDescriptor` in the target (`:6588`), and calls `CDAC::Create`
  (`:6594`). `CDAC::Create` loads `mscordaccore_universal` from the DAC's directory
  (`runtime:src/coreclr/debug/daccess/cdac.cpp:10,14-40`) and calls `cdac_reader_init` with
  callbacks that forward to `ICorDebugDataTarget` (`cdac.cpp:47-117,126,136`).

### 1.3 How `StackWalk_1` interleaves Windows-style unwinding with `Thread::m_pFrame`

The algorithm is the native `StackFrameIterator` re-expressed in C#
(`runtime:docs/design/datacontracts/StackWalk.md:287-300`): unwind managed code with unwind info
until the IP leaves managed code, then use the next explicit ("capital F") `Frame` as a
checkpoint to re-enter managed code.

- **States.** `StackWalkState` has `Complete`, `Error`, `Frameless`, `InitialNativeContext`,
  `NativeMarker`, `Frame`, `SkippedFrame`
  (`cdac/Microsoft.Diagnostics.DataContractReader.Abstractions/Contracts/IStackWalk.cs:18-39`).
- **Setup.** `CreateStackWalk(ThreadData)` (`StackWalk/StackWalk_1.cs:166-175`) gets the
  thread context, picks `Frameless` if `IsManaged(IP)` else `InitialNativeContext`, creates a
  `FrameIterator` and starts `RunStackWalk`, an iterator method (`yield return` at `:274`, `:279`).
  A caller-provided context goes through `SetupContext` (`:177-232`), which aligns the `Frame`
  chain with the seed (`StackWalk.md:798-807`).
- **Step.** `Next()` (`StackWalk_1.cs:856-978`) switches on the state:
  - `Frameless` calls `handle.Unwind`, which uses `RUNTIME_FUNCTION` / `UNWIND_INFO`
    (`:882-891`). Unwinding is done by `AMD64Unwinder.Unwind` (`StackWalk/Context/AMD64/AMD64Unwinder.cs:36`)
    or `ARM64Unwinder.Unwind` (`StackWalk/Context/ARM64/ARM64Unwinder.cs:52`). Both find the
    function entry through `IExecutionManager.GetCodeBlockHandle` / `GetUnwindInfo`.
  - `Frame` calls `FrameIterator.UpdateContextFromCurrentFrame`, with special handling for an
    active `InlinedCallFrame` (`:922-970`).
  - `SkippedFrame` advances the `Frame` chain only.
  - `UpdateState` (`:980-1043`) re-classifies with `IsManaged(IP)` (`:1445-1454`) and
    `FrameIter.IsValid()`. This is where the managed unwind and the `Frame` chain interleave.
  - `CheckForSkippedFrames` (`:1050-1065`) compares the `Frame` address with the caller SP. A
    `Frame` below the caller SP lives inside the current managed frame (for example an inlined
    P/Invoke `InlinedCallFrame`).
- **The `Frame` chain.** `FrameIterator` starts at `ThreadData.Frame`, which is
  `Thread::m_pFrame` (`StackWalk/FrameHandling/FrameIterator.cs:26-32`; field at
  `runtime:src/coreclr/vm/threads.h:917`). It follows `Frame::m_Next` until `FRAME_TOP`
  (all ones). `FrameHelpers.GetFrameType` maps the frame identifier to a `FrameType`
  (`FrameHelpers.cs:15-50,79-93`) and `UpdateContextFromFrame` (`:334-400`) applies the per-type
  rules from `StackWalk.md:479-597` (`InlinedCallFrame` restores IP/SP/FP only; the
  `TransitionFrame` family restores IP, SP and callee-saved registers from the `TransitionBlock`).
- **Unwind data model.** The contract states that unwinding delegates to the Windows-style
  algorithms of `runtime:src/coreclr/unwinder/` on every platform (`StackWalk.md:136`). ARM64
  `pac` opcodes strip the PAC bits with the `PlatformMetadata` mask; return addresses are not
  authenticated (`StackWalk.md:141`, `cdac/.../CodePointerUtils.cs:43-52`).

### 1.4 How ClrMD 4.0 uses the cDAC

- **What the doc says.** `Migrating4.md` ("cDAC support", `clrmd:doc/Migrating4.md:375-380`):
  "The universal DAC binary is named `mscordaccore_universal` and is enumerated alongside the
  traditional platform-specific DAC in `ClrInfo.DebuggingLibraries`. No consumer action is
  required — `CreateRuntime()` automatically tries available DAC binaries."
- **What the code does.**
  - `DebugLibraryKind` has `Dac`, `Dbi`, `CDac`
    (`clrmd:src/Microsoft.Diagnostics.Runtime/DebugLibraryKind.cs:10`).
  - `DotNetClrInfoProvider` reads the `DotNetRuntimeContractDescriptor` export of the runtime
    module. If it exists, it adds a `CDac` entry for `mscordaccore_universal` located next to
    `ClrMD` itself (`AppContext.BaseDirectory`)
    (`clrmd:src/Microsoft.Diagnostics.Runtime/Implementation/DotNetClrInfoProvider.cs:33-40,198-217`).
    It sets `ClrInfo.DebuggingLibraries` and `ClrInfo.ContractDescriptorAddress` (`:229-231`;
    properties at `ClrInfo.cs:73,83`).
  - `ClrInfo.GetDacLibraryFromPath` only iterates entries with `Kind == DebugLibraryKind.Dac`
    (`ClrInfo.cs:191`). So on `main`, `CreateRuntime()` without a path does **not** try the
    cDAC. A consumer uses it with `clrInfo.CreateRuntime(cdacPath)` (`ClrInfo.cs:125,133`) or
    `DataTarget.CreateDacServices` (`DataTarget.cs:55-66`).
  - `DacLibrary` calls the cDAC's `CLRDataCreateInstance` export (`DacLibrary.cs:135`) with a
    `DacDataTarget` that implements `ICLRContractLocator` (`DacDataTarget.cs:17,26,35`). It never
    unloads the library: "The cDAC (mscordaccore_universal) is a NativeAOT library that cannot be
    safely unloaded on any platform" (`DacLibrary.cs:111-116`).
- **So ClrMD talks COM, not contracts.** ClrMD receives an `IXCLRDataProcess` / `ISOSDacInterface*`
  object (`SOSDacImpl`). It never calls the C# `IStackWalk` contract. Stack walks go through
  `ClrDataStackWalk` (`cdac/Microsoft.Diagnostics.DataContractReader.Legacy/ClrDataStackWalk.cs:39,81`),
  which takes the API lock and enumerates `CreateStackWalk(...)`.
- **The cDAC's own tools pair ClrMD with the contracts directly.**
  - `ClrMdDumpHost` opens a dump with `DataTarget.LoadDump` (`cdac/tests/TestInfrastructure/ClrMdDumpHost.cs:45-50`),
    exposes `ReadFromTarget` (`:56-105`) and finds the descriptor export (`:131-166`).
    `DumpTestBase` passes these to `ContractDescriptorTarget.Create` (`DumpTestBase.cs:108-119`).
  - `cdac-dump-inspect` (`cdac/scripts/cdac-dump-inspect.csproj:12-15`) does
    `DataTarget.LoadDump` then `DumpHelpers.CreateCdacTarget` then `GetContract<IStackWalk>()`
    (`cdac/scripts/StacksCommand.cs:47-48`, `DumpHelpers.cs:63-77`).
  - The runtime repository references `Microsoft.Diagnostics.Runtime` `4.2.752101`
    (`runtime:eng/Versions.props:158`).

### 1.5 Why `mscordaccore_universal` cannot run in a signal handler

| Hazard | Evidence |
|---|---|
| Managed runtime with a GC | NativeAOT shared library (`native-library.props:3`); `GCHandle.Alloc` at init (`Entrypoints.cs:150`). A GC or allocation inside a signal handler that interrupted `malloc` or the NativeAOT allocator deadlocks or corrupts the heap. |
| Locks | `System.Threading.Lock` `_apiLock.EnterScope()` on every COM API (`SOSDacImpl.cs`, 165 calls; `ClrDataStackWalk.cs:87`; `CoreCLRContracts.cs:105-107`). |
| Allocations per frame | `Context.Clone()` per yielded frame (`StackWalk_1.cs:156`, `:1179`); `new AMD64Unwinder` / `new ARM64Unwinder` per unwind (`AMD64Context.cs:61-64`, `ARM64Context.cs:67-70`); `Enum.GetValues` + string concatenation per frame (`FrameHelpers.cs:79-93`); `new XxxFrameHandler` per frame (`FrameHelpers.cs:589-614`); `Func` closures in the R2R search (`RuntimeFunctionLookup.cs:59-91`). |
| Non-concurrent caches | `Dictionary` caches in `ContractDescriptorTarget` (`:54-56`, `DataCache` at `:1001`), `CachingContractRegistry.cs:20-22`, `ExecutionManagerCore.cs:19-20`. |
| Exceptions as control flow | A failed read throws `VirtualReadException` (`ContractDescriptorTarget.cs:521-526`); `Next()` catches and rethrows (`StackWalk_1.cs:882-891`). Managed exception dispatch is not async-signal-safe. |
| Wrong process model | It reads memory through callbacks designed for another process (`cdac.cpp:47-117`). In-process, it would read memory that the interrupted thread is mutating, with no protocol to detect it. |

**Conclusion.** The cDAC is a good *specification* (contracts written in plain language) and
a good *test oracle* (it can walk the same thread from a dump). It is not code we can call
in a signal handler.

## 2. Reuse matrix: cDAC vs CoreCLR C++ internals

Classification legend:

- **Reuse C++ directly**: call the existing CoreCLR code from the new in-runtime path.
- **Port pure algorithm**: copy the logic (not the code path) into new signal-safe code.
- **Modify CoreCLR for lock-free safety**: reuse, but CoreCLR must change first.
- **Do not reuse**.

```mermaid
flowchart LR
    subgraph CoreCLR["CoreCLR C++ (libcoreclr.so)"]
        RSM["RangeSectionMap<br/>codeman.h:904"]
        DEL["DeleteRange / CleanupRangeSections<br/>codeman.cpp:6073"]
        UIT["UnwindInfoTable<br/>no-op on Linux"]
        NIB["Nibble map FindMethodCode<br/>codeman.cpp:4860"]
        R2R["LookupUnwindInfoForMethod<br/>codeman.cpp:6655"]
        UNW["unwinder_wks VirtualUnwind<br/>amd64 / arm64"]
        JIT["allocUnwindInfo<br/>RealCodeHeader unwindInfos"]
        FRM["Thread::m_pFrame chain<br/>InlinedCallFrame, TransitionFrame"]
        DESCR["DotNetRuntimeContractDescriptor"]
    end
    subgraph CDAC["cDAC C# (mscordaccore_universal)"]
        RSMCS["RangeSectionMap.cs"]
        NIBCS["NibbleMapConstantLookup.cs"]
        UNWCS["AMD64Unwinder.cs / ARM64Unwinder.cs"]
        FITCS["FrameIterator.cs / FrameHelpers.cs"]
        TGT["ContractDescriptorTarget.cs"]
    end
    subgraph Verdict["Verdict for the signal-safe path"]
        V1["Reuse C++ directly"]
        V2["Port pure algorithm"]
        V3["Modify CoreCLR for lock-free safety"]
        V4["Do not reuse"]
    end
    RSM --> V1
    RSM -->|"collectible fragments"| V3
    DEL --> V3
    UIT --> V4
    NIB --> V1
    R2R --> V1
    UNW -->|"bounded reads, PAC strip"| V3
    JIT --> V1
    FRM -->|"InlinedCallFrame, TransitionBlock subset"| V2
    DESCR -->|"parse once at startup"| V2
    RSMCS --> V4
    NIBCS --> V4
    UNWCS --> V4
    FITCS -->|"frame rules as spec"| V2
    TGT --> V4
```

### 2.1 Summary table

| Building block | CoreCLR C++ | cDAC C# | Verdict (Candidate A, in runtime) | Verdict (Candidate B, in profiler) |
|---|---|---|---|---|
| (a) Range section lookup | `RangeSectionMap`, 5 levels x 8 bits on 64-bit (`codeman.h:868-903,1122-1127`), `LookupRangeSection` (`:1463-1481`) | `RangeSectionMap.cs:42-157` (5 levels, cursor) | Reuse C++ directly for non-collectible; **Modify** for collectible | Do not reuse (profiler keeps `ManagedCodeCache`) |
| (a) Collectible unload | `RemoveRangeSection` (`codeman.h:1484`), `CleanupRangeSections` asserts `WriteLocked` (`:1502-1504`), `ExecutionManager::DeleteRange` (`codeman.cpp:6073-6115`) | n/a (dump reader) | **Modify CoreCLR for lock-free safety** (unload sequence + grace period) | Profiler-side epoch on unload callbacks |
| (a) `UnwindInfoTable` | Windows x64 only; no-op stubs on Linux (`codeman.cpp:603-614`) | n/a | Do not reuse | Do not reuse |
| (b) Nibble map | `EECodeGenManager::FindMethodCode` (`codeman.cpp:4843,4860`); constant-time reads, "Reads can be done without a lock" (`runtime:src/coreclr/inc/nibblemapmacros.h:28,74-76`) | `NibbleMapConstantLookup.cs:58,139` | Reuse C++ directly (lifetime covered by (a)) | Not needed (B is keyed by code start) |
| (b) R2R `RUNTIME_FUNCTION` search | `NativeUnwindInfoLookupTable::LookupUnwindInfoForMethod`, binary then linear (`codeman.cpp:6655,6713`) | `RuntimeFunctionLookup.cs:59-91` (allocating closures) | Reuse C++ directly; never resolve the `MethodDesc` in-signal | Used by `GetCodeUnwindInfo` outside signals |
| (c) Unwinder | `unwinder_wks` (`unwinder/CMakeLists.txt:22-25`), linked into `coreclr` on Unix (`dlls/mscoree/coreclr/CMakeLists.txt:62-64,82`) | `AMD64Unwinder.cs`, `ARM64Unwinder.cs` (ports of the C++) | **Modify**: bounded reads, signal-safe function-entry lookup, PAC strip instead of auth | **Port pure algorithm** from the C++ (B1) |
| (d) Unwind data source | `CEEJitInfo::allocUnwindInfo` writes `RUNTIME_FUNCTION` + `UNWIND_INFO` (`jitinterface.cpp:11793-11951`) | reads the same data | Reuse C++ directly | Reuse C++ directly (data returned by B) |
| (d) `CFI_CODE` / DWARF | NativeAOT only (`jit/compiler.h:9870-9877`); `DwarfFde.cs:14,45` | n/a | Do not reuse | Port pure algorithm (template for B2 FDE synthesis) |
| (e) Explicit `Frame` chain | `Thread::m_pFrame` (`threads.h:917`), `InlinedCallFrame` (`frames.h:1973-2111`), `TransitionFrame` (`frames.h:795`) | `FrameIterator.cs`, `FrameHelpers.cs` | Port pure algorithm (signal-safe subset, no virtual `UpdateRegDisplay`) | Not needed by default (libunwind covers native frames) |
| Descriptor | `DotNetRuntimeContractDescriptor` | `ContractDescriptorTarget.cs` | n/a (the runtime knows its own offsets) | Port pure algorithm: parse the JSON once at startup if the profiler ever walks `m_pFrame` itself |
| cDAC reader and walker | n/a | `ContractDescriptorTarget`, `StackWalk_1` | Do not reuse ([1.5](#15-why-mscordaccore_universal-cannot-run-in-a-signal-handler)) | Do not reuse |

### 2.2 (a) RangeSectionMap, collectible unload, and `UnwindInfoTable`

- **Lookups are already lock-free for non-collectible code.** The design comment says:
  "Reading from the non-collectible data ... does not require any locking at all. Reading from the
  collectible data will require a ReaderLock" (`codeman.h:898-900`). Collectible fragment
  pointers are tagged with bit 0 (`codeman.h:918-930`). When the reader's state is `None`,
  `VolatileLoadWithoutBarrier` returns `NULL` and sets `NeedsLock` (`codeman.h:949-964`).
- **The reader lock is a spin lock, not usable in a signal.** `ReaderLockHolder` increments
  `m_dwReaderCount` and `YIELD_WHILE`s on the writer lock (`codeman.cpp:861`); `WriterLockHolder`
  spins until the reader count is 0 (`codeman.cpp:911`). A signal that interrupts the writer on
  the same thread would spin forever.
- **The runtime already does an in-signal lookup.** `CheckActivationSafePoint` runs inside the
  activation signal handler. It only proceeds when the thread is in cooperative mode and
  `GetScanFlags() != ScanReaderLock`, then calls `ExecutionManager::IsManagedCodeNoLock(ip)`
  (`runtime:src/coreclr/vm/threadsuspend.cpp:5722-5740`). `IsManagedCodeNoLock` is documented
  "Does not acquire the reader lock. Caller must ensure it is safe" (`codeman.h:2481`). It is safe
  there because a cooperative-mode thread blocks unload. A profiler signal can land in
  preemptive mode, so Candidate A needs its own protection.
- **Unload frees memory.** `DeleteRange` finds the section, calls `RemoveRangeSection`, then
  takes `WriterLockHolder` and calls `CleanupRangeSections` (`codeman.cpp:6073-6115`). Code heap
  memory is released by `EECodeGenManager::DeleteCodeHeap` (`codeman.cpp:4142`) during
  `EECodeGenManager::Unload` (`codeman.cpp:3698,3741`). **`DynamicMethod` code is freed without
  any ALC unload**: `FreeHostCodeHeapMemoryWorker` deletes the nibble map entry and frees the
  memory (`codeman.cpp:3896,3909-3913`).
- **`UnwindInfoTable` does not help on Linux.** It exists so Windows `RtlLookupFunctionEntry`
  can find JIT code (`codeman.h:643-655`). All members are under
  `#if defined(TARGET_AMD64) && defined(TARGET_WINDOWS)` (`codeman.h:664-717`), and
  `PublishUnwindInfoForMethod` / `UnpublishUnwindInfoForMethod` are empty
  `LIMITED_METHOD_CONTRACT` stubs on every other platform (`codeman.cpp:603-614`). The JIT still
  calls it right after `NibbleMapSet` (`jitinterface.cpp:11267,11271`). Nothing on Linux publishes
  JIT unwind data to the OS or to `libunwind`.

**Verdict.** Reuse `LookupRangeSection` as is for non-collectible code. For collectible code
and `DynamicMethod` code, add an **unload sequence with a grace period** (Candidate A,
[3.4](#34-collectible-alc-and-dynamicmethod-safety)).

### 2.3 (b) Nibble map and R2R lookup

- The nibble map is constant time: "To have constant time reads, we store pointers relative to
  the map base in DWORDs" (`nibblemapmacros.h:28`). Writes need a critical section, "Reads can
  be done without a lock and can occur at any time" (`nibblemapmacros.h:74-76`). Entry points:
  `EECodeGenManager::FindMethodCode` (`codeman.cpp:4843`, `4860`), writes
  `NibbleMapSetUnlocked` (`:4976`) and `NibbleMapDeleteUnlocked` (`:5024`). The cDAC has one
  matching implementation, `NibbleMapConstantLookup` (`ExecutionManager_1.cs:13-17`).
- For JIT code, `JitCodeToMethodInfoWorker` reads `pCHdr->GetUnwindInfo(0)` when the method has no
  funclets; otherwise `LazyGetFunctionEntry` scans the code header's `unwindInfos[]` linearly
  (`codeman.cpp:4639-4695,5070-5107`).
- For R2R code, `LookupUnwindInfoForMethod` binary-searches the image's sorted
  `RUNTIME_FUNCTION` table, then scans linearly below 10 entries (`codeman.cpp:6655,6713`).
  `ReadyToRunJitManager::JitCodeToMethodInfo` returns early when both out-params are `NULL`, "prevents
  deadlocks when this is called from IsManagedCode" (`codeman.cpp:7261-7267`). The full path calls
  `GetMethodDescForEntryPoint` (`:7287`), which is not signal-safe.

**Verdict.** Reuse both lookups directly. In-signal, stop at the `RUNTIME_FUNCTION` and code
start; never resolve a `MethodDesc` through hash tables.

### 2.4 (c) The in-tree C++ unwinder

- `unwinder_wks` is an OBJECT library built on Unix hosts
  (`runtime:src/coreclr/unwinder/CMakeLists.txt:22-25`) and linked into `libcoreclr.so`
  (`runtime:src/coreclr/dlls/mscoree/coreclr/CMakeLists.txt:62-64,82`). The runtime's own stack
  walker uses it: `Thread::VirtualUnwindCallFrame` calls `RtlVirtualUnwind` (x64) or
  `RtlVirtualUnwindWithSpForPacSign` (arm64) (`runtime:src/coreclr/vm/stackwalk.cpp:419,476-547`).
- **x64.** `OOPStackUnwinderAMD64::VirtualUnwind` (`unwinder/amd64/unwinder.h:27-35`,
  `amd64/unwinder.cpp:1029`). In the wks build, `MemoryRead64` / `MemoryRead128` are plain
  dereferences (`amd64/unwinder.cpp:28,62`) and the instruction buffer is a raw `UCHAR*`
  (`:282`). The JIT emits `UNWIND_INFO` version 1 (`runtime:src/coreclr/jit/unwindamd64.cpp:168`),
  which has no epilog codes. So the unwinder **decodes the instruction stream** at the IP to detect
  an epilog (`amd64/unwinder.cpp:1223`).
- **arm64.** `OOPStackUnwinderArm64` (`arm64/unwinder.h:17`) with full and compact `.xdata`
  (`RtlpUnwindFunctionFull` `:1735`, `RtlpUnwindFunctionCompact` `:2510`). Reads are plain
  dereferences in wks (`MEMORY_READ_*`, `:199-202`). ARM64 `.xdata` lists epilog scopes
  explicitly (`runtime:src/coreclr/jit/unwindarm64.cpp:796`).
- **PAC.** The in-process unwinder **authenticates** return addresses with `PacAuthPtr`
  (`autia1716`, `arm64/unwinder.cpp:291,314`, `runtime:src/coreclr/runtime/arm64/MiscStubs.S:34-40`).
  The DAC build strips with a mask instead (`arm64/unwinder.cpp:322,349-353`). On CPUs with
  `FEAT_FPAC`, a failed `aut*` traps. A signal-time walk must use `PacStripPtr` (`xpaclri`,
  `MiscStubs.S:11-18`), as the cDAC does (`StackWalk.md:141`).
- **Function-entry lookup is not signal-safe as is.** `OOPStackUnwinder::GetFunctionEntry`
  (`unwinder/baseunwinder.cpp:49`) calls `GetRuntimeStackWalkInfo` (`codeman.cpp:5255-5285`), which
  builds an `EECodeInfo` via `FindCodeRange` and may take the reader lock
  (`jitinterface.cpp:15653`, `codeman.cpp:5361-5409`).

**Verdict.**
- Candidate A: **Modify CoreCLR for lock-free safety**. Reuse `VirtualUnwind`, but give it (1) a
  function entry found by the signal-safe lookup, (2) a read hook that rejects stack reads outside
  `[stackLow, stackHigh)` and code reads outside the current range section, and (3) PAC strip
  mode on arm64.
- Candidate B1: **Port pure algorithm** from the same C++ files (MIT). They are the source of
  the cDAC ports, so start from them, not from the C#.

### 2.5 (d) Why Linux CoreCLR has Windows unwind data and no DWARF

- `CEEJitInfo::allocUnwindInfo` (`jitinterface.cpp:11793-11951`) stores one
  `RUNTIME_FUNCTION` per root or funclet in `RealCodeHeader::unwindInfos[]`
  (`pCodeHeaderRW->GetUnwindInfo(m_usedUnwindInfos)`, `:11836-11838`; header fields at
  `codeman.h:207,224-225`). The `UNWIND_INFO` bytes go into `m_theUnwindBlock` after the code
  (`:11845`, layout at `:12912-12913`). RVAs are relative to the range section start
  (`:11856`). Funclets must follow the root (`:11826-11832`).
- R2R images carry the same Windows-style `RUNTIME_FUNCTION` table, read by
  `LookupUnwindInfoForMethod` ([2.3](#23-b-nibble-map-and-r2r-lookup)). `GetUnwindDataBlob`
  returns the blob and its size for x64 and arm64 (`codeman.cpp:1196,1200,1218`).
- `CFI_CODE` (`runtime:src/coreclr/inc/cfi.h:8-30`) is only generated when
  `generateCFIUnwindCodes()` is true: `TargetOS::IsUnix && IsTargetAbi(CORINFO_NATIVEAOT_ABI)`
  (`jit/compiler.h:9870-9877`). ILCompiler turns it into DWARF FDEs with `DwarfFde`
  (`runtime:src/coreclr/tools/aot/ILCompiler.Compiler/Compiler/ObjectWriter/Dwarf/DwarfFde.cs:14,45`).
  The CoreCLR JIT never produces DWARF for JIT or R2R code.
- `UnwindInfoTable::PublishUnwindInfoForMethod` is a no-op on Linux ([2.2](#22-a-rangesectionmap-collectible-unload-and-unwindinfotable)).

**Consequence.** `libunwind` (DWARF-based) has no unwind data for managed code. Today the
profiler survives on frame pointers and heuristics. Both candidates fix this. A uses the
runtime's own data in-process. B hands the data to the profiler.

### 2.6 (e) The explicit `Frame` chain

- `Thread::m_pFrame` points to the innermost explicit `Frame` (`threads.h:917`, `GetFrame()` at
  `:1168-1183`). Each `Frame` has `_frameIdentifier` and `m_Next` (`frames.h:201,538,542`).
- `InlinedCallFrame` (`frames.h:1973`) is pushed once per method with inline P/Invokes and stays
  pushed (`frames.h:1966-1970`). It is "active" only while `m_pCallerReturnAddress != 0`
  (`FrameHasActiveCall`, `frames.h:2103-2111`). The JIT stores the return address before the call
  and clears it after (`runtime:src/coreclr/jit/lower.cpp:7136-7139,7239`). The fields used to
  resume are POD: `m_pCallSiteSP` (`:2067`), `m_pCallerReturnAddress` (`:2074`),
  `m_pCalleeSavedFP` (`:2080`).
- `TransitionFrame` (`frames.h:795`) and `FramedMethodFrame` (`frames.h:1225`) restore callee-saved
  registers from a `TransitionBlock`. Stub frames (`PrestubMethodFrame`, `StubDispatchFrame`,
  `ExternalMethodFrame`, `CallCountingHelperFrame`, `DynamicHelperFrame`) use this layout
  (`FrameTypes.h:8-39`).
- `PInvokeCalliFrame` does not exist at this revision ([0](#0-sources-and-conventions)).

**Verdict.** **Port pure algorithm.** Candidate A handles a fixed subset in-signal:
`InlinedCallFrame` and the `TransitionFrame` family, using only POD reads. It does not call
`Frame::UpdateRegDisplay`, which is virtual-like dispatch over many frame types and may assert.
Any other frame type ends the walk with a native gap marker.

## 3. Candidate A: `DoStackSnapshotSignalSafe`

### 3.1 Goal and scope

The profiler's signal handler calls one function with the interrupted registers. The CLR
returns managed frames (and optionally the explicit `Frame` crossings) into a caller-owned
buffer. No callback, no lock, no allocation. Linux `x64` and `arm64` only. Other platforms
return `CORPROF_E_UNSUPPORTED_OS`.

### 3.2 IDL

```idl
cpp_quote("#define CORPROF_E_UNSUPPORTED_OS ((HRESULT)0x8013138BL)")

typedef enum
{
    COR_PRF_SIGNAL_SAFE_WALK_FULL              = 0x00000000, // cross explicit Frames (Thread::m_pFrame)
    COR_PRF_SIGNAL_SAFE_WALK_MANAGED_SEGMENT   = 0x00000001, // stop at the first non-managed IP
    COR_PRF_SIGNAL_SAFE_WALK_RESOLVE_FUNCTIONID = 0x00000002 // fill functionId from the code header
} COR_PRF_SIGNAL_SAFE_WALK_FLAGS;

typedef enum
{
    COR_PRF_SIGNAL_SAFE_FRAME_MANAGED      = 1, // IP in JIT, R2R, or DynamicMethod code
    COR_PRF_SIGNAL_SAFE_FRAME_RUNTIME_STUB = 2, // IP in a stub range (precode, VSD, call counting)
    COR_PRF_SIGNAL_SAFE_FRAME_NATIVE_GAP   = 3, // native frames skipped through an explicit Frame
    COR_PRF_SIGNAL_SAFE_FRAME_NATIVE       = 4  // first native IP; the walk stopped here
} COR_PRF_SIGNAL_SAFE_FRAME_KIND;

// Filled by the profiler from ucontext_t::uc_mcontext.
typedef struct _COR_PRF_REGISTER_SEED
{
    ULONG32  cbSize;            // sizeof(COR_PRF_REGISTER_SEED)
    ULONG32  reserved;
    UINT_PTR instructionPointer; // x64: RIP        arm64: PC
    UINT_PTR stackPointer;       // x64: RSP        arm64: SP
    UINT_PTR framePointer;       // x64: RBP        arm64: X29
    UINT_PTR linkRegister;       // x64: 0          arm64: X30
    UINT_PTR calleeSaved[10];    // x64: RBX, R12-R15 (5 used)   arm64: X19-X28
} COR_PRF_REGISTER_SEED;

typedef struct _COR_PRF_SIGNAL_SAFE_FRAME
{
    UINT_PTR   ip;
    UINT_PTR   sp;
    UINT_PTR   nativeCodeStartAddress; // MANAGED: key for GetCodeInfo4 / GetCodeUnwindInfo, else 0
    FunctionID functionId;             // only with RESOLVE_FUNCTIONID, else 0
    ULONG32    kind;                   // COR_PRF_SIGNAL_SAFE_FRAME_KIND
    ULONG32    reserved;
} COR_PRF_SIGNAL_SAFE_FRAME;

[
    object,
    uuid(6385F191-8E16-4272-85A0-3A99414F4BB6), // illustrative
    pointer_default(unique),
    local
]
interface ICorProfilerInfo16 : ICorProfilerInfo15
{
    // Async-signal-safe. Call only on the current thread, typically from a SIGPROF/SIGUSR1
    // handler, with the interrupted registers. Never blocks, allocates, or throws.
    HRESULT DoStackSnapshotSignalSafe(
        [in]  const COR_PRF_REGISTER_SEED *pSeed,
        [in]  UINT_PTR                    stackLow,   // 0: use Thread cached limit
        [in]  UINT_PTR                    stackHigh,  // 0: use Thread cached base
        [in]  DWORD                       dwFlags,    // COR_PRF_SIGNAL_SAFE_WALK_FLAGS
        [in]  ULONG32                     cFrames,
        [out] ULONG32                    *pcFrames,
        [out, size_is(cFrames), length_is(*pcFrames)] COR_PRF_SIGNAL_SAFE_FRAME frames[],
        [out] COR_PRF_REGISTER_SEED      *pResumeSeed); // optional: registers where the walk stopped
}
```

| `HRESULT` | Meaning |
|---|---|
| `S_OK` | Walk complete. |
| `S_FALSE` | Buffer full; `*pcFrames == cFrames`. `pResumeSeed` holds the next frame. |
| `E_INVALIDARG` | Null pointer, bad `cbSize`, `stackLow >= stackHigh`, or seed SP outside the bounds. |
| `CORPROF_E_UNSUPPORTED_OS` (new, `0x8013138B`, after `CORPROF_E_MODULE_IS_ENC` `0x8013138a`, `corerror.xml:1179`) | Not Linux, or architecture not `x64` / `arm64`. |
| `CORPROF_E_STACKSNAPSHOT_INVALID_TGT_THREAD` (`0x8013135e`) | `GetThreadAsyncSafe()` returned no runtime `Thread`. |
| `CORPROF_E_STACKSNAPSHOT_UNMANAGED_CTX` (`0x8013135f`) | `MANAGED_SEGMENT` and the seed IP is not managed or stub code. |
| `CORPROF_E_STACKSNAPSHOT_UNSAFE` (`0x80131360`) | Unload in progress, nested call on this thread, runtime not started or shutting down. Retry on the next sample. |
| `CORPROF_E_STACKSNAPSHOT_ABORTED` (`0x80131361`) | A bounded read was rejected, unwind data was malformed, or a step made no progress. Frames already written are valid. |

Existing codes are in `runtime:src/coreclr/inc/corerror.xml:969-984`.

### 3.3 Async-signal-safety invariants

1. **No locks.** No `Crst`, no `ReaderLockHolder` / `WriterLockHolder`, no spin-wait, no `pthread_*`.
2. **No allocation.** No `new`, `malloc`, TLS allocation, or `LoaderHeap` use. Only the
   caller's buffers and the stack (bounded, under 2 KB).
3. **No exceptions.** No C++ `throw`, no `PAL_TRY`, no `EX_TRY`. Errors are return codes.
4. **No contracts that touch shared state.** Use `STATIC_CONTRACT_*` / `LIMITED_METHOD_CONTRACT`
   only. No `_ASSERTE` on the signal path in Checked builds (the assert dialog is not signal-safe).
   Use a counted soft-failure instead.
5. **Thread lookup via `GetThreadAsyncSafe()`** only (`runtime:src/coreclr/vm/threads.cpp:60`).
6. **Self only.** The target thread is the current thread. The API never suspends anything.
7. **Bounded work.** At most `cFrames` frames, at most `UNWIND_CHAIN_LIMIT` chained entries
   per frame (the cDAC uses 32, `AMD64Unwinder.cs:20`), and SP must strictly increase each step.
8. **Bounded reads.** Stack reads must be inside `[stackLow, stackHigh)`. Code and unwind data
   reads must be inside the range section found for the IP. Anything else aborts the walk.
9. **Re-entrancy.** A per-thread flag (a field on `Thread`) marks an active walk. A nested signal
   that calls the API returns `CORPROF_E_STACKSNAPSHOT_UNSAFE`.
10. **No side effects.** No logging, no ETW / EventPipe, no stress log, `errno` preserved.
11. **arm64 PAC.** Strip with `xpaclri` (`PacStripPtr`); never `aut*`.

### 3.4 Collectible ALC and `DynamicMethod` safety

Unload and `DynamicMethod` release free code headers, nibble map entries and range section
fragments. The walker must never read freed memory.

Protocol (a sequence lock plus a grace period, RCU style):

- New globals in `ExecutionManager`: `s_codeReleaseSequence` (even = stable) and
  `s_signalSafeWalkers` (count of active walks).
- **Walker (in-signal):** `atomic_fetch_add(&s_signalSafeWalkers, 1)` (seq_cst), then read
  `s_codeReleaseSequence`. If odd, decrement and return `CORPROF_E_STACKSNAPSHOT_UNSAFE`. With an
  even value, collectible fragments may be read as if `ReaderLocked`. At exit, decrement.
- **Writer** (`ExecutionManager::DeleteRange`, `EECodeGenManager::DeleteCodeHeap`,
  `FreeHostCodeHeapMemoryWorker`): increment the sequence to odd (seq_cst), wait until
  `s_signalSafeWalkers == 0`, unlink and free, then increment to even.
- The wait is short: walks are bounded (invariant 7). The writer is never a signal handler, so
  waiting there is allowed. Writers are already serialized by `m_RangeCrst` or the code heap lock.
- Atomic read-modify-write on a lock-free integer is async-signal-safe.
- Cost when no profiler uses the API: one load of a zero counter per release.

### 3.5 Native and managed transition contract

| Mode | Behaviour at the first non-managed IP |
|---|---|
| `MANAGED_SEGMENT` | Write a `NATIVE` frame, fill `pResumeSeed`, return `S_OK`. The profiler continues with `libunwind` from `pResumeSeed`. Used when the sample starts in managed code. |
| `FULL` (default) | Find the innermost explicit `Frame` above the current SP in `Thread::m_pFrame`. For an active `InlinedCallFrame` or a `TransitionFrame`-family frame, write a `NATIVE_GAP` frame and resume from the saved registers. No such frame: stop with `S_OK`. |

Rules for `FULL`:

- A sample that starts in native code (for example inside a P/Invoke target) begins with the
  `Frame` chain: native frames are not unwound by the CLR, they are reported as one
  `NATIVE_GAP`. The profiler may unwind them first with `libunwind`, then call with `FULL`.
- The skipped-frame rule follows `StackWalk_1.CheckForSkippedFrames`
  ([1.3](#13-how-stackwalk_1-interleaves-windows-style-unwinding-with-threadm_pframe)): a `Frame`
  below the caller SP of the current managed frame is consumed without a context change.
- Stub IPs (`RANGELIST` range sections, `IsStubCodeBlock`, `codeman.cpp:5535-5590`) are unwound
  with a fixed rule: return address at `[SP]` on x64, `LR` on arm64 when the stub is a leaf.

```mermaid
stateDiagram-v2
    [*] --> Enter
    Enter --> Unsupported: not Linux x64 or arm64
    Enter --> Validate: Linux
    Validate --> Invalid: bad seed or bounds
    Validate --> Guard: thread found, no nested walk
    Guard --> Unsafe: release sequence odd
    Guard --> Classify: walkers++ and sequence even
    Classify --> Managed: IP in JIT, R2R or DynamicMethod range
    Classify --> Stub: IP in stub range
    Classify --> Native: IP not in any range
    Managed --> Unwind: emit MANAGED, get RUNTIME_FUNCTION
    Stub --> Unwind: emit RUNTIME_STUB, fixed rule
    Unwind --> Aborted: read out of bounds or bad unwind data
    Unwind --> Truncated: buffer full
    Unwind --> Classify: SP increased
    Native --> Done: MANAGED_SEGMENT, emit NATIVE and resume seed
    Native --> FrameChain: FULL
    FrameChain --> Classify: InlinedCallFrame or TransitionFrame, emit NATIVE_GAP
    FrameChain --> Done: no usable Frame above SP
    Done --> Exit
    Truncated --> Exit
    Aborted --> Exit
    Unsafe --> [*]
    Invalid --> [*]
    Unsupported --> [*]
    Exit --> [*]: walkers-- and return
```

### 3.6 CoreCLR implementation sketch

| File | Change | Estimated LOC |
|---|---|---|
| `src/coreclr/inc/corprof.idl` | `ICorProfilerInfo16`, structs, enums | 70 |
| `src/coreclr/inc/corerror.xml` (+ prebuilt headers) | `CORPROF_E_UNSUPPORTED_OS` | 10 |
| `src/coreclr/vm/proftoeeinterfaceimpl.{h,cpp}` | QI, argument checks, dispatch | 120 |
| `src/coreclr/vm/signalsafestackwalk.{h,cpp}` (new) | seed to `T_CONTEXT`, state machine, `Frame` subset, stub rule | 700 |
| `src/coreclr/vm/codeman.{h,cpp}` | `IsManagedCodeSignalSafe`, function-entry lookup without `EECodeInfo`, release sequence and grace period | 200 |
| `src/coreclr/vm/dynamicmethod.cpp` | release sequence around `HostCodeHeap` frees | 20 |
| `src/coreclr/unwinder/{baseunwinder,amd64,arm64}` | read-validation hook, PAC strip mode | 150 |
| `src/coreclr/vm/threads.h` | per-thread in-walk flag | 10 |
| `src/tests/profiler/stacksnapshotsignalsafe/` + `native/stacksnapshotsignalsafeprofiler/` | tests | 700 |
| **Total** | product about 1,300; tests about 700 | **~2,000** |

### 3.7 Test plan: `src/tests/profiler/stacksnapshotsignalsafe/`

Layout follows the existing suites (`runtime:src/tests/profiler/common/ProfilerTestRunner.cs:26-37`,
`runtime:src/tests/profiler/native/classfactory.cpp:72-196`, `runtime:src/tests/profiler/rejit/rejit.csproj:7-21`).

- **Test profiler** `native/stacksnapshotsignalsafeprofiler/`: installs a `SIGPROF` handler
  with `timer_create(CLOCK_THREAD_CPUTIME_ID)` at 1 kHz per thread, plus a `SIGUSR1` sender
  thread. The handler calls `DoStackSnapshotSignalSafe` into a per-thread preallocated buffer and
  records the result in a lock-free ring. A sampler thread validates the records outside the
  signal: every `MANAGED` frame's `nativeCodeStartAddress` must map back through `GetCodeInfo4`;
  `functionId` (when requested) must match `GetFunctionFromIP`.
- **Ground truth:** at known points (`[MethodImpl(NoInlining)]` markers), the managed side raises
  `SIGUSR1` on itself and also calls `DoStackSnapshot` synchronously on the same thread; the two
  frame lists must match for the managed part.
- **Profilee scenarios (`stacksnapshotsignalsafe.cs`):**
  1. deep recursion (500 frames) with `S_FALSE` truncation and resume;
  2. tiering: Tier 0, Tier 1, OSR loops (`DOTNET_TC_OnStackReplacement_InitialCounter=1`);
  3. exceptions with filters and `finally` (funclets);
  4. inline P/Invoke and `calli` P/Invoke into a native function that spins (`InlinedCallFrame`);
  5. reverse P/Invoke callbacks (native to managed to native);
  6. `DynamicMethod` / `Expression.Compile` churn with forced GC (code release);
  7. collectible ALC load, run, unload in a loop on 4 threads while sampling;
  8. stubs: interface dispatch (VSD), delegates, call-counting stubs.
- **Pass criteria:** no crash, no hang (watchdog), zero invalid frames, `ABORTED` rate under 0.1 %
  outside unload windows, and "PROFILER TEST PASSES" (`ProfilerTestRunner.cs:206`).
- **Matrix:**

| Leg | Settings |
|---|---|
| Baseline | `Checked` `Core_Root` (`./src/tests/build.sh checked generatelayoutonly`), Linux x64 and arm64 |
| R2R | `RunCrossGen2=1` |
| JIT stress | `DOTNET_JitStress=2` |
| GC stress | `DOTNET_GCStress=0xC` (mark `GCStressIncompatible=false`; long timeout) |
| Unload stress | scenario 7 with `DOTNET_GCgen0size=0x100000` |
| Negative | Windows / macOS return `CORPROF_E_UNSUPPORTED_OS` |

- **cDAC cross-check (optional):** take a dump with `createdump` at a marker and compare
  `cdac-dump-inspect stacks` with the recorded in-signal walk.

### 3.8 Trade-offs

| Pro | Con |
|---|---|
| One call; the runtime handles every code kind, funclets, R2R, stubs, `Frame` crossings. | Larger CoreCLR change on hot, sensitive code (`codeman`, unwinder). |
| Correct for leaf, prolog and epilog (the runtime's own unwinder). | New runtime-wide invariants (release sequence) that every future code-release path must respect. |
| The profiler drops `ManagedCodeCache` from the signal path. | The profiler still needs `libunwind` for native frames. |
| Same data the runtime uses for GC stack walks. | Upstream review risk: an in-signal API is unusual for `ICorProfilerInfo`. |

## 4. Candidate B: `GetCodeUnwindInfo`

### 4.1 Goal and scope

The CLR returns, **outside signals**, a copy of the unwind data for one code version, keyed by
its native code start (the same key as `ICorProfilerInfo9::GetCodeInfo4`,
`runtime:src/coreclr/inc/corprof.idl:4129`). The profiler stores it and unwinds managed frames
itself in the signal handler. No runtime code runs in the signal.

Coverage, by the code start the profiler already knows from `GetNativeCodeStartAddresses` /
`GetCodeInfo2` (`dd:profiler/src/ProfilerEngine/Datadog.Profiler.Native/ManagedCodeCache.cpp:451-538`):

| Code kind | Source of entries |
|---|---|
| Tier 0, Tier 1, OSR, ReJIT | `RealCodeHeader::unwindInfos[]` (root + funclets) |
| `DynamicMethod`, IL stubs | same, in a `HostCodeHeap` |
| R2R | the image's `RUNTIME_FUNCTION` table from `LookupUnwindInfoForMethod`, plus funclets and the cold part (`HotColdLookup`) |
| Funclets | one entry each, flag `FUNCLET` |
| Raw runtime stubs | not covered by code start; see `GetRuntimeStubRanges` below |

### 4.2 IDL

```idl
typedef enum
{
    COR_PRF_UNWIND_FORMAT_WINDOWS_X64   = 1, // UNWIND_INFO (version 1), RUNTIME_FUNCTION semantics
    COR_PRF_UNWIND_FORMAT_WINDOWS_ARM64 = 2  // .xdata, or packed .pdata when PACKED is set
} COR_PRF_UNWIND_FORMAT;

typedef enum
{
    COR_PRF_UNWIND_ENTRY_FUNCLET = 0x1,
    COR_PRF_UNWIND_ENTRY_COLD    = 0x2,
    COR_PRF_UNWIND_ENTRY_PACKED  = 0x4,  // arm64 packed unwind data in unwindDataOffset field
    COR_PRF_UNWIND_ENTRY_CHAINED = 0x8   // x64 chained UNWIND_INFO; parent included in the blob
} COR_PRF_UNWIND_ENTRY_FLAGS;

typedef struct _COR_PRF_CODE_UNWIND_ENTRY
{
    UINT_PTR beginAddress;     // absolute, inclusive
    UINT_PTR endAddress;       // absolute, exclusive
    ULONG32  unwindDataOffset; // offset into unwindData[] (or packed value)
    ULONG32  unwindDataSize;
    ULONG32  flags;            // COR_PRF_UNWIND_ENTRY_FLAGS
    ULONG32  reserved;
} COR_PRF_CODE_UNWIND_ENTRY;

typedef enum
{
    COR_PRF_STUB_UNWIND_RETURN_ADDRESS_AT_SP = 1, // x64 leaf stub
    COR_PRF_STUB_UNWIND_LINK_REGISTER        = 2, // arm64 leaf stub
    COR_PRF_STUB_UNWIND_UNKNOWN              = 3
} COR_PRF_STUB_UNWIND_RULE;

typedef struct _COR_PRF_STUB_CODE_RANGE
{
    UINT_PTR startAddress;
    SIZE_T   size;
    ULONG32  unwindRule; // COR_PRF_STUB_UNWIND_RULE
    ULONG32  reserved;
} COR_PRF_STUB_CODE_RANGE;

interface ICorProfilerInfo16 : ICorProfilerInfo15
{
    // Not signal-safe. Copies the unwind data for one code version.
    // Call with cEntries = 0 and cbUnwindData = 0 to get the required sizes.
    HRESULT GetCodeUnwindInfo(
        [in]  UINT_PTR               pNativeCodeStartAddress,
        [out] COR_PRF_UNWIND_FORMAT *pFormat,
        [in]  ULONG32                cEntries,
        [out] ULONG32               *pcEntries,
        [out, size_is(cEntries), length_is(*pcEntries)] COR_PRF_CODE_UNWIND_ENTRY entries[],
        [in]  ULONG32                cbUnwindData,
        [out] ULONG32               *pcbUnwindData,
        [out, size_is(cbUnwindData), length_is(*pcbUnwindData)] BYTE unwindData[]);

    // Not signal-safe. Snapshot of runtime stub ranges that have no unwind data
    // (precode, virtual stub dispatch, call counting, jump stubs).
    HRESULT GetRuntimeStubRanges(
        [in]  ULONG32                cRanges,
        [out] ULONG32               *pcRanges,
        [out, size_is(cRanges), length_is(*pcRanges)] COR_PRF_STUB_CODE_RANGE ranges[]);
}
```

| `HRESULT` | Meaning |
|---|---|
| `S_OK` | Data copied. |
| `HRESULT_FROM_WIN32(ERROR_INSUFFICIENT_BUFFER)` | A buffer is too small; `*pcEntries` and `*pcbUnwindData` hold the sizes (same pattern as `GetCodeInfo4`). |
| `E_INVALIDARG` | The address is not the start of a code version. |
| `CORPROF_E_FUNCTION_IS_COLLECTIBLE` is **not** used | Collectible code is supported; the profiler handles lifetime ([4.5](#45-lifetime-and-unload)). |
| `CORPROF_E_UNSUPPORTED_OS` | Not Linux, or not `x64` / `arm64` (Windows profilers already unwind with `RtlVirtualUnwind`). |

**Why copy the bytes.** The profiler owns the copy. Unload can free the runtime's copy at any
time without a use-after-free in the profiler's signal handler.

**Implementation.** Same entry path as `GetCodeInfo4` (`proftoeeinterfaceimpl.cpp:6568-6603` →
`GetCodeInfoFromCodeStart`, `:2199`): build an `EECodeInfo`, then ask the JIT manager for all
`RUNTIME_FUNCTION`s of the method and copy each blob with `GetUnwindDataBlob`
(`codeman.cpp:1196`). `GetRuntimeStubRanges` walks the range section map under the normal reader
lock (allowed: not in a signal) and reports `RANGELIST` sections.

Estimated CoreCLR change:

| File | Change | Estimated LOC |
|---|---|---|
| `src/coreclr/inc/corprof.idl` | interface, structs, enums | 70 |
| `src/coreclr/vm/proftoeeinterfaceimpl.{h,cpp}` | two methods | 250 |
| `src/coreclr/vm/codeman.{h,cpp}` | `IJitManager::GetUnwindEntries` for EEJit / R2R (funclets, cold), stub-range enumeration | 200 |
| `src/coreclr/inc/corerror.xml` | shared with A | 10 |
| `src/tests/profiler/codeunwindinfo/` + `native/codeunwindinfoprofiler/` | tests | 600 |
| **Total** | product about 530; tests about 600 | **~1,130** |

### 4.3 B1: unwinding by hand in `ManagedCodeCache`

Today `ManagedCodeCache` keeps sorted `CodeRange`s per 64 KB page (`ManagedCodeCache.h:43-62,157-180`)
and answers `IsManaged(ip)` from the signal handler with timed locks
(`ManagedCodeCache.cpp:280-325`; lock type at `ManagedCodeCache.h:29-40`). Writes run under
`ScopedProfilerSignalBlocker`, which blocks `SIGPROF` and `SIGUSR1` (`ManagedCodeCache.cpp:37-66,696,708`).
Ranges are filled from `JITCompilationFinished`, `ReJITCompilationFinished` and
`DynamicMethodJITCompilationFinished` (`dd:profiler/src/ProfilerEngine/Datadog.Profiler.Native/CorProfilerCallback.cpp:2366-2376,2941-2951,2992-3004`).

B1 adds one pointer per `CodeRange` to an immutable **unwind descriptor block**, built at
`JITCompilationFinished` (or lazily on the sampler thread on first miss) from
`GetCodeUnwindInfo`.

Two designs:

| Option | What runs in the signal | Pros | Cons |
|---|---|---|---|
| **B1-digest** (recommended) | Binary search in a sorted row table: for each code offset range, `CFA = SP + n` or `FP + n`, return address at `CFA - 8` (x64) or in `LR` / at `[CFA - n]` (arm64), saved FP location | Tiny, branch-light, no decoding in-signal; same format for both arches; easy to fuzz against the runtime | x64 `UNWIND_INFO` v1 has no epilog codes: epilog rows must be found by decoding the code bytes at build time (the code is final at `JITCompilationFinished`); funclets and chained entries need care |
| **B1-interp** | A port of `OOPStackUnwinderAMD64::VirtualUnwind` / `RtlpUnwindFunctionFull` running on the copied bytes | Closest to the runtime; no translation step | Reads code bytes in-signal for x64 epilog detection (`amd64/unwinder.cpp:1223`), which races with collectible unload; more code in the signal path |

Row format (16 bytes, sorted by `startOffset`):

```cpp
struct UnwindRow
{
    uint32_t startOffset;  // from CodeRange start
    uint8_t  cfaBase;      // 0 = SP, 1 = FP
    uint8_t  raRule;       // 0 = [CFA-8] (x64), 1 = LR (arm64 before LR save), 2 = [CFA-n] (arm64)
    int16_t  raOffset;     // for raRule 2
    int32_t  cfaOffset;
    int16_t  fpSavedAt;    // offset from CFA, or INT16_MIN when FP unchanged
    int16_t  reserved;
};
```

In-signal loop (managed part only; native frames go to `libunwind` as today):

1. `IsManaged(ip)` returns the `CodeRange` and its descriptor block pointer.
2. Binary search the row for `ip - start` (use `ip - 1` for non-leaf frames).
3. Compute CFA, read RA and FP with bounds checks against the stack bounds the profiler already
   gets (`dd:profiler/src/ProfilerEngine/Datadog.Profiler.Native.Linux/TimerCreateCpuProfiler.cpp:289-301`).
4. Strip PAC on arm64 with the PAC mask; check that SP grows.
5. If the new IP is not managed, hand `{ip, sp, fp, lr}` to `libunwind` (`unw_init_local2`
   with a built context), or to the stub rule from `GetRuntimeStubRanges`.

This replaces the frame-pointer walk in `HybridUnwinder::UnwindManagedFrames`
(`dd:profiler/src/ProfilerEngine/Datadog.Profiler.Native.Linux/HybridUnwinder.cpp:149-259`), whose
leaf handling is a TODO (`:182-186`), and adds managed unwinding on x64, where
`Backtrace2Unwinder` relies only on `libunwind` (`Backtrace2Unwinder.cpp:13-23`).

Lock-freedom: the per-range descriptor pointer is published with a release store after the
block is fully written. Blocks are freed only on the sampler thread after a grace period
(a global "samples in flight" counter, same idea as [3.4](#34-collectible-alc-and-dynamicmethod-safety)).
This also removes the remaining risk noted in `ReaderWriterSpinningMutex.hpp` (no protection
against same-thread re-entry).

### 4.4 B2: feeding `DataDog/libunwind`

| Path | How it works | Signal safety | Verdict |
|---|---|---|---|
| `_U_dyn_register` per method | Global list `_U_dyn_info_list`; writer takes a `pthread_mutex_t` (`libunwind:src/mi/dyn-register.c`, `include/libunwind_i.h:209-210`); readers walk the list with no lock, linearly (`src/mi/Gfind_dynamic_proc_info.c`, `local_find_proc_info`) | O(N) per lookup over tens of thousands of methods; a concurrent `_U_dyn_cancel` can free an entry a signal is reading; and on DWARF targets `UNW_INFO_FORMAT_DYNAMIC` is not implemented (`src/dwarf/Gparser.c`, `parse_dynamic`: "Not yet implemented") so only `UNW_INFO_FORMAT_TABLE` with real FDEs works | **Do not use** |
| `find_proc_info` hook + synthesized FDEs | Translate each method's `UNWIND_INFO` to a DWARF CIE/FDE at build time (template: `DwarfFde.CfiCodeToInstructions`, `DwarfFde.cs:45`). Index FDEs by the `ManagedCodeCache` 64 KB pages. Replace `unw_local_addr_space`'s `find_proc_info` accessor (the local default is `dwarf_find_proc_info`, `src/x86_64/Ginit.c:189`) with one that answers managed IPs from the page index and chains to `dwarf_find_proc_info` for native IPs. Same hooking style as `LibrariesInfoCache` uses for `get_proc_name` and `iterate_phdr` (`dd:profiler/src/ProfilerEngine/Datadog.Profiler.Native.Linux/LibrariesInfoCache.cpp:207,214-216`) | Lock-free if the page index is; `libunwind` then parses the FDE in-signal (more work per frame than B1) | Viable |
| Fake `dl_phdr_info` with `PT_GNU_EH_FRAME` | Expose synthesized `.eh_frame_hdr` + `.eh_frame` per code page through `LibrariesInfoCache::DlIteratePhdr` (`LibrariesInfoCache.cpp:620-646`) | Uses the existing hook; but every native lookup also scans the fake entries, and the cache lock is a real `std::shared_mutex` (`LibrariesInfoCache.h:103`) | Not recommended |

`unw_backtrace2` vs `unw_step`:

- `unw_backtrace2` (`libunwind:src/mi/backtrace.c`) calls `tdep_trace`. On x64 (`src/x86_64/Gtrace.c`)
  `tdep_trace` caches a frame **shape** per IP in a per-thread hash (`trace_lookup`, `:449`). Only
  simple shapes are traced fast (`STANDARD`, `ALIGNED`, `SIGRETURN`, `GUESSED`, `:476-517`). Any
  other shape returns `-UNW_ESTOPUNWIND` (`:537-541`), and `unw_backtrace2` then **restarts from
  the first frame** with `slow_backtrace`, an `unw_step` loop.
- Most JIT frames are simple (`CFA = RSP + n` or `RBP + 16`, RA at `CFA - 8`), so synthesized FDEs
  would usually stay on the fast path.
- The trace cache is keyed by IP and has no unload invalidation in `Gtrace.c`. After a collectible
  unload or `DynamicMethod` release, a reused address keeps a stale shape until the cache is
  flushed (`unw_flush_cache` / thread cache reset). B2 must flush on every code release.
- On arm64 the profiler uses `unw_step` directly in `HybridUnwinder::UnwindNativeFrames`
  (`HybridUnwinder.cpp:52-147`), with the custom `unw_get_cursor_snapshot` to detect fallback steps
  (`:121-124`).

### 4.5 Lifetime and unload

- The profiler needs to know when a code version dies. Today it does not: ranges stay until an
  address is reused (`ManagedCodeCache.h:82-121`), `RemoveModule` only marks R2R ranges
  (`ManagedCodeCache.cpp:377-400`), and there is no `DynamicFunctionUnloaded` handling (only
  `COR_PRF_HIGH_MONITOR_EVENT_PIPE` is set, `CorProfilerCallback.cpp:1800`).
- B1 and B2 both need `COR_PRF_HIGH_MONITOR_DYNAMIC_FUNCTION_UNLOADS` and
  `ModuleUnloadStarted` / `ClassUnloadStarted` handling to drop descriptors.
- Because the data is a copy, a stale descriptor is never a crash. It is at worst a wrong frame
  for an address that was reused before the profiler saw the unload. The insert path already
  replaces overlapping ranges (`ManagedCodeCache.cpp:660-690`).

```mermaid
flowchart TB
    subgraph CLR["CoreCLR, outside signals"]
        JITF["JITCompilationFinished / DynamicMethodJITCompilationFinished"]
        API["ICorProfilerInfo16::GetCodeUnwindInfo<br/>copy of RUNTIME_FUNCTION + UNWIND_INFO"]
        STUBS["GetRuntimeStubRanges"]
    end
    subgraph Build["Profiler, outside signals<br/>under ScopedProfilerSignalBlocker"]
        MCC["ManagedCodeCache<br/>64 KB page index of CodeRange"]
        DIGEST["B1: digest to UnwindRow table<br/>x64 epilog decode, arm64 epilog scopes"]
        FDE["B2: translate to DWARF CIE/FDE<br/>page-indexed FDE table"]
    end
    subgraph Signal["SIGPROF / SIGUSR1 handler"]
        START["ucontext registers"]
        LOOK["IsManaged(ip): CodeRange + descriptor"]
        HAND["B1 hand unwind: row lookup, CFA, RA, FP"]
        LIBU["libunwind unw_step / tdep_trace"]
        FPI["B2 find_proc_info hook"]
        DWF["dwarf_find_proc_info for native IPs"]
        OUT["Callstack"]
    end
    JITF --> API
    API --> MCC
    STUBS --> MCC
    MCC --> DIGEST
    MCC --> FDE
    START --> LOOK
    LOOK -->|"managed, B1"| HAND
    LOOK -->|"native"| LIBU
    HAND -->|"next IP native"| LIBU
    HAND --> OUT
    LIBU -->|"B2"| FPI
    FPI -->|"managed IP"| FDE
    FPI -->|"native IP"| DWF
    LIBU --> OUT
```

### 4.6 B1 vs B2

| Criterion | B1 hand unwind | B2 `libunwind` FDEs |
|---|---|---|
| In-signal work per managed frame | page lookup + binary search + 3 reads | page lookup + FDE parse (or trace-cache hit on x64) |
| Locks in signal | none (published pointers) | none in our hook; `libunwind` caches are per-thread |
| Translation risk | `UNWIND_INFO` to rows; x64 epilog decode | `UNWIND_INFO` to DWARF; x64 epilog decode too; DWARF encoder |
| Memory | about 16 bytes per row | CIE + FDE + index, about 2x B1 |
| Unload handling | drop block after grace period | drop FDE and flush `libunwind` caches |
| Fit with current code | extends `ManagedCodeCache` and `HybridUnwinder` | adds a third hook on top of `LibrariesInfoCache` |
| Profiler LOC estimate | 1,500 to 2,000 (x64 + arm64) | 1,200 to 1,700 (translator + hook + flush) |

**Recommendation:** **B1** for the prototype and benchmark (`clr_unwind_info`). Keep
`libunwind` for native frames. Build B2 only if B1 shows a gap that DWARF fixes, because B2 adds
a translation layer and a dependency on `libunwind` internals (`find_proc_info` accessor,
trace-cache flush) without removing any B1 work.

### 4.7 Test plan: `src/tests/profiler/codeunwindinfo/`

- **Test profiler** `native/codeunwindinfoprofiler/`: on every `JITCompilationFinished`,
  `ReJITCompilationFinished`, `DynamicMethodJITCompilationFinished`, call
  `GetNativeCodeStartAddresses` then `GetCodeUnwindInfo` for each start.
- **Structural checks:** entries cover exactly the ranges of `GetCodeInfo4`; funclets have the
  flag; x64 blobs parse as `UNWIND_INFO` v1; arm64 blobs parse as `.xdata` or packed.
- **Semantic check (the oracle):** at marker points, the profilee raises `SIGUSR1` on itself.
  The test profiler unwinds the managed frames by hand with the returned data (a reference
  B1-interp in the test, about 400 LOC per arch) and compares with a synchronous `DoStackSnapshot`
  on the same thread. Every managed frame must match.
- **Coverage scenarios:** same list as [3.7](#37-test-plan-srctestsprofilerstacksnapshotsignalsafe),
  plus OSR (two code versions for one method), ReJIT, and `GetRuntimeStubRanges` containing the IP
  of a VSD stub hit by a sample.
- **Negative:** non-start address returns `E_INVALIDARG`; small buffers return
  `ERROR_INSUFFICIENT_BUFFER` with correct sizes.
- **Matrix:** `Checked` `Core_Root`, `RunCrossGen2=1`, `DOTNET_JitStress=2`, `DOTNET_GCStress=0xC`,
  collectible ALC unload loop; Linux x64 and arm64.

### 4.8 Trade-offs

| Pro | Con |
|---|---|
| Small runtime change; no runtime code in signals; no new runtime invariants. | The profiler owns a correct unwinder for two arches. |
| Fits the current profiler architecture (`ManagedCodeCache`). | Unwind data must be fetched for every code version (startup cost; memory). |
| Easy to upstream: data API like `GetCodeInfo4` / `GetILToNativeMapping3`. | Explicit `Frame` crossings are not covered (native frames rely on `libunwind`). |
| Useful to other profilers and to eBPF-style tools. | Stubs need the extra `GetRuntimeStubRanges` snapshot. |

## 5. Candidate C: frame-pointer walk with CoreCLR code ranges (B-lite)

### 5.1 Goal and idea

Candidate B has two costs for the profiler: it must keep a per-method `ManagedCodeCache` with
unwind data, and it must interpret (or translate) `UNWIND_INFO` for x64 and arm64. Candidate C
removes both, following `opentelemetry-ebpf-profiler`:

- `otel` never interprets `UNWIND_INFO` and keeps no JIT-callback cache. For JIT and R2R frames,
  `unwind_one_dotnet_frame` follows the frame-pointer chain with `unwinder_unwind_frame_pointer`
  ("All dotnet frames have frame pointer", `otel:support/ebpf/dotnet_tracer.ebpf.c:286,293,331`).
- It knows which IPs are .NET code from CoreCLR's own structures, walked from user space and
  copied into an eBPF map (`SynchronizeMappings`, `otel:interpreter/dotnet/instance.go:699`;
  `addRange`, `:242-275`): the range section list or map, and the stub range lists
  (`walkRangeList`, `:299`, called at `:835-884`). The nibble map gives the code start only for
  symbolization (`dotnet_find_code_start` `:43`, `dotnet10_find_code_start` `:185` in
  `dotnet_tracer.ebpf.c`).
- Leaf stubs are flagged by range kind: precode, fixup precode, stub link, thunk heap, delegate
  invoke and VSD vtable stubs get `codeFlagLeaf` (`instance.go:253-257`). They unwind with the
  return address at `[SP]` on x64 or in `LR` on arm64 (`dotnet_tracer.ebpf.c:304-326`).
- Known gap: "Early prologue and epilogue may skip a frame" (`dotnet_tracer.ebpf.c:329`).

**Why the `FP` chain is enough for every frame but frame 0.** CoreCLR builds frame chains on
Linux: "The JIT proactively generates frame register frames (with `RBP` as a frame register) in
order to aid the native OS tooling" (`runtime:docs/design/coreclr/botr/clr-abi.md:581`), and
"For ARM and ARM64, we will also always use a frame pointer" (`clr-abi.md:185`). `libcoreclr.so`
itself is built with `-fno-omit-frame-pointer` (`runtime:eng/native/configurecompiler.cmake:630-632`).
Every caller frame is stopped at a call site, after its prolog, so its `FP` link is set. Only
frame 0 can be inside a prolog, an epilog, or a method without a frame (see [5.5](#55-limits)).

In-signal, Candidate C reads **only the thread's stack and registers**. It never dereferences
runtime memory, so a collectible unload cannot make the signal handler fault.

### 5.2 Code-range source: C1 vs C2

The signal handler needs one answer per IP: "managed (JIT / R2R), stub (leaf or not), or native".
Range sections are coarse (one per code heap, R2R image, or stub heap), so the table has
hundreds of entries, not one per method.

| | **C1: profiler reads CoreCLR's maps** | **C2: small runtime API** |
|---|---|---|
| Source | `ExecutionManagerCodeRangeMapAddress` global, `RangeSectionMap` / `RangeSectionFragment` / `RangeSection` / `CodeRangeMapRangeList` fields from the contract descriptor (`runtime:src/coreclr/vm/datadescriptor/datadescriptor.inc:1087-1115,1876`) | `ICorProfilerInfo16::GetCodeRanges` (IDL below) |
| Where it runs | Sampler thread, like `otel`'s `SynchronizeMappings`. It publishes an immutable sorted array; the signal handler binary-searches it. (Reading the map in-signal is lock-free only for non-collectible fragments, [2.2](#22-a-rangesectionmap-collectible-unload-and-unwindinfotable).) | Sampler thread; same published array |
| Kind | `RangeSection::_flags` (`CODEHEAP`, `RANGELIST`, `COLLECTIBLE`, `runtime:src/coreclr/vm/codeman.h:777-781`); R2R when `R2RModule != 0`; stub kind from `RangeListType` (`StubCodeBlockKind`, `codeman.h:91-113`) | returned by the runtime |
| Change detection | Poll: re-walk on a timer, or when a sample hits an IP outside every range | Generation counter: `S_FALSE` when nothing changed |
| Runtime change | none (works on stock .NET 10) | about 300 LOC |
| Risks | Reads runtime memory that the runtime mutates; a collectible fragment can be freed during the walk (needs non-faulting reads, for example `process_vm_readv` on self, as `otel` reads from another process); descriptor fields can change per version | none beyond a new API; the runtime takes its own lock |
| Versions | .NET 10+ only with the descriptor ([5.7](#57-version-support)) | only the runtime that ships it |

C2 IDL:

```idl
typedef enum
{
    COR_PRF_CODE_RANGE_JIT         = 1, // code heap: JIT, DynamicMethod, IL stubs
    COR_PRF_CODE_RANGE_READYTORUN  = 2, // R2R image
    COR_PRF_CODE_RANGE_STUB        = 3, // RANGELIST section; stubKind is set
    COR_PRF_CODE_RANGE_INTERPRETER = 4
} COR_PRF_CODE_RANGE_KIND;

typedef enum
{
    COR_PRF_CODE_RANGE_LEAF        = 0x1, // no frame: return address at [SP] (x64) or in LR (arm64)
    COR_PRF_CODE_RANGE_COLLECTIBLE = 0x2
} COR_PRF_CODE_RANGE_FLAGS;

typedef struct _COR_PRF_CODE_RANGE
{
    UINT_PTR startAddress; // inclusive
    UINT_PTR endAddress;   // exclusive
    ULONG32  kind;         // COR_PRF_CODE_RANGE_KIND
    ULONG32  stubKind;     // StubCodeBlockKind value when kind == STUB, else 0
    ULONG32  flags;        // COR_PRF_CODE_RANGE_FLAGS
    ULONG32  reserved;
} COR_PRF_CODE_RANGE;

interface ICorProfilerInfo16 : ICorProfilerInfo15
{
    // Not signal-safe. Snapshot of all code ranges. Returns S_FALSE and copies nothing when
    // knownGeneration is still current. Call with cRanges = 0 to get the count.
    HRESULT GetCodeRanges(
        [in]  ULONG64             knownGeneration,
        [out] ULONG64            *pGeneration,
        [in]  ULONG32             cRanges,
        [out] ULONG32            *pcRanges,
        [out, size_is(cRanges), length_is(*pcRanges)] COR_PRF_CODE_RANGE ranges[]);
}
```

A generation counter replaces a new callback interface: the runtime increments it in
`AddRangeSection` / `RemoveRangeSection`, and the profiler polls from its sampler thread.

### 5.3 Managed frames and stubs

The walk is the one `HybridUnwinder::UnwindManagedFrames` already does on arm64
(`dd:profiler/src/ProfilerEngine/Datadog.Profiler.Native.Linux/HybridUnwinder.cpp:149-259`), with
the range table replacing `ManagedCodeCache::IsManaged` and its timed locks:

1. Frame 0: if its range has the `LEAF` flag, the caller is at `[SP]` (x64) or `LR` (arm64).
   Otherwise record the IP and go to step 2.
2. Loop: `ip = [FP + 8]`, `FP = [FP]`, with `FP` inside the stack bounds and strictly increasing
   (`IsValidFp`). Strip PAC from `ip` on arm64 with `PointerAuthenticationMask`
   (`datadescriptor.inc:946`, set in `runtime:src/coreclr/vm/cdacplatformmetadata.cpp:20-21`).
3. A native IP keeps the current behavior: `libunwind` for the native part on x64
   (`Backtrace2Unwinder`) and the bounded native skip on arm64.
4. Frame 0 data for the fix-up ([5.4](#54-frame-0-in-a-prolog-or-epilog)): copy `IP`, `SP`, `FP`,
   `LR` and the first 32 stack words (256 bytes, inside the stack bounds) into the sample.

Symbolization (IP to `FunctionID`) stays outside the signal, with `GetFunctionFromIP` and a
small result cache, as the sampler thread does today.

### 5.4 Frame 0 in a prolog or epilog

The real JIT shapes, checked in `runtime:src/coreclr/jit/`:

| | x64 (Linux) | arm64 |
|---|---|---|
| Prolog | `push rbp` (`codegencommon.cpp:5589`), `push` of callee-saved registers, `sub rsp, N` (or probe), then **at the end** `lea rbp, [rsp + N]` (`codegencommon.cpp:5694-5700`; on Unix `N` is the total frame size, `codegenxarch.cpp:7159-7165`) | Frame types 1 to 5 (`codegenarmarch.cpp:4441-5010`): for example `stp fp, lr, [sp, #-framesz]!` then `mov fp, sp`, or `sub sp, sp, #framesz; stp fp, lr, [sp, #outsz]; add fp, sp, #outsz`. `paciasp` first when `JitPacEnabled` (default 0, `jitconfigvalues.h:143`; R2R code may use PAC, `cdacplatformmetadata.cpp:15`) |
| Epilog | `add rsp, N`, `pop` callee-saved, `pop rbp`, `ret` (`codegenxarch.cpp:10501,10505,10514`) | `ldp fp, lr, [sp], #framesz` or `ldp fp, lr, [sp, #outsz]` + `add sp`, then `ret` (`codegenarm64.cpp:35-230`) |
| Gap window | from `push rbp` until `lea rbp`: `RBP` is still the caller's, the return address is at `[SP + 8 * pushes + alloc]`; at `ret`: at `[SP]` | before `FP` is set and after `ldp fp, lr`: `FP` is the caller's, the return address is in `LR` |

In the gap window the `FP` walk does not crash: it starts from the caller's `FP` and **skips the
caller**. The fix-up runs **outside the signal**, on the frame 0 data copied in [5.3](#53-managed-frames-and-stubs),
and inserts the missing return address when frame 0 was in a gap. Two ways to know the window:

| | **(a) Runtime returns frame-chain gaps** | **(b) Pattern matching** |
|---|---|---|
| How | `GetCodeFrameChainGaps(codeStart)` (IDL below): per region (root, cold part, funclet), the offset ranges where the `FP` chain is not valid and where the return address is | Decode the code bytes from the code start (from `GetFunctionFromIP` + `GetCodeInfo4`) with the fixed sequences above: x64 `55` (`push rbp`), `41 5x` / `5x` (`push`), `48 83 EC` / `48 81 EC` (`sub rsp`), `48 8D AC 24` (`lea rbp`), `5D C3` (`pop rbp; ret`); arm64 `stp x29, x30`, `mov x29, sp` / `add x29, sp`, `ldp x29, x30`, `ret` |
| Size | 2 to 6 rows of 16 bytes per region, smaller than `GetCodeUnwindInfo` | no data from the runtime |
| Runtime change | about 250 LOC: x64 from `UNWIND_INFO` prolog codes plus the epilog recognizer of `amd64/unwinder.cpp:1223`; arm64 from `.xdata` epilog scopes | none |
| Risks | another API | JIT shape changes (x64 APX `push2` / `pop2`, `genPushCalleeSavedRegistersFromMaskAPX`, `codegenxarch.cpp:10114`), stack probes, OSR prologs, PAC; code may be freed before the fix-up (then skip the fix-up) |

(a) IDL:

```idl
typedef struct _COR_PRF_FRAME_CHAIN_GAP
{
    UINT_PTR beginAddress;      // absolute, inclusive
    UINT_PTR endAddress;        // absolute, exclusive
    LONG32   spToReturnAddress; // return address at [SP + n]; -1: in LR (arm64)
    ULONG32  reserved;          // FP holds the caller's FP for every IP in the gap
} COR_PRF_FRAME_CHAIN_GAP;

interface ICorProfilerInfo16 : ICorProfilerInfo15
{
    // Not signal-safe. Gaps of one code version (root, cold part, funclets).
    // A method without a frame pointer has one gap that covers its whole body.
    HRESULT GetCodeFrameChainGaps(
        [in]  UINT_PTR                pNativeCodeStartAddress,
        [in]  ULONG32                 cGaps,
        [out] ULONG32                *pcGaps,
        [out, size_is(cGaps), length_is(*pcGaps)] COR_PRF_FRAME_CHAIN_GAP gaps[]);
}
```

On arm64 (a) is almost free: inside every gap the return address is in `LR`. On x64 the
`spToReturnAddress` per prolog step is the only part that needs unwind data, and the runtime
computes it.

### 5.5 Limits

| Case | Effect with the `FP` walk | Mitigation |
|---|---|---|
| x64 methods without a frame | The JIT omits `RBP` frames for small methods: optimized, IL at most 100 bytes, at most 3 blocks, no loop, at most one non-tail call, no indirect call, no P/Invoke (`rpMustCreateEBPFrame`, `runtime:src/coreclr/jit/regalloc.cpp:112-158`; `DEFAULT_MAX_INLINE_SIZE`, `jit/compiler.h:12789-12790`). `RBP` stays callee-saved, so the chain is not broken, but such a method is **missing** when it is not frame 0 | As frame 0: one (a) gap covering the body. In the middle of the stack: not recoverable without unwind data; measure it with the oracle test |
| arm64 methods without a frame | none: frames are forced ("Temporary ARM64 force frame pointer", `regalloc.cpp:160-167`) | |
| Funclets | x64 and arm64 funclets keep the parent's `FP` and do not push it (`codegenxarch.cpp:10782-10790`, `codegenarm64.cpp:1163-1172`). The funclet and the EH dispatch frames below it are skipped; the walk continues at the parent method | Acceptable (the parent method is reported). Report a funclet frame 0 by its IP |
| OSR (x64) | The OSR prolog pushes a fake return address (`push rax`) then a copy of the Tier0 saved `RBP` (`codegencommon.cpp:5562,5576-5580`). The step out of the OSR frame reads the fake slot: one wrong IP, and the real caller (in the Tier0 frame) is lost | Flag OSR code versions (an `OSR` flag in (a), or `GetCodeInfo4` + tiering info) and read the caller from the Tier0 frame; verify arm64 in the prototype |
| `Frame` crossings (P/Invoke, `InlinedCallFrame`, reverse P/Invoke) | Native code without frame pointers breaks the chain; `libunwind` handles the native part as today | Optional: walk `Thread::m_pFrame` with descriptor offsets (`datadescriptor.inc:43`) to re-enter managed code, as Candidate A `FULL` does |
| x64 epilog detection | only the `ret` instruction is in a gap (`RBP` is restored by `pop rbp` just before) | (a) or a one-byte check of `C3` at the IP |
| arm64 PAC on `LR` | signed return addresses when PAC is on | strip with the mask; never authenticate ([2.4](#24-c-the-in-tree-c-unwinder)) |
| Non-leaf stubs (VSD resolve, call counting) | they have frames or tail-jump; `otel` does not flag them leaf | follow the `FP` chain |

### 5.6 Estimated LOC, test plan, and trade-offs

| Variant | Runtime product | Runtime tests | Profiler |
|---|---|---|---|
| C1 + (b) | 0 | 0 | about 1,300: descriptor JSON parser 300, map and stub-list walker 300, published range array 150, walk changes 150, x64 + arm64 pattern fix-up 400 |
| C2 + (a) | about 550: `corprof.idl` 60, `proftoeeinterfaceimpl.*` 180, generation + enumeration in `codeman.*` 60, gap computation 250 | about 500 | about 600: range snapshot 150, walk changes 150, fix-up from gaps 300 |

Test plan `src/tests/profiler/coderanges/` (C2 + (a)), same layout and matrix as
[4.7](#47-test-plan-srctestsprofilercodeunwindinfo):

- **Coverage:** every sampled IP that `GetFunctionFromIP` resolves is inside a `JIT` or
  `READYTORUN` range; the IP of a precode, VSD and call-counting stub hit by a sample is in a
  `STUB` range with the right `stubKind`.
- **Generation:** it changes after a new code heap, an R2R image load, and a collectible ALC
  unload; it does not change in a steady loop.
- **Gaps:** at markers, the profilee raises `SIGUSR1`; the test profiler does the `FP` walk plus
  the fix-up and compares with a synchronous `DoStackSnapshot`. Add methods built to be
  frameless on x64 (one call, no loop), funclets, and OSR loops.
- **Matrix:** `Checked` `Core_Root`, `RunCrossGen2=1`, `DOTNET_JitStress=2` (changes frame
  shapes), `DOTNET_GCStress=0xC`, collectible ALC unload loop, Linux x64 and arm64.

C1 + (b) needs no runtime change: test it in `dd-trace-dotnet` with the same oracle (synchronous
`DoStackSnapshot` at markers) on stock .NET 10.

| Pro | Con |
|---|---|
| No `UNWIND_INFO` interpreter and no per-method unwind cache in the profiler. | x64 frameless methods are lost in the middle of the stack. |
| The signal handler reads only the stack: no unload race, no locks. | OSR (x64) and funclets need special cases. |
| Smallest or zero runtime change; C1 + (b) runs on .NET 10 today. | C1 depends on runtime internals and on the descriptor version; (b) depends on JIT code shapes. |
| Same approach as a profiler that already works in production (`otel`). | Frame 0 fix-up needs data captured in-signal (256 bytes per sample). |

### 5.7 Version support

- `otel` supports only .NET 6 to 10: `version < 6.0.0 || version >= 11.0.0` is rejected
  (`otel:interpreter/dotnet/dotnet.go:168`).
- It uses the cDAC contract descriptor only from .NET 10 ("Introspection data present in CDAC
  starting dotnet 10", `otel:interpreter/dotnet/data.go:249`). For .NET 6 to 9 it hard-codes
  struct offsets and DAC-table slots per major version (`data.go:250-340`), with notes that
  `_DEBUG` builds and `FEATURE_GDBJIT` change them (`data.go:265,267,278`).
- The code-range structure changed: a `RangeSection` linked list on .NET 6 and 7
  (`walkRangeSectionList`, `instance.go:410`), the `RangeSectionMap` from .NET 8
  (`walkRangeSectionMap`, `instance.go:514`; selected in `data.go:283-309`). The nibble-map format
  changed in .NET 10 (`dotnet10_find_code_start`, selected when the `ExecutionManager` contract is
  version 2 or more, `instance.go:260`).
- The frame-pointer guarantee (`clr-abi.md:581`, `regalloc.cpp:112-167`) is not tied to these
  versions.

Consequences:

- **C1** is clean only from .NET 10 (descriptor). .NET 6 to 9 need per-version offset tables, and
  each new major version must be checked.
- **C2** (like A and B) exists only on the runtime that ships `ICorProfilerInfo16`. Older
  runtimes keep today's unwinder.

```mermaid
flowchart TB
    subgraph Sources["Code ranges, outside signals (sampler thread)"]
        C1["C1: walk RangeSectionMap + stub RangeLists<br/>via contract descriptor offsets (.NET 10+)"]
        C2["C2: ICorProfilerInfo16::GetCodeRanges<br/>generation counter"]
        SNAP["Immutable sorted range array<br/>JIT / R2R / stub kind / leaf flag"]
    end
    subgraph Signal["SIGPROF / SIGUSR1 handler: stack and registers only"]
        REGS["ucontext: IP, SP, FP, LR"]
        CLASS["Binary search IP in range array"]
        LEAF["Leaf stub: RA at [SP] (x64) or LR (arm64)"]
        FPW["FP chain: ip = [FP+8], FP = [FP], PAC strip"]
        NAT["Native IP: libunwind (x64) or bounded skip (arm64)"]
        COPY["Copy frame 0: IP, SP, FP, LR, 32 stack words"]
    end
    subgraph After["Outside signals"]
        FIX["Frame 0 fix-up: (a) GetCodeFrameChainGaps<br/>or (b) prolog/epilog pattern match"]
        SYM["GetFunctionFromIP: symbolize"]
        OUT["Callstack"]
    end
    C1 --> SNAP
    C2 --> SNAP
    SNAP --> CLASS
    REGS --> CLASS
    REGS --> COPY
    CLASS -->|"stub, leaf"| LEAF
    CLASS -->|"JIT or R2R"| FPW
    CLASS -->|"none"| NAT
    LEAF --> FPW
    FPW -->|"next IP native"| NAT
    FPW --> FIX
    NAT --> FIX
    COPY --> FIX
    FIX --> SYM
    SYM --> OUT
```

## 6. Comparison, scoping, and benchmark plan

| | Candidate A | Candidate B (B1) | Candidate C |
|---|---|---|---|
| Runtime product LOC | about 1,300 | about 530 | 0 (C1 + (b)) or about 550 (C2 + (a)) |
| Runtime test LOC | about 700 | about 600 | 0 or about 500 |
| Profiler LOC | about 500 (call site, fall back to `libunwind`) | about 1,500 to 2,000 | about 1,300 (C1 + (b)) or about 600 (C2 + (a)) |
| Runtime files | `corprof.idl`, `corerror.xml`, `proftoeeinterfaceimpl.*`, new `signalsafestackwalk.*`, `codeman.*`, `dynamicmethod.cpp`, `unwinder/*`, `threads.h` | `corprof.idl`, `corerror.xml`, `proftoeeinterfaceimpl.*`, `codeman.*` | none (C1 + (b)); `corprof.idl`, `proftoeeinterfaceimpl.*`, `codeman.*` (C2 + (a)) |
| Profiler keeps a per-method cache / interprets `UNWIND_INFO` | no / no | yes / yes | no / no |
| Correctness at leaf / prolog / epilog | runtime unwinder | as good as the translation; verified by the oracle test | frame 0 fix-up; x64 frameless methods lost mid-stack; OSR (x64) special case |
| Explicit `Frame` crossings | yes (`FULL`) | no | no (optional `m_pFrame` walk) |
| Runtime code or runtime memory read in-signal | yes | no | no (stack only) |
| Upstream risk | high (in-signal runtime code, new invariants) | low to medium (data API) | none (C1) or low (C2: two small data APIs) |
| Runtime versions | only the runtime that ships `ICorProfilerInfo16` | only the runtime that ships `ICorProfilerInfo16` | C1: .NET 10+ (descriptor), .NET 6 to 9 with per-version offset tables; C2: only the runtime that ships `ICorProfilerInfo16` |

Older runtimes keep today's unwinder for A, B and C2.

### 6.1 Benchmark workloads

Run with `DD_INTERNAL_PROFILING_EXPERIMENTAL_UNWINDER` = `default` | `clr_snapshot` (A) |
`clr_unwind_info` (B1) | `clr_fp_chain` (C), on Linux x64 and arm64, same machine, 5 runs each.
`clr_fp_chain` starts as C1 + (b) on stock .NET 10 (no runtime change), then C2 + (a) on the
prototype runtime.

1. `Samples.Computer01` `PiComputation` and `FibonacciComputation` (CPU-bound, deep managed stacks).
2. `Samples.Computer01` `TieredCompilation` (code-version churn, OSR).
3. `Samples.Computer01` `LinuxDlIteratePhdrDeadlock` and `LinuxSignalHandler` (dynamic-linker
   activity and signal stress; today's discard source).
4. `Samples.ExceptionGenerator` (funclets).
5. `Samples.BuggyBits` / `Samples.Website-AspNetCore01` under load (realistic mix, P/Invoke).
6. A collectible ALC load/unload loop (new small scenario).
7. Small-method call chains (x64 frameless methods, new small scenario) to measure C's gap.

### 6.2 Metrics and decision rubric

| Metric | Weight | Measure |
|---|---|---|
| Frame completeness (leaf, prolog, epilog, stub) | 30 % | share of samples whose managed frames match the oracle (synchronous `DoStackSnapshot` at markers) |
| Discard rate | 20 % | samples dropped / samples taken |
| Signal handler latency | 15 % | p50 / p99 time inside the handler |
| CPU overhead | 15 % | process CPU vs profiler off |
| RSS | 10 % | steady-state RSS delta vs `default` |
| Upstream and maintenance cost | 10 % | runtime LOC, review risk, profiler LOC |

Rules:

- A candidate with any crash or hang in the stress matrix is out.
- If completeness differs by less than 2 points, the cheapest path wins, in this order: C, B, A.
- B wins over C only if it beats C by at least 2 points of completeness (for example on x64
  frameless methods or OSR).
- A wins only if it beats the best of B and C by at least 5 points of completeness or halves the
  discard rate.

## Appendix A. API Proposal draft: Candidate A

> Ready to file on `dotnet/runtime` with label `area-Diagnostics-coreclr`, title
> `[API Proposal]: ICorProfilerInfo16::DoStackSnapshotSignalSafe for async-signal-safe stack walks on Linux`.
> It must not contain internal links.

### Background and motivation

Sampling profilers on Linux interrupt threads with `SIGPROF` or a real-time signal and walk the
stack in the handler. `ICorProfilerInfo2::DoStackSnapshot` cannot be used there: it takes locks,
can allocate, and, cross-thread, returns `E_NOTIMPL` on Linux. Profilers fall back to
`libunwind`, which has no unwind data for JIT or ReadyToRun code (CoreCLR stores Windows-style
`RUNTIME_FUNCTION` / `UNWIND_INFO` on Linux and does not register it anywhere). The result is
lost or wrong frames at leaf functions, prologs, epilogs and stubs.

The runtime already has every piece needed for a lock-free walk: the lock-free range section map
for non-collectible code, the constant-time nibble map, the R2R `RUNTIME_FUNCTION` table, and the
in-process unwinder (`unwinder_wks`). It also already performs an in-signal code lookup for
thread activation (`CheckActivationSafePoint`).

### API Proposal

The IDL in section 3.2 of this document: `ICorProfilerInfo16::DoStackSnapshotSignalSafe`,
`COR_PRF_REGISTER_SEED`, `COR_PRF_SIGNAL_SAFE_FRAME`, `COR_PRF_SIGNAL_SAFE_WALK_FLAGS`,
`COR_PRF_SIGNAL_SAFE_FRAME_KIND`, and `CORPROF_E_UNSUPPORTED_OS`.

### API Usage

```cpp
static thread_local COR_PRF_SIGNAL_SAFE_FRAME t_frames[512];

void OnSigprof(int, siginfo_t*, void* ctx)
{
    auto* uc = static_cast<ucontext_t*>(ctx);
    COR_PRF_REGISTER_SEED seed = {};
    seed.cbSize = sizeof(seed);
#if defined(__x86_64__)
    seed.instructionPointer = uc->uc_mcontext.gregs[REG_RIP];
    seed.stackPointer       = uc->uc_mcontext.gregs[REG_RSP];
    seed.framePointer       = uc->uc_mcontext.gregs[REG_RBP];
#elif defined(__aarch64__)
    seed.instructionPointer = uc->uc_mcontext.pc;
    seed.stackPointer       = uc->uc_mcontext.sp;
    seed.framePointer       = uc->uc_mcontext.regs[29];
    seed.linkRegister       = uc->uc_mcontext.regs[30];
#endif
    ULONG32 count = 0;
    COR_PRF_REGISTER_SEED resume = {};
    HRESULT hr = g_info16->DoStackSnapshotSignalSafe(
        &seed, 0, 0, COR_PRF_SIGNAL_SAFE_WALK_FULL, 512, &count, t_frames, &resume);
    // Publish t_frames[0..count) to a lock-free ring; resolve outside the signal.
}
```

### Alternative Designs

- Candidate B (`GetCodeUnwindInfo`): expose the unwind data and let the profiler unwind.
- Publishing JIT unwind data as DWARF for `libunwind` (`_U_dyn_register`): global linked list,
  linear lookup, and `UNW_INFO_FORMAT_DYNAMIC` is not implemented on DWARF targets.
- Running the cDAC in-process: it is a managed NativeAOT library that allocates, locks and uses
  exceptions.

### Risks

- New invariant for every code-release path (release sequence and grace period).
- Checked-build asserts and contracts must stay off the signal path.
- `FEAT_FPAC` on arm64: the walk must strip PAC, not authenticate.

## Appendix B. API Proposal draft: Candidate B

> Ready to file on `dotnet/runtime` with label `area-Diagnostics-coreclr`, title
> `[API Proposal]: ICorProfilerInfo16::GetCodeUnwindInfo to expose JIT and ReadyToRun unwind data`.
> It must not contain internal links.

### Background and motivation

On Linux, CoreCLR stores Windows-style unwind data (`RUNTIME_FUNCTION` + `UNWIND_INFO` on x64,
`.pdata` / `.xdata` on arm64) for JIT and ReadyToRun code, but no API exposes it and nothing
registers it with the platform unwinder (`UnwindInfoTable::PublishUnwindInfoForMethod` is a no-op
outside Windows x64). Sampling profilers that unwind in a signal handler therefore guess managed
frames with frame pointers, which fails at leaf functions, prologs, epilogs and in methods without
a frame pointer.

`ICorProfilerInfo9::GetCodeInfo4` already returns the code regions of one code version by native
code start. This proposal returns the matching unwind data with the same key, so profilers can
unwind managed frames themselves without calling the runtime in the signal handler.

### API Proposal

The IDL in section 4.2 of this document: `ICorProfilerInfo16::GetCodeUnwindInfo`,
`ICorProfilerInfo16::GetRuntimeStubRanges`, `COR_PRF_UNWIND_FORMAT`, `COR_PRF_CODE_UNWIND_ENTRY`,
`COR_PRF_UNWIND_ENTRY_FLAGS`, `COR_PRF_STUB_CODE_RANGE`, `COR_PRF_STUB_UNWIND_RULE`.

### API Usage

```cpp
HRESULT CacheUnwindInfo(ICorProfilerInfo16* info, UINT_PTR codeStart)
{
    COR_PRF_UNWIND_FORMAT format;
    ULONG32 cEntries = 0, cbData = 0;
    HRESULT hr = info->GetCodeUnwindInfo(codeStart, &format, 0, &cEntries, nullptr, 0, &cbData, nullptr);
    if (hr != HRESULT_FROM_WIN32(ERROR_INSUFFICIENT_BUFFER)) return hr;

    std::vector<COR_PRF_CODE_UNWIND_ENTRY> entries(cEntries);
    std::vector<BYTE> data(cbData);
    hr = info->GetCodeUnwindInfo(codeStart, &format, cEntries, &cEntries, entries.data(),
                                 cbData, &cbData, data.data());
    // Digest entries + data into a signal-safe table owned by the profiler.
    return hr;
}
```

### Alternative Designs

- Candidate A (`DoStackSnapshotSignalSafe`): the runtime walks in the signal handler.
- Returning pointers into runtime memory instead of a copy: smaller, but collectible unload would
  free the data under the profiler.
- Emitting DWARF CFI for CoreCLR JIT code (as NativeAOT does): a much larger JIT change and still
  needs a registration mechanism.

### Risks

- The unwind format becomes a documented contract for profilers (it already is one for the DAC
  and cDAC: `StackWalk.md` states the Windows-style format on all platforms).
- Profilers must handle code-version lifetime themselves.

## Appendix C. API Proposal draft: Candidate C

> Ready to file on `dotnet/runtime` with label `area-Diagnostics-coreclr`, title
> `[API Proposal]: ICorProfilerInfo16::GetCodeRanges and GetCodeFrameChainGaps for frame-pointer stack walks`.
> It must not contain internal links. File it only if the benchmark picks C2 + (a).

### Background and motivation

On Linux, CoreCLR keeps frame pointers in JIT and ReadyToRun code (`clr-abi.md`), so a sampling
profiler can walk managed frames in a signal handler by following the frame-pointer chain. Two
pieces are missing: which address ranges hold managed code or runtime stubs (and which stubs have
no frame), and where frame 0 is when the signal lands in a prolog, an epilog, or a method without
a frame pointer. Profilers either read runtime internals (as eBPF profilers do, with per-version
offsets) or keep a per-method cache from JIT callbacks.

### API Proposal

The IDL in section 5 of this document: `ICorProfilerInfo16::GetCodeRanges`,
`ICorProfilerInfo16::GetCodeFrameChainGaps`, `COR_PRF_CODE_RANGE`, `COR_PRF_CODE_RANGE_KIND`,
`COR_PRF_CODE_RANGE_FLAGS`, `COR_PRF_FRAME_CHAIN_GAP`.

### API Usage

```cpp
// Sampler thread, not in a signal handler.
void RefreshRanges(ICorProfilerInfo16* info, RangeTable& table)
{
    ULONG64 generation = 0;
    ULONG32 count = 0;
    if (info->GetCodeRanges(table.Generation(), &generation, 0, &count, nullptr) == S_FALSE)
        return; // unchanged
    std::vector<COR_PRF_CODE_RANGE> ranges(count);
    if (SUCCEEDED(info->GetCodeRanges(0, &generation, count, &count, ranges.data())))
        table.Publish(std::move(ranges), generation); // sorted, swapped with a release store
}
```

### Alternative Designs

- Candidate A (`DoStackSnapshotSignalSafe`): the runtime walks in the signal handler.
- Candidate B (`GetCodeUnwindInfo`): full unwind data per code version; the profiler interprets it.
- Reading `RangeSectionMap` through the cDAC contract descriptor: no runtime change, but it
  depends on runtime internals and needs non-faulting reads.

### Risks

- x64 methods without a frame pointer are still missing in the middle of the stack.
- Frame-chain gaps become a documented contract on the JIT's prolog and epilog shapes.
