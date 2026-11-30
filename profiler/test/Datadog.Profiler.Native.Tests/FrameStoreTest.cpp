// Unless explicitly stated otherwise all files in this repository are licensed under the Apache 2 License.
// This product includes software developed at Datadog (https://www.datadoghq.com/). Copyright 2022 Datadog, Inc.

#include "gtest/gtest.h"
#include "gmock/gmock.h"

#include "FrameStore.h"
#include "ManagedCodeCache.h"
#include "MetricsRegistry.h"
#include "MockProfilerInfo.h"

#include <memory>
#include <string>

using namespace testing;

namespace {

// The strings produced by FrameStore::GetFrame. Kept in sync with the private constants
// in FrameStore.cpp. If the production strings change, update these so the test intent
// stays explicit.
constexpr const char* NotResolvedFrameText =
    "|lm:Unknown-Assembly |ns: |ct:Unknown-Type |cg: |fn:NotResolvedFrame |fg: |sg:(?)";
constexpr const char* FakeContentionFrameText =
    "|lm:Unknown-Assembly |ns: |ct:Unknown-Type |cg: |fn:lock-contention |fg: |sg:(?)";
constexpr const char* FakeAllocationFrameText =
    "|lm:Unknown-Assembly |ns: |ct:Unknown-Type |cg: |fn:allocation |fg: |sg:(?)";
constexpr const char* UnknownManagedFrameText =
    "|lm:Unknown-Assembly |ns: |ct:Unknown-Type |cg: |fn:Unknown-Method |fg: |sg:(?)";

} // namespace

// These tests guard the contract that FrameStore::GetFrame uses to tell
// RawSampleTransformer whether a frame is resolved (kept) or not (dropped):
//   - pair<true, ...>  => keep the frame in the sample
//   - pair<false, ...> => drop the frame from the sample
//
// Native instruction pointers (addresses that don't belong to any managed method)
// MUST be reported as "not resolved" (false) so that they are filtered out by the
// transformer. Regressing this behavior causes long runs of "NotResolvedFrame"
// entries at the top of exception/walltime profiles on platforms that unwind
// native frames before reaching managed frames (notably Linux ARM64, where the
// HybridUnwinder walks native frames via libunwind before transitioning to
// managed frames via frame-pointer unwinding).
//
// Two parallel code paths exist in FrameStore::GetFrame:
//   * no ManagedCodeCache: asks ICorProfilerInfo::GetFunctionFromIP directly
//   * with ManagedCodeCache: asks the cache for the FunctionID
// Both must behave the same way for native IPs.

// Test 2: No-cache path - a native IP (FAILED hr from GetFunctionFromIP) must be
// reported as not resolved so RawSampleTransformer drops it from the sample.
TEST(FrameStoreTest, GetFrame_NoCache_NativeIp_ReturnsNotResolvedAndDropped)
{
    auto mockProfiler = MockProfilerInfo{};

    EXPECT_CALL(mockProfiler, GetFunctionFromIP(_, _))
        .WillRepeatedly(Return(E_FAIL));

    FrameStore frameStore(
        /*pCorProfilerInfo*/ &mockProfiler,
        /*pConfiguration  */ nullptr,
        /*pDebugInfoStore */ nullptr,
        /*pManagedCodeCache*/ nullptr);

    // IP must be greater than FrameStore::MaxFakeIP so we don't hit the fake-IP
    // short-circuit at the top of GetFrame.
    const uintptr_t nativeIp = 0x12345;

    auto [isResolved, frameInfo] = frameStore.GetFrame(nativeIp);

    EXPECT_FALSE(isResolved) << "Native IPs must be reported as unresolved so "
                                "RawSampleTransformer drops them from the sample.";
    EXPECT_EQ(std::string(frameInfo.Frame), std::string(NotResolvedFrameText));
}

// Test 5: Cached path - a native IP that is not in any managed code range must be
// reported as not resolved. The ManagedCodeCache returns InvalidFunctionId for
// such IPs; FrameStore must translate that to isResolved == false.
//
// This is the regression guard for the ARM64 exception-profiling issue where a
// long sequence of "NotResolvedFrame" entries leaked into the sample because
// FrameStore was returning isResolved == true for InvalidFunctionId.
TEST(FrameStoreTest, GetFrame_WithCache_NativeIp_ReturnsNotResolvedAndDropped)
{
    auto mockProfiler = MockProfilerInfo{};

    // Empty cache => any IP resolves to InvalidFunctionId (there are no registered
    // JIT ranges and no R2R modules), which is exactly the "native IP" case.
    MetricsRegistry metricsRegistry;
    auto cache = std::make_unique<ManagedCodeCache>(&mockProfiler, metricsRegistry);
    cache->Initialize();

    FrameStore frameStore(
        /*pCorProfilerInfo*/ &mockProfiler,
        /*pConfiguration  */ nullptr,
        /*pDebugInfoStore */ nullptr,
        /*pManagedCodeCache*/ cache.get());

    // Sanity-check the upstream contract we rely on: the cache must report the IP
    // as "definitely native" (a value equal to InvalidFunctionId), not nullopt.
    const uintptr_t nativeIp = 0xDEAD;
    auto cacheResult = cache->GetFunctionInfo(nativeIp);
    ASSERT_TRUE(cacheResult.has_value());
    ASSERT_EQ(ManagedCodeCache::InvalidFunctionId, cacheResult->FunctionId);

    auto [isResolved, frameInfo] = frameStore.GetFrame(nativeIp);

    EXPECT_FALSE(isResolved) << "Native IPs (InvalidFunctionId from the cache) must "
                                "be reported as unresolved so RawSampleTransformer "
                                "drops them from the sample.";
    EXPECT_EQ(std::string(frameInfo.Frame), std::string(NotResolvedFrameText));

    cache.reset();
}

// Test: an IP resolving to a dynamic method must be dropped (isResolved=false) instead
// of being resolved into the misleading Unknown-Method placeholder: such methods have no
// metadata token, so their name could never be resolved anyway.
TEST(FrameStoreTest, GetFrame_WithCache_DynamicMethod_ReturnsNotResolvedAndDropped)
{
    auto mockProfiler = MockProfilerInfo{};

    const FunctionID dynamicFuncId = 0xD1;
    const uintptr_t codeStart = 0x20000;
    const ULONG32 codeSize = 0x100;

    EXPECT_CALL(mockProfiler, GetCodeInfo2(dynamicFuncId, _, _, _))
        .WillOnce([codeStart, codeSize](FunctionID, ULONG32, ULONG32* pcCodeInfos,
                                         COR_PRF_CODE_INFO codeInfos[]) {
            if (pcCodeInfos != nullptr) *pcCodeInfos = 1;
            if (codeInfos != nullptr)
            {
                codeInfos[0].startAddress = codeStart;
                codeInfos[0].size = codeSize;
            }
            return S_OK;
        });

    MetricsRegistry metricsRegistry;
    auto cache = std::make_unique<ManagedCodeCache>(&mockProfiler, metricsRegistry);
    cache->Initialize();
    cache->AddFunction(dynamicFuncId, /*isDynamic*/ true);

    FrameStore frameStore(
        /*pCorProfilerInfo*/ &mockProfiler,
        /*pConfiguration  */ nullptr,
        /*pDebugInfoStore */ nullptr,
        /*pManagedCodeCache*/ cache.get());

    auto [isResolved, frameInfo] = frameStore.GetFrame(codeStart + 0x10);

    EXPECT_FALSE(isResolved) << "Dynamic-method frames must be dropped, not resolved "
                                 "into a placeholder that implies a resolution failure.";
    EXPECT_EQ(std::string(frameInfo.Frame), std::string(NotResolvedFrameText));

    cache.reset();
}

// Test: fake IPs (addresses < 4KB used by the profiler for synthetic frames such as
// lock-contention or allocation) short-circuit at the top of GetFrame. They must be
// returned as {resolved=true, <placeholder frame>} so the RawSampleTransformer keeps
// them in the final sample. Regressing this behavior would hide contention/allocation
// profiles.
TEST(FrameStoreTest, GetFrame_FakeIps_ShortCircuitToResolvedPlaceholders)
{
    auto mockProfiler = MockProfilerInfo{};

    // No call to GetFunctionFromIP is expected: the fake-IP branch short-circuits
    // before reaching the resolver. Setting a strict mock verifies this contract.
    EXPECT_CALL(mockProfiler, GetFunctionFromIP(_, _)).Times(0);

    FrameStore frameStore(
        /*pCorProfilerInfo*/ &mockProfiler,
        /*pConfiguration  */ nullptr,
        /*pDebugInfoStore */ nullptr,
        /*pManagedCodeCache*/ nullptr);

    {
        auto [isResolved, frameInfo] = frameStore.GetFrame(FrameStore::FakeLockContentionIP);
        EXPECT_TRUE(isResolved);
        EXPECT_EQ(std::string(frameInfo.Frame), std::string(FakeContentionFrameText));
    }
    {
        auto [isResolved, frameInfo] = frameStore.GetFrame(FrameStore::FakeAllocationIP);
        EXPECT_TRUE(isResolved);
        EXPECT_EQ(std::string(frameInfo.Frame), std::string(FakeAllocationFrameText));
    }
    {
        auto [isResolved, frameInfo] = frameStore.GetFrame(FrameStore::FakeUnknownIP);
        EXPECT_TRUE(isResolved);
        EXPECT_EQ(std::string(frameInfo.Frame), std::string(UnknownManagedFrameText));
    }
}

// Test: OnModuleUnloaded unlinks unloaded FunctionIDs from FrameStore::_methods so a reused
// FunctionID (MethodDesc* address) re-resolves cleanly, while keeping existing FrameInfoView
// string_views valid in memory via _retiredMethodNodes.
TEST(FrameStoreTest, OnModuleUnloaded_RetiresFunctionIdWithoutInvalidatingExistingFrameViews)
{
    auto mockProfiler = MockProfilerInfo{};

    constexpr ModuleID modA = 0x10;
    constexpr ModuleID modB = 0x20;
    constexpr FunctionID reusedFuncId = 0x5555;
    constexpr uintptr_t codeStart = 0x80000;
    constexpr ULONG32 codeSize = 0x100;

    mockProfiler.SetFunctionInfo(reusedFuncId, modA);

    MetricsRegistry metricsRegistry;
    auto cache = std::make_unique<ManagedCodeCache>(&mockProfiler, metricsRegistry);
    ASSERT_TRUE(cache->Initialize());

    EXPECT_CALL(mockProfiler, GetNativeCodeStartAddresses(reusedFuncId, 0, _, _, _))
        .Times(2)
        .WillRepeatedly([codeStart](FunctionID, ReJITID, ULONG32, ULONG32* pcStarts, UINT_PTR starts[]) {
            *pcStarts = 1;
            starts[0] = codeStart;
            return S_OK;
        });
    EXPECT_CALL(mockProfiler, GetCodeInfo4(codeStart, _, _, _))
        .Times(2)
        .WillRepeatedly([codeStart, codeSize](UINT_PTR, ULONG32, ULONG32* pcInfos, COR_PRF_CODE_INFO infos[]) {
            *pcInfos = 1;
            infos[0].startAddress = codeStart;
            infos[0].size = codeSize;
            return S_OK;
        });
    EXPECT_CALL(mockProfiler, GetModuleInfo2(modA, _, _, _, _, _, _))
        .WillOnce(Return(E_FAIL));

    cache->AddFunction(reusedFuncId, /*rejitId*/ 0, /*isDynamic*/ false);

    FrameStore frameStore(
        /*pCorProfilerInfo*/ &mockProfiler,
        /*pConfiguration  */ nullptr,
        /*pDebugInfoStore */ nullptr,
        /*pManagedCodeCache*/ cache.get());

    // First resolution: GetModuleMetaData is E_NOTIMPL, so GetManagedFrame returns UnknownManagedFrame
    // (or exercises GetFunctionInfo2); now also exercise _methods extraction by retiring modA and
    // verifying reusedFuncId is queried again on a subsequent load in modB.
    auto [resolved1, view1] = frameStore.GetFrame(codeStart + 0x10);
    EXPECT_TRUE(resolved1);

    auto unloaded = cache->RemoveModule(modA);
    ASSERT_EQ(1u, unloaded.size());
    frameStore.OnModuleUnloaded(modA, unloaded);

    // After unload and before reuse, the IP must no longer resolve as managed
    auto [resolvedUnloaded, _] = frameStore.GetFrame(codeStart + 0x10);
    EXPECT_FALSE(resolvedUnloaded);

    // Existing view1 remains readable after OnModuleUnloaded
    EXPECT_FALSE(view1.Frame.empty());

    // Re-register the same FunctionID and code range under modB
    mockProfiler.SetFunctionInfo(reusedFuncId, modB);
    cache->AddFunction(reusedFuncId, /*rejitId*/ 0, /*isDynamic*/ false);
    auto [resolved2, view2] = frameStore.GetFrame(codeStart + 0x10);
    EXPECT_TRUE(resolved2);
    EXPECT_FALSE(view2.Frame.empty());
}

#ifdef _WINDOWS
// Test (Windows only): cached-path "nullopt" branch simulates the SEH mirror inside
// ManagedCodeCache::GetFunctionInfo. When ICorProfilerInfo::GetFunctionFromIP crashes
// (e.g. module unloaded concurrently) the __try/__except in the cache returns
// std::nullopt. FrameStore must translate that to {isResolved=true, NotResolvedFrame}
// so the Windows pipeline preserves the placeholder frame rather than dropping it.
//
// This guards the distinction between "cache returned nullopt" (SEH, keep the frame)
// and "cache returned InvalidFunctionId" (native, drop the frame).
TEST(FrameStoreTest, GetFrame_WithCache_CachedPathNullopt_ReturnsResolvedPlaceholder)
{
    auto mockProfiler = MockProfilerInfo{};

    MetricsRegistry metricsRegistry;
    auto cache = std::make_unique<ManagedCodeCache>(&mockProfiler, metricsRegistry);
    cache->Initialize();

    // Register an R2R module range so GetFunctionInfo falls through to
    // GetFunctionFromIP_Original (which wraps the ICorProfilerInfo call in __try/__except).
    const uintptr_t r2rCodeStart = 0xC0000000;
    const uintptr_t r2rCodeEnd   = 0xC000FFFF;
    const uintptr_t ipInR2R      = r2rCodeStart + 0x500;

    std::vector<ModuleCodeRange> moduleRanges;
    moduleRanges.emplace_back(r2rCodeStart, r2rCodeEnd);
    cache->AddModuleRangesToCache(std::move(moduleRanges));

    // Simulate a crash during GetFunctionFromIP by raising an access violation.
    // Mirrors the real-world scenario where the CLR unloads the module containing
    // the target symbol while we resolve the IP.
    EXPECT_CALL(mockProfiler, GetFunctionFromIP(reinterpret_cast<LPCBYTE>(ipInR2R), _))
        .WillOnce([](LPCBYTE, FunctionID*) -> HRESULT {
            ::RaiseException(EXCEPTION_ACCESS_VIOLATION, 0, 0, nullptr);
            return S_OK; // unreachable
        });

    FrameStore frameStore(
        /*pCorProfilerInfo*/ &mockProfiler,
        /*pConfiguration  */ nullptr,
        /*pDebugInfoStore */ nullptr,
        /*pManagedCodeCache*/ cache.get());

    // Sanity-check the upstream contract: the cache reports nullopt (SEH path).
    ASSERT_FALSE(cache->GetFunctionInfo(ipInR2R).has_value());

    // Re-arm the mock for the GetFrame call.
    EXPECT_CALL(mockProfiler, GetFunctionFromIP(reinterpret_cast<LPCBYTE>(ipInR2R), _))
        .WillOnce([](LPCBYTE, FunctionID*) -> HRESULT {
            ::RaiseException(EXCEPTION_ACCESS_VIOLATION, 0, 0, nullptr);
            return S_OK;
        });

    auto [isResolved, frameInfo] = frameStore.GetFrame(ipInR2R);

    EXPECT_TRUE(isResolved) << "When the cache signals SEH (nullopt), FrameStore must "
                               "keep the frame (isResolved=true) to preserve the "
                               "legacy Windows placeholder behavior.";
    EXPECT_EQ(std::string(frameInfo.Frame), std::string(NotResolvedFrameText));

    cache.reset();
}
#endif

