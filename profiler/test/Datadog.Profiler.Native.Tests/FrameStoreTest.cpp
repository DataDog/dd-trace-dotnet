// Unless explicitly stated otherwise all files in this repository are licensed under the Apache 2 License.
// This product includes software developed at Datadog (https://www.datadoghq.com/). Copyright 2022 Datadog, Inc.

#include "gtest/gtest.h"
#include "gmock/gmock.h"

#include "CoreLibMockProfilerInfo.h"
#include "FrameStore.h"
#include "ManagedCodeCache.h"
#include "ManagedFrameRepository.h"
#include "MetricsRegistry.h"
#include "MockMetadataImport.h"
#include "MockProfilerInfo.h"

#include <algorithm>
#include <atomic>
#include <chrono>
#include <condition_variable>
#include <cstring>
#include <future>
#include <memory>
#include <mutex>
#include <sstream>
#include <string>
#include <vector>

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

// Example.Container.Apply<Example.Item>(Example.Item value)
class MethodMetadata : public MockMetadataImport
{
public:
    STDMETHOD(GetMethodProps)(mdMethodDef, mdTypeDef* type, LPWSTR name, ULONG, ULONG* length,
                              DWORD*, PCCOR_SIGNATURE* signature, ULONG* size, ULONG*, DWORD*) override
    {
        static const COR_SIGNATURE blob[] = {IMAGE_CEE_CS_CALLCONV_GENERIC, 1, 1, ELEMENT_TYPE_VOID, ELEMENT_TYPE_MVAR, 0};
        if (signature != nullptr)
        {
            *signature = blob;
            *size = sizeof(blob);
            return S_OK;
        }
        if (type != nullptr) *type = 10;
        return CopyName(WStr("Apply"), name, length);
    }

    STDMETHOD(GetTypeDefProps)(mdTypeDef type, LPWSTR name, ULONG, ULONG* length, DWORD*, mdToken*) override
    {
        if (type == 30) return CopyName(WStr("System.__Canon"), name, length);
        return type == 10 ? CopyName(WStr("Example.Container"), name, length) : CopyName(WStr("Example.Item"), name, length);
    }

    STDMETHOD(EnumParams)(HCORENUM*, mdMethodDef, mdParamDef params[], ULONG, ULONG* count) override
    {
        *count = 1;
        params[0] = 1;
        return S_OK;
    }

    STDMETHOD(GetParamProps)(mdParamDef, mdMethodDef*, ULONG*, LPWSTR name, ULONG, ULONG* length,
                             DWORD*, DWORD*, UVCP_CONSTANT*, ULONG*) override
    {
        return CopyName(WStr("value"), name, length);
    }

private:
    template <size_t N>
    static HRESULT CopyName(const WCHAR (&text)[N], LPWSTR name, ULONG* length)
    {
        *length = static_cast<ULONG>(N);
        if (name != nullptr) std::memcpy(name, text, sizeof(text));
        return S_OK;
    }
};

class MethodProfiler : public CoreLibMockProfilerInfo
{
public:
    MethodMetadata Metadata;
    std::atomic<int> FunctionQueries{0};
    ULONG32 NameArgumentCount = 1;
    HRESULT SignatureResult = S_OK;
    ULONG32 SignatureArgumentCount = 1;

    STDMETHOD(GetFunctionInfo2)(FunctionID, COR_PRF_FRAME_INFO, ClassID* type, ModuleID* module, mdToken* token,
                                ULONG32, ULONG32* count, ClassID args[]) override
    {
        FunctionQueries++;
        if (type != nullptr) *type = 10;
        if (module != nullptr) *module = 1;
        if (token != nullptr) *token = 42;
        if (args == nullptr)
        {
            *count = 1;
            return S_OK;
        }
        args[0] = 20;
        // Only the signature lookup requests the declaring type together with the arguments.
        *count = type == nullptr ? NameArgumentCount : SignatureArgumentCount;
        return type == nullptr ? S_OK : SignatureResult;
    }

    STDMETHOD(GetClassIDInfo)(ClassID id, ModuleID* module, mdTypeDef* token) override
    {
        *module = 1;
        *token = static_cast<mdTypeDef>(id);
        return S_OK;
    }

    STDMETHOD(GetClassIDInfo2)(ClassID, ModuleID*, mdTypeDef*, ClassID*, ULONG32, ULONG32* count, ClassID[]) override
    {
        *count = 0;
        return S_OK;
    }

    STDMETHOD(GetModuleMetaData)(ModuleID, DWORD, REFIID, IUnknown** result) override
    {
        *result = &Metadata;
        return S_OK;
    }
};

class DebugFiles : public IDebugInfoStore
{
public:
    std::string File = "/src/Container.cs";
    MOCK_METHOD(SymbolDebugInfo, Get, (ModuleID, mdMethodDef), (override));
    size_t GetMemorySize() const override { return 0; }
    void LogMemoryBreakdown() const override {}
};

} // namespace

TEST(FrameStoreTest, MissingMethodArgumentUsesPlaceholderWithoutClrLookup)
{
    struct NoTypeLookup : MockProfilerInfo
    {
        STDMETHOD(IsArrayClass)(ClassID, CorElementType*, ClassID*, ULONG*) override
        {
            ADD_FAILURE() << "Missing method arguments must not trigger a CLR type lookup";
            return E_FAIL;
        }
    } profiler;
    ManagedFrameRepository frames(&profiler, nullptr);
    std::vector<std::string> classArgs;
    auto check = [&](COR_SIGNATURE index, shared::span<const ClassID> args, const char* expected) {
        const COR_SIGNATURE signature[] = {ELEMENT_TYPE_MVAR, index};
        ULONG elementType = 0;
        std::stringstream builder;
        auto end = frames.ParseElementType(nullptr, signature, classArgs, args, &elementType, builder, nullptr);
        EXPECT_EQ(signature + 2, end);
        EXPECT_EQ(ELEMENT_TYPE_MVAR, elementType);
        EXPECT_EQ(expected, builder.str());
    };
    const ClassID args[] = {42, 0};
    check(0, {}, "M0");
    check(2, args, "M2");
    check(1, args, "M1");
}

TEST(FrameStoreTest, NestedMethodArgumentsPreserveTypeAndCanonNames)
{
    MethodProfiler profiler;
    profiler.AddModule(1, WStr("ExampleAssembly"));
    ManagedFrameRepository frames(&profiler, nullptr);
    std::vector<std::string> classArgs;
    const ClassID args[] = {20, 30};
    const COR_SIGNATURE signature[] = {ELEMENT_TYPE_SZARRAY, ELEMENT_TYPE_MVAR, 0, ELEMENT_TYPE_MVAR, 1};
    ULONG elementType = 0;
    std::stringstream builder;
    auto next = frames.ParseElementType(nullptr, signature, classArgs, args, &elementType, builder, nullptr);
    ASSERT_EQ(signature + 3, next);
    EXPECT_EQ("Example.Item[]", builder.str());
    builder.str("");
    EXPECT_EQ(signature + 5, frames.ParseElementType(nullptr, next, classArgs, args, &elementType, builder, nullptr));
    EXPECT_EQ("T1", builder.str());
}

TEST(FrameStoreTest, MissingMethodArgumentInGenericArrayPreservesPlaceholderWithoutClrLookup)
{
    struct DictionaryMetadata : MockMetadataImport
    {
        STDMETHOD(GetTypeRefProps)(mdTypeRef, mdToken*, LPWSTR name, ULONG capacity, ULONG* length) override
        {
            const WCHAR typeName[] = WStr("Dictionary`2");
            if (capacity < std::size(typeName)) return E_FAIL;
            std::memcpy(name, typeName, sizeof(typeName));
            *length = static_cast<ULONG>(std::size(typeName));
            return S_OK;
        }
    } metadata;
    struct NoTypeLookup : MockProfilerInfo
    {
        STDMETHOD(IsArrayClass)(ClassID, CorElementType*, ClassID*, ULONG*) override
        {
            ADD_FAILURE() << "Missing method arguments must not trigger a CLR type lookup";
            return E_FAIL;
        }
    } profiler;
    ManagedFrameRepository frames(&profiler, nullptr);
    std::vector<std::string> classArgs;
    const ClassID args[] = {42};
    const COR_SIGNATURE signature[] = {
        ELEMENT_TYPE_GENERICINST, ELEMENT_TYPE_CLASS, 0x05, // TypeRef row 1 (Dictionary`2)
        2, ELEMENT_TYPE_I4, ELEMENT_TYPE_SZARRAY, ELEMENT_TYPE_MVAR, 1};
    ULONG elementType = 0;
    std::stringstream builder;

    auto end = frames.ParseElementType(&metadata, signature, classArgs, args, &elementType, builder, nullptr);

    EXPECT_EQ(ELEMENT_TYPE_GENERICINST, elementType);
    EXPECT_EQ(std::end(signature), end);
    EXPECT_EQ("Dictionary<int, M1[]>", builder.str());
}

TEST(FrameStoreTest, InvalidSignatureArgumentsUsePlaceholder)
{
    MethodProfiler profiler;
    profiler.AddModule(1, WStr("ExampleAssembly"));
    DebugFiles debug;
    EXPECT_CALL(debug, Get(1, 42)).Times(3).WillRepeatedly(Return(SymbolDebugInfo{debug.File, 37}));
    ManagedFrameRepository frames(&profiler, &debug);
    const auto expected = "|lm:ExampleAssembly |ns:Example |ct:Container |cg: |fn:Apply |fg:<Example.Item> |sg:(M0 value)";
    profiler.SignatureResult = E_FAIL;
    EXPECT_EQ(expected, frames.GetManagedFrame(1).Frame);
    profiler.SignatureResult = S_OK;
    profiler.SignatureArgumentCount = 0;
    EXPECT_EQ(expected, frames.GetManagedFrame(2).Frame);
    profiler.SignatureArgumentCount = 2;
    EXPECT_EQ(expected, frames.GetManagedFrame(3).Frame);
}

TEST(FrameStoreTest, InconsistentMethodArgumentCountStopsBeforeFormatting)
{
    MethodProfiler profiler;
    StrictMock<DebugFiles> debug;
    ManagedFrameRepository frames(&profiler, &debug);
    profiler.NameArgumentCount = 0;
    EXPECT_EQ(UnknownManagedFrameText, frames.GetManagedFrame(1).Frame);
    profiler.NameArgumentCount = 2;
    EXPECT_EQ(UnknownManagedFrameText, frames.GetManagedFrame(2).Frame);
    EXPECT_EQ(0u, frames.ComputeMemoryStats().methodsCount);
}

TEST(FrameStoreTest, ManagedFrameAndTypeViewsSurviveRepeatedLookupsAndMapGrowth)
{
    MethodProfiler profiler;
    profiler.AddModule(1, WStr("ExampleAssembly"));
    DebugFiles debug;
    EXPECT_CALL(debug, Get(1, 42)).WillRepeatedly(Return(SymbolDebugInfo{debug.File, 37}));
    EXPECT_CALL(profiler, GetFunctionFromIP(_, _)).WillOnce(DoAll(SetArgPointee<1>(1), Return(S_OK)));
    EXPECT_CALL(profiler, GetCodeInfo2(1, _, _, _)).WillOnce([](FunctionID, ULONG32, ULONG32* count, COR_PRF_CODE_INFO code[]) {
        *count = 1;
        code[0] = {0x10000, 64};
        return S_OK;
    });

    MetricsRegistry metrics;
    ManagedCodeCache cache(static_cast<ICorProfilerInfo4*>(&profiler), metrics);
    ASSERT_TRUE(cache.Initialize());
    cache.AddFunction(1, false);
    ManagedFrameRepository frames(&profiler, &debug);
    FrameStore direct(&profiler, &frames, nullptr);
    FrameStore cached(&profiler, &frames, &cache);
    const auto initialSize = direct.GetMemorySize();
    const auto initialManagedSize = frames.GetMemorySize();
    EXPECT_EQ(sizeof(FrameStore) + initialManagedSize, initialSize);

    auto [resolved, first] = direct.GetFrame(0x10001);
    ASSERT_TRUE(resolved);
    std::string fullName;
    std::string_view shortName;
    ASSERT_TRUE(direct.GetTypeName(20, fullName));
    ASSERT_TRUE(direct.GetTypeName(20, shortName));
    EXPECT_EQ("Example.Item", fullName);

    for (FunctionID id = 100; id < 612; id++)
    {
        frames.GetManagedFrame(id);
        std::string_view other;
        ASSERT_TRUE(direct.GetTypeName(id, other));
    }

    auto queries = profiler.FunctionQueries.load();
    auto [found, again] = cached.GetFrame(0x10001);
    ASSERT_TRUE(found);
    EXPECT_EQ(queries, profiler.FunctionQueries.load());
    EXPECT_EQ(first.ModuleName.data(), again.ModuleName.data());
    EXPECT_EQ(first.Frame.data(), again.Frame.data());
    EXPECT_EQ("ExampleAssembly", first.ModuleName);
    EXPECT_EQ("|lm:ExampleAssembly |ns:Example |ct:Container |cg: |fn:Apply |fg:<Example.Item> |sg:(Example.Item value)", first.Frame);
    EXPECT_EQ(debug.File.data(), first.Filename.data());
    EXPECT_EQ(37u, first.StartLine);
    std::string_view repeated;
    ASSERT_TRUE(cached.GetTypeName(20, repeated));
    EXPECT_EQ(shortName.data(), repeated.data());
    EXPECT_EQ("Item", shortName);
    const auto stats = frames.ComputeMemoryStats();
    EXPECT_EQ(sizeof(ManagedFrameRepository), stats.baseSize);
    EXPECT_EQ(stats.GetTotal(), frames.GetMemorySize());
    EXPECT_EQ(sizeof(FrameStore) + frames.GetMemorySize(), cached.GetMemorySize());
    EXPECT_EQ(frames.GetMemorySize() - initialManagedSize, direct.GetMemorySize() - initialSize);
}

TEST(FrameStoreTest, ConcurrentFirstLookupsReturnAndCountOnlyTheStoredFrame)
{
    MethodProfiler profiler;
    profiler.AddModule(1, WStr("ExampleAssembly"));
    DebugFiles debug;
    std::mutex mutex;
    std::condition_variable ready;
    int arrived = 0;
    // Both lookups must get past metadata and into the debug store before either inserts.
    EXPECT_CALL(debug, Get(1, 42)).Times(2).WillRepeatedly([&](ModuleID, mdMethodDef) {
        std::unique_lock lock(mutex);
        ++arrived;
        ready.notify_all();
        EXPECT_TRUE(ready.wait_for(lock, std::chrono::seconds(5), [&] { return arrived == 2; }));
        return SymbolDebugInfo{debug.File, 37};
    });
    ManagedFrameRepository frames(&profiler, &debug);
    auto other = std::async(std::launch::async, [&] { return frames.GetManagedFrame(1); });
    auto first = frames.GetManagedFrame(1);
    auto second = other.get();
    EXPECT_EQ(first.Frame.data(), second.Frame.data());
    EXPECT_EQ(first.ModuleName.data(), second.ModuleName.data());
    EXPECT_EQ(first.Frame.data(), frames.GetManagedFrame(1).Frame.data());
    auto stats = frames.ComputeMemoryStats();
    EXPECT_EQ(1u, stats.methodsCount);
    EXPECT_EQ(stats.GetTotal(), frames.GetMemorySize());
}

TEST(FrameStoreTest, FailedFunctionLookupKeepsUnknownManagedFrameWithoutCachingIt)
{
    MockProfilerInfo profiler;
    EXPECT_CALL(profiler, GetFunctionFromIP(_, _)).WillOnce(DoAll(SetArgPointee<1>(1), Return(S_OK)));
    ManagedFrameRepository frames(&profiler, nullptr);
    FrameStore store(&profiler, &frames, nullptr);

    auto [resolved, frame] = store.GetFrame(0x10001);
    EXPECT_TRUE(resolved);
    EXPECT_EQ("Unknown-Assembly", frame.ModuleName);
    EXPECT_EQ(UnknownManagedFrameText, frame.Frame);
    EXPECT_TRUE(frame.Filename.empty());
    EXPECT_EQ(0u, frame.StartLine);
    EXPECT_EQ(0u, frames.ComputeMemoryStats().methodsCount);
}

TEST(FrameStoreTest, MissingAssemblyCachesTheMethodWithUnknownType)
{
    MethodProfiler profiler; // No module registered.
    StrictMock<DebugFiles> debug;
    ManagedFrameRepository frames(&profiler, &debug);

    auto first = frames.GetManagedFrame(1);
    EXPECT_EQ("Unknown-Assembly", first.ModuleName);
    // The unknown type prefix already ends in a space, so there are two before |fn.
    EXPECT_EQ("|lm:Unknown-Assembly |ns: |ct:Unknown-Type |cg:  |fn:Apply |fg:<Example.Item> |sg:(M0 value)", first.Frame);
    EXPECT_TRUE(first.Filename.empty());
    EXPECT_EQ(0u, first.StartLine);
    auto queries = profiler.FunctionQueries.load();
    EXPECT_EQ(first.Frame.data(), frames.GetManagedFrame(1).Frame.data());
    EXPECT_EQ(queries, profiler.FunctionQueries.load());
    EXPECT_EQ(frames.ComputeMemoryStats().GetTotal(), frames.GetMemorySize());
}

TEST(FrameStoreTest, LateMissingAssemblyDoesNotReplaceAnAlreadyResolvedFrame)
{
    struct BlockingProfiler : MethodProfiler
    {
        std::atomic<bool> FailNextAssemblyLookup{false};
        std::promise<void> Blocked;
        std::promise<void> Resume;

        STDMETHOD(GetAssemblyInfo)(AssemblyID id, ULONG size, ULONG* length, WCHAR name[], AppDomainID* domain, ModuleID* module) override
        {
            if (FailNextAssemblyLookup.exchange(false))
            {
                Blocked.set_value();
                EXPECT_EQ(std::future_status::ready, Resume.get_future().wait_for(std::chrono::seconds(5)));
                return E_FAIL;
            }
            return MethodProfiler::GetAssemblyInfo(id, size, length, name, domain, module);
        }
    } profiler;
    profiler.AddModule(1, WStr("ExampleAssembly"));
    DebugFiles debug;
    EXPECT_CALL(debug, Get(1, 42)).WillOnce(Return(SymbolDebugInfo{debug.File, 37}));
    ManagedFrameRepository frames(&profiler, &debug);

    // Prime the generic argument so the blocked assembly lookup is for the declaring type.
    std::string argument;
    ASSERT_TRUE(frames.GetTypeName(20, argument));
    profiler.FailNextAssemblyLookup = true;
    auto pending = std::async(std::launch::async, [&] { return frames.GetManagedFrame(1); });
    ASSERT_EQ(std::future_status::ready, profiler.Blocked.get_future().wait_for(std::chrono::seconds(5)));
    auto winner = frames.GetManagedFrame(1);
    auto size = frames.GetMemorySize();
    profiler.Resume.set_value();
    auto late = pending.get();

    EXPECT_EQ("ExampleAssembly", late.ModuleName);
    EXPECT_EQ("|lm:ExampleAssembly |ns:Example |ct:Container |cg: |fn:Apply |fg:<Example.Item> |sg:(Example.Item value)", late.Frame);
    EXPECT_EQ(winner.ModuleName.data(), late.ModuleName.data());
    EXPECT_EQ(winner.Frame.data(), late.Frame.data());
    EXPECT_EQ(debug.File.data(), winner.Filename.data());
    EXPECT_EQ(winner.Filename.data(), late.Filename.data());
    EXPECT_EQ(37u, winner.StartLine);
    EXPECT_EQ(winner.StartLine, late.StartLine);
    EXPECT_EQ(winner.Frame.data(), frames.GetManagedFrame(1).Frame.data());
    EXPECT_EQ(size, frames.GetMemorySize());
    EXPECT_EQ(1u, frames.ComputeMemoryStats().methodsCount);
}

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
    testing::NiceMock<MockProfilerInfo> mockProfiler;

    EXPECT_CALL(mockProfiler, GetFunctionFromIP(_, _))
        .WillRepeatedly(Return(E_FAIL));

    ManagedFrameRepository managedFrames(&mockProfiler, nullptr);
    FrameStore frameStore(&mockProfiler, &managedFrames, nullptr);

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
    testing::NiceMock<MockProfilerInfo> mockProfiler;

    // Empty cache => any IP resolves to InvalidFunctionId (there are no registered
    // JIT ranges and no R2R modules), which is exactly the "native IP" case.
    MetricsRegistry metricsRegistry;
    auto cache = std::make_unique<ManagedCodeCache>(&mockProfiler, metricsRegistry);
    cache->Initialize();

    ManagedFrameRepository managedFrames(&mockProfiler, nullptr);
    FrameStore frameStore(&mockProfiler, &managedFrames, cache.get());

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
    testing::NiceMock<MockProfilerInfo> mockProfiler;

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

    ManagedFrameRepository managedFrames(&mockProfiler, nullptr);
    FrameStore frameStore(&mockProfiler, &managedFrames, cache.get());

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
    testing::StrictMock<MockProfilerInfo> mockProfiler;

    // No call to GetFunctionFromIP is expected: the fake-IP branch short-circuits
    // before reaching the resolver. Setting a strict mock verifies this contract.
    EXPECT_CALL(mockProfiler, GetFunctionFromIP(_, _)).Times(0);

    ManagedFrameRepository managedFrames(&mockProfiler, nullptr);
    FrameStore frameStore(&mockProfiler, &managedFrames, nullptr);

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
    testing::NiceMock<MockProfilerInfo> mockProfiler;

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

    ManagedFrameRepository managedFrames(&mockProfiler, nullptr);
    FrameStore frameStore(&mockProfiler, &managedFrames, cache.get());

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

// ParseElementType keeps the bounds of an array in a 32-entry stack buffer (the CLR limit)
// and switches to the heap above it. Parse an `int` array of the given rank where every
// dimension has its own lower bound and size, to check that all the bounds are read.
static void CheckArrayBoundsAreParsed(ULONG rank)
{
    ASSERT_LT(rank, 0x80u) << "values must fit in a 1-byte compressed integer";

    std::vector<COR_SIGNATURE> signature = {ELEMENT_TYPE_ARRAY, ELEMENT_TYPE_I4, (COR_SIGNATURE)rank};
    signature.push_back((COR_SIGNATURE)rank); // number of sizes
    for (ULONG i = 0; i < rank; i++)
    {
        signature.push_back(1); // size
    }
    signature.push_back((COR_SIGNATURE)rank); // number of lower bounds
    for (ULONG i = 0; i < rank; i++)
    {
        signature.push_back((COR_SIGNATURE)(i + 1)); // lower bound
    }

    testing::NiceMock<MockProfilerInfo> mockProfiler;
    ManagedFrameRepository managedFrames(&mockProfiler, nullptr);
    std::vector<std::string> classTypeArgs;
    ULONG elementType = 0;
    std::stringstream builder;

    auto end = managedFrames.ParseElementType(nullptr, signature.data(), classTypeArgs, {}, &elementType, builder, nullptr);

    EXPECT_EQ(ELEMENT_TYPE_ARRAY, elementType);
    // Consuming the whole signature means every size and lower bound was read. The text is not
    // compared: only the shape is checked, the bounds format is fixed in a separate change.
    EXPECT_EQ(signature.data() + signature.size(), end);
    auto name = builder.str();
    EXPECT_EQ(0u, name.rfind("int[", 0));
    EXPECT_EQ(']', name.back());
    EXPECT_EQ(rank - 1, static_cast<ULONG>(std::count(name.begin(), name.end(), ',')));
}

TEST(FrameStoreTest, ParseElementType_ArrayRank32_UsesStackBuffer)
{
    CheckArrayBoundsAreParsed(32);
}

TEST(FrameStoreTest, ParseElementType_ArrayRank33_UsesHeapBuffer)
{
    CheckArrayBoundsAreParsed(33);
}

TEST(FrameStoreTest, ParseElementType_ArrayRank100_UsesHeapBuffer)
{
    CheckArrayBoundsAreParsed(100);
}

// The array shape is read after the nested element type is parsed: check that nested arrays
// (no sizes nor lower bounds) consume the whole signature and keep the dimensions in order.
static void CheckNestedArrayIsParsed(std::vector<COR_SIGNATURE> signature, ULONG expectedElementType, const std::string& expectedName)
{
    testing::NiceMock<MockProfilerInfo> mockProfiler;
    ManagedFrameRepository managedFrames(&mockProfiler, nullptr);
    std::vector<std::string> classTypeArgs;
    ULONG elementType = 0;
    std::stringstream builder;

    auto end = managedFrames.ParseElementType(nullptr, signature.data(), classTypeArgs, {}, &elementType, builder, nullptr);

    EXPECT_EQ(expectedElementType, elementType);
    EXPECT_EQ(signature.data() + signature.size(), end);
    EXPECT_EQ(expectedName, builder.str());
}

TEST(FrameStoreTest, ParseElementType_ArrayOfArray_ParsesBothShapes)
{
    // int[,] used as the element type of a rank 3 array
    CheckNestedArrayIsParsed(
        {ELEMENT_TYPE_ARRAY, ELEMENT_TYPE_ARRAY, ELEMENT_TYPE_I4, 2, 0, 0, 3, 0, 0},
        ELEMENT_TYPE_ARRAY,
        "int[,][,,]");
}

TEST(FrameStoreTest, ParseElementType_SzArrayOfArray_ParsesShape)
{
    // int[,] used as the element type of a single dimension array
    CheckNestedArrayIsParsed(
        {ELEMENT_TYPE_SZARRAY, ELEMENT_TYPE_ARRAY, ELEMENT_TYPE_I4, 2, 0, 0},
        ELEMENT_TYPE_SZARRAY,
        "int[,][]");
}
