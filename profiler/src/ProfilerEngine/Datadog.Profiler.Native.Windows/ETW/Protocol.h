// Unless explicitly stated otherwise all files in this repository are licensed under the Apache 2 License.
// This product includes software developed at Datadog (https://www.datadoghq.com/). Copyright 2022 Datadog, Inc.

#pragma once

#include <cstdint>
#include <iostream>
#include <memory>
#include <string>
#include <Windows.h>
#include "evntcons.h"

#include "IpcHeader.h"


enum Commands : uint8_t
{
    // 0 is not a valid command id

    // commands sent by the profiler
    Register    = 1,
    Unregister  = 2,

    // commands sent by the Agent
    ClrEvents  = 16,
    IsAlive    = 17,
};

#pragma pack(1)
struct ClrEventPayload
{
    uint16_t EtwUserDataLength; //  2 bytes

    // the size of this payload is given by EtwUserDataLength
    uint8_t EtwPayload[1];
};

struct ClrEventsMessage : public IpcHeader
{
    // the IpcHeader comes first

    // copy of the original ETW header so its Size field should be ignored
    EVENT_HEADER EtwHeader; // 80 bytes

    ClrEventPayload Payload;
};


// Messages for commands
//
//
struct RegistrationProcessMessage : public IpcHeader
{
    uint64_t Pid;
};

#pragma pack()


inline void SetupRegistrationCommand(RegistrationProcessMessage& message, uint64_t pid)
{
    memcpy(message.Magic, &DD_Ipc_Magic_V1, sizeof(DD_Ipc_Magic_V1));
    message.Size = sizeof(RegistrationProcessMessage);
    message.Pid = pid;
}

inline void SetupRegisterCommand(RegistrationProcessMessage& message, uint64_t pid)
{
    SetupRegistrationCommand(message, pid);
    message.CommandIdOrResponseCode = Commands::Register;
}

inline void SetupUnregisterCommand(RegistrationProcessMessage& message, uint64_t pid)
{
    SetupRegistrationCommand(message, pid);
    message.CommandIdOrResponseCode = Commands::Unregister;
}

inline void SetupIsAliveCommand(IpcHeader& message)
{
    memcpy(message.Magic, &DD_Ipc_Magic_V1, sizeof(DD_Ipc_Magic_V1));
    message.Size = sizeof(IpcHeader);
    message.CommandIdOrResponseCode = Commands::IsAlive;
}

// the given message will probably be dynamically allocated
// Also, the given size is the size of the payload only
inline void SetupSendEventsCommand(ClrEventsMessage* pMessage, uint16_t size)
{
    memcpy(pMessage->Magic, &DD_Ipc_Magic_V1, sizeof(DD_Ipc_Magic_V1));
    pMessage->Size = size + sizeof(IpcHeader);
    pMessage->CommandIdOrResponseCode = Commands::ClrEvents;
}
