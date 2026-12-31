// Unless explicitly stated otherwise all files in this repository are licensed under the Apache 2 License.
// This product includes software developed at Datadog (https://www.datadoghq.com/). Copyright 2022 Datadog, Inc.

#pragma once

#include "IHeapSnapshotManager.h"
#include "Log.h"
#include "ReferenceChainDiagnostics.h"
#include <atomic>
#include <condition_variable>
#include <functional>
#include <mutex>
#include <sstream>
#include <thread>

namespace ReferenceChainDiagnostics {
// Check once at setup. Without a debug sink there is no reason to start a
// writer, time callbacks or collect per-dump traversal statistics.
inline bool IsEnabled(uint32_t format)
{
    return (format & ReferenceTreeFormat_BenchmarkDiagnostics) != 0 && Log::IsDebugEnabled();
}

// Producers reserve independent slots without waiting for a writer or another
// producer to finish filling its slot. Only the native worker
// formats JSON or calls the logger. Losing even one record invalidates the run.
class Recorder
{
public:
    using Sink = std::function<void(const std::string&)>;
    static constexpr size_t Capacity = 256;

    explicit Recorder(Sink sink = {}) :
        _sink(std::move(sink)), _writer([this] { Run(); })
    {
    }

    ~Recorder()
    {
        Stop();
    }

    // Stop the writer without invalidating slots held by a late callback.
    // The queue itself is released only when its last owner goes away.
    void Stop()
    {
        {
            std::lock_guard lock(_stopMutex);
            if (_stop.load(std::memory_order_relaxed))
            {
                return;
            }
            _stop.store(true, std::memory_order_relaxed);
        }
        _wake.notify_one();
        _writer.join();
    }

    template <typename T>
    void Emit(const char* event, int32_t gc, uint64_t dump, T fields, Time timestamp = Now()) noexcept
    {
        if (_stop.load(std::memory_order_relaxed))
        {
            return;
        }

        // Bound callback work even under sustained contention. Each failed
        // strong CAS means another producer successfully reserved a slot.
        for (size_t attempt = 0; attempt < Capacity; ++attempt)
        {
            auto tail = _tail.load(std::memory_order_acquire);
            auto head = _head.load(std::memory_order_relaxed);
            if (head - tail >= Capacity)
            {
                break;
            }
            if (!_head.compare_exchange_strong(head, head + 1, std::memory_order_relaxed))
            {
                continue;
            }
            auto& slot = _queue[head % Capacity];
            slot.timestamp = timestamp;
            slot.event = event;
            slot.gc = gc;
            slot.dump = dump;
            slot.fields.Reset();
            try
            {
                fields(slot.fields);
            }
            catch (...)
            {
                slot.event = nullptr;
            }
            if (slot.event == nullptr || slot.fields.Overflowed())
            {
                // Publish a skip marker so the writer can advance past this reservation.
                slot.event = nullptr;
            }
            slot.ready.store(true, std::memory_order_release);
            return;
        }
        _dropped.fetch_add(1, std::memory_order_relaxed);
    }

private:
    struct Record
    {
        Time timestamp;
        const char* event;
        int32_t gc;
        uint64_t dump;
        Fields fields;
        std::atomic<bool> ready{false};
    };

    void Run()
    {
        for (;;)
        {
            // Only the writer and Stop synchronize on shutdown. Never
            // hold this mutex while draining slots or calling the logger.
            bool stop;
            {
                std::unique_lock lock(_stopMutex);
                stop = _wake.wait_for(lock, std::chrono::milliseconds(20), [this] { return _stop.load(std::memory_order_relaxed); });
            }
            auto tail = _tail.load(std::memory_order_relaxed);
            auto head = _head.load(std::memory_order_relaxed);
            while (tail != head)
            {
                auto& slot = _queue[tail % Capacity];
                if (!slot.ready.load(std::memory_order_acquire))
                {
                    // A callback may still be filling this reservation if
                    // EventPipe failed to stop. Don't wait on a GC thread.
                    if (stop)
                    {
                        _dropped.fetch_add(static_cast<uint32_t>(head - tail), std::memory_order_relaxed);
                    }
                    break;
                }
                if (slot.event != nullptr)
                {
                    Write(slot.timestamp, slot.event, slot.gc, slot.dump, slot.fields);
                }
                else
                {
                    _dropped.fetch_add(1, std::memory_order_relaxed);
                }
                slot.ready.store(false, std::memory_order_relaxed);
                _tail.store(++tail, std::memory_order_release);
            }
            // Avoid a read-modify-write on every idle wake. The counter
            // publishes no slot data; concurrent drops carry over to the next drain.
            if (_dropped.load(std::memory_order_relaxed) != 0)
            {
                auto lost = _dropped.exchange(0, std::memory_order_relaxed);
                Write(Now(), "dropped", -1, 0, [lost](auto& out) { out << ",\"records\":" << lost; });
            }
            if (stop)
            {
                return;
            }
        }
    }

    template <typename T>
    void Write(Time timestamp, const char* event, int32_t gc, uint64_t dump, const T& fields) noexcept
    {
        try
        {
            if (!_sink && !Log::IsDebugEnabled())
            {
                return;
            }
            std::ostringstream out;
            WriteEvent(out, timestamp, event, gc, dump, fields);
            if (_sink)
            {
                _sink(out.str());
            }
            else
            {
                Log::Debug(out.str());
            }
        }
        catch (...)
        {
            _dropped.fetch_add(1, std::memory_order_relaxed);
        }
    }

    Sink _sink;
    std::array<Record, Capacity> _queue;
    std::atomic<size_t> _head{0};
    std::atomic<size_t> _tail{0};
    std::atomic<uint32_t> _dropped{0};
    std::mutex _stopMutex;
    std::condition_variable _wake;
    std::atomic<bool> _stop{false};
    std::thread _writer;
};
} // namespace ReferenceChainDiagnostics
