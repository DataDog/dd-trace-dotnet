// Unless explicitly stated otherwise all files in this repository are licensed under the Apache 2 License.
// This product includes software developed at Datadog (https://www.datadoghq.com/). Copyright 2022 Datadog, Inc.

#pragma once

#include "Sample.h"

#include <cstddef>

class ScopedSampleValuesCount
{
public:
    explicit ScopedSampleValuesCount(std::size_t count) :
        _previousCount{Sample::ValuesCount}
    {
        Sample::ValuesCount = count;
    }

    ~ScopedSampleValuesCount()
    {
        Sample::ValuesCount = _previousCount;
    }

    ScopedSampleValuesCount(const ScopedSampleValuesCount&) = delete;
    ScopedSampleValuesCount& operator=(const ScopedSampleValuesCount&) = delete;

private:
    std::size_t _previousCount;
};
