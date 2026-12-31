// Unless explicitly stated otherwise all files in this repository are licensed under the Apache 2 License.
// This product includes software developed at Datadog (https://www.datadoghq.com/). Copyright 2022 Datadog, Inc.

#include "gtest/gtest.h"
#include "gmock/gmock.h"
#include "CorProfilerArray.h"
#include "CounterMetric.h"
#include "ManagedCodeCache.h"
#include "MetricsRegistry.h"
#include "MockProfilerInfo.h"
#include "FrameStore.h"

#include <algorithm>
#include <future>
#include <atomic>
#include <chrono>
#include <cstddef>
#include <thread>
#include <type_traits>
#include <utility>
#include <vector>

using namespace testing;

namespace {

// Body of a GetCodeInfo2/GetCodeInfo4 mock reporting `infos`. When the buffer is too small, the
// runtime either fails with ERROR_INSUFFICIENT_BUFFER or succeeds: both report the full count.
HRESULT ReportCodeInfos(const std::vector<COR_PRF_CODE_INFO>& infos, bool insufficientBufferHr,
                        ULONG32 capacity, ULONG32* pcCodeInfos, COR_PRF_CODE_INFO codeInfos[]) {
    *pcCodeInfos = static_cast<ULONG32>(infos.size());
    if (capacity < infos.size() && insufficientBufferHr) {
        return InsufficientBufferHr;
    }
    const ULONG32 count = (std::min)(capacity, static_cast<ULONG32>(infos.size()));
    for (ULONG32 i = 0; i < count; ++i) {
        codeInfos[i] = infos[i];
    }
    return S_OK;
}

// `count` separate code ranges, such as the hot/cold splits of many native code versions
std::vector<COR_PRF_CODE_INFO> MakeCodeInfos(UINT_PTR firstStart, ULONG32 count) {
    std::vector<COR_PRF_CODE_INFO> infos(count);
    for (ULONG32 i = 0; i < count; ++i) {
        infos[i].startAddress = firstStart + (i * 0x200);
        infos[i].size = 0x100;
    }
    return infos;
}

}

// Test fixture
class ManagedCodeCacheTest : public Test {
protected:
    std::unique_ptr<testing::NiceMock<MockProfilerInfo>> mockProfiler;
    MetricsRegistry metricsRegistry;
    std::unique_ptr<ManagedCodeCache> cache;

    void SetUp() override {
        mockProfiler = std::make_unique<testing::NiceMock<MockProfilerInfo>>();
        cache = std::make_unique<ManagedCodeCache>(mockProfiler.get(), metricsRegistry);
        cache->Initialize();
    }

    void TearDown() override {
        cache.reset();
        mockProfiler.reset();
    }

    // Helper: Setup GetCodeInfo2 mock
    void SetupMockCodeInfoV2(FunctionID funcId, uintptr_t start, ULONG32 size) {
        EXPECT_CALL(*mockProfiler, GetCodeInfo2(funcId, _, _, _))
            .WillOnce([start, size](FunctionID, ULONG32, ULONG32* pcCodeInfos,
                                   COR_PRF_CODE_INFO codeInfos[]) {
                if (pcCodeInfos != nullptr) {
                    *pcCodeInfos = 1;
                }
                if (codeInfos != nullptr) {
                    codeInfos[0].startAddress = start;
                    codeInfos[0].size = size;
                }
                return S_OK;
            });
    }

    // Helper: Setup ICorProfilerInfo9 (GetNativeCodeStartAddresses + GetCodeInfo4) for one or more native versions
    void SetupMockCodeInfoV9(FunctionID funcId, ReJITID rejitId, const std::vector<std::pair<uintptr_t, ULONG32>>& versions) {
        EXPECT_CALL(*mockProfiler, GetNativeCodeStartAddresses(funcId, rejitId, _, _, _))
            .WillOnce([versions](FunctionID, ReJITID, ULONG32 cCodeStartAddresses,
                                 ULONG32* pcCodeStartAddresses, UINT_PTR codeStartAddresses[]) {
                if (pcCodeStartAddresses != nullptr) {
                    *pcCodeStartAddresses = static_cast<ULONG32>(versions.size());
                }
                if (codeStartAddresses != nullptr) {
                    const ULONG32 count = (std::min)(cCodeStartAddresses, static_cast<ULONG32>(versions.size()));
                    for (ULONG32 i = 0; i < count; ++i) {
                        codeStartAddresses[i] = versions[i].first;
                    }
                }
                return S_OK;
            });

        for (const auto& [start, size] : versions) {
            if (start == 0) {
                continue;
            }
            EXPECT_CALL(*mockProfiler, GetCodeInfo4(start, _, _, _))
                .WillOnce([start, size](UINT_PTR, ULONG32, ULONG32* pcCodeInfos,
                                        COR_PRF_CODE_INFO codeInfos[]) {
                    if (pcCodeInfos != nullptr) {
                        *pcCodeInfos = 1;
                    }
                    if (codeInfos != nullptr) {
                        codeInfos[0].startAddress = start;
                        codeInfos[0].size = size;
                    }
                    return S_OK;
                });
        }
    }

    // Helper: Setup mock for single-range non-dynamic AddFunction (ICorProfilerInfo9 path)
    void SetupMockCodeInfo(FunctionID funcId, uintptr_t start, ULONG32 size) {
        SetupMockCodeInfoV9(funcId, /*rejitId*/ 0, {{start, size}});
    }

    void RegisterModule(ModuleID moduleId, DWORD flags = COR_PRF_MODULE_COLLECTIBLE) {
        EXPECT_CALL(*mockProfiler, GetModuleInfo2(moduleId, _, _, _, _, _, _))
            .WillOnce(DoAll(SetArgPointee<6>(flags), Return(S_OK)));
        cache->AddModule(moduleId);
    }

    void SetupMockModule(FunctionID funcId, ModuleID moduleId, DWORD flags = COR_PRF_MODULE_COLLECTIBLE) {
        RegisterModule(moduleId, flags);
        EXPECT_CALL(*mockProfiler, GetFunctionInfo2(funcId, _, _, _, _, _, _, _))
            .WillRepeatedly(DoAll(SetArgPointee<2>(funcId), SetArgPointee<3>(moduleId), SetArgPointee<6>(0), Return(S_OK)));
        EXPECT_CALL(*mockProfiler, GetClassIDInfo2(funcId, _, _, _, _, _, _))
            .WillRepeatedly(DoAll(SetArgPointee<1>(moduleId), SetArgPointee<5>(0), Return(S_OK)));
    }

    // Helper: Setup ICorProfilerInfo9 for a single native code version made of `infos` code ranges.
    // The first GetCodeInfo4 call (stack buffer) is too small and the second one gets a buffer sized by the runtime.
    void SetupMockCodeInfoV9WithManyCodeInfos(FunctionID funcId, uintptr_t start, const std::vector<COR_PRF_CODE_INFO>& infos, bool insufficientBufferHr) {
        const auto totalInfos = static_cast<ULONG32>(infos.size());

        EXPECT_CALL(*mockProfiler, GetNativeCodeStartAddresses(funcId, 0, _, _, _))
            .WillOnce([start](FunctionID, ReJITID, ULONG32, ULONG32* pcCodeStarts, UINT_PTR codeStarts[]) {
                *pcCodeStarts = 1;
                codeStarts[0] = start;
                return S_OK;
            });

        InSequence seq;
        EXPECT_CALL(*mockProfiler, GetCodeInfo4(start, Lt(totalInfos), _, _))
            .WillOnce([infos, insufficientBufferHr](UINT_PTR, ULONG32 capacity, ULONG32* pcCodeInfos, COR_PRF_CODE_INFO codeInfos[]) {
                return ReportCodeInfos(infos, insufficientBufferHr, capacity, pcCodeInfos, codeInfos);
            });
        EXPECT_CALL(*mockProfiler, GetCodeInfo4(start, Ge(totalInfos), _, _))
            .WillOnce([infos, insufficientBufferHr](UINT_PTR, ULONG32 capacity, ULONG32* pcCodeInfos, COR_PRF_CODE_INFO codeInfos[]) {
                return ReportCodeInfos(infos, insufficientBufferHr, capacity, pcCodeInfos, codeInfos);
            });
    }

    // Helper: read (and reset) the IsManaged lock-failure counter.
    // GetMetrics() exchanges the underlying atomic to 0, so each call returns the
    // number of failures recorded since the previous read.
    uint64_t GetLockFailureCount() {
        auto metric = metricsRegistry.GetOrRegister<CounterMetric>("dotnet_managed_code_cache_lock_failures");
        auto metrics = metric->GetMetrics();
        return metrics.empty() ? 0 : static_cast<uint64_t>(metrics.front().second);
    }

    // Helper: read (and reset) the counter of failed ICorProfilerInfo code info calls.
    uint64_t GetCodeInfoFailureCount() {
        auto metric = metricsRegistry.GetOrRegister<CounterMetric>("dotnet_managed_code_cache_code_info_failures");
        auto metrics = metric->GetMetrics();
        return metrics.empty() ? 0 : static_cast<uint64_t>(metrics.front().second);
    }

    // Shortcut to get only the function id from the returned FunctionInfo
    FunctionID GetFuncIdOr0(uintptr_t ip) {
        auto info = cache->GetFunctionInfo(ip);
        return info.has_value() ? info->FunctionId : 0;
    }
};

// Test: Initialize returns false when profiler info pointer is null, and nullptr literal is rejected at compile time
TEST_F(ManagedCodeCacheTest, Initialize_NullProfilerInfo_ReturnsFalse) {
    static_assert(!std::is_constructible_v<ManagedCodeCache, std::nullptr_t, MetricsRegistry&>);

    ICorProfilerInfo4* nullInfo4 = nullptr;
    ManagedCodeCache nullInfo4Cache(nullInfo4, metricsRegistry);
    EXPECT_FALSE(nullInfo4Cache.Initialize());

    ICorProfilerInfo9* nullInfo9 = nullptr;
    ManagedCodeCache nullInfo9Cache(nullInfo9, metricsRegistry);
    EXPECT_FALSE(nullInfo9Cache.Initialize());
}

// Test: Single code range
TEST_F(ManagedCodeCacheTest, AddFunction_SingleRange_GetFunctionInfoReturnsCorrect) {
    FunctionID testFuncId = 12345;
    uintptr_t codeStart = 0x1000;
    ULONG32 codeSize = 0x200;

    SetupMockCodeInfo(testFuncId, codeStart, codeSize);

    cache->AddFunction(testFuncId, /*rejitId*/ 0, /*isDynamic*/ false);
    // Test IPs within range
    EXPECT_EQ(testFuncId, GetFuncIdOr0(codeStart));
    EXPECT_EQ(testFuncId, GetFuncIdOr0(codeStart + 0x100));
    EXPECT_EQ(testFuncId, GetFuncIdOr0(codeStart + codeSize - 1));

    // IPs outside range should return InvalidFunctionId (still "found", just not managed)
    auto beforeStartIp = cache->GetFunctionInfo(codeStart - 1);
    EXPECT_TRUE(beforeStartIp.has_value());
    EXPECT_EQ(ManagedCodeCache::InvalidFunctionId, beforeStartIp->FunctionId);
    auto borderIp = cache->GetFunctionInfo(codeStart + codeSize);
    EXPECT_TRUE(borderIp.has_value());
    EXPECT_EQ(ManagedCodeCache::InvalidFunctionId, borderIp->FunctionId);
}

// Test: Tiered compilation (Tier 0 followed by Tier 0 + Tier 1 reported by GetNativeCodeStartAddresses)
TEST_F(ManagedCodeCacheTest, AddFunction_TieredCompilation_CachesTier0AndTier1WithoutDuplicates) {
    FunctionID testFuncId = 67890;
    uintptr_t tier0Start = 0x2000;
    ULONG32 tier0Size = 0x100;
    uintptr_t tier1Start = 0x3000;
    ULONG32 tier1Size = 0x200;

    // First JIT (Tier 0)
    SetupMockCodeInfoV9(testFuncId, 0, {{tier0Start, tier0Size}});
    cache->AddFunction(testFuncId, /*rejitId*/ 0, /*isDynamic*/ false);
    EXPECT_EQ(testFuncId, GetFuncIdOr0(tier0Start + 0x50));
    EXPECT_TRUE(cache->IsManaged(tier0Start + 0x50).value_or(false));
    EXPECT_EQ(1u, cache->GetPageRangeCountForTest(tier0Start));

    // Second JIT (Tier 1): runtime reports both Tier 0 and Tier 1 start addresses
    SetupMockCodeInfoV9(testFuncId, 0, {{tier0Start, tier0Size}, {tier1Start, tier1Size}});
    cache->AddFunction(testFuncId, /*rejitId*/ 0, /*isDynamic*/ false);

    // Both Tier 0 and Tier 1 IPs must resolve and be reported as managed
    EXPECT_EQ(testFuncId, GetFuncIdOr0(tier0Start + 0x50));
    EXPECT_EQ(testFuncId, GetFuncIdOr0(tier1Start + 0x100));
    EXPECT_TRUE(cache->IsManaged(tier0Start + 0x50).value_or(false));
    EXPECT_TRUE(cache->IsManaged(tier1Start + 0x100).value_or(false));

    // Tier 0 and Tier 1 are on the same 64KB page (0x0000..0xFFFF); Tier 0 must not be duplicated
    EXPECT_EQ(2u, cache->GetPageRangeCountForTest(tier0Start));
}

// Test: ReJIT passes non-zero rejitId to GetNativeCodeStartAddresses and caches the ReJIT code range
TEST_F(ManagedCodeCacheTest, AddFunction_ReJIT_PassesRejitIdAndCachesCodeRange) {
    FunctionID testFuncId = 77777;
    ReJITID rejitId = 0x42;
    uintptr_t rejitStart = 0x40000;
    ULONG32 rejitSize = 0x300;

    EXPECT_CALL(*mockProfiler, GetCodeInfo2(_, _, _, _)).Times(0);
    SetupMockCodeInfoV9(testFuncId, rejitId, {{rejitStart, rejitSize}});

    cache->AddFunction(testFuncId, rejitId, /*isDynamic*/ false);

    auto info = cache->GetFunctionInfo(rejitStart + 0x150);
    ASSERT_TRUE(info.has_value());
    EXPECT_EQ(testFuncId, info->FunctionId);
    EXPECT_FALSE(info->IsDynamic);
    EXPECT_TRUE(cache->IsManaged(rejitStart + 0x150).value_or(false));
}

// Test: IsManaged for valid managed IP
TEST_F(ManagedCodeCacheTest, IsManaged_ValidManagedIP_ReturnsTrue) {
    FunctionID testFuncId = 11111;
    uintptr_t codeStart = 0x4000;
    ULONG32 codeSize = 0x150;

    SetupMockCodeInfo(testFuncId, codeStart, codeSize);
    cache->AddFunction(testFuncId, /*isDynamic*/ false);
    EXPECT_TRUE(cache->IsManaged(codeStart + 0x50).value_or(false));
}

// Test: IsManaged for invalid IP
TEST_F(ManagedCodeCacheTest, IsManaged_InvalidIP_ReturnsFalse) {
    auto deadbeef = cache->IsManaged(0xDEADBEEF);
    EXPECT_TRUE(deadbeef.has_value());
    EXPECT_FALSE(deadbeef.value());
    auto zero = cache->IsManaged(0);
    EXPECT_TRUE(zero.has_value());
    EXPECT_FALSE(zero.value());
}

// Test: Multiple functions don't interfere
TEST_F(ManagedCodeCacheTest, AddFunction_MultipleFunctions_NoInterference) {
    FunctionID func1 = 100;
    FunctionID func2 = 200;
    uintptr_t code1Start = 0x5000;
    uintptr_t code2Start = 0x6000;
    ULONG32 codeSize = 0x100;

    SetupMockCodeInfo(func1, code1Start, codeSize);
    SetupMockCodeInfo(func2, code2Start, codeSize);

    cache->AddFunction(func1, /*isDynamic*/ false);
    cache->AddFunction(func2, /*isDynamic*/ false);
    EXPECT_EQ(func1, GetFuncIdOr0(code1Start + 0x50));
    EXPECT_EQ(func2, GetFuncIdOr0(code2Start + 0x50));

    // No cross-contamination
    auto outside = cache->GetFunctionInfo(code1Start + codeSize + 10);
    EXPECT_TRUE(outside.has_value());
    EXPECT_EQ(ManagedCodeCache::InvalidFunctionId, outside->FunctionId);
}

// Test: Thread safety (concurrent AddFunction calls)
TEST_F(ManagedCodeCacheTest, AddFunction_ConcurrentCalls_ThreadSafe) {
    const int numThreads = 4;
    const int functionsPerThread = 10;

    // Pre-setup all mock expectations (GoogleMock is not thread-safe for EXPECT_CALL)
    for (int t = 0; t < numThreads; t++) {
        for (int i = 0; i < functionsPerThread; i++) {
            FunctionID funcId = (t * 1000) + i;
            uintptr_t codeStart = 0x10000 + (funcId * 0x1000);
            ULONG32 codeSize = 0x100;

            SetupMockCodeInfo(funcId, codeStart, codeSize);
        }
    }

    // Now spawn threads to call AddFunction concurrently
    std::vector<std::thread> threads;
    for (int t = 0; t < numThreads; t++) {
        threads.emplace_back([this, t, functionsPerThread]() {
            for (int i = 0; i < functionsPerThread; i++) {
                FunctionID funcId = (t * 1000) + i;
                cache->AddFunction(funcId, /*isDynamic*/ false);
            }
        });
    }

    for (auto& thread : threads) {
        thread.join();
    }

    // Verify every function is retrievable by IP
    for (int t = 0; t < numThreads; t++) {
        for (int i = 0; i < functionsPerThread; i++) {
            FunctionID funcId = (t * 1000) + i;
            uintptr_t codeStart = 0x10000 + (funcId * 0x1000);

            auto result = cache->GetFunctionInfo(codeStart + 0x50);
            EXPECT_TRUE(result.has_value())
                << "Function " << funcId << " not found at IP 0x" << std::hex << (codeStart + 0x50);
            EXPECT_EQ(funcId, result.has_value() ? result->FunctionId : 0)
                << "Wrong FunctionID for function " << funcId;

            EXPECT_TRUE(cache->IsManaged(codeStart + 0x50).value_or(false))
                << "IsManaged returned false for function " << funcId;
        }
    }

    // Verify an IP outside all registered ranges returns InvalidFunctionId
    auto outside = cache->GetFunctionInfo(0xDEAD);
    EXPECT_TRUE(outside.has_value());
    EXPECT_EQ(ManagedCodeCache::InvalidFunctionId, outside->FunctionId);
    auto outsideIsManaged = cache->IsManaged(0xDEAD);
    EXPECT_TRUE(outsideIsManaged.has_value());
    EXPECT_FALSE(outsideIsManaged.value());
}

// Test: IsManaged (no blocking)
TEST_F(ManagedCodeCacheTest, IsManaged_ConcurrentAccess) {
    FunctionID testFuncId = 999;
    uintptr_t codeStart = 0x7000;
    ULONG32 codeSize = 0x200;

    SetupMockCodeInfo(testFuncId, codeStart, codeSize);
    cache->AddFunction(testFuncId, /*isDynamic*/ false);
    // Concurrent IsManaged calls (simulating signal handler scenario)
    const int numCalls = 1000;
    std::atomic<int> successCount{0};

    std::vector<std::thread> threads;
    for (int t = 0; t < 4; t++) {
        threads.emplace_back([this, codeStart, &successCount, numCalls]() {
            for (int i = 0; i < numCalls; i++) {
                if (cache->IsManaged(codeStart + 0x50).value_or(false)) {
                    successCount++;
                }
            }
        });
    }

    for (auto& thread : threads) {
        thread.join();
    }

    // All calls should succeed (no deadlocks)
    EXPECT_EQ(numCalls * 4, successCount.load());
}

// Test: Boundary conditions
TEST_F(ManagedCodeCacheTest, GetFunctionInfo_BoundaryIPs_CorrectBehavior) {
    FunctionID testFuncId = 555;
    uintptr_t codeStart = 0x8000;
    ULONG32 codeSize = 0x100;

    SetupMockCodeInfo(testFuncId, codeStart, codeSize);
    cache->AddFunction(testFuncId, /*isDynamic*/ false);
    // Exact boundaries
    EXPECT_EQ(testFuncId, GetFuncIdOr0(codeStart));  // First byte (inclusive)
    EXPECT_EQ(testFuncId, GetFuncIdOr0(codeStart + codeSize - 1));  // Last byte (inclusive)

    // Just outside boundaries
    auto beforeStartIp = cache->GetFunctionInfo(codeStart - 1);
    EXPECT_TRUE(beforeStartIp.has_value());
    EXPECT_EQ(ManagedCodeCache::InvalidFunctionId, beforeStartIp->FunctionId);
    auto borderIp = cache->GetFunctionInfo(codeStart + codeSize);
    EXPECT_TRUE(borderIp.has_value());
    EXPECT_EQ(ManagedCodeCache::InvalidFunctionId, borderIp->FunctionId);
}

// Regression: GetCodeRanges used `startAddress + size - 1` without guarding
// size==0.  For startAddress==0 this gives endAddress==UINTPTR_MAX and the
// page-insertion loop `for (page=0; page<=UINTPTR_MAX/pageSize; ++page)` runs
// for billions of iterations, permanently hanging the (now synchronous) insert.
// For non-zero startAddress the loop silently skips (endPage < startPage) but
// the degenerate CodeRange still pollutes the sorted range vector.
TEST_F(ManagedCodeCacheTest, AddFunction_ZeroSizeRange_DoesNotPolluteCacheNonZeroBase) {
    FunctionID testFuncId = 777;
    uintptr_t codeStart = 0x9000;
    ULONG32 codeSize = 0;

    SetupMockCodeInfo(testFuncId, codeStart, codeSize);
    SetupMockCodeInfoV2(testFuncId, codeStart, codeSize);
    cache->AddFunction(testFuncId, /*isDynamic*/ false);
    // A zero-size range has no valid code; no IP should be reported as managed.
    auto codeStartIp = cache->IsManaged(codeStart);
    EXPECT_TRUE(codeStartIp.has_value());
    EXPECT_FALSE(codeStartIp.value())
        << "IP at startAddress of a size-0 range must not be managed";
    auto codeStartMinusOne = cache->IsManaged(codeStart - 1);
    EXPECT_TRUE(codeStartMinusOne.has_value());
    EXPECT_FALSE(codeStartMinusOne.value())
        << "IP just before startAddress must not be managed";
    auto codeStartPlusOneThousand = cache->IsManaged(codeStart + 0x1000);
    EXPECT_TRUE(codeStartPlusOneThousand.has_value());
    EXPECT_FALSE(codeStartPlusOneThousand.value())
        << "Unrelated IP above a size-0 range must not be managed";
}

// For startAddress==0 with size==0 the page loop would run from page 0 to
// ~UINTPTR_MAX/pageSize, hanging forever.  After the fix AddFunction (now
// synchronous) must return promptly and IsManaged must return false.
TEST_F(ManagedCodeCacheTest, AddFunction_ZeroSizeRangeAtAddressZero_DoesNotHang) {
    FunctionID testFuncId = 778;
    uintptr_t codeStart = 0;
    ULONG32 codeSize = 0;

    // With ICorProfilerInfo9, a 0 start address is skipped and falls back to GetCodeInfo2
    SetupMockCodeInfoV9(testFuncId, 0, {{codeStart, codeSize}});
    SetupMockCodeInfoV2(testFuncId, codeStart, codeSize);
    // If the synchronous insert is stuck this call blocks until the test times out.
    cache->AddFunction(testFuncId, /*isDynamic*/ false);

    auto codeStartPlusOneThousand = cache->IsManaged(0x1000);
    EXPECT_TRUE(codeStartPlusOneThousand.has_value());
    EXPECT_FALSE(codeStartPlusOneThousand.value())
        << "Unrelated IP above a size-0 range must not be managed";
}

// Test: Very large code range
TEST_F(ManagedCodeCacheTest, AddFunction_LargeCodeRange_WorksCorrectly) {
    FunctionID testFuncId = 888;
    uintptr_t codeStart = 0x100000;
    ULONG32 codeSize = 0x10000;  // 64KB

    SetupMockCodeInfo(testFuncId, codeStart, codeSize);
    cache->AddFunction(testFuncId, /*isDynamic*/ false);
    // Test various points in large range
    EXPECT_EQ(testFuncId, GetFuncIdOr0(codeStart));
    EXPECT_EQ(testFuncId, GetFuncIdOr0(codeStart + 0x8000));
    EXPECT_EQ(testFuncId, GetFuncIdOr0(codeStart + codeSize - 1));  // End
}

// Test: Null IP
TEST_F(ManagedCodeCacheTest, GetFunctionInfo_NullIP_ReturnsInvalidFunctionId) {
    auto nullIp = cache->GetFunctionInfo(0);
    EXPECT_TRUE(nullIp.has_value());
    EXPECT_EQ(ManagedCodeCache::InvalidFunctionId, nullIp->FunctionId);
}

// Test: Fallback to GetCodeInfo2 when constructed with ICorProfilerInfo4* only (e.g. .NET Framework)
TEST_F(ManagedCodeCacheTest, AddFunction_NoProfilerInfo9_FallsBackToGetCodeInfo2) {
    auto info4Cache = std::make_unique<ManagedCodeCache>(static_cast<ICorProfilerInfo4*>(mockProfiler.get()), metricsRegistry);
    info4Cache->Initialize();

    FunctionID testFuncId = 5151;
    uintptr_t codeStart = 0x50000;
    ULONG32 codeSize = 0x180;

    EXPECT_CALL(*mockProfiler, GetNativeCodeStartAddresses(_, _, _, _, _)).Times(0);
    EXPECT_CALL(*mockProfiler, GetCodeInfo4(_, _, _, _)).Times(0);
    EXPECT_CALL(*mockProfiler, GetCodeInfo2(testFuncId, _, _, _))
        .WillOnce([codeStart, codeSize](FunctionID, ULONG32, ULONG32* pcCodeInfos,
                                        COR_PRF_CODE_INFO codeInfos[]) {
            *pcCodeInfos = 1;
            codeInfos[0].startAddress = codeStart;
            codeInfos[0].size = codeSize;
            return S_OK;
        });

    info4Cache->AddFunction(testFuncId, /*rejitId*/ 0, /*isDynamic*/ false);

    auto info = info4Cache->GetFunctionInfo(codeStart + 0x40);
    ASSERT_TRUE(info.has_value());
    EXPECT_EQ(testFuncId, info->FunctionId);
    EXPECT_FALSE(info->IsDynamic);

    // ReJIT (rejitId != 0) without ICorProfilerInfo9 must not call GetCodeInfo2 (which only returns the initial version)
    EXPECT_CALL(*mockProfiler, GetCodeInfo2(_, _, _, _)).Times(0);
    info4Cache->AddFunction(testFuncId, /*rejitId*/ 1, /*isDynamic*/ false);
}

// Test: Fallback to GetCodeInfo2 when GetNativeCodeStartAddresses fails (rejitId == 0)
TEST_F(ManagedCodeCacheTest, AddFunction_GetNativeCodeStartAddressesFails_FallsBackToGetCodeInfo2) {
    FunctionID testFuncId = 5252;
    uintptr_t codeStart = 0x52000;
    ULONG32 codeSize = 0x100;

    EXPECT_CALL(*mockProfiler, GetNativeCodeStartAddresses(testFuncId, 0, _, _, _))
        .WillOnce(Return(E_FAIL));
    EXPECT_CALL(*mockProfiler, GetCodeInfo4(_, _, _, _)).Times(0);
    SetupMockCodeInfoV2(testFuncId, codeStart, codeSize);

    cache->AddFunction(testFuncId, /*rejitId*/ 0, /*isDynamic*/ false);

    EXPECT_EQ(testFuncId, GetFuncIdOr0(codeStart + 0x20));
}

// Test: Fallback to GetCodeInfo2 when every GetCodeInfo4 fails (rejitId == 0)
TEST_F(ManagedCodeCacheTest, AddFunction_AllGetCodeInfo4Fail_FallsBackToGetCodeInfo2) {
    FunctionID testFuncId = 5353;
    uintptr_t codeStart = 0x53000;
    ULONG32 codeSize = 0x120;

    EXPECT_CALL(*mockProfiler, GetNativeCodeStartAddresses(testFuncId, 0, _, _, _))
        .WillOnce([codeStart](FunctionID, ReJITID, ULONG32, ULONG32* pcCodeStarts, UINT_PTR codeStarts[]) {
            *pcCodeStarts = 1;
            codeStarts[0] = codeStart;
            return S_OK;
        });
    EXPECT_CALL(*mockProfiler, GetCodeInfo4(codeStart, _, _, _))
        .WillOnce(Return(E_FAIL));
    SetupMockCodeInfoV2(testFuncId, codeStart, codeSize);

    cache->AddFunction(testFuncId, /*rejitId*/ 0, /*isDynamic*/ false);

    EXPECT_EQ(testFuncId, GetFuncIdOr0(codeStart + 0x20));
}

// Test: ReJIT does NOT fall back to GetCodeInfo2 when GetNativeCodeStartAddresses fails
TEST_F(ManagedCodeCacheTest, AddFunction_ReJIT_GetNativeCodeStartAddressesFails_DoesNotFallbackToGetCodeInfo2) {
    FunctionID testFuncId = 5454;
    ReJITID rejitId = 0x99;

    EXPECT_CALL(*mockProfiler, GetNativeCodeStartAddresses(testFuncId, rejitId, _, _, _))
        .WillOnce(Return(E_FAIL));
    EXPECT_CALL(*mockProfiler, GetCodeInfo2(_, _, _, _)).Times(0);

    cache->AddFunction(testFuncId, rejitId, /*isDynamic*/ false);
}

// Test: GetCodeInfo2 failure handling when both V9 and V2 fail
TEST_F(ManagedCodeCacheTest, AddFunction_GetCodeInfo2Fails_HandledGracefully) {
    FunctionID testFuncId = 999;

    EXPECT_CALL(*mockProfiler, GetNativeCodeStartAddresses(testFuncId, 0, _, _, _))
        .WillOnce(Return(E_FAIL));
    EXPECT_CALL(*mockProfiler, GetCodeInfo2(testFuncId, _, _, _))
        .WillOnce(Return(E_FAIL));

    cache->AddFunction(testFuncId, /*isDynamic*/ false);
    // Should not crash
    auto nullIp = cache->GetFunctionInfo(0x1000);
    EXPECT_TRUE(nullIp.has_value());
    EXPECT_EQ(ManagedCodeCache::InvalidFunctionId, nullIp->FunctionId);
}

// Test: each failed ICorProfilerInfo code info call is counted
TEST_F(ManagedCodeCacheTest, AddFunction_GetNativeCodeStartAddressesFails_CountedAndFallsBackToGetCodeInfo2) {
    FunctionID testFuncId = 1001;
    EXPECT_CALL(*mockProfiler, GetNativeCodeStartAddresses(testFuncId, 0, _, _, _))
        .WillOnce(Return(E_FAIL));
    SetupMockCodeInfoV2(testFuncId, 0x1000, 0x200);

    cache->AddFunction(testFuncId, /*rejitId*/ 0, /*isDynamic*/ false);

    EXPECT_EQ(testFuncId, GetFuncIdOr0(0x1050));
    EXPECT_EQ(1u, GetCodeInfoFailureCount());
}

TEST_F(ManagedCodeCacheTest, AddFunction_GetCodeInfo4Fails_CountedAndFallsBackToGetCodeInfo2) {
    FunctionID testFuncId = 1002;
    EXPECT_CALL(*mockProfiler, GetNativeCodeStartAddresses(testFuncId, 0, _, _, _))
        .WillOnce([](FunctionID, ReJITID, ULONG32, ULONG32* pcCodeStarts, UINT_PTR codeStarts[]) {
            *pcCodeStarts = 1;
            codeStarts[0] = 0x1000;
            return S_OK;
        });
    EXPECT_CALL(*mockProfiler, GetCodeInfo4(0x1000, _, _, _))
        .WillOnce(Return(E_FAIL));
    SetupMockCodeInfoV2(testFuncId, 0x1000, 0x200);

    cache->AddFunction(testFuncId, /*rejitId*/ 0, /*isDynamic*/ false);

    EXPECT_EQ(testFuncId, GetFuncIdOr0(0x1050));
    EXPECT_EQ(1u, GetCodeInfoFailureCount());
}

TEST_F(ManagedCodeCacheTest, AddFunction_GetCodeInfo4FailsForOneVersion_CountedAndOtherVersionsCached) {
    FunctionID testFuncId = 1003;
    EXPECT_CALL(*mockProfiler, GetNativeCodeStartAddresses(testFuncId, 0, _, _, _))
        .WillOnce([](FunctionID, ReJITID, ULONG32, ULONG32* pcCodeStarts, UINT_PTR codeStarts[]) {
            *pcCodeStarts = 2;
            codeStarts[0] = 0x1000;
            codeStarts[1] = 0x2000;
            return S_OK;
        });
    EXPECT_CALL(*mockProfiler, GetCodeInfo4(0x1000, _, _, _))
        .WillOnce(Return(E_FAIL));
    EXPECT_CALL(*mockProfiler, GetCodeInfo4(0x2000, _, _, _))
        .WillOnce([](UINT_PTR, ULONG32, ULONG32* pcCodeInfos, COR_PRF_CODE_INFO codeInfos[]) {
            *pcCodeInfos = 1;
            codeInfos[0].startAddress = 0x2000;
            codeInfos[0].size = 0x100;
            return S_OK;
        });
    // The other version is cached: no fallback
    EXPECT_CALL(*mockProfiler, GetCodeInfo2(_, _, _, _)).Times(0);

    cache->AddFunction(testFuncId, /*rejitId*/ 0, /*isDynamic*/ false);

    EXPECT_EQ(testFuncId, GetFuncIdOr0(0x2050));
    EXPECT_NE(testFuncId, GetFuncIdOr0(0x1050));
    EXPECT_EQ(1u, GetCodeInfoFailureCount());
}

TEST_F(ManagedCodeCacheTest, AddFunction_GetCodeInfo2Fails_Counted) {
    FunctionID testFuncId = 1004;
    EXPECT_CALL(*mockProfiler, GetCodeInfo2(testFuncId, _, _, _))
        .WillOnce(Return(E_FAIL));

    cache->AddFunction(testFuncId, /*rejitId*/ 0, /*isDynamic*/ true);

    EXPECT_EQ(1u, GetCodeInfoFailureCount());
}

TEST_F(ManagedCodeCacheTest, AddFunction_NoFailure_NotCounted) {
    FunctionID testFuncId = 1005;
    SetupMockCodeInfo(testFuncId, 0x1000, 0x200);

    cache->AddFunction(testFuncId, /*rejitId*/ 0, /*isDynamic*/ false);

    EXPECT_EQ(0u, GetCodeInfoFailureCount());
}

TEST_F(ManagedCodeCacheTest, AddFunction_GetNativeCodeStartAddressesEmpty_RejitZeroFallsBackWithoutFailureMetric) {
    FunctionID testFuncId = 1006;
    EXPECT_CALL(*mockProfiler, GetNativeCodeStartAddresses(testFuncId, 0, _, _, _))
        .WillOnce([](FunctionID, ReJITID, ULONG32, ULONG32* pcCodeStarts, UINT_PTR[]) {
            *pcCodeStarts = 0;
            return S_OK;
        });
    EXPECT_CALL(*mockProfiler, GetCodeInfo4(_, _, _, _)).Times(0);
    SetupMockCodeInfoV2(testFuncId, 0x1000, 0x200);

    cache->AddFunction(testFuncId, /*rejitId*/ 0, /*isDynamic*/ false);

    EXPECT_EQ(testFuncId, GetFuncIdOr0(0x1050));
    EXPECT_EQ(0u, GetCodeInfoFailureCount());
}

TEST_F(ManagedCodeCacheTest, AddFunction_GetNativeCodeStartAddressesEmpty_NonZeroRejitSkipsGetCodeInfo2WithoutFailureMetric) {
    FunctionID testFuncId = 1007;
    ReJITID rejitId = 3;
    EXPECT_CALL(*mockProfiler, GetNativeCodeStartAddresses(testFuncId, rejitId, _, _, _))
        .WillOnce([](FunctionID, ReJITID, ULONG32, ULONG32* pcCodeStarts, UINT_PTR[]) {
            *pcCodeStarts = 0;
            return S_OK;
        });
    EXPECT_CALL(*mockProfiler, GetCodeInfo4(_, _, _, _)).Times(0);
    EXPECT_CALL(*mockProfiler, GetCodeInfo2(_, _, _, _)).Times(0);

    cache->AddFunction(testFuncId, rejitId, /*isDynamic*/ false);

    EXPECT_EQ(0u, GetCodeInfoFailureCount());
}

// Test: Dynamic methods (isDynamic == true) use GetCodeInfo2 and never call Info9 APIs
TEST_F(ManagedCodeCacheTest, AddFunction_DynamicMethod_UsesGetCodeInfo2AndPropagatesIsDynamic) {
    FunctionID testFuncId = 424242;
    uintptr_t codeStart = 0xE000;
    ULONG32 codeSize = 0x100;

    EXPECT_CALL(*mockProfiler, GetNativeCodeStartAddresses(_, _, _, _, _)).Times(0);
    EXPECT_CALL(*mockProfiler, GetCodeInfo4(_, _, _, _)).Times(0);
    SetupMockCodeInfoV2(testFuncId, codeStart, codeSize);

    cache->AddFunction(testFuncId, /*rejitId*/ 0, /*isDynamic*/ true);

    auto info = cache->GetFunctionInfo(codeStart + 0x50);
    ASSERT_TRUE(info.has_value());
    EXPECT_EQ(testFuncId, info->FunctionId);
    EXPECT_TRUE(info->IsDynamic)
        << "isDynamic passed to AddFunction must be carried through to GetFunctionInfo";
}

// Test: the regular (non-dynamic) registration path reports IsDynamic == false.
TEST_F(ManagedCodeCacheTest, AddFunction_RegularMethod_IsDynamicFalse) {
    FunctionID testFuncId = 434343;
    uintptr_t codeStart = 0xF000;
    ULONG32 codeSize = 0x100;

    SetupMockCodeInfo(testFuncId, codeStart, codeSize);
    cache->AddFunction(testFuncId, /*isDynamic*/ false);

    auto info = cache->GetFunctionInfo(codeStart + 0x50);
    ASSERT_TRUE(info.has_value());
    EXPECT_EQ(testFuncId, info->FunctionId);
    EXPECT_FALSE(info->IsDynamic);
}

// Test: when a module unloads, its JIT ranges stay in the cache, marked as unloaded (the runtime frees
// their FunctionID). IsManaged still reports them: the unwinder needs them. A range stored in two pages
// is marked in both, and the ranges of other modules are not marked.
TEST_F(ManagedCodeCacheTest, RemoveModule_MarksJitRangesOfTheModuleAsUnloaded) {
    const ModuleID unloadedModule = 0x1000;
    const ModuleID otherModule = 0x2000;
    const FunctionID unloadedFuncId = 0x51;
    const FunctionID otherFuncId = 0x52;
    const ULONG32 codeSize = 0x200;
    // [0x5FF00, 0x600FF] is on pages 5 and 6, [0x60200, 0x603FF] on page 6
    const uintptr_t unloadedCodeStart = 0x5FF00;
    const uintptr_t otherCodeStart = 0x60200;

    SetupMockModule(unloadedFuncId, unloadedModule);
    SetupMockModule(otherFuncId, otherModule);
    SetupMockCodeInfo(unloadedFuncId, unloadedCodeStart, codeSize);
    SetupMockCodeInfo(otherFuncId, otherCodeStart, codeSize);
    cache->AddFunction(unloadedFuncId, /*isDynamic*/ false);
    cache->AddFunction(otherFuncId, /*isDynamic*/ false);

    cache->RemoveModule(unloadedModule);

    for (const uintptr_t ip : {unloadedCodeStart, unloadedCodeStart + codeSize - 1}) {
        auto info = cache->GetFunctionInfo(ip);
        ASSERT_TRUE(info.has_value());
        EXPECT_TRUE(info->IsUnloaded);
        EXPECT_TRUE(cache->IsManaged(ip).value_or(false));
    }

    auto other = cache->GetFunctionInfo(otherCodeStart + 0x10);
    ASSERT_TRUE(other.has_value());
    EXPECT_EQ(otherFuncId, other->FunctionId);
    EXPECT_FALSE(other->IsUnloaded);
}

// Test: the runtime reuses the memory of an unloaded module. New code at the address of an unloaded
// range, even with the same FunctionID and ModuleID, replaces that range and is not unloaded.
TEST_F(ManagedCodeCacheTest, AddFunction_AddressReusedAfterModuleUnload_NewCodeIsNotUnloaded) {
    const ModuleID moduleId = 0x1000;
    const FunctionID funcId = 0x61;
    const uintptr_t codeStart = 0x70000;
    const ULONG32 codeSize = 0x100;

    SetupMockModule(funcId, moduleId);
    SetupMockCodeInfo(funcId, codeStart, codeSize);
    cache->AddFunction(funcId, /*isDynamic*/ false);
    cache->RemoveModule(moduleId);

    auto unloaded = cache->GetFunctionInfo(codeStart);
    ASSERT_TRUE(unloaded.has_value());
    ASSERT_TRUE(unloaded->IsUnloaded);

    RegisterModule(moduleId);
    SetupMockCodeInfo(funcId, codeStart, codeSize);
    cache->AddFunction(funcId, /*isDynamic*/ false);

    auto info = cache->GetFunctionInfo(codeStart);
    ASSERT_TRUE(info.has_value());
    EXPECT_EQ(funcId, info->FunctionId);
    EXPECT_FALSE(info->IsUnloaded);
}

TEST_F(ManagedCodeCacheTest, ReaderCanHoldFrameAcrossUnloadAndReuse) {
    SetupMockModule(1, 2);
    SetupMockCodeInfo(1, 0x10000, 64);
    cache->AddFunction(1, false);
    FrameStore store(mockProfiler.get(), nullptr, nullptr, cache.get());
    std::promise<void> acquired, resume;
    std::weak_ptr<const ManagedFrameText> owner;
    std::thread reader([&] {
        auto [resolved, frame] = store.GetFrame(0x10001);
        owner = frame.Owner;
        acquired.set_value();
        resume.get_future().wait();
        EXPECT_TRUE(resolved);
        EXPECT_EQ(frame.ModuleName, "Unknown-Assembly");
        EXPECT_NE(frame.Frame.find("Unknown-Method"), std::string_view::npos);
    });
    acquired.get_future().wait();
    cache->RemoveModule(2);
    RegisterModule(2);
    SetupMockCodeInfo(1, 0x10000, 64);
    cache->AddFunction(1, false);
    EXPECT_FALSE(owner.expired());
    EXPECT_NE(owner.lock(), store.GetFrame(0x10001).second.Owner);
    resume.set_value();
    reader.join();
    EXPECT_TRUE(owner.expired());
}

TEST_F(ManagedCodeCacheTest, InFlightGenericFramePinsOldNameWhileDebugLookupRunsOutsideCacheLocks) {
    struct DebugStore : IDebugInfoStore {
        MOCK_METHOD(SymbolDebugInfo, Get, (ModuleID, mdMethodDef), (override));
        size_t GetMemorySize() const override { return 0; }
        void LogMemoryBreakdown() const override {}
    };
    StrictMock<DebugStore> debug;
    FrameStore store(mockProfiler.get(), nullptr, &debug, cache.get());
    RegisterModule(10, 0); // Permanent definition, collectible method argument.
    RegisterModule(20);
    EXPECT_CALL(*mockProfiler, GetFunctionInfo2(1, _, _, _, _, _, _, _))
        .WillRepeatedly([](FunctionID, COR_PRF_FRAME_INFO, ClassID* type, ModuleID* module, mdToken* token,
                           ULONG32 n, ULONG32* count, ClassID* args) {
            if (type) *type = 0;
            if (module) *module = 10;
            if (token) *token = 0x06000001;
            *count = 1;
            if (n) args[0] = 3;
            return S_OK;
        });
    EXPECT_CALL(*mockProfiler, GetClassIDInfo2(3, _, _, _, _, _, _))
        .WillRepeatedly(DoAll(SetArgPointee<1>(20), SetArgPointee<5>(0), Return(S_OK)));
    SetupMockCodeInfo(1, 0x10000, 64);
    cache->AddFunction(1, false);
    cache->SetFrameNameForTest(0x10000, "|fn:OldGeneric");

    std::promise<void> entered, resume;
    EXPECT_CALL(debug, Get(10, 0x06000001)).WillOnce([&](auto...) {
        entered.set_value();
        resume.get_future().wait();
        return SymbolDebugInfo{"Host.cs", 42};
    });
    auto reader = std::async(std::launch::async, [&] { return store.GetFrame(0x10001); });
    auto status = entered.get_future().wait_for(std::chrono::seconds(5));
    if (status != std::future_status::ready) {
        resume.set_value();
        FAIL() << "The stable definition was not used for deferred PDB lookup";
    }
    cache->RemoveModule(20);
    EXPECT_TRUE(cache->GetFunctionInfo(0x10001)->IsUnloaded);
    // Same IP and FunctionID, different collectible definition. No PDB call.
    SetupMockModule(1, 20);
    SetupMockCodeInfo(1, 0x10000, 64);
    cache->AddFunction(1, false);
    cache->SetFrameNameForTest(0x10000, "|fn:NewBody");
    resume.set_value();
    auto [resolved, old] = reader.get();
    EXPECT_TRUE(resolved);
    EXPECT_EQ(old.Frame, "|fn:OldGeneric");
    EXPECT_EQ(old.Filename, "Host.cs");
    EXPECT_EQ(old.StartLine, 42u);
    auto current = store.GetFrame(0x10001).second;
    EXPECT_EQ(current.Frame, "|fn:NewBody");
    EXPECT_TRUE(current.Filename.empty());
}

TEST_F(ManagedCodeCacheTest, ReusedIdsAtDifferentAddressDoNotReviveQueuedOldAddress) {
    SetupMockModule(1, 2);
    SetupMockCodeInfo(1, 0x10000, 64);
    cache->AddFunction(1, false);
    const uintptr_t queuedIp = 0x10001;
    cache->RemoveModule(2);
    RegisterModule(2);
    SetupMockCodeInfo(1, 0x20000, 64);
    cache->AddFunction(1, false);
    EXPECT_CALL(*mockProfiler, GetFunctionInfo2(_, _, _, _, _, _, _, _)).Times(0);
    FrameStore store(mockProfiler.get(), nullptr, nullptr, cache.get());
    EXPECT_NE(store.GetFrame(queuedIp).second.Frame.find("|fn:UnloadedFrame "), std::string_view::npos);
    EXPECT_TRUE(store.GetFrame(0x20001).second.Owner);
    EXPECT_TRUE(cache->IsManaged(queuedIp).value_or(false));
}

TEST_F(ManagedCodeCacheTest, FailedJitMetadataIsNeverRetriedOnSampleThread) {
    SetupMockCodeInfo(1, 0x10000, 64);
    EXPECT_CALL(*mockProfiler, GetFunctionInfo2(1, _, _, _, _, _, _, _)).WillOnce(Return(E_FAIL));
    cache->AddFunction(1, false);
    FrameStore store(mockProfiler.get(), nullptr, nullptr, cache.get());
    EXPECT_TRUE(cache->IsManaged(0x10001).value_or(false));
    auto [resolved, frame] = store.GetFrame(0x10001);
    EXPECT_TRUE(resolved);
    EXPECT_EQ(frame.Frame, "|lm:Unknown-Assembly |ns: |ct:Unknown-Type |cg: |fn:NotResolvedFrame |fg: |sg:(?)");
    EXPECT_FALSE(cache->GetFunctionInfo(0x10001)->IsUnloaded);
}

TEST_F(ManagedCodeCacheTest, PlainNonCollectibleMethodStaysLazy) {
    RegisterModule(10, 0);
    SetupMockCodeInfo(1, 0x10000, 64);
    EXPECT_CALL(*mockProfiler, GetFunctionInfo2(1, _, _, _, _, _, _, _))
        .WillOnce(DoAll(SetArgPointee<2>(1), SetArgPointee<3>(10), SetArgPointee<6>(0), Return(S_OK)));
    EXPECT_CALL(*mockProfiler, GetClassIDInfo2(1, _, _, _, _, _, _))
        .WillOnce(DoAll(SetArgPointee<1>(10), SetArgPointee<5>(0), Return(S_OK)));
    cache->AddFunction(1, false);
    auto info = cache->GetFunctionInfo(0x10001);
    ASSERT_TRUE(info);
    EXPECT_FALSE(info->Snapshot);
    EXPECT_FALSE(info->IsUnloaded);
    EXPECT_EQ(1u, info->FunctionId);
}

TEST_F(ManagedCodeCacheTest, SharedGenericWithoutClassIdSurvivesUnrelatedUnloadWithoutClrLookup) {
    RegisterModule(10, 0);
    SetupMockCodeInfo(1, 0x10000, 64);
    EXPECT_CALL(*mockProfiler, GetFunctionInfo2(1, _, _, _, _, _, _, _))
        .WillRepeatedly(DoAll(SetArgPointee<2>(0), SetArgPointee<3>(10), SetArgPointee<6>(0), Return(S_OK)));
    cache->AddFunction(1, false);
    auto text = cache->GetFunctionInfo(0x10001)->Snapshot;
    ASSERT_TRUE(text);
    EXPECT_CALL(*mockProfiler, GetFunctionInfo2(_, _, _, _, _, _, _, _)).Times(0);
    cache->RemoveModule(99);
    FrameStore store(mockProfiler.get(), nullptr, nullptr, cache.get());
    EXPECT_EQ(store.GetFrame(0x10001).second.Owner, text);
    cache->RemoveModule(10);
    EXPECT_TRUE(cache->GetFunctionInfo(0x10001)->IsUnloaded);
}

TEST_F(ManagedCodeCacheTest, DeepRepeatedArgumentsVisitEachTypeOnceAndRevokeTheLeaf) {
    RegisterModule(10, 0);
    RegisterModule(20);
    SetupMockCodeInfo(1, 0x10000, 64);
    EXPECT_CALL(*mockProfiler, GetFunctionInfo2(1, _, _, _, _, _, _, _))
        .WillRepeatedly(DoAll(SetArgPointee<2>(1), SetArgPointee<3>(10), SetArgPointee<6>(0), Return(S_OK)));
    // 40 levels of Pair<T,T>. The repeated argument is the same ClassID.
    EXPECT_CALL(*mockProfiler, GetClassIDInfo2(_, _, _, _, _, _, _))
        .Times(82) // root classification + 40 count/fill pairs + the leaf
        .WillRepeatedly([](ClassID id, ModuleID* module, mdTypeDef*, ClassID*, ULONG32 n, ULONG32* count, ClassID* args) {
            *module = id == 41 ? 20 : 10;
            *count = id == 41 ? 0 : 2;
            if (n) args[0] = args[1] = id + 1;
            return S_OK;
        });
    cache->AddFunction(1, false);
    ASSERT_TRUE(cache->GetFunctionInfo(0x10001)->Snapshot);
    cache->RemoveModule(20);
    EXPECT_TRUE(cache->GetFunctionInfo(0x10001)->IsUnloaded);
}

TEST_F(ManagedCodeCacheTest, FailedArgumentEnumerationDoesNotGuessAnOwnerOrDeferTheId) {
    SetupMockModule(1, 10, 0);
    SetupMockCodeInfo(1, 0x10000, 64);
    EXPECT_CALL(*mockProfiler, GetClassIDInfo2(1, _, _, _, _, _, _))
        .WillRepeatedly([](ClassID, ModuleID* module, mdTypeDef*, ClassID*, ULONG32 n, ULONG32* count, ClassID*) {
            *module = 10;
            *count = 1;
            return n == 0 ? S_OK : E_FAIL;
        });
    cache->AddFunction(1, false);
    auto text = cache->GetFunctionInfo(0x10001)->Snapshot;
    ASSERT_TRUE(text);
    EXPECT_CALL(*mockProfiler, GetFunctionInfo2(_, _, _, _, _, _, _, _)).Times(0);
    cache->RemoveModule(20);
    FrameStore store(mockProfiler.get(), nullptr, nullptr, cache.get());
    EXPECT_EQ(store.GetFrame(0x10001).second.Owner, text);
    cache->RemoveModule(10);
    EXPECT_TRUE(cache->GetFunctionInfo(0x10001)->IsUnloaded);
}

TEST_F(ManagedCodeCacheTest, CollectibleClassAndMethodArgumentsInvalidateForeignDefinitionsOnly) {
    constexpr ModuleID core = 10, host = 20, collectible = 30;
    SetupMockModule(1, core, 0); // List<S>.AddWithResize, where only S is collectible
    SetupMockModule(2, host, 0); // Host.Generic<S>
    RegisterModule(collectible);
    EXPECT_CALL(*mockProfiler, GetClassIDInfo2(1, _, _, _, _, _, _))
        .WillRepeatedly([](ClassID, ModuleID* module, mdTypeDef*, ClassID*, ULONG32 n, ULONG32* count, ClassID* args) {
            if (module) *module = 10;
            *count = 1;
            if (n) args[0] = 3;
            return S_OK;
        });
    EXPECT_CALL(*mockProfiler, GetFunctionInfo2(2, _, _, _, _, _, _, _))
        .Times(2) // Count then fill; formatting reuses the arguments found for ownership.
        .WillRepeatedly([](FunctionID, COR_PRF_FRAME_INFO, ClassID* type, ModuleID* module, mdToken*, ULONG32 n, ULONG32* count, ClassID* args) {
            if (type) *type = 2;
            if (module) *module = 20;
            *count = 1;
            if (n) args[0] = 3;
            return S_OK;
        });
    EXPECT_CALL(*mockProfiler, GetClassIDInfo2(3, _, _, _, _, _, _))
        .WillRepeatedly(DoAll(SetArgPointee<1>(collectible), SetArgPointee<5>(0), Return(S_OK)));
    SetupMockCodeInfoV9(1, 0, {{0x1fff0, 128}, {0x30000, 64}});
    SetupMockCodeInfo(2, 0x40000, 64);
    cache->AddFunction(1, false);
    cache->AddFunction(2, false);
    cache->RemoveModule(99);
    ASSERT_TRUE(cache->GetFunctionInfo(0x20000)->Snapshot);
    ASSERT_TRUE(cache->GetFunctionInfo(0x40000)->Snapshot);
    EXPECT_FALSE(cache->GetFunctionInfo(0x20000)->IsUnloaded);
    EXPECT_FALSE(cache->GetFunctionInfo(0x40000)->IsUnloaded);
    cache->RemoveModule(collectible);

    // Neither definition unloaded. A queued sample reaches a cold FrameStore
    // only after the argument's module (and the instantiated code) went away.
    EXPECT_CALL(*mockProfiler, GetFunctionFromIP(_, _)).Times(0);
    EXPECT_CALL(*mockProfiler, GetFunctionInfo2(_, _, _, _, _, _, _, _)).Times(0);
    EXPECT_CALL(*mockProfiler, GetClassIDInfo2(_, _, _, _, _, _, _)).Times(0);
    FrameStore store(mockProfiler.get(), nullptr, nullptr, cache.get());
    for (auto ip : {0x1fff0, 0x20000, 0x30000, 0x40000}) {
        EXPECT_TRUE(cache->GetFunctionInfo(ip)->IsUnloaded);
        EXPECT_TRUE(cache->IsManaged(ip).value_or(false));
        auto [keep, frame] = store.GetFrame(ip);
        EXPECT_TRUE(keep);
        EXPECT_EQ(frame.ModuleName, "UnloadedModule");
        EXPECT_EQ(frame.Frame, "|lm:Unknown-Assembly |ns: |ct:Unknown-Type |cg: |fn:UnloadedFrame |fg: |sg:(?)");
        EXPECT_FALSE(frame.Owner);
    }
}

TEST_F(ManagedCodeCacheTest, UnloadDoesNotWaitForMetadataAndDelayedPublisherCannotReplaceNewOccupant) {
    RegisterModule(1);
    SetupMockCodeInfo(1, 0x30000, 64);
    std::promise<void> entered, resume;
    EXPECT_CALL(*mockProfiler, GetFunctionInfo2(1, _, _, _, _, _, _, _))
        .WillOnce([&](auto...) {
            entered.set_value();
            resume.get_future().wait();
            return E_FAIL;
        });
    std::thread writer([&] { cache->AddFunction(1, false); });
    entered.get_future().wait();
    cache->RemoveModule(1);
    SetupMockModule(2, 1);
    SetupMockCodeInfo(2, 0x30000, 64);
    cache->AddFunction(2, false);
    resume.set_value();
    writer.join();
    EXPECT_EQ(cache->GetFunctionInfo(0x30000)->FunctionId, 2u);
}

TEST_F(ManagedCodeCacheTest, StalledMetadataCannotReplaceRecycledLazyOrDynamicCode) {
    for (bool success : {true, false}) {
        for (bool dynamic : {true, false}) {
            const uintptr_t ip = 0x4fff0 + (success ? 0x20000 : 0) + (dynamic ? 0x40000 : 0);
            RegisterModule(1);
            SetupMockCodeInfo(1, ip, 128);
            std::promise<void> entered, resume;
            EXPECT_CALL(*mockProfiler, GetClassIDInfo2(1, _, _, _, _, _, _)).Times(0);
            EXPECT_CALL(*mockProfiler, GetFunctionInfo2(1, _, _, _, _, _, _, _))
                .WillOnce([&](FunctionID, COR_PRF_FRAME_INFO, ClassID* type, ModuleID* module, mdToken*, ULONG32, ULONG32* count, ClassID*) {
                    *module = 1;
                    *type = 1;
                    *count = 0;
                    entered.set_value();
                    resume.get_future().wait();
                    return success ? S_OK : E_FAIL;
                });
            std::thread writer([&] { cache->AddFunction(1, false); });
            entered.get_future().wait();
            cache->RemoveModule(1);
            // Recycle the module ID, with a new occupant on the second page.
            if (dynamic) {
                RegisterModule(1, 0);
                SetupMockCodeInfoV2(2, ip + 32, 64);
            } else {
                SetupMockModule(2, 1, 0);
                SetupMockCodeInfo(2, ip + 32, 64);
            }
            cache->AddFunction(2, dynamic);
            resume.set_value();
            writer.join();
            auto current = cache->GetFunctionInfo(ip + 32);
            ASSERT_TRUE(current);
            EXPECT_EQ(current->FunctionId, 2u);
            EXPECT_EQ(current->IsDynamic, dynamic);
            EXPECT_FALSE(current->Snapshot);
            EXPECT_FALSE(current->IsUnavailable);
            cache->RemoveModule(1);
        }
    }
}

// Test: the R2R fallback path (GetFunctionFromIP_Original) uses GetCodeInfo2 (never Info9)
// and always returns IsDynamic = false because precompiled code is never dynamic.
TEST_F(ManagedCodeCacheTest, GetFunctionInfo_R2RFallbackSucceeds_UsesGetCodeInfo2OnlyAndIsDynamicFalse) {
    uintptr_t r2rCodeStart = 0xB1000000;
    uintptr_t r2rCodeEnd   = 0xB100FFFF;
    uintptr_t ipInR2R      = r2rCodeStart + 0x500;
    FunctionID r2rFuncId = 0xABCD;

    std::vector<ModuleCodeRange> moduleRanges;
    moduleRanges.emplace_back(r2rCodeStart, r2rCodeEnd);
    cache->AddModuleRangesToCache(std::move(moduleRanges));

    EXPECT_CALL(*mockProfiler, GetNativeCodeStartAddresses(_, _, _, _, _)).Times(0);
    EXPECT_CALL(*mockProfiler, GetCodeInfo4(_, _, _, _)).Times(0);
    EXPECT_CALL(*mockProfiler, GetFunctionFromIP(reinterpret_cast<LPCBYTE>(ipInR2R), _))
        .WillOnce([r2rFuncId](LPCBYTE, FunctionID* pFunctionId) -> HRESULT {
            *pFunctionId = r2rFuncId;
            return S_OK;
        });
    // On success, the range is synchronously added to the cache via GetCodeInfo2 only
    SetupMockCodeInfoV2(r2rFuncId, r2rCodeStart, static_cast<ULONG32>(r2rCodeEnd - r2rCodeStart + 1));

    auto info = cache->GetFunctionInfo(ipInR2R);
    ASSERT_TRUE(info.has_value());
    EXPECT_EQ(r2rFuncId, info->FunctionId);
    EXPECT_FALSE(info->IsDynamic);
}

// Test: on .NET 5-10, precompiled R2R P/Invoke stubs resolve via GetFunctionFromIP but fail
// GetCodeInfo2 with CORPROF_E_FUNCTION_NOT_COMPILED. GetFunctionInfo caches [ip, ip] so
// subsequent samples at the same IP hit the cache without calling into the CLR again.
TEST_F(ManagedCodeCacheTest, GetFunctionInfo_R2RPInvokeNotCompiled_CachesPointRangeAndAvoidsRepeatClrCalls) {
    uintptr_t r2rCodeStart = 0xB2000000;
    uintptr_t r2rCodeEnd   = 0xB200FFFF;
    uintptr_t sampledIp    = r2rCodeStart + 0x55C;
    uintptr_t otherStubIp  = r2rCodeStart + 0x560;
    FunctionID pinvokeFuncId = 0xBEEF;

    cache->AddModuleRangesToCache({ModuleCodeRange{r2rCodeStart, r2rCodeEnd}});

    EXPECT_CALL(*mockProfiler, GetNativeCodeStartAddresses(_, _, _, _, _)).Times(0);
    EXPECT_CALL(*mockProfiler, GetCodeInfo4(_, _, _, _)).Times(0);
    EXPECT_CALL(*mockProfiler, GetFunctionFromIP(reinterpret_cast<LPCBYTE>(sampledIp), _))
        .Times(1)
        .WillOnce([pinvokeFuncId](LPCBYTE, FunctionID* pFunctionId) -> HRESULT {
            *pFunctionId = pinvokeFuncId;
            return S_OK;
        });
    EXPECT_CALL(*mockProfiler, GetCodeInfo2(pinvokeFuncId, _, _, _))
        .Times(1)
        .WillOnce(Return(CORPROF_E_FUNCTION_NOT_COMPILED));

    // First lookup resolves via GetFunctionFromIP and caches [sampledIp, sampledIp]
    auto first = cache->GetFunctionInfo(sampledIp);
    ASSERT_TRUE(first.has_value());
    EXPECT_EQ(pinvokeFuncId, first->FunctionId);
    EXPECT_FALSE(first->IsDynamic);
    EXPECT_EQ(1u, cache->GetPageRangeCountForTest(sampledIp));
    EXPECT_EQ(1u, GetCodeInfoFailureCount());

    // Repeated lookup at the same IP hits the cache (no extra GetFunctionFromIP / GetCodeInfo2 calls)
    auto second = cache->GetFunctionInfo(sampledIp);
    ASSERT_TRUE(second.has_value());
    EXPECT_EQ(pinvokeFuncId, second->FunctionId);
    EXPECT_FALSE(second->IsDynamic);
    EXPECT_EQ(0u, GetCodeInfoFailureCount());

    // Another offset in the same stub is not covered by [sampledIp, sampledIp] and caches its own point range
    EXPECT_CALL(*mockProfiler, GetFunctionFromIP(reinterpret_cast<LPCBYTE>(otherStubIp), _))
        .Times(1)
        .WillOnce([pinvokeFuncId](LPCBYTE, FunctionID* pFunctionId) -> HRESULT {
            *pFunctionId = pinvokeFuncId;
            return S_OK;
        });
    EXPECT_CALL(*mockProfiler, GetCodeInfo2(pinvokeFuncId, _, _, _))
        .Times(1)
        .WillOnce(Return(CORPROF_E_FUNCTION_NOT_COMPILED));

    auto other = cache->GetFunctionInfo(otherStubIp);
    ASSERT_TRUE(other.has_value());
    EXPECT_EQ(pinvokeFuncId, other->FunctionId);
    EXPECT_EQ(2u, cache->GetPageRangeCountForTest(sampledIp));
}

// Test: Buffer growth when GetNativeCodeStartAddresses returns ERROR_INSUFFICIENT_BUFFER
TEST_F(ManagedCodeCacheTest, AddFunction_InsufficientBuffer_RetriesWithHeapBuffer) {
    FunctionID testFuncId = 6060;
    constexpr ULONG32 totalVersions = 20; // Exceeds 16-entry stack buffer
    std::vector<std::pair<uintptr_t, ULONG32>> versions;
    versions.reserve(totalVersions);
    for (ULONG32 i = 0; i < totalVersions; ++i) {
        versions.emplace_back(0x60000 + (i * 0x200), 0x100);
    }

    {
        InSequence seq;
        EXPECT_CALL(*mockProfiler, GetNativeCodeStartAddresses(testFuncId, 0, Lt(totalVersions), _, _))
            .WillOnce([totalVersions](FunctionID, ReJITID, ULONG32, ULONG32* pcCodeStarts, UINT_PTR[]) {
                *pcCodeStarts = totalVersions;
                return InsufficientBufferHr;
            });
        EXPECT_CALL(*mockProfiler, GetNativeCodeStartAddresses(testFuncId, 0, Ge(totalVersions), _, _))
            .WillOnce([versions](FunctionID, ReJITID, ULONG32 cCodeStarts, ULONG32* pcCodeStarts, UINT_PTR codeStarts[]) {
                *pcCodeStarts = static_cast<ULONG32>(versions.size());
                const ULONG32 count = (std::min)(cCodeStarts, static_cast<ULONG32>(versions.size()));
                for (ULONG32 i = 0; i < count; ++i) {
                    codeStarts[i] = versions[i].first;
                }
                return S_OK;
            });
    }

    for (const auto& [start, size] : versions) {
        EXPECT_CALL(*mockProfiler, GetCodeInfo4(start, _, _, _))
            .WillOnce([start, size](UINT_PTR, ULONG32, ULONG32* pcCodeInfos, COR_PRF_CODE_INFO codeInfos[]) {
                *pcCodeInfos = 1;
                codeInfos[0].startAddress = start;
                codeInfos[0].size = size;
                return S_OK;
            });
    }

    cache->AddFunction(testFuncId, /*rejitId*/ 0, /*isDynamic*/ false);

    // Every version including the ones beyond index 15 must be cached
    for (const auto& [start, size] : versions) {
        EXPECT_EQ(testFuncId, GetFuncIdOr0(start + 0x40));
        EXPECT_TRUE(cache->IsManaged(start + 0x40).value_or(false));
    }
}

// Test: GetNativeCodeStartAddresses succeeds but reports more versions than the stack buffer holds
TEST_F(ManagedCodeCacheTest, AddFunction_SuccessWithLargerCount_RetriesWithHeapBuffer) {
    FunctionID testFuncId = 6061;
    constexpr ULONG32 totalVersions = 20; // Exceeds 16-entry stack buffer
    std::vector<std::pair<uintptr_t, ULONG32>> versions;
    for (ULONG32 i = 0; i < totalVersions; ++i) {
        versions.emplace_back(0x64000 + (i * 0x200), 0x100);
    }

    std::vector<ULONG32> capacities;
    EXPECT_CALL(*mockProfiler, GetNativeCodeStartAddresses(testFuncId, 0, _, _, _))
        .Times(2)
        .WillRepeatedly([&](FunctionID, ReJITID, ULONG32 cCodeStarts, ULONG32* pcCodeStarts, UINT_PTR codeStarts[]) {
            capacities.push_back(cCodeStarts);
            *pcCodeStarts = totalVersions;
            const ULONG32 count = (std::min)(cCodeStarts, totalVersions);
            for (ULONG32 i = 0; i < count; ++i) {
                codeStarts[i] = versions[i].first;
            }
            return S_OK;
        });

    for (const auto& [start, size] : versions) {
        EXPECT_CALL(*mockProfiler, GetCodeInfo4(start, _, _, _))
            .WillOnce([start, size](UINT_PTR, ULONG32, ULONG32* pcCodeInfos, COR_PRF_CODE_INFO codeInfos[]) {
                *pcCodeInfos = 1;
                codeInfos[0].startAddress = start;
                codeInfos[0].size = size;
                return S_OK;
            });
    }

    cache->AddFunction(testFuncId, /*rejitId*/ 0, /*isDynamic*/ false);

    ASSERT_EQ(2u, capacities.size());
    EXPECT_LT(capacities[0], totalVersions);
    EXPECT_GE(capacities[1], totalVersions);
    for (const auto& [start, size] : versions) {
        EXPECT_EQ(testFuncId, GetFuncIdOr0(start + 0x40));
    }
}

// Test: GetCodeInfo4 reports more code infos (hot/cold ranges) than the stack buffer holds
class ManagedCodeCacheManyCodeInfosTest : public ManagedCodeCacheTest, public WithParamInterface<bool> {};

TEST_P(ManagedCodeCacheManyCodeInfosTest, AddFunction_GetCodeInfo4_MoreThanStackBuffer_AllRangesCached) {
    const bool insufficientBufferHr = GetParam();
    FunctionID testFuncId = 6062;
    constexpr ULONG32 totalInfos = 12; // Exceeds 8-entry stack buffer
    const uintptr_t codeStart = 0x68000;
    const auto infos = MakeCodeInfos(codeStart, totalInfos);

    SetupMockCodeInfoV9WithManyCodeInfos(testFuncId, codeStart, infos, insufficientBufferHr);

    cache->AddFunction(testFuncId, /*rejitId*/ 0, /*isDynamic*/ false);

    for (const auto& info : infos) {
        EXPECT_EQ(testFuncId, GetFuncIdOr0(info.startAddress)) << std::hex << info.startAddress;
        EXPECT_EQ(testFuncId, GetFuncIdOr0(info.startAddress + info.size - 1)) << std::hex << info.startAddress;
        EXPECT_NE(testFuncId, GetFuncIdOr0(info.startAddress + info.size)) << std::hex << info.startAddress;
    }
}

// The GetCodeInfo2 path (dynamic methods, runtimes without ICorProfilerInfo9) goes through the same helper
TEST_P(ManagedCodeCacheManyCodeInfosTest, AddFunction_GetCodeInfo2_MoreThanStackBuffer_AllRangesCached) {
    const bool insufficientBufferHr = GetParam();
    FunctionID testFuncId = 6063;
    constexpr ULONG32 totalInfos = 12; // Exceeds 8-entry stack buffer
    const auto infos = MakeCodeInfos(0x6C000, totalInfos);

    std::vector<ULONG32> capacities;
    EXPECT_CALL(*mockProfiler, GetCodeInfo2(testFuncId, _, _, _))
        .Times(2)
        .WillRepeatedly([&](FunctionID, ULONG32 capacity, ULONG32* pcCodeInfos, COR_PRF_CODE_INFO codeInfos[]) {
            capacities.push_back(capacity);
            return ReportCodeInfos(infos, insufficientBufferHr, capacity, pcCodeInfos, codeInfos);
        });

    cache->AddFunction(testFuncId, /*rejitId*/ 0, /*isDynamic*/ true);

    ASSERT_EQ(2u, capacities.size());
    EXPECT_LT(capacities[0], totalInfos);
    EXPECT_GE(capacities[1], totalInfos);
    for (const auto& info : infos) {
        auto functionInfo = cache->GetFunctionInfo(info.startAddress + 0x40);
        ASSERT_TRUE(functionInfo.has_value());
        EXPECT_EQ(testFuncId, functionInfo->FunctionId) << std::hex << info.startAddress;
        EXPECT_TRUE(functionInfo->IsDynamic);
    }
}

INSTANTIATE_TEST_SUITE_P(
    BufferTooSmallReporting,
    ManagedCodeCacheManyCodeInfosTest,
    Bool(),
    [](const TestParamInfo<bool>& info) { return info.param ? "InsufficientBufferHr" : "SuccessWithLargerCount"; });

// Collectible code address reuse case 1: Exact reuse
TEST_F(ManagedCodeCacheTest, InsertRange_ExactAddressReuse_ReplacesStaleFunction) {
    FunctionID funcA = 1001;
    FunctionID funcB = 1002;
    uintptr_t start = 0x1000;
    ULONG32 size = 0x200; // [0x1000, 0x11FF]

    SetupMockCodeInfo(funcA, start, size);
    cache->AddFunction(funcA, /*isDynamic*/ false);
    EXPECT_EQ(funcA, GetFuncIdOr0(0x1050));

    SetupMockCodeInfo(funcB, start, size);
    cache->AddFunction(funcB, /*isDynamic*/ false);
    EXPECT_EQ(funcB, GetFuncIdOr0(0x1000));
    EXPECT_EQ(funcB, GetFuncIdOr0(0x1050));
    EXPECT_EQ(funcB, GetFuncIdOr0(0x11FF));
    EXPECT_EQ(1u, cache->GetPageRangeCountForTest(start));
}

// Collectible code address reuse case 2: Partial overlap
TEST_F(ManagedCodeCacheTest, InsertRange_PartialOverlap_RemovesStaleRange) {
    FunctionID funcA = 2001;
    FunctionID funcB = 2002;

    // funcA at [0x1000, 0x11FF]
    SetupMockCodeInfo(funcA, 0x1000, 0x200);
    cache->AddFunction(funcA, /*isDynamic*/ false);
    EXPECT_EQ(funcA, GetFuncIdOr0(0x1050));

    // funcB at [0x1080, 0x127F]
    SetupMockCodeInfo(funcB, 0x1080, 0x200);
    cache->AddFunction(funcB, /*isDynamic*/ false);

    // New range resolves to funcB
    EXPECT_EQ(funcB, GetFuncIdOr0(0x1080));
    EXPECT_EQ(funcB, GetFuncIdOr0(0x1150));
    EXPECT_EQ(funcB, GetFuncIdOr0(0x127F));

    // Uncovered prefix [0x1000, 0x107F] from stale funcA must no longer match
    EXPECT_EQ(ManagedCodeCache::InvalidFunctionId, GetFuncIdOr0(0x1000));
    EXPECT_EQ(ManagedCodeCache::InvalidFunctionId, GetFuncIdOr0(0x107F));
    EXPECT_EQ(1u, cache->GetPageRangeCountForTest(0x1000));
}

// Collectible code address reuse case 3: Multiple stale ranges replaced while unrelated neighbor stays intact
TEST_F(ManagedCodeCacheTest, InsertRange_MultipleOverlappingRanges_ReplacesAllOverlapsPreservesNeighbor) {
    FunctionID funcA = 3001;
    FunctionID funcB = 3002;
    FunctionID funcC = 3003;
    FunctionID funcD = 3004;

    // funcA [0x1000, 0x10FF], funcB [0x1100, 0x11FF], neighbor funcD [0x1300, 0x13FF]
    SetupMockCodeInfo(funcA, 0x1000, 0x100);
    SetupMockCodeInfo(funcB, 0x1100, 0x100);
    SetupMockCodeInfo(funcD, 0x1300, 0x100);
    cache->AddFunction(funcA, /*isDynamic*/ false);
    cache->AddFunction(funcB, /*isDynamic*/ false);
    cache->AddFunction(funcD, /*isDynamic*/ false);
    EXPECT_EQ(3u, cache->GetPageRangeCountForTest(0x1000));

    // funcC [0x1050, 0x1250] overlaps both funcA and funcB, does not overlap funcD
    SetupMockCodeInfo(funcC, 0x1050, 0x201);
    cache->AddFunction(funcC, /*isDynamic*/ false);

    EXPECT_EQ(ManagedCodeCache::InvalidFunctionId, GetFuncIdOr0(0x1000));
    EXPECT_EQ(ManagedCodeCache::InvalidFunctionId, GetFuncIdOr0(0x104F));
    EXPECT_EQ(funcC, GetFuncIdOr0(0x1050));
    EXPECT_EQ(funcC, GetFuncIdOr0(0x1150));
    EXPECT_EQ(funcC, GetFuncIdOr0(0x1250));
    EXPECT_EQ(ManagedCodeCache::InvalidFunctionId, GetFuncIdOr0(0x1251));
    // Unrelated neighbor funcD must remain intact
    EXPECT_EQ(funcD, GetFuncIdOr0(0x1300));
    EXPECT_EQ(funcD, GetFuncIdOr0(0x1380));
    EXPECT_EQ(funcD, GetFuncIdOr0(0x13FF));
    EXPECT_EQ(2u, cache->GetPageRangeCountForTest(0x1000));
}

// Collectible code address reuse case 4: isDynamic flip on reuse
TEST_F(ManagedCodeCacheTest, InsertRange_IsDynamicFlipOnReuse_UpdatesFunctionAndIsDynamic) {
    FunctionID dynamicFunc = 4001;
    FunctionID regularFunc = 4002;
    uintptr_t start = 0x1000;
    ULONG32 size = 0x200; // [0x1000, 0x11FF]

    // Dynamic method registered via GetCodeInfo2
    SetupMockCodeInfoV2(dynamicFunc, start, size);
    cache->AddFunction(dynamicFunc, /*rejitId*/ 0, /*isDynamic*/ true);
    auto before = cache->GetFunctionInfo(start + 0x50);
    ASSERT_TRUE(before.has_value());
    EXPECT_EQ(dynamicFunc, before->FunctionId);
    EXPECT_TRUE(before->IsDynamic);

    // Regular method later reuses the same address
    SetupMockCodeInfo(regularFunc, start, size);
    cache->AddFunction(regularFunc, /*rejitId*/ 0, /*isDynamic*/ false);
    auto after = cache->GetFunctionInfo(start + 0x50);
    ASSERT_TRUE(after.has_value());
    EXPECT_EQ(regularFunc, after->FunctionId);
    EXPECT_FALSE(after->IsDynamic);
    EXPECT_EQ(1u, cache->GetPageRangeCountForTest(start));
}

// Collectible code address reuse case 5: Exact duplicate suppression
TEST_F(ManagedCodeCacheTest, InsertRange_ExactDuplicateSuppressed_NoDuplicateInPageVector) {
    FunctionID funcA = 5001;
    uintptr_t tier0Start = 0x1000;
    ULONG32 tier0Size = 0x200; // [0x1000, 0x11FF]
    uintptr_t tier1Start = 0x2000;
    ULONG32 tier1Size = 0x200; // [0x2000, 0x21FF]

    SetupMockCodeInfoV9(funcA, 0, {{tier0Start, tier0Size}});
    cache->AddFunction(funcA, /*rejitId*/ 0, /*isDynamic*/ false);
    EXPECT_EQ(1u, cache->GetPageRangeCountForTest(tier0Start));

    // Tier 0 reported again alongside Tier 1
    SetupMockCodeInfoV9(funcA, 0, {{tier0Start, tier0Size}, {tier1Start, tier1Size}});
    cache->AddFunction(funcA, /*rejitId*/ 0, /*isDynamic*/ false);

    EXPECT_EQ(funcA, GetFuncIdOr0(0x1080));
    EXPECT_EQ(funcA, GetFuncIdOr0(0x2080));
    EXPECT_EQ(2u, cache->GetPageRangeCountForTest(tier0Start));
}

// Test: Tier 0 + Tier 1 where each version is split by RyuJIT into hot + cold extents on
// distant 64 KB pages, with Tier 0 re-reported on Tier 1 promotion without duplicating extents.
TEST_F(ManagedCodeCacheTest, AddFunction_MultiVersionHotColdSplitAcrossDistantPages_CachesAllExtents) {
    FunctionID funcId = 5050;
    uintptr_t tier0Hot  = 0x001000; // Page 0
    uintptr_t tier0Cold = 0x050000; // Page 5
    uintptr_t tier1Hot  = 0x0A0000; // Page 10
    uintptr_t tier1Cold = 0x0F0000; // Page 15
    ULONG32 extentSize  = 0x180;

    // Initial Tier 0 compilation (hot + cold)
    EXPECT_CALL(*mockProfiler, GetNativeCodeStartAddresses(funcId, 0, _, _, _))
        .WillOnce([tier0Hot](FunctionID, ReJITID, ULONG32, ULONG32* pcCodeStarts, UINT_PTR codeStarts[]) {
            *pcCodeStarts = 1;
            codeStarts[0] = tier0Hot;
            return S_OK;
        });
    EXPECT_CALL(*mockProfiler, GetCodeInfo4(tier0Hot, _, _, _))
        .WillOnce([tier0Hot, tier0Cold, extentSize](UINT_PTR, ULONG32, ULONG32* pcCodeInfos, COR_PRF_CODE_INFO codeInfos[]) {
            *pcCodeInfos = 2;
            codeInfos[0] = {tier0Hot, extentSize};
            codeInfos[1] = {tier0Cold, extentSize};
            return S_OK;
        });

    cache->AddFunction(funcId, /*rejitId*/ 0, /*isDynamic*/ false);
    EXPECT_EQ(funcId, GetFuncIdOr0(tier0Hot + 0x40));
    EXPECT_EQ(funcId, GetFuncIdOr0(tier0Cold + 0x40));
    EXPECT_EQ(1u, cache->GetPageRangeCountForTest(tier0Hot));
    EXPECT_EQ(1u, cache->GetPageRangeCountForTest(tier0Cold));

    // Tier 1 promotion re-reports Tier 0 alongside Tier 1 (each with hot + cold extents)
    EXPECT_CALL(*mockProfiler, GetNativeCodeStartAddresses(funcId, 0, _, _, _))
        .WillOnce([tier0Hot, tier1Hot](FunctionID, ReJITID, ULONG32, ULONG32* pcCodeStarts, UINT_PTR codeStarts[]) {
            *pcCodeStarts = 2;
            codeStarts[0] = tier0Hot;
            codeStarts[1] = tier1Hot;
            return S_OK;
        });
    EXPECT_CALL(*mockProfiler, GetCodeInfo4(tier0Hot, _, _, _))
        .WillOnce([tier0Hot, tier0Cold, extentSize](UINT_PTR, ULONG32, ULONG32* pcCodeInfos, COR_PRF_CODE_INFO codeInfos[]) {
            *pcCodeInfos = 2;
            codeInfos[0] = {tier0Hot, extentSize};
            codeInfos[1] = {tier0Cold, extentSize};
            return S_OK;
        });
    EXPECT_CALL(*mockProfiler, GetCodeInfo4(tier1Hot, _, _, _))
        .WillOnce([tier1Hot, tier1Cold, extentSize](UINT_PTR, ULONG32, ULONG32* pcCodeInfos, COR_PRF_CODE_INFO codeInfos[]) {
            *pcCodeInfos = 2;
            codeInfos[0] = {tier1Hot, extentSize};
            codeInfos[1] = {tier1Cold, extentSize};
            return S_OK;
        });

    cache->AddFunction(funcId, /*rejitId*/ 0, /*isDynamic*/ false);

    EXPECT_EQ(funcId, GetFuncIdOr0(tier0Hot + 0x40));
    EXPECT_EQ(funcId, GetFuncIdOr0(tier0Cold + 0x40));
    EXPECT_EQ(funcId, GetFuncIdOr0(tier1Hot + 0x40));
    EXPECT_EQ(funcId, GetFuncIdOr0(tier1Cold + 0x40));
    EXPECT_EQ(1u, cache->GetPageRangeCountForTest(tier0Hot));
    EXPECT_EQ(1u, cache->GetPageRangeCountForTest(tier0Cold));
    EXPECT_EQ(1u, cache->GetPageRangeCountForTest(tier1Hot));
    EXPECT_EQ(1u, cache->GetPageRangeCountForTest(tier1Cold));
}

// Multi-page overlap case 1: Cross-page range [0xFF00, 0x10100] (Pages 0 & 1) overwritten by smaller
// range on Page 0 only ([0xFF00, 0xFF80]) must also purge stale funcA from sibling Page 1.
TEST_F(ManagedCodeCacheTest, InsertRange_CrossPageRangeOverwrittenOnFirstPage_PurgesSiblingPage) {
    FunctionID funcA = 6101;
    FunctionID funcB = 6102;
    FunctionID neighborPage1 = 6103;

    // funcA spans Page 0 (0x0000..0xFFFF) and Page 1 (0x10000..0x1FFFF): [0xFF00, 0x10100]
    SetupMockCodeInfo(funcA, 0xFF00, 0x201);
    SetupMockCodeInfo(neighborPage1, 0x10300, 0x100);
    cache->AddFunction(funcA, /*isDynamic*/ false);
    cache->AddFunction(neighborPage1, /*isDynamic*/ false);
    EXPECT_EQ(funcA, GetFuncIdOr0(0xFF40));
    EXPECT_EQ(funcA, GetFuncIdOr0(0x10050));
    EXPECT_EQ(2u, cache->GetPageRangeCountForTest(0x10050));

    // Smaller funcB reuses [0xFF00, 0xFF80] on Page 0 only
    SetupMockCodeInfo(funcB, 0xFF00, 0x81);
    cache->AddFunction(funcB, /*isDynamic*/ false);

    // Page 0 resolves funcB in [0xFF00, 0xFF80] and InvalidFunctionId outside
    EXPECT_EQ(funcB, GetFuncIdOr0(0xFF40));
    EXPECT_EQ(ManagedCodeCache::InvalidFunctionId, GetFuncIdOr0(0xFFA0));

    // Sibling Page 1 must have funcA purged while preserving unrelated neighborPage1
    EXPECT_EQ(ManagedCodeCache::InvalidFunctionId, GetFuncIdOr0(0x10050));
    EXPECT_FALSE(cache->IsManaged(0x10050).value_or(true));
    EXPECT_EQ(neighborPage1, GetFuncIdOr0(0x10350));
    EXPECT_EQ(1u, cache->GetPageRangeCountForTest(0x10050));

    // Repeat without any neighbor on Page 1 to verify Page 1 becomes completely empty
    FunctionID funcC = 6104;
    FunctionID funcD = 6105;
    SetupMockCodeInfo(funcC, 0x2FF00, 0x201); // Pages 2 & 3
    cache->AddFunction(funcC, /*isDynamic*/ false);
    EXPECT_EQ(1u, cache->GetPageRangeCountForTest(0x30050));

    SetupMockCodeInfo(funcD, 0x2FF00, 0x81); // Page 2 only
    cache->AddFunction(funcD, /*isDynamic*/ false);
    EXPECT_EQ(funcD, GetFuncIdOr0(0x2FF40));
    EXPECT_EQ(0u, cache->GetPageRangeCountForTest(0x30050));
    EXPECT_FALSE(cache->IsManaged(0x30050).value_or(true));
    auto page3Info = cache->GetFunctionInfo(0x30050);
    ASSERT_TRUE(page3Info.has_value());
    EXPECT_EQ(ManagedCodeCache::InvalidFunctionId, page3Info->FunctionId);
}

// Multi-page overlap case 2: Cross-page range [0xFE00, 0x10200] (Pages 0 & 1) overwritten by smaller
// range on Page 1 only ([0x10050, 0x10080]), exercising neededMinPage < startPage ascending re-lock.
TEST_F(ManagedCodeCacheTest, InsertRange_CrossPageRangeOverwrittenOnSecondPage_PurgesLowerSiblingPage) {
    FunctionID funcA = 6201;
    FunctionID funcB = 6202;

    SetupMockCodeInfo(funcA, 0xFE00, 0x401); // [0xFE00, 0x10200] across Pages 0 & 1
    cache->AddFunction(funcA, /*isDynamic*/ false);
    EXPECT_EQ(funcA, GetFuncIdOr0(0xFE50));
    EXPECT_EQ(funcA, GetFuncIdOr0(0x10060));

    SetupMockCodeInfo(funcB, 0x10050, 0x31); // [0x10050, 0x10080] on Page 1 only
    cache->AddFunction(funcB, /*isDynamic*/ false);

    // Lower sibling Page 0 must be completely purged
    EXPECT_EQ(0u, cache->GetPageRangeCountForTest(0xFE50));
    EXPECT_FALSE(cache->IsManaged(0xFE50).value_or(true));
    EXPECT_EQ(ManagedCodeCache::InvalidFunctionId, GetFuncIdOr0(0xFE50));

    // Page 1 resolves funcB inside [0x10050, 0x10080] and InvalidFunctionId in stale tail
    EXPECT_EQ(funcB, GetFuncIdOr0(0x10060));
    EXPECT_EQ(ManagedCodeCache::InvalidFunctionId, GetFuncIdOr0(0x10150));
    EXPECT_EQ(1u, cache->GetPageRangeCountForTest(0x10060));
}

// Multi-page overlap case 2b: 3-page range [0xFE00, 0x20200] (Pages 0, 1, 2) overwritten by a
// range on middle Page 1 only ([0x10050, 0x10080]), purging both lower (Page 0) and upper (Page 2)
// sibling pages in a single InsertCodeRange call while preserving unrelated neighbors.
TEST_F(ManagedCodeCacheTest, InsertRange_ThreePageRangeOverwrittenOnMiddlePage_PurgesBothLowerAndUpperSiblings) {
    FunctionID funcA = 6251;
    FunctionID funcB = 6252;
    FunctionID neighborPage0 = 6253;
    FunctionID neighborPage2 = 6254;

    SetupMockCodeInfo(funcA, 0xFE00, 0x10401); // [0xFE00, 0x20200] across Pages 0, 1, 2
    SetupMockCodeInfo(neighborPage0, 0x1000, 0x100);
    SetupMockCodeInfo(neighborPage2, 0x25000, 0x100);
    cache->AddFunction(funcA, /*isDynamic*/ false);
    cache->AddFunction(neighborPage0, /*isDynamic*/ false);
    cache->AddFunction(neighborPage2, /*isDynamic*/ false);
    EXPECT_EQ(funcA, GetFuncIdOr0(0xFE50));
    EXPECT_EQ(funcA, GetFuncIdOr0(0x10060));
    EXPECT_EQ(funcA, GetFuncIdOr0(0x20100));

    SetupMockCodeInfo(funcB, 0x10050, 0x31); // [0x10050, 0x10080] on Page 1 only
    cache->AddFunction(funcB, /*isDynamic*/ false);

    // Lower sibling Page 0: funcA purged, neighborPage0 preserved
    EXPECT_EQ(ManagedCodeCache::InvalidFunctionId, GetFuncIdOr0(0xFE50));
    EXPECT_EQ(neighborPage0, GetFuncIdOr0(0x1050));
    EXPECT_EQ(1u, cache->GetPageRangeCountForTest(0xFE50));

    // Middle Page 1: funcB replaces funcA
    EXPECT_EQ(funcB, GetFuncIdOr0(0x10060));
    EXPECT_EQ(ManagedCodeCache::InvalidFunctionId, GetFuncIdOr0(0x10010));
    EXPECT_EQ(ManagedCodeCache::InvalidFunctionId, GetFuncIdOr0(0x15000));
    EXPECT_EQ(1u, cache->GetPageRangeCountForTest(0x10060));

    // Upper sibling Page 2: funcA purged, neighborPage2 preserved
    EXPECT_EQ(ManagedCodeCache::InvalidFunctionId, GetFuncIdOr0(0x20100));
    EXPECT_EQ(neighborPage2, GetFuncIdOr0(0x25050));
    EXPECT_EQ(1u, cache->GetPageRangeCountForTest(0x20100));
}

// Multi-page overlap case 3: Concurrent overlapping multi-page insertions across [0xFF00, 0x10100]
// must never deadlock and must leave Page 0 and Page 1 with identical winning FunctionID (no torn state).
TEST_F(ManagedCodeCacheTest, InsertRange_ConcurrentMultiPageOverlaps_AtomicNoTornCrossPageState) {
    constexpr int numThreads = 4;
    constexpr int opsPerThread = 50;
    constexpr uintptr_t start = 0xFF00;
    constexpr ULONG32 size = 0x201; // [0xFF00, 0x10100] across Pages 0 & 1

    for (int t = 0; t < numThreads; ++t) {
        for (int i = 0; i < opsPerThread; ++i) {
            FunctionID funcId = 70000 + (t * 1000) + i;
            EXPECT_CALL(*mockProfiler, GetNativeCodeStartAddresses(funcId, 0, _, _, _))
                .WillOnce([start](FunctionID, ReJITID, ULONG32, ULONG32* pcCodeStarts, UINT_PTR codeStarts[]) {
                    *pcCodeStarts = 1;
                    codeStarts[0] = start;
                    return S_OK;
                });
        }
    }

    EXPECT_CALL(*mockProfiler, GetCodeInfo4(start, _, _, _))
        .Times(numThreads * opsPerThread)
        .WillRepeatedly([start, size](UINT_PTR, ULONG32, ULONG32* pcCodeInfos, COR_PRF_CODE_INFO codeInfos[]) {
            *pcCodeInfos = 1;
            codeInfos[0].startAddress = start;
            codeInfos[0].size = size;
            return S_OK;
        });

    std::atomic<bool> go{false};
    std::vector<std::thread> threads;
    threads.reserve(numThreads);
    for (int t = 0; t < numThreads; ++t) {
        threads.emplace_back([this, t, &go]() {
            while (!go.load(std::memory_order_acquire)) {
                std::this_thread::yield();
            }
            for (int i = 0; i < opsPerThread; ++i) {
                FunctionID funcId = 70000 + (t * 1000) + i;
                cache->AddFunction(funcId, /*isDynamic*/ false);
            }
        });
    }

    go.store(true, std::memory_order_release);
    for (auto& th : threads) {
        th.join();
    }

    FunctionID page0Winner = GetFuncIdOr0(0xFF50);
    FunctionID page1Winner = GetFuncIdOr0(0x10050);
    EXPECT_NE(0u, page0Winner);
    EXPECT_NE(ManagedCodeCache::InvalidFunctionId, page0Winner);
    EXPECT_EQ(page0Winner, page1Winner)
        << "Page 0 and Page 1 must agree on the winning FunctionID (no torn multi-page state)";
    EXPECT_EQ(1u, cache->GetPageRangeCountForTest(0xFF50));
    EXPECT_EQ(1u, cache->GetPageRangeCountForTest(0x10050));
}

// Multi-page overlap case 4: Concurrent threads alternating between a 3-page range ([0xFE00, 0x20200],
// Pages 0..2) and a middle-page range ([0x10050, 0x10080], Page 1) exercise the ascending re-lock
// expansion loop in GetPagesAffectedByInsertion without deadlock or stale sibling fragments.
TEST_F(ManagedCodeCacheTest, InsertRange_ConcurrentThreePageAndMiddlePageOverlaps_NoDeadlockOrStaleFragments) {
    constexpr int numThreads = 4;
    constexpr int opsPerThread = 50;
    constexpr uintptr_t wideStart = 0xFE00;
    constexpr ULONG32 wideSize = 0x10401;   // [0xFE00, 0x20200] across Pages 0, 1, 2
    constexpr uintptr_t midStart = 0x10050;
    constexpr ULONG32 midSize = 0x31;       // [0x10050, 0x10080] on Page 1 only

    for (int t = 0; t < numThreads; ++t) {
        const uintptr_t start = (t % 2 == 0) ? wideStart : midStart;
        for (int i = 0; i < opsPerThread; ++i) {
            FunctionID funcId = 80000 + (t * 1000) + i;
            EXPECT_CALL(*mockProfiler, GetNativeCodeStartAddresses(funcId, 0, _, _, _))
                .WillOnce([start](FunctionID, ReJITID, ULONG32, ULONG32* pcCodeStarts, UINT_PTR codeStarts[]) {
                    *pcCodeStarts = 1;
                    codeStarts[0] = start;
                    return S_OK;
                });
        }
    }

    EXPECT_CALL(*mockProfiler, GetCodeInfo4(wideStart, _, _, _))
        .Times((numThreads / 2) * opsPerThread)
        .WillRepeatedly([](UINT_PTR, ULONG32, ULONG32* pcCodeInfos, COR_PRF_CODE_INFO codeInfos[]) {
            *pcCodeInfos = 1;
            codeInfos[0].startAddress = wideStart;
            codeInfos[0].size = wideSize;
            return S_OK;
        });

    EXPECT_CALL(*mockProfiler, GetCodeInfo4(midStart, _, _, _))
        .Times((numThreads / 2) * opsPerThread)
        .WillRepeatedly([](UINT_PTR, ULONG32, ULONG32* pcCodeInfos, COR_PRF_CODE_INFO codeInfos[]) {
            *pcCodeInfos = 1;
            codeInfos[0].startAddress = midStart;
            codeInfos[0].size = midSize;
            return S_OK;
        });

    std::atomic<bool> go{false};
    std::vector<std::thread> threads;
    threads.reserve(numThreads);
    for (int t = 0; t < numThreads; ++t) {
        threads.emplace_back([this, t, &go]() {
            while (!go.load(std::memory_order_acquire)) {
                std::this_thread::yield();
            }
            for (int i = 0; i < opsPerThread; ++i) {
                FunctionID funcId = 80000 + (t * 1000) + i;
                cache->AddFunction(funcId, /*isDynamic*/ false);
            }
        });
    }

    go.store(true, std::memory_order_release);
    for (auto& th : threads) {
        th.join();
    }

    FunctionID page1Winner = GetFuncIdOr0(0x10060);
    ASSERT_NE(0u, page1Winner);
    ASSERT_NE(ManagedCodeCache::InvalidFunctionId, page1Winner);
    EXPECT_EQ(1u, cache->GetPageRangeCountForTest(0x10060));

    const int winningThread = static_cast<int>((page1Winner - 80000) / 1000);
    if (winningThread % 2 == 0) {
        // 3-page winner: Pages 0, 1, and 2 must all agree on page1Winner
        EXPECT_EQ(page1Winner, GetFuncIdOr0(0xFE50));
        EXPECT_EQ(page1Winner, GetFuncIdOr0(0x20100));
        EXPECT_EQ(1u, cache->GetPageRangeCountForTest(0xFE50));
        EXPECT_EQ(1u, cache->GetPageRangeCountForTest(0x20100));
    } else {
        // Middle-page winner: Pages 0 and 2 must have zero stale fragments
        EXPECT_EQ(ManagedCodeCache::InvalidFunctionId, GetFuncIdOr0(0xFE50));
        EXPECT_EQ(ManagedCodeCache::InvalidFunctionId, GetFuncIdOr0(0x20100));
        EXPECT_EQ(0u, cache->GetPageRangeCountForTest(0xFE50));
        EXPECT_EQ(0u, cache->GetPageRangeCountForTest(0x20100));
    }
}

#ifdef _WINDOWS
// Test: On Windows, GetFunctionFromIP can crash (e.g. module unloaded concurrently).
// The SEH __try/__except in GetFunctionFromIP_Original must catch the access violation
// and GetFunctionInfo must return std::nullopt to signal the failure to the caller.
TEST_F(ManagedCodeCacheTest, GetFunctionInfo_GetFunctionFromIPRaisesAccessViolation_ReturnsNullopt) {
    // Register an R2R module range so that GetFunctionInfo falls through to
    // GetFunctionFromIP_Original (which wraps the ICorProfilerInfo call in __try/__except).
    uintptr_t r2rCodeStart = 0xB0000000;
    uintptr_t r2rCodeEnd   = 0xB000FFFF;
    uintptr_t ipInR2R      = r2rCodeStart + 0x500;

    std::vector<ModuleCodeRange> moduleRanges;
    moduleRanges.emplace_back(r2rCodeStart, r2rCodeEnd);
    cache->AddModuleRangesToCache(std::move(moduleRanges));

    // Simulate a crash during GetFunctionFromIP by raising an access violation.
    // This mirrors the real-world scenario where the CLR unloads the module containing
    // the target symbol while we are resolving the IP.
    EXPECT_CALL(*mockProfiler, GetFunctionFromIP(reinterpret_cast<LPCBYTE>(ipInR2R), _))
        .WillOnce([](LPCBYTE, FunctionID*) -> HRESULT {
            ::RaiseException(EXCEPTION_ACCESS_VIOLATION, 0, 0, nullptr);
            return S_OK; // unreachable
        });

    auto result = cache->GetFunctionInfo(ipInR2R);
    EXPECT_FALSE(result.has_value())
        << "GetFunctionInfo should return std::nullopt when GetFunctionFromIP raises an access violation";
}
#endif

// Test: IsManaged is signal-safe - it must return std::nullopt rather than block
// when another thread holds the writer lock on the pages mutex. This guards the
// contract relied on by the HybridUnwinder in a signal handler on ARM64.
TEST_F(ManagedCodeCacheTest, IsManaged_WriterHoldsPagesMutex_ReturnsNullopt) {
    FunctionID testFuncId = 321;
    uintptr_t codeStart = 0xC000;
    ULONG32 codeSize = 0x100;

    SetupMockCodeInfo(testFuncId, codeStart, codeSize);
    cache->AddFunction(testFuncId, /*isDynamic*/ false);
    // Sanity: with no contention, IsManaged returns a concrete value.
    auto baseline = cache->IsManaged(codeStart + 0x50);
    ASSERT_TRUE(baseline.has_value());
    EXPECT_TRUE(baseline.value());

    // Simulate signal-handler contention: another thread holds the pages mutex
    // exclusively. IsManaged must fail the try_to_lock and return std::nullopt
    // instead of blocking (which would deadlock if called from a signal handler).
    std::atomic<bool> writerHoldsLock{false};
    std::atomic<bool> readerDone{false};
    std::thread writer([&]() {
        auto lock = cache->LockPagesMutexExclusiveForTest();
        writerHoldsLock.store(true);
        // Hold the lock until the reader side of the test has observed the nullopt.
        while (!readerDone.load())
        {
            std::this_thread::sleep_for(std::chrono::milliseconds(1));
        }
    });

    // Wait for the writer to actually hold the lock before probing.
    while (!writerHoldsLock.load())
    {
        std::this_thread::sleep_for(std::chrono::milliseconds(1));
    }

    auto contended = cache->IsManaged(codeStart + 0x50);
    EXPECT_FALSE(contended.has_value())
        << "IsManaged must return nullopt under writer-lock contention so the "
           "signal handler can back off instead of deadlocking.";

    readerDone.store(true);
    writer.join();

    // Sanity: once contention clears, IsManaged resumes normal behavior.
    auto afterRelease = cache->IsManaged(codeStart + 0x50);
    ASSERT_TRUE(afterRelease.has_value());
    EXPECT_TRUE(afterRelease.value());
}

// Test: IsManaged increments the lock-failure metric when it cannot acquire the
// pages mutex within the timeout, and leaves it untouched on the success path.
TEST_F(ManagedCodeCacheTest, IsManaged_LockAcquisitionFailure_IncrementsMetric) {
    FunctionID testFuncId = 0x4321;
    uintptr_t codeStart = 0xD000;
    ULONG32 codeSize = 0x100;

    SetupMockCodeInfo(testFuncId, codeStart, codeSize);
    cache->AddFunction(testFuncId, /*isDynamic*/ false);

    // Success path must not increment the failure metric.
    ASSERT_TRUE(cache->IsManaged(codeStart + 0x50).value_or(false));
    EXPECT_EQ(0u, GetLockFailureCount());

    // Hold the pages mutex exclusively so IsManaged times out and returns nullopt.
    std::atomic<bool> writerHoldsLock{false};
    std::atomic<bool> readerDone{false};
    std::thread writer([&]() {
        auto lock = cache->LockPagesMutexExclusiveForTest();
        writerHoldsLock.store(true);
        while (!readerDone.load())
        {
            std::this_thread::sleep_for(std::chrono::milliseconds(1));
        }
    });

    while (!writerHoldsLock.load())
    {
        std::this_thread::sleep_for(std::chrono::milliseconds(1));
    }

    auto contended = cache->IsManaged(codeStart + 0x50);
    EXPECT_FALSE(contended.has_value());

    readerDone.store(true);
    writer.join();

    // The failed acquisition must have been recorded exactly once.
    EXPECT_EQ(1u, GetLockFailureCount());
}

// Test: IsManaged must also return nullopt when the writer holds the modules
// mutex exclusively and the probed IP is not in any JIT page (i.e. the code path
// falls through to IsCodeInR2RModule(ip, /*signalSafe*/true)).
TEST_F(ManagedCodeCacheTest, IsManaged_WriterHoldsModulesMutex_ReturnsNullopt) {
    // Probe an IP that is not covered by any registered JIT range, so IsManaged
    // falls through to IsCodeInR2RModule which try_to_locks _modulesMutex.
    const uintptr_t ipOutsideJit = 0xDEADBEEF;

    std::atomic<bool> writerHoldsLock{false};
    std::atomic<bool> readerDone{false};
    std::thread writer([&]() {
        auto lock = cache->LockModulesMutexExclusiveForTest();
        writerHoldsLock.store(true);
        while (!readerDone.load())
        {
            std::this_thread::sleep_for(std::chrono::milliseconds(1));
        }
    });

    while (!writerHoldsLock.load())
    {
        std::this_thread::sleep_for(std::chrono::milliseconds(1));
    }

    auto contended = cache->IsManaged(ipOutsideJit);
    EXPECT_FALSE(contended.has_value())
        << "IsManaged must return nullopt when the modules-mutex writer is active "
           "and the IP is not in any JIT page (R2R fallback path).";

    readerDone.store(true);
    writer.join();
}

// Test: IsManaged falls back to R2R module check when IP is not in the JIT page map
TEST_F(ManagedCodeCacheTest, IsManaged_IPInR2RModule_NotInPageMap_ReturnsTrue) {
    // Register an R2R module range directly (bypassing PE parsing)
    // Use an address that has no JIT-compiled code registered on its page
    uintptr_t r2rCodeStart = 0xA0000000;
    uintptr_t r2rCodeEnd   = 0xA000FFFF;

    std::vector<ModuleCodeRange> moduleRanges;
    moduleRanges.emplace_back(r2rCodeStart, r2rCodeEnd);

    cache->AddModuleRangesToCache(std::move(moduleRanges));

    // An IP within the R2R range but with no JIT page entry should still be detected as managed
    uintptr_t ipInR2R = r2rCodeStart + 0x500;
    EXPECT_TRUE(cache->IsManaged(ipInR2R).value_or(false))
        << "IsManaged should return true for an IP in an R2R module even when the JIT page map has no entry for that page";

    // An IP outside both the JIT page map and any R2R module should still be false
    auto outsideIsManaged = cache->IsManaged(0xDEADBEEF);
    EXPECT_TRUE(outsideIsManaged.has_value());
    EXPECT_FALSE(outsideIsManaged.value());
}

namespace {

// Minimal in-memory PE image with a single executable section so AddModule/RemoveModule
// exercise the real PE header parser concurrently with readers without touching disk.
struct FakeR2RModuleImage {
    static constexpr DWORD CodeOffset = 0x400;
    static constexpr DWORD CodeSize = 0x1000;
    static constexpr ULONG32 SubSlotSize = 0x100;
    static constexpr size_t NumSubSlots = CodeSize / SubSlotSize; // 16

    struct NtHeaderPrefix {
        DWORD Signature;
        IMAGE_FILE_HEADER FileHeader;
    };

    IMAGE_DOS_HEADER dosHeader{};
    NtHeaderPrefix ntHeaders{};
    IMAGE_SECTION_HEADER textSection{};
    BYTE backingBytes[CodeOffset + CodeSize]{};

    FakeR2RModuleImage() {
        dosHeader.e_magic = IMAGE_DOS_SIGNATURE;
        dosHeader.e_lfanew = static_cast<LONG>(offsetof(FakeR2RModuleImage, ntHeaders));
        ntHeaders.Signature = IMAGE_NT_SIGNATURE;
        ntHeaders.FileHeader.NumberOfSections = 1;
        ntHeaders.FileHeader.SizeOfOptionalHeader = 0;
        textSection.Characteristics = IMAGE_SCN_MEM_EXECUTE;
        textSection.VirtualAddress = CodeOffset;
        textSection.Misc.VirtualSize = CodeSize;
    }

    UINT_PTR BaseAddress() const noexcept { return reinterpret_cast<UINT_PTR>(this); }
    UINT_PTR CodeStart() const noexcept { return BaseAddress() + CodeOffset; }
    UINT_PTR SubSlotAddress(size_t subSlot) const noexcept { return CodeStart() + (subSlot * SubSlotSize); }
};

static_assert(offsetof(FakeR2RModuleImage, textSection) ==
              offsetof(FakeR2RModuleImage, ntHeaders) + sizeof(DWORD) + sizeof(IMAGE_FILE_HEADER));

// Stateless, lock-free ICorProfilerInfo9 stub for TSAN stress testing: avoids GoogleMock's
// internal mutex so threads contend directly on ManagedCodeCache's locks with no artificial
// happens-before edges.
//
// FunctionID parity invariant across all bands: `isDynamic == ((funcId & 1) != 0)`.
//   Band 1 [100000..199998] (even, isDynamic=false): 3-page range [jitPage0 + 0xFE00, jitPage0 + 0x20200]
//   Band 2 [200001..299999] (odd,  isDynamic=true ): middle-page range [jitPage0 + 0x10050, jitPage0 + 0x10080]
//   Band 3 [300000..399998] (even, isDynamic=false): Tier0 + Tier1 hot/cold across growing pages
//   Band 4 [400000..499998] (even, isDynamic=false): R2R module functions (even sub-slots have code
//                                                    ranges; odd sub-slots simulate P/Invoke stubs)
class LockFreeConcurrentProfilerInfo : public MockProfilerInfo {
    STDMETHOD(GetFunctionInfo2)(FunctionID, COR_PRF_FRAME_INFO, ClassID* type, ModuleID* module, mdToken*, ULONG32, ULONG32* count, ClassID*) override {
        *type = 1;
        *module = 1;
        *count = 0;
        return S_OK;
    }
    STDMETHOD(GetClassIDInfo2)(ClassID, ModuleID* module, mdTypeDef*, ClassID*, ULONG32, ULONG32* count, ClassID*) override {
        *module = 1;
        *count = 0;
        return S_OK;
    }
public:
    static constexpr size_t NumModules = 32;
    static constexpr size_t NumGrowingFunctions = 64;
    static constexpr ModuleID BaseModuleId = 1000;
    static constexpr uintptr_t WideOffset = 0xFE00;
    static constexpr ULONG32 WideSize = 0x10401; // [jitPage0 + 0xFE00, jitPage0 + 0x20200]
    static constexpr uintptr_t MidOffset = 0x10050;
    static constexpr ULONG32 MidSize = 0x31; // [jitPage0 + 0x10050, jitPage0 + 0x10080]
    static constexpr uintptr_t GrowingOffset = 0x40000;
    static constexpr uintptr_t GrowingStride = 0x20000;
    static constexpr size_t ArenaBytes = GrowingOffset + (NumGrowingFunctions * GrowingStride) + 0x20000;

    LockFreeConcurrentProfilerInfo(uintptr_t jitPage0, const std::vector<FakeR2RModuleImage>& modules)
        : _jitPage0(jitPage0), _modules(modules) {}

    uintptr_t WideStart() const noexcept { return _jitPage0 + WideOffset; }
    uintptr_t MidStart() const noexcept { return _jitPage0 + MidOffset; }
    uintptr_t GrowingBase() const noexcept { return _jitPage0 + GrowingOffset; }

    STDMETHOD(GetNativeCodeStartAddresses)(FunctionID functionId, ReJITID, ULONG32 cCodeStartAddresses,
                                           ULONG32* pcCodeStartAddresses, UINT_PTR codeStartAddresses[]) override {
        if (functionId >= 100000 && functionId < 200000) {
            *pcCodeStartAddresses = 1;
            if (cCodeStartAddresses >= 1 && codeStartAddresses != nullptr) {
                codeStartAddresses[0] = WideStart();
            }
            return S_OK;
        }
        if (functionId >= 300000 && functionId < 400000) {
            const uintptr_t idx = (functionId - 300000) / 2;
            const uintptr_t tier0Start = GrowingBase() + (idx * GrowingStride);
            const uintptr_t tier1Start = tier0Start + 0x10000;
            *pcCodeStartAddresses = 2;
            if (codeStartAddresses != nullptr) {
                if (cCodeStartAddresses >= 1) codeStartAddresses[0] = tier0Start;
                if (cCodeStartAddresses >= 2) codeStartAddresses[1] = tier1Start;
            }
            return S_OK;
        }
        return E_FAIL;
    }

    STDMETHOD(GetCodeInfo4)(UINT_PTR startAddress, ULONG32 cCodeInfos,
                            ULONG32* pcCodeInfos, COR_PRF_CODE_INFO codeInfos[]) override {
        if (startAddress == WideStart()) {
            *pcCodeInfos = 1;
            if (cCodeInfos >= 1 && codeInfos != nullptr) {
                codeInfos[0] = {WideStart(), WideSize};
            }
            return S_OK;
        }
        const uintptr_t growingBase = GrowingBase();
        const uintptr_t growingEnd = growingBase + (NumGrowingFunctions * GrowingStride);
        if (startAddress >= growingBase && startAddress < growingEnd) {
            const uintptr_t offset = (startAddress - growingBase) % GrowingStride;
            if (offset == 0) {
                // Tier 0 single range
                *pcCodeInfos = 1;
                if (cCodeInfos >= 1 && codeInfos != nullptr) {
                    codeInfos[0] = {startAddress, 0x100};
                }
                return S_OK;
            }
            if (offset == 0x10000) {
                // Tier 1 hot + cold split
                *pcCodeInfos = 2;
                if (codeInfos != nullptr) {
                    if (cCodeInfos >= 1) codeInfos[0] = {startAddress, 0x100};
                    if (cCodeInfos >= 2) codeInfos[1] = {startAddress + 0x400, 0x80};
                }
                return S_OK;
            }
        }
        return E_FAIL;
    }

    STDMETHOD(GetCodeInfo2)(FunctionID functionId, ULONG32 cCodeInfos,
                            ULONG32* pcCodeInfos, COR_PRF_CODE_INFO codeInfos[]) override {
        if (functionId >= 200001 && functionId < 300000) {
            *pcCodeInfos = 1;
            if (cCodeInfos >= 1 && codeInfos != nullptr) {
                codeInfos[0] = {MidStart(), MidSize};
            }
            return S_OK;
        }
        if (functionId >= 400000 && functionId < 500000) {
            const size_t offset = static_cast<size_t>(functionId - 400000);
            const size_t moduleIdx = offset / 32;
            const size_t subSlot = (offset % 32) / 2;
            if (moduleIdx >= _modules.size() || subSlot >= FakeR2RModuleImage::NumSubSlots) {
                return E_FAIL;
            }
            if ((subSlot % 2) == 1) {
                // Simulate R2R P/Invoke stub without NativeCodeSlot
                *pcCodeInfos = 0;
                return CORPROF_E_FUNCTION_NOT_COMPILED;
            }
            *pcCodeInfos = 1;
            if (cCodeInfos >= 1 && codeInfos != nullptr) {
                codeInfos[0] = {_modules[moduleIdx].SubSlotAddress(subSlot), 0x80};
            }
            return S_OK;
        }
        return E_FAIL;
    }

    STDMETHOD(GetFunctionFromIP)(LPCBYTE ip, FunctionID* pFunctionId) override {
        const auto addr = reinterpret_cast<UINT_PTR>(ip);
        for (size_t m = 0; m < _modules.size(); ++m) {
            const UINT_PTR start = _modules[m].CodeStart();
            const UINT_PTR end = start + FakeR2RModuleImage::CodeSize;
            if (addr >= start && addr < end) {
                const size_t subSlot = (addr - start) / FakeR2RModuleImage::SubSlotSize;
                *pFunctionId = static_cast<FunctionID>(400000 + (m * 32) + (subSlot * 2));
                return S_OK;
            }
        }
        return E_FAIL;
    }

    STDMETHOD(GetModuleInfo2)(ModuleID moduleId, LPCBYTE* ppBaseLoadAddress, ULONG,
                              ULONG*, WCHAR[], AssemblyID*, DWORD* pdwModuleFlags) override {
        if (moduleId == 1) {
            *pdwModuleFlags = 0;
            return S_OK;
        }
        if (moduleId < BaseModuleId || moduleId >= BaseModuleId + _modules.size()) {
            return E_FAIL;
        }
        const size_t idx = static_cast<size_t>(moduleId - BaseModuleId);
        if (ppBaseLoadAddress != nullptr) {
            *ppBaseLoadAddress = reinterpret_cast<LPCBYTE>(_modules[idx].BaseAddress());
        }
        if (pdwModuleFlags != nullptr) {
            *pdwModuleFlags = COR_PRF_MODULE_NGEN;
        }
        return S_OK;
    }

private:
    uintptr_t _jitPage0;
    const std::vector<FakeR2RModuleImage>& _modules;
};

} // namespace

// Concurrent stress test designed for TSAN: simultaneously exercises
//   - multi-page overlapping writes + ascending re-lock loop (3 contiguous pages),
//   - _pagesMap growth/rehashing + multi-version hot/cold insertions,
//   - AddModule / RemoveModule mutating _modulesCodeRanges,
//   - signal-handler IsManaged reads (JIT pages, R2R fallback, unmapped IPs),
//   - symbolizer GetFunctionInfo reads + concurrent R2R lazy backfill (normal + P/Invoke point ranges).
TEST(ManagedCodeCacheConcurrencyTest, ConcurrentReadersWritersAndModules_NoDataRaceOrTornState) {
    constexpr size_t NumGrowingFunctions = LockFreeConcurrentProfilerInfo::NumGrowingFunctions;
    constexpr int ChurnIterations = 200;
    constexpr int ReaderIterations = 600;

    // Carve synthetic JIT pages out of a live allocation so they are guaranteed disjoint from
    // `modules` on both 32-bit (x86) and 64-bit address spaces (including 64 KB page boundaries).
    std::vector<BYTE> jitArena(LockFreeConcurrentProfilerInfo::ArenaBytes);
    const uintptr_t jitPage0 = (reinterpret_cast<uintptr_t>(jitArena.data()) + 0xFFFFu) & ~uintptr_t{0xFFFFu};
    const uintptr_t unmappedIp = jitPage0 + 0x5000;
    const uintptr_t page0Ip = jitPage0 + 0xFE50;
    const uintptr_t page1Ip = jitPage0 + 0x10060;
    const uintptr_t page2Ip = jitPage0 + 0x20100;

    std::vector<FakeR2RModuleImage> modules(LockFreeConcurrentProfilerInfo::NumModules);
    testing::NiceMock<LockFreeConcurrentProfilerInfo> profilerInfo(jitPage0, modules);
    const uintptr_t growingBase = profilerInfo.GrowingBase();
    MetricsRegistry metricsRegistry;
    ManagedCodeCache concurrentCache(&profilerInfo, metricsRegistry);
    ASSERT_TRUE(concurrentCache.Initialize());
    concurrentCache.AddModule(1); // stable JIT owner, independent of the transient R2R images

    std::atomic<bool> go{false};
    std::atomic<uint64_t> invariantViolations{0};
    std::vector<std::thread> threads;

    auto waitForStart = [&go]() {
        while (!go.load(std::memory_order_acquire)) {
            std::this_thread::yield();
        }
    };

    auto validateFunctionInfo = [&invariantViolations](const std::optional<ManagedCodeCache::FunctionInfo>& info) {
        if (!info.has_value()) {
            invariantViolations.fetch_add(1, std::memory_order_relaxed);
            return;
        }
        if (info->FunctionId == ManagedCodeCache::InvalidFunctionId) {
            if (info->IsDynamic) {
                invariantViolations.fetch_add(1, std::memory_order_relaxed);
            }
            return;
        }
        const bool expectedDynamic = ((info->FunctionId & 1) != 0);
        if (info->IsDynamic != expectedDynamic) {
            invariantViolations.fetch_add(1, std::memory_order_relaxed);
        }
    };

    // Writer 1 & 2: Contended 3-page even functions vs middle-page odd dynamic functions
    for (int w = 0; w < 2; ++w) {
        threads.emplace_back([&, w]() {
            waitForStart();
            for (int i = 0; i < ChurnIterations; ++i) {
                if (w == 0) {
                    const FunctionID funcId = static_cast<FunctionID>(100000 + (i * 2));
                    concurrentCache.AddFunction(funcId, /*rejitId*/ 0, /*isDynamic*/ false);
                } else {
                    const FunctionID funcId = static_cast<FunctionID>(200001 + (i * 2));
                    concurrentCache.AddFunction(funcId, /*rejitId*/ 0, /*isDynamic*/ true);
                }
            }
        });
    }

    // Writer 3: Multi-version (Tier 0 + Tier 1 hot/cold) functions across 128 new pages (triggers _pagesMap rehashing)
    threads.emplace_back([&]() {
        waitForStart();
        for (size_t i = 0; i < NumGrowingFunctions; ++i) {
            const FunctionID funcId = static_cast<FunctionID>(300000 + (i * 2));
            concurrentCache.AddFunction(funcId, /*rejitId*/ 0, /*isDynamic*/ false);
        }
    });

    // Writer 4: R2R module loads (vector growth/sorted insert) and unloads (isRemoved = true)
    threads.emplace_back([&]() {
        waitForStart();
        for (size_t m = 0; m < LockFreeConcurrentProfilerInfo::NumModules; ++m) {
            const ModuleID moduleId = LockFreeConcurrentProfilerInfo::BaseModuleId + m;
            concurrentCache.AddModule(moduleId);
            if ((m % 2) == 1) {
                std::this_thread::yield();
                concurrentCache.RemoveModule(moduleId);
            }
        }
    });

    // Readers 1 & 2: Signal-handler path (IsManaged) across contended pages, growing pages, R2R modules, and unmapped IP
    for (int r = 0; r < 2; ++r) {
        threads.emplace_back([&, r]() {
            waitForStart();
            for (int i = 0; i < ReaderIterations; ++i) {
                (void)concurrentCache.IsManaged(page0Ip);
                (void)concurrentCache.IsManaged(page1Ip);
                (void)concurrentCache.IsManaged(page2Ip);

                const size_t growIdx = static_cast<size_t>((i + r * 17) % NumGrowingFunctions);
                const uintptr_t growIp = growingBase + (growIdx * LockFreeConcurrentProfilerInfo::GrowingStride) + 0x10420;
                (void)concurrentCache.IsManaged(growIp);

                // Probe sub-slots 0..14 only (leave sub-slot 15 untouched for deterministic post-unload assertions)
                const size_t modIdx = static_cast<size_t>((i + r * 7) % LockFreeConcurrentProfilerInfo::NumModules);
                const size_t subSlot = static_cast<size_t>(i % 15);
                (void)concurrentCache.IsManaged(modules[modIdx].SubSlotAddress(subSlot) + 0x20);

                auto unmapped = concurrentCache.IsManaged(unmappedIp);
                if (unmapped.has_value() && unmapped.value()) {
                    invariantViolations.fetch_add(1, std::memory_order_relaxed);
                }
            }
        });
    }

    // Readers 3 & 4: Symbolizer path (GetFunctionInfo) + concurrent R2R lazy backfill
    for (int r = 0; r < 2; ++r) {
        threads.emplace_back([&, r]() {
            waitForStart();
            for (int i = 0; i < ReaderIterations; ++i) {
                validateFunctionInfo(concurrentCache.GetFunctionInfo(page0Ip));
                validateFunctionInfo(concurrentCache.GetFunctionInfo(page1Ip));
                validateFunctionInfo(concurrentCache.GetFunctionInfo(page2Ip));

                const size_t growIdx = static_cast<size_t>((i + r * 13) % NumGrowingFunctions);
                const uintptr_t tier1ColdIp = growingBase + (growIdx * LockFreeConcurrentProfilerInfo::GrowingStride) + 0x10420;
                validateFunctionInfo(concurrentCache.GetFunctionInfo(tier1ColdIp));

                // Probe sub-slots 0..14 (even = normal R2R range backfill, odd = P/Invoke [ip, ip] point-range backfill)
                const size_t modIdx = static_cast<size_t>((i + r * 5) % LockFreeConcurrentProfilerInfo::NumModules);
                const size_t subSlot = static_cast<size_t>((i + r) % 15);
                validateFunctionInfo(concurrentCache.GetFunctionInfo(modules[modIdx].SubSlotAddress(subSlot) + 0x20));

                auto unmapped = concurrentCache.GetFunctionInfo(unmappedIp);
                if (!unmapped.has_value() || unmapped->FunctionId != ManagedCodeCache::InvalidFunctionId || unmapped->IsDynamic) {
                    invariantViolations.fetch_add(1, std::memory_order_relaxed);
                }
            }
        });
    }

    go.store(true, std::memory_order_release);
    for (auto& th : threads) {
        th.join();
    }

    EXPECT_EQ(0u, invariantViolations.load()) << "Observed torn FunctionInfo or invalid concurrent lookup result";

    // Post-join consistency check 1: Pages 0..2 must reflect a single consistent winner
    auto page1Winner = concurrentCache.GetFunctionInfo(page1Ip);
    ASSERT_TRUE(page1Winner.has_value());
    ASSERT_NE(ManagedCodeCache::InvalidFunctionId, page1Winner->FunctionId);
    if (!page1Winner->IsDynamic) {
        EXPECT_EQ(page1Winner->FunctionId, concurrentCache.GetFunctionInfo(page0Ip)->FunctionId);
        EXPECT_EQ(page1Winner->FunctionId, concurrentCache.GetFunctionInfo(page2Ip)->FunctionId);
    } else {
        EXPECT_EQ(ManagedCodeCache::InvalidFunctionId, concurrentCache.GetFunctionInfo(page0Ip)->FunctionId);
        EXPECT_EQ(ManagedCodeCache::InvalidFunctionId, concurrentCache.GetFunctionInfo(page2Ip)->FunctionId);
    }

    // Post-join consistency check 2: All Tier 0 & Tier 1 hot/cold extents in Band 3 are present
    for (size_t i = 0; i < NumGrowingFunctions; ++i) {
        const auto expectedFuncId = static_cast<FunctionID>(300000 + (i * 2));
        const uintptr_t base = growingBase + (i * LockFreeConcurrentProfilerInfo::GrowingStride);
        EXPECT_EQ(expectedFuncId, concurrentCache.GetFunctionInfo(base + 0x20)->FunctionId);
        EXPECT_EQ(expectedFuncId, concurrentCache.GetFunctionInfo(base + 0x10020)->FunctionId);
        EXPECT_EQ(expectedFuncId, concurrentCache.GetFunctionInfo(base + 0x10420)->FunctionId);
    }

    // Post-join consistency check 3: Untouched sub-slot 15 reflects final loaded vs unloaded R2R module state
    for (size_t m = 0; m < LockFreeConcurrentProfilerInfo::NumModules; ++m) {
        const uintptr_t untouchedR2rIp = modules[m].SubSlotAddress(15) + 0x20;
        if ((m % 2) == 0) {
            EXPECT_TRUE(concurrentCache.IsManaged(untouchedR2rIp).value_or(false));
            const auto expectedFuncId = static_cast<FunctionID>(400000 + (m * 32) + (15 * 2));
            auto info = concurrentCache.GetFunctionInfo(untouchedR2rIp);
            ASSERT_TRUE(info.has_value());
            EXPECT_EQ(expectedFuncId, info->FunctionId);
            EXPECT_FALSE(info->IsDynamic);
        } else {
            EXPECT_FALSE(concurrentCache.IsManaged(untouchedR2rIp).value_or(true));
            auto info = concurrentCache.GetFunctionInfo(untouchedR2rIp);
            ASSERT_TRUE(info.has_value());
            EXPECT_EQ(ManagedCodeCache::InvalidFunctionId, info->FunctionId);
        }
    }
}
