// <copyright file="ActivityTests.cs" company="Datadog">
// Unless explicitly stated otherwise all files in this repository are licensed under the Apache 2 License.
// This product includes software developed at Datadog (https://www.datadoghq.com/). Copyright 2017 Datadog, Inc.
// </copyright>

using System;
using System.Threading.Tasks;
using Datadog.Trace.Configuration;
using Datadog.Trace.Propagators;
using Datadog.Trace.TestHelpers;
using Datadog.Trace.TestHelpers.TestTracer;
using Datadog.Trace.Util;
using FluentAssertions;
using Xunit;
using SD = System.Diagnostics;

namespace Datadog.Trace.Tests
{
#if NETCOREAPP2_1
    // These tests triggers a Jit bug in ARM64 version of NETCOREAPP2.1
    // We don't support ARM64 < netcoreapp3.1 so we skip these tests for not being required.
    [Trait("Category", "ArmUnsupported")]
#endif
    [Collection(nameof(ActivityTestsCollection))]
    [TracerRestorer]
    public class ActivityTests : IClassFixture<ActivityTests.ActivityFixture>
    {
        private readonly ActivityFixture _fixture;

        public ActivityTests(ActivityFixture fixture)
        {
            _fixture = fixture;
        }

        [SkippableFact]
        public async Task SimpleActivitiesAndSpansTest()
        {
            // macos 12 is crazy flaky around timings
            // We should unskip this once we have resolved the issues around Hierarchical IDs
            SkipOn.Platform(SkipOn.PlatformValue.MacOs);

            var settings = new TracerSettings();
            await using var tracer = TracerHelper.CreateWithFakeAgent(settings);
            Tracer.UnsafeSetTracerInstance(tracer);

            Tracer.Instance.ActiveScope.Should().BeNull();

            SD.Activity myActivity = null;
            IScope scopeFromActivity = null;
            try
            {
                // Create activity as a base of the trace
                myActivity = new SD.Activity("Custom activity");

                // Set some tags before start
                myActivity.AddTag("BeforeStartTag", "MyValue");

                // Start activity
                _fixture.StartActivity(myActivity);

                // Set some tags after start
                myActivity.AddTag("AfterStartTag", "MyValue");

                // An activity should create a new datadog scope
                Tracer.Instance.ActiveScope.Should().NotBeNull();

                // Extract values for assertions
                var traceId = myActivity.TraceId.ToString();
                var spanId = myActivity.SpanId.ToString();
                HexString.TryParseUInt64(traceId.Substring(16), out var traceIdInULong);
                HexString.TryParseUInt64(spanId, out var spanIdInULong);

                // Assert scope created from activity
                scopeFromActivity = Tracer.Instance.ActiveScope;
                scopeFromActivity.Span.TraceId.Should().Be(traceIdInULong);
                scopeFromActivity.Span.SpanId.Should().Be(spanIdInULong);
                ((Span)scopeFromActivity.Span).Context.RawTraceId.Should().Be(traceId);
                scopeFromActivity.Span.OperationName.Should().Be("Custom activity");

                // Create datadog span as a child
                using (var scope = Tracer.Instance.StartActive("New operation"))
                {
                    // Assert TraceId and parent span id
                    scope.Span.TraceId.Should().Be(traceIdInULong);
                    ((Span)scope.Span).Context.ParentId.Should().Be(spanIdInULong);
                    ((Span)scope.Span).Context.RawTraceId.Should().Be(traceId);

                    // Create a new child activity as child of span
                    SD.Activity childActivity = null;
                    IScope scopeFromChildActivity = null;
                    try
                    {
                        childActivity = new SD.Activity("Child activity");
                        childActivity.AddTag("BeforeStartTag", "MyValue");
                        _fixture.StartActivity(childActivity);
                        childActivity.AddTag("AfterStartTag", "MyValue");

                        // An activity should create a new datadog scope
                        Tracer.Instance.ActiveScope.Should().NotBeNull();

                        // Assert trace id and parent span id
                        childActivity.TraceId.ToString().Should().Be(traceId);
                        childActivity.ParentSpanId.ToString().Should().Be(scope.Span.SpanId.ToString("x16"));

                        // Assert scope created from activity
                        scopeFromChildActivity = Tracer.Instance.ActiveScope;
                        scopeFromChildActivity.Span.TraceId.Should().Be(traceIdInULong);
                        HexString.TryParseUInt64(childActivity.SpanId.ToString(), out var childActivitySpanId);
                        scopeFromChildActivity.Span.SpanId.Should().Be(childActivitySpanId);
                        ((Span)scopeFromChildActivity.Span).Context.RawTraceId.Should().Be(traceId);
                        scopeFromChildActivity.Span.OperationName.Should().Be("Child activity");

                        Tracer.Instance.ActiveScope.Should().NotBe(scope);
                    }
                    finally
                    {
                        _fixture.StopActivity(childActivity);

                        // Tags are copied on activity close.
                        scopeFromChildActivity?.Span.GetTag("BeforeStartTag").Should().Be("MyValue");
                        scopeFromChildActivity?.Span.GetTag("AfterStartTag").Should().Be("MyValue");
                    }

                    Tracer.Instance.ActiveScope.Should().Be(scope);
                }
            }
            finally
            {
                _fixture.StopActivity(myActivity);

                // Tags are copied on activity close.
                scopeFromActivity?.Span.GetTag("BeforeStartTag").Should().Be("MyValue");
                scopeFromActivity?.Span.GetTag("AfterStartTag").Should().Be("MyValue");
            }

            Tracer.Instance.ActiveScope.Should().BeNull();
        }

        [Fact]
        public async Task SimpleSpansAndActivitiesTest()
        {
            var settings = new TracerSettings();
            await using var tracer = TracerHelper.CreateWithFakeAgent(settings);
            Tracer.UnsafeSetTracerInstance(tracer);

            Tracer.Instance.ActiveScope.Should().BeNull();

            // Create datadog span as a child
            using (var scope = Tracer.Instance.StartActive("Root operation"))
            {
                Tracer.Instance.ActiveScope.Should().Be(scope);

                var traceId = scope.Span.TraceId;
                var spanId = scope.Span.SpanId;

                var hexTraceId = traceId.ToString("x32");
                var hexSpanId = spanId.ToString("x16");

                var traceId128 = (scope.Span as Span)?.TraceId128.ToString();

                // Create a new child activity as child of span
                SD.Activity childActivity = null;
                try
                {
                    childActivity = new SD.Activity("Child activity");
                    _fixture.StartActivity(childActivity);

                    // An activity should create a new datadog scope
                    Tracer.Instance.ActiveScope.Should().NotBe(scope);

                    // Assert trace id and parent span id
                    childActivity.TraceId.ToString().Should().Be(traceId128);
                    childActivity.ParentSpanId.ToString().Should().Be(hexSpanId);
                    HexString.TryParseUInt64(childActivity.SpanId.ToString(), out var spanIdInULong);

                    // Assert scope created from activity
                    var scopeFromChildActivity = Tracer.Instance.ActiveScope;
                    scopeFromChildActivity.Span.TraceId.Should().Be(traceId);
                    scopeFromChildActivity.Span.SpanId.Should().Be(spanIdInULong);
                    ((Span)scopeFromChildActivity.Span).Context.RawTraceId.Should().Be(traceId128);
                    scopeFromChildActivity.Span.OperationName.Should().Be("Child activity");

                    // Create datadog span as a child
                    using (var childScope = Tracer.Instance.StartActive("New operation"))
                    {
                        // Assert TraceId and parent span id
                        childScope.Span.TraceId.Should().Be(traceId);
                        ((Span)childScope.Span).Context.ParentId.Should().Be(spanIdInULong);
                        ((Span)childScope.Span).Context.RawTraceId.Should().Be(traceId128);
                    }
                }
                finally
                {
                    _fixture.StopActivity(childActivity);
                }

                Tracer.Instance.ActiveScope.Should().Be(scope);
            }

            Tracer.Instance.ActiveScope.Should().BeNull();
        }

#if NET5_0_OR_GREATER
        [Fact]
        public async Task ActivitySourceActivity_CreatesSpan()
        {
            await using var tracer = TracerHelper.CreateWithFakeAgent(new TracerSettings());
            Tracer.UnsafeSetTracerInstance(tracer);

            using var source = new SD.ActivitySource("ActivityTests.CustomSource");
            using (var activity = source.StartActivity("Custom source activity"))
            {
                activity.Should().NotBeNull();
                Tracer.Instance.ActiveScope.Should().NotBeNull();
                Tracer.Instance.ActiveScope!.Span.OperationName.Should().Be("Custom source activity");
            }

            Tracer.Instance.ActiveScope.Should().BeNull();
        }

        [Fact]
        public async Task ActivitySourcesWithTheSameName_AllCreateSpans()
        {
            await using var tracer = TracerHelper.CreateWithFakeAgent(new TracerSettings());
            Tracer.UnsafeSetTracerInstance(tracer);

            using var first = new SD.ActivitySource("ActivityTests.DuplicateSource");
            using var second = new SD.ActivitySource("ActivityTests.DuplicateSource");

            foreach (var source in new[] { first, second })
            {
                using (var activity = source.StartActivity("Duplicate source activity"))
                {
                    activity.Should().NotBeNull();
                    Tracer.Instance.ActiveScope!.Span.OperationName.Should().Be("Duplicate source activity");
                }

                Tracer.Instance.ActiveScope.Should().BeNull();
            }
        }

        [Theory]
        [InlineData("Microsoft.AspNetCore")]
        [InlineData("Grpc.Net.Client")]
        public async Task SampledIgnoredActivitySourceActivity_IsReparentedWithoutCreatingSpan(string sourceName)
        {
            await using var tracer = TracerHelper.CreateWithFakeAgent(new TracerSettings());
            Tracer.UnsafeSetTracerInstance(tracer);

            using var source = new SD.ActivitySource(sourceName);
            using var scope = Tracer.Instance.StartActive("Outer operation");
            var span = (Span)scope.Span;

            using (var activity = source.StartActivity("Ignored activity"))
            {
                activity.Should().NotBeNull();
                Tracer.Instance.ActiveScope.Should().BeSameAs(scope, "ignored activities should not create spans");
                activity!.TraceId.ToString().Should().Be(span.Context.RawTraceId);
                activity.ParentSpanId.ToString().Should().Be(span.Context.RawSpanId);
            }

            Tracer.Instance.ActiveScope.Should().BeSameAs(scope);
        }

        [Theory]
        [InlineData("Npgsql")]
        [InlineData("RabbitMQ.Client.Publisher")]
        public async Task UnsampledIgnoredActivitySourceActivity_IsNotCreated(string sourceName)
        {
            await using var tracer = TracerHelper.CreateWithFakeAgent(new TracerSettings());
            Tracer.UnsafeSetTracerInstance(tracer);

            using var source = new SD.ActivitySource(sourceName);
            source.HasListeners().Should().BeTrue("the tracer still listens, so it can reparent activities other listeners create");

            using var scope = Tracer.Instance.StartActive("Outer operation");
            using var activity = source.StartActivity("Ignored activity");

            activity.Should().BeNull("no listener asked for the activity to be created");
            Tracer.Instance.ActiveScope.Should().BeSameAs(scope);
        }

        [Theory]
        [InlineData("Npgsql")]
        [InlineData("RabbitMQ.Client.Publisher")]
        public async Task UnsampledIgnoredActivitySourceActivity_IsReparentedWhenAnotherListenerSamplesIt(string sourceName)
        {
            await using var tracer = TracerHelper.CreateWithFakeAgent(new TracerSettings());
            Tracer.UnsafeSetTracerInstance(tracer);

            using var source = new SD.ActivitySource(sourceName);
            using var otherListener = new SD.ActivityListener
            {
                ShouldListenTo = s => ReferenceEquals(s, source),
                Sample = (ref SD.ActivityCreationOptions<SD.ActivityContext> _) => SD.ActivitySamplingResult.AllDataAndRecorded,
            };
            SD.ActivitySource.AddActivityListener(otherListener);

            using var scope = Tracer.Instance.StartActive("Outer operation");
            var span = (Span)scope.Span;

            using (var activity = source.StartActivity("Ignored activity"))
            {
                activity.Should().NotBeNull("the other listener asked for the activity to be created");
                Tracer.Instance.ActiveScope.Should().BeSameAs(scope, "ignored activities should not create spans");
                activity!.TraceId.ToString().Should().Be(span.Context.RawTraceId);
                activity.ParentSpanId.ToString().Should().Be(span.Context.RawSpanId);
            }

            Tracer.Instance.ActiveScope.Should().BeSameAs(scope);
        }
#endif

        public class ActivityFixture : IDisposable
        {
#if (NETCOREAPP2_0_OR_GREATER || NETFRAMEWORK) && !NET5_0_OR_GREATER
            private readonly SD.DiagnosticSource source = new SD.DiagnosticListener("ActivityFixture");
#endif

            public ActivityFixture()
            {
                Datadog.Trace.Activity.ActivityListener.Initialize();
            }

            public void Dispose()
            {
                Datadog.Trace.Activity.ActivityListener.StopListeners();
            }

            public void StartActivity(SD.Activity activity)
            {
                if (activity is null)
                {
                    return;
                }

#if (NETCOREAPP2_0_OR_GREATER || NETFRAMEWORK) && !NET5_0_OR_GREATER
                source.StartActivity(activity, null);
#else
                activity.Start();
#endif
            }

            public void StopActivity(SD.Activity activity)
            {
                if (activity is null)
                {
                    return;
                }

#if (NETCOREAPP2_0_OR_GREATER || NETFRAMEWORK) && !NET5_0_OR_GREATER
                source.StopActivity(activity, null);
#else
                activity.Stop();
#endif
            }
        }
    }
}
