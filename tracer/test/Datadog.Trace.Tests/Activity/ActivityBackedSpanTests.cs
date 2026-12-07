// <copyright file="ActivityBackedSpanTests.cs" company="Datadog">
// Unless explicitly stated otherwise all files in this repository are licensed under the Apache 2 License.
// This product includes software developed at Datadog (https://www.datadoghq.com/). Copyright 2017 Datadog, Inc.
// </copyright>

#nullable enable

using System;
using System.Collections.Generic;
using System.Collections.Specialized;
using System.Linq;
using System.Threading.Tasks;
using Datadog.Trace.Activity;
using Datadog.Trace.Activity.DuckTypes;
using Datadog.Trace.Agent;
using Datadog.Trace.Agent.MessagePack;
using Datadog.Trace.Configuration;
using Datadog.Trace.DuckTyping;
using Datadog.Trace.ExtensionMethods;
using Datadog.Trace.Headers;
using Datadog.Trace.Propagators;
using Datadog.Trace.Tagging;
using Datadog.Trace.TestHelpers;
using Datadog.Trace.TestHelpers.TestTracer;
using Datadog.Trace.Util;
using FluentAssertions;
using Moq;
using Xunit;
using SD = System.Diagnostics;

namespace Datadog.Trace.Tests.Activity
{
    [Collection(nameof(ActivityTestsCollection))]
    [TracerRestorer]
    public class ActivityBackedSpanTests
    {
        [Fact]
        public async Task FlagOff_DefaultBehaviorIsUnchangedAndNoOp()
        {
            await using var tracer = TracerHelper.CreateWithFakeAgent(new TracerSettings());
            var initialCurrent = SD.Activity.Current;

            using (var scope = tracer.StartActiveInternal("manual.op"))
            {
                var span = scope.Span;
                span.ActivityBackingStore.Should().BeNull();
                span.TagStorage.Should().BeSameAs(span.Tags);
                span.SpanEvents.Should().BeNull();
                SD.Activity.Current.Should().BeSameAs(initialCurrent);

                var spanEvent = new SpanEvent("flag.off.event", new DateTimeOffset(2024, 1, 1, 0, 0, 0, TimeSpan.Zero));
                span.AddEvent(spanEvent);
                span.SpanEvents.Should().BeOfType<List<SpanEvent>>().Which.Should().ContainSingle().Which.Should().BeSameAs(spanEvent);
                SD.Activity.Current.Should().BeSameAs(initialCurrent);
            }

            SD.Activity.Current.Should().BeSameAs(initialCurrent);
        }

        [Fact]
        public void BridgeExclusion_OnShouldListenToReturnsFalseForDatadogActivitySource()
        {
            var source = new Mock<IActivitySource>();
            source.SetupGet(s => s.Name).Returns(ActivityBackingStore.SourceName);
            source.SetupGet(s => s.Version).Returns((string?)null);

            ActivityListenerHandler.OnShouldListenTo(source.Object).Should().BeFalse();
        }

        [Fact]
        public async Task ReservedSpanId_UsesActivityBackingStoreWhenSupported()
        {
            await using var tracer = CreateActivityBackedTracer();
            const ulong reservedSpanId = 0x123456789ABCDEF0UL;

            var span = tracer.StartSpan("reserved.op", spanId: reservedSpanId);
            try
            {
                span.SpanId.Should().Be(reservedSpanId);
#if NET6_0_OR_GREATER
                span.ActivityBackingStore.Should().NotBeNull();
                span.TagStorage.Should().BeSameAs(span.ActivityBackingStore);
                ((SD.Activity)span.ActivityBackingStore!.ActivityObject!).SpanId.ToHexString().Should().Be(span.Context.RawSpanId);
#else
                span.ActivityBackingStore.Should().BeNull();
                span.TagStorage.Should().BeSameAs(span.Tags);
#endif
            }
            finally
            {
                span.Finish();
            }
        }

        [Fact]
        public async Task ExplicitTraceIdWithoutParent_UsesActivityBackingStoreWhenSupported()
        {
            await using var tracer = CreateActivityBackedTracer();
            var explicitTraceId = new TraceId(0x0102030405060708UL, 0x1112131415161718UL);

            var span = tracer.StartSpan("explicit.trace", traceId: explicitTraceId);
            try
            {
                span.TraceId128.Should().Be(explicitTraceId);
#if NET6_0_OR_GREATER
                span.ActivityBackingStore.Should().NotBeNull();
                ((SD.Activity)span.ActivityBackingStore!.ActivityObject!).TraceId.ToHexString().Should().Be(span.Context.RawTraceId);
#else
                span.ActivityBackingStore.Should().BeNull();
#endif
            }
            finally
            {
                span.Finish();
            }
        }

#if !NET6_0_OR_GREATER
        [Fact]
        public async Task FlagOn_WithoutDiagnosticSource6_FallsBackCleanlyToStandardSpanStorage()
        {
            await using var tracer = CreateActivityBackedTracer();

            using var scope = tracer.StartActiveInternal("fallback.op");
            scope.Span.ActivityBackingStore.Should().BeNull();
            scope.Span.TagStorage.Should().BeSameAs(scope.Span.Tags);
        }
#endif

#if NET6_0_OR_GREATER
        [Fact]
        public async Task FlagOn_ManualSpanStoresLiveStateAndSerializesFromActivity()
        {
            await using var tracer = CreateActivityBackedTracer();
            var stoppedActivities = new HashSet<SD.Activity>();
            using var observer = CreateDatadogSourceObserver(stoppedActivities);

            var explicitStart = new DateTimeOffset(2025, 1, 2, 3, 4, 5, TimeSpan.Zero);

            var span = tracer.StartSpan("manual.work", startTime: explicitStart);
            var backingStore = span.ActivityBackingStore;
            backingStore.Should().NotBeNull();
            span.Tags.Should().BeSameAs(backingStore);
            span.TagStorage.Should().BeSameAs(backingStore);

            var activity = backingStore!.ActivityObject.Should().BeOfType<SD.Activity>().Subject;
            activity.Source.Name.Should().Be(ActivityBackingStore.SourceName);
            activity.OperationName.Should().Be("manual.work");
            activity.TraceId.ToString().Should().Be(span.Context.RawTraceId);
            activity.SpanId.ToString().Should().Be(span.Context.RawSpanId);
            stoppedActivities.Should().NotContain(activity);
#if NET7_0_OR_GREATER
            activity.IsStopped.Should().BeFalse();
#endif

            // ResourceName <-> Activity.DisplayName two-way sync and null safety
            span.ResourceName = "GET /items";
            activity.DisplayName.Should().Be("GET /items");

            activity.DisplayName = "GET /items/{id}";
            span.ResourceName.Should().Be("GET /items/{id}");

            span.ResourceName = null;
            activity.DisplayName.Should().Be("manual.work");
            span.ResourceName.Should().Be("manual.work");

            span.ResourceName = "GET /items/final";

            // StartTime <-> Activity.StartTimeUtc
            span.StartTime.Should().Be(explicitStart);
            activity.StartTimeUtc.Should().Be(explicitStart.UtcDateTime);

            var updatedStart = explicitStart.AddSeconds(10);
            span.SetStartTime(updatedStart);
            span.StartTime.Should().Be(updatedStart);
            activity.StartTimeUtc.Should().Be(updatedStart.UtcDateTime);

            // String tags, removal, Activity-native writes, OpenTelemetryTags properties, SetTags, and metrics
            span.SetTag("custom.key", "initial");
            activity.GetTagItem("custom.key").Should().Be("initial");
            span.GetTag("custom.key").Should().Be("initial");

            span.SetTag("custom.key", "updated");
            activity.GetTagItem("custom.key").Should().Be("updated");

            span.SetTag("remove.me", "temp");
            activity.GetTagItem("remove.me").Should().Be("temp");
            span.SetTag("remove.me", null);
            activity.GetTagItem("remove.me").Should().BeNull();
            span.GetTag("remove.me").Should().BeNull();

            activity.SetTag("from.activity.str", "live");
            activity.SetTag("from.activity.bool", true);
            activity.SetTag("from.activity.num", 42);
            span.GetTag("from.activity.str").Should().Be("live");
            span.GetTag("from.activity.bool").Should().Be("true");
            span.GetTag("from.activity.num").Should().Be("42");

            backingStore.SpanKind = SpanKinds.Client;
            activity.GetTagItem(Tags.SpanKind).Should().Be(SpanKinds.Client);
            backingStore.SpanKind.Should().Be(SpanKinds.Client);

            backingStore.SetTags(
                new KeyValuePair<string, string?>("batch.1", "v1"),
                new KeyValuePair<string, string?>("batch.2", "v2"),
                new KeyValuePair<string, string?>("batch.3", "v3"));
            activity.GetTagItem("batch.2").Should().Be("v2");

            span.SetMetric("custom.metric", 3.5);
            span.GetMetric("custom.metric").Should().Be(3.5);

            // Finish with explicit duration
            var explicitDuration = TimeSpan.FromMilliseconds(250);
            span.Finish(explicitDuration);
            stoppedActivities.Should().Contain(activity);
#if NET7_0_OR_GREATER
            activity.IsStopped.Should().BeTrue();
#endif
            span.Duration.Should().Be(explicitDuration);
            activity.Duration.Should().Be(explicitDuration);
            span.ToString().Should().Contain("custom.key (tag):updated");

            // Serialize through SpanMessagePackFormatter and deserialize back
            var formatter = SpanFormatterResolver.Instance.GetFormatter<TraceChunkModel>();
            var traceChunk = new TraceChunkModel(new SpanCollection([span]));
            byte[] bytes = [];
            var length = formatter.Serialize(ref bytes, 0, traceChunk, SpanFormatterResolver.Instance);
            var deserialized = global::MessagePack.MessagePackSerializer.Deserialize<MockSpan[]>(new ArraySegment<byte>(bytes, 0, length));

            deserialized.Should().ContainSingle();
            var wire = deserialized[0];
            wire.TraceId.Should().Be(span.TraceId);
            wire.SpanId.Should().Be(span.SpanId);
            wire.Name.Should().Be("manual.work");
            wire.Resource.Should().Be("GET /items/final");
            wire.Start.Should().Be(updatedStart.ToUnixTimeNanoseconds());
            wire.Duration.Should().Be(explicitDuration.ToNanoseconds());
            wire.Tags["custom.key"].Should().Be("updated");
            wire.Tags["from.activity.str"].Should().Be("live");
            wire.Tags["from.activity.bool"].Should().Be("true");
            wire.Tags["from.activity.num"].Should().Be("42");
            wire.Tags[Tags.SpanKind].Should().Be(SpanKinds.Client);
            wire.Tags["batch.1"].Should().Be("v1");
            wire.Tags.Should().NotContainKey("remove.me");
            wire.Metrics["custom.metric"].Should().Be(3.5);
        }

        [Fact]
        public async Task FlagOn_ZeroAndNegativeFinishDurationPreserveZeroDuration()
        {
            await using var tracer = CreateActivityBackedTracer();
            var stoppedActivities = new HashSet<SD.Activity>();
            using var observer = CreateDatadogSourceObserver(stoppedActivities);

            var zeroSpan = tracer.StartSpan("zero.duration");
            var zeroActivity = (SD.Activity)zeroSpan.ActivityBackingStore!.ActivityObject!;
            zeroSpan.Finish(TimeSpan.Zero);
            stoppedActivities.Should().Contain(zeroActivity);
#if NET7_0_OR_GREATER
            zeroActivity.IsStopped.Should().BeTrue();
#endif
            zeroSpan.Duration.Should().Be(TimeSpan.Zero);
            zeroActivity.Duration.Should().Be(TimeSpan.FromTicks(1));

            var negativeSpan = tracer.StartSpan("negative.duration");
            var negativeActivity = (SD.Activity)negativeSpan.ActivityBackingStore!.ActivityObject!;
            negativeSpan.Finish(TimeSpan.FromMilliseconds(-50));
            stoppedActivities.Should().Contain(negativeActivity);
#if NET7_0_OR_GREATER
            negativeActivity.IsStopped.Should().BeTrue();
#endif
            negativeSpan.Duration.Should().Be(TimeSpan.Zero);
            negativeActivity.Duration.Should().Be(TimeSpan.FromTicks(1));
        }

        [Fact]
        public async Task FlagOn_StartSpanDoesNotMutateActivityCurrent()
        {
            await using var tracer = CreateActivityBackedTracer();
            var previousCurrent = SD.Activity.Current;
            try
            {
                SD.Activity.Current = null;
                var detached1 = tracer.StartSpan("detached.null");
                try
                {
                    SD.Activity.Current.Should().BeNull();
                    detached1.ActivityBackingStore.Should().NotBeNull();
                }
                finally
                {
                    detached1.Finish();
                }

                using var external = new SD.Activity("external.current").Start();
                SD.Activity.Current.Should().BeSameAs(external);

                var detached2 = tracer.StartSpan("detached.with.external");
                try
                {
                    SD.Activity.Current.Should().BeSameAs(external);
                    detached2.ActivityBackingStore.Should().NotBeNull();
                }
                finally
                {
                    detached2.Finish();
                }

                SD.Activity.Current.Should().BeSameAs(external);
            }
            finally
            {
                SD.Activity.Current = previousCurrent;
            }
        }

        [Fact]
        public async Task FlagOn_ScopeFinishOnCloseTrue_SetsAndRestoresActivityCurrent()
        {
            await using var tracer = CreateActivityBackedTracer();
            var stoppedActivities = new HashSet<SD.Activity>();
            using var observer = CreateDatadogSourceObserver(stoppedActivities);
            var previousCurrent = SD.Activity.Current;
            try
            {
                SD.Activity.Current = null;

                // From null Activity.Current
                SD.Activity ownedFromNull;
                using (var scope = tracer.StartActiveInternal("active.from.null", finishOnClose: true))
                {
                    ownedFromNull = (SD.Activity)scope.Span.ActivityBackingStore!.ActivityObject!;
                    SD.Activity.Current.Should().BeSameAs(ownedFromNull);
                    stoppedActivities.Should().NotContain(ownedFromNull);
                }

                stoppedActivities.Should().Contain(ownedFromNull);
                SD.Activity.Current.Should().BeNull();

                // From non-null external Activity.Current
                using var external = new SD.Activity("external.outer").Start();
                SD.Activity ownedFromExternal;
                using (var scope = tracer.StartActiveInternal("active.from.external", finishOnClose: true))
                {
                    ownedFromExternal = (SD.Activity)scope.Span.ActivityBackingStore!.ActivityObject!;
                    SD.Activity.Current.Should().BeSameAs(ownedFromExternal);
                }

                stoppedActivities.Should().Contain(ownedFromExternal);
                SD.Activity.Current.Should().BeSameAs(external);
            }
            finally
            {
                SD.Activity.Current = previousCurrent;
            }
        }

        [Fact]
        public async Task FlagOn_ScopeFinishOnCloseFalse_RestoresActivityCurrentWithoutStoppingSpan()
        {
            await using var tracer = CreateActivityBackedTracer();
            var stoppedActivities = new HashSet<SD.Activity>();
            using var observer = CreateDatadogSourceObserver(stoppedActivities);
            var previousCurrent = SD.Activity.Current;
            try
            {
                using var external = new SD.Activity("external.before").Start();
                Span span;
                SD.Activity ownedActivity;

                using (var scope = tracer.StartActiveInternal("long.lived", finishOnClose: false))
                {
                    span = scope.Span;
                    ownedActivity = (SD.Activity)span.ActivityBackingStore!.ActivityObject!;
                    SD.Activity.Current.Should().BeSameAs(ownedActivity);
                }

                // Scope closed: Activity.Current restored, span & Activity still running
                SD.Activity.Current.Should().BeSameAs(external);
                span.IsFinished.Should().BeFalse();
                stoppedActivities.Should().NotContain(ownedActivity);

                // Finishing the span later stops its Activity without disturbing external Activity.Current
                span.Finish();
                span.IsFinished.Should().BeTrue();
                stoppedActivities.Should().Contain(ownedActivity);
                SD.Activity.Current.Should().BeSameAs(external);
            }
            finally
            {
                SD.Activity.Current = previousCurrent;
            }
        }

        [Fact]
        public async Task FlagOn_IndependentScopeAndSpanLifetimes_HandleReactivationEarlyFinishAndNewerActivity()
        {
            await using var tracer = CreateActivityBackedTracer();
            var stoppedActivities = new HashSet<SD.Activity>();
            using var observer = CreateDatadogSourceObserver(stoppedActivities);
            var previousCurrent = SD.Activity.Current;
            try
            {
                SD.Activity.Current = null;

                // 1. Span created detached, activated twice, finished on second scope
                var span = tracer.StartSpan("reactivated.span");
                var ownedActivity = (SD.Activity)span.ActivityBackingStore!.ActivityObject!;
                SD.Activity.Current.Should().BeNull();

                using (tracer.ActivateSpan(span, finishOnClose: false))
                {
                    SD.Activity.Current.Should().BeSameAs(ownedActivity);
                }

                SD.Activity.Current.Should().BeNull();
                stoppedActivities.Should().NotContain(ownedActivity);

                using var unrelated = new SD.Activity("unrelated.current").Start();
                using (tracer.ActivateSpan(span, finishOnClose: true))
                {
                    SD.Activity.Current.Should().BeSameAs(ownedActivity);
                }

                stoppedActivities.Should().Contain(ownedActivity);
                SD.Activity.Current.Should().BeSameAs(unrelated);

                // 2. Early span.Finish() before scope.Dispose()
                using (var earlyScope = tracer.StartActiveInternal("early.finish", finishOnClose: true))
                {
                    var earlyActivity = (SD.Activity)earlyScope.Span.ActivityBackingStore!.ActivityObject!;
                    SD.Activity.Current.Should().BeSameAs(earlyActivity);

                    earlyScope.Span.Finish();
                    stoppedActivities.Should().Contain(earlyActivity);
                    SD.Activity.Current.Should().BeSameAs(unrelated);
                }

                SD.Activity.Current.Should().BeSameAs(unrelated);

                // 3. Closing scope with FinishOnClose == false does not clobber a newer unstopped Activity
                SD.Activity? newerUnstopped = null;
                Span? outerSpan = null;
                try
                {
                    using (var outerScope = tracer.StartActiveInternal("outer.no.finish", finishOnClose: false))
                    {
                        outerSpan = outerScope.Span;
                        newerUnstopped = new SD.Activity("newer.unstopped").Start();
                        SD.Activity.Current.Should().BeSameAs(newerUnstopped);
                    }

                    SD.Activity.Current.Should().BeSameAs(newerUnstopped);
                }
                finally
                {
                    newerUnstopped?.Stop();
                    outerSpan?.Finish();
                }

                SD.Activity.Current.Should().BeSameAs(unrelated);
            }
            finally
            {
                SD.Activity.Current = previousCurrent;
            }
        }

        [Fact]
        public async Task FlagOn_ParentResolution_ExplicitActiveAmbientAndRootPrecedence()
        {
            await using var tracer = CreateActivityBackedTracer();
            var previousCurrent = SD.Activity.Current;
            try
            {
                SD.Activity.Current = null;

                // 1. Ambient W3C Activity.Current when no Datadog scope is active
                using var ambient = new SD.Activity("ambient.w3c");
                ambient.SetIdFormat(SD.ActivityIdFormat.W3C);
                ambient.ActivityTraceFlags = SD.ActivityTraceFlags.Recorded;
                ambient.TraceStateString = "vendor=abc";
                ambient.Start();

                var ambientChild = tracer.StartSpan("child.of.ambient");
                try
                {
                    var childActivity = (SD.Activity)ambientChild.ActivityBackingStore!.ActivityObject!;
                    childActivity.TraceId.Should().Be(ambient.TraceId);
                    childActivity.ParentSpanId.Should().Be(ambient.SpanId);
                    childActivity.TraceStateString.Should().Be("vendor=abc");
                    ambientChild.Context.RawTraceId.Should().Be(ambient.TraceId.ToString());
                    HexString.TryParseUInt64(ambient.SpanId.ToString(), out var ambientSpanId).Should().BeTrue();
                    ambientChild.Context.ParentId.Should().Be(ambientSpanId);
                }
                finally
                {
                    ambientChild.Finish();
                }

                // 2. Active standard (non-Activity-backed) Datadog parent takes precedence over unrelated ambient Activity.Current
                var standardParentContext = tracer.CreateSpanContext(
                    parent: SpanContext.None,
                    traceId: new TraceId(0x1111222233334444UL, 0x5555666677778888UL),
                    spanId: 0x2222333344445555UL);
                var standardParent = new Span(standardParentContext, start: null) { OperationName = "standard.dd.parent" };
                standardParentContext.TraceContext.AddSpan(standardParent);
                standardParent.ActivityBackingStore.Should().BeNull();
                using (tracer.ActivateSpan(standardParent, finishOnClose: true))
                {
                    // Ambient Activity.Current is still the unrelated W3C Activity
                    SD.Activity.Current.Should().BeSameAs(ambient);

                    var childOfStandardActive = tracer.StartSpan("child.of.standard.active");
                    try
                    {
                        childOfStandardActive.ActivityBackingStore.Should().NotBeNull();
                        var childActivity = (SD.Activity)childOfStandardActive.ActivityBackingStore!.ActivityObject!;
                        childActivity.TraceId.ToString().Should().Be(standardParent.Context.RawTraceId);
                        childActivity.TraceId.Should().NotBe(ambient.TraceId);
                        childActivity.ParentSpanId.ToString().Should().Be(standardParent.Context.RawSpanId);
                        childActivity.ParentSpanId.Should().NotBe(ambient.SpanId);
                        childOfStandardActive.Context.ParentId.Should().Be(standardParent.SpanId);
                        SD.Activity.Current.Should().BeSameAs(ambient);
                    }
                    finally
                    {
                        childOfStandardActive.Finish();
                    }
                }

                // 3. Explicit parent and SpanContext.None override active Activity-backed scope and ambient Activity
                using (var activeParentScope = tracer.StartActiveInternal("active.dd.parent"))
                {
                    var activeParent = activeParentScope.Span;

                    // 3. Explicit parent overrides both active Datadog scope and ambient Activity
                    var explicitParentTraceId = new TraceId(0xAAAABBBBCCCCDDDDUL, 0x1111222233334444UL);
                    const ulong explicitParentSpanId = 0x5555666677778888UL;
                    var explicitParent = new SpanContext(
                        explicitParentTraceId,
                        explicitParentSpanId,
                        samplingPriority: null,
                        serviceName: "upstream",
                        origin: null,
                        isRemote: true)
                    {
                        AdditionalW3CTraceState = "foo=bar",
                    };

                    var childOfExplicit = tracer.StartSpan("child.of.explicit", parent: explicitParent);
                    try
                    {
                        var childActivity = (SD.Activity)childOfExplicit.ActivityBackingStore!.ActivityObject!;
                        childActivity.TraceId.ToString().Should().Be(explicitParent.RawTraceId);
                        childActivity.ParentSpanId.ToString().Should().Be(explicitParent.RawSpanId);
#if NET7_0_OR_GREATER
                        childActivity.HasRemoteParent.Should().BeTrue();
#endif
                        childActivity.TraceStateString.Should().Be("foo=bar");
                        childOfExplicit.TraceId128.Should().Be(explicitParentTraceId);
                        childOfExplicit.Context.ParentId.Should().Be(explicitParentSpanId);

                        // Sampling decision must not have been forced prematurely on explicit parent
                        explicitParent.SamplingPriority.Should().BeNull();
                    }
                    finally
                    {
                        childOfExplicit.Finish();
                    }

                    // 4. SpanContext.None forces a brand-new root span despite active scope and ambient Activity
                    var forcedRoot = tracer.StartSpan("forced.root", parent: SpanContext.None);
                    try
                    {
                        var rootActivity = (SD.Activity)forcedRoot.ActivityBackingStore!.ActivityObject!;
                        rootActivity.TraceId.ToString().Should().NotBe(activeParent.Context.RawTraceId);
                        rootActivity.TraceId.Should().NotBe(ambient.TraceId);
                        rootActivity.ParentSpanId.Should().Be(default(SD.ActivitySpanId));
                        forcedRoot.Context.ParentId.Should().Be(0UL);
                    }
                    finally
                    {
                        forcedRoot.Finish();
                    }

                    // Active scope's owned Activity is still current
                    SD.Activity.Current.Should().BeSameAs(activeParent.ActivityBackingStore!.ActivityObject!);
                }
            }
            finally
            {
                SD.Activity.Current = previousCurrent;
            }
        }

        [Fact]
        public async Task FlagOn_CallerSuppliedTypedTags_UsesActivityBackingStoreAndSerializesIntact()
        {
            await using var tracer = CreateActivityBackedTracer();

            var httpTags = new HttpTags
            {
                HttpMethod = "POST",
                HttpUrl = "https://example.test/orders",
                HttpStatusCode = 201,
            };

            var span = tracer.StartSpan("http.request", tags: httpTags);
            span.SetMetric("http.custom.metric", 4.5);
            span.Finish(TimeSpan.FromMilliseconds(15));

            span.ActivityBackingStore.Should().NotBeNull();
            span.Tags.Should().BeSameAs(httpTags);
            span.TagStorage.Should().BeSameAs(span.ActivityBackingStore);

            var formatter = SpanFormatterResolver.Instance.GetFormatter<TraceChunkModel>();
            var traceChunk = new TraceChunkModel(new SpanCollection([span]));
            byte[] bytes = [];
            var length = formatter.Serialize(ref bytes, 0, traceChunk, SpanFormatterResolver.Instance);
            var deserialized = global::MessagePack.MessagePackSerializer.Deserialize<MockSpan[]>(new ArraySegment<byte>(bytes, 0, length));

            deserialized.Should().ContainSingle();
            var wireSpan = deserialized[0];
            wireSpan.Tags["http.method"].Should().Be("POST");
            wireSpan.Tags["http.url"].Should().Be("https://example.test/orders");
            wireSpan.Tags["http.status_code"].Should().Be("201");
            wireSpan.Metrics["http.custom.metric"].Should().Be(4.5);
        }

        [Fact]
        public async Task FlagOn_ConcurrentAsyncActivationsOfDetachedSpan_RestorePerActivationActivityCurrent()
        {
            await using var tracer = CreateActivityBackedTracer();
            var previousCurrent = SD.Activity.Current;
            var gateTimeout = TimeSpan.FromSeconds(30);
            try
            {
                SD.Activity.Current = null;

                // 1. Competing interleaving: branch B closes a non-finishing activation while a newer Activity
                // is current, then branch A closes a finishing activation of the same detached span.
                // Branch A must restore A's ambient Activity (never B's).
                var detachedSpan = tracer.StartSpan("detached.shared.competing");
                detachedSpan.ActivityBackingStore.Should().NotBeNull();
                var detachedActivity = (SD.Activity)detachedSpan.ActivityBackingStore!.ActivityObject!;

                var branchAActivated = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
                var branchBClosedUnderNewer = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
                var branchAFinished = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);

                var branchA = Task.Run(async () =>
                {
                    using var ambientA = new SD.Activity("ambient.branch.a").Start();
                    try
                    {
                        using (tracer.ActivateSpan(detachedSpan, finishOnClose: true))
                        {
                            SD.Activity.Current.Should().BeSameAs(detachedActivity);
                            branchAActivated.TrySetResult(true);
                            await branchBClosedUnderNewer.Task.WaitAsync(gateTimeout);
                        }

                        SD.Activity.Current.Should().BeSameAs(ambientA);
                        detachedSpan.IsFinished.Should().BeTrue();
                    }
                    finally
                    {
                        branchAActivated.TrySetResult(false);
                        branchAFinished.TrySetResult(true);
                    }
                });

                var branchB = Task.Run(async () =>
                {
                    using var ambientB = new SD.Activity("ambient.branch.b").Start();
                    SD.Activity? newerB = null;
                    try
                    {
                        await branchAActivated.Task.WaitAsync(gateTimeout);

                        using (tracer.ActivateSpan(detachedSpan, finishOnClose: false))
                        {
                            SD.Activity.Current.Should().BeSameAs(detachedActivity);
                            newerB = new SD.Activity("newer.branch.b").Start();
                            SD.Activity.Current.Should().BeSameAs(newerB);
                        }

                        // Non-finishing close under newerB left newerB current and recorded B's detached restore locally
                        SD.Activity.Current.Should().BeSameAs(newerB);
                        branchBClosedUnderNewer.TrySetResult(true);

                        await branchAFinished.Task.WaitAsync(gateTimeout);
                    }
                    finally
                    {
                        branchBClosedUnderNewer.TrySetResult(false);
                        newerB?.Stop();
                    }
                });

                await Task.WhenAll(branchA, branchB).WaitAsync(gateTimeout);

                // 2. Concurrent non-finishing activations restore each branch's own ambient Activity independently
                var sharedNonFinishing = tracer.StartSpan("detached.shared.nonfinishing");
                sharedNonFinishing.ActivityBackingStore.Should().NotBeNull();
                var sharedActivity = (SD.Activity)sharedNonFinishing.ActivityBackingStore!.ActivityObject!;

                var nonFinishAActivated = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
                var nonFinishBActivated = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
                var nonFinishAClosed = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);

                var nfA = Task.Run(async () =>
                {
                    using var ambientA = new SD.Activity("nf.ambient.a").Start();
                    try
                    {
                        using (tracer.ActivateSpan(sharedNonFinishing, finishOnClose: false))
                        {
                            SD.Activity.Current.Should().BeSameAs(sharedActivity);
                            nonFinishAActivated.TrySetResult(true);
                            await nonFinishBActivated.Task.WaitAsync(gateTimeout);
                        }

                        SD.Activity.Current.Should().BeSameAs(ambientA);
                    }
                    finally
                    {
                        nonFinishAActivated.TrySetResult(false);
                        nonFinishAClosed.TrySetResult(true);
                    }
                });

                var nfB = Task.Run(async () =>
                {
                    using var ambientB = new SD.Activity("nf.ambient.b").Start();
                    try
                    {
                        await nonFinishAActivated.Task.WaitAsync(gateTimeout);

                        using (tracer.ActivateSpan(sharedNonFinishing, finishOnClose: false))
                        {
                            SD.Activity.Current.Should().BeSameAs(sharedActivity);
                            nonFinishBActivated.TrySetResult(true);
                            await nonFinishAClosed.Task.WaitAsync(gateTimeout);
                        }

                        SD.Activity.Current.Should().BeSameAs(ambientB);
                    }
                    finally
                    {
                        nonFinishBActivated.TrySetResult(false);
                    }
                });

                await Task.WhenAll(nfA, nfB).WaitAsync(gateTimeout);

                sharedNonFinishing.IsFinished.Should().BeFalse();
                sharedNonFinishing.Finish();
                sharedNonFinishing.IsFinished.Should().BeTrue();
            }
            finally
            {
                SD.Activity.Current = previousCurrent;
            }
        }

        [Fact]
        public async Task FlagOn_NestedActivationOfSameSpan_InnerFinishRestoresExternalActivity()
        {
            await using var tracer = CreateActivityBackedTracer();
            var previousCurrent = SD.Activity.Current;
            try
            {
                SD.Activity.Current = null;
                using var external = new SD.Activity("external.nested.same.span").Start();

                var detachedSpan = tracer.StartSpan("detached.nested.same.span");
                detachedSpan.ActivityBackingStore.Should().NotBeNull();
                var ownedActivity = (SD.Activity)detachedSpan.ActivityBackingStore!.ActivityObject!;

                using (tracer.ActivateSpan(detachedSpan, finishOnClose: false))
                {
                    SD.Activity.Current.Should().BeSameAs(ownedActivity);

                    using (tracer.ActivateSpan(detachedSpan, finishOnClose: true))
                    {
                        SD.Activity.Current.Should().BeSameAs(ownedActivity);
                    }

                    // Inner finishing close stopped ownedActivity; must walk past outer same-span activation to external
                    detachedSpan.IsFinished.Should().BeTrue();
                    SD.Activity.Current.Should().BeSameAs(external);
                }

                SD.Activity.Current.Should().BeSameAs(external);
                ActivityBackedFactory.TakeDetachedRestore(detachedSpan.ActivityBackingStore!).Should().BeNull();
            }
            finally
            {
                SD.Activity.Current = previousCurrent;
            }
        }

        [Fact]
        public async Task FlagOn_OuterSpanFinishesBeforeInnerSpan_AcrossInterveningStandardScope_RestoresExternalAncestor()
        {
            await using var tracer = CreateActivityBackedTracer();
            var previousCurrent = SD.Activity.Current;
            try
            {
                SD.Activity.Current = null;
                using var external = new SD.Activity("external.ancestor.mixed").Start();

                using (var outerScope = tracer.StartActiveInternal("backed.outer", finishOnClose: true))
                {
                    var outerActivity = (SD.Activity)outerScope.Span.ActivityBackingStore!.ActivityObject!;
                    SD.Activity.Current.Should().BeSameAs(outerActivity);

                    // Intervening standard (non-Activity-backed) scope
                    var middleStandardContext = tracer.CreateSpanContext(spanId: 0x3333444455556666UL);
                    var middleStandardSpan = new Span(middleStandardContext, start: null) { OperationName = "standard.middle" };
                    middleStandardContext.TraceContext.AddSpan(middleStandardSpan);
                    middleStandardSpan.ActivityBackingStore.Should().BeNull();
                    using (tracer.ActivateSpan(middleStandardSpan, finishOnClose: true))
                    {
                        SD.Activity.Current.Should().BeSameAs(outerActivity);

                        using (var innerScope = tracer.StartActiveInternal("backed.inner", finishOnClose: true))
                        {
                            var innerActivity = (SD.Activity)innerScope.Span.ActivityBackingStore!.ActivityObject!;
                            SD.Activity.Current.Should().BeSameAs(innerActivity);

                            // Backed outer finishes early while standard middle and backed inner are still active
                            outerScope.Span.Finish();
                            outerActivity.Duration.Should().BeGreaterThan(TimeSpan.Zero);
                            SD.Activity.Current.Should().BeSameAs(innerActivity);
                        }

                        // Closing backed inner must walk across standard middle and stopped backed outer to restore external
                        SD.Activity.Current.Should().BeSameAs(external);
                    }

                    SD.Activity.Current.Should().BeSameAs(external);
                }

                SD.Activity.Current.Should().BeSameAs(external);
            }
            finally
            {
                SD.Activity.Current = previousCurrent;
            }
        }

        [Theory]
        [InlineData(true, true)]
        [InlineData(true, false)]
        [InlineData(false, true)]
        [InlineData(false, false)]
        public async Task FlagOn_OuterSpanFinishesBeforeInnerSpan_RestoresRunningAncestorSafely(
            bool hasExternalAncestor,
            bool innerFinishOnClose)
        {
            await using var tracer = CreateActivityBackedTracer();
            var previousCurrent = SD.Activity.Current;
            SD.Activity? external = null;
            try
            {
                SD.Activity.Current = null;
                if (hasExternalAncestor)
                {
                    external = new SD.Activity("external.ancestor");
                    external.Start();
                }

                Span innerSpan;
                using (var outerScope = tracer.StartActiveInternal("outer.span", finishOnClose: true))
                {
                    var outerActivity = (SD.Activity)outerScope.Span.ActivityBackingStore!.ActivityObject!;
                    SD.Activity.Current.Should().BeSameAs(outerActivity);

                    using (var innerScope = tracer.StartActiveInternal("inner.span", finishOnClose: innerFinishOnClose))
                    {
                        innerSpan = innerScope.Span;
                        var innerActivity = (SD.Activity)innerSpan.ActivityBackingStore!.ActivityObject!;
                        SD.Activity.Current.Should().BeSameAs(innerActivity);

                        // Outer span finishes while inner span is still active
                        outerScope.Span.Finish();
                        outerActivity.Duration.Should().BeGreaterThan(TimeSpan.Zero);
                        SD.Activity.Current.Should().BeSameAs(innerActivity);
                    }

                    // Inner scope closed after outer span already stopped: must restore running external ancestor (or null), never stopped outerActivity or innerActivity
                    if (hasExternalAncestor)
                    {
                        SD.Activity.Current.Should().BeSameAs(external);
                    }
                    else
                    {
                        SD.Activity.Current.Should().BeNull();
                    }

                    if (!innerFinishOnClose)
                    {
                        innerSpan.IsFinished.Should().BeFalse();
                        innerSpan.Finish();
                    }
                }

                if (hasExternalAncestor)
                {
                    SD.Activity.Current.Should().BeSameAs(external);
                }
                else
                {
                    SD.Activity.Current.Should().BeNull();
                }
            }
            finally
            {
                external?.Dispose();
                SD.Activity.Current = previousCurrent;
            }
        }

        [Fact]
        public async Task FlagOn_B364BitParent_FormatsW3CTraceParentAndMatchesSpanAndActivity()
        {
            await using var tracer = CreateActivityBackedTracer();

            var headers = new NameValueHeadersCollection(new NameValueCollection
            {
                { "b3", "0123456789abcdef-fedcba9876543210-1" },
            });

            var propagator = new SpanContextPropagator([B3SingleHeaderContextPropagator.Instance], [B3SingleHeaderContextPropagator.Instance], propagationExtractFirstValue: false);
            var extracted = propagator.Extract(headers);
            extracted.SpanContext.Should().NotBeNull();
            var b3Parent = extracted.SpanContext!;
            b3Parent.RawTraceId.Should().Be("0123456789abcdef");

            var child = tracer.StartSpan("b3.64bit.child", parent: b3Parent);
            try
            {
                child.ActivityBackingStore.Should().NotBeNull();
                var childActivity = (SD.Activity)child.ActivityBackingStore!.ActivityObject!;

                child.TraceId128.Should().Be(new TraceId(0, 0x0123456789abcdefUL));
                child.Context.ParentId.Should().Be(0xfedcba9876543210UL);

                childActivity.TraceId.ToString().Should().Be("00000000000000000123456789abcdef");
                childActivity.ParentSpanId.ToString().Should().Be("fedcba9876543210");
                childActivity.SpanId.ToString().Should().Be(child.Context.RawSpanId);
            }
            finally
            {
                child.Finish();
            }

            // Invalid parent context (zero span ID) falls back cleanly instead of creating a split-trace root Activity
            var invalidParent = new ReadOnlySpanContext(new TraceId(0, 0x1111UL), spanId: 0, serviceName: null);
            var fallbackChild = tracer.StartSpan("invalid.parent.child", parent: invalidParent);
            try
            {
                fallbackChild.ActivityBackingStore.Should().BeNull();
            }
            finally
            {
                fallbackChild.Finish();
            }
        }

        [Fact]
        public async Task FlagOn_DoesNotMutateDefaultIdFormat_AndFallsBackWhenHierarchical()
        {
            await using var tracer = CreateActivityBackedTracer();
            var previousFormat = SD.Activity.DefaultIdFormat;
            var previousCurrent = SD.Activity.Current;
            try
            {
                SD.Activity.Current = null;
                SD.Activity.DefaultIdFormat = SD.ActivityIdFormat.Hierarchical;

                var rootSpan = tracer.StartSpan("hierarchical.root");
                try
                {
                    SD.Activity.DefaultIdFormat.Should().Be(SD.ActivityIdFormat.Hierarchical);
                    rootSpan.ActivityBackingStore.Should().BeNull();
                    SD.Activity.Current.Should().BeNull();
                }
                finally
                {
                    rootSpan.Finish();
                }
            }
            finally
            {
                SD.Activity.DefaultIdFormat = previousFormat;
                SD.Activity.Current = previousCurrent;
            }
        }

        [Fact]
        public async Task FlagOn_When128BitTraceIdGenerationDisabled_RootSpanFallsBackTo64BitStandardStorage()
        {
            var collection = new NameValueCollection
            {
                { ConfigurationKeys.ExperimentalFeaturesEnabled, ActivityBackingStore.FeatureName },
                { ConfigurationKeys.FeatureFlags.TraceId128BitGenerationEnabled, "false" },
            };
            var settings = new TracerSettings(new NameValueConfigurationSource(collection));
            await using var tracer = TracerHelper.CreateWithFakeAgent(settings);

            var previousCurrent = SD.Activity.Current;
            try
            {
                SD.Activity.Current = null;

                var rootSpan = tracer.StartSpan("root.64bit");
                try
                {
                    rootSpan.ActivityBackingStore.Should().BeNull();
                    rootSpan.TraceId128.Upper.Should().Be(0UL);
                    rootSpan.TraceId.Should().NotBe(0UL);
                }
                finally
                {
                    rootSpan.Finish();
                }
            }
            finally
            {
                SD.Activity.Current = previousCurrent;
            }
        }

        [Fact]
        public async Task FlagOn_DatadogOwnedActivitiesNeverReenterBridgeListener()
        {
            await using var tracer = CreateActivityBackedTracer();
            var startedFromBridge = 0;
            var stoppedFromBridge = 0;

            using var bridgeListener = new SD.ActivityListener
            {
                ShouldListenTo = source => string.Equals(source.Name, ActivityBackingStore.SourceName, StringComparison.Ordinal)
                                        && ActivityListenerHandler.OnShouldListenTo(source.DuckCast<IActivitySource>()),
                Sample = (ref SD.ActivityCreationOptions<SD.ActivityContext> _) => SD.ActivitySamplingResult.AllData,
                ActivityStarted = _ => startedFromBridge++,
                ActivityStopped = _ => stoppedFromBridge++,
            };
            SD.ActivitySource.AddActivityListener(bridgeListener);

            using (var scope = tracer.StartActiveInternal("bridge.isolation.test"))
            {
                scope.Span.ActivityBackingStore.Should().NotBeNull();
            }

            startedFromBridge.Should().Be(0);
            stoppedFromBridge.Should().Be(0);
        }

        [Fact]
        public async Task FlagOn_EventsAreSharedLiveInBothDirections_AndDiscardNullAttributes()
        {
            await using var tracer = CreateActivityBackedTracer();
            using var scope = tracer.StartActiveInternal("events.bidirectional");
            var span = scope.Span;
            span.ActivityBackingStore.Should().NotBeNull();
            span.SpanEvents.Should().BeNull();

            var activity = SD.Activity.Current;
            activity.Should().NotBeNull();

            var timestamp = new DateTimeOffset(2024, 1, 1, 0, 0, 0, TimeSpan.Zero);
            var attributes = new List<KeyValuePair<string, object>>
            {
                new("key", "value"),
                new("count", 42),
                new("empty", null!),
                new(null!, "ignored_null_key"),
            };

            span.AddEvent(new SpanEvent("datadog", timestamp, attributes));

            var activityEvent = activity!.Events.Should().ContainSingle().Which;
            activityEvent.Name.Should().Be("datadog");
            activityEvent.Timestamp.Should().Be(timestamp);
            activityEvent.Tags.Should().Equal(
                new KeyValuePair<string, object?>("key", "value"),
                new KeyValuePair<string, object?>("count", 42));

            // Capture the IReadOnlyCollection<SpanEvent> reference and verify subsequent Activity.AddEvent
            // calls are immediately visible through the same cached view without duplicating storage.
            var events = span.SpanEvents;
            events.Should().BeOfType<ActivityEventCollection>();
            events.Should().BeSameAs(span.SpanEvents);
            events.Should().ContainSingle();

            int[] values = [1, 2];
            var activityTags = new SD.ActivityTagsCollection
            {
                { "values", values },
                { "null_from_activity", null },
            };
            activity.AddEvent(new SD.ActivityEvent("activity", timestamp.AddSeconds(1), activityTags));

            events.Should().HaveCount(2);
            events!.Select(e => e.Name).Should().Equal("datadog", "activity");

            var secondEvent = events.Last();
            secondEvent.Timestamp.Should().Be(timestamp.AddSeconds(1));
            secondEvent.Attributes.Should().ContainSingle()
                .Which.Should().Be(new KeyValuePair<string, object>("values", values));
            secondEvent.Attributes![0].Value.Should().BeSameAs(values);

            // Reference-typed array attributes stay live without copying.
            values[0] = 3;
            ((int[])events.Last().Attributes![0].Value).Should().Equal(3, 2);

            // Empty/null attributes on Datadog AddEvent succeed cleanly.
            span.AddEvent(new SpanEvent("no_attrs", timestamp.AddSeconds(2), attributes: []));
            events.Should().HaveCount(3);
            events.Last().Attributes.Should().BeNull();
        }

        [Fact]
        public async Task FlagOn_EventsFromStartedAndStoppedCallbacksAreVisibleOnSpanEvents()
        {
            await using var tracer = CreateActivityBackedTracer();
            var timestamp = new DateTimeOffset(2024, 1, 1, 0, 0, 0, TimeSpan.Zero);
            SD.Activity? observedActivity = null;

            using var listener = new SD.ActivityListener
            {
                ShouldListenTo = source => string.Equals(source.Name, ActivityBackingStore.SourceName, StringComparison.Ordinal),
                Sample = (ref SD.ActivityCreationOptions<SD.ActivityContext> _) => SD.ActivitySamplingResult.AllData,
                ActivityStarted = activity =>
                {
                    if (string.Equals(activity.OperationName, "events.callbacks", StringComparison.Ordinal))
                    {
                        observedActivity = activity;
                        activity.AddEvent(new SD.ActivityEvent("from_started", timestamp));
                    }
                },
                ActivityStopped = activity =>
                {
                    if (ReferenceEquals(activity, observedActivity))
                    {
                        activity.AddEvent(new SD.ActivityEvent("from_stopped", timestamp.AddSeconds(2)));
                    }
                },
            };
            SD.ActivitySource.AddActivityListener(listener);

            var span = tracer.StartSpan("events.callbacks");
            var events = span.SpanEvents;
            events.Should().NotBeNull();
            events.Should().ContainSingle().Which.Name.Should().Be("from_started");

            span.AddEvent(new SpanEvent("from_span", timestamp.AddSeconds(1)));
            events.Should().HaveCount(2);

            span.Finish();

            events.Should().HaveCount(3);
            events!.Select(e => e.Name).Should().Equal("from_started", "from_span", "from_stopped");
            span.SpanEvents.Should().BeSameAs(events);
        }

        [Fact]
        public async Task FlagOn_AddEventAfterFinish_IsIgnoredWithoutMutatingActivity()
        {
            await using var tracer = CreateActivityBackedTracer();
            var span = tracer.StartSpan("events.finished");
            var activity = (SD.Activity)span.ActivityBackingStore!.ActivityObject!;

            var initialTimestamp = new DateTimeOffset(2024, 1, 1, 0, 0, 0, TimeSpan.Zero);
            span.AddEvent(new SpanEvent("before_finish", initialTimestamp));
            span.Finish();

            span.AddEvent(new SpanEvent("after_finish", initialTimestamp.AddSeconds(1)));

            activity.Events.Should().ContainSingle().Which.Name.Should().Be("before_finish");
            span.SpanEvents.Should().ContainSingle().Which.Name.Should().Be("before_finish");
        }

        [Fact]
        public async Task FlagOn_AddEventAfterFinishWithNoPriorEvents_LeavesSpanEventsNull()
        {
            await using var tracer = CreateActivityBackedTracer();
            var span = tracer.StartSpan("events.finished.empty");
            var activity = (SD.Activity)span.ActivityBackingStore!.ActivityObject!;
            span.Finish();

            span.AddEvent(new SpanEvent("after_finish", new DateTimeOffset(2024, 1, 1, 0, 0, 0, TimeSpan.Zero)));

            activity.Events.Should().BeEmpty();
            span.SpanEvents.Should().BeNull();
        }

        [Fact]
        public async Task FlagOn_SetExceptionWithOtelSemantics_WritesEventToUnderlyingActivity()
        {
            var collection = new NameValueCollection
            {
                { ConfigurationKeys.ExperimentalFeaturesEnabled, ActivityBackingStore.FeatureName },
                { ConfigurationKeys.OpenTelemetry.OtelSemanticsEnabled, "true" },
            };
            var settings = new TracerSettings(new NameValueConfigurationSource(collection));
            await using var tracer = TracerHelper.CreateWithFakeAgent(settings);
            var span = tracer.StartSpan("events.exception");

            var activity = (SD.Activity)span.ActivityBackingStore!.ActivityObject!;
            var exception = new InvalidOperationException("boom");
            span.SetException(exception);

            var activityEvent = activity.Events.Should().ContainSingle().Which;
            activityEvent.Name.Should().Be("exception");
            activityEvent.Tags.Should().Contain(new KeyValuePair<string, object?>("exception.message", "boom"));
            activityEvent.Tags.Should().Contain(new KeyValuePair<string, object?>("exception.type", typeof(InvalidOperationException).ToString()));

            var spanEvent = span.SpanEvents.Should().ContainSingle().Subject;
            spanEvent.Name.Should().Be("exception");
            spanEvent.Attributes.Should().Contain(a => a.Key == "exception.message" && (string)a.Value == "boom");

            span.Finish();
        }

        private static SD.ActivityListener CreateDatadogSourceObserver(HashSet<SD.Activity> stoppedActivities)
        {
            var listener = new SD.ActivityListener
            {
                ShouldListenTo = source => string.Equals(source.Name, ActivityBackingStore.SourceName, StringComparison.Ordinal),
                Sample = (ref SD.ActivityCreationOptions<SD.ActivityContext> _) => SD.ActivitySamplingResult.AllData,
                ActivityStopped = activity => stoppedActivities.Add(activity),
            };
            SD.ActivitySource.AddActivityListener(listener);
            return listener;
        }
#endif

        private static ScopedTracer CreateActivityBackedTracer()
        {
            var collection = new NameValueCollection
            {
                { ConfigurationKeys.ExperimentalFeaturesEnabled, ActivityBackingStore.FeatureName },
            };
            var settings = new TracerSettings(new NameValueConfigurationSource(collection));
            return TracerHelper.CreateWithFakeAgent(settings);
        }
    }
}
