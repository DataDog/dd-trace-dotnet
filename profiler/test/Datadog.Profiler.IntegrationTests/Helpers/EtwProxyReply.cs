// <copyright file="EtwProxyReply.cs" company="Datadog">
// Unless explicitly stated otherwise all files in this repository are licensed under the Apache 2 License.
// This product includes software developed at Datadog (https://www.datadoghq.com/). Copyright 2022 Datadog, Inc.
// </copyright>

namespace Datadog.Profiler.IntegrationTests
{
    // How the ETW Agent proxy replies to a register/unregister command
    public enum EtwProxyReply
    {
        // valid header with the success response code
        Success,

        // valid header with the error response code
        Failure,

        // valid header with the success response code followed by an extra byte, written in one call
        Oversized,

        // header with an invalid magic and the success response code
        InvalidMagic,

        // no reply at all (the pipe stays open)
        None,
    }
}
