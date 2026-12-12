// Unless explicitly stated otherwise all files in this repository are licensed under the Apache 2 License.
// This product includes software developed at Datadog (https://www.datadoghq.com/). Copyright 2022 Datadog, Inc.

#pragma once

#include <chrono>
#include <cstdint>
#include <iomanip>
#include <locale>
#include <optional>
#include <ostream>

namespace ReferenceChainDiagnostics
{
using Time = std::chrono::nanoseconds;

inline Time Now()
{
    return std::chrono::duration_cast<Time>(std::chrono::steady_clock::now().time_since_epoch());
}

inline double Ms(Time time)
{
    return std::chrono::duration<double, std::milli>(time).count();
}

// Event names and string values are constants. Never include application
// strings, addresses or stack data.
template <typename T>
void WriteEvent(std::ostream& out, Time timestamp, const char* event, int32_t gc, uint64_t dump, T fields)
{
    out.imbue(std::locale::classic());
    out << std::fixed << std::setprecision(6)
        << "RC_DIAGNOSTIC {\"event\":\"" << event << "\",\"timestampMs\":" << Ms(timestamp);
    if (gc >= 0)
    {
        out << ",\"gcNumber\":" << gc;
    }
    if (dump != 0)
    {
        out << ",\"dumpId\":" << dump;
    }
    fields(out);
    out << '}';
}

struct Pause
{
    Time begin;
    Time end;
};

// A suspension starts before GCStart. Don't carry an unmatched begin across
// collections, or silently replace a missing boundary with the GC timestamp.
class Suspension
{
public:
    void Begin(Time now)
    {
        _ambiguous = _begin.has_value();
        _begin = now;
        _gc.reset();
    }

    void Start(int32_t number)
    {
        _ambiguous |= _gc.has_value();
        _gc = number;
    }

    std::optional<Pause> Restart(int32_t number, Time now, bool background)
    {
        std::optional<Pause> result;
        // Only an already active background GC may take additional pauses
        // without another GCStart between the suspension and restart.
        if (!_ambiguous && number >= 0 && _begin && now >= *_begin && (_gc == number || (!_gc && background)))
        {
            result = Pause{*_begin, now};
        }
        *this = {};
        return result;
    }

private:
    std::optional<Time> _begin;
    std::optional<int32_t> _gc;
    bool _ambiguous = false;
};

// Only intervals inside the histogram lock are charged. Reject overlap
// (including re-entry), rather than counting the same wall time twice.
struct Handlers
{
    Time first{};
    Time last{};
    Time nodes{};
    Time edges{};
    Time roots{};
    Time statics{};
    uint64_t callbacks = 0;
    bool valid = true;

    void Add(Time& group, Time begin, Time end)
    {
        if (callbacks++ == 0)
        {
            first = begin;
        }
        else if (begin < last)
        {
            valid = false;
        }
        valid &= end >= begin;
        last = end;
        group += end - begin;
    }

    void Write(std::ostream& out, std::optional<Pause> pause, Time walk) const
    {
        out << ",\"callbacks\":" << callbacks;
        if (!valid || callbacks == 0 || walk < Time::zero() || walk > roots + statics)
        {
            return;
        }

        out << ",\"firstBatchMs\":" << Ms(first) << ",\"lastBatchMs\":" << Ms(last)
            << ",\"nodeHandlerMs\":" << Ms(nodes) << ",\"edgeHandlerMs\":" << Ms(edges)
            << ",\"rootHandlerExclusiveMs\":" << Ms(roots + statics - walk)
            << ",\"walkMs\":" << Ms(walk);
        if (pause && pause->begin <= first && last <= pause->end)
        {
            auto suspension = pause->end - pause->begin;
            out << ",\"suspensionMs\":" << Ms(suspension)
                << ",\"residualMs\":" << Ms(suspension - nodes - edges - roots - statics);
        }
    }
};

// A snapshot of simultaneous payload/capacity, not allocator or process bytes.
struct Storage
{
    uint64_t bitmap = 0;
    uint64_t vectors = 0;
    uint64_t tree = 0;
    uint64_t histogram = 0;
    uint64_t rootIndex = 0;
    uint64_t transient = 0;

    uint64_t Total() const
    {
        return bitmap + vectors + tree + histogram + rootIndex + transient;
    }

    void WriteCleanup(std::ostream& out, size_t cacheBytes, size_t cacheEntries) const
    {
        out << ",\"retainedTrackedBytes\":" << Total()
            << ",\"cacheBytes\":" << cacheBytes << ",\"cacheEntries\":" << cacheEntries;
    }
};

struct StorageTracker
{
    Storage current;
    Storage peak;

    void ReleaseTraversal()
    {
        current.bitmap = 0;
        current.vectors = 0;
    }

    void Observe(uint64_t oldBuffer = 0)
    {
        if (current.Total() + oldBuffer > peak.Total())
        {
            peak = current;
            peak.transient = oldBuffer;
        }
    }

    // Count map value payload and one pointer per bucket. On growth both
    // bucket arrays coexist. Node links, padding and allocator headers are unknown.
    template <typename T>
    void Insert(uint64_t& component, const T& map, size_t oldBuckets, size_t extra = 0)
    {
        component += sizeof(typename T::value_type) + extra;
        component += (map.bucket_count() - oldBuckets) * sizeof(void*);
        Observe(oldBuckets == map.bucket_count() ? 0 : oldBuckets * sizeof(void*));
    }
};
}
