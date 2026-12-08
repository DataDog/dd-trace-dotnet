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
using Datadog.Trace.Agent;
using Datadog.Trace.Agent.MessagePack;
using Datadog.Trace.Configuration;
using Datadog.Trace.Configuration.Telemetry;
using Datadog.Trace.ExtensionMethods;
using Datadog.Trace.OpenTelemetry.Traces;
using Datadog.Trace.Sampling;
using Datadog.Trace.TestHelpers;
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

        public SpanTests(ITestOutputHelper output)
        {
            _output = output;

            var settings = TracerSettings.Create(new()
            {
                { ConfigurationKeys.PeerServiceDefaultsEnabled, "true" },
                { ConfigurationKeys.PeerServiceNameMappings, "a-peer-service:a-remmaped-peer-service" }
            });

            _writerMock = new Mock<IAgentWriter>();
            var samplerMock = new Mock<ITraceSampler>();

            _tracer = TracerHelper.Create(settings, _writerMock.Object, samplerMock.Object);
        }

        public Task InitializeAsync() => Task.CompletedTask;

        public async Task DisposeAsync() => await _tracer.DisposeAsync();

        [Fact]
        public void SetTag_KeyValue_KeyValueSet()
        {
            const string key = "Key";
            const string value = "Value";
            var span = _tracer.StartSpan("Operation");
            Assert.Null(span.GetTag(key));

            span.SetTag(key, value);

            _writerMock.Verify(x => x.WriteTrace(It.IsAny<SpanCollection>()), Times.Never);
            span.GetTag(key).Should().Be(value);
        }

        [Fact]
        public void SetPeerServiceTag_CallsRemapper()
        {
            var span = _tracer.StartSpan("Operation");
            Assert.Null(span.GetTag(Tags.PeerService));

            span.SetTag(Tags.PeerService, "a-peer-service");

            _writerMock.Verify(x => x.WriteTrace(It.IsAny<SpanCollection>()), Times.Never);
            span.GetTag(Tags.PeerService).Should().Be("a-remmaped-peer-service");
            span.GetTag(Tags.PeerServiceRemappedFrom).Should().Be("a-peer-service");
        }

        [Fact]
        public void AddLink_BeforeSpanFinished_IsSuccessful()
        {
            var parentScope = (Scope)_tracer.StartActive("Parent");
            var childScope = (Scope)_tracer.StartActive("Child");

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
            var parentScope = (Scope)_tracer.StartActive("Parent");
            var childScope = (Scope)_tracer.StartActive("Child");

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
            var span = _tracer.StartSpan("Operation", startTime: startTime);

            span.Finish();

            Assert.True(span.Duration >= TimeSpan.FromMinutes(1) && span.Duration < TimeSpan.FromMinutes(2));
        }

        [Fact]
        public async Task Finish_NoEndTimeProvided_SpanWriten()
        {
            var span = _tracer.StartSpan("Operation");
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
            var span = _tracer.StartSpan("Operation", startTime: startTime);

            span.Finish(endTime);

            Assert.Equal(endTime - startTime, span.Duration);
        }

        [Fact]
        public void Finish_EndTimeInThePast_DurationIs0()
        {
            var startTime = DateTimeOffset.UtcNow;
            var endTime = DateTime.UtcNow.AddMilliseconds(-10);
            var span = _tracer.StartSpan("Operation", startTime: startTime);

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
                Span span;

                using (span = _tracer.StartSpan("Operation"))
                {
                    stopwatch.Restart();
                    Sleep();
                    stopwatch.Stop();
                }

                span.Duration.Should().BeGreaterOrEqualTo(stopwatch.Elapsed);

                stopwatch.Restart();
                using (span = _tracer.StartSpan("Operation"))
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
                var scope = (Scope)_tracer.StartActive(operationName);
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
                scope.Span.Should().Match<Span>(s => s.IsTopLevel == expectedResult);
            }
        }

        [Fact]
        public void SpanIds_SingleSpanIsRoot()
        {
            Span span = _tracer.StartSpan("Operation Galactic Storm");
            using (span)
            {
                span.SpanId.Should().NotBe(0);
                span.RootSpanId.Should().Be(span.SpanId);
            }
        }

        [Fact]
        public void SpanIds_SingleScopeIsRoot()
        {
            Scope scope = (Scope)_tracer.StartActive("Operation Galactic Storm");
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
            var span = _tracer.StartSpan(operationName: "Operation Galactic Storm", parent: remoteParentSpanCtx);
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
            Scope scope = (Scope)_tracer.StartActive(operationName: "Operation Galactic Storm", spanCreationSettings);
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

            using (Span span1 = _tracer.StartSpan(operationName: "Operation Root", parent: remoteParentSpanCtx))
            using (Span span2 = _tracer.StartSpan(operationName: "Operation Middle", parent: span1.Context))
            using (Span span3 = _tracer.StartSpan(operationName: "Operation Leaf", parent: span2.Context))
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
            using (Scope scope1 = (Scope)_tracer.StartActive(operationName: "Operation Root"))
            using (Scope scope2 = (Scope)_tracer.StartActive(operationName: "Operation Middle"))
            using (Scope scope3 = (Scope)_tracer.StartActive(operationName: "Operation Leaf"))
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

            using (Scope scope1 = (Scope)_tracer.StartActive(operationName: "Operation Root", spanCreationSettings))
            using (Span span2 = _tracer.StartSpan(operationName: "Operation Middle 1"))
            using (Scope scope3 = (Scope)_tracer.StartActive(operationName: "Operation Middle 2"))
            using (Span span4 = _tracer.StartSpan(operationName: "Operation Leaf"))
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
            var span = new Span(childContext, start: null);

            span.GetTag(Tags.TraceId).Should().Be(expected);
        }

        [Fact]
        public void SetTag_Double()
        {
            var span = _tracer.StartSpan(nameof(SetTag_Double));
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
            var span = _tracer.StartSpan("Operation");
            var eventName = "test_event";
            var eventTimestamp = new DateTimeOffset(2024, 1, 1, 0, 0, 0, TimeSpan.Zero);
            var eventAttributes = new List<KeyValuePair<string, object>> { new("key", "value") };
            var spanEvent = new SpanEvent(eventName, eventTimestamp, eventAttributes);

            span.AddEvent(spanEvent);
            span.Finish();

            span.SpanEvents.Should().ContainSingle().Which.Should().Match<SpanEvent>(e =>
                e.Name == eventName &&
                e.Timestamp == eventTimestamp &&
                e.Attributes == eventAttributes);
        }

        [Fact]
        public void AddEvent_AfterSpanFinished_IsNoOp()
        {
            var span = _tracer.StartSpan("Operation");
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
            span.Status.Should().Be(markAsError ? Status.Error.WithDescription(exception.Message) : Status.Unset);
            span.GetTag(Tags.ErrorMsg).Should().Be(exception.Message);
            span.Tags.GetTag(Tags.ErrorMsg).Should().Be(markAsError ? null : exception.Message);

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
            span.Status.Should().Be(markAsError ? Status.Error : Status.Unset);
            span.GetTag(Tags.ErrorMsg).Should().BeNull();
            span.GetTag(Tags.ErrorType).Should().BeNull();
            span.GetTag(Tags.ErrorStack).Should().BeNull();
            span.SpanEvents.Should().ContainSingle();
        }

        [Fact]
        public void SetException_AggregateException_UsesFirstInnerExceptionMessageInStatus()
        {
            var span = CreateSpan();
            var inner = new InvalidOperationException("inner error");
            var aggregate = new AggregateException("outer error", inner);

            span.SetException(aggregate);

            span.Status.Should().Be(Status.Error.WithDescription("inner error"));
            span.GetTag(Tags.ErrorMsg).Should().Be("inner error");
            span.Tags.GetTag(Tags.ErrorMsg).Should().BeNull();
        }

        [Fact]
        public void SetStatus_DirectAssignmentAndDescriptionSemantics()
        {
            var span = CreateSpan();
            span.Status.Should().Be(Status.Unset);
            span.Error.Should().BeFalse();

            span.SetStatus(Status.Ok, "ignored description");
            span.Status.Should().Be(Status.Ok);
            span.Status.Description.Should().BeNull();
            span.Error.Should().BeFalse();

            span.SetStatus(Status.Error.WithDescription("from status"));
            span.Status.Should().Be(Status.Error.WithDescription("from status"));
            span.Error.Should().BeTrue();
            span.GetTag(Tags.ErrorMsg).Should().Be("from status");

            span.SetStatus(Status.Error.WithDescription("old"), "overridden");
            span.Status.Should().Be(Status.Error.WithDescription("overridden"));
            span.GetTag(Tags.ErrorMsg).Should().Be("overridden");

            // Direct reassignment allows transitioning out of Ok or Error without OTel lock-in;
            // under Datadog semantics, clearing Error preserves the previous description in Tags.ErrorMsg.
            span.SetStatus(Status.Ok);
            span.Status.Should().Be(Status.Ok);
            span.Status.Description.Should().BeNull();
            span.Error.Should().BeFalse();
            span.GetTag(Tags.ErrorMsg).Should().Be("overridden");
            span.Tags.GetTag(Tags.ErrorMsg).Should().Be("overridden");

            span.SetStatus(Status.Error, "failed again");
            span.SetStatus(Status.Unset);
            span.Status.Should().Be(Status.Unset);
            span.Status.Description.Should().BeNull();
            span.Error.Should().BeFalse();
            span.GetTag(Tags.ErrorMsg).Should().Be("failed again");
            span.Tags.GetTag(Tags.ErrorMsg).Should().Be("failed again");
        }

        [Theory]
        [CombinatorialData]
        public void SetStatus_TransitionFromErrorToNonError_PreservesErrorMsgOnlyInDatadogSemantics(
            bool openTelemetrySemanticsEnabled,
            bool transitionToOk)
        {
            var span = CreateSpan(openTelemetrySemanticsEnabled: openTelemetrySemanticsEnabled);
            span.SetStatus(Status.Error, "boom");

            var targetStatus = transitionToOk ? Status.Ok : Status.Unset;
            span.SetStatus(targetStatus);

            span.Status.Should().Be(targetStatus);
            span.Status.Description.Should().BeNull();
            span.Error.Should().BeFalse();

            var formatter = SpanFormatterResolver.Instance.GetFormatter<TraceChunkModel>();
            var traceChunk = new TraceChunkModel(new SpanCollection([span]));
            byte[] bytes = [];
            var length = formatter.Serialize(ref bytes, 0, traceChunk, SpanFormatterResolver.Instance);
            var serialized = global::MessagePack.MessagePackSerializer.Deserialize<MockSpan[]>(new ArraySegment<byte>(bytes, 0, length));

            serialized.Should().ContainSingle();
            serialized[0].Error.Should().Be(0);

            if (openTelemetrySemanticsEnabled)
            {
                span.GetTag(Tags.ErrorMsg).Should().BeNull();
                span.Tags.GetTag(Tags.ErrorMsg).Should().BeNull();
                CountMetaKeyOccurrences(bytes, length, Tags.ErrorMsg).Should().Be(0);
                serialized[0].Tags.Should().NotContainKey(Tags.ErrorMsg);
            }
            else
            {
                span.GetTag(Tags.ErrorMsg).Should().Be("boom");
                span.Tags.GetTag(Tags.ErrorMsg).Should().Be("boom");
                CountMetaKeyOccurrences(bytes, length, Tags.ErrorMsg).Should().Be(1);
                serialized[0].Tags.Should().ContainKey(Tags.ErrorMsg).WhoseValue.Should().Be("boom");
            }
        }

        [Fact]
        public void ISpanError_PreservesBackwardCompatibilityWithStatusAndErrorMsgTag()
        {
            var span = CreateSpan();
            ISpan ispan = span;

            // Pre-existing error.msg tag on non-error span is stored in Tags until promoted into Status.Description
            ispan.SetTag(Tags.ErrorMsg, "prior message");
            span.Status.Should().Be(Status.Unset);
            span.Tags.GetTag(Tags.ErrorMsg).Should().Be("prior message");
            span.GetTag(Tags.ErrorMsg).Should().Be("prior message");

            ispan.Error = true;
            span.Error.Should().BeTrue();
            span.Status.Should().Be(Status.Error.WithDescription("prior message"));
            span.Tags.GetTag(Tags.ErrorMsg).Should().BeNull();
            span.GetTag(Tags.ErrorMsg).Should().Be("prior message");

            // Re-setting Error = true preserves existing description
            ispan.Error = true;
            span.Status.Should().Be(Status.Error.WithDescription("prior message"));

            // Setting Error = false clears Error to Unset and preserves error.msg in Tags under Datadog semantics
            ispan.Error = false;
            span.Error.Should().BeFalse();
            span.Status.Should().Be(Status.Unset);
            span.Status.Description.Should().BeNull();
            span.GetTag(Tags.ErrorMsg).Should().Be("prior message");
            span.Tags.GetTag(Tags.ErrorMsg).Should().Be("prior message");

            // Setting Error = false does not overwrite Status.Ok
            span.SetStatus(Status.Ok);
            ispan.Error = false;
            span.Status.Should().Be(Status.Ok);
        }

        [Fact]
        public void SetTagErrorMsg_OnErrorSpan_UpdatesStatusDescriptionWithoutWritingToTags()
        {
            var span = CreateSpan();
            span.SetStatus(Status.Error, "initial");

            span.SetTag(Tags.ErrorMsg, "updated");
            span.Status.Should().Be(Status.Error.WithDescription("updated"));
            span.GetTag(Tags.ErrorMsg).Should().Be("updated");
            span.Tags.GetTag(Tags.ErrorMsg).Should().BeNull();

            span.SetTag(Tags.ErrorMsg, null);
            span.Status.Should().Be(Status.Error);
            span.Status.Description.Should().BeNull();
            span.GetTag(Tags.ErrorMsg).Should().BeNull();
        }

        [Theory]
        [CombinatorialData]
        public void SetHttpStatusCode_ErrorStatus_SetsStatusAndPromotesPriorErrorMsg(bool openTelemetrySemanticsEnabled)
        {
            var settings = new TracerSettings().Manager.InitialMutableSettings;

            var span = CreateSpan(openTelemetrySemanticsEnabled: openTelemetrySemanticsEnabled);
            span.SetHttpStatusCode(500, isServer: true, settings);

            span.Error.Should().BeTrue();
            if (openTelemetrySemanticsEnabled)
            {
                span.Status.Should().Be(Status.Error);
                span.GetTag(Tags.ErrorType).Should().Be("500");
                span.GetTag(Tags.ErrorMsg).Should().BeNull();
            }
            else
            {
                span.Status.Should().Be(Status.Error.WithDescription("The HTTP response has status code 500."));
                span.GetTag(Tags.ErrorMsg).Should().Be("The HTTP response has status code 500.");
                span.Tags.GetTag(Tags.ErrorMsg).Should().BeNull();
            }

            if (!openTelemetrySemanticsEnabled)
            {
                // Protocol error recorded with markAsError: false before HTTP status code is known
                var promotedSpan = CreateSpan(openTelemetrySemanticsEnabled: false);
                promotedSpan.SetException(new InvalidOperationException("bad request"), markAsError: false);
                promotedSpan.Status.Should().Be(Status.Unset);
                promotedSpan.GetTag(Tags.ErrorMsg).Should().Be("bad request");
                promotedSpan.Tags.GetTag(Tags.ErrorMsg).Should().Be("bad request");

                promotedSpan.SetHttpStatusCode(400, isServer: false, settings);
                promotedSpan.Status.Should().Be(Status.Error.WithDescription("bad request"));
                promotedSpan.GetTag(Tags.ErrorMsg).Should().Be("bad request");
                promotedSpan.Tags.GetTag(Tags.ErrorMsg).Should().BeNull();
            }
        }

        [Fact]
        public void SetHttpStatusCode_OtelSemantics_PreservesExistingErrorMsgWithoutSynthesizingDescription()
        {
            var settings = new TracerSettings().Manager.InitialMutableSettings;

            var spanWithPriorErrorMsg = CreateSpan(openTelemetrySemanticsEnabled: true);
            spanWithPriorErrorMsg.SetTag(Tags.ErrorMsg, "details");
            spanWithPriorErrorMsg.Status.Should().Be(Status.Unset);

            spanWithPriorErrorMsg.SetHttpStatusCode(500, isServer: true, settings);

            spanWithPriorErrorMsg.Status.Should().Be(Status.Error.WithDescription("details"));
            spanWithPriorErrorMsg.GetTag(Tags.ErrorMsg).Should().Be("details");
            spanWithPriorErrorMsg.Tags.GetTag(Tags.ErrorMsg).Should().BeNull();
            spanWithPriorErrorMsg.GetTag(Tags.ErrorType).Should().Be("500");

            var spanWithoutPriorErrorMsg = CreateSpan(openTelemetrySemanticsEnabled: true);
            spanWithoutPriorErrorMsg.SetHttpStatusCode(500, isServer: true, settings);

            spanWithoutPriorErrorMsg.Status.Should().Be(Status.Error);
            spanWithoutPriorErrorMsg.Status.Description.Should().BeNull();
            spanWithoutPriorErrorMsg.GetTag(Tags.ErrorMsg).Should().BeNull();
        }

        [Fact]
        public void SetException_OtelSemantics_PreservesExistingErrorMsgAndRecordsExceptionEvent()
        {
            var spanWithPriorErrorMsg = CreateSpan(openTelemetrySemanticsEnabled: true);
            spanWithPriorErrorMsg.SetTag(Tags.ErrorMsg, "details");
            spanWithPriorErrorMsg.Status.Should().Be(Status.Unset);

            var exception = new InvalidOperationException("boom");
            spanWithPriorErrorMsg.SetException(exception, markAsError: true);

            spanWithPriorErrorMsg.Status.Should().Be(Status.Error.WithDescription("details"));
            spanWithPriorErrorMsg.GetTag(Tags.ErrorMsg).Should().Be("details");
            spanWithPriorErrorMsg.Tags.GetTag(Tags.ErrorMsg).Should().BeNull();

            var ev = spanWithPriorErrorMsg.SpanEvents.Should().ContainSingle().Subject;
            ev.Name.Should().Be("exception");
            ev.Attributes.Should().Contain(a => a.Key == "exception.type" && (string)a.Value == exception.GetType().ToString());
            ev.Attributes.Should().Contain(a => a.Key == "exception.message" && (string)a.Value == exception.Message);
            ev.Attributes.Should().Contain(a => a.Key == "exception.stacktrace" && (string)a.Value == exception.ToString());

            var spanWithoutPriorErrorMsg = CreateSpan(openTelemetrySemanticsEnabled: true);
            spanWithoutPriorErrorMsg.SetException(exception, markAsError: true);

            spanWithoutPriorErrorMsg.Status.Should().Be(Status.Error);
            spanWithoutPriorErrorMsg.Status.Description.Should().BeNull();
            spanWithoutPriorErrorMsg.GetTag(Tags.ErrorMsg).Should().BeNull();
            spanWithoutPriorErrorMsg.SpanEvents.Should().ContainSingle();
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

        private static int CountMetaKeyOccurrences(byte[] bytes, int length, string targetKey)
        {
            var offset = 0;
            var spanCount = Datadog.Trace.Vendors.MessagePack.MessagePackBinary.ReadArrayHeader(bytes, offset, out var readSize);
            offset += readSize;
            var occurrences = 0;

            for (var s = 0; s < spanCount; s++)
            {
                var fieldCount = Datadog.Trace.Vendors.MessagePack.MessagePackBinary.ReadMapHeader(bytes, offset, out readSize);
                offset += readSize;
                for (var f = 0; f < fieldCount; f++)
                {
                    var fieldName = Datadog.Trace.Vendors.MessagePack.MessagePackBinary.ReadString(bytes, offset, out readSize);
                    offset += readSize;
                    if (fieldName == "meta")
                    {
                        var metaCount = Datadog.Trace.Vendors.MessagePack.MessagePackBinary.ReadMapHeader(bytes, offset, out readSize);
                        offset += readSize;
                        for (var m = 0; m < metaCount; m++)
                        {
                            var metaKey = Datadog.Trace.Vendors.MessagePack.MessagePackBinary.ReadString(bytes, offset, out readSize);
                            offset += readSize;
                            if (metaKey == targetKey)
                            {
                                occurrences++;
                            }

                            offset += Datadog.Trace.Vendors.MessagePack.MessagePackBinary.ReadNextBlock(bytes, offset);
                        }
                    }
                    else
                    {
                        offset += Datadog.Trace.Vendors.MessagePack.MessagePackBinary.ReadNextBlock(bytes, offset);
                    }
                }
            }

            offset.Should().Be(length);
            return occurrences;
        }

        private static Span CreateSpan(bool openTelemetrySemanticsEnabled = false)
        {
            var trace = new TraceContext(new StubDatadogTracer());
            var propagatedContext = new SpanContext(new TraceId(0, 1), spanId: 1, samplingPriority: null, serviceName: null, origin: null);
            var context = new SpanContext(propagatedContext, trace, serviceName: null);
            return new Span(context, start: null, tags: null, links: null, openTelemetrySemanticsEnabled);
        }
    }
}
