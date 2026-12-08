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
using Datadog.Trace.DuckTyping;
using Datadog.Trace.ExtensionMethods;
using Datadog.Trace.OpenTelemetry.Traces;
using Datadog.Trace.Sampling;
using Datadog.Trace.Tagging;
using Datadog.Trace.TestHelpers;
using Datadog.Trace.TestHelpers.TestTracer;
using FluentAssertions;
using Moq;
using Xunit;
using SD = System.Diagnostics;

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

            var span = CreateOtelSpan();
            using var scope = new Scope(parent: null, span, new AsyncLocalScopeManager(), finishOnClose: true);
            OtlpHelpers.UpdateSpanFromActivity(activityMock.Object, span, default, openTelemetrySemanticsEnabled: false);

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

            var span = CreateOtelSpan();
            using var scope = new Scope(parent: null, span, new AsyncLocalScopeManager(), finishOnClose: true);
            OtlpHelpers.UpdateSpanFromActivity(activityMock.Object, span, default, openTelemetrySemanticsEnabled: false);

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

            var span = CreateOtelSpan();
            using var scope = new Scope(parent: null, span, new AsyncLocalScopeManager(), finishOnClose: true);
            OtlpHelpers.UpdateSpanFromActivity(activityMock.Object, span, default, openTelemetrySemanticsEnabled: false);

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

            var span = CreateOtelSpan();
            using var scope = new Scope(parent: null, span, new AsyncLocalScopeManager(), finishOnClose: true);
            OtlpHelpers.UpdateSpanFromActivity(activityMock.Object, span, default, openTelemetrySemanticsEnabled: false);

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

            var span = CreateOtelSpan();
            using var scope = new Scope(parent: null, span, new AsyncLocalScopeManager(), finishOnClose: true);
            OtlpHelpers.UpdateSpanFromActivity(activityMock.Object, span, default, openTelemetrySemanticsEnabled: false);

            Assert.Equal(expected, span.GetMetric(Tags.Analytics));
        }

        [Theory]
        [InlineData((int)Datadog.Trace.Activity.DuckTypes.ActivityStatusCode.Ok, "STATUS_CODE_OK")]
        [InlineData((int)Datadog.Trace.Activity.DuckTypes.ActivityStatusCode.Error, "STATUS_CODE_ERROR")]
        [InlineData((int)Datadog.Trace.Activity.DuckTypes.ActivityStatusCode.Unset, "STATUS_CODE_UNSET")]
        public void ActivityStatus_IsReflectedInOtelStatusCode_WhenOtelSemanticsEnabled(int activityStatus, string expectedOtelStatusCode)
        {
            var activityMock = new Mock<IActivity5>();
            activityMock.Setup(x => x.TagObjects).Returns(new Dictionary<string, object>());
            var status = new ActivityStatus((Datadog.Trace.Activity.DuckTypes.ActivityStatusCode)activityStatus, null);

            var span = CreateOtelSpan();
            using var scope = new Scope(parent: null, span, new AsyncLocalScopeManager(), finishOnClose: true);
            OtlpHelpers.UpdateSpanFromActivity(activityMock.Object, span, in status, openTelemetrySemanticsEnabled: true);

            span.GetTag("otel.status_code").Should().Be(expectedOtelStatusCode);
        }

        [Theory]
        [InlineData("OK", "STATUS_CODE_OK")]
        [InlineData("ERROR", "STATUS_CODE_ERROR")]
        [InlineData("UNSET", "STATUS_CODE_UNSET")]
        [InlineData(null, "STATUS_CODE_UNSET")]
        public void ShortFormOtelStatusCode_IsNormalized_WhenStatusUnavailable(string shortFormValue, string expectedOtelStatusCode)
        {
            var activityMock = new Mock<IActivity5>();
            activityMock.Setup(x => x.Kind).Returns(ActivityKind.Internal);
            var tagObjects = new Dictionary<string, object>();
            if (shortFormValue is not null)
            {
                tagObjects["otel.status_code"] = shortFormValue;
            }

            activityMock.Setup(x => x.TagObjects).Returns(tagObjects);

            var span = CreateOtelSpan();
            using var scope = new Scope(parent: null, span, new AsyncLocalScopeManager(), finishOnClose: true);
            OtlpHelpers.UpdateSpanFromActivity(activityMock.Object, span, default, openTelemetrySemanticsEnabled: true);

            span.GetTag("otel.status_code").Should().Be(expectedOtelStatusCode);
        }

        [Fact]
        public void ShortFormOtelStatusCode_TagTakesPrecedence_OverStatus()
        {
            var activityMock = new Mock<IActivity5>();
            activityMock.Setup(x => x.Kind).Returns(ActivityKind.Internal);
            var tagObjects = new Dictionary<string, object> { { "otel.status_code", "ERROR" } };
            activityMock.Setup(x => x.TagObjects).Returns(tagObjects);
            var status = new ActivityStatus(Datadog.Trace.Activity.DuckTypes.ActivityStatusCode.Ok, null);

            var span = CreateOtelSpan();
            using var scope = new Scope(parent: null, span, new AsyncLocalScopeManager(), finishOnClose: true);
            OtlpHelpers.UpdateSpanFromActivity(activityMock.Object, span, in status, openTelemetrySemanticsEnabled: true);

            span.GetTag("otel.status_code").Should().Be("STATUS_CODE_ERROR");
        }

        [Fact]
        public void LegacyActivity_FallsBackToOperationNameAndCustomType()
        {
            var activity = new SD.Activity("legacy-operation");
            activity.SetIdFormat(SD.ActivityIdFormat.W3C);
            activity.Start();
            var span = CreateOtelSpan();

            OtlpHelpers.UpdateSpanFromLegacyActivity(activity.DuckCast<IActivity>(), span, openTelemetrySemanticsEnabled: false);
            activity.Stop();

            var tags = (OpenTelemetryTags)span.Tags;
            span.ResourceName.Should().Be("legacy-operation");
            span.Type.Should().Be(SpanTypes.Custom);
            tags.SpanKind.Should().BeNull();
            tags.OtelTraceId.Should().Be(activity.TraceId.ToHexString());
            tags.OtelStatusCode.Should().Be("STATUS_CODE_UNSET");
        }

        [Fact]
        public void LegacyActivity_ShortFormErrorStatus_MarksSpanAsError()
        {
            var activity = new SD.Activity("legacy-operation");
            activity.AddTag("otel.status_code", "ERROR");
            activity.AddTag("otel.status_description", "something failed");
            activity.Start();
            var span = CreateOtelSpan();

            OtlpHelpers.UpdateSpanFromLegacyActivity(activity.DuckCast<IActivity>(), span, openTelemetrySemanticsEnabled: false);
            activity.Stop();

            span.Error.Should().BeTrue();
            span.GetTag(Tags.ErrorMsg).Should().Be("something failed");
            ((OpenTelemetryTags)span.Tags).OtelStatusCode.Should().Be("STATUS_CODE_ERROR");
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

            var span = CreateOtelSpan();
            using var scope = new Scope(parent: null, span, new AsyncLocalScopeManager(), finishOnClose: true);
            OtlpHelpers.UpdateSpanFromActivity(activityMock.Object, span, default, openTelemetrySemanticsEnabled: true);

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

            var span = CreateOtelSpan();
            using var scope = new Scope(parent: null, span, new AsyncLocalScopeManager(), finishOnClose: true);
            OtlpHelpers.UpdateSpanFromActivity(activityMock.Object, span, default, openTelemetrySemanticsEnabled: true);

            span.GetHttpStatusCode().Should().BeNull();
            span.GetMetric(key).Should().Be((double)statusCode);
        }

        [Theory]
        [InlineData((int)Datadog.Trace.Activity.DuckTypes.ActivityStatusCode.Unset, null, false, (int)StatusCode.Unset, null)]
        [InlineData((int)Datadog.Trace.Activity.DuckTypes.ActivityStatusCode.Ok, "ignored", false, (int)StatusCode.Ok, null)]
        [InlineData((int)Datadog.Trace.Activity.DuckTypes.ActivityStatusCode.Error, "activity error", false, (int)StatusCode.Error, "activity error")]
        [InlineData((int)Datadog.Trace.Activity.DuckTypes.ActivityStatusCode.Unset, null, true, (int)StatusCode.Unset, null)]
        [InlineData((int)Datadog.Trace.Activity.DuckTypes.ActivityStatusCode.Ok, "ignored", true, (int)StatusCode.Ok, null)]
        [InlineData((int)Datadog.Trace.Activity.DuckTypes.ActivityStatusCode.Error, "activity error", true, (int)StatusCode.Error, "activity error")]
        public void UpdateSpanFromActivity_ActivityStatus_SetsSpanStatusDirectly(
            int activityStatus,
            string statusDescription,
            bool openTelemetrySemanticsEnabled,
            int expectedStatusCode,
            string expectedDescription)
        {
            var activityMock = new Mock<IActivity5>();
            activityMock.Setup(x => x.TagObjects).Returns(new Dictionary<string, object>());
            var status = new ActivityStatus((Datadog.Trace.Activity.DuckTypes.ActivityStatusCode)activityStatus, statusDescription);

            var span = CreateOtelSpan(openTelemetrySemanticsEnabled: openTelemetrySemanticsEnabled);
            using var scope = new Scope(parent: null, span, new AsyncLocalScopeManager(), finishOnClose: true);
            OtlpHelpers.UpdateSpanFromActivity(activityMock.Object, span, in status, openTelemetrySemanticsEnabled: openTelemetrySemanticsEnabled);

            span.Status.StatusCode.Should().Be((StatusCode)expectedStatusCode);
            span.Status.Description.Should().Be(expectedDescription);
            span.Tags.GetTag(Tags.ErrorMsg).Should().BeNull();
        }

        [Fact]
        public void UpdateSpanFromActivity_ActivityStatusErrorWithExceptionEvent_UsesExceptionMessageInStatusDescription()
        {
            var activityMock = new Mock<IActivity5>();
            activityMock.Setup(x => x.TagObjects).Returns(new Dictionary<string, object>());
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
            var status = new ActivityStatus(Datadog.Trace.Activity.DuckTypes.ActivityStatusCode.Error, "fallback description");

            var span = CreateOtelSpan();
            using var scope = new Scope(parent: null, span, new AsyncLocalScopeManager(), finishOnClose: true);
            OtlpHelpers.UpdateSpanFromActivity(activityMock.Object, span, in status, openTelemetrySemanticsEnabled: false);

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

            var span = CreateOtelSpan(openTelemetrySemanticsEnabled: openTelemetrySemanticsEnabled);
            using var scope = new Scope(parent: null, span, new AsyncLocalScopeManager(), finishOnClose: true);
            OtlpHelpers.UpdateSpanFromActivity(activityMock.Object, span, default, openTelemetrySemanticsEnabled: openTelemetrySemanticsEnabled);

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

            var span = CreateOtelSpan();
            using var scope = new Scope(parent: null, span, new AsyncLocalScopeManager(), finishOnClose: true);
            OtlpHelpers.UpdateSpanFromActivity(activityMock.Object, span, default, openTelemetrySemanticsEnabled: false);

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

            var span = CreateOtelSpan();
            using var scope = new Scope(parent: null, span, new AsyncLocalScopeManager(), finishOnClose: true);
            OtlpHelpers.UpdateSpanFromActivity(activityMock.Object, span, default, openTelemetrySemanticsEnabled: false);

            span.Status.Should().Be(Status.Error.WithDescription("503 Service Unavailable"));
        }

        [Fact]
        public void UpdateSpanFromActivity_CopiedErrorMsgTagWithErrorStatus_PreservesErrorMsgOnWire()
        {
            const string expectedMsg = "Quartz job execution failed";

            // ActivityStatus Error path (e.g., Quartz v3 on .NET 6+): copied error.msg + STATUS_CODE_ERROR, no exception event or StatusDescription
            var activityMock = new Mock<IActivity5>();
            activityMock.Setup(x => x.Kind).Returns(ActivityKind.Internal);
            activityMock.Setup(x => x.TagObjects).Returns(new Dictionary<string, object>
            {
                { Tags.ErrorMsg, expectedMsg },
                { "otel.status_code", "STATUS_CODE_ERROR" },
            });
            var errorStatus = new ActivityStatus(Datadog.Trace.Activity.DuckTypes.ActivityStatusCode.Error, null);

            var span6 = CreateOtelSpan(serviceName: "svc");
            using (new Scope(parent: null, span6, new AsyncLocalScopeManager(), finishOnClose: true))
            {
                OtlpHelpers.UpdateSpanFromActivity(activityMock.Object, span6, in errorStatus, openTelemetrySemanticsEnabled: false);
            }

            AssertErrorMsgSerializedOnWire(span6, expectedMsg);

            // Activity5 tag-only path: copied error.msg + STATUS_CODE_ERROR, no exception event or otel.status_description
            var span5 = CreateOtelSpan(serviceName: "svc");
            using (new Scope(parent: null, span5, new AsyncLocalScopeManager(), finishOnClose: true))
            {
                OtlpHelpers.UpdateSpanFromActivity(activityMock.Object, span5, default, openTelemetrySemanticsEnabled: false);
            }

            AssertErrorMsgSerializedOnWire(span5, expectedMsg);

            // Legacy IActivity path: copied error.msg + STATUS_CODE_ERROR
            var basicActivityMock = new Mock<IActivity>();
            basicActivityMock.Setup(x => x.Tags).Returns(new[]
            {
                new KeyValuePair<string, string>(Tags.ErrorMsg, expectedMsg),
                new KeyValuePair<string, string>("otel.status_code", "STATUS_CODE_ERROR"),
            });

            var basicSpan = CreateOtelSpan(serviceName: "svc");
            using (new Scope(parent: null, basicSpan, new AsyncLocalScopeManager(), finishOnClose: true))
            {
                OtlpHelpers.UpdateSpanFromLegacyActivity(basicActivityMock.Object, basicSpan, openTelemetrySemanticsEnabled: false);
            }

            AssertErrorMsgSerializedOnWire(basicSpan, expectedMsg);

            // Exception event still overrides a pre-existing copied error.msg tag
            activityMock.Setup(x => x.Events).Returns(new object[]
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

            var overrideSpan = CreateOtelSpan(serviceName: "svc");
            using (new Scope(parent: null, overrideSpan, new AsyncLocalScopeManager(), finishOnClose: true))
            {
                OtlpHelpers.UpdateSpanFromActivity(activityMock.Object, overrideSpan, in errorStatus, openTelemetrySemanticsEnabled: false);
            }

            AssertErrorMsgSerializedOnWire(overrideSpan, "exception event message");
        }

        [Fact]
        public void UpdateSpanFromActivity_ActivityOkWithExplicitErrorMsg_PreservesStatusOkAndSerializedErrorMsg()
        {
            const string expectedMsg = "explicit ok error msg";

            var activity6Mock = new Mock<IActivity5>();
            activity6Mock.Setup(x => x.Kind).Returns(ActivityKind.Internal);
            activity6Mock.Setup(x => x.TagObjects).Returns(new Dictionary<string, object>
            {
                { Tags.ErrorMsg, expectedMsg },
            });
            var okStatus = new ActivityStatus(Datadog.Trace.Activity.DuckTypes.ActivityStatusCode.Ok, null);

            var span6 = CreateOtelSpan(serviceName: "svc");
            using (new Scope(parent: null, span6, new AsyncLocalScopeManager(), finishOnClose: true))
            {
                OtlpHelpers.UpdateSpanFromActivity(activity6Mock.Object, span6, in okStatus, openTelemetrySemanticsEnabled: false);
            }

            AssertOkStatusWithErrorMsgSerializedOnWire(span6, expectedMsg);

            var activity5Mock = new Mock<IActivity5>();
            activity5Mock.Setup(x => x.Kind).Returns(ActivityKind.Internal);
            activity5Mock.Setup(x => x.TagObjects).Returns(new Dictionary<string, object>
            {
                { "otel.status_code", "OK" },
                { Tags.ErrorMsg, expectedMsg },
            });

            var span5 = CreateOtelSpan(serviceName: "svc");
            using (new Scope(parent: null, span5, new AsyncLocalScopeManager(), finishOnClose: true))
            {
                OtlpHelpers.UpdateSpanFromActivity(activity5Mock.Object, span5, default, openTelemetrySemanticsEnabled: false);
            }

            AssertOkStatusWithErrorMsgSerializedOnWire(span5, expectedMsg);

            var legacyActivityMock = new Mock<IActivity>();
            legacyActivityMock.Setup(x => x.Tags).Returns(new[]
            {
                new KeyValuePair<string, string>("otel.status_code", "OK"),
                new KeyValuePair<string, string>(Tags.ErrorMsg, expectedMsg),
            });

            var legacySpan = CreateOtelSpan(serviceName: "svc");
            using (new Scope(parent: null, legacySpan, new AsyncLocalScopeManager(), finishOnClose: true))
            {
                OtlpHelpers.UpdateSpanFromLegacyActivity(legacyActivityMock.Object, legacySpan, openTelemetrySemanticsEnabled: false);
            }

            AssertOkStatusWithErrorMsgSerializedOnWire(legacySpan, expectedMsg);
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

        private Span CreateOtelSpan(string serviceName = null, bool openTelemetrySemanticsEnabled = false)
        {
            var spanContext = _tracer.CreateSpanContext(parent: null, serviceName: serviceName, traceId: new TraceId(0, 1), spanId: 1);
            return new Span(spanContext, DateTimeOffset.UtcNow, new OpenTelemetryTags(), openTelemetrySemanticsEnabled: openTelemetrySemanticsEnabled);
        }

        private sealed class FakeActivityEvent
        {
            public string Name { get; set; }

            public IEnumerable<KeyValuePair<string, object>> Tags { get; set; }

            public DateTimeOffset Timestamp { get; set; }
        }
    }
}
