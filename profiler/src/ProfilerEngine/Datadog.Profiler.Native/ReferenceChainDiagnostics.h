// Unless explicitly stated otherwise all files in this repository are licensed under the Apache 2 License.
// This product includes software developed at Datadog (https://www.datadoghq.com/). Copyright 2022 Datadog, Inc.

#pragma once

#include <array>
#include <chrono>
#include <cstdint>
#include <iomanip>
#include <locale>
#include <optional>
#include <ostream>
#include <type_traits>
#include <variant>

namespace ReferenceChainDiagnostics
{
class Recorder;

// Collect only numeric values and static string literals. Never retain the
// callbacks, CLR payloads, or references into per-dump state on the writer.
class Fields
{
public:
    template <typename T>
    Fields& operator<<(T value)
    {
        if (_count == _values.size())
        {
            _overflow = true;
            return *this;
        }
        if constexpr (std::is_integral_v<T>)
        {
            _values[_count++] = static_cast<std::conditional_t<std::is_signed_v<T>, int64_t, uint64_t>>(value);
        }
        else
        {
            _values[_count++] = value;
        }
        return *this;
    }

    void operator()(std::ostream& out) const
    {
        for (size_t i = 0; i < _count; i++)
        {
            std::visit([&](auto value) { out << value; }, _values[i]);
        }
    }

    bool Overflowed() const { return _overflow; }

    void Reset()
    {
        _count = 0;
        _overflow = false;
    }

private:
    std::array<std::variant<int64_t, uint64_t, double, const char*>, 112> _values;
    size_t _count = 0;
    bool _overflow = false;
};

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
void WriteEvent(std::ostream& out, Time timestamp, const char* event, int32_t gc, uint64_t dump, const T& fields)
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
    void Begin(Time now, std::optional<uint32_t> count, bool preparation = false)
    {
        _ambiguous = _begin.has_value() || _gc.has_value() || !count;
        _begin = now;
        _count = count;
        _preparation = preparation;
        _gc.reset();
    }

    std::optional<Time> Start(int32_t number, int32_t backgroundNumber = -1)
    {
        // SuspendEE reads the old gc_index. CoreCLR advances it in garbage_collect
        // and restores the background index after each intervening foreground GC.
        const bool previous = number > 0 && _count == static_cast<uint32_t>(number - 1);
        const bool restored = backgroundNumber >= 0 && number > backgroundNumber &&
                              _count == static_cast<uint32_t>(backgroundNumber);
        _ambiguous |= _gc.has_value() || _preparation || (!previous && !restored);
        _gc = number;
        return _ambiguous ? std::nullopt : _begin;
    }

    std::optional<Pause> Restart(int32_t number, Time now, bool background)
    {
        std::optional<Pause> result;
        // Only an already active background GC may take additional pauses
        // without another GCStart between the suspension and restart.
        if (!_ambiguous && number >= 0 && _begin && now >= *_begin &&
            (_gc == number || (_preparation && background && _count == static_cast<uint32_t>(number))))
        {
            result = Pause{*_begin, now};
        }
        *this = {};
        return result;
    }

private:
    std::optional<Time> _begin;
    std::optional<uint32_t> _count;
    std::optional<int32_t> _gc;
    bool _preparation = false;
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

    template <typename T>
    void Write(T& out, std::optional<Pause> pause, Time walk) const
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

    template <typename T>
    void WriteCleanup(T& out, size_t cacheBytes, size_t cacheEntries) const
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
