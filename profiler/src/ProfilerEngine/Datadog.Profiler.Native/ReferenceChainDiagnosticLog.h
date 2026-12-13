// Unless explicitly stated otherwise all files in this repository are licensed under the Apache 2 License.
// This product includes software developed at Datadog (https://www.datadoghq.com/). Copyright 2022 Datadog, Inc.

#pragma once

#include "Log.h"
#include "ReferenceChainDiagnostics.h"
#include <atomic>
#include <condition_variable>
#include <functional>
#include <mutex>
#include <sstream>
#include <thread>

namespace ReferenceChainDiagnostics {
// Producers never wait for each other or the writer. Only the native worker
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
        {
            std::lock_guard lock(_stopMutex);
            _stop = true;
        }
        _wake.notify_one();
        _writer.join();
    }

    template <typename T>
    void Emit(const char* event, int32_t gc, uint64_t dump, T fields) noexcept
    {
        auto now = Now();
        if (_producing.test_and_set(std::memory_order_acquire))
        {
            ++_dropped;
            return;
        }
        auto head = _head.load(std::memory_order_relaxed);
        if (head - _tail.load(std::memory_order_acquire) == Capacity)
        {
            ++_dropped;
        }
        else
        {
            auto& slot = _queue[head % Capacity];
            slot = {now, event, gc, dump, {}};
            try
            {
                fields(slot.fields);
            }
            catch (...)
            {
                ++_dropped;
                _producing.clear(std::memory_order_release);
                return;
            }
            if (slot.fields.Overflowed())
            {
                ++_dropped;
            }
            else
            {
                _head.store(head + 1, std::memory_order_release);
            }
        }
        _producing.clear(std::memory_order_release);
    }

private:
    struct Record
    {
        Time timestamp;
        const char* event;
        int32_t gc;
        uint64_t dump;
        Fields fields;
    };

    void Run()
    {
        for (;;)
        {
            std::unique_lock lock(_stopMutex);
            bool stop = _wake.wait_for(lock, std::chrono::milliseconds(20), [this] { return _stop; });
            lock.unlock();
            auto tail = _tail.load(std::memory_order_relaxed);
            auto head = _head.load(std::memory_order_acquire);
            while (tail != head)
            {
                auto& slot = _queue[tail % Capacity];
                Write(slot.timestamp, slot.event, slot.gc, slot.dump, slot.fields);
                _tail.store(++tail, std::memory_order_release);
            }
            auto lost = _dropped.exchange(0);
            if (lost)
            {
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
            ++_dropped;
        }
    }

    Sink _sink;
    std::array<Record, Capacity> _queue;
    std::atomic_flag _producing = ATOMIC_FLAG_INIT;
    std::atomic<size_t> _head{0};
    std::atomic<size_t> _tail{0};
    std::atomic<uint32_t> _dropped{0};
    std::mutex _stopMutex;
    std::condition_variable _wake;
    bool _stop = false;
    std::thread _writer;
};
} // namespace ReferenceChainDiagnostics
