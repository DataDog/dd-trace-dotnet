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
using Datadog.Trace.Configuration;
using Datadog.Trace.DuckTyping;
using Datadog.Trace.ExtensionMethods;
using Datadog.Trace.OpenTelemetry.Traces;
using Datadog.Trace.Sampling;
using Datadog.Trace.Tagging;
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
        [InlineData((int)Datadog.Trace.Activity.DuckTypes.ActivityStatusCode.Unset, null, null, false, (int)StatusCode.Unset, null)]
        [InlineData((int)Datadog.Trace.Activity.DuckTypes.ActivityStatusCode.Ok, null, "ignored", false, (int)StatusCode.Ok, null)]
        [InlineData((int)Datadog.Trace.Activity.DuckTypes.ActivityStatusCode.Error, null, "activity error", false, (int)StatusCode.Error, "activity error")]
        [InlineData((int)Datadog.Trace.Activity.DuckTypes.ActivityStatusCode.Error, null, "activity error", true, (int)StatusCode.Error, "activity error")]
        [InlineData(0, "UNSET", null, false, (int)StatusCode.Unset, null)]
        [InlineData(0, "OK", null, false, (int)StatusCode.Ok, null)]
        [InlineData(0, "ERROR", "otel desc", false, (int)StatusCode.Error, "otel desc")]
        [InlineData(0, "ERROR", "otel desc", true, (int)StatusCode.Error, "otel desc")]
        public void UpdateSpanFromActivity_MapsStatusAndDescriptionToSpanStatus(
            int activityStatus,
            string statusCodeTag,
            string description,
            bool openTelemetrySemanticsEnabled,
            int expectedStatusCode,
            string expectedDescription)
        {
            var tagObjects = new Dictionary<string, object>();
            if (statusCodeTag is not null)
            {
                tagObjects["otel.status_code"] = statusCodeTag;
                if (description is not null)
                {
                    tagObjects["otel.status_description"] = description;
                }
            }

            var status = statusCodeTag is null
                ? new ActivityStatus((Datadog.Trace.Activity.DuckTypes.ActivityStatusCode)activityStatus, description)
                : default;

            var span = ApplyActivity5(tagObjects, status, openTelemetrySemanticsEnabled: openTelemetrySemanticsEnabled);

            span.Status.StatusCode.Should().Be((StatusCode)expectedStatusCode);
            span.Status.Description.Should().Be(expectedDescription);
            span.Tags.GetTag(Tags.ErrorMsg).Should().BeNull();
        }

        [Fact]
        public void UpdateSpanFromActivity_Activity5ErrorWithHttpStatusFallback_SetsStatusDescription()
        {
            var tagObjects = new Dictionary<string, object> { { "otel.status_code", "ERROR" }, { "http.status_code", "503" }, { "http.status_text", "Service Unavailable" } };
            var span = ApplyActivity5(tagObjects, status: default, kind: ActivityKind.Client);

            span.Status.Should().Be(Status.Error.WithDescription("503 Service Unavailable"));
        }

        [Theory]
        [CombinatorialData]
        public void UpdateSpanFromActivity_ErrorWithExceptionEvent_PrefersExceptionMessageOverFallback(bool useActivityStatus)
        {
            var tagObjects = useActivityStatus
                ? new Dictionary<string, object>()
                : new Dictionary<string, object> { { "otel.status_code", "ERROR" }, { "otel.status_description", "fallback" } };
            var status = useActivityStatus
                ? new ActivityStatus(Datadog.Trace.Activity.DuckTypes.ActivityStatusCode.Error, "fallback")
                : default;

            var span = ApplyActivity5(tagObjects, status, CreateExceptionEvents("from exception event"));

            span.Status.Should().Be(Status.Error.WithDescription("from exception event"));
            span.GetTag(Tags.ErrorMsg).Should().Be("from exception event");
            span.Tags.GetTag(Tags.ErrorMsg).Should().BeNull();
        }

        [Theory]
        [InlineData("Activity6", true, false, "copied msg")]
        [InlineData("Activity5", true, false, "copied msg")]
        [InlineData("Legacy", true, false, "copied msg")]
        [InlineData("Activity6", true, true, "exception event msg")]
        [InlineData("Activity6", false, false, "copied msg")]
        [InlineData("Activity5", false, false, "copied msg")]
        [InlineData("Legacy", false, false, "copied msg")]
        public void UpdateSpanFromActivity_ExplicitErrorMsg_PreservesStatusAndErrorMsgAcrossPaths(
            string path,
            bool isError,
            bool withExceptionEvent,
            string expectedMsg)
        {
            var statusTag = isError ? "STATUS_CODE_ERROR" : "OK";
            var span = path == "Legacy"
                ? ApplyLegacyActivity([new(Tags.ErrorMsg, "copied msg"), new("otel.status_code", statusTag)])
                : ApplyActivity5(
                    path == "Activity6" && !isError
                        ? new Dictionary<string, object> { { Tags.ErrorMsg, "copied msg" } }
                        : new Dictionary<string, object> { { Tags.ErrorMsg, "copied msg" }, { "otel.status_code", statusTag } },
                    path == "Activity6" ? new ActivityStatus(isError ? Datadog.Trace.Activity.DuckTypes.ActivityStatusCode.Error : Datadog.Trace.Activity.DuckTypes.ActivityStatusCode.Ok, null) : default,
                    withExceptionEvent ? CreateExceptionEvents("exception event msg") : null);

            span.Status.Should().Be(isError ? Status.Error.WithDescription(expectedMsg) : Status.Ok);
            span.Error.Should().Be(isError);
            span.GetTag(Tags.ErrorMsg).Should().Be(expectedMsg);
            span.Tags.GetTag(Tags.ErrorMsg).Should().Be(isError ? null : expectedMsg);
        }

        private static object[] CreateExceptionEvents(string message) =>
        [
            new FakeActivityEvent(
                OtlpHelpers.OpenTelemetryException,
                new Dictionary<string, object> { { OtlpHelpers.OpenTelemetryErrorType, "System.Exception" }, { OtlpHelpers.OpenTelemetryErrorMsg, message }, { OtlpHelpers.OpenTelemetryErrorStack, "stack" } },
                DateTimeOffset.UtcNow),
        ];

        private Span ApplyActivity5(
            Dictionary<string, object> tagObjects,
            ActivityStatus status,
            object[] events = null,
            ActivityKind kind = ActivityKind.Internal,
            bool openTelemetrySemanticsEnabled = false)
        {
            var activityMock = new Mock<IActivity5>();
            activityMock.Setup(x => x.Kind).Returns(kind);
            activityMock.Setup(x => x.TagObjects).Returns(tagObjects);
            if (events is not null)
            {
                activityMock.Setup(x => x.Events).Returns(events);
            }

            var span = CreateOtelSpan(serviceName: "svc", openTelemetrySemanticsEnabled: openTelemetrySemanticsEnabled);
            using var scope = new Scope(parent: null, span, new AsyncLocalScopeManager(), finishOnClose: true);
            OtlpHelpers.UpdateSpanFromActivity(activityMock.Object, span, in status, openTelemetrySemanticsEnabled: openTelemetrySemanticsEnabled);
            return span;
        }

        private Span ApplyLegacyActivity(KeyValuePair<string, string>[] tags)
        {
            var activityMock = new Mock<IActivity>();
            activityMock.Setup(x => x.Tags).Returns(tags);

            var span = CreateOtelSpan(serviceName: "svc");
            using var scope = new Scope(parent: null, span, new AsyncLocalScopeManager(), finishOnClose: true);
            OtlpHelpers.UpdateSpanFromLegacyActivity(activityMock.Object, span, openTelemetrySemanticsEnabled: false);
            return span;
        }

        private Span CreateOtelSpan(string serviceName = null, bool openTelemetrySemanticsEnabled = false)
        {
            var spanContext = _tracer.CreateSpanContext(parent: null, serviceName: serviceName, traceId: new TraceId(0, 1), spanId: 1);
            return new Span(spanContext, DateTimeOffset.UtcNow, new OpenTelemetryTags(), openTelemetrySemanticsEnabled: openTelemetrySemanticsEnabled);
        }

        private sealed class FakeActivityEvent(string name, IEnumerable<KeyValuePair<string, object>> tags, DateTimeOffset timestamp)
        {
            public string Name { get; } = name;

            public IEnumerable<KeyValuePair<string, object>> Tags { get; } = tags;

            public DateTimeOffset Timestamp { get; } = timestamp;
        }
    }
}
