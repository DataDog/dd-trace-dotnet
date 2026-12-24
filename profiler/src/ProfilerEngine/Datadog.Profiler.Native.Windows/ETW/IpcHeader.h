// Unless explicitly stated otherwise all files in this repository are licensed under the Apache 2 License.
// This product includes software developed at Datadog (https://www.datadoghq.com/). Copyright 2026 Datadog, Inc.

#pragma once

// This file must not depend on Windows headers: it is also used by the native unit tests on Linux

#include <cstdint>
#include <cstring>


enum class ResponseId : uint8_t
{
    OK = 0x00,
    // future
    Error = 0xFF,
};

struct MagicVersion
{
    uint8_t Magic[14];
};
const MagicVersion DD_Ipc_Magic_V1 = {"DD_ETW_IPC_V1"}; // 14 bytes long (including final 0)

// The header to be associated with every command and response
#pragma pack(1)
struct IpcHeader
{
    union
    {
        MagicVersion _magic;
        uint8_t Magic[14]; // Magic Version number; a 0 terminated char array
    };

    // TODO: do we need blocks larger than 64KB?
    uint16_t Size; // The size of the incoming packet, size = header size + payload size

    // The command being sent (TODO: do we need to add a group/set of commands?)
    // or the response code: 0x00 in case of success and 0xFF in case of error
    uint8_t CommandIdOrResponseCode;
};  // size of header = 17 bytes

// predefined headers for responses
//
//
const IpcHeader SuccessResponse =
    {
        {DD_Ipc_Magic_V1},
        (uint16_t)sizeof(IpcHeader),
        (uint8_t)ResponseId::OK};

const IpcHeader ErrorResponse =
    {
        {DD_Ipc_Magic_V1},
        (uint16_t)sizeof(IpcHeader),
        (uint8_t)ResponseId::Error};
#pragma pack()


// Helpers
//
inline bool IsMessageValid(const IpcHeader* pMessage)
{
    if (memcmp(&DD_Ipc_Magic_V1, pMessage->Magic, sizeof(DD_Ipc_Magic_V1)) != 0)
    {
        return false;
    }

    return true;
}

enum class AgentReplyStatus
{
    Accepted, // the Agent replied ResponseId::OK
    Rejected, // the Agent replied ResponseId::Error or an unknown response code
    Invalid,  // not a valid reply (e.g. missing, incomplete or oversized header)
};

// Interpret the reply of the Agent to a register/unregister command, given the number of bytes read from the pipe
// and whether the message was larger than the header (i.e. more data was left in the pipe).
// A missing, incomplete or oversized reply is invalid, even if the read bytes look correct.
// Note: the Size field is not checked because the Agent sets it to 0
inline AgentReplyStatus GetAgentReplyStatus(const IpcHeader& reply, uint32_t readSize, bool hasMoreData)
{
    if (hasMoreData || (readSize != sizeof(IpcHeader)) || !IsMessageValid(&reply))
    {
        return AgentReplyStatus::Invalid;
    }

    return (reply.CommandIdOrResponseCode == (uint8_t)ResponseId::OK) ? AgentReplyStatus::Accepted : AgentReplyStatus::Rejected;
}
