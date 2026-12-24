// Unless explicitly stated otherwise all files in this repository are licensed under the Apache 2 License.
// This product includes software developed at Datadog (https://www.datadoghq.com/). Copyright 2022 Datadog, Inc.

#include "gtest/gtest.h"
#include "gmock/gmock.h"

#include "FakeMetaDataImport.h"
#include "FrameStore.h"
#include "ManagedCodeCache.h"
#include "MetricsRegistry.h"
#include "MockProfilerInfo.h"

#include <memory>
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
    testing::NiceMock<MockProfilerInfo> mockProfiler;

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
    testing::NiceMock<MockProfilerInfo> mockProfiler;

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
    testing::StrictMock<MockProfilerInfo> mockProfiler;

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

// ParseElementType keeps the bounds of an array in 32-entry stack buffers (the CLR limit)
// and switches to the heap above it. Parse an `int` array of the given rank where every
// dimension has its own size and a lower bound of 1, to check that all the bounds are read.
static void CheckArrayBoundsAreParsed(ULONG rank)
{
    ASSERT_LT(rank, 0x80u) << "values must fit in a 1-byte compressed integer";

    std::vector<COR_SIGNATURE> signature = {ELEMENT_TYPE_ARRAY, ELEMENT_TYPE_I4, (COR_SIGNATURE)rank};
    std::string expected = "int[";
    signature.push_back((COR_SIGNATURE)rank); // number of sizes
    for (ULONG i = 0; i < rank; i++)
    {
        signature.push_back((COR_SIGNATURE)(i + 1)); // size
        expected += "1..." + std::to_string(i + 1) + (i < rank - 1 ? "," : "]");
    }
    signature.push_back((COR_SIGNATURE)rank); // number of lower bounds
    for (ULONG i = 0; i < rank; i++)
    {
        signature.push_back(0x02); // lower bound 1 (compressed signed integer)
    }

    testing::NiceMock<MockProfilerInfo> mockProfiler;
    FrameStore frameStore(&mockProfiler, nullptr, nullptr, nullptr);
    std::vector<std::string> classTypeArgs;
    ULONG elementType = 0;
    std::stringstream builder;

    auto end = frameStore.ParseElementType(nullptr, signature.data(), classTypeArgs, nullptr, &elementType, builder, nullptr);

    EXPECT_EQ(ELEMENT_TYPE_ARRAY, elementType);
    EXPECT_EQ(signature.data() + signature.size(), end);
    EXPECT_EQ(expected, builder.str());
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
    FrameStore frameStore(&mockProfiler, nullptr, nullptr, nullptr);
    std::vector<std::string> classTypeArgs;
    ULONG elementType = 0;
    std::stringstream builder;

    auto end = frameStore.ParseElementType(nullptr, signature.data(), classTypeArgs, nullptr, &elementType, builder, nullptr);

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

// Decodes one element type of a signature blob through FrameStore::ParseElementType.
// Returns the pointer returned by ParseElementType; the decoded text goes to output.
static PCCOR_SIGNATURE ParseSignature(std::vector<COR_SIGNATURE> const& signature, ULONG& elementType, std::string& output)
{
    testing::NiceMock<MockProfilerInfo> mockProfiler;
    FrameStore frameStore(&mockProfiler, nullptr, nullptr, nullptr);

    std::vector<std::string> classTypeArgs;
    mdToken typeToken = mdTokenNil;
    std::stringstream builder;

    auto end = frameStore.ParseElementType(nullptr, signature.data(), classTypeArgs, nullptr, &elementType, builder, &typeToken);
    output = builder.str();
    return end;
}

// Decodes a real ELEMENT_TYPE_ARRAY signature (ECMA-335 II.23.2.13) through FrameStore::ParseElementType.
// The whole blob must be consumed.
static std::string ParseArraySignature(std::vector<COR_SIGNATURE> const& signature)
{
    ULONG elementType = 0;
    std::string output;
    auto end = ParseSignature(signature, elementType, output);

    EXPECT_EQ(ELEMENT_TYPE_ARRAY, elementType);
    EXPECT_EQ(signature.data() + signature.size(), end);
    return output;
}

// Blob layout: ELEMENT_TYPE_ARRAY, element type, rank, numSizes, sizes..., numLoBounds, loBounds...
// Sizes are compressed unsigned integers, lower bounds are compressed signed integers:
//   0 -> 0x00, 1 -> 0x02, -1 -> 0x7F, -64 -> 0x01, 64 -> 0x80 0x80, -65 -> 0xBF 0x7F
TEST(FrameStoreTest, ParseElementType_Array_NoSizesNoBounds)
{
    EXPECT_EQ("int[,]", ParseArraySignature({ELEMENT_TYPE_ARRAY, ELEMENT_TYPE_I4, 2, 0, 0}));
}

TEST(FrameStoreTest, ParseElementType_Array_ZeroLowerBounds)
{
    // what the C# compiler emits for int[,]
    EXPECT_EQ("int[,]", ParseArraySignature({ELEMENT_TYPE_ARRAY, ELEMENT_TYPE_I4, 2, 0, 2, 0x00, 0x00}));
}

TEST(FrameStoreTest, ParseElementType_Array_SizesOnly)
{
    EXPECT_EQ("int[5,5]", ParseArraySignature({ELEMENT_TYPE_ARRAY, ELEMENT_TYPE_I4, 2, 2, 5, 5, 0}));
}

TEST(FrameStoreTest, ParseElementType_Array_PositiveLowerBound)
{
    EXPECT_EQ("int[1...5]", ParseArraySignature({ELEMENT_TYPE_ARRAY, ELEMENT_TYPE_I4, 1, 1, 5, 1, 0x02}));
    EXPECT_EQ("int[1...]", ParseArraySignature({ELEMENT_TYPE_ARRAY, ELEMENT_TYPE_I4, 1, 0, 1, 0x02}));
}

TEST(FrameStoreTest, ParseElementType_Array_NegativeLowerBound)
{
    EXPECT_EQ("int[-1...1]", ParseArraySignature({ELEMENT_TYPE_ARRAY, ELEMENT_TYPE_I4, 1, 1, 3, 1, 0x7F}));
    EXPECT_EQ("int[-64...-62]", ParseArraySignature({ELEMENT_TYPE_ARRAY, ELEMENT_TYPE_I4, 1, 1, 3, 1, 0x01}));
}

TEST(FrameStoreTest, ParseElementType_Array_TwoByteLowerBound)
{
    EXPECT_EQ("int[64...]", ParseArraySignature({ELEMENT_TYPE_ARRAY, ELEMENT_TYPE_I4, 1, 0, 1, 0x80, 0x80}));
    EXPECT_EQ("int[-65...-65]", ParseArraySignature({ELEMENT_TYPE_ARRAY, ELEMENT_TYPE_I4, 1, 1, 1, 1, 0xBF, 0x7F}));
}

TEST(FrameStoreTest, ParseElementType_Array_MultiDimensionWithMissingSizesAndBounds)
{
    // rank 3, one size (2), two lower bounds (-1, 1): the last dimension has neither
    EXPECT_EQ("int[-1...0,1...,]", ParseArraySignature({ELEMENT_TYPE_ARRAY, ELEMENT_TYPE_I4, 3, 1, 2, 2, 0x7F, 0x02}));
}

TEST(FrameStoreTest, ParseElementType_Array_ExplicitZeroSize)
{
    // an encoded size of 0 is shown, unlike a missing size
    EXPECT_EQ("int[0]", ParseArraySignature({ELEMENT_TYPE_ARRAY, ELEMENT_TYPE_I4, 1, 1, 0, 0}));
    EXPECT_EQ("int[1...0]", ParseArraySignature({ELEMENT_TYPE_ARRAY, ELEMENT_TYPE_I4, 1, 1, 0, 1, 0x02}));
    EXPECT_EQ("int[0,]", ParseArraySignature({ELEMENT_TYPE_ARRAY, ELEMENT_TYPE_I4, 2, 1, 0, 0}));
}

TEST(FrameStoreTest, ParseElementType_Array_MalformedLowerBound_ReturnsNull)
{
    // 0xFF is not a valid compressed integer
    ULONG elementType = 0;
    std::string output;
    auto end = ParseSignature({ELEMENT_TYPE_ARRAY, ELEMENT_TYPE_I4, 2, 0, 2, 0xFF, 0x00}, elementType, output);

    EXPECT_EQ(nullptr, end);
    EXPECT_EQ(ELEMENT_TYPE_ARRAY, elementType);
    EXPECT_EQ("int[?]", output);
}

// The other malformed shapes also stop the parsing: the bytes left in the shape are not read
static void CheckMalformedArrayShapeReturnsNull(std::vector<COR_SIGNATURE> const& signature)
{
    ULONG elementType = 0;
    std::string output;
    auto end = ParseSignature(signature, elementType, output);

    EXPECT_EQ(nullptr, end);
    EXPECT_EQ(ELEMENT_TYPE_ARRAY, elementType);
    EXPECT_EQ("int[?]", output);
}

TEST(FrameStoreTest, ParseElementType_Array_ZeroRank_ReturnsNull)
{
    CheckMalformedArrayShapeReturnsNull({ELEMENT_TYPE_ARRAY, ELEMENT_TYPE_I4, 0, 0, 0});
}

TEST(FrameStoreTest, ParseElementType_Array_TooLargeRank_ReturnsNull)
{
    // rank 65536 (4-byte compressed integer)
    CheckMalformedArrayShapeReturnsNull({ELEMENT_TYPE_ARRAY, ELEMENT_TYPE_I4, 0xC0, 0x01, 0x00, 0x00, 0, 0});
}

TEST(FrameStoreTest, ParseElementType_Array_MoreSizesThanRank_ReturnsNull)
{
    CheckMalformedArrayShapeReturnsNull({ELEMENT_TYPE_ARRAY, ELEMENT_TYPE_I4, 1, 2, 5, 5, 0});
}

TEST(FrameStoreTest, ParseElementType_Array_MoreLowerBoundsThanRank_ReturnsNull)
{
    CheckMalformedArrayShapeReturnsNull({ELEMENT_TYPE_ARRAY, ELEMENT_TYPE_I4, 1, 0, 2, 0, 0});
}

TEST(FrameStoreTest, ParseElementType_Array_MalformedLowerBound_PropagatesThroughEnclosingTypes)
{
    ULONG elementType = 0;
    std::string output;

    // int[?][]: the enclosing SZARRAY does not append its suffix
    EXPECT_EQ(nullptr, ParseSignature({ELEMENT_TYPE_SZARRAY, ELEMENT_TYPE_ARRAY, ELEMENT_TYPE_I4, 1, 0, 1, 0xFF}, elementType, output));
    EXPECT_EQ("int[?]", output);

    // array of arrays: the enclosing ARRAY does not read its rank from the rejected byte
    EXPECT_EQ(nullptr, ParseSignature({ELEMENT_TYPE_ARRAY, ELEMENT_TYPE_ARRAY, ELEMENT_TYPE_I4, 1, 0, 1, 0xFF, 1, 0, 0}, elementType, output));
    EXPECT_EQ("int[?]", output);

    // by-ref parameter
    EXPECT_EQ(nullptr, ParseSignature({ELEMENT_TYPE_BYREF, ELEMENT_TYPE_ARRAY, ELEMENT_TYPE_I4, 1, 0, 1, 0xFF}, elementType, output));
    EXPECT_EQ("int[?]", output);
}

// Decodes the parameters of a method through FrameStore::GetMethodSignature. The blob is the
// method signature (ECMA-335 II.23.2.1): calling convention, parameter count, return type, parameters.
static std::string GetMethodSignature(std::vector<COR_SIGNATURE> const& signature, ULONG& processedParameters)
{
    testing::NiceMock<MockProfilerInfo> mockProfiler;
    FrameStore frameStore(&mockProfiler, nullptr, nullptr, nullptr);
    FakeMetaDataImport metadata;
    metadata.Signature = signature;

    auto result = frameStore.GetMethodSignature(&mockProfiler, &metadata, mdTypeDefNil, 0, mdtMethodDef | 1);
    processedParameters = metadata.GetParamPropsCalls;
    return result;
}

TEST(FrameStoreTest, GetMethodSignature_ArrayParameters)
{
    // void M(int[1...5] a, int b)
    ULONG processed = 0;
    EXPECT_EQ("(int[1...5] a, int b)",
              GetMethodSignature({IMAGE_CEE_CS_CALLCONV_DEFAULT, 2, ELEMENT_TYPE_VOID,
                                  ELEMENT_TYPE_ARRAY, ELEMENT_TYPE_I4, 1, 1, 5, 1, 0x02,
                                  ELEMENT_TYPE_I4},
                                 processed));
    EXPECT_EQ(2u, processed);
}

TEST(FrameStoreTest, GetMethodSignature_MalformedReturnType_ReturnsUnknown)
{
    // int[?] M(): without the check, the empty parameter list "()" would be returned
    ULONG processed = 0;
    EXPECT_EQ("(?)",
              GetMethodSignature({IMAGE_CEE_CS_CALLCONV_DEFAULT, 0,
                                  ELEMENT_TYPE_ARRAY, ELEMENT_TYPE_I4, 1, 0, 1, 0xFF},
                                 processed));
    EXPECT_EQ(0u, processed);
}

TEST(FrameStoreTest, GetMethodSignature_MalformedParameter_StopsAndReturnsUnknown)
{
    // void M(int[?] a, int b): the second parameter cannot be located, so it is not processed
    // and no partial signature is returned
    ULONG processed = 0;
    EXPECT_EQ("(?)",
              GetMethodSignature({IMAGE_CEE_CS_CALLCONV_DEFAULT, 2, ELEMENT_TYPE_VOID,
                                  ELEMENT_TYPE_ARRAY, ELEMENT_TYPE_I4, 1, 0, 1, 0xFF,
                                  ELEMENT_TYPE_I4},
                                 processed));
    EXPECT_EQ(1u, processed);
}
