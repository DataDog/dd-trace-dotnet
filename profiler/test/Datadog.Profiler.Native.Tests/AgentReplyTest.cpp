// Unless explicitly stated otherwise all files in this repository are licensed under the Apache 2 License.
// This product includes software developed at Datadog (https://www.datadoghq.com/). Copyright 2026 Datadog, Inc.

#include "gtest/gtest.h"

#include <cstring>

#include "profiler/src/ProfilerEngine/Datadog.Profiler.Native.Windows/ETW/IpcHeader.h"

// The Agent replies to register (1) and unregister (2) commands with the request header
// where the command id is replaced by the response code and the size is set to 0
static IpcHeader CreateAgentReply(uint8_t responseCode)
{
    IpcHeader reply = {};
    memcpy(reply.Magic, &DD_Ipc_Magic_V1, sizeof(DD_Ipc_Magic_V1));
    reply.Size = 0;
    reply.ResponseCode = responseCode;
    return reply;
}

TEST(AgentReplyTest, OkIsAccepted)
{
    ASSERT_EQ(AgentReplyStatus::Accepted, GetAgentReplyStatus(SuccessResponse));
    ASSERT_EQ(AgentReplyStatus::Accepted, GetAgentReplyStatus(CreateAgentReply((uint8_t)ResponseId::OK)));
}

TEST(AgentReplyTest, ErrorIsRejected)
{
    ASSERT_EQ(AgentReplyStatus::Rejected, GetAgentReplyStatus(ErrorResponse));
    ASSERT_EQ(AgentReplyStatus::Rejected, GetAgentReplyStatus(CreateAgentReply((uint8_t)ResponseId::Error)));
}

TEST(AgentReplyTest, UnknownCodeIsRejected)
{
    // the Agent echoes the command id (register = 1, unregister = 2) when the command is not supported
    ASSERT_EQ(AgentReplyStatus::Rejected, GetAgentReplyStatus(CreateAgentReply(1)));
    ASSERT_EQ(AgentReplyStatus::Rejected, GetAgentReplyStatus(CreateAgentReply(2)));
    ASSERT_EQ(AgentReplyStatus::Rejected, GetAgentReplyStatus(CreateAgentReply(0x7F)));
}

TEST(AgentReplyTest, MissingReplyIsInvalid)
{
    // nothing was read into the zero-initialized reply
    IpcHeader reply = {};
    ASSERT_EQ(AgentReplyStatus::Invalid, GetAgentReplyStatus(reply));
}

TEST(AgentReplyTest, IncompleteReplyIsInvalid)
{
    // only the first bytes of the magic were read
    IpcHeader reply = {};
    memcpy(reply.Magic, &DD_Ipc_Magic_V1, 7);
    ASSERT_EQ(AgentReplyStatus::Invalid, GetAgentReplyStatus(reply));
}

TEST(AgentReplyTest, WrongMagicIsInvalid)
{
    IpcHeader reply = CreateAgentReply((uint8_t)ResponseId::OK);
    reply.Magic[0] = 'X';
    ASSERT_EQ(AgentReplyStatus::Invalid, GetAgentReplyStatus(reply));
}
