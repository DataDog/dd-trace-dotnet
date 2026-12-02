// <copyright file="OTelBaggageIntegrationTests.cs" company="Datadog">
// Unless explicitly stated otherwise all files in this repository are licensed under the Apache 2 License.
// This product includes software developed at Datadog (https://www.datadoghq.com/). Copyright 2017 Datadog, Inc.
// </copyright>

#nullable enable

using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.Threading;
using System.Threading.Tasks;
using Datadog.Trace.ClrProfiler.AutoInstrumentation.OpenTelemetry;
using Datadog.Trace.ClrProfiler.CallTarget;
using Datadog.Trace.ClrProfiler.CallTarget.Handlers;
using Datadog.Trace.Configuration;
using Datadog.Trace.TestHelpers;
using Datadog.Trace.TestHelpers.TestTracer;
using FluentAssertions;
using Xunit;

namespace Datadog.Trace.Tests.ClrProfiler.AutoInstrumentation.OpenTelemetry;

[Collection(nameof(BaggageTestCollection))]
[BaggageRestorer]
[TracerRestorer]
public class OTelBaggageIntegrationTests
{
    public OTelBaggageIntegrationTests()
    {
        Baggage.Current = null!;
        Pre8042Baggage.Reset();
        Post8042LegacyFlowBaggage.Reset();
        Post8042SafeFlowBaggage.Reset();
        FutureIsolatedBaggage.Reset();
    }

    [Fact]
    public void DetectUseSafeFlow_MatchesThreeWayRule()
    {
        OTelBaggageHelper<Pre8042Baggage>.UseSafeFlow.Should().BeFalse();
        OTelBaggageHelper<Post8042LegacyFlowBaggage>.UseSafeFlow.Should().BeFalse();
        OTelBaggageHelper<Post8042SafeFlowBaggage>.UseSafeFlow.Should().BeTrue();
        OTelBaggageHelper<FutureIsolatedBaggage>.UseSafeFlow.Should().BeTrue();
    }

    [Theory]
    [InlineData(typeof(Pre8042Baggage))]
    [InlineData(typeof(Post8042LegacyFlowBaggage))]
    [InlineData(typeof(Post8042SafeFlowBaggage))]
    [InlineData(typeof(FutureIsolatedBaggage))]
    public void AllSixIntegrationsBindCleanlyThroughIntegrationMapper(Type baggageType)
    {
        IntegrationMapper.CreateBeginMethodDelegate(typeof(OTelBaggage_GetCurrentIntegration), baggageType, Type.EmptyTypes).Should().NotBeNull();
        IntegrationMapper.CreateEndMethodDelegate(typeof(OTelBaggage_GetCurrentIntegration), baggageType, baggageType).Should().NotBeNull();

        IntegrationMapper.CreateBeginMethodDelegate(typeof(OTelBaggage_SetCurrentIntegration), baggageType, [baggageType.MakeByRefType()]).Should().NotBeNull();
        IntegrationMapper.CreateEndMethodDelegate(typeof(OTelBaggage_SetCurrentIntegration), baggageType).Should().NotBeNull();

        IntegrationMapper.CreateBeginMethodDelegate(typeof(OTelBaggage_SetBaggageIntegration), baggageType, [typeof(string).MakeByRefType(), typeof(string).MakeByRefType(), baggageType.MakeByRefType()]).Should().NotBeNull();
        IntegrationMapper.CreateEndMethodDelegate(typeof(OTelBaggage_SetBaggageIntegration), baggageType, baggageType).Should().NotBeNull();

        IntegrationMapper.CreateBeginMethodDelegate(typeof(OTelBaggage_SetBaggageItemsIntegration), baggageType, [typeof(IEnumerable<KeyValuePair<string, string?>>).MakeByRefType(), baggageType.MakeByRefType()]).Should().NotBeNull();
        IntegrationMapper.CreateEndMethodDelegate(typeof(OTelBaggage_SetBaggageItemsIntegration), baggageType, baggageType).Should().NotBeNull();

        IntegrationMapper.CreateBeginMethodDelegate(typeof(OTelBaggage_RemoveBaggageIntegration), baggageType, [typeof(string).MakeByRefType(), baggageType.MakeByRefType()]).Should().NotBeNull();
        IntegrationMapper.CreateEndMethodDelegate(typeof(OTelBaggage_RemoveBaggageIntegration), baggageType, baggageType).Should().NotBeNull();

        IntegrationMapper.CreateEndMethodDelegate(typeof(OTelBaggage_ClearBaggageIntegration), baggageType, baggageType).Should().NotBeNull();
    }

    [Fact]
    public async Task IsolatedSafeFlow_Post8042_SyncsBidirectionallyWithoutTouchingLegacyHolderOrDoubleSyncing()
    {
        await using var tracer = CreateOpenTelemetryEnabledTracer();

        // Reading when Datadog baggage is unset does not initialize Datadog.Trace.Baggage.Current or touch EnsureBaggageHolder.
        var initial = Post8042SafeFlowBaggage.GetCurrent();
        initial.GetBaggage().Should().BeEmpty();
        Baggage.CurrentOrDefault.Should().BeNull();
        Post8042SafeFlowBaggage.EnsureBaggageHolderCallCount.Should().Be(0);

        // Datadog -> OTel sync.
        Baggage.Current = new Baggage { { "dd-key", "dd-val" } };
        Post8042SafeFlowBaggage.GetCurrent().GetBaggage().Should().ContainSingle(kvp => kvp.Key == "dd-key" && kvp.Value == "dd-val");
        Post8042SafeFlowBaggage.EnsureBaggageHolderCallCount.Should().Be(0);

        // SetBaggage with default argument reads Current (getting dd-key) and sets Current once without double-syncing in OnMethodEnd.
        var afterSet = Post8042SafeFlowBaggage.SetBaggage("otel-key", "otel-val");
        afterSet.GetBaggage().Should().BeEquivalentTo(new Dictionary<string, string?> { ["dd-key"] = "dd-val", ["otel-key"] = "otel-val" });
        Baggage.CurrentOrDefault.Should().BeSameAs(Post8042SafeFlowBaggage.LastDatadogBaggageAfterSetCurrent);
        Baggage.Current.AsDictionary().Should().BeEquivalentTo(new Dictionary<string, string?> { ["dd-key"] = "dd-val", ["otel-key"] = "otel-val" });

        // SetBaggageItems with default argument.
        var afterSetItems = Post8042SafeFlowBaggage.SetBaggage([new KeyValuePair<string, string?>("k2", "v2")]);
        afterSetItems.GetBaggage().Should().BeEquivalentTo(new Dictionary<string, string?> { ["dd-key"] = "dd-val", ["otel-key"] = "otel-val", ["k2"] = "v2" });
        Baggage.CurrentOrDefault.Should().BeSameAs(Post8042SafeFlowBaggage.LastDatadogBaggageAfterSetCurrent);

        // RemoveBaggage with default argument.
        var afterRemove = Post8042SafeFlowBaggage.RemoveBaggage("otel-key");
        afterRemove.GetBaggage().Should().BeEquivalentTo(new Dictionary<string, string?> { ["dd-key"] = "dd-val", ["k2"] = "v2" });
        Baggage.CurrentOrDefault.Should().BeSameAs(Post8042SafeFlowBaggage.LastDatadogBaggageAfterSetCurrent);

        // Explicit Baggage.Empty (IsSpecified = true) replaces instead of merging from Current.
        var afterExplicitEmpty = Post8042SafeFlowBaggage.SetBaggage("only", "one", Post8042SafeFlowBaggage.Empty);
        afterExplicitEmpty.GetBaggage().Should().BeEquivalentTo(new Dictionary<string, string?> { ["only"] = "one" });
        Baggage.Current.AsDictionary().Should().BeEquivalentTo(new Dictionary<string, string?> { ["only"] = "one" });

        // Explicit non-empty baggage argument.
        var customBase = Post8042SafeFlowBaggage.Create(new Dictionary<string, string?> { ["custom"] = "base" });
        var afterExplicitCustom = Post8042SafeFlowBaggage.SetBaggage("added", "val", customBase);
        afterExplicitCustom.GetBaggage().Should().BeEquivalentTo(new Dictionary<string, string?> { ["custom"] = "base", ["added"] = "val" });
        Baggage.Current.AsDictionary().Should().BeEquivalentTo(new Dictionary<string, string?> { ["custom"] = "base", ["added"] = "val" });

        // ClearBaggage clears via set_Current once without double-syncing in OnMethodEnd.
        var afterClear = Post8042SafeFlowBaggage.ClearBaggage();
        afterClear.GetBaggage().Should().BeEmpty();
        Baggage.CurrentOrDefault.Should().BeSameAs(Post8042SafeFlowBaggage.LastDatadogBaggageAfterSetCurrent);
        Baggage.Current.Count.Should().Be(0);

        Post8042SafeFlowBaggage.EnsureBaggageHolderCallCount.Should().Be(0);
    }

    [Fact]
    public async Task IsolatedSafeFlow_FutureOTelWithoutLegacyInternals_SyncsBidirectionallyWithoutDoubleSyncing()
    {
        await using var tracer = CreateOpenTelemetryEnabledTracer();
        Baggage.Current = new Baggage { { "from-dd", "1" } };

        FutureIsolatedBaggage.GetCurrent().GetBaggage().Should().BeEquivalentTo(new Dictionary<string, string?> { ["from-dd"] = "1" });

        var updated = FutureIsolatedBaggage.SetBaggage("from-otel", "2");
        updated.GetBaggage().Should().BeEquivalentTo(new Dictionary<string, string?> { ["from-dd"] = "1", ["from-otel"] = "2" });
        Baggage.CurrentOrDefault.Should().BeSameAs(FutureIsolatedBaggage.LastDatadogBaggageAfterSetCurrent);
        Baggage.Current.AsDictionary().Should().BeEquivalentTo(new Dictionary<string, string?> { ["from-dd"] = "1", ["from-otel"] = "2" });

        var removed = FutureIsolatedBaggage.RemoveBaggage("from-dd");
        removed.GetBaggage().Should().BeEquivalentTo(new Dictionary<string, string?> { ["from-otel"] = "2" });
        Baggage.CurrentOrDefault.Should().BeSameAs(FutureIsolatedBaggage.LastDatadogBaggageAfterSetCurrent);

        var cleared = FutureIsolatedBaggage.ClearBaggage();
        cleared.GetBaggage().Should().BeEmpty();
        Baggage.CurrentOrDefault.Should().BeSameAs(FutureIsolatedBaggage.LastDatadogBaggageAfterSetCurrent);
        Baggage.Current.Count.Should().Be(0);
    }

    [Fact]
    public async Task IsolatedSafeFlow_Post8042_IsolatesAwaitedAsyncHelpersForkedTasksAndParentUpdates()
    {
        await using var tracer = CreateOpenTelemetryEnabledTracer();
        Post8042SafeFlowBaggage.SetBaggage("parent", "1");
        var parentHolder = Post8042SafeFlowBaggage.CurrentHolder;
        var parentDatadogBaggage = Baggage.CurrentOrDefault;

        async Task ChildHelperAsync()
        {
            await Task.Yield();
            Post8042SafeFlowBaggage.GetCurrent().GetBaggage().Should().BeEquivalentTo(new Dictionary<string, string?> { ["parent"] = "1" });
            Post8042SafeFlowBaggage.SetBaggage("child", "2");
            Post8042SafeFlowBaggage.GetCurrent().GetBaggage().Should().BeEquivalentTo(new Dictionary<string, string?> { ["parent"] = "1", ["child"] = "2" });
            Baggage.Current.AsDictionary().Should().BeEquivalentTo(new Dictionary<string, string?> { ["parent"] = "1", ["child"] = "2" });
        }

        await ChildHelperAsync();

        // Awaited async helper update must not leak back to parent or mutate parent holder/baggage.
        Post8042SafeFlowBaggage.CurrentHolder.Should().BeSameAs(parentHolder);
        parentHolder!.Baggage.GetBaggage().Should().BeEquivalentTo(new Dictionary<string, string?> { ["parent"] = "1" });
        Baggage.CurrentOrDefault.Should().BeSameAs(parentDatadogBaggage);
        Post8042SafeFlowBaggage.GetCurrent().GetBaggage().Should().BeEquivalentTo(new Dictionary<string, string?> { ["parent"] = "1" });

        // Forked task isolation + post-fork parent updates must not leak into already-forked task.
        var parentUpdated = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var forkedReady = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);

        var forkedTask = Task.Run(async () =>
        {
            forkedReady.SetResult(true);
            await parentUpdated.Task;

            // Must still see only pre-fork parent baggage.
            Post8042SafeFlowBaggage.GetCurrent().GetBaggage().Should().BeEquivalentTo(new Dictionary<string, string?> { ["parent"] = "1" });
            Baggage.Current.AsDictionary().Should().BeEquivalentTo(new Dictionary<string, string?> { ["parent"] = "1" });

            Post8042SafeFlowBaggage.SetBaggage("forked", "3");
            Post8042SafeFlowBaggage.GetCurrent().GetBaggage().Should().BeEquivalentTo(new Dictionary<string, string?> { ["parent"] = "1", ["forked"] = "3" });
        });

        await forkedReady.Task;
        Post8042SafeFlowBaggage.SetBaggage("after-fork", "4");
        parentUpdated.SetResult(true);

        await forkedTask;

        // Parent sees its own post-fork update, never the forked task's update.
        Post8042SafeFlowBaggage.GetCurrent().GetBaggage().Should().BeEquivalentTo(new Dictionary<string, string?> { ["parent"] = "1", ["after-fork"] = "4" });
        Baggage.Current.AsDictionary().Should().BeEquivalentTo(new Dictionary<string, string?> { ["parent"] = "1", ["after-fork"] = "4" });
        Post8042SafeFlowBaggage.EnsureBaggageHolderCallCount.Should().Be(0);
    }

    [Fact]
    public async Task IsolatedSafeFlow_FutureOTel_IsolatesAwaitedAsyncHelpersAndForkedTasks()
    {
        await using var tracer = CreateOpenTelemetryEnabledTracer();
        FutureIsolatedBaggage.SetBaggage("parent", "1");

        async Task ChildHelperAsync()
        {
            await Task.Yield();
            FutureIsolatedBaggage.SetBaggage("child", "2");
            FutureIsolatedBaggage.ClearBaggage();
            Baggage.Current.Count.Should().Be(0);
        }

        await ChildHelperAsync();

        FutureIsolatedBaggage.GetCurrent().GetBaggage().Should().BeEquivalentTo(new Dictionary<string, string?> { ["parent"] = "1" });
        Baggage.Current.AsDictionary().Should().BeEquivalentTo(new Dictionary<string, string?> { ["parent"] = "1" });
    }

    [Fact]
    public async Task LegacySharedFlow_Pre8042_PreservesEnsureBaggageHolderAndInPlaceMutation()
    {
        await using var tracer = CreateOpenTelemetryEnabledTracer();
        var originalDatadogBaggage = Baggage.Current;
        originalDatadogBaggage["dd"] = "1";

        Pre8042Baggage.GetCurrent().GetBaggage().Should().BeEquivalentTo(new Dictionary<string, string?> { ["dd"] = "1" });
        Pre8042Baggage.EnsureBaggageHolderCallCount.Should().BeGreaterThan(0);

        async Task ChildHelperAsync()
        {
            await Task.Yield();
            Pre8042Baggage.SetBaggage("child", "2");
        }

        await ChildHelperAsync();

        // Legacy shared flow mutates the shared Baggage.Current reference in place, so awaited async child updates flow back.
        Baggage.Current.Should().BeSameAs(originalDatadogBaggage);
        Baggage.Current.AsDictionary().Should().BeEquivalentTo(new Dictionary<string, string?> { ["dd"] = "1", ["child"] = "2" });

        Pre8042Baggage.SetBaggage([new KeyValuePair<string, string?>("extra", "3")]);
        Baggage.Current.Should().BeSameAs(originalDatadogBaggage);
        Baggage.Current.AsDictionary().Should().BeEquivalentTo(new Dictionary<string, string?> { ["dd"] = "1", ["child"] = "2", ["extra"] = "3" });

        Pre8042Baggage.RemoveBaggage("child");
        Baggage.Current.Should().BeSameAs(originalDatadogBaggage);
        Baggage.Current.AsDictionary().Should().BeEquivalentTo(new Dictionary<string, string?> { ["dd"] = "1", ["extra"] = "3" });

        Pre8042Baggage.ClearBaggage();
        Baggage.Current.Should().BeSameAs(originalDatadogBaggage);
        Baggage.Current.Count.Should().Be(0);
    }

    [Fact]
    public async Task LegacySharedFlow_Post8042WithAllowUnsafeLegacyFlow_PreservesSharedMutation()
    {
        await using var tracer = CreateOpenTelemetryEnabledTracer();
        var originalDatadogBaggage = Baggage.Current;
        originalDatadogBaggage["dd"] = "1";

        Post8042LegacyFlowBaggage.GetCurrent().GetBaggage().Should().BeEquivalentTo(new Dictionary<string, string?> { ["dd"] = "1" });
        Post8042LegacyFlowBaggage.EnsureBaggageHolderCallCount.Should().BeGreaterThan(0);

        async Task ChildHelperAsync()
        {
            await Task.Yield();
            Post8042LegacyFlowBaggage.SetBaggage("child", "2");
        }

        await ChildHelperAsync();

        Baggage.Current.Should().BeSameAs(originalDatadogBaggage);
        Baggage.Current.AsDictionary().Should().BeEquivalentTo(new Dictionary<string, string?> { ["dd"] = "1", ["child"] = "2" });

        Post8042LegacyFlowBaggage.SetCurrent(Post8042LegacyFlowBaggage.Create(new Dictionary<string, string?> { ["replaced"] = "yes" }));
        Baggage.Current.Should().BeSameAs(originalDatadogBaggage);
        Baggage.Current.AsDictionary().Should().BeEquivalentTo(new Dictionary<string, string?> { ["replaced"] = "yes" });
    }

    [Fact]
    public async Task IsolatedSafeFlow_ExceptionInTargetMethod_DoesNotSyncOrOverwriteReturnValue()
    {
        await using var tracer = CreateOpenTelemetryEnabledTracer();
        Baggage.Current = new Baggage { { "initial", "1" } };

        var getEnd = CallTargetBaggageInvoker<Post8042SafeFlowBaggage>.GetCurrentEnd;
        var state = CallTargetState.GetDefault();
        var sentinel = Post8042SafeFlowBaggage.Create(new Dictionary<string, string?> { ["sentinel"] = "kept" });
        var result = getEnd(default, sentinel, new InvalidOperationException("boom"), ref state);
        result.GetReturnValue().GetBaggage().Should().BeEquivalentTo(new Dictionary<string, string?> { ["sentinel"] = "kept" });

        var setBegin = CallTargetBaggageInvoker<Post8042SafeFlowBaggage>.SetCurrentBegin;
        var setEnd = CallTargetBaggageInvoker<Post8042SafeFlowBaggage>.SetCurrentEnd;
        var newVal = Post8042SafeFlowBaggage.Create(new Dictionary<string, string?> { ["new"] = "2" });
        var setState = setBegin(default, ref newVal);
        setEnd(default, new InvalidOperationException("boom"), ref setState);

        Baggage.Current.AsDictionary().Should().BeEquivalentTo(new Dictionary<string, string?> { ["initial"] = "1" });
    }

    private static ScopedTracer CreateOpenTelemetryEnabledTracer()
    {
        var settings = TracerSettings.Create(new Dictionary<string, object>
        {
            [ConfigurationKeys.FeatureFlags.OpenTelemetryEnabled] = true,
        });

        settings.OtelSemanticsEnabled.Should().BeFalse();

        Baggage.Current = null!;
        var tracer = TracerHelper.CreateWithFakeAgent(settings);
        Tracer.UnsafeSetTracerInstance(tracer);
        return tracer;
    }

    private readonly struct Pre8042Baggage
    {
        private static readonly IReadOnlyDictionary<string, string?> EmptyDictionary = new ReadOnlyDictionary<string, string?>(new Dictionary<string, string?>());
        private static readonly AsyncLocal<BaggageHolder?> RuntimeContextSlot = new();

        private readonly Dictionary<string, string?>? baggage;

        private Pre8042Baggage(Dictionary<string, string?>? baggage)
        {
            this.baggage = baggage;
        }

        public static int EnsureBaggageHolderCallCount { get; private set; }

        public static void Reset()
        {
            RuntimeContextSlot.Value = null;
            EnsureBaggageHolderCallCount = 0;
        }

        public static Pre8042Baggage Create(Dictionary<string, string?>? baggageItems = null)
        {
            return baggageItems is { Count: > 0 }
                ? new Pre8042Baggage(new Dictionary<string, string?>(baggageItems, StringComparer.OrdinalIgnoreCase))
                : default;
        }

        public static Pre8042Baggage GetCurrent()
        {
            var state = CallTargetBaggageInvoker<Pre8042Baggage>.GetCurrentBegin(default);
            var returnValue = RuntimeContextSlot.Value?.Baggage ?? default;
            return CallTargetBaggageInvoker<Pre8042Baggage>.GetCurrentEnd(default, returnValue, null, ref state).GetReturnValue();
        }

        public static void SetCurrent(Pre8042Baggage value)
        {
            var state = CallTargetBaggageInvoker<Pre8042Baggage>.SetCurrentBegin(default, ref value);
            EnsureBaggageHolder().Baggage = value;
            CallTargetBaggageInvoker<Pre8042Baggage>.SetCurrentEnd(default, null, ref state);
        }

        public static Pre8042Baggage SetBaggage(string key, string? value, Pre8042Baggage currentBaggage = default)
        {
            var state = CallTargetBaggageInvoker<Pre8042Baggage>.SetBaggageBegin(default, ref key, ref value, ref currentBaggage);
            var source = currentBaggage.baggage is null ? (RuntimeContextSlot.Value?.Baggage ?? default) : currentBaggage;
            var dict = new Dictionary<string, string?>(source.GetBaggage(), StringComparer.OrdinalIgnoreCase);
            if (string.IsNullOrEmpty(value))
            {
                dict.Remove(key);
            }
            else
            {
                dict[key] = value;
            }

            var updated = Create(dict);
            EnsureBaggageHolder().Baggage = updated;
            return CallTargetBaggageInvoker<Pre8042Baggage>.SetBaggageEnd(default, updated, null, ref state).GetReturnValue();
        }

        public static Pre8042Baggage SetBaggage(IEnumerable<KeyValuePair<string, string?>> items, Pre8042Baggage currentBaggage = default)
        {
            var state = CallTargetBaggageInvoker<Pre8042Baggage>.SetBaggageItemsBegin(default, ref items, ref currentBaggage);
            var source = currentBaggage.baggage is null ? (RuntimeContextSlot.Value?.Baggage ?? default) : currentBaggage;
            var dict = new Dictionary<string, string?>(source.GetBaggage(), StringComparer.OrdinalIgnoreCase);
            foreach (var kvp in items)
            {
                dict[kvp.Key] = kvp.Value;
            }

            var updated = Create(dict);
            EnsureBaggageHolder().Baggage = updated;
            return CallTargetBaggageInvoker<Pre8042Baggage>.SetBaggageItemsEnd(default, updated, null, ref state).GetReturnValue();
        }

        public static Pre8042Baggage RemoveBaggage(string key, Pre8042Baggage currentBaggage = default)
        {
            var state = CallTargetBaggageInvoker<Pre8042Baggage>.RemoveBaggageBegin(default, ref key, ref currentBaggage);
            var source = currentBaggage.baggage is null ? (RuntimeContextSlot.Value?.Baggage ?? default) : currentBaggage;
            var dict = new Dictionary<string, string?>(source.GetBaggage(), StringComparer.OrdinalIgnoreCase);
            dict.Remove(key);
            var updated = Create(dict);
            EnsureBaggageHolder().Baggage = updated;
            return CallTargetBaggageInvoker<Pre8042Baggage>.RemoveBaggageEnd(default, updated, null, ref state).GetReturnValue();
        }

        public static Pre8042Baggage ClearBaggage(Pre8042Baggage currentBaggage = default)
        {
            var state = CallTargetState.GetDefault();
            EnsureBaggageHolder().Baggage = default;
            return CallTargetBaggageInvoker<Pre8042Baggage>.ClearBaggageEnd(default, default, null, ref state).GetReturnValue();
        }

        public IReadOnlyDictionary<string, string?> GetBaggage()
            => baggage is { Count: > 0 } ? new ReadOnlyDictionary<string, string?>(baggage) : EmptyDictionary;

        private static BaggageHolder EnsureBaggageHolder()
        {
            EnsureBaggageHolderCallCount++;
            var holder = RuntimeContextSlot.Value;
            if (holder is null)
            {
                holder = new BaggageHolder();
                RuntimeContextSlot.Value = holder;
            }

            return holder;
        }

        private sealed class BaggageHolder
        {
#pragma warning disable SA1401 // Mirrors upstream OpenTelemetry.Baggage.BaggageHolder field
            public Pre8042Baggage Baggage;
#pragma warning restore SA1401
        }
    }

    private readonly struct Post8042LegacyFlowBaggage
    {
        internal static readonly bool UseSafeFlow = false;

        private static readonly IReadOnlyDictionary<string, string?> EmptyDictionary = new ReadOnlyDictionary<string, string?>(new Dictionary<string, string?>());
        private static readonly AsyncLocal<BaggageHolder?> RuntimeContextSlot = new();

        private readonly Dictionary<string, string?>? baggage;

        private Post8042LegacyFlowBaggage(Dictionary<string, string?>? baggage)
        {
            this.baggage = baggage;
        }

        public static int EnsureBaggageHolderCallCount { get; private set; }

        public static void Reset()
        {
            RuntimeContextSlot.Value = null;
            EnsureBaggageHolderCallCount = 0;
        }

        public static Post8042LegacyFlowBaggage Create(Dictionary<string, string?>? baggageItems = null)
        {
            return baggageItems is { Count: > 0 }
                ? new Post8042LegacyFlowBaggage(new Dictionary<string, string?>(baggageItems, StringComparer.OrdinalIgnoreCase))
                : default;
        }

        public static Post8042LegacyFlowBaggage GetCurrent()
        {
            var state = CallTargetBaggageInvoker<Post8042LegacyFlowBaggage>.GetCurrentBegin(default);
            var returnValue = RuntimeContextSlot.Value?.Baggage ?? default;
            return CallTargetBaggageInvoker<Post8042LegacyFlowBaggage>.GetCurrentEnd(default, returnValue, null, ref state).GetReturnValue();
        }

        public static void SetCurrent(Post8042LegacyFlowBaggage value)
        {
            var state = CallTargetBaggageInvoker<Post8042LegacyFlowBaggage>.SetCurrentBegin(default, ref value);
            EnsureBaggageHolder().Baggage = value;
            CallTargetBaggageInvoker<Post8042LegacyFlowBaggage>.SetCurrentEnd(default, null, ref state);
        }

        public static Post8042LegacyFlowBaggage SetBaggage(string key, string? value, Post8042LegacyFlowBaggage currentBaggage = default)
        {
            var state = CallTargetBaggageInvoker<Post8042LegacyFlowBaggage>.SetBaggageBegin(default, ref key, ref value, ref currentBaggage);
            var source = currentBaggage.baggage is null ? (RuntimeContextSlot.Value?.Baggage ?? default) : currentBaggage;
            var dict = new Dictionary<string, string?>(source.GetBaggage(), StringComparer.OrdinalIgnoreCase);
            if (string.IsNullOrEmpty(value))
            {
                dict.Remove(key);
            }
            else
            {
                dict[key] = value;
            }

            var updated = Create(dict);
            EnsureBaggageHolder().Baggage = updated;
            return CallTargetBaggageInvoker<Post8042LegacyFlowBaggage>.SetBaggageEnd(default, updated, null, ref state).GetReturnValue();
        }

        public IReadOnlyDictionary<string, string?> GetBaggage()
            => baggage is { Count: > 0 } ? new ReadOnlyDictionary<string, string?>(baggage) : EmptyDictionary;

        private static BaggageHolder EnsureBaggageHolder()
        {
            EnsureBaggageHolderCallCount++;
            var holder = RuntimeContextSlot.Value;
            if (holder is null)
            {
                holder = new BaggageHolder();
                RuntimeContextSlot.Value = holder;
            }

            return holder;
        }

        private sealed class BaggageHolder
        {
#pragma warning disable SA1401 // Mirrors upstream OpenTelemetry.Baggage.BaggageHolder field
            public Post8042LegacyFlowBaggage Baggage;
#pragma warning restore SA1401
        }
    }

    private readonly struct Post8042SafeFlowBaggage
    {
        public static readonly Post8042SafeFlowBaggage Empty = new([]);

        internal static readonly bool UseSafeFlow = true;

        private static readonly IReadOnlyDictionary<string, string?> EmptyDictionary = new ReadOnlyDictionary<string, string?>(new Dictionary<string, string?>());
        private static readonly AsyncLocal<BaggageHolder?> RuntimeContextSlot = new();

        private readonly Dictionary<string, string?>? baggage;

        private Post8042SafeFlowBaggage(Dictionary<string, string?>? baggage)
        {
            this.baggage = baggage;
        }

        public static int EnsureBaggageHolderCallCount { get; private set; }

        public static Baggage? LastDatadogBaggageAfterSetCurrent { get; private set; }

        public static BaggageHolder? CurrentHolder => RuntimeContextSlot.Value;

        private bool IsSpecified => baggage is not null;

        public static void Reset()
        {
            RuntimeContextSlot.Value = null;
            EnsureBaggageHolderCallCount = 0;
            LastDatadogBaggageAfterSetCurrent = null;
        }

        public static Post8042SafeFlowBaggage Create(Dictionary<string, string?>? baggageItems = null)
        {
            return baggageItems is { Count: > 0 }
                ? new Post8042SafeFlowBaggage(new Dictionary<string, string?>(baggageItems, StringComparer.OrdinalIgnoreCase))
                : Empty;
        }

        public static Post8042SafeFlowBaggage GetCurrent()
        {
            var state = CallTargetBaggageInvoker<Post8042SafeFlowBaggage>.GetCurrentBegin(default);
            var returnValue = RuntimeContextSlot.Value?.Baggage ?? Empty;
            return CallTargetBaggageInvoker<Post8042SafeFlowBaggage>.GetCurrentEnd(default, returnValue, null, ref state).GetReturnValue();
        }

        public static void SetCurrent(Post8042SafeFlowBaggage value)
        {
            var state = CallTargetBaggageInvoker<Post8042SafeFlowBaggage>.SetCurrentBegin(default, ref value);
            RuntimeContextSlot.Value = new BaggageHolder { Baggage = value };
            CallTargetBaggageInvoker<Post8042SafeFlowBaggage>.SetCurrentEnd(default, null, ref state);
            LastDatadogBaggageAfterSetCurrent = Baggage.CurrentOrDefault;
        }

        public static Post8042SafeFlowBaggage SetBaggage(string key, string? value, Post8042SafeFlowBaggage currentBaggage = default)
        {
            var state = CallTargetBaggageInvoker<Post8042SafeFlowBaggage>.SetBaggageBegin(default, ref key, ref value, ref currentBaggage);
            var source = currentBaggage.IsSpecified ? currentBaggage : GetCurrent();
            var dict = new Dictionary<string, string?>(source.GetBaggage(), StringComparer.OrdinalIgnoreCase);
            if (string.IsNullOrEmpty(value))
            {
                dict.Remove(key);
            }
            else
            {
                dict[key] = value;
            }

            var updated = Create(dict);
            SetCurrent(updated);
            return CallTargetBaggageInvoker<Post8042SafeFlowBaggage>.SetBaggageEnd(default, updated, null, ref state).GetReturnValue();
        }

        public static Post8042SafeFlowBaggage SetBaggage(IEnumerable<KeyValuePair<string, string?>> items, Post8042SafeFlowBaggage currentBaggage = default)
        {
            var state = CallTargetBaggageInvoker<Post8042SafeFlowBaggage>.SetBaggageItemsBegin(default, ref items, ref currentBaggage);
            var source = currentBaggage.IsSpecified ? currentBaggage : GetCurrent();
            var dict = new Dictionary<string, string?>(source.GetBaggage(), StringComparer.OrdinalIgnoreCase);
            foreach (var kvp in items)
            {
                dict[kvp.Key] = kvp.Value;
            }

            var updated = Create(dict);
            SetCurrent(updated);
            return CallTargetBaggageInvoker<Post8042SafeFlowBaggage>.SetBaggageItemsEnd(default, updated, null, ref state).GetReturnValue();
        }

        public static Post8042SafeFlowBaggage RemoveBaggage(string key, Post8042SafeFlowBaggage currentBaggage = default)
        {
            var state = CallTargetBaggageInvoker<Post8042SafeFlowBaggage>.RemoveBaggageBegin(default, ref key, ref currentBaggage);
            var source = currentBaggage.IsSpecified ? currentBaggage : GetCurrent();
            var dict = new Dictionary<string, string?>(source.GetBaggage(), StringComparer.OrdinalIgnoreCase);
            dict.Remove(key);
            var updated = Create(dict);
            SetCurrent(updated);
            return CallTargetBaggageInvoker<Post8042SafeFlowBaggage>.RemoveBaggageEnd(default, updated, null, ref state).GetReturnValue();
        }

        public static Post8042SafeFlowBaggage ClearBaggage(Post8042SafeFlowBaggage currentBaggage = default)
        {
            var state = CallTargetState.GetDefault();
            SetCurrent(Empty);
            return CallTargetBaggageInvoker<Post8042SafeFlowBaggage>.ClearBaggageEnd(default, Empty, null, ref state).GetReturnValue();
        }

        public IReadOnlyDictionary<string, string?> GetBaggage()
            => baggage is { Count: > 0 } ? new ReadOnlyDictionary<string, string?>(baggage) : EmptyDictionary;

        private static BaggageHolder EnsureBaggageHolder()
        {
            EnsureBaggageHolderCallCount++;
            var holder = RuntimeContextSlot.Value;
            if (holder is null)
            {
                holder = new BaggageHolder();
                RuntimeContextSlot.Value = holder;
            }

            return holder;
        }

        internal sealed class BaggageHolder
        {
#pragma warning disable SA1401 // Mirrors upstream OpenTelemetry.Baggage.BaggageHolder field
            public Post8042SafeFlowBaggage Baggage;
#pragma warning restore SA1401
        }
    }

    private readonly struct FutureIsolatedBaggage
    {
        // Deliberately has neither UseSafeFlow nor EnsureBaggageHolder nor a private "baggage" field.
        public static readonly FutureIsolatedBaggage Empty = new([]);

        private static readonly IReadOnlyDictionary<string, string?> EmptyDictionary = new ReadOnlyDictionary<string, string?>(new Dictionary<string, string?>());
        private static readonly AsyncLocal<FutureIsolatedBaggage> RuntimeContextSlot = new();

        private readonly Dictionary<string, string?>? _items;

        private FutureIsolatedBaggage(Dictionary<string, string?>? items)
        {
            _items = items;
        }

        public static Baggage? LastDatadogBaggageAfterSetCurrent { get; private set; }

        private bool IsSpecified => _items is not null;

        public static void Reset()
        {
            RuntimeContextSlot.Value = default;
            LastDatadogBaggageAfterSetCurrent = null;
        }

        public static FutureIsolatedBaggage Create(Dictionary<string, string?>? baggageItems = null)
        {
            return baggageItems is { Count: > 0 }
                ? new FutureIsolatedBaggage(new Dictionary<string, string?>(baggageItems, StringComparer.OrdinalIgnoreCase))
                : Empty;
        }

        public static FutureIsolatedBaggage GetCurrent()
        {
            var state = CallTargetBaggageInvoker<FutureIsolatedBaggage>.GetCurrentBegin(default);
            var returnValue = RuntimeContextSlot.Value;
            return CallTargetBaggageInvoker<FutureIsolatedBaggage>.GetCurrentEnd(default, returnValue, null, ref state).GetReturnValue();
        }

        public static void SetCurrent(FutureIsolatedBaggage value)
        {
            var state = CallTargetBaggageInvoker<FutureIsolatedBaggage>.SetCurrentBegin(default, ref value);
            RuntimeContextSlot.Value = value;
            CallTargetBaggageInvoker<FutureIsolatedBaggage>.SetCurrentEnd(default, null, ref state);
            LastDatadogBaggageAfterSetCurrent = Baggage.CurrentOrDefault;
        }

        public static FutureIsolatedBaggage SetBaggage(string key, string? value, FutureIsolatedBaggage currentBaggage = default)
        {
            var state = CallTargetBaggageInvoker<FutureIsolatedBaggage>.SetBaggageBegin(default, ref key, ref value, ref currentBaggage);
            var source = currentBaggage.IsSpecified ? currentBaggage : GetCurrent();
            var dict = new Dictionary<string, string?>(source.GetBaggage(), StringComparer.OrdinalIgnoreCase);
            if (string.IsNullOrEmpty(value))
            {
                dict.Remove(key);
            }
            else
            {
                dict[key] = value;
            }

            var updated = Create(dict);
            SetCurrent(updated);
            return CallTargetBaggageInvoker<FutureIsolatedBaggage>.SetBaggageEnd(default, updated, null, ref state).GetReturnValue();
        }

        public static FutureIsolatedBaggage RemoveBaggage(string key, FutureIsolatedBaggage currentBaggage = default)
        {
            var state = CallTargetBaggageInvoker<FutureIsolatedBaggage>.RemoveBaggageBegin(default, ref key, ref currentBaggage);
            var source = currentBaggage.IsSpecified ? currentBaggage : GetCurrent();
            var dict = new Dictionary<string, string?>(source.GetBaggage(), StringComparer.OrdinalIgnoreCase);
            dict.Remove(key);
            var updated = Create(dict);
            SetCurrent(updated);
            return CallTargetBaggageInvoker<FutureIsolatedBaggage>.RemoveBaggageEnd(default, updated, null, ref state).GetReturnValue();
        }

        public static FutureIsolatedBaggage ClearBaggage(FutureIsolatedBaggage currentBaggage = default)
        {
            var state = CallTargetState.GetDefault();
            SetCurrent(Empty);
            return CallTargetBaggageInvoker<FutureIsolatedBaggage>.ClearBaggageEnd(default, Empty, null, ref state).GetReturnValue();
        }

        public IReadOnlyDictionary<string, string?> GetBaggage()
            => _items is { Count: > 0 } ? new ReadOnlyDictionary<string, string?>(_items) : EmptyDictionary;
    }

    private static class CallTargetBaggageInvoker<TBaggage>
        where TBaggage : struct
    {
        public static readonly GetCurrentBeginDelegate GetCurrentBegin =
            (GetCurrentBeginDelegate)IntegrationMapper.CreateBeginMethodDelegate(
                typeof(OTelBaggage_GetCurrentIntegration),
                typeof(TBaggage),
                Type.EmptyTypes)!.CreateDelegate(typeof(GetCurrentBeginDelegate));

        public static readonly GetCurrentEndDelegate GetCurrentEnd =
            (GetCurrentEndDelegate)IntegrationMapper.CreateEndMethodDelegate(
                typeof(OTelBaggage_GetCurrentIntegration),
                typeof(TBaggage),
                typeof(TBaggage))!.CreateDelegate(typeof(GetCurrentEndDelegate));

        public static readonly SetCurrentBeginDelegate SetCurrentBegin =
            (SetCurrentBeginDelegate)IntegrationMapper.CreateBeginMethodDelegate(
                typeof(OTelBaggage_SetCurrentIntegration),
                typeof(TBaggage),
                [typeof(TBaggage).MakeByRefType()])!.CreateDelegate(typeof(SetCurrentBeginDelegate));

        public static readonly SetCurrentEndDelegate SetCurrentEnd =
            (SetCurrentEndDelegate)IntegrationMapper.CreateEndMethodDelegate(
                typeof(OTelBaggage_SetCurrentIntegration),
                typeof(TBaggage))!.CreateDelegate(typeof(SetCurrentEndDelegate));

        public static readonly SetBaggageBeginDelegate SetBaggageBegin =
            (SetBaggageBeginDelegate)IntegrationMapper.CreateBeginMethodDelegate(
                typeof(OTelBaggage_SetBaggageIntegration),
                typeof(TBaggage),
                [typeof(string).MakeByRefType(), typeof(string).MakeByRefType(), typeof(TBaggage).MakeByRefType()])!.CreateDelegate(typeof(SetBaggageBeginDelegate));

        public static readonly EndWithReturnDelegate SetBaggageEnd =
            (EndWithReturnDelegate)IntegrationMapper.CreateEndMethodDelegate(
                typeof(OTelBaggage_SetBaggageIntegration),
                typeof(TBaggage),
                typeof(TBaggage))!.CreateDelegate(typeof(EndWithReturnDelegate));

        public static readonly SetBaggageItemsBeginDelegate SetBaggageItemsBegin =
            (SetBaggageItemsBeginDelegate)IntegrationMapper.CreateBeginMethodDelegate(
                typeof(OTelBaggage_SetBaggageItemsIntegration),
                typeof(TBaggage),
                [typeof(IEnumerable<KeyValuePair<string, string?>>).MakeByRefType(), typeof(TBaggage).MakeByRefType()])!.CreateDelegate(typeof(SetBaggageItemsBeginDelegate));

        public static readonly EndWithReturnDelegate SetBaggageItemsEnd =
            (EndWithReturnDelegate)IntegrationMapper.CreateEndMethodDelegate(
                typeof(OTelBaggage_SetBaggageItemsIntegration),
                typeof(TBaggage),
                typeof(TBaggage))!.CreateDelegate(typeof(EndWithReturnDelegate));

        public static readonly RemoveBaggageBeginDelegate RemoveBaggageBegin =
            (RemoveBaggageBeginDelegate)IntegrationMapper.CreateBeginMethodDelegate(
                typeof(OTelBaggage_RemoveBaggageIntegration),
                typeof(TBaggage),
                [typeof(string).MakeByRefType(), typeof(TBaggage).MakeByRefType()])!.CreateDelegate(typeof(RemoveBaggageBeginDelegate));

        public static readonly EndWithReturnDelegate RemoveBaggageEnd =
            (EndWithReturnDelegate)IntegrationMapper.CreateEndMethodDelegate(
                typeof(OTelBaggage_RemoveBaggageIntegration),
                typeof(TBaggage),
                typeof(TBaggage))!.CreateDelegate(typeof(EndWithReturnDelegate));

        public static readonly EndWithReturnDelegate ClearBaggageEnd =
            (EndWithReturnDelegate)IntegrationMapper.CreateEndMethodDelegate(
                typeof(OTelBaggage_ClearBaggageIntegration),
                typeof(TBaggage),
                typeof(TBaggage))!.CreateDelegate(typeof(EndWithReturnDelegate));

        public delegate CallTargetState GetCurrentBeginDelegate(TBaggage instance);

        public delegate CallTargetReturn<TBaggage> GetCurrentEndDelegate(TBaggage instance, TBaggage returnValue, Exception? exception, ref CallTargetState state);

        public delegate CallTargetState SetCurrentBeginDelegate(TBaggage instance, ref TBaggage value);

        public delegate CallTargetReturn SetCurrentEndDelegate(TBaggage instance, Exception? exception, ref CallTargetState state);

        public delegate CallTargetState SetBaggageBeginDelegate(TBaggage instance, ref string key, ref string? value, ref TBaggage currentBaggage);

        public delegate CallTargetReturn<TBaggage> EndWithReturnDelegate(TBaggage instance, TBaggage returnValue, Exception? exception, ref CallTargetState state);

        public delegate CallTargetState SetBaggageItemsBeginDelegate(TBaggage instance, ref IEnumerable<KeyValuePair<string, string?>> items, ref TBaggage currentBaggage);

        public delegate CallTargetState RemoveBaggageBeginDelegate(TBaggage instance, ref string key, ref TBaggage currentBaggage);
    }
}
