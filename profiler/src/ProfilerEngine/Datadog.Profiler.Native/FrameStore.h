// Unless explicitly stated otherwise all files in this repository are licensed under the Apache 2 License.
// This product includes software developed at Datadog (https://www.datadoghq.com/). Copyright 2022 Datadog, Inc.

#pragma once

#include <mutex>
#include <optional>
#include <unordered_map>
#include <string>
#include "IFrameStore.h"

class ManagedCodeCache;
class ManagedFrameRepository;

class FrameStore : public IFrameStore
{
// For tests, some IPs are not valid, so we need to fake them
// Since addresses less than 4K are not valid, we use them as fake IPs
public:
    static const uintptr_t FakeUnknownIP = 0;
    static const uintptr_t FakeLockContentionIP = 1;
    static const uintptr_t FakeAllocationIP = 2;
    static const uintptr_t UnknownFrameTypeIP = 3;
    // !!  If you add more fake IPs, update this and add new strings in FrameStore.cpp  !!
    static const uintptr_t MaxFakeIP = 4;

    FrameStore(
        ICorProfilerInfo4* pCorProfilerInfo,
        ManagedFrameRepository* pManagedFrameRepository,
        ManagedCodeCache* pManagedCodeCache);

    std::pair<bool, FrameInfoView> GetFrame(uintptr_t instructionPointer) override;
    bool GetTypeName(ClassID classId, std::string& name) override;
    bool GetTypeName(ClassID classId, std::string_view& name) override;

    // Memory measurement (IMemoryFootprintProvider)
    size_t GetMemorySize() const override;
    void LogMemoryBreakdown() const override;

private:
    std::optional<std::pair<HRESULT, FunctionID>> GetFunctionFromIP(uintptr_t instructionPointer);

    ICorProfilerInfo4* _pCorProfilerInfo;
    ManagedFrameRepository* _pManagedFrameRepository; // Required, owned by CorProfilerCallback.
    ManagedCodeCache* _pManagedCodeCache;
    mutable std::mutex _nativeLock;
    std::unordered_map<std::string, std::string> _framePerNativeModule;
};
