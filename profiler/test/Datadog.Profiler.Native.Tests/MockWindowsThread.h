// Unless explicitly stated otherwise all files in this repository are licensed under the Apache 2 License.
// This product includes software developed at Datadog, Inc. Copyright 2026 Datadog, Inc.

#pragma once

#include "gmock/gmock.h"
#include "ManagedThreadInfo.h"

class MockWindowsThread
{
    class MockThreadAPI : public ManagedThreadInfo::ThreadAPI
    {
    public:
        MOCK_METHOD(DWORD, Suspend, (HANDLE), (const, override));
        MOCK_METHOD(DWORD, Resume, (HANDLE), (const, override));
        MOCK_METHOD(BOOL, GetContext, (HANDLE, CONTEXT*), (const, override));
    };

public:
    explicit MockWindowsThread(ICorProfilerInfo4* profilerInfo = nullptr) :
        Thread{new ManagedThreadInfo(1, profilerInfo, Api)}
    {
        if (Handle != nullptr)
        {
            Thread->SetOsInfo(1, Handle);
        }
    }

    testing::StrictMock<MockThreadAPI> Api;
    std::shared_ptr<ManagedThreadInfo> Thread;
    // Give ScopedHandle something valid to own without suspending a real thread.
    const HANDLE Handle{::CreateEventW(nullptr, FALSE, FALSE, nullptr)};
};
