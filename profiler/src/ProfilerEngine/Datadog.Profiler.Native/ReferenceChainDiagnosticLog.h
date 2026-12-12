// Unless explicitly stated otherwise all files in this repository are licensed under the Apache 2 License.
// This product includes software developed at Datadog (https://www.datadoghq.com/). Copyright 2022 Datadog, Inc.

#pragma once

#include "Log.h"
#include "ReferenceChainDiagnostics.h"
#include <sstream>

namespace ReferenceChainDiagnostics
{
// Invoke only outside the memory fault guard.
template <typename T>
void Emit(const char* event, int32_t gc, uint64_t dump, T fields) noexcept
{
    try
    {
        if (Log::IsDebugEnabled())
        {
            auto timestamp = Now();
            std::ostringstream out;
            WriteEvent(out, timestamp, event, gc, dump, fields);
            Log::Debug(out.str());
        }
    }
    catch (...)
    {
        // A failed diagnostic must not interrupt a runtime callback.
    }
}
}
