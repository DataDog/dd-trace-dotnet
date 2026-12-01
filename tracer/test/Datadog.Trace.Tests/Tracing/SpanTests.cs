// <copyright file="SpanTests.cs" company="Datadog">
// Unless explicitly stated otherwise all files in this repository are licensed under the Apache 2 License.
// This product includes software developed at Datadog (https://www.datadoghq.com/). Copyright 2017 Datadog, Inc.
// </copyright>

using System;
using System.Collections.Generic;
using System.Collections.Specialized;
using System.Diagnostics;
using System.Threading;
using System.Threading.Tasks;
using Datadog.Trace.Activity;
using Datadog.Trace.Agent;
using Datadog.Trace.Configuration;
using Datadog.Trace.Configuration.Telemetry;
using Datadog.Trace.Sampling;
using Datadog.Trace.TestHelpers.TestTracer;
using Datadog.Trace.Tests.Util;
using FluentAssertions;
using Moq;
using Xunit;
using Xunit.Abstractions;

namespace Datadog.Trace.Tests
{
    public class SpanTests : IAsyncLifetime
    {
        private readonly ITestOutputHelper _output;
        private readonly Mock<IAgentWriter> _writerMock;
        private readonly ScopedTracer _tracer;
        private readonly bool _useActivityStorage;
        private readonly List<Action> _cleanup = [];

        public SpanTests(ITestOutputHelper output)
            : this(output, useActivityStorage: false)
        {
        }

        protected SpanTests(ITestOutputHelper output, bool useActivityStorage)
        {
            _output = output;
            _useActivityStorage = useActivityStorage;

            var settings = TracerSettings.Create(new()
            {
                { ConfigurationKeys.PeerServiceDefaultsEnabled, "true" },
                { ConfigurationKeys.PeerServiceNameMappings, "a-peer-service:a-remmaped-peer-service" }
            });

            if (useActivityStorage)
            {
                settings.ExperimentalFeaturesEnabled.Add(ActivityBackingStore.FeatureName);
            }

            _writerMock = new Mock<IAgentWriter>();
            var samplerMock = new Mock<ITraceSampler>();

            _tracer = TracerHelper.Create(settings, _writerMock.Object, samplerMock.Object);
        }

        public Task InitializeAsync() => Task.CompletedTask;

        public async Task DisposeAsync()
        {
            for (var i = _cleanup.Count - 1; i >= 0; i--)
            {
                _cleanup[i]();
            }

            await _tracer.DisposeAsync();
        }

        [Fact]
        public void SetTag_KeyValue_KeyValueSet()
        {
            const string key = "Key";
            const string value = "Value";
            var span = StartSpan("Operation");
            Assert.Null(span.GetTag(key));

            span.SetTag(key, value);

            _writerMock.Verify(x => x.WriteTrace(It.IsAny<SpanCollection>()), Times.Never);
            span.GetTag(key).Should().Be(value);
        }

        [Fact]
        public void SetPeerServiceTag_CallsRemapper()
        {
            var span = StartSpan("Operation");
            Assert.Null(span.GetTag(Tags.PeerService));

            span.SetTag(Tags.PeerService, "a-peer-service");

            _writerMock.Verify(x => x.WriteTrace(It.IsAny<SpanCollection>()), Times.Never);
            span.GetTag(Tags.PeerService).Should().Be("a-remmaped-peer-service");
            span.GetTag(Tags.PeerServiceRemappedFrom).Should().Be("a-peer-service");
        }

        [Theory]
        [InlineData(Tags.Env, "trace-env")]
        [InlineData(Tags.Version, "trace-version")]
        [InlineData(Tags.Origin, "trace-origin")]
        public void SetTag_TraceMetadataIsStoredOnTraceContext(string key, string value)
        {
            var span = StartSpan("Operation");

            span.SetTag(key, value);

            span.GetTag(key).Should().Be(value);
            span.Tags.GetTag(key).Should().BeNull();
        }

        [Theory]
        [InlineData(Tags.ManualKeep, SamplingPriorityValues.UserKeep)]
        [InlineData(Tags.ManualDrop, SamplingPriorityValues.UserReject)]
        public void SetTag_ManualSamplingUpdatesTraceContext(string key, int expectedPriority)
        {
            var span = StartSpan("Operation");

            span.SetTag(key, "true");

            span.Context.TraceContext.SamplingPriority.Should().Be(expectedPriority);
            span.Tags.GetTag(key).Should().BeNull();
        }

        [Theory]
        [InlineData(Tags.Analytics, "true", 1.0)]
        [InlineData(Tags.Analytics, "false", 0.0)]
        [InlineData(Tags.Analytics, "0.25", 0.25)]
        [InlineData(Tags.Analytics, null, null)]
        [InlineData(Tags.Measured, "true", 1.0)]
        [InlineData(Tags.Measured, "false", 0.0)]
        [InlineData(Tags.Measured, null, null)]
        public void SetTag_NumericPseudoTagsUpdateMetrics(string key, string value, double? expected)
        {
            var span = StartSpan("Operation");
            span.SetMetric(key, 42);

            span.SetTag(key, value);

            span.GetMetric(key).Should().Be(expected);
            span.Tags.GetTag(key).Should().BeNull();
        }

        [Fact]
        public void SetTag_AfterFinishDoesNotChangeStoredValue()
        {
            var span = StartSpan("Operation");
            span.SetTag("key", "before");
            span.Finish();

            span.SetTag("key", "after");

            span.GetTag("key").Should().Be("before");
        }

        [Fact]
        public void AddLink_BeforeSpanFinished_IsSuccessful()
        {
            var parentScope = (Scope)StartActiveSpan("Parent");
            var childScope = (Scope)StartActiveSpan("Child");

            var parentSpan = parentScope.Span;
            var childSpan = childScope.Span;
            var spanLink = new SpanLink(parentSpan.Context);

            childSpan.AddLink(spanLink);
            childSpan.Finish();

            childSpan.SpanLinks.Should().ContainSingle().Which.Should().Match<SpanLink>(spanLink => spanLink.Context.TraceId128 == parentSpan.TraceId128 && spanLink.Context.SpanId == parentSpan.SpanId);
        }

        [Fact]
        public void AddLink_AfterSpanFinished_IsNoOp()
        {
            var parentScope = (Scope)StartActiveSpan("Parent");
            var childScope = (Scope)StartActiveSpan("Child");

            var parentSpan = parentScope.Span;
            var childSpan = childScope.Span;
            var spanLink = new SpanLink(parentSpan.Context);

            childSpan.Finish();
            childSpan.AddLink(spanLink);

            childSpan.SpanLinks.Should().BeNullOrEmpty();
        }

        [Fact]
        public void Finish_StartTimeInThePastWithNoEndTime_DurationProperlyComputed()
        {
            // The 100 additional milliseconds account for the clock precision
            var startTime = DateTimeOffset.UtcNow.AddMinutes(-1).AddMilliseconds(-100);
            var span = StartSpan("Operation", startTime: startTime);

            span.Finish();

            Assert.True(span.Duration >= TimeSpan.FromMinutes(1) && span.Duration < TimeSpan.FromMinutes(2));
        }

        [Fact]
        public async Task Finish_NoEndTimeProvided_SpanWriten()
        {
            var span = StartSpan("Operation");
            await Task.Delay(TimeSpan.FromMilliseconds(1));
            span.Finish();

            _writerMock.Verify(x => x.WriteTrace(in It.Ref<SpanCollection>.IsAny), Times.Once);
            Assert.True(span.Duration > TimeSpan.Zero);
        }

        [Fact]
        public void Finish_EndTimeProvided_SpanWritenWithCorrectDuration()
        {
            var startTime = DateTimeOffset.UtcNow;
            var endTime = DateTime.UtcNow.AddMilliseconds(10);
            var span = StartSpan("Operation", startTime: startTime);

            span.Finish(endTime);

            Assert.Equal(endTime - startTime, span.Duration);
        }

        [Fact]
        public void Finish_EndTimeInThePast_DurationIs0()
        {
            var startTime = DateTimeOffset.UtcNow;
            var endTime = DateTime.UtcNow.AddMilliseconds(-10);
            var span = StartSpan("Operation", startTime: startTime);

            span.Finish(endTime);

            Assert.Equal(TimeSpan.Zero, span.Duration);
        }

        [Fact]
        public void Accurate_Duration()
        {
            // Check that span has the same precision as stopwatch
            // The reasoning behind the test is: let's imagine that Span uses DateTime internally, with a 15 ms precision.
            // Depending on how it's implemented, for a time of 5 ms it will report either 0 ms or 15 ms.
            // If the former, then the first assertion will fail.If the latter, then the second assertion will fail.
            const int iterations = 10;

            // Sleeps just the right amount of time to be sure we do not exceed the precision of the stopwatch
            // Not using Thread.Sleep(1) because it has the same precision as DateTime, so it could skew the test
            static void Sleep()
            {
                var timestamp = Stopwatch.GetTimestamp();

                while (timestamp == Stopwatch.GetTimestamp())
                {
                    Thread.SpinWait(1);
                }
            }

            var stopwatch = new Stopwatch();

            for (int i = 0; i < iterations; i++)
            {
                TraceSpan span;

                using (span = StartSpan("Operation"))
                {
                    stopwatch.Restart();
                    Sleep();
                    stopwatch.Stop();
                }

                span.Duration.Should().BeGreaterOrEqualTo(stopwatch.Elapsed);

                stopwatch.Restart();
                using (span = StartSpan("Operation"))
                {
                    Sleep();
                }

                stopwatch.Stop();

                span.Duration.Should().BeLessOrEqualTo(stopwatch.Elapsed);
            }
        }

        [Fact]
        public void TopLevelSpans()
        {
            // local function to start active scope and set span's service name
            Scope StartActive(string operationName, string serviceName)
            {
                var scope = (Scope)StartActiveSpan(operationName);
                scope.Span.SetService(serviceName, null);
                return scope;
            }

            var spans = new List<(Scope Scope, bool IsTopLevel)>();

            spans.Add((StartActive(operationName: "Root", serviceName: "root"), true));
            spans.Add((StartActive(operationName: "Child1", serviceName: "root"), false));
            spans.Add((StartActive(operationName: "Child2", serviceName: "child"), true));
            spans.Add((StartActive(operationName: "Child3", serviceName: "child"), false));
            spans.Add((StartActive(operationName: "Child4", serviceName: "root"), true));

            foreach (var (scope, expectedResult) in spans)
            {
                scope.Span.Should().Match<TraceSpan>(s => s.IsTopLevel == expectedResult);
            }
        }

        [Fact]
        public void SpanIds_SingleSpanIsRoot()
        {
            TraceSpan span = StartSpan("Operation Galactic Storm");
            using (span)
            {
                span.SpanId.Should().NotBe(0);
                span.RootSpanId.Should().Be(span.SpanId);
            }
        }

        [Fact]
        public void SpanIds_SingleScopeIsRoot()
        {
            Scope scope = (Scope)StartActiveSpan("Operation Galactic Storm");
            var span = scope.Span;
            using (scope)
            {
                span.SpanId.Should().NotBe(0);
                span.RootSpanId.Should().Be(scope.Span.SpanId);
            }
        }

        [Fact]
        public void SpanIds_RemoteParentOfSpanIsNotLocalRoot()
        {
            const ulong remoteParentSpanId = 1234567890123456789;
            SpanContext remoteParentSpanCtx = new SpanContext(traceId: null, spanId: remoteParentSpanId);
            var span = StartSpan(operationName: "Operation Galactic Storm", parent: remoteParentSpanCtx);
            using (span)
            {
                span.SpanId.Should().NotBe(0);
                span.SpanId.Should().NotBe(remoteParentSpanId);                 // There is an expected 1 in 2^64 chance of this line failing
                span.RootSpanId.Should().Be(span.SpanId);
            }
        }

        [Fact]
        public void SpanIds_RemoteParentOfScopeIsNotLocalRoot()
        {
            const ulong remoteParentSpanId = 1234567890123456789;
            SpanContext remoteParentSpanCtx = new SpanContext(traceId: null, spanId: remoteParentSpanId);
            var spanCreationSettings = new SpanCreationSettings() { Parent = remoteParentSpanCtx };
            Scope scope = (Scope)StartActiveSpan(operationName: "Operation Galactic Storm", spanCreationSettings);
            var span = scope.Span;
            using (scope)
            {
                span.SpanId.Should().NotBe(0);
                span.SpanId.Should().NotBe(remoteParentSpanId);           // There is an expected 1 in 2^64 chance of this line failing
                span.RootSpanId.Should().Be(scope.Span.SpanId);
            }
        }

        [Fact]
        public void SpanIds_RootOfSpanHierarchy()
        {
            const ulong remoteParentSpanId = 1234567890123456789;
            SpanContext remoteParentSpanCtx = new SpanContext(traceId: null, spanId: remoteParentSpanId);

            using (TraceSpan span1 = StartSpan(operationName: "Operation Root", parent: remoteParentSpanCtx))
            using (TraceSpan span2 = StartSpan(operationName: "Operation Middle", parent: span1.Context))
            using (TraceSpan span3 = StartSpan(operationName: "Operation Leaf", parent: span2.Context))
            {
                span1.SpanId.Should().NotBe(0);
                span2.SpanId.Should().NotBe(0);
                span3.SpanId.Should().NotBe(0);

                span1.SpanId.Should().NotBe(remoteParentSpanId);                // There is an expected 1 in 2^64 chance of this line failing
                span2.SpanId.Should().NotBe(remoteParentSpanId);                // There is an expected 1 in 2^64 chance of this line failing
                span3.SpanId.Should().NotBe(remoteParentSpanId);                // There is an expected 1 in 2^64 chance of this line failing

                span1.RootSpanId.Should().Be(span1.SpanId);
                span2.RootSpanId.Should().Be(span1.SpanId);
                span3.RootSpanId.Should().Be(span1.SpanId);
            }
        }

        [Fact]
        public void SpanIds_RootOfScopeHierarchy()
        {
            using (Scope scope1 = (Scope)StartActiveSpan(operationName: "Operation Root"))
            using (Scope scope2 = (Scope)StartActiveSpan(operationName: "Operation Middle"))
            using (Scope scope3 = (Scope)StartActiveSpan(operationName: "Operation Leaf"))
            {
                scope1.Span.SpanId.Should().NotBe(0);
                scope2.Span.SpanId.Should().NotBe(0);
                scope3.Span.SpanId.Should().NotBe(0);

                var span1 = scope1.Span;
                var span2 = scope2.Span;
                var span3 = scope3.Span;

                span1.RootSpanId.Should().Be(scope1.Span.SpanId);
                span2.RootSpanId.Should().Be(scope1.Span.SpanId);
                span3.RootSpanId.Should().Be(scope1.Span.SpanId);
            }
        }

        [Fact]
        public void SpanIds_RootOfScopeSpanMixedHierarchy()
        {
            const ulong remoteParentSpanId = 1234567890123456789;
            SpanContext remoteParentSpanCtx = new SpanContext(traceId: null, spanId: remoteParentSpanId);
            var spanCreationSettings = new SpanCreationSettings() { Parent = remoteParentSpanCtx };

            using (Scope scope1 = (Scope)StartActiveSpan(operationName: "Operation Root", spanCreationSettings))
            using (TraceSpan span2 = StartSpan(operationName: "Operation Middle 1"))
            using (Scope scope3 = (Scope)StartActiveSpan(operationName: "Operation Middle 2"))
            using (TraceSpan span4 = StartSpan(operationName: "Operation Leaf"))
            {
                var span1 = scope1.Span;
                var span3 = scope3.Span;

                span1.SpanId.Should().NotBe(0);
                span2.SpanId.Should().NotBe(0);
                span3.SpanId.Should().NotBe(0);
                span4.SpanId.Should().NotBe(0);

                span1.SpanId.Should().NotBe(remoteParentSpanId);          // There is an expected 1 in 2^64 chance of this line failing
                span2.SpanId.Should().NotBe(remoteParentSpanId);                // There is an expected 1 in 2^64 chance of this line failing
                span3.SpanId.Should().NotBe(remoteParentSpanId);          // There is an expected 1 in 2^64 chance of this line failing
                span4.SpanId.Should().NotBe(remoteParentSpanId);                // There is an expected 1 in 2^64 chance of this line failing

                span1.Context.ParentId.Should().Be(remoteParentSpanId);   // Parent (not root) of S1 is remote
                span2.Context.ParentId.Should().Be(scope1.Span.SpanId);         // Parent of S2 is S1: it was created in an active S1-scope
                span3.Context.ParentId.Should().Be(scope1.Span.SpanId);   // Parent of S3 is also S1: it was created in an active S1 scope, S2 is not a scope
                span4.Context.ParentId.Should().Be(scope3.Span.SpanId);         // Parent of S4 is S3: it was created in an active S3-scope

                span1.RootSpanId.Should().Be(scope1.Span.SpanId);
                span2.RootSpanId.Should().Be(scope1.Span.SpanId);
                span3.RootSpanId.Should().Be(scope1.Span.SpanId);
                span4.RootSpanId.Should().Be(scope1.Span.SpanId);
            }
        }

        [Theory]
        [InlineData(0x1234567890abcdef, 0x1122334455667788, "1234567890abcdef1122334455667788")]
        [InlineData(0, 0x1122334455667788, "00000000000000001122334455667788")]
        public void GetTag_TraceId(ulong upper, ulong lower, string expected)
        {
            var traceId = new TraceId(upper, lower);
            var trace = new TraceContext(new StubDatadogTracer());
            var propagatedContext = new SpanContext(traceId, spanId: 1, samplingPriority: null, serviceName: null, origin: null);
            var childContext = new SpanContext(propagatedContext, trace, serviceName: null);
            var span = CreateSpan(childContext);

            span.GetTag(Tags.TraceId).Should().Be(expected);
        }

        [Fact]
        public void SetTag_Double()
        {
            var span = StartSpan(nameof(SetTag_Double));
            var stringKey = "StringTag";
            var stringValue = "My Tag";
            var numericKey = "NumericValue";
            var numericValue = int.MaxValue;

            // Write a normal string tag.
            span.SetTag(stringKey, stringValue);

            // Let's set the numeric value to the span (save it into the Metrics dictionary)
            span.SetTag(numericKey, numericValue);

            // The normal GetTag only look into the Meta dictionary.
            span.GetTag(stringKey).Should().Be(stringValue);
            span.GetTag(numericKey).Should().BeNull();
        }

        [Fact]
        public void AddEvent_BeforeSpanFinished_IsSuccessful()
        {
            var span = StartSpan("Operation");
            var eventName = "test_event";
            var eventTimestamp = new DateTimeOffset(2024, 1, 1, 0, 0, 0, TimeSpan.Zero);
            var eventAttributes = new List<KeyValuePair<string, object>> { new("key", "value") };
            var spanEvent = new SpanEvent(eventName, eventTimestamp, eventAttributes);

            span.AddEvent(spanEvent);
            span.Finish();

            var addedEvent = span.SpanEvents.Should().ContainSingle().Which;
            addedEvent.Name.Should().Be(eventName);
            addedEvent.Timestamp.Should().Be(eventTimestamp);
            addedEvent.Attributes.Should().Equal(eventAttributes);
        }

        [Fact]
        public void AddEvent_AfterSpanFinished_IsNoOp()
        {
            var span = StartSpan("Operation");
            span.Finish();

            var eventName = "test_event";
            var eventTimestamp = new DateTimeOffset(2024, 1, 1, 0, 0, 0, TimeSpan.Zero);
            var eventAttributes = new List<KeyValuePair<string, object>> { new("key", "value") };
            var spanEvent = new SpanEvent(eventName, eventTimestamp, eventAttributes);

            span.AddEvent(spanEvent);

            span.SpanEvents.Should().BeNullOrEmpty();
        }

        [Theory]
        [CombinatorialData]
        public void SetException_DefaultSemantics_SetsErrorTags(bool markAsError)
        {
            var span = CreateSpan();
            var exception = new InvalidOperationException("test message");

            span.SetException(exception, markAsError);

            span.Error.Should().Be(markAsError);
            span.GetTag(Tags.ErrorMsg).Should().Be(exception.Message);
            span.GetTag(Tags.ErrorType).Should().Be(exception.GetType().ToString());
            span.GetTag(Tags.ErrorStack).Should().Be(exception.ToString());
            span.SpanEvents.Should().BeNullOrEmpty();
        }

        [Theory]
        [CombinatorialData]
        public void SetException_OtelSemantics_CreatesSpanEventInsteadOfTags(bool markAsError)
        {
            var span = CreateSpan(openTelemetrySemanticsEnabled: true);
            var exception = new InvalidOperationException("test message");

            span.SetException(exception, markAsError);

            span.Error.Should().Be(markAsError);
            span.GetTag(Tags.ErrorMsg).Should().BeNull();
            span.GetTag(Tags.ErrorType).Should().BeNull();
            span.GetTag(Tags.ErrorStack).Should().BeNull();
            span.SpanEvents.Should().ContainSingle();
        }

        [Fact]
        public void SetException_OtelSemantics_SpanEventHasCorrectNameAndAttributes()
        {
            var span = CreateSpan(openTelemetrySemanticsEnabled: true);
            var exception = new InvalidOperationException("test message");

            span.SetException(exception, markAsError: true);

            var ev = span.SpanEvents.Should().ContainSingle().Subject;
            ev.Name.Should().Be("exception");
            ev.Attributes.Should().Contain(a => a.Key == "exception.type" && (string)a.Value == exception.GetType().ToString());
            ev.Attributes.Should().Contain(a => a.Key == "exception.message" && (string)a.Value == exception.Message);
            ev.Attributes.Should().Contain(a => a.Key == "exception.stacktrace" && (string)a.Value == exception.ToString());
        }

        private TraceSpan StartSpan(string operationName, ISpanContext parent = null, DateTimeOffset? startTime = null)
        {
            // Detach the manual scope without finishing its Activity-backed span.
            using var scope = _useActivityStorage
                                  ? (Scope)_tracer.StartActive(operationName, new SpanCreationSettings { Parent = parent, StartTime = startTime, FinishOnClose = false })
                                  : null;
            var span = scope?.Span ?? _tracer.StartSpan(operationName, parent: parent, startTime: startTime);

            _cleanup.Add(span.Dispose);
            AssertStorage(span);
            return span;
        }

        private IScope StartActiveSpan(string operationName, SpanCreationSettings settings = default)
        {
            var scope = (Scope)_tracer.StartActive(operationName, settings);
            _cleanup.Add(scope.Dispose);
            AssertStorage(scope.Span);
            return scope;
        }

        private TraceSpan CreateSpan(SpanContext context, bool openTelemetrySemanticsEnabled = false)
        {
            var activity = _useActivityStorage
                               ? ActivityBackingStore.TryStart(_tracer, "span.contract", context.Parent ?? SpanContext.None, context.TraceContext.Clock.UtcNow)
                               : null;
            if (activity is not null)
            {
                context = activity.Context;

                // Constructor-only tests do not register the span with its TraceContext.
                // Stop the backing Activity without closing an unregistered Datadog span.
                _cleanup.Add(() => activity.Finish(TimeSpan.Zero));
            }

            TraceSpan span = activity is null
                                 ? new TraceSpan(context, start: null, tags: null, links: null, openTelemetrySemanticsEnabled)
                                 : new ActivityBackedSpan(activity, openTelemetrySemanticsEnabled);
            AssertStorage(span);
            return span;
        }

        private TraceSpan CreateSpan(bool openTelemetrySemanticsEnabled = false)
        {
            var trace = new TraceContext(new StubDatadogTracer());
            var propagatedContext = new SpanContext(new TraceId(0, 1), spanId: 1, samplingPriority: null, serviceName: null, origin: null);
            var context = new SpanContext(propagatedContext, trace, serviceName: null);
            return CreateSpan(context, openTelemetrySemanticsEnabled);
        }

        private void AssertStorage(TraceSpan span)
        {
            (span.ActivityBackingStore is not null).Should().Be(_useActivityStorage, "the span must use the selected storage");
        }
    }
}
