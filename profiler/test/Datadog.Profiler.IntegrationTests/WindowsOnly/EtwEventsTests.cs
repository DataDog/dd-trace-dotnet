// <copyright file="EtwEventsTests.cs" company="Datadog">
// Unless explicitly stated otherwise all files in this repository are licensed under the Apache 2 License.
// This product includes software developed at Datadog (https://www.datadoghq.com/). Copyright 2022 Datadog, Inc.
// </copyright>

using System;
using System.Threading;
using Datadog.Profiler.IntegrationTests.Helpers;
using Datadog.Profiler.IntegrationTests.Helpers.Logs;
using FluentAssertions;
using Xunit;
using Xunit.Abstractions;

namespace Datadog.Profiler.IntegrationTests.WindowsOnly
{
    [Trait("Category", "WindowsOnly")]

    public class EtwEventsTests
    {
        private readonly ITestOutputHelper _output;

        public EtwEventsTests(ITestOutputHelper output)
        {
            _output = output;
        }

        [TestAppFact(TestApplication.Computer01, TestFramework.Net48)]
        public void CheckErrorWhenNoAgentIsAvailable(TestAppContext app)
        {
            var runner = app.CreateRunner(_output, commandLine: "--scenario 1");

            using var agent = MockDatadogAgent.CreateHttpAgent(runner.XUnitLogger);

            runner.Run(agent);

            ProfilerLogSet.Read(runner.Environment.LogDir).NativeProfiler
                .Should().ContainLine("Impossible to connect to the Datadog Agent named pipe");
        }

        [TestAppFact(TestApplication.Computer01, TestFramework.Net48)]
        public void CheckRegistrationAndUnregistrationAcceptedByAgent(TestAppContext app)
        {
            var runner = app.CreateRunner(_output, commandLine: "--scenario 1");
            var endpoint = "DD_ETW_TEST_AGENT-" + Guid.NewGuid();
            runner.Environment.SetVariable(EnvironmentVariables.EtwReplayEndpoint, "\\\\.\\pipe\\" + endpoint);

            using var agent = MockDatadogAgent.CreateHttpAgent(runner.XUnitLogger);
            agent.StartEtwProxy(runner.XUnitLogger, endpoint);

            runner.Run(agent);

            agent.ProfilerHasRegistered.Should().BeTrue();
            agent.ProfilerHasUnregistered.Should().BeTrue();
            ProfilerLogSet.Read(runner.Environment.LogDir).NativeProfiler
                .Should().ContainLine("Registered with the Agent")
                .And.ContainLine("Unregistered from the Agent")
                .And.NotContainLine("The Datadog Agent rejected");
        }

        [TestAppFact(TestApplication.Computer01, TestFramework.Net48)]
        public void CheckErrorWhenAgentRejectsRegistration(TestAppContext app)
        {
            var runner = app.CreateRunner(_output, commandLine: "--scenario 1");
            var endpoint = "DD_ETW_TEST_AGENT-" + Guid.NewGuid();
            runner.Environment.SetVariable(EnvironmentVariables.EtwReplayEndpoint, "\\\\.\\pipe\\" + endpoint);

            using var agent = MockDatadogAgent.CreateHttpAgent(runner.XUnitLogger);
            agent.StartEtwProxy(runner.XUnitLogger, endpoint, registrationReply: EtwProxyReply.Failure);
            int unregisterCommandsCount = 0;
            agent.ProfilerUnregistered += (sender, e) => Interlocked.Increment(ref unregisterCommandsCount);

            runner.Run(agent);

            agent.ProfilerHasRegistered.Should().BeTrue();

            // the Agent has rolled back the registration: no unregister command should be sent
            Volatile.Read(ref unregisterCommandsCount).Should().Be(0);
            ProfilerLogSet.Read(runner.Environment.LogDir).NativeProfiler
                .Should().ContainLine("The Datadog Agent rejected the registration")
                .And.ContainLine("Failed to start the ETW communication with the Datadog Agent")
                .And.NotContainLine("Registered with the Agent");
        }

        [TestAppFact(TestApplication.Computer01, TestFramework.Net48)]
        public void CheckErrorWhenAgentRejectsUnregistration(TestAppContext app)
        {
            var runner = app.CreateRunner(_output, commandLine: "--scenario 1");
            var endpoint = "DD_ETW_TEST_AGENT-" + Guid.NewGuid();
            runner.Environment.SetVariable(EnvironmentVariables.EtwReplayEndpoint, "\\\\.\\pipe\\" + endpoint);

            using var agent = MockDatadogAgent.CreateHttpAgent(runner.XUnitLogger);
            agent.StartEtwProxy(runner.XUnitLogger, endpoint, unregistrationReply: EtwProxyReply.Failure);

            runner.Run(agent);

            agent.ProfilerHasRegistered.Should().BeTrue();
            agent.ProfilerHasUnregistered.Should().BeTrue(); // the unregister command was received (and rejected)
            ProfilerLogSet.Read(runner.Environment.LogDir).NativeProfiler
                .Should().ContainLine("Registered with the Agent")
                .And.ContainLine("The Datadog Agent rejected the unregistration")
                .And.ContainLine("Disconnected from the Datadog Agent named pipe")
                .And.NotContainLine("Unregistered from the Agent");
        }

        [TestAppFact(TestApplication.Computer01, TestFramework.Net48)]
        public void CheckErrorWhenAgentRegistrationReplyIsOversized(TestAppContext app)
        {
            var runner = app.CreateRunner(_output, commandLine: "--scenario 1");
            var endpoint = "DD_ETW_TEST_AGENT-" + Guid.NewGuid();
            runner.Environment.SetVariable(EnvironmentVariables.EtwReplayEndpoint, "\\\\.\\pipe\\" + endpoint);

            // valid OK header followed by an extra byte, written as one 18-byte message
            using var agent = MockDatadogAgent.CreateHttpAgent(runner.XUnitLogger);
            agent.StartEtwProxy(runner.XUnitLogger, endpoint, registrationReply: EtwProxyReply.Oversized);

            runner.Run(agent);

            agent.ProfilerHasRegistered.Should().BeTrue();
            ProfilerLogSet.Read(runner.Environment.LogDir).NativeProfiler
                .Should().ContainLine("Invalid reply from the Datadog Agent to the registration command")
                .And.ContainLine("Failed to start the ETW communication with the Datadog Agent")
                .And.NotContainLine("Registered with the Agent");
        }

        [TestAppFact(TestApplication.Computer01, TestFramework.Net48)]
        public void CheckStartupDoesNotWaitForUnregistrationReplyAfterInvalidRegistrationReply(TestAppContext app)
        {
            var runner = app.CreateRunner(_output, commandLine: "--scenario 1");
            var endpoint = "DD_ETW_TEST_AGENT-" + Guid.NewGuid();
            runner.Environment.SetVariable(EnvironmentVariables.EtwReplayEndpoint, "\\\\.\\pipe\\" + endpoint);

            // the proxy never replies to the unregister command and keeps the pipe open until the profiler closes it:
            // if the profiler waited for that reply, the application would never exit and Run() would time out
            using var agent = MockDatadogAgent.CreateHttpAgent(runner.XUnitLogger);
            agent.StartEtwProxy(runner.XUnitLogger, endpoint, registrationReply: EtwProxyReply.InvalidMagic, unregistrationReply: EtwProxyReply.None);
            int unregisterCommandsCount = 0;
            agent.ProfilerUnregistered += (sender, e) => Interlocked.Increment(ref unregisterCommandsCount);

            runner.Run(agent);

            agent.ProfilerHasRegistered.Should().BeTrue();

            // best effort unregistration
            Volatile.Read(ref unregisterCommandsCount).Should().Be(1);
            ProfilerLogSet.Read(runner.Environment.LogDir).NativeProfiler
                .Should().ContainLine("Invalid reply from the Datadog Agent to the registration command")
                .And.ContainLine("Failed to start the ETW communication with the Datadog Agent")
                .And.NotContainLine("Registered with the Agent");
        }
    }
}
