// <copyright file="ContainerFixtureLogger.cs" company="Datadog">
// Unless explicitly stated otherwise all files in this repository are licensed under the Apache 2 License.
// This product includes software developed at Datadog (https://www.datadoghq.com/). Copyright 2017 Datadog, Inc.
// </copyright>

#nullable enable

using System;
using DotNet.Testcontainers;
using Microsoft.Extensions.Logging;
using Xunit.Abstractions;
using Xunit.Sdk;

namespace Datadog.Trace.TestHelpers.AutoInstrumentation.Containers;

/// <summary>
/// Sends Testcontainers log messages to the xUnit diagnostic message sink. Testcontainers' default logger writes to the
/// console, which the test host discards, so without this, image pulls, container lifecycle events, and fixture failure
/// details never reach the test output or CI logs.
/// </summary>
internal sealed class ContainerFixtureLogger : ILogger
{
    private readonly IMessageSink _messageSink;
    private readonly string _prefix;

    private ContainerFixtureLogger(IMessageSink messageSink, string fixtureName)
    {
        _messageSink = messageSink;
        _prefix = $"[Testcontainers:{fixtureName}] ";
    }

    public static ILogger Create(string fixtureName)
        => CustomTestFramework.GlobalDiagnosticMessageSink is { } messageSink
               ? new ContainerFixtureLogger(messageSink, fixtureName)
               : ConsoleLogger.Instance;

    public IDisposable? BeginScope<TState>(TState state)
        where TState : notnull
        => null;

    public bool IsEnabled(LogLevel logLevel) => logLevel >= LogLevel.Information;

    public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter)
    {
        // Readiness checks that run a command poll about once per second, which would add dozens of identical lines per fixture.
        if (!IsEnabled(logLevel) || eventId.Name == "ExecuteCommandInDockerContainerCore")
        {
            return;
        }

        var level = logLevel >= LogLevel.Warning ? $"{logLevel.ToString().ToUpperInvariant()}: " : string.Empty;
        var message = formatter(state, exception);
        if (exception is not null)
        {
            message = $"{message}{Environment.NewLine}{exception}";
        }

        _messageSink.OnMessage(new DiagnosticMessage(_prefix + level + message));
    }
}
