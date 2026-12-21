// Unless explicitly stated otherwise all files in this repository are licensed under the Apache 2 License.
// This product includes software developed at Datadog (https://www.datadoghq.com/). Copyright 2022 Datadog, Inc.

#ifdef LINUX

#include "gtest/gtest.h"

#include "profiler/src/ProfilerEngine/Datadog.Profiler.Native.Linux/TimerCreateCpuProfiler.h"

#include <chrono>

using namespace std::chrono_literals;

TEST(TimerCreateCpuProfilerTest, ToTimerSpecKeepsShortInterval)
{
    auto ts = TimerCreateCpuProfiler::ToTimerSpec(9ms);

    ASSERT_EQ(ts.it_interval.tv_sec, 0);
    ASSERT_EQ(ts.it_interval.tv_nsec, 9000000);
    ASSERT_EQ(ts.it_value.tv_sec, 0);
    ASSERT_EQ(ts.it_value.tv_nsec, 9000000);
}

TEST(TimerCreateCpuProfilerTest, ToTimerSpecDoesNotOverflowForLongInterval)
{
    auto ts = TimerCreateCpuProfiler::ToTimerSpec(2148ms);

    ASSERT_EQ(ts.it_interval.tv_sec, 2);
    ASSERT_EQ(ts.it_interval.tv_nsec, 148000000);
    ASSERT_EQ(ts.it_value.tv_sec, 2);
    ASSERT_EQ(ts.it_value.tv_nsec, 148000000);
}

#endif
