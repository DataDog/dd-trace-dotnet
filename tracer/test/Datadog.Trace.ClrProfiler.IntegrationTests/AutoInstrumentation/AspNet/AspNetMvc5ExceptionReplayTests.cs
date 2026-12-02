// <copyright file="AspNetMvc5ExceptionReplayTests.cs" company="Datadog">
// Unless explicitly stated otherwise all files in this repository are licensed under the Apache 2 License.
// This product includes software developed at Datadog (https://www.datadoghq.com/). Copyright 2017 Datadog, Inc.
// </copyright>

#if NETFRAMEWORK
#pragma warning disable SA1402 // File may only contain a single class
#pragma warning disable SA1649 // File name must match first type name

using System;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Threading.Tasks;
using Datadog.Trace.Configuration;
using Datadog.Trace.TestHelpers;
using FluentAssertions;
using Xunit;
using Xunit.Abstractions;

namespace Datadog.Trace.ClrProfiler.IntegrationTests
{
    [Collection("IisTests")]
    public class AspNetMvc5ExceptionReplayClassicTests : AspNetMvc5ExceptionReplayTests
    {
        public AspNetMvc5ExceptionReplayClassicTests(IisFixture iisFixture, ITestOutputHelper output)
            : base(iisFixture, output, IisAppType.AspNetClassic)
        {
        }
    }

    [Collection("IisTests")]
    public class AspNetMvc5ExceptionReplayIntegratedTests : AspNetMvc5ExceptionReplayTests
    {
        public AspNetMvc5ExceptionReplayIntegratedTests(IisFixture iisFixture, ITestOutputHelper output)
            : base(iisFixture, output, IisAppType.AspNetIntegrated)
        {
        }
    }

    public abstract class AspNetMvc5ExceptionReplayTests : TestHelper, IClassFixture<IisFixture>, IAsyncLifetime
    {
        private const string FrameTagPrefix = "_dd.debug.error.";
        private const string SnapshotIdSuffix = ".snapshot_id";
        private const int MaxRequests = 15;
        private readonly IisFixture _iisFixture;
        private readonly IisAppType _appType;

        protected AspNetMvc5ExceptionReplayTests(IisFixture iisFixture, ITestOutputHelper output, IisAppType appType)
            : base("AspNetMvc5", @"test\test-applications\aspnet", output)
        {
            SetEnvironmentVariable(ConfigurationKeys.Debugger.ExceptionReplayEnabled, "true");
            SetEnvironmentVariable(ConfigurationKeys.Debugger.RateLimitSeconds, "0");
            SetEnvironmentVariable(ConfigurationKeys.Debugger.UploadFlushInterval, "1000");

            _iisFixture = iisFixture;
            _iisFixture.ShutdownPath = "/home/shutdown";
            _appType = appType;
        }

        // The async action fails after resuming on a thread pool thread, away from the thread that began the request.
        [SkippableTheory]
        [Trait("Category", "EndToEnd")]
        [Trait("RunOnWindows", "True")]
        [Trait("LoadFromGAC", "True")]
        [InlineData("/exception-replay/sync", new[] { "Sync", "SyncOuter", "SyncInner" })]
        [InlineData("/exception-replay/async", new[] { "Async", "AsyncOuter", "AsyncInner" })]
        public async Task CapturesTheFailingCallPath(string path, string[] callPath)
        {
            var agent = _iisFixture.Agent;
            Dictionary<string, string> capturedFrames = null;

            // The first failures only get the methods instrumented; a later one is captured.
            for (var request = 0; request < MaxRequests && capturedFrames is null; request++)
            {
                var spans = await GetWebServerSpans(_iisFixture.VirtualApplicationPath + path, agent, _iisFixture.HttpPort, HttpStatusCode.InternalServerError);
                foreach (var tag in spans.SelectMany(span => span.Tags).Where(tag => tag.Key.StartsWith("_dd.di") || tag.Key.StartsWith(FrameTagPrefix)).OrderBy(tag => tag.Key))
                {
                    Output.WriteLine($"Request {request}: {tag.Key} = {tag.Value}");
                }

                capturedFrames = spans.Select(GetCapturedFrames).FirstOrDefault(frames => frames.Count > 0);

                if (capturedFrames is null)
                {
                    await Task.Delay(TimeSpan.FromSeconds(1));
                }
            }

            capturedFrames.Should().NotBeNull();
            capturedFrames.Keys.Should().BeEquivalentTo(callPath);
            (await WaitForSnapshots(agent, capturedFrames.Values)).Should().BeTrue();
        }

        public Task InitializeAsync() => _iisFixture.TryStartIis(this, _appType);

        public Task DisposeAsync() => Task.CompletedTask;

        // The method of each frame that has a snapshot, mapped to its snapshot id. Frames without one, such as framework frames, are skipped.
        private static Dictionary<string, string> GetCapturedFrames(MockSpan span)
        {
            var frames = new Dictionary<string, string>();

            foreach (var tag in span.Tags.Where(tag => tag.Key.StartsWith(FrameTagPrefix) && tag.Key.EndsWith(SnapshotIdSuffix)))
            {
                var frameTagPrefix = tag.Key.Substring(0, tag.Key.Length - SnapshotIdSuffix.Length);
                var function = span.GetTag(frameTagPrefix + ".frame_data.function");

                // An async frame is its state machine's MoveNext, in a type named like "<AsyncInner>d__5".
                var className = span.GetTag(frameTagPrefix + ".frame_data.class_name");
                var method = function == "MoveNext" && className.StartsWith("<") ? className.Substring(1, className.IndexOf('>') - 1) : function;
                frames[method] = tag.Value;
            }

            return frames;
        }

        private static async Task<bool> WaitForSnapshots(MockTracerAgent agent, ICollection<string> snapshotIds)
        {
            var deadline = DateTime.UtcNow.AddSeconds(30);

            while (DateTime.UtcNow < deadline)
            {
                var snapshots = agent.Snapshots;
                if (snapshotIds.All(id => snapshots.Any(snapshot => snapshot.Contains(id))))
                {
                    return true;
                }

                await Task.Delay(200);
            }

            return false;
        }
    }
}
#endif
