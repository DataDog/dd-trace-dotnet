// Unless explicitly stated otherwise all files in this repository are licensed under the Apache 2 License.
// This product includes software developed at Datadog (https://www.datadoghq.com/). Copyright 2022 Datadog, Inc.

#pragma once

#include <algorithm>
#include <array>
#include <type_traits>
#include <vector>

#include "cor.h"
#include "corprof.h"

#include "shared/src/native-src/dd_span.hpp"

// HRESULT_FROM_WIN32(ERROR_INSUFFICIENT_BUFFER) = 0x8007007A
inline constexpr HRESULT InsufficientBufferHr = static_cast<HRESULT>(0x8007007A);
#ifdef _WINDOWS
static_assert(InsufficientBufferHr == HRESULT_FROM_WIN32(ERROR_INSUFFICIENT_BUFFER),
              "InsufficientBufferHr must match HRESULT_FROM_WIN32(ERROR_INSUFFICIENT_BUFFER)");
#endif

// Reads the items of an ICorProfilerInfo method that looks like:
//
//     HRESULT GetXxx(<args>, ULONG32 cItems, ULONG32* pcItems, T items[]);
//
// *pcItems is the number of items available, not the number written.
//
// Query() first calls the method with an inline buffer of InlineCapacity items, so that there is
// no allocation in the common case (this is used from the JIT callbacks, which are hot).
// If the runtime reports more items than the inline buffer holds (ERROR_INSUFFICIENT_BUFFER, or
// success with a larger count: both are handled), Query() calls the method once more with a heap
// buffer sized with the reported count. There is no retry loop: if items are added between the two
// calls, CoreCLR's GetNativeCodeStartAddresses fails again with ERROR_INSUFFICIENT_BUFFER, and that
// failure is returned (a success reporting more items than the retry buffer holds is also turned
// into ERROR_INSUFFICIENT_BUFFER). For the callers that register code ranges this is not a loss: a new native
// code version is reported by its own JIT/ReJIT callback.
//
// Usage:
//
//     CorProfilerArray<COR_PRF_CODE_INFO, 8> buffer;
//     auto codeInfos = buffer.Query([&](ULONG32 cItems, ULONG32* pcItems, COR_PRF_CODE_INFO* items) {
//         return info->GetCodeInfo4(start, cItems, pcItems, items);
//     });
//     if (FAILED(codeInfos.hr)) { ... }
//     for (const auto& codeInfo : codeInfos.items) { ... }
//
// The array object owns the memory: it can be reused for several queries (the heap buffer is kept),
// and the items of a result are valid until the next Query() or until the object is destroyed.
template <typename T, ULONG32 InlineCapacity>
class CorProfilerArray
{
    static_assert(InlineCapacity > 0, "InlineCapacity must be greater than 0");
    static_assert(std::is_trivially_copyable_v<T>, "T must be trivially copyable");

public:
    // What a caller sees: the HRESULT of the runtime call, and a read-only view of the items
    // (empty when the call failed).
    struct Result
    {
        HRESULT hr = S_OK;
        shared::span<const T> items;

        bool Succeeded() const
        {
            return SUCCEEDED(hr);
        }

        bool empty() const
        {
            return items.empty();
        }
    };

    CorProfilerArray() = default;
    CorProfilerArray(const CorProfilerArray&) = delete;
    CorProfilerArray& operator=(const CorProfilerArray&) = delete;

    // getter: HRESULT(ULONG32 cItems, ULONG32* pcItems, T* items)
    template <typename Getter>
    Result Query(Getter&& getter)
    {
        ULONG32 available = 0;
        HRESULT hr = getter(InlineCapacity, &available, _inlineItems.data());

        if (hr == InsufficientBufferHr || (SUCCEEDED(hr) && available > InlineCapacity))
        {
            if (available == 0)
            {
                // Insufficient buffer without a size: there is nothing to retry with
                return Failure(hr);
            }

            const ULONG32 requested = available;
            _heapItems.resize(requested);
            available = 0;
            hr = getter(requested, &available, _heapItems.data());
            if (FAILED(hr))
            {
                return Failure(hr);
            }

            if (available > requested) [[unlikely]]
            {
                // Not expected from CoreCLR (it fails with ERROR_INSUFFICIENT_BUFFER instead), but we
                // never want to read past the buffer, nor to return a partial list as a complete one
                return Failure(InsufficientBufferHr);
            }

            return Success(hr, _heapItems.data(), available);
        }

        if (FAILED(hr))
        {
            return Failure(hr);
        }

        // available <= InlineCapacity: larger counts are handled above
        return Success(hr, _inlineItems.data(), available);
    }

private:
    static Result Failure(HRESULT hr)
    {
        Result result;
        result.hr = hr;
        return result;
    }

    static Result Success(HRESULT hr, const T* items, ULONG32 count)
    {
        Result result;
        result.hr = hr;
        result.items = shared::span<const T>(items, count);
        return result;
    }

    std::array<T, InlineCapacity> _inlineItems;
    std::vector<T> _heapItems;
};
