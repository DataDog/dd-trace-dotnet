// Unless explicitly stated otherwise all files in this repository are licensed under the Apache 2 License.
// This product includes software developed at Datadog (https://www.datadoghq.com/). Copyright 2022 Datadog, Inc.

#include "gtest/gtest.h"
#include "gmock/gmock.h"
#include "CorProfilerArray.h"
#include "CounterMetric.h"
#include "ManagedCodeCache.h"
#include "MetricsRegistry.h"
#include "MockProfilerInfo.h"

#include <algorithm>
#include <chrono>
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
    MockProfilerInfo* mockProfiler;
    MetricsRegistry metricsRegistry;
    std::unique_ptr<ManagedCodeCache> cache;

    void SetUp() override {
        mockProfiler = new MockProfilerInfo();
        cache = std::make_unique<ManagedCodeCache>(mockProfiler, metricsRegistry);
        cache->Initialize();
    }

    void TearDown() override {
        cache.reset();
        mockProfiler->Release();
        mockProfiler = nullptr;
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
    auto info4Cache = std::make_unique<ManagedCodeCache>(static_cast<ICorProfilerInfo4*>(mockProfiler), metricsRegistry);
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
