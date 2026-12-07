// <copyright file="ActivityBackedBridgeTests.cs" company="Datadog">
// Unless explicitly stated otherwise all files in this repository are licensed under the Apache 2 License.
// This product includes software developed at Datadog (https://www.datadoghq.com/). Copyright 2017 Datadog, Inc.
// </copyright>

#nullable enable

using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Collections.Specialized;
using System.Linq;
using System.Runtime.CompilerServices;
using System.Threading;
using System.Threading.Tasks;
using Datadog.Trace.Activity;
using Datadog.Trace.Activity.DuckTypes;
using Datadog.Trace.Activity.Handlers;
using Datadog.Trace.Agent;
using Datadog.Trace.Agent.MessagePack;
using Datadog.Trace.ClrProfiler.AutoInstrumentation.OpenTelemetry;
using Datadog.Trace.Configuration;
using Datadog.Trace.DuckTyping;
using Datadog.Trace.OpenTelemetry.Traces;
using Datadog.Trace.Tagging;
using Datadog.Trace.TestHelpers;
using Datadog.Trace.TestHelpers.TestTracer;
using Datadog.Trace.Util;
using Datadog.Trace.Vendors.MessagePack;
using FluentAssertions;
using Moq;
using OpenTelemetry.Proto.Collector.Trace.V1;
using Xunit;
using OtlpSpan = OpenTelemetry.Proto.Trace.V1.Span;
using SD = System.Diagnostics;

namespace Datadog.Trace.Tests.Activity
{
    [Collection(nameof(ActivityTestsCollection))]
    [TracerRestorer]
    public class ActivityBackedBridgeTests
    {
        [Fact]
        public async Task FlagOff_BridgeUsesCopyPathAndDoesNotAdopt()
        {
            await using var tracer = TracerHelper.CreateWithFakeAgent(new TracerSettings());
            TracerRestorerAttribute.SetTracer(tracer);

            var handler = new DefaultActivityHandler();
            var activity = new SD.Activity("flag.off.op");
            activity.SetIdFormat(SD.ActivityIdFormat.W3C);
            activity.Start();
            try
            {
                var duckActivity = activity.DuckCast<IActivity>();
                handler.ActivityStarted("App.Source", duckActivity);

                var span = (Span)tracer.ActiveScope!.Span;
                span.ActivityBackingStore.Should().BeNull();
                span.TagStorage.Should().BeSameAs(span.Tags);

                activity.AddTag("custom.tag", "copied-on-stop");
                span.GetTag("custom.tag").Should().BeNull();

                activity.Stop();
                handler.ActivityStopped("App.Source", duckActivity);

                span.GetTag("custom.tag").Should().Be("copied-on-stop");
                tracer.ActiveScope.Should().BeNull();
            }
            finally
            {
                if (activity.Duration == TimeSpan.Zero)
                {
                    activity.Stop();
                }
            }
        }

        [Fact]
        public async Task FlagOn_HierarchicalActivityFallsBackWithoutSynthesizingDatadogActivity()
        {
            await using var tracer = CreateActivityBackedTracer();
            TracerRestorerAttribute.SetTracer(tracer);

#if NET6_0_OR_GREATER
            var synthesizedActivities = new List<SD.Activity>();
            using var datadogListener = CreateDatadogSourceListener(synthesizedActivities);
#endif

            var handler = new DefaultActivityHandler();
            var activity = new SD.Activity("hierarchical.op");
            activity.SetIdFormat(SD.ActivityIdFormat.Hierarchical);
            activity.Start();
            try
            {
                var duckActivity = activity.DuckCast<IActivity>();
                handler.ActivityStarted("App.Source", duckActivity);

                var span = (Span)tracer.ActiveScope!.Span;
                span.ActivityBackingStore.Should().BeNull();
                span.Tags.Should().BeOfType<OpenTelemetryTags>();
                span.TagStorage.Should().BeSameAs(span.Tags);

#if NET6_0_OR_GREATER
                synthesizedActivities.Should().BeEmpty();
#endif

                activity.AddTag("custom.key", "custom.value");
                activity.Stop();
                handler.ActivityStopped("App.Source", duckActivity);

                span.GetTag("custom.key").Should().Be("custom.value");
            }
            finally
            {
                if (activity.Duration == TimeSpan.Zero)
                {
                    activity.Stop();
                }
            }
        }

        [Fact]
        public async Task NonActivityBackedSpan_SetResourceAttributeDelegatesToSetTag()
        {
            await using var tracer = TracerHelper.CreateWithFakeAgent(new TracerSettings());
            var span = tracer.StartSpan("standard.op");
            try
            {
                span.ActivityBackingStore.Should().BeNull();
                ResourceAttributeProcessorHelper.SetResourceAttribute(span, "service.namespace", "checkout");

                span.GetTag("service.namespace").Should().Be("checkout");
            }
            finally
            {
                span.Finish();
            }
        }

#if !NET6_0_OR_GREATER
        [Fact]
        public async Task FlagOn_WithoutDiagnosticSource6_StartSpanFromActivityFallsBackCleanly()
        {
            await using var tracer = CreateActivityBackedTracer();
            TracerRestorerAttribute.SetTracer(tracer);

            var handler = new DefaultActivityHandler();
            var activity = new SD.Activity("legacy.w3c.op");
            activity.SetIdFormat(SD.ActivityIdFormat.W3C);
            activity.Start();
            try
            {
                var duckActivity = activity.DuckCast<IActivity>();
                handler.ActivityStarted("App.Source", duckActivity);

                var span = (Span)tracer.ActiveScope!.Span;
                span.ActivityBackingStore.Should().BeNull();
                span.Tags.Should().BeOfType<OpenTelemetryTags>();
                span.TagStorage.Should().BeSameAs(span.Tags);

                activity.Stop();
                handler.ActivityStopped("App.Source", duckActivity);
            }
            finally
            {
                if (activity.Duration == TimeSpan.Zero)
                {
                    activity.Stop();
                }
            }
        }
#endif

#if NET6_0_OR_GREATER
        [Fact]
        public async Task FlagOn_AdoptsActivitySourceAndDirectW3CActivitiesAndPreservesTypedTags()
        {
            await using var tracer = CreateActivityBackedTracer();
            TracerRestorerAttribute.SetTracer(tracer);

            var sourceName = $"Test.Adopted.{Guid.NewGuid():N}";
            using var source = new SD.ActivitySource(sourceName, "1.2.3");
            using var sourceListener = CreateSourceListener(sourceName);

            var defaultHandler = new DefaultActivityHandler();
            using (var sourcedActivity = source.StartActivity("sourced.op", SD.ActivityKind.Client)!)
            {
                sourcedActivity.Should().NotBeNull();
                var duckActivity = sourcedActivity.DuckCast<IActivity6>();
                defaultHandler.ActivityStarted(sourceName, duckActivity);

                var span = (Span)tracer.ActiveScope!.Span;
                span.ActivityBackingStore.Should().NotBeNull();
                span.ActivityBackingStore!.OwnsActivity.Should().BeFalse();
                span.ActivityBackingStore.ActivityObject.Should().BeSameAs(sourcedActivity);
                span.Tags.Should().BeSameAs(span.ActivityBackingStore);
                span.TagStorage.Should().BeSameAs(span.ActivityBackingStore);
                span.Context.RawTraceId.Should().Be(sourcedActivity.TraceId.ToString());
                span.Context.RawSpanId.Should().Be(sourcedActivity.SpanId.ToString());

                sourcedActivity.Stop();
                defaultHandler.ActivityStopped(sourceName, duckActivity);
            }

            var directActivity = new SD.Activity("direct.w3c.op");
            directActivity.SetIdFormat(SD.ActivityIdFormat.W3C);
            directActivity.Start();
            try
            {
                var duckDirect = directActivity.DuckCast<IActivity6>();
                defaultHandler.ActivityStarted(string.Empty, duckDirect);

                var span = (Span)tracer.ActiveScope!.Span;
                span.ActivityBackingStore.Should().NotBeNull();
                span.ActivityBackingStore!.OwnsActivity.Should().BeFalse();
                span.ActivityBackingStore.ActivityObject.Should().BeSameAs(directActivity);

                directActivity.Stop();
                defaultHandler.ActivityStopped(string.Empty, duckDirect);
            }
            finally
            {
                if (!ActivityBackedFactory.IsActivityStopped(directActivity))
                {
                    directActivity.Stop();
                }
            }

            var asbHandler = new AzureServiceBusActivityHandler();
            var asbActivity = new SD.Activity("Azure.Messaging.ServiceBus");
            asbActivity.SetIdFormat(SD.ActivityIdFormat.W3C);
            asbActivity.Start();
            try
            {
                var duckAsb = asbActivity.DuckCast<IActivity>();
                asbHandler.ActivityStarted("Azure.Messaging.ServiceBus", duckAsb);

                var span = (Span)tracer.ActiveScope!.Span;
                span.ActivityBackingStore.Should().NotBeNull();
                span.ActivityBackingStore!.OwnsActivity.Should().BeFalse();
                span.Tags.Should().BeAssignableTo<AzureServiceBusTags>();
                span.ActivityBackingStore.IntegrationTags.Should().BeSameAs(span.Tags);
                span.TagStorage.Should().BeSameAs(span.ActivityBackingStore);

                asbActivity.Stop();
                asbHandler.ActivityStopped("Azure.Messaging.ServiceBus", duckAsb);
            }
            finally
            {
                if (!ActivityBackedFactory.IsActivityStopped(asbActivity))
                {
                    asbActivity.Stop();
                }
            }
        }

        [Fact]
        public async Task TryAdopt_RejectsIneligibleActivities()
        {
            await using var tracer = CreateActivityBackedTracer();

            var validContext = tracer.CreateSpanContext();

            // Null activity / null Instance / non-Activity object
            ActivityBackingStore.TryAdopt(null, validContext).Should().BeNull();
            var nullInstance = new Mock<IActivity>();
            nullInstance.SetupGet(a => a.Instance).Returns((object?)null);
            ActivityBackingStore.TryAdopt(nullInstance.Object, validContext).Should().BeNull();

            var fakeInstance = new Mock<IActivity6>();
            fakeInstance.SetupGet(a => a.Instance).Returns(new object());
            ActivityBackingStore.TryAdopt(fakeInstance.Object, validContext).Should().BeNull();

            // Hierarchical Activity
            var hierarchical = new SD.Activity("hier");
            hierarchical.SetIdFormat(SD.ActivityIdFormat.Hierarchical);
            hierarchical.Start();
            try
            {
                ActivityBackingStore.TryAdopt(hierarchical.DuckCast<IActivity>(), validContext).Should().BeNull();
            }
            finally
            {
                hierarchical.Stop();
            }

            // Unstarted W3C Activity (zero IDs)
            var unstarted = new SD.Activity("unstarted");
            unstarted.SetIdFormat(SD.ActivityIdFormat.W3C);
            ActivityBackingStore.TryAdopt(unstarted.DuckCast<IActivity>(), validContext).Should().BeNull();

            // Mismatched trace/span IDs
            var w3c = new SD.Activity("w3c.mismatch");
            w3c.SetIdFormat(SD.ActivityIdFormat.W3C);
            w3c.Start();
            try
            {
                ActivityBackingStore.TryAdopt(w3c.DuckCast<IActivity>(), validContext).Should().BeNull();
                ActivityBackingStore.TryAdopt(w3c.DuckCast<IActivity>(), context: null).Should().BeNull();
            }
            finally
            {
                w3c.Stop();
            }

            // Datadog-owned ActivitySource must not be re-adopted
            var ownedSpan = tracer.StartSpan("dd.owned");
            try
            {
                var ownedActivity = (SD.Activity)ownedSpan.ActivityBackingStore!.ActivityObject!;
                ActivityBackingStore.TryAdopt(ownedActivity.DuckCast<IActivity>(), ownedSpan.Context).Should().BeNull();
            }
            finally
            {
                ownedSpan.Finish();
            }
        }

        [Fact]
        public async Task AdoptedActivity_ApplicationRetainsOwnershipOfLifecycleAndCurrent()
        {
            await using var tracer = CreateActivityBackedTracer();
            TracerRestorerAttribute.SetTracer(tracer);

            var initialCurrent = SD.Activity.Current;
            var appActivity = new SD.Activity("app.owned.op");
            appActivity.SetIdFormat(SD.ActivityIdFormat.W3C);
            appActivity.DisplayName = "Original Display Name";
            var explicitStart = new DateTime(2025, 3, 4, 5, 6, 7, DateTimeKind.Utc);
            appActivity.SetStartTime(explicitStart);
            appActivity.Start();
            try
            {
                var duck = appActivity.DuckCast<IActivity6>();
                var handler = new DefaultActivityHandler();
                handler.ActivityStarted("App.Source", duck);

                var scope = (Scope)tracer.ActiveScope!;
                var span = scope.Span;
                span.ActivityBackingStore.Should().NotBeNull();
                span.ActivityBackingStore!.OwnsActivity.Should().BeFalse();

                // Activating the bridge scope leaves Activity.Current owned by the application.
                SD.Activity.Current.Should().BeSameAs(appActivity);
                appActivity.StartTimeUtc.Should().Be(explicitStart);
                appActivity.DisplayName.Should().Be("Original Display Name");

                // Setting ResourceName/Duration/StartTime on an adopted span must not mutate the Activity.
                span.ResourceName = "Datadog Override";
                span.SetDuration(TimeSpan.FromSeconds(3));
                span.SetStartTime(explicitStart.AddMinutes(1));
                appActivity.DisplayName.Should().Be("Original Display Name");
                appActivity.Duration.Should().Be(TimeSpan.Zero);
                appActivity.StartTimeUtc.Should().Be(explicitStart);
                ActivityBackedFactory.IsActivityStopped(appActivity).Should().BeFalse();

                // Finishing the span and closing the bridge scope must not stop the Activity or alter Activity.Current.
                span.Finish(TimeSpan.FromMilliseconds(25));
                scope.Close();

                ActivityBackedFactory.IsActivityStopped(appActivity).Should().BeFalse();
                appActivity.Duration.Should().Be(TimeSpan.Zero);
                SD.Activity.Current.Should().BeSameAs(appActivity);
            }
            finally
            {
                appActivity.Stop();
                SD.Activity.Current.Should().BeSameAs(initialCurrent);
            }
        }

        [Fact]
        public async Task NestedOwnedAdoptedOwnedScopes_OutOfOrderStopRestoresOuterOwnedActivity()
        {
            await using var tracer = CreateActivityBackedTracer();
            TracerRestorerAttribute.SetTracer(tracer);

            var initialCurrent = SD.Activity.Current;
            var handler = new DefaultActivityHandler();

            using (var outerScope = tracer.StartActiveInternal("outer.dd"))
            {
                var outerActivity = (SD.Activity)outerScope.Span.ActivityBackingStore!.ActivityObject!;
                SD.Activity.Current.Should().BeSameAs(outerActivity);

                var middleActivity = new SD.Activity("middle.app");
                middleActivity.SetIdFormat(SD.ActivityIdFormat.W3C);
                middleActivity.Start();
                var middleDuck = middleActivity.DuckCast<IActivity6>();
                handler.ActivityStarted("App.Source", middleDuck);

                SD.Activity.Current.Should().BeSameAs(middleActivity);
                middleActivity.Parent.Should().BeSameAs(outerActivity);

                var innerScope = tracer.StartActiveInternal("inner.dd");
                var innerActivity = (SD.Activity)innerScope.Span.ActivityBackingStore!.ActivityObject!;
                SD.Activity.Current.Should().BeSameAs(innerActivity);

                // Stop the adopted middle Activity on a separate execution context so middleActivity.IsStopped
                // becomes true while the caller's Activity.Current remains innerActivity (out-of-order async stop).
                await Task.Run(() =>
                {
                    middleActivity.Stop();
                    handler.ActivityStopped("App.Source", middleDuck);
                });

                // Inner Datadog-owned Activity should still be Current until innerScope closes.
                SD.Activity.Current.Should().BeSameAs(innerActivity);

                // Closing innerScope should walk past the stopped adopted middle Activity via its Parent
                // chain (skipping the adopted Scope whose OwnsActivity is false) and restore outerActivity.
                innerScope.Dispose();
                SD.Activity.Current.Should().BeSameAs(outerActivity);
            }

            SD.Activity.Current.Should().BeSameAs(initialCurrent);
        }

        [Fact]
        public async Task AdoptedActivity_LiveTagsEventsAndAllNumericTypesExposeAsMetricsWithPrecedence()
        {
            await using var tracer = CreateActivityBackedTracer();
            TracerRestorerAttribute.SetTracer(tracer);

            var handler = new DefaultActivityHandler();
            var activity = new SD.Activity("live.data.op");
            activity.SetIdFormat(SD.ActivityIdFormat.W3C);
            activity.Start();
            try
            {
                var duck = activity.DuckCast<IActivity6>();
                handler.ActivityStarted("App.Source", duck);
                var span = (Span)tracer.ActiveScope!.Span;

                // Earlier Datadog metrics with the same key should be overridden by live Activity numeric tags.
                span.SetMetric("metric.int", 999.0);
                span.SetMetric("metric.dd_only", 42.5);

                activity.SetTag("tag.string", "hello");
                activity.SetTag("tag.bool", true);
                activity.SetTag("metric.byte", (byte)1);
                activity.SetTag("metric.sbyte", (sbyte)-2);
                activity.SetTag("metric.short", (short)3);
                activity.SetTag("metric.ushort", (ushort)4);
                activity.SetTag("metric.int", 5);
                activity.SetTag("metric.uint", 6u);
                activity.SetTag("metric.long", 7L);
                activity.SetTag("metric.ulong", 8UL);
                activity.SetTag("metric.float", 9.5f);
                activity.SetTag("metric.double", 10.25d);

                var eventTime = new DateTimeOffset(2025, 4, 5, 6, 7, 8, TimeSpan.Zero);
                activity.AddEvent(new SD.ActivityEvent(
                    "order.validated",
                    eventTime,
                    new SD.ActivityTagsCollection { { "order.id", "ord-123" } }));

                // Live reads before Stop
                span.GetTag("tag.string").Should().Be("hello");
                span.GetTag("tag.bool").Should().Be("true");
                span.GetTag("metric.int").Should().BeNull();
                span.GetTag("metric.double").Should().BeNull();

                span.GetMetric("metric.byte").Should().Be(1d);
                span.GetMetric("metric.sbyte").Should().Be(-2d);
                span.GetMetric("metric.short").Should().Be(3d);
                span.GetMetric("metric.ushort").Should().Be(4d);
                span.GetMetric("metric.int").Should().Be(5d);
                span.GetMetric("metric.uint").Should().Be(6d);
                span.GetMetric("metric.long").Should().Be(7d);
                span.GetMetric("metric.ulong").Should().Be(8d);
                span.GetMetric("metric.float").Should().Be(9.5d);
                span.GetMetric("metric.double").Should().Be(10.25d);
                span.GetMetric("metric.dd_only").Should().Be(42.5d);

                span.SpanEvents.Should().ContainSingle().Which.Name.Should().Be("order.validated");

                var spanString = span.ToString();
                spanString.Should().Contain("metric.int (metric):5");
                spanString.Should().Contain("metric.dd_only (metric):42.5");

                activity.Stop();
                handler.ActivityStopped("App.Source", duck);

                // Stop must not duplicate events onto the application's Activity.
                activity.Events.Should().ContainSingle();
                span.SpanEvents.Should().ContainSingle().Which.Name.Should().Be("order.validated");

                var exported = SerializeSingleSpan(span);
                exported.Tags.Should().ContainKey("tag.string").WhoseValue.Should().Be("hello");
                exported.Tags.Should().ContainKey("tag.bool").WhoseValue.Should().Be("true");
                exported.Tags.Should().NotContainKey("metric.int");
                exported.Tags.Should().NotContainKey("metric.double");

                exported.Metrics["metric.byte"].Should().Be(1d);
                exported.Metrics["metric.sbyte"].Should().Be(-2d);
                exported.Metrics["metric.short"].Should().Be(3d);
                exported.Metrics["metric.ushort"].Should().Be(4d);
                exported.Metrics["metric.int"].Should().Be(5d);
                exported.Metrics["metric.uint"].Should().Be(6d);
                exported.Metrics["metric.long"].Should().Be(7d);
                exported.Metrics["metric.ulong"].Should().Be(8d);
                exported.Metrics["metric.float"].Should().Be(9.5d);
                exported.Metrics["metric.double"].Should().Be(10.25d);
                exported.Metrics["metric.dd_only"].Should().Be(42.5d);
            }
            finally
            {
                if (!ActivityBackedFactory.IsActivityStopped(activity))
                {
                    activity.Stop();
                }
            }
        }

        [Fact]
        public async Task AdoptedActivity_RetainedStoppedActivityReflectsMutationsAppliedBeforeSerialization()
        {
            await using var tracer = CreateActivityBackedTracer();
            TracerRestorerAttribute.SetTracer(tracer);

            var sourceName = $"Test.PostStop.{Guid.NewGuid():N}";
            using var source = new SD.ActivitySource(sourceName, "2.0.0");
            Span? capturedSpan = null;

            // Listener 1 simulates the Datadog Activity bridge stopping the span first.
            using var bridgeListener = new SD.ActivityListener
            {
                ShouldListenTo = s => string.Equals(s.Name, sourceName, StringComparison.Ordinal),
                Sample = (ref SD.ActivityCreationOptions<SD.ActivityContext> _) => SD.ActivitySamplingResult.AllDataAndRecorded,
                ActivityStarted = a =>
                {
                    var handler = new DefaultActivityHandler();
                    handler.ActivityStarted(sourceName, a.DuckCast<IActivity6>());
                    capturedSpan = (Span)tracer.ActiveScope!.Span;
                },
                ActivityStopped = a =>
                {
                    var handler = new DefaultActivityHandler();
                    handler.ActivityStopped(sourceName, a.DuckCast<IActivity6>());
                },
            };
            SD.ActivitySource.AddActivityListener(bridgeListener);

            // Listener 2 runs synchronously after the bridge's Stop callback, before this test serializes
            // the finished span. RetainStoppedActivity keeps the stopped Activity alive for serialization
            // so mutations already applied before serialization runs remain visible (best-effort relative
            // to asynchronous AgentWriter export, which does not synchronize with later Stop callbacks).
            var postStopEventTime = new DateTimeOffset(2025, 6, 7, 8, 9, 10, TimeSpan.Zero);
            var postStopDuration = TimeSpan.FromMilliseconds(345);
            using var laterListener = new SD.ActivityListener
            {
                ShouldListenTo = s => string.Equals(s.Name, sourceName, StringComparison.Ordinal),
                Sample = (ref SD.ActivityCreationOptions<SD.ActivityContext> _) => SD.ActivitySamplingResult.AllDataAndRecorded,
                ActivityStopped = a =>
                {
                    a.SetTag("post.stop.tag", "late-value");
                    a.SetTag("post.stop.count", 17);
                    a.AddEvent(new SD.ActivityEvent("post.stop.event", postStopEventTime));
                    a.DisplayName = "Post Stop Display Name";
                    a.SetEndTime(a.StartTimeUtc + postStopDuration);
                },
            };
            SD.ActivitySource.AddActivityListener(laterListener);

            var activityWeakRef = StartAndStopActivityInIsolatedFrame(source);

            // Force GC to prove RetainStoppedActivity (not a stack local in this test frame)
            // keeps the stopped Activity alive for serialization.
            GC.Collect();
            GC.WaitForPendingFinalizers();
            GC.Collect();

            activityWeakRef.TryGetTarget(out _).Should().BeTrue();
            capturedSpan.Should().NotBeNull();
            capturedSpan!.IsFinished.Should().BeTrue();
            capturedSpan.ResourceName.Should().Be("Post Stop Display Name");
            capturedSpan.Duration.Should().Be(postStopDuration);
            capturedSpan.GetTag("pre.stop.tag").Should().Be("early-value");
            capturedSpan.GetTag("post.stop.tag").Should().Be("late-value");
            capturedSpan.GetMetric("post.stop.count").Should().Be(17d);
            capturedSpan.SpanEvents.Should().ContainSingle().Which.Name.Should().Be("post.stop.event");

            // MessagePack serialization sees mutations applied before serialization runs.
            var exported = SerializeSingleSpan(capturedSpan);
            exported.Resource.Should().Be("Post Stop Display Name");
            exported.Duration.Should().Be(postStopDuration.Ticks * 100);
            exported.Tags["post.stop.tag"].Should().Be("late-value");
            exported.Metrics["post.stop.count"].Should().Be(17d);

            // OTLP serialization sees mutations applied before serialization runs.
            var otlpSpan = SerializeSingleSpanToOtlp(capturedSpan);
            otlpSpan.Name.Should().Be("Post Stop Display Name");
            otlpSpan.Attributes.Should().Contain(a => a.Key == "post.stop.tag" && a.Value.StringValue == "late-value");
            otlpSpan.Events.Should().ContainSingle().Which.Name.Should().Be("post.stop.event");
        }

        [Fact]
        public async Task RetainStoppedActivity_IgnoresNullOwnedAndMismatchedActivity()
        {
            await using var tracer = CreateActivityBackedTracer();

            // Owned backing store ignores RetainStoppedActivity
            var ownedSpan = tracer.StartSpan("owned.op");
            var other = new SD.Activity("other.op");
            other.SetIdFormat(SD.ActivityIdFormat.W3C);
            other.Start();
            try
            {
                var ownedStore = ownedSpan.ActivityBackingStore!;
                var originalObject = ownedStore.ActivityObject;
                ownedStore.RetainStoppedActivity(other.DuckCast<IActivity6>());
                ownedStore.RetainStoppedActivity(null);
                ownedStore.ActivityObject.Should().BeSameAs(originalObject);

                // Adopted backing store ignores mismatched Activity
                var adoptedActivity = new SD.Activity("adopted.op");
                adoptedActivity.SetIdFormat(SD.ActivityIdFormat.W3C);
                adoptedActivity.Start();
                try
                {
                    HexString.TryParseTraceId(adoptedActivity.TraceId.ToString(), out var adoptedTraceId).Should().BeTrue();
                    HexString.TryParseUInt64(adoptedActivity.SpanId.ToString(), out var adoptedSpanId).Should().BeTrue();
                    var adoptedSpan = tracer.StartSpanFromActivity(
                        adoptedActivity.DuckCast<IActivity6>(),
                        parent: null,
                        traceId: adoptedTraceId,
                        spanId: adoptedSpanId,
                        rawTraceId: adoptedActivity.TraceId.ToString(),
                        rawSpanId: adoptedActivity.SpanId.ToString(),
                        tags: null);

                    adoptedSpan.ActivityBackingStore!.RetainStoppedActivity(other.DuckCast<IActivity6>());
                    adoptedSpan.ActivityBackingStore.RetainStoppedActivity(null);
                    adoptedSpan.ActivityBackingStore.ActivityObject.Should().BeSameAs(adoptedActivity);
                    adoptedSpan.Finish();
                }
                finally
                {
                    adoptedActivity.Stop();
                }
            }
            finally
            {
                other.Stop();
                ownedSpan.Finish();
            }
        }

        [Fact]
        public async Task AbandonedAdoptedActivity_IsCollectedByGcAndReconciledWithFallbackMetadata()
        {
            await using var tracer = CreateActivityBackedTracer();
            TracerRestorerAttribute.SetTracer(tracer);

            var mappings = new ConcurrentDictionary<ActivityKey, ActivityMapping>();
            var expectedStart = new DateTime(2025, 2, 3, 4, 5, 6, DateTimeKind.Utc);

            // Start and abandon the Activity in a no-inline helper so JIT Debug locals do not pin it.
            // Run GC before calling TryGetTarget(out _) so a compiler-generated discard local cannot pin it.
            var (span, eventsView, activityWeakRef) = CreateAbandonedAdoptedMapping(tracer, mappings, expectedStart);

            for (var i = 0; i < 3; i++)
            {
                GC.Collect(GC.MaxGeneration, GCCollectionMode.Forced, blocking: true, compacting: true);
                GC.WaitForPendingFinalizers();
                GC.Collect(GC.MaxGeneration, GCCollectionMode.Forced, blocking: true, compacting: true);
            }

            activityWeakRef.TryGetTarget(out _).Should().BeFalse("neither ActivityMapping, Span, ActivityBackingStore, nor ActivityEventCollection may strongly reference a running adopted Activity");
            span.ActivityBackingStore!.ActivityObject.Should().BeNull();
            eventsView.Count.Should().Be(0);
            eventsView.Should().BeEmpty();

            var result = ActivityHandlerCommon.ReconcileSweepCore(mappings, missedStopCutoff: DateTime.MaxValue);

            result.GcCollected.Should().Be(1);
            result.MissedStop.Should().Be(0);
            mappings.Should().BeEmpty();

            span.IsFinished.Should().BeTrue();
            span.ResourceName.Should().Be("Abandoned Display Name");
            span.StartTime.UtcDateTime.Should().Be(expectedStart);
            span.GetTag("closed_reason").Should().Be("garbage_collected");
            span.GetTag(Tags.SpanKind).Should().Be(SpanKinds.Internal);
            span.GetTag("otel.status_code").Should().Be("STATUS_CODE_UNSET");
            span.GetTag("service.namespace").Should().Be("payments");
            span.Type.Should().Be(SpanTypes.Custom);

            // Serialization after GC must succeed with fallback values intact.
            var exported = SerializeSingleSpan(span);
            exported.Resource.Should().Be("Abandoned Display Name");
            exported.Tags["closed_reason"].Should().Be("garbage_collected");
            exported.Tags["service.namespace"].Should().Be("payments");
        }

        [Theory]
        [InlineData(false)]
        [InlineData(true)]
        public async Task AdoptedActivity_ReservedMetadataConversionRespectsOtelSemanticsFlag(bool otelSemanticsEnabled)
        {
            await using var tracer = CreateActivityBackedTracer(otelSemanticsEnabled: otelSemanticsEnabled);
            TracerRestorerAttribute.SetTracer(tracer);

            var handler = new DefaultActivityHandler();
            var activity = new SD.Activity("initial.op");
            activity.SetIdFormat(SD.ActivityIdFormat.W3C);
            activity.DisplayName = "Original Display";
            activity.Start();
            try
            {
                var duck = activity.DuckCast<IActivity6>();
                handler.ActivityStarted("App.Source", duck);
                var span = (Span)tracer.ActiveScope!.Span;

                activity.SetTag("operation.name", "Custom.Op");
                activity.SetTag("service.name", "custom-svc");
                activity.SetTag("resource.name", "custom-resource");
                activity.SetTag("span.type", "cache");
                activity.SetTag("analytics.event", true);
                if (!otelSemanticsEnabled)
                {
                    ResourceAttributeProcessorHelper.SetResourceAttribute(span, "service.name", "resource-svc");
                }

                activity.Stop();
                handler.ActivityStopped("App.Source", duck);

                // Application Activity DisplayName must never be mutated in either mode.
                activity.DisplayName.Should().Be("Original Display");

                if (otelSemanticsEnabled)
                {
                    span.OperationName.Should().Be("internal");
                    span.ServiceName.Should().NotBe("custom-svc");
                    span.ResourceName.Should().Be("Original Display");
                    span.Type.Should().Be(SpanTypes.Custom);
                    span.GetMetric(Tags.Analytics).Should().BeNull();
                }
                else
                {
                    span.OperationName.Should().Be("custom.op");
                    span.ServiceName.Should().Be("custom-svc");
                    span.ResourceName.Should().Be("custom-resource");
                    span.Type.Should().Be("cache");
                    span.GetMetric(Tags.Analytics).Should().Be(1d);

                    // Reserved attributes are consumed into Datadog metadata and omitted from tags,
                    // while fallback resource attributes such as service.name still surface.
                    var exported = SerializeSingleSpan(span);
                    exported.Tags.Should().NotContainKey("operation.name");
                    exported.Tags.Should().NotContainKey("resource.name");
                    exported.Tags.Should().NotContainKey("span.type");
                    exported.Tags.Should().NotContainKey("analytics.event");
                    exported.GetTag("service.name").Should().Be("resource-svc");
                }
            }
            finally
            {
                if (!ActivityBackedFactory.IsActivityStopped(activity))
                {
                    activity.Stop();
                }
            }
        }

        [Fact]
        public async Task AdoptedActivity_OperationNameMappingAndStatusCodeWorkForDefaultAndTypedIntegrationTags()
        {
            await using var tracer = CreateActivityBackedTracer();
            TracerRestorerAttribute.SetTracer(tracer);

            var sourceName = $"Test.OpMap.{Guid.NewGuid():N}";
            using var source = new SD.ActivitySource(sourceName);
            using var sourceListener = CreateSourceListener(sourceName);

            // Default handler (tags == null -> span.Tags == ActivityBackingStore)
            var defaultHandler = new DefaultActivityHandler();
            using (var httpActivity = source.StartActivity("GET /items", SD.ActivityKind.Client)!)
            {
                httpActivity.SetTag("http.request.method", "GET");
                var duck = httpActivity.DuckCast<IActivity6>();
                defaultHandler.ActivityStarted(sourceName, duck);
                var span = (Span)tracer.ActiveScope!.Span;

                httpActivity.Stop();
                defaultHandler.ActivityStopped(sourceName, duck);

                span.OperationName.Should().Be("http.client.request");
                span.GetTag(Tags.SpanKind).Should().Be(SpanKinds.Client);
            }

            // Typed integration handler (AzureServiceBusTags) with Activity tags + legacy otel.status_code
            var asbHandler = new AzureServiceBusActivityHandler();
            using (var asbActivity = source.StartActivity("ServiceBus.Send", SD.ActivityKind.Producer)!)
            {
                asbActivity.SetTag(Tags.MessagingSystem, "servicebus");
                asbActivity.SetTag(Tags.MessagingOperation, "publish");
                asbActivity.SetTag("otel.status_code", "ERROR");
                asbActivity.SetTag("otel.status_description", "broker unavailable");
                var duck = asbActivity.DuckCast<IActivity>();
                asbHandler.ActivityStarted("Azure.Messaging.ServiceBus", duck);
                var span = (Span)tracer.ActiveScope!.Span;

                asbActivity.Stop();
                asbHandler.ActivityStopped("Azure.Messaging.ServiceBus", duck);

                span.Tags.Should().BeAssignableTo<AzureServiceBusTags>();
                span.OperationName.Should().Be("servicebus.publish");
                span.GetTag("otel.status_code").Should().Be("STATUS_CODE_ERROR");
                span.Error.Should().BeTrue();
                span.GetTag(Tags.ErrorMsg).Should().Be("broker unavailable");
            }
        }

        [Fact]
        public async Task AdoptedActivity_ResourceAttributesAndGlobalTagsAreFallbackMetadataWithoutMutatingActivity()
        {
            await using var tracer = CreateActivityBackedTracer(globalTags: "global.only:g1,shared.key:from-global");
            TracerRestorerAttribute.SetTracer(tracer);

            var handler = new DefaultActivityHandler();
            var activity = new SD.Activity("resource.precedence.op");
            activity.SetIdFormat(SD.ActivityIdFormat.W3C);
            activity.Start();
            try
            {
                var duck = activity.DuckCast<IActivity6>();
                handler.ActivityStarted("App.Source", duck);
                var span = (Span)tracer.ActiveScope!.Span;

                ResourceAttributeProcessorHelper.SetResourceAttribute(span, "resource.only", "r1");
                ResourceAttributeProcessorHelper.SetResourceAttribute(span, "shared.key", "from-resource");
                ResourceAttributeProcessorHelper.SetResourceAttribute(span, "overridden.key", "from-resource");

                // Activity must not contain fallback resource attributes or global tags.
                activity.GetTagItem("resource.only").Should().BeNull();
                activity.GetTagItem("global.only").Should().BeNull();
                activity.GetTagItem("shared.key").Should().BeNull();
                activity.GetTagItem("overridden.key").Should().BeNull();

                // Application sets an attribute on the Activity; it must take precedence over resource/global fallback.
                activity.SetTag("overridden.key", "from-activity");

                span.GetTag("global.only").Should().Be("g1");
                span.GetTag("resource.only").Should().Be("r1");
                span.GetTag("shared.key").Should().Be("from-resource");
                span.GetTag("overridden.key").Should().Be("from-activity");

                activity.Stop();
                handler.ActivityStopped("App.Source", duck);

                // Verify MessagePack output has exact precedence and no duplicate keys.
                var exported = SerializeSingleSpan(span);
                exported.Tags["global.only"].Should().Be("g1");
                exported.Tags["resource.only"].Should().Be("r1");
                exported.Tags["shared.key"].Should().Be("from-resource");
                exported.Tags["overridden.key"].Should().Be("from-activity");

                // Setting resource attribute after span finish is ignored.
                ResourceAttributeProcessorHelper.SetResourceAttribute(span, "late.resource", "ignored");
                span.GetTag("late.resource").Should().BeNull();
            }
            finally
            {
                if (!ActivityBackedFactory.IsActivityStopped(activity))
                {
                    activity.Stop();
                }
            }
        }

        [Fact]
        public async Task AdoptedActivity_LiveArrayUnrollingAndHttpStatusRemappingMatchLegacyBridge()
        {
            await using var tracer = CreateActivityBackedTracer();
            TracerRestorerAttribute.SetTracer(tracer);

            var handler = new DefaultActivityHandler();
            var activity = new SD.Activity("array.conversion.op");
            activity.SetIdFormat(SD.ActivityIdFormat.W3C);
            activity.Start();
            try
            {
                var duck = activity.DuckCast<IActivity6>();
                handler.ActivityStarted("App.Source", duck);
                var span = (Span)tracer.ActiveScope!.Span;

                span.SetMetric("numbers.0", 99.0);
                activity.SetTag("numbers", new[] { 1, 2 });
                activity.SetTag("booleans", new[] { false, true });
                activity.SetTag("empty", Array.Empty<string>());
                activity.SetTag("http.response.status_code", 204);

                activity.Stop();
                handler.ActivityStopped("App.Source", duck);

                // Post-stop live mutation to an array tag is reflected immediately without recopying.
                activity.SetTag("numbers", new[] { 3, 4 });
                span.GetMetric("numbers.0").Should().Be(3d);
                span.GetMetric("numbers.1").Should().Be(4d);
                span.GetTag("booleans.0").Should().Be("false");
                span.GetTag("booleans.1").Should().Be("true");
                span.GetTag("empty").Should().Be("[]");
                span.GetTag(Tags.HttpStatusCode).Should().Be("204");
                span.GetMetric(Tags.HttpStatusCode).Should().BeNull();

                var exported = SerializeSingleSpan(span);
                exported.Metrics["numbers.0"].Should().Be(3d);
                exported.Metrics["numbers.1"].Should().Be(4d);
                exported.Tags["booleans.0"].Should().Be("false");
                exported.Tags["booleans.1"].Should().Be("true");
                exported.Tags["empty"].Should().Be("[]");
                exported.Tags[Tags.HttpStatusCode].Should().Be("204");
                exported.Metrics.Should().NotContainKey(Tags.HttpStatusCode);
            }
            finally
            {
                if (!ActivityBackedFactory.IsActivityStopped(activity))
                {
                    activity.Stop();
                }
            }
        }

        [Fact]
        public async Task AdoptedActivity_NumericAttributeShadowsResourceFallbackTagInMessagePackAndOtlp()
        {
            await using var tracer = CreateActivityBackedTracer();
            TracerRestorerAttribute.SetTracer(tracer);

            var activity = new SD.Activity("mixed.collision");
            activity.SetIdFormat(SD.ActivityIdFormat.W3C);
            activity.Start();
            try
            {
                var handler = new DefaultActivityHandler();
                var duck = activity.DuckCast<IActivity6>();
                handler.ActivityStarted("App.Source", duck);
                var span = (Span)tracer.ActiveScope!.Span;

                ResourceAttributeProcessorHelper.SetResourceAttribute(span, "count", "resource");
                ResourceAttributeProcessorHelper.SetResourceAttribute(span, "nums.0", "resource-array-element");
                ResourceAttributeProcessorHelper.SetResourceAttribute(span, "resource.only", "kept");

                activity.SetTag("count", 7);
                activity.SetTag("nums", new[] { 42, 43 });

                span.GetTag("count").Should().BeNull();
                span.GetMetric("count").Should().Be(7d);
                span.GetTag("nums.0").Should().BeNull();
                span.GetMetric("nums.0").Should().Be(42d);
                span.GetTag("resource.only").Should().Be("kept");

                activity.Stop();
                handler.ActivityStopped("App.Source", duck);

                // MessagePack must emit count and nums.0 only in metrics, never duplicated in meta.
                var exported = SerializeSingleSpan(span);
                exported.Tags.Should().NotContainKey("count");
                exported.Tags.Should().NotContainKey("nums.0");
                exported.Tags.Should().ContainKey("resource.only").WhoseValue.Should().Be("kept");
                exported.Metrics.Should().ContainKey("count").WhoseValue.Should().Be(7d);
                exported.Metrics.Should().ContainKey("nums.0").WhoseValue.Should().Be(42d);
                exported.Metrics.Should().ContainKey("nums.1").WhoseValue.Should().Be(43d);

                // OTLP must emit each colliding key once with its numeric value, not a duplicate string attribute.
                var otlpSpan = SerializeSingleSpanToOtlp(span);
                var countAttrs = otlpSpan.Attributes.Where(a => a.Key == "count").ToList();
                countAttrs.Should().ContainSingle();
                countAttrs[0].Value.DoubleValue.Should().Be(7d);

                var nums0Attrs = otlpSpan.Attributes.Where(a => a.Key == "nums.0").ToList();
                nums0Attrs.Should().ContainSingle();
                nums0Attrs[0].Value.DoubleValue.Should().Be(42d);

                otlpSpan.Attributes.Should().ContainSingle(a => a.Key == "resource.only" && a.Value.StringValue == "kept");
            }
            finally
            {
                if (!ActivityBackedFactory.IsActivityStopped(activity))
                {
                    activity.Stop();
                }
            }
        }

        [Theory]
        [InlineData("manual.keep", true, false, SamplingPriorityValues.UserKeep)]
        [InlineData("manual.keep", "true", false, SamplingPriorityValues.UserKeep)]
        [InlineData("manual.drop", true, false, SamplingPriorityValues.UserReject)]
        [InlineData("manual.drop", "true", false, SamplingPriorityValues.UserReject)]
        [InlineData("manual.keep", true, true, SamplingPriorityValues.UserKeep)]
        [InlineData("manual.drop", true, true, SamplingPriorityValues.UserReject)]
        public async Task AdoptedActivity_SamplingDirectivesMatchLegacyBridge(
            string directiveKey,
            object directiveValue,
            bool otelSemanticsEnabled,
            int expectedSamplingPriority)
        {
            static async Task<(int? SamplingPriority, MockSpan Exported, object? ActivityTagValue)> RunBridge(
                bool activityBacked,
                string key,
                object value,
                bool otelSemantics)
            {
                var collection = new NameValueCollection();
                if (activityBacked)
                {
                    collection.Add(ConfigurationKeys.ExperimentalFeaturesEnabled, ActivityBackingStore.FeatureName);
                }

                if (otelSemantics)
                {
                    collection.Add(ConfigurationKeys.OpenTelemetry.OtelSemanticsEnabled, "true");
                }

                await using var tracer = TracerHelper.CreateWithFakeAgent(new TracerSettings(new NameValueConfigurationSource(collection)));
                TracerRestorerAttribute.SetTracer(tracer);

                var activity = new SD.Activity("sampling.directive");
                activity.SetIdFormat(SD.ActivityIdFormat.W3C);
                activity.Start();
                try
                {
                    var handler = new DefaultActivityHandler();
                    var duck = activity.DuckCast<IActivity6>();
                    handler.ActivityStarted("App.Source", duck);
                    var span = (Span)tracer.ActiveScope!.Span;

                    if (activityBacked)
                    {
                        span.ActivityBackingStore.Should().NotBeNull();
                    }
                    else
                    {
                        span.ActivityBackingStore.Should().BeNull();
                    }

                    activity.SetTag(key, value);
                    activity.SetTag("app.tag", "value");

                    activity.Stop();
                    handler.ActivityStopped("App.Source", duck);

                    return (
                        span.Context.TraceContext?.SamplingPriority,
                        SerializeSingleSpan(span),
                        activity.GetTagItem(key));
                }
                finally
                {
                    if (!ActivityBackedFactory.IsActivityStopped(activity))
                    {
                        activity.Stop();
                    }
                }
            }

            var legacy = await RunBridge(activityBacked: false, directiveKey, directiveValue, otelSemanticsEnabled);
            var adopted = await RunBridge(activityBacked: true, directiveKey, directiveValue, otelSemanticsEnabled);

            legacy.SamplingPriority.Should().Be(expectedSamplingPriority);
            adopted.SamplingPriority.Should().Be(expectedSamplingPriority);
            adopted.ActivityTagValue.Should().Be(directiveValue);
            adopted.Exported.Tags.Should().NotContainKey(directiveKey);
            legacy.Exported.Tags.Should().NotContainKey(directiveKey);
            adopted.Exported.Tags["app.tag"].Should().Be("value");
        }

        [Fact]
        public async Task AdoptedActivity_ReservedKeyNumericAndArrayValuesMatchLegacyBridge()
        {
            static async Task<(Span Span, MockSpan Exported)> RunBridge(bool activityBacked, Action<SD.Activity> configure)
            {
                var collection = new NameValueCollection();
                if (activityBacked)
                {
                    collection.Add(ConfigurationKeys.ExperimentalFeaturesEnabled, ActivityBackingStore.FeatureName);
                }

                await using var tracer = TracerHelper.CreateWithFakeAgent(new TracerSettings(new NameValueConfigurationSource(collection)));
                TracerRestorerAttribute.SetTracer(tracer);

                var activity = new SD.Activity("reserved.parity");
                activity.SetIdFormat(SD.ActivityIdFormat.W3C);
                activity.Start();
                try
                {
                    var handler = new DefaultActivityHandler();
                    var duck = activity.DuckCast<IActivity6>();
                    handler.ActivityStarted("App.Source", duck);
                    var span = (Span)tracer.ActiveScope!.Span;

                    configure(activity);

                    activity.Stop();
                    handler.ActivityStopped("App.Source", duck);

                    return (span, SerializeSingleSpan(span));
                }
                finally
                {
                    if (!ActivityBackedFactory.IsActivityStopped(activity))
                    {
                        activity.Stop();
                    }
                }
            }

            // Case 1: numeric analytics.event and numeric operation.name export as metrics,
            // and nonempty reserved string array unrolls to indexed tags without mutating span.ServiceName.
            static void ConfigureNumericAndStringArray(SD.Activity a)
            {
                a.SetTag("analytics.event", 0.5);
                a.SetTag("operation.name", 42);
                a.SetTag("service.name", new[] { "alpha", "beta" });
            }

            var legacy1 = await RunBridge(activityBacked: false, ConfigureNumericAndStringArray);
            var adopted1 = await RunBridge(activityBacked: true, ConfigureNumericAndStringArray);

            adopted1.Span.GetMetric("analytics.event").Should().Be(0.5);
            adopted1.Span.GetMetric("operation.name").Should().Be(42d);
            adopted1.Span.GetTag("service.name.0").Should().Be("alpha");
            adopted1.Span.GetTag("service.name.1").Should().Be("beta");

            adopted1.Exported.Service.Should().Be(legacy1.Exported.Service);
            adopted1.Exported.Name.Should().Be(legacy1.Exported.Name);
            adopted1.Exported.Metrics.Should().ContainKey("analytics.event").WhoseValue.Should().Be(0.5);
            legacy1.Exported.Metrics.Should().ContainKey("analytics.event").WhoseValue.Should().Be(0.5);
            adopted1.Exported.Metrics.Should().NotContainKey(Tags.Analytics);
            legacy1.Exported.Metrics.Should().NotContainKey(Tags.Analytics);
            adopted1.Exported.Metrics.Should().ContainKey("operation.name").WhoseValue.Should().Be(42d);
            legacy1.Exported.Metrics.Should().ContainKey("operation.name").WhoseValue.Should().Be(42d);
            adopted1.Exported.Tags.Should().ContainKey("service.name.0").WhoseValue.Should().Be("alpha");
            adopted1.Exported.Tags.Should().ContainKey("service.name.1").WhoseValue.Should().Be("beta");
            legacy1.Exported.Tags.Should().ContainKey("service.name.0").WhoseValue.Should().Be("alpha");
            legacy1.Exported.Tags.Should().ContainKey("service.name.1").WhoseValue.Should().Be("beta");

            // Case 2: nonempty reserved numeric array unrolls to indexed metrics,
            // and empty reserved array maps to "[]" metadata.
            static void ConfigureNumericArrayAndEmptyArray(SD.Activity a)
            {
                a.SetTag("analytics.event", new[] { 1, 2 });
                a.SetTag("operation.name", Array.Empty<string>());
            }

            var legacy2 = await RunBridge(activityBacked: false, ConfigureNumericArrayAndEmptyArray);
            var adopted2 = await RunBridge(activityBacked: true, ConfigureNumericArrayAndEmptyArray);

            adopted2.Span.GetMetric("analytics.event.0").Should().Be(1d);
            adopted2.Span.GetMetric("analytics.event.1").Should().Be(2d);
            adopted2.Exported.Name.Should().Be("[]");
            legacy2.Exported.Name.Should().Be("[]");
            adopted2.Exported.Tags.Should().NotContainKey("operation.name");
            legacy2.Exported.Tags.Should().NotContainKey("operation.name");
            adopted2.Exported.Metrics.Should().ContainKey("analytics.event.0").WhoseValue.Should().Be(1d);
            adopted2.Exported.Metrics.Should().ContainKey("analytics.event.1").WhoseValue.Should().Be(2d);
            legacy2.Exported.Metrics.Should().ContainKey("analytics.event.0").WhoseValue.Should().Be(1d);
            legacy2.Exported.Metrics.Should().ContainKey("analytics.event.1").WhoseValue.Should().Be(2d);
            adopted2.Exported.Metrics.Should().NotContainKey(Tags.Analytics);
            legacy2.Exported.Metrics.Should().NotContainKey(Tags.Analytics);

            // Case 3: single-pass IEnumerable values on reserved keys must not be consumed during
            // Stop conversion before indexed attributes/metrics are serialized.
            static IEnumerable<string> CreateSinglePassStrings() => new SinglePassEnumerable<string>(["first", "second"]);
            static IEnumerable<int> CreateSinglePassNumbers() => new SinglePassEnumerable<int>([10, 20]);

            var legacy3 = await RunBridge(activityBacked: false, a =>
            {
                a.SetTag("service.name", CreateSinglePassStrings());
                a.SetTag("analytics.event", CreateSinglePassNumbers());
            });
            var adopted3 = await RunBridge(activityBacked: true, a =>
            {
                a.SetTag("service.name", CreateSinglePassStrings());
                a.SetTag("analytics.event", CreateSinglePassNumbers());
            });

            adopted3.Exported.Tags.Should().ContainKey("service.name.0").WhoseValue.Should().Be("first");
            adopted3.Exported.Tags.Should().ContainKey("service.name.1").WhoseValue.Should().Be("second");
            legacy3.Exported.Tags.Should().ContainKey("service.name.0").WhoseValue.Should().Be("first");
            legacy3.Exported.Tags.Should().ContainKey("service.name.1").WhoseValue.Should().Be("second");
            adopted3.Exported.Metrics.Should().ContainKey("analytics.event.0").WhoseValue.Should().Be(10d);
            adopted3.Exported.Metrics.Should().ContainKey("analytics.event.1").WhoseValue.Should().Be(20d);
            legacy3.Exported.Metrics.Should().ContainKey("analytics.event.0").WhoseValue.Should().Be(10d);
            legacy3.Exported.Metrics.Should().ContainKey("analytics.event.1").WhoseValue.Should().Be(20d);
            adopted3.Exported.Service.Should().Be(legacy3.Exported.Service);
            adopted3.Exported.Metrics.Should().NotContainKey(Tags.Analytics);

            // Case 4: single-pass IEnumerable<int> colliding with an earlier indexed Datadog metric
            // suppresses the earlier metric and still exports all elements from the single-pass sequence.
            static async Task<MockSpan> RunMetricCollisionBridge(bool activityBacked)
            {
                var collection = new NameValueCollection();
                if (activityBacked)
                {
                    collection.Add(ConfigurationKeys.ExperimentalFeaturesEnabled, ActivityBackingStore.FeatureName);
                }

                await using var tracer = TracerHelper.CreateWithFakeAgent(new TracerSettings(new NameValueConfigurationSource(collection)));
                TracerRestorerAttribute.SetTracer(tracer);

                var activity = new SD.Activity("single.pass.collision");
                activity.SetIdFormat(SD.ActivityIdFormat.W3C);
                activity.Start();
                try
                {
                    var handler = new DefaultActivityHandler();
                    var duck = activity.DuckCast<IActivity6>();
                    handler.ActivityStarted("App.Source", duck);
                    var span = (Span)tracer.ActiveScope!.Span;

                    span.SetMetric("analytics.event.0", 99d);
                    activity.SetTag("analytics.event", CreateSinglePassNumbers());

                    activity.Stop();
                    handler.ActivityStopped("App.Source", duck);

                    return SerializeSingleSpan(span);
                }
                finally
                {
                    if (!ActivityBackedFactory.IsActivityStopped(activity))
                    {
                        activity.Stop();
                    }
                }
            }

            var legacy4 = await RunMetricCollisionBridge(activityBacked: false);
            var adopted4 = await RunMetricCollisionBridge(activityBacked: true);

            adopted4.Metrics.Should().ContainKey("analytics.event.0").WhoseValue.Should().Be(10d);
            adopted4.Metrics.Should().ContainKey("analytics.event.1").WhoseValue.Should().Be(20d);
            legacy4.Metrics.Should().ContainKey("analytics.event.0").WhoseValue.Should().Be(10d);
            legacy4.Metrics.Should().ContainKey("analytics.event.1").WhoseValue.Should().Be(20d);

            // Case 5: mixed single-pass IEnumerable<object> exports both string/bool tags and numeric metrics
            // across separate tag and metric serialization passes without exhausting the iterator.
            static IEnumerable<object> CreateSinglePassMixed() => new SinglePassEnumerable<object>(["alpha", 7, true, 3.5]);

            var legacy5 = await RunBridge(activityBacked: false, a => a.SetTag("mixed", CreateSinglePassMixed()));
            var adopted5 = await RunBridge(activityBacked: true, a => a.SetTag("mixed", CreateSinglePassMixed()));

            adopted5.Exported.Tags.Should().ContainKey("mixed.0").WhoseValue.Should().Be("alpha");
            adopted5.Exported.Tags.Should().ContainKey("mixed.2").WhoseValue.Should().Be("true");
            adopted5.Exported.Tags.Should().NotContainKey("mixed.1");
            adopted5.Exported.Tags.Should().NotContainKey("mixed.3");
            adopted5.Exported.Metrics.Should().ContainKey("mixed.1").WhoseValue.Should().Be(7d);
            adopted5.Exported.Metrics.Should().ContainKey("mixed.3").WhoseValue.Should().Be(3.5d);
            legacy5.Exported.Tags["mixed.0"].Should().Be("alpha");
            legacy5.Exported.Tags["mixed.2"].Should().Be("true");
            legacy5.Exported.Metrics["mixed.1"].Should().Be(7d);
            legacy5.Exported.Metrics["mixed.3"].Should().Be(3.5d);

            // Case 6: empty yield-break iterator on reserved key operation.name produces "[]" matching flag-off.
            static IEnumerable<string> CreateEmptyIterator()
            {
                yield break;
            }

            var legacy6 = await RunBridge(activityBacked: false, a => a.SetTag("operation.name", CreateEmptyIterator()));
            var adopted6 = await RunBridge(activityBacked: true, a => a.SetTag("operation.name", CreateEmptyIterator()));

            legacy6.Exported.Name.Should().Be("[]");
            adopted6.Exported.Name.Should().Be("[]");
            legacy6.Exported.Tags.Should().NotContainKey("operation.name");
            adopted6.Exported.Tags.Should().NotContainKey("operation.name");
        }

        [Fact]
        public async Task AdoptedActivity_SinglePassEnumerableCacheIsSpanScopedAndSerializedUnderConcurrency()
        {
            await using var tracer = CreateActivityBackedTracer();
            TracerRestorerAttribute.SetTracer(tracer);

            // 1. Concurrent first readers on the same adopted span must consume a single-pass
            // enumerable only once and all observe the full materialized values.
            using var firstEnumeratorEntered = new ManualResetEventSlim(false);
            using var releaseFirstEnumerator = new ManualResetEventSlim(false);
            var singlePass = new CountingSinglePassEnumerable<int>([11, 22, 33], firstEnumeratorEntered, releaseFirstEnumerator);
            var activity1 = new SD.Activity("concurrent.read");
            activity1.SetIdFormat(SD.ActivityIdFormat.W3C);
            activity1.Start();
            try
            {
                var handler = new DefaultActivityHandler();
                var duck = activity1.DuckCast<IActivity6>();
                handler.ActivityStarted("App.Source", duck);
                var span = (Span)tracer.ActiveScope!.Span;
                activity1.SetTag("nums", singlePass);

                // Start the first reader and wait until it is actively inside the enumerator,
                // guaranteeing subsequent readers contend on the in-flight entry.
                var firstReader = Task.Run(() => (
                    M0: span.Tags.GetMetric("nums.0"),
                    M1: span.Tags.GetMetric("nums.1"),
                    M2: span.Tags.GetMetric("nums.2")));

                const int contendingReaders = 7;
                using var contendersStarted = new CountdownEvent(contendingReaders);
                Task<(double? M0, double? M1, double? M2)>[] allTasks;
                try
                {
                    firstEnumeratorEntered.Wait(TimeSpan.FromSeconds(10)).Should().BeTrue();

                    var contenders = Enumerable.Range(0, contendingReaders).Select(_ => Task.Run(() =>
                    {
                        contendersStarted.Signal();
                        return (
                            M0: span.Tags.GetMetric("nums.0"),
                            M1: span.Tags.GetMetric("nums.1"),
                            M2: span.Tags.GetMetric("nums.2"));
                    })).ToArray();

                    contendersStarted.Wait(TimeSpan.FromSeconds(10)).Should().BeTrue();
                    allTasks = [firstReader, .. contenders];

                    // Allow contending readers to hit the in-flight entry before releasing the first enumerator.
                    await Task.Delay(25);
                    firstReader.IsCompleted.Should().BeFalse();
                }
                finally
                {
                    releaseFirstEnumerator.Set();
                }

                var allReadersTask = Task.WhenAll(allTasks);
                var allReadersCompleted = await Task.WhenAny(allReadersTask, Task.Delay(TimeSpan.FromSeconds(10))) == allReadersTask;
                allReadersCompleted.Should().BeTrue("all overlapping readers should complete once the first enumerator finishes");
                var results = await allReadersTask;

                singlePass.EnumerationCount.Should().Be(1);
                foreach (var r in results)
                {
                    r.M0.Should().Be(11d);
                    r.M1.Should().Be(22d);
                    r.M2.Should().Be(33d);
                }

                // Materializing one blocked lazy tag must not block another thread reading an
                // unrelated lazy tag on the same Activity.
                using var tagAEntered = new ManualResetEventSlim(false);
                using var releaseTagA = new ManualResetEventSlim(false);

                IEnumerable<int> BlockingTagA()
                {
                    tagAEntered.Set();
                    releaseTagA.Wait(TimeSpan.FromSeconds(10)).Should().BeTrue();
                    yield return 100;
                }

                static IEnumerable<int> UnrelatedTagB()
                {
                    yield return 200;
                }

                activity1.SetTag("lazy.a", BlockingTagA());
                activity1.SetTag("lazy.b", UnrelatedTagB());

                var readTagATask = Task.Run(() => span.Tags.GetMetric("lazy.a.0"));
                try
                {
                    tagAEntered.Wait(TimeSpan.FromSeconds(10)).Should().BeTrue();

                    var readTagBTask = Task.Run(() => span.Tags.GetMetric("lazy.b.0"));
                    var tagBCompleted = await Task.WhenAny(readTagBTask, Task.Delay(TimeSpan.FromSeconds(5))) == readTagBTask;
                    tagBCompleted.Should().BeTrue("evaluating tag A must not hold the cache lock while another thread reads unrelated lazy tag B");
                    (await readTagBTask).Should().Be(200d);
                }
                finally
                {
                    releaseTagA.Set();
                }

                var tagACompleted = await Task.WhenAny(readTagATask, Task.Delay(TimeSpan.FromSeconds(5))) == readTagATask;
                tagACompleted.Should().BeTrue();
                (await readTagATask).Should().Be(100d);

                // Exporting/serializing a span whose lazy tag iterator reads an unrelated fallback tag
                // on the same span must not deadlock with TagsList's lock (including under concurrent export).
                ResourceAttributeProcessorHelper.SetResourceAttribute(span, "service.namespace", "payments");
                ResourceAttributeProcessorHelper.SetResourceAttribute(span, "lazy.reader.0", "fallback");

                using var lazyReaderEntered = new ManualResetEventSlim(false);
                using var releaseLazyReader = new ManualResetEventSlim(false);

                IEnumerable<string?> FallbackReadingLazy()
                {
                    lazyReaderEntered.Set();
                    releaseLazyReader.Wait(TimeSpan.FromSeconds(10)).Should().BeTrue();
                    yield return span.Tags.GetTag("service.namespace");
                }

                activity1.SetTag("lazy.reader", FallbackReadingLazy());

                var readerTask = Task.Run(() => span.Tags.GetTag("lazy.reader.0"));
                Task<MockSpan> concurrentExportTask;
                try
                {
                    lazyReaderEntered.Wait(TimeSpan.FromSeconds(10)).Should().BeTrue();
                    concurrentExportTask = Task.Run(() => SerializeSingleSpan(span));
                    await Task.Delay(25);
                }
                finally
                {
                    releaseLazyReader.Set();
                }

                var readerCompleted = await Task.WhenAny(readerTask, Task.Delay(TimeSpan.FromSeconds(5))) == readerTask;
                readerCompleted.Should().BeTrue("lazy iterator reading fallback tags must not deadlock with concurrent EnumerateTags");
                (await readerTask).Should().Be("payments");

                var concurrentExportCompleted = await Task.WhenAny(concurrentExportTask, Task.Delay(TimeSpan.FromSeconds(5))) == concurrentExportTask;
                concurrentExportCompleted.Should().BeTrue("concurrent span serialization must not deadlock with a lazy tag iterator reading fallback tags");
                var concurrentExported = await concurrentExportTask;
                concurrentExported.Tags["service.namespace"].Should().Be("payments");
                concurrentExported.Tags["lazy.reader.0"].Should().Be("payments");

                activity1.Stop();
                handler.ActivityStopped("App.Source", duck);

                var exported = SerializeSingleSpan(span);
                exported.Metrics["nums.0"].Should().Be(11d);
                exported.Metrics["nums.1"].Should().Be(22d);
                exported.Metrics["nums.2"].Should().Be(33d);
                exported.Metrics["lazy.a.0"].Should().Be(100d);
                exported.Metrics["lazy.b.0"].Should().Be(200d);
                singlePass.EnumerationCount.Should().Be(1);
            }
            finally
            {
                if (!ActivityBackedFactory.IsActivityStopped(activity1))
                {
                    activity1.Stop();
                }
            }

            // 2. Reusing a mutable lazy repeatable enumerable across two distinct adopted spans
            // must yield fresh values per span (no cross-span static cache).
            var backing = new List<string> { "span-one" };
            IEnumerable<string> mutableLazy = YieldLive(backing);

            static IEnumerable<string> YieldLive(List<string> source)
            {
                foreach (var item in source)
                {
                    yield return item;
                }
            }

            MockSpan RunSpanWithSharedEnumerable(string name)
            {
                var activity = new SD.Activity(name);
                activity.SetIdFormat(SD.ActivityIdFormat.W3C);
                activity.Start();
                try
                {
                    var handler = new DefaultActivityHandler();
                    var duck = activity.DuckCast<IActivity6>();
                    handler.ActivityStarted("App.Source", duck);
                    var span = (Span)tracer.ActiveScope!.Span;
                    activity.SetTag("dynamic.items", mutableLazy);

                    activity.Stop();
                    handler.ActivityStopped("App.Source", duck);
                    return SerializeSingleSpan(span);
                }
                finally
                {
                    if (!ActivityBackedFactory.IsActivityStopped(activity))
                    {
                        activity.Stop();
                    }
                }
            }

            var firstExported = RunSpanWithSharedEnumerable("first.span");
            backing.Clear();
            backing.Add("span-two");
            var secondExported = RunSpanWithSharedEnumerable("second.span");

            firstExported.Tags.Should().ContainKey("dynamic.items.0").WhoseValue.Should().Be("span-one");
            secondExported.Tags.Should().ContainKey("dynamic.items.0").WhoseValue.Should().Be("span-two");

            // 3. A custom IReadOnlyCollection<short> (not implementing non-generic ICollection)
            // hits the non-enumerated count fast path without being enumerated or materialized.
            var readOnlyShorts = new ReadOnlyShortCollection([4, 8]);
            OtlpHelpers.TryGetNonEnumeratedCount(readOnlyShorts, out var count).Should().BeTrue();
            count.Should().Be(2);
            readOnlyShorts.EnumerationCount.Should().Be(0);

            var activity3 = new SD.Activity("readonly.shorts");
            activity3.SetIdFormat(SD.ActivityIdFormat.W3C);
            activity3.Start();
            try
            {
                var handler = new DefaultActivityHandler();
                var duck = activity3.DuckCast<IActivity6>();
                handler.ActivityStarted("App.Source", duck);
                var span = (Span)tracer.ActiveScope!.Span;
                span.ActivityBackingStore!.GetRepeatableEnumerable(readOnlyShorts).Should().BeSameAs(readOnlyShorts);
                readOnlyShorts.EnumerationCount.Should().Be(0);

                activity3.SetTag("short.vals", readOnlyShorts);
                activity3.Stop();
                handler.ActivityStopped("App.Source", duck);

                var exported = SerializeSingleSpan(span);
                exported.Metrics["short.vals.0"].Should().Be(4d);
                exported.Metrics["short.vals.1"].Should().Be(8d);
            }
            finally
            {
                if (!ActivityBackedFactory.IsActivityStopped(activity3))
                {
                    activity3.Stop();
                }
            }
        }

        [Fact]
        public async Task AdoptedActivity_LateTraceDirectiveAfterSpanAlreadyFinishedMatchesLegacyBridge()
        {
            static async Task<int?> RunLateStop(bool activityBacked)
            {
                var collection = new NameValueCollection();
                if (activityBacked)
                {
                    collection.Add(ConfigurationKeys.ExperimentalFeaturesEnabled, ActivityBackingStore.FeatureName);
                }

                await using var tracer = TracerHelper.CreateWithFakeAgent(new TracerSettings(new NameValueConfigurationSource(collection)));
                TracerRestorerAttribute.SetTracer(tracer);

                var activity = new SD.Activity("early.finish");
                activity.SetIdFormat(SD.ActivityIdFormat.W3C);
                activity.Start();
                try
                {
                    var handler = new DefaultActivityHandler();
                    var duck = activity.DuckCast<IActivity6>();
                    handler.ActivityStarted("App.Source", duck);
                    var span = (Span)tracer.ActiveScope!.Span;

                    span.SetTag(Tags.ManualKeep, "true");
                    span.Context.TraceContext!.SamplingPriority.Should().Be(SamplingPriorityValues.UserKeep);

                    // Finish the span early before the Activity stops.
                    span.Finish();
                    span.IsFinished.Should().BeTrue();

                    // A late manual.drop directive on Activity stop must be ignored because the span is already finished.
                    activity.SetTag(Tags.ManualDrop, true);
                    activity.Stop();
                    handler.ActivityStopped("App.Source", duck);

                    return span.Context.TraceContext.SamplingPriority;
                }
                finally
                {
                    if (!ActivityBackedFactory.IsActivityStopped(activity))
                    {
                        activity.Stop();
                    }
                }
            }

            var legacyPriority = await RunLateStop(activityBacked: false);
            var adoptedPriority = await RunLateStop(activityBacked: true);

            legacyPriority.Should().Be(SamplingPriorityValues.UserKeep);
            adoptedPriority.Should().Be(SamplingPriorityValues.UserKeep);
        }

        [MethodImpl(MethodImplOptions.NoInlining)]
        private static WeakReference<SD.Activity> StartAndStopActivityInIsolatedFrame(SD.ActivitySource source)
        {
            SD.Activity activity;
            using (activity = source.StartActivity("initial.op", SD.ActivityKind.Server)!)
            {
                activity.Should().NotBeNull();
                activity.SetTag("pre.stop.tag", "early-value");
            }

            return new WeakReference<SD.Activity>(activity);
        }

        [MethodImpl(MethodImplOptions.NoInlining)]
        private static (Span Span, IReadOnlyCollection<SpanEvent> EventsView, WeakReference<SD.Activity> WeakRef) CreateAbandonedAdoptedMapping(
            Tracer tracer,
            ConcurrentDictionary<ActivityKey, ActivityMapping> mappings,
            DateTime startTimeUtc)
        {
            var activity = new SD.Activity("abandoned.op");
            activity.SetIdFormat(SD.ActivityIdFormat.W3C);
            activity.DisplayName = "Abandoned Display Name";
            activity.SetStartTime(startTimeUtc);
            activity.Start();
            activity.AddEvent(new SD.ActivityEvent("abandoned.event"));

            var traceIdHex = activity.TraceId.ToString();
            var spanIdHex = activity.SpanId.ToString();
            HexString.TryParseTraceId(traceIdHex, out var parsedTraceId).Should().BeTrue();
            HexString.TryParseUInt64(spanIdHex, out var parsedSpanId).Should().BeTrue();
            var span = tracer.StartSpanFromActivity(
                activity.DuckCast<IActivity6>(),
                parent: null,
                traceId: parsedTraceId,
                spanId: parsedSpanId,
                rawTraceId: traceIdHex,
                rawSpanId: spanIdHex,
                tags: null);

            ResourceAttributeProcessorHelper.SetResourceAttribute(span, "service.namespace", "payments");

            // Attach and read a self-capturing lazy enumerable whose iterator and materialized snapshot
            // reference the Activity itself, proving the ephemeron cache does not pin an abandoned Activity.
            static IEnumerable<object> SelfCapturingLazy(SD.Activity captured)
            {
                yield return captured.DisplayName.Length;
                yield return captured;
            }

            activity.SetTag("lazy", SelfCapturingLazy(activity));
            span.Tags.GetMetric("lazy.0").Should().Be("Abandoned Display Name".Length);

            // Access SpanEvents while the Activity is live to verify ActivityEventCollection does not pin it.
            var eventsView = span.SpanEvents!;
            eventsView.Count.Should().Be(1);

            var scope = tracer.ActivateSpan(span, finishOnClose: false);
            var key = new ActivityKey(traceIdHex, spanIdHex);
            mappings[key] = new ActivityMapping(new WeakReference<object>(activity), scope);

            var weakRef = new WeakReference<SD.Activity>(activity);
            SD.Activity.Current = null;
            return (span, eventsView, weakRef);
        }

        private static SD.ActivityListener CreateSourceListener(string sourceName)
        {
            var listener = new SD.ActivityListener
            {
                ShouldListenTo = source => string.Equals(source.Name, sourceName, StringComparison.Ordinal),
                Sample = (ref SD.ActivityCreationOptions<SD.ActivityContext> _) => SD.ActivitySamplingResult.AllDataAndRecorded,
            };
            SD.ActivitySource.AddActivityListener(listener);
            return listener;
        }

        private static SD.ActivityListener CreateDatadogSourceListener(List<SD.Activity> startedActivities)
        {
            var listener = new SD.ActivityListener
            {
                ShouldListenTo = source => string.Equals(source.Name, ActivityBackingStore.SourceName, StringComparison.Ordinal),
                Sample = (ref SD.ActivityCreationOptions<SD.ActivityContext> _) => SD.ActivitySamplingResult.AllDataAndRecorded,
                ActivityStarted = startedActivities.Add,
            };
            SD.ActivitySource.AddActivityListener(listener);
            return listener;
        }

        private static OtlpSpan SerializeSingleSpanToOtlp(Span span)
        {
            var chunk = new TraceChunkModel(new SpanCollection([span]));
            var serializer = new OtlpTracesProtobufSerializer();
            var buffer = new byte[64 * 1024];
            var written = serializer.SerializeSpans(ref buffer, 0, chunk, spanBufferOffset: 0, maxSize: buffer.Length);
            written.Should().BeGreaterThan(0);
            serializer.FinishBody(ref buffer, written, maxSize: buffer.Length);

            var request = ExportTraceServiceRequest.Parser.ParseFrom(buffer, 0, written);
            return request.ResourceSpans.Should().ContainSingle().Subject
                .ScopeSpans.Should().ContainSingle().Subject
                .Spans.Should().ContainSingle().Subject;
        }
#endif

        private static MockSpan SerializeSingleSpan(Span span)
        {
            var traceChunk = new TraceChunkModel(new SpanCollection([span]));
            var bytes = MessagePackSerializer.Serialize(traceChunk, SpanFormatterResolver.Instance);
            var deserialized = global::MessagePack.MessagePackSerializer.Deserialize<MockSpan[]>(bytes);
            return deserialized.Should().ContainSingle().Subject;
        }

        private static ScopedTracer CreateActivityBackedTracer(bool otelSemanticsEnabled = false, string? globalTags = null)
        {
            var collection = new NameValueCollection
            {
                { ConfigurationKeys.ExperimentalFeaturesEnabled, ActivityBackingStore.FeatureName },
            };

            if (otelSemanticsEnabled)
            {
                collection.Add(ConfigurationKeys.OpenTelemetry.OtelSemanticsEnabled, "true");
            }

            if (globalTags is not null)
            {
                collection.Add(ConfigurationKeys.GlobalTags, globalTags);
            }

            var settings = new TracerSettings(new NameValueConfigurationSource(collection));
            return TracerHelper.CreateWithFakeAgent(settings);
        }

        private sealed class SinglePassEnumerable<T>(T[] items) : IEnumerable<T>
        {
            private bool _enumerated;

            public IEnumerator<T> GetEnumerator()
            {
                if (_enumerated)
                {
                    yield break;
                }

                _enumerated = true;
                foreach (var item in items)
                {
                    yield return item;
                }
            }

            System.Collections.IEnumerator System.Collections.IEnumerable.GetEnumerator() => GetEnumerator();
        }

        private sealed class CountingSinglePassEnumerable<T>(
            T[] items,
            ManualResetEventSlim? onEntered = null,
            ManualResetEventSlim? release = null) : IEnumerable<T>
        {
            private int _enumerationCount;

            public int EnumerationCount => Volatile.Read(ref _enumerationCount);

            public IEnumerator<T> GetEnumerator()
            {
                if (Interlocked.Increment(ref _enumerationCount) > 1)
                {
                    yield break;
                }

                onEntered?.Set();
                if (release is not null)
                {
                    release.Wait(TimeSpan.FromSeconds(10)).Should().BeTrue();
                }
                else
                {
                    Thread.Yield();
                }

                foreach (var item in items)
                {
                    yield return item;
                }
            }

            System.Collections.IEnumerator System.Collections.IEnumerable.GetEnumerator() => GetEnumerator();
        }

        private sealed class ReadOnlyShortCollection(short[] items) : IReadOnlyCollection<short>
        {
            public int EnumerationCount { get; private set; }

            public int Count => items.Length;

            public IEnumerator<short> GetEnumerator()
            {
                EnumerationCount++;
                foreach (var item in items)
                {
                    yield return item;
                }
            }

            System.Collections.IEnumerator System.Collections.IEnumerable.GetEnumerator() => GetEnumerator();
        }
    }
}
