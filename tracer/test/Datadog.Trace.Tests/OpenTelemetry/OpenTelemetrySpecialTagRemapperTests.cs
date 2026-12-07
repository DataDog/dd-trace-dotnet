// <copyright file="OpenTelemetrySpecialTagRemapperTests.cs" company="Datadog">
// Unless explicitly stated otherwise all files in this repository are licensed under the Apache 2 License.
// This product includes software developed at Datadog (https://www.datadoghq.com/). Copyright 2017 Datadog, Inc.
// </copyright>

using System;
using System.Collections.Generic;
using System.Threading.Tasks;
using Datadog.Trace.Activity;
using Datadog.Trace.Activity.DuckTypes;
using Datadog.Trace.Agent;
using Datadog.Trace.Agent.MessagePack;
using Datadog.Trace.Configuration;
using Datadog.Trace.ExtensionMethods;
using Datadog.Trace.OpenTelemetry.Traces;
using Datadog.Trace.Sampling;
using Datadog.Trace.Tagging;
using Datadog.Trace.TestHelpers;
using Datadog.Trace.TestHelpers.TestTracer;
using FluentAssertions;
using Moq;
using Xunit;

namespace Datadog.Trace.Tests
{
    [Collection(nameof(OpenTelemetrySpecialTagRemapperTests))]
    public class OpenTelemetrySpecialTagRemapperTests : IAsyncLifetime
    {
        private readonly ScopedTracer _tracer;

        public OpenTelemetrySpecialTagRemapperTests()
        {
            var settings = new TracerSettings();
            var writerMock = new Mock<IAgentWriter>();
            var samplerMock = new Mock<ITraceSampler>();

            _tracer = TracerHelper.Create(settings, writerMock.Object, samplerMock.Object);
        }

        public Task InitializeAsync() => Task.CompletedTask;

        public async Task DisposeAsync() => await _tracer.DisposeAsync();

        [Fact]
        public void OperationName_Tag_Should_Override_OperationName()
        {
            var expected = "overridden.name";
            var inputValue = expected.ToUpperInvariant(); // we are required to lowercase OperationName
            var activityMock = new Mock<IActivity5>();
            activityMock.Setup(x => x.Kind).Returns(ActivityKind.Server);
            var tagObjects = new Dictionary<string, object>
            {
                { "http.request.method", "GET" },
                { "operation.name", inputValue }
            };
            activityMock.Setup(x => x.TagObjects).Returns(tagObjects);

            var spanContext = _tracer.CreateSpanContext(parent: null, serviceName: null, traceId: new TraceId(0, 1), spanId: 1);
            var span = new Span(spanContext, DateTimeOffset.UtcNow, new OpenTelemetryTags());
            using var scope = new Scope(parent: null, span, new AsyncLocalScopeManager(), finishOnClose: true);
            OtlpHelpers.UpdateSpanFromActivity(activityMock.Object, span);

            Assert.Equal(expected, span.OperationName);
        }

        [Fact]
        public void ResourceName_Tag_Should_Override_ResourceName()
        {
            var expected = "overridden.name";
            var activityMock = new Mock<IActivity5>();
            activityMock.Setup(x => x.Kind).Returns(ActivityKind.Server);
            var tagObjects = new Dictionary<string, object>
            {
                { "http.request.method", "GET" },
                { "resource.name", expected }
            };
            activityMock.Setup(x => x.TagObjects).Returns(tagObjects);

            var spanContext = _tracer.CreateSpanContext(parent: null, serviceName: null, traceId: new TraceId(0, 1), spanId: 1);
            var span = new Span(spanContext, DateTimeOffset.UtcNow, new OpenTelemetryTags());
            using var scope = new Scope(parent: null, span, new AsyncLocalScopeManager(), finishOnClose: true);
            OtlpHelpers.UpdateSpanFromActivity(activityMock.Object, span);

            Assert.Equal(expected, span.ResourceName);
        }

        [Fact]
        public void ServiceName_Tag_Should_Override_ServiceName()
        {
            var expected = "overridden.name";
            var activityMock = new Mock<IActivity5>();
            activityMock.Setup(x => x.Kind).Returns(ActivityKind.Server);
            var tagObjects = new Dictionary<string, object>
            {
                { "http.request.method", "GET" },
                { "service.name", expected }
            };
            activityMock.Setup(x => x.TagObjects).Returns(tagObjects);

            var spanContext = _tracer.CreateSpanContext(parent: null, serviceName: null, traceId: new TraceId(0, 1), spanId: 1);
            var span = new Span(spanContext, DateTimeOffset.UtcNow, new OpenTelemetryTags());
            using var scope = new Scope(parent: null, span, new AsyncLocalScopeManager(), finishOnClose: true);
            OtlpHelpers.UpdateSpanFromActivity(activityMock.Object, span);

            Assert.Equal(expected, span.ServiceName);
        }

        [Fact]
        public void SpanType_Tag_Should_Override_SpanType()
        {
            var expected = "overridden.name";
            var activityMock = new Mock<IActivity5>();
            activityMock.Setup(x => x.Kind).Returns(ActivityKind.Server);
            var tagObjects = new Dictionary<string, object>
            {
                { "http.request.method", "GET" },
                { "span.type", expected }
            };
            activityMock.Setup(x => x.TagObjects).Returns(tagObjects);

            var spanContext = _tracer.CreateSpanContext(parent: null, serviceName: null, traceId: new TraceId(0, 1), spanId: 1);
            var span = new Span(spanContext, DateTimeOffset.UtcNow, new OpenTelemetryTags());
            using var scope = new Scope(parent: null, span, new AsyncLocalScopeManager(), finishOnClose: true);
            OtlpHelpers.UpdateSpanFromActivity(activityMock.Object, span);

            Assert.Equal(expected, span.Type);
        }

        [Theory]
        [InlineData("true", 1.0)]
        [InlineData("false", 0.0)]
        public void AnalyticsEvent_Tag_Should_Override_AnalyticsSamplingRateMetric(string value, double expected)
        {
            var activityMock = new Mock<IActivity5>();
            activityMock.Setup(x => x.Kind).Returns(ActivityKind.Server);
            var tagObjects = new Dictionary<string, object>
            {
                { "http.request.method", "GET" },
                { "analytics.event", value }
            };
            activityMock.Setup(x => x.TagObjects).Returns(tagObjects);

            var spanContext = _tracer.CreateSpanContext(parent: null, serviceName: null, traceId: new TraceId(0, 1), spanId: 1);
            var span = new Span(spanContext, DateTimeOffset.UtcNow, new OpenTelemetryTags());
            using var scope = new Scope(parent: null, span, new AsyncLocalScopeManager(), finishOnClose: true);
            OtlpHelpers.UpdateSpanFromActivity(activityMock.Object, span);

            Assert.Equal(expected, span.GetMetric(Tags.Analytics));
        }

#if NET6_0_OR_GREATER
        [Theory]
        [InlineData((int)Datadog.Trace.Activity.DuckTypes.ActivityStatusCode.Ok, "STATUS_CODE_OK")]
        [InlineData((int)Datadog.Trace.Activity.DuckTypes.ActivityStatusCode.Error, "STATUS_CODE_ERROR")]
        [InlineData((int)Datadog.Trace.Activity.DuckTypes.ActivityStatusCode.Unset, "STATUS_CODE_UNSET")]
        public void ActivityStatus_IsReflectedInOtelStatusCode_WhenOtelSemanticsEnabled(int activityStatus, string expectedOtelStatusCode)
        {
            var activityMock = new Mock<IActivity6>();
            activityMock.Setup(x => x.TagObjects).Returns(new Dictionary<string, object>());
            activityMock.Setup(x => x.Status).Returns((Datadog.Trace.Activity.DuckTypes.ActivityStatusCode)activityStatus);

            var spanContext = _tracer.CreateSpanContext(parent: null, serviceName: null, traceId: new TraceId(0, 1), spanId: 1);
            var span = new Span(spanContext, DateTimeOffset.UtcNow, new OpenTelemetryTags());
            using var scope = new Scope(parent: null, span, new AsyncLocalScopeManager(), finishOnClose: true);
            OtlpHelpers.UpdateSpanFromActivity(activityMock.Object, span, openTelemetrySemanticsEnabled: true);

            span.GetTag("otel.status_code").Should().Be(expectedOtelStatusCode);
        }
#endif

        [Theory]
        [InlineData("OK", "STATUS_CODE_OK")]
        [InlineData("ERROR", "STATUS_CODE_ERROR")]
        [InlineData("UNSET", "STATUS_CODE_UNSET")]
        [InlineData(null, "STATUS_CODE_UNSET")]
        public void ShortFormOtelStatusCode_IsNormalized_WhenActivity6Unavailable(string shortFormValue, string expectedOtelStatusCode)
        {
            var activityMock = new Mock<IActivity5>();
            activityMock.Setup(x => x.Kind).Returns(ActivityKind.Internal);
            var tagObjects = new Dictionary<string, object>();
            if (shortFormValue is not null)
            {
                tagObjects["otel.status_code"] = shortFormValue;
            }

            activityMock.Setup(x => x.TagObjects).Returns(tagObjects);

            var spanContext = _tracer.CreateSpanContext(parent: null, serviceName: null, traceId: new TraceId(0, 1), spanId: 1);
            var span = new Span(spanContext, DateTimeOffset.UtcNow, new OpenTelemetryTags());
            using var scope = new Scope(parent: null, span, new AsyncLocalScopeManager(), finishOnClose: true);
            OtlpHelpers.UpdateSpanFromActivity(activityMock.Object, span, openTelemetrySemanticsEnabled: true);

            span.GetTag("otel.status_code").Should().Be(expectedOtelStatusCode);
        }

        [Fact]
        public void HttpStatusCode_WithIntegerValue_IsNotRemapped_WhenOtelSemanticsEnabled()
        {
            const string key = "http.status_code";
            const int statusCode = 200;
            var activityMock = new Mock<IActivity5>();
            activityMock.Setup(x => x.Kind).Returns(ActivityKind.Server);
            var tagObjects = new Dictionary<string, object> { { key, statusCode } };
            activityMock.Setup(x => x.TagObjects).Returns(tagObjects);

            var spanContext = _tracer.CreateSpanContext(parent: null, serviceName: null, traceId: new TraceId(0, 1), spanId: 1);
            var span = new Span(spanContext, DateTimeOffset.UtcNow, new OpenTelemetryTags());
            using var scope = new Scope(parent: null, span, new AsyncLocalScopeManager(), finishOnClose: true);
            OtlpHelpers.UpdateSpanFromActivity(activityMock.Object, span, openTelemetrySemanticsEnabled: true);

            span.GetHttpStatusCode().Should().BeNull();
            span.GetMetric(key).Should().Be((double)statusCode);
        }

        [Fact]
        public void HttpResponseStatusCode_WithIntegerValue_IsNotRemapped_WhenOtelSemanticsEnabled()
        {
            const string key = "http.response.status_code";
            const int statusCode = 200;
            var activityMock = new Mock<IActivity5>();
            activityMock.Setup(x => x.Kind).Returns(ActivityKind.Server);
            var tagObjects = new Dictionary<string, object> { { key, statusCode } };
            activityMock.Setup(x => x.TagObjects).Returns(tagObjects);

            var spanContext = _tracer.CreateSpanContext(parent: null, serviceName: null, traceId: new TraceId(0, 1), spanId: 1);
            var span = new Span(spanContext, DateTimeOffset.UtcNow, new OpenTelemetryTags());
            using var scope = new Scope(parent: null, span, new AsyncLocalScopeManager(), finishOnClose: true);
            OtlpHelpers.UpdateSpanFromActivity(activityMock.Object, span, openTelemetrySemanticsEnabled: true);

            span.GetHttpStatusCode().Should().BeNull();
            span.GetMetric(key).Should().Be((double)statusCode);
        }

        [Theory]
        [InlineData((int)ActivityStatusCode.Unset, null, false, (int)StatusCode.Unset, null)]
        [InlineData((int)ActivityStatusCode.Ok, "ignored", false, (int)StatusCode.Ok, null)]
        [InlineData((int)ActivityStatusCode.Error, "activity error", false, (int)StatusCode.Error, "activity error")]
        [InlineData((int)ActivityStatusCode.Unset, null, true, (int)StatusCode.Unset, null)]
        [InlineData((int)ActivityStatusCode.Ok, "ignored", true, (int)StatusCode.Ok, null)]
        [InlineData((int)ActivityStatusCode.Error, "activity error", true, (int)StatusCode.Error, "activity error")]
        public void UpdateSpanFromActivity_Activity6_SetsSpanStatusDirectly(
            int activityStatus,
            string statusDescription,
            bool openTelemetrySemanticsEnabled,
            int expectedStatusCode,
            string expectedDescription)
        {
            var activityMock = new Mock<IActivity6>();
            activityMock.Setup(x => x.TagObjects).Returns(new Dictionary<string, object>());
            activityMock.Setup(x => x.Status).Returns((ActivityStatusCode)activityStatus);
            activityMock.Setup(x => x.StatusDescription).Returns(statusDescription);

            var spanContext = _tracer.CreateSpanContext(parent: null, serviceName: null, traceId: new TraceId(0, 1), spanId: 1);
            var span = new Span(spanContext, DateTimeOffset.UtcNow, new OpenTelemetryTags(), openTelemetrySemanticsEnabled: openTelemetrySemanticsEnabled);
            using var scope = new Scope(parent: null, span, new AsyncLocalScopeManager(), finishOnClose: true);
            OtlpHelpers.UpdateSpanFromActivity(activityMock.Object, span, openTelemetrySemanticsEnabled: openTelemetrySemanticsEnabled);

            span.Status.StatusCode.Should().Be((StatusCode)expectedStatusCode);
            span.Status.Description.Should().Be(expectedDescription);
            span.Tags.GetTag(Tags.ErrorMsg).Should().BeNull();
        }

        [Fact]
        public void UpdateSpanFromActivity_Activity6ErrorWithExceptionEvent_UsesExceptionMessageInStatusDescription()
        {
            var activityMock = new Mock<IActivity6>();
            activityMock.Setup(x => x.TagObjects).Returns(new Dictionary<string, object>());
            activityMock.Setup(x => x.Status).Returns(ActivityStatusCode.Error);
            activityMock.Setup(x => x.StatusDescription).Returns("fallback description");
            activityMock.Setup(x => x.Events).Returns(new object[]
            {
                new FakeActivityEvent
                {
                    Name = OtlpHelpers.OpenTelemetryException,
                    Tags = new Dictionary<string, object>
                    {
                        { OtlpHelpers.OpenTelemetryErrorType, "System.Exception" },
                        { OtlpHelpers.OpenTelemetryErrorMsg, "from exception event" },
                        { OtlpHelpers.OpenTelemetryErrorStack, "stack" },
                    },
                    Timestamp = DateTimeOffset.UtcNow,
                }
            });

            var spanContext = _tracer.CreateSpanContext(parent: null, serviceName: null, traceId: new TraceId(0, 1), spanId: 1);
            var span = new Span(spanContext, DateTimeOffset.UtcNow, new OpenTelemetryTags());
            using var scope = new Scope(parent: null, span, new AsyncLocalScopeManager(), finishOnClose: true);
            OtlpHelpers.UpdateSpanFromActivity(activityMock.Object, span, openTelemetrySemanticsEnabled: false);

            span.Status.Should().Be(Status.Error.WithDescription("from exception event"));
            span.GetTag(Tags.ErrorMsg).Should().Be("from exception event");
            span.Tags.GetTag(Tags.ErrorMsg).Should().BeNull();
        }

        [Theory]
        [InlineData("OK", null, false, (int)StatusCode.Ok, null)]
        [InlineData("UNSET", null, false, (int)StatusCode.Unset, null)]
        [InlineData("ERROR", "otel desc", false, (int)StatusCode.Error, "otel desc")]
        [InlineData("ERROR", "otel desc", true, (int)StatusCode.Error, "otel desc")]
        public void UpdateSpanFromActivity_Activity5_MapsStatusCodeAndDescriptionToSpanStatus(
            string statusCodeTag,
            string statusDescription,
            bool openTelemetrySemanticsEnabled,
            int expectedStatusCode,
            string expectedDescription)
        {
            var activityMock = new Mock<IActivity5>();
            activityMock.Setup(x => x.Kind).Returns(ActivityKind.Internal);
            var tagObjects = new Dictionary<string, object> { { "otel.status_code", statusCodeTag } };
            if (statusDescription is not null)
            {
                tagObjects["otel.status_description"] = statusDescription;
            }

            activityMock.Setup(x => x.TagObjects).Returns(tagObjects);

            var spanContext = _tracer.CreateSpanContext(parent: null, serviceName: null, traceId: new TraceId(0, 1), spanId: 1);
            var span = new Span(spanContext, DateTimeOffset.UtcNow, new OpenTelemetryTags(), openTelemetrySemanticsEnabled: openTelemetrySemanticsEnabled);
            using var scope = new Scope(parent: null, span, new AsyncLocalScopeManager(), finishOnClose: true);
            OtlpHelpers.UpdateSpanFromActivity(activityMock.Object, span, openTelemetrySemanticsEnabled: openTelemetrySemanticsEnabled);

            span.Status.StatusCode.Should().Be((StatusCode)expectedStatusCode);
            span.Status.Description.Should().Be(expectedDescription);
        }

        [Fact]
        public void UpdateSpanFromActivity_Activity5ErrorWithExceptionEvent_PreservesExceptionMessage()
        {
            var activityMock = new Mock<IActivity5>();
            activityMock.Setup(x => x.Kind).Returns(ActivityKind.Internal);
            activityMock.Setup(x => x.TagObjects).Returns(new Dictionary<string, object>
            {
                { "otel.status_code", "ERROR" },
                { "otel.status_description", "fallback description" },
            });
            activityMock.Setup(x => x.Events).Returns(new object[]
            {
                new FakeActivityEvent
                {
                    Name = OtlpHelpers.OpenTelemetryException,
                    Tags = new Dictionary<string, object>
                    {
                        { OtlpHelpers.OpenTelemetryErrorType, "System.Exception" },
                        { OtlpHelpers.OpenTelemetryErrorMsg, "event message" },
                        { OtlpHelpers.OpenTelemetryErrorStack, "stack" },
                    },
                    Timestamp = DateTimeOffset.UtcNow,
                }
            });

            var spanContext = _tracer.CreateSpanContext(parent: null, serviceName: null, traceId: new TraceId(0, 1), spanId: 1);
            var span = new Span(spanContext, DateTimeOffset.UtcNow, new OpenTelemetryTags());
            using var scope = new Scope(parent: null, span, new AsyncLocalScopeManager(), finishOnClose: true);
            OtlpHelpers.UpdateSpanFromActivity(activityMock.Object, span, openTelemetrySemanticsEnabled: false);

            span.Status.Should().Be(Status.Error.WithDescription("event message"));
            span.Tags.GetTag(Tags.ErrorMsg).Should().BeNull();
        }

        [Fact]
        public void UpdateSpanFromActivity_Activity5ErrorWithHttpStatusFallback_SetsStatusDescription()
        {
            var activityMock = new Mock<IActivity5>();
            activityMock.Setup(x => x.Kind).Returns(ActivityKind.Client);
            activityMock.Setup(x => x.TagObjects).Returns(new Dictionary<string, object>
            {
                { "otel.status_code", "ERROR" },
                { "http.status_code", "503" },
                { "http.status_text", "Service Unavailable" },
            });

            var spanContext = _tracer.CreateSpanContext(parent: null, serviceName: null, traceId: new TraceId(0, 1), spanId: 1);
            var span = new Span(spanContext, DateTimeOffset.UtcNow, new OpenTelemetryTags());
            using var scope = new Scope(parent: null, span, new AsyncLocalScopeManager(), finishOnClose: true);
            OtlpHelpers.UpdateSpanFromActivity(activityMock.Object, span, openTelemetrySemanticsEnabled: false);

            span.Status.Should().Be(Status.Error.WithDescription("503 Service Unavailable"));
        }

        [Fact]
        public void UpdateSpanFromActivity_CopiedErrorMsgTagWithErrorStatus_PreservesErrorMsgOnWire()
        {
            const string expectedMsg = "Quartz job execution failed";

            // Activity6 path (e.g., Quartz v3 on .NET 6+): copied error.msg + STATUS_CODE_ERROR, no exception event or StatusDescription
            var activity6Mock = new Mock<IActivity6>();
            activity6Mock.Setup(x => x.Kind).Returns(ActivityKind.Internal);
            activity6Mock.Setup(x => x.Status).Returns(ActivityStatusCode.Error);
            activity6Mock.Setup(x => x.StatusDescription).Returns((string)null);
            activity6Mock.Setup(x => x.TagObjects).Returns(new Dictionary<string, object>
            {
                { Tags.ErrorMsg, expectedMsg },
                { "otel.status_code", "STATUS_CODE_ERROR" },
            });

            var span6 = CreateOpenTelemetrySpan();
            using (new Scope(parent: null, span6, new AsyncLocalScopeManager(), finishOnClose: true))
            {
                OtlpHelpers.UpdateSpanFromActivity(activity6Mock.Object, span6, openTelemetrySemanticsEnabled: false);
            }

            AssertErrorMsgSerializedOnWire(span6, expectedMsg);

            // Activity5 path: copied error.msg + STATUS_CODE_ERROR, no exception event or otel.status_description
            var activity5Mock = new Mock<IActivity5>();
            activity5Mock.Setup(x => x.Kind).Returns(ActivityKind.Internal);
            activity5Mock.Setup(x => x.TagObjects).Returns(new Dictionary<string, object>
            {
                { Tags.ErrorMsg, expectedMsg },
                { "otel.status_code", "STATUS_CODE_ERROR" },
            });

            var span5 = CreateOpenTelemetrySpan();
            using (new Scope(parent: null, span5, new AsyncLocalScopeManager(), finishOnClose: true))
            {
                OtlpHelpers.UpdateSpanFromActivity(activity5Mock.Object, span5, openTelemetrySemanticsEnabled: false);
            }

            AssertErrorMsgSerializedOnWire(span5, expectedMsg);

            // Basic IActivity path: copied error.msg + STATUS_CODE_ERROR
            var basicActivityMock = new Mock<IActivity>();
            basicActivityMock.Setup(x => x.Tags).Returns(new[]
            {
                new KeyValuePair<string, string>(Tags.ErrorMsg, expectedMsg),
                new KeyValuePair<string, string>("otel.status_code", "STATUS_CODE_ERROR"),
            });

            var basicSpan = CreateOpenTelemetrySpan();
            using (new Scope(parent: null, basicSpan, new AsyncLocalScopeManager(), finishOnClose: true))
            {
                OtlpHelpers.UpdateSpanFromActivity(basicActivityMock.Object, basicSpan, openTelemetrySemanticsEnabled: false);
            }

            AssertErrorMsgSerializedOnWire(basicSpan, expectedMsg);

            // Exception event still overrides a pre-existing copied error.msg tag
            activity6Mock.Setup(x => x.Events).Returns(new object[]
            {
                new FakeActivityEvent
                {
                    Name = OtlpHelpers.OpenTelemetryException,
                    Tags = new Dictionary<string, object>
                    {
                        { OtlpHelpers.OpenTelemetryErrorType, "System.Exception" },
                        { OtlpHelpers.OpenTelemetryErrorMsg, "exception event message" },
                        { OtlpHelpers.OpenTelemetryErrorStack, "stack" },
                    },
                    Timestamp = DateTimeOffset.UtcNow,
                }
            });

            var overrideSpan = CreateOpenTelemetrySpan();
            using (new Scope(parent: null, overrideSpan, new AsyncLocalScopeManager(), finishOnClose: true))
            {
                OtlpHelpers.UpdateSpanFromActivity(activity6Mock.Object, overrideSpan, openTelemetrySemanticsEnabled: false);
            }

            AssertErrorMsgSerializedOnWire(overrideSpan, "exception event message");
        }

        [Fact]
        public void UpdateSpanFromActivity_ActivityOkWithExplicitErrorMsg_PreservesStatusOkAndSerializedErrorMsg()
        {
            const string expectedMsg = "explicit ok error msg";

            var activity6Mock = new Mock<IActivity6>();
            activity6Mock.Setup(x => x.Kind).Returns(ActivityKind.Internal);
            activity6Mock.Setup(x => x.Status).Returns(ActivityStatusCode.Ok);
            activity6Mock.Setup(x => x.TagObjects).Returns(new Dictionary<string, object>
            {
                { Tags.ErrorMsg, expectedMsg },
            });

            var span6 = CreateOpenTelemetrySpan();
            using (new Scope(parent: null, span6, new AsyncLocalScopeManager(), finishOnClose: true))
            {
                OtlpHelpers.UpdateSpanFromActivity(activity6Mock.Object, span6, openTelemetrySemanticsEnabled: false);
            }

            AssertOkStatusWithErrorMsgSerializedOnWire(span6, expectedMsg);

            var activity5Mock = new Mock<IActivity5>();
            activity5Mock.Setup(x => x.Kind).Returns(ActivityKind.Internal);
            activity5Mock.Setup(x => x.TagObjects).Returns(new Dictionary<string, object>
            {
                { "otel.status_code", "OK" },
                { Tags.ErrorMsg, expectedMsg },
            });

            var span5 = CreateOpenTelemetrySpan();
            using (new Scope(parent: null, span5, new AsyncLocalScopeManager(), finishOnClose: true))
            {
                OtlpHelpers.UpdateSpanFromActivity(activity5Mock.Object, span5, openTelemetrySemanticsEnabled: false);
            }

            AssertOkStatusWithErrorMsgSerializedOnWire(span5, expectedMsg);
        }

        private static void AssertOkStatusWithErrorMsgSerializedOnWire(Span span, string expectedErrorMsg)
        {
            span.Status.Should().Be(Status.Ok);
            span.Status.Description.Should().BeNull();
            span.Error.Should().BeFalse();
            span.GetTag(Tags.ErrorMsg).Should().Be(expectedErrorMsg);
            span.Tags.GetTag(Tags.ErrorMsg).Should().Be(expectedErrorMsg);

            var formatter = SpanFormatterResolver.Instance.GetFormatter<TraceChunkModel>();
            var traceChunk = new TraceChunkModel(new SpanCollection([span]));
            byte[] bytes = [];
            var length = formatter.Serialize(ref bytes, 0, traceChunk, SpanFormatterResolver.Instance);
            var serialized = global::MessagePack.MessagePackSerializer.Deserialize<MockSpan[]>(new ArraySegment<byte>(bytes, 0, length));

            serialized.Should().ContainSingle();
            serialized[0].Error.Should().Be(0);
            serialized[0].Tags.Should().ContainKey(Tags.ErrorMsg).WhoseValue.Should().Be(expectedErrorMsg);
        }

        private static void AssertErrorMsgSerializedOnWire(Span span, string expectedErrorMsg)
        {
            span.Status.Should().Be(Status.Error.WithDescription(expectedErrorMsg));
            span.GetTag(Tags.ErrorMsg).Should().Be(expectedErrorMsg);
            span.Tags.GetTag(Tags.ErrorMsg).Should().BeNull();

            var formatter = SpanFormatterResolver.Instance.GetFormatter<TraceChunkModel>();
            var traceChunk = new TraceChunkModel(new SpanCollection([span]));
            byte[] bytes = [];
            var length = formatter.Serialize(ref bytes, 0, traceChunk, SpanFormatterResolver.Instance);
            var serialized = global::MessagePack.MessagePackSerializer.Deserialize<MockSpan[]>(new ArraySegment<byte>(bytes, 0, length));

            serialized.Should().ContainSingle();
            serialized[0].Error.Should().Be(1);
            serialized[0].Tags.Should().ContainKey(Tags.ErrorMsg).WhoseValue.Should().Be(expectedErrorMsg);
        }

        private Span CreateOpenTelemetrySpan()
        {
            var spanContext = _tracer.CreateSpanContext(parent: null, serviceName: "svc", traceId: new TraceId(0, 1), spanId: 1);
            return new Span(spanContext, DateTimeOffset.UtcNow, new OpenTelemetryTags());
        }

        private sealed class FakeActivityEvent
        {
            public string Name { get; set; }

            public IEnumerable<KeyValuePair<string, object>> Tags { get; set; }

            public DateTimeOffset Timestamp { get; set; }
        }
    }
}
