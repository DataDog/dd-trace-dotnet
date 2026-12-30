// Unless explicitly stated otherwise all files in this repository are licensed under the Apache 2 License.
// This product includes software developed at Datadog (https://www.datadoghq.com/). Copyright 2026 Datadog, Inc.

#include "gtest/gtest.h"

#include <cstring>

#include "profiler/src/ProfilerEngine/Datadog.Profiler.Native.Windows/ETW/IpcHeader.h"

constexpr uint32_t HeaderSize = sizeof(IpcHeader);

// The Agent replies to register (1) and unregister (2) commands with the request header
// where the command id is replaced by the response code and the size is set to 0
static IpcHeader CreateAgentReply(uint8_t responseCode)
{
    IpcHeader reply = {};
    memcpy(reply.Magic, &DD_Ipc_Magic_V1, sizeof(DD_Ipc_Magic_V1));
    reply.Size = 0;
    reply.CommandIdOrResponseCode = responseCode;
    return reply;
}

TEST(AgentReplyTest, OkIsAccepted)
{
    ASSERT_EQ(AgentReplyStatus::Accepted, GetAgentReplyStatus(SuccessResponse, HeaderSize, false));
    ASSERT_EQ(AgentReplyStatus::Accepted, GetAgentReplyStatus(CreateAgentReply((uint8_t)ResponseId::OK), HeaderSize, false));
}

TEST(AgentReplyTest, ErrorIsRejected)
{
    ASSERT_EQ(AgentReplyStatus::Rejected, GetAgentReplyStatus(ErrorResponse, HeaderSize, false));
    ASSERT_EQ(AgentReplyStatus::Rejected, GetAgentReplyStatus(CreateAgentReply((uint8_t)ResponseId::Error), HeaderSize, false));
}

TEST(AgentReplyTest, UnknownCodeIsRejected)
{
    // the Agent echoes the command id (register = 1, unregister = 2) when the command is not supported
    ASSERT_EQ(AgentReplyStatus::Rejected, GetAgentReplyStatus(CreateAgentReply(1), HeaderSize, false));
    ASSERT_EQ(AgentReplyStatus::Rejected, GetAgentReplyStatus(CreateAgentReply(2), HeaderSize, false));
    ASSERT_EQ(AgentReplyStatus::Rejected, GetAgentReplyStatus(CreateAgentReply(0x7F), HeaderSize, false));
}

TEST(AgentReplyTest, MissingReplyIsInvalid)
{
    // nothing was read into the zero-initialized reply
    IpcHeader reply = {};
    ASSERT_EQ(AgentReplyStatus::Invalid, GetAgentReplyStatus(reply, 0, false));
}

TEST(AgentReplyTest, IncompleteReplyIsInvalid)
{
    // only 16 bytes were read: valid magic and size but the response code is missing
    // (the zero-initialized byte would look like ResponseId::OK)
    IpcHeader reply = {};
    memcpy(reply.Magic, &DD_Ipc_Magic_V1, sizeof(DD_Ipc_Magic_V1));
    reply.Size = (uint16_t)HeaderSize;
    ASSERT_EQ((uint8_t)ResponseId::OK, reply.CommandIdOrResponseCode);
    ASSERT_EQ(AgentReplyStatus::Invalid, GetAgentReplyStatus(reply, HeaderSize - 1, false));
}

TEST(AgentReplyTest, OversizedReplyIsInvalid)
{
    // a valid OK header followed by extra bytes in the same message: the read stops after the header
    // and the pipe reports more data (ERROR_MORE_DATA)
    ASSERT_EQ(AgentReplyStatus::Invalid, GetAgentReplyStatus(CreateAgentReply((uint8_t)ResponseId::OK), HeaderSize, true));
    ASSERT_EQ(AgentReplyStatus::Invalid, GetAgentReplyStatus(ErrorResponse, HeaderSize, true));
}

TEST(AgentReplyTest, PartialMagicIsInvalid)
{
    // only the first bytes of the magic were read
    IpcHeader reply = {};
    memcpy(reply.Magic, &DD_Ipc_Magic_V1, 7);
    ASSERT_EQ(AgentReplyStatus::Invalid, GetAgentReplyStatus(reply, 7, false));
}

TEST(AgentReplyTest, WrongMagicIsInvalid)
{
    IpcHeader reply = CreateAgentReply((uint8_t)ResponseId::OK);
    reply.Magic[0] = 'X';
    ASSERT_EQ(AgentReplyStatus::Invalid, GetAgentReplyStatus(reply, HeaderSize, false));
}

TEST(AgentReplyTest, HeaderIs17BytesLong)
{
    ASSERT_EQ(17u, HeaderSize);
}
