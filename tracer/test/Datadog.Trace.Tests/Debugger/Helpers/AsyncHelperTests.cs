// <copyright file="AsyncHelperTests.cs" company="Datadog">
// Unless explicitly stated otherwise all files in this repository are licensed under the Apache 2 License.
// This product includes software developed at Datadog (https://www.datadoghq.com/). Copyright 2017 Datadog, Inc.
// </copyright>

using System;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Threading.Tasks;
using Datadog.Trace.Debugger.Helpers;
using FluentAssertions;
using Xunit;

namespace Datadog.Trace.Tests.Debugger.Helpers;

public class AsyncHelperTests
{
    [Theory]
    [InlineData(nameof(StaticWithOneCharParameter))]
    [InlineData(nameof(StaticWithTwoCharParameter))]
    public void GetAsyncKickoffThisObject_StaticMethodWithShortParameterName_ReturnsNull(string methodName)
    {
        var stateMachine = CreateStateMachine(methodName);

        AsyncHelper.GetAsyncKickoffThisObject(stateMachine).Should().BeNull();
    }

    private static object CreateStateMachine(string methodName)
    {
        var method = typeof(AsyncHelperTests).GetMethod(methodName, BindingFlags.Static | BindingFlags.NonPublic);
        var stateMachineType = method.GetCustomAttribute<AsyncStateMachineAttribute>().StateMachineType;
        return Activator.CreateInstance(stateMachineType);
    }

    private static async Task<int> StaticWithOneCharParameter(int x)
    {
        await Task.Yield();
        return x;
    }

    private static async Task<int> StaticWithTwoCharParameter(int id)
    {
        await Task.Yield();
        return id;
    }
}
