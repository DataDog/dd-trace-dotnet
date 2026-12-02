// <copyright file="AmbientBaggageProxyTests.cs" company="Datadog">
// Unless explicitly stated otherwise all files in this repository are licensed under the Apache 2 License.
// This product includes software developed at Datadog (https://www.datadoghq.com/). Copyright 2017 Datadog, Inc.
// </copyright>

#nullable enable

using System;
using System.Collections;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Datadog.Trace.ClrProfiler.AutoInstrumentation.ManualInstrumentation.Baggage;
using Datadog.Trace.ClrProfiler.AutoInstrumentation.OpenTelemetry;
using Datadog.Trace.ClrProfiler.CallTarget;
using Datadog.Trace.ClrProfiler.CallTarget.Handlers;
using Datadog.Trace.Configuration;
using Datadog.Trace.TestHelpers;
using Datadog.Trace.TestHelpers.TestTracer;
using FluentAssertions;
using Xunit;
using TraceBaggage = Datadog.Trace.Baggage;

namespace Datadog.Trace.Tests.ClrProfiler.AutoInstrumentation.ManualInstrumentation.Baggage;

[Collection(nameof(BaggageTestCollection))]
[BaggageRestorer]
[TracerRestorer]
public class AmbientBaggageProxyTests
{
    private delegate CallTargetReturn<IDictionary<string, string?>?> GetCurrentEndDelegate(object? instance, IDictionary<string, string?>? returnValue, Exception? exception, ref CallTargetState state);

    private delegate CallTargetState SetCurrentBeginDelegate(object? instance, ref IDictionary<string, string?>? value);

    [Fact]
    public void ManualBaggageIntegrations_ReturnSingletonProxyAndHandleSetterInputs()
    {
        TraceBaggage.Current = null!;

        var getEnd = (GetCurrentEndDelegate)IntegrationMapper.CreateEndMethodDelegate(
            typeof(Baggage_GetCurrent_Integration),
            typeof(object),
            typeof(IDictionary<string, string?>))!.CreateDelegate(typeof(GetCurrentEndDelegate));

        var setBegin = (SetCurrentBeginDelegate)IntegrationMapper.CreateBeginMethodDelegate(
            typeof(Baggage_SetCurrent_Integration),
            typeof(object),
            [typeof(IDictionary<string, string?>).MakeByRefType()])!.CreateDelegate(typeof(SetCurrentBeginDelegate));

        var state = CallTargetState.GetDefault();
        var returned = getEnd(null, null, null, ref state).GetReturnValue();
        returned.Should().BeSameAs(AmbientBaggageProxy.Instance);
        TraceBaggage.CurrentOrDefault.Should().BeNull();

        // Set from Dictionary copies items so later dictionary mutation does not leak.
        var backingDict = new Dictionary<string, string?> { ["a"] = "1" };
        IDictionary<string, string?>? dict = backingDict;
        setBegin(null, ref dict);
        backingDict["a"] = "mutated";
        returned!["a"].Should().Be("1");

        // Self-assignment with AmbientBaggageProxy is a safe no-op that preserves the underlying TraceBaggage instance.
        var beforeSelfAssign = TraceBaggage.CurrentOrDefault;
        IDictionary<string, string?>? proxyRef = AmbientBaggageProxy.Instance;
        setBegin(null, ref proxyRef);
        TraceBaggage.CurrentOrDefault.Should().BeSameAs(beforeSelfAssign);

        // Set from TraceBaggage clones it so external mutation does not affect ambient baggage.
        var externalBaggage = new TraceBaggage { { "b", "2" } };
        IDictionary<string, string?>? externalRef = externalBaggage;
        setBegin(null, ref externalRef);
        externalBaggage["b"] = "changed";
        returned["b"].Should().Be("2");
        TraceBaggage.CurrentOrDefault.Should().NotBeSameAs(externalBaggage);

        // Set to null replaces with a fresh empty baggage instance.
        var beforeNull = TraceBaggage.CurrentOrDefault;
        IDictionary<string, string?>? nullRef = null;
        setBegin(null, ref nullRef);
        returned.Count.Should().Be(0);
        TraceBaggage.CurrentOrDefault.Should().NotBeSameAs(beforeNull);
        beforeNull!["b"].Should().Be("2");
    }

    [Fact]
    public void DictionaryOperations_WorkNormallyWithinSameExecutionContext()
    {
        TraceBaggage.Current = null!;

        IDictionary<string, string?> proxy = AmbientBaggageProxy.Instance;

        // Reads when empty do not initialize ambient storage.
        proxy.Count.Should().Be(0);
        proxy.IsReadOnly.Should().BeFalse();
        proxy.Keys.Should().BeEmpty();
        proxy.Values.Should().BeEmpty();
        proxy.ContainsKey("missing").Should().BeFalse();
        proxy.TryGetValue("missing", out var missingValue).Should().BeFalse();
        missingValue.Should().BeNull();
        proxy.Contains(new KeyValuePair<string, string?>("missing", "v")).Should().BeFalse();
        proxy.ToArray().Should().BeEmpty();
        ((IEnumerable)proxy).Cast<object>().Should().BeEmpty();
        FluentActions.Invoking(() => _ = proxy["missing"]).Should().Throw<KeyNotFoundException>();
        TraceBaggage.CurrentOrDefault.Should().BeNull();

        // CopyTo validation parity when empty.
        FluentActions.Invoking(() => proxy.CopyTo(null!, 0)).Should().Throw<ArgumentNullException>();
        FluentActions.Invoking(() => proxy.CopyTo(new KeyValuePair<string, string?>[1], -1)).Should().Throw<ArgumentOutOfRangeException>();
        FluentActions.Invoking(() => proxy.CopyTo(new KeyValuePair<string, string?>[1], 1)).Should().Throw<ArgumentOutOfRangeException>();

        // Remove and Clear on empty/missing do not allocate; null key throws ArgumentNullException.
        FluentActions.Invoking(() => proxy.Remove(null!)).Should().Throw<ArgumentNullException>();
        FluentActions.Invoking(() => proxy.Remove(new KeyValuePair<string, string?>(null!, "v"))).Should().Throw<ArgumentNullException>();
        proxy.Remove("missing").Should().BeFalse();
        proxy.Remove(new KeyValuePair<string, string?>("missing", "v")).Should().BeFalse();
        proxy.Clear();
        TraceBaggage.CurrentOrDefault.Should().BeNull();

        // Holding the proxy reference across writes sees all updates in the same context.
        proxy["k1"] = "v1";
        proxy.Add("k2", "v2");
        proxy.Add(new KeyValuePair<string, string?>("k3", "v3"));
        proxy["k1"] = "v1-updated";

        proxy.Count.Should().Be(3);
        proxy["k1"].Should().Be("v1-updated");
        proxy.TryGetValue("k2", out var v2).Should().BeTrue();
        v2.Should().Be("v2");
        proxy.ContainsKey("k3").Should().BeTrue();
        proxy.Contains(new KeyValuePair<string, string?>("k3", "v3")).Should().BeTrue();
        proxy.Keys.Should().BeEquivalentTo("k1", "k2", "k3");
        proxy.Values.Should().BeEquivalentTo("v1-updated", "v2", "v3");

        // Duplicate Add throws without mutating ambient baggage.
        var beforeDuplicateAdd = TraceBaggage.CurrentOrDefault;
        FluentActions.Invoking(() => proxy.Add("k1", "dup")).Should().Throw<ArgumentException>();
        TraceBaggage.CurrentOrDefault.Should().BeSameAs(beforeDuplicateAdd);
        proxy["k1"].Should().Be("v1-updated");

        // CopyTo copies all items.
        var destination = new KeyValuePair<string, string?>[3];
        proxy.CopyTo(destination, 0);
        KeyValuePair<string, string?>[] expected =
        [
            new("k1", "v1-updated"),
            new("k2", "v2"),
            new("k3", "v3"),
        ];
        destination.Should().BeEquivalentTo(expected);

        // Remove by key and by KeyValuePair (null key, non-matching value, and matching value).
        FluentActions.Invoking(() => proxy.Remove(new KeyValuePair<string, string?>(null!, "v2"))).Should().Throw<ArgumentNullException>();
        proxy.Remove(new KeyValuePair<string, string?>("k2", "wrong")).Should().BeFalse();
        proxy.Remove(new KeyValuePair<string, string?>("k2", "v2")).Should().BeTrue();
        proxy.Remove("k3").Should().BeTrue();
        proxy.Remove("missing").Should().BeFalse();
        proxy.Count.Should().Be(1);
        proxy["k1"].Should().Be("v1-updated");

        // Clear replaces with empty without mutating prior instance.
        var beforeClear = TraceBaggage.CurrentOrDefault;
        proxy.Clear();
        proxy.Count.Should().Be(0);
        beforeClear!["k1"].Should().Be("v1-updated");
    }

    [Fact]
    public async Task AllMutators_IsolateAwaitedAsyncHelpersAndForkedTasks()
    {
        TraceBaggage.Current = null!;
        IDictionary<string, string?> proxy = AmbientBaggageProxy.Instance;

        proxy["parent"] = "1";
        proxy["shared"] = "orig";

        async Task MutateIndexerAsync()
        {
            await Task.Yield();
            proxy["parent"].Should().Be("1");
            proxy["shared"] = "child-overwrite";
            proxy["child-indexer"] = "2";
            proxy["shared"].Should().Be("child-overwrite");
            proxy["child-indexer"].Should().Be("2");
        }

        async Task MutateAddAsync()
        {
            await Task.Yield();
            proxy.Add("child-add", "3");
            proxy.Add(new KeyValuePair<string, string?>("child-kvp", "4"));
            proxy.Count.Should().Be(4);
        }

        async Task MutateRemoveAsync()
        {
            await Task.Yield();
            proxy.Remove("parent").Should().BeTrue();
            proxy.Remove(new KeyValuePair<string, string?>("shared", "orig")).Should().BeTrue();
            proxy.Count.Should().Be(0);
        }

        async Task MutateClearAsync()
        {
            await Task.Yield();
            proxy.Clear();
            proxy.Count.Should().Be(0);
        }

        async Task MutateSetterAsync()
        {
            await Task.Yield();
            IDictionary<string, string?>? replacement = new Dictionary<string, string?> { ["replaced"] = "yes" };
            Baggage_SetCurrent_Integration.OnMethodBegin<object>(ref replacement);
            proxy.Count.Should().Be(1);
            proxy["replaced"].Should().Be("yes");
        }

        await MutateIndexerAsync();
        await MutateAddAsync();
        await MutateRemoveAsync();
        await MutateClearAsync();
        await MutateSetterAsync();

        // None of the awaited async helpers leaked back into the parent context.
        proxy.Should().BeEquivalentTo(new Dictionary<string, string?>
        {
            ["parent"] = "1",
            ["shared"] = "orig",
        });

        // Forked tasks inherit pre-fork parent state, stay isolated from post-fork parent updates, and stay isolated from siblings.
        var parentUpdated = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var task1Ready = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var task2Ready = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var task1Mutated = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);

        var task1 = Task.Run(async () =>
        {
            task1Ready.TrySetResult(true);
            try
            {
                await parentUpdated.Task;

                proxy.Should().BeEquivalentTo(new Dictionary<string, string?>
                {
                    ["parent"] = "1",
                    ["shared"] = "orig",
                });

                proxy["sibling"] = "from-task1";
                proxy["sibling"].Should().Be("from-task1");
                task1Mutated.TrySetResult(true);
            }
            catch (Exception ex)
            {
                task1Mutated.TrySetException(ex);
                throw;
            }
        });

        var task2 = Task.Run(async () =>
        {
            task2Ready.TrySetResult(true);
            await task1Mutated.Task;

            proxy.Should().BeEquivalentTo(new Dictionary<string, string?>
            {
                ["parent"] = "1",
                ["shared"] = "orig",
            });

            proxy["sibling"] = "from-task2";
            proxy["sibling"].Should().Be("from-task2");
        });

        try
        {
            await Task.WhenAll(task1Ready.Task, task2Ready.Task);
            proxy["after-fork"] = "parent-only";
            parentUpdated.TrySetResult(true);
        }
        catch (Exception ex)
        {
            parentUpdated.TrySetException(ex);
            throw;
        }

        await Task.WhenAll(task1, task2);

        proxy.Should().BeEquivalentTo(new Dictionary<string, string?>
        {
            ["parent"] = "1",
            ["shared"] = "orig",
            ["after-fork"] = "parent-only",
        });
    }

    [Fact]
    public async Task InteropsWithOTelIsolatedSafeFlowAcrossAsyncContexts()
    {
        TraceBaggage.Current = null!;
        var settings = TracerSettings.Create(new Dictionary<string, object>
        {
            [ConfigurationKeys.FeatureFlags.OpenTelemetryEnabled] = true,
        });

        await using var tracer = TracerHelper.CreateWithFakeAgent(settings);
        Tracer.UnsafeSetTracerInstance(tracer);

        IDictionary<string, string?> manualProxy = AmbientBaggageProxy.Instance;
        manualProxy["parent"] = "1";

        static SafeFlowOTelBaggage ReadOTelCurrent()
        {
            var state = OTelBaggage_GetCurrentIntegration.OnMethodBegin<SafeFlowOTelBaggage>(default);
            return OTelBaggage_GetCurrentIntegration.OnMethodEnd<SafeFlowOTelBaggage, SafeFlowOTelBaggage>(default, SafeFlowOTelBaggage.Empty, null, in state).GetReturnValue();
        }

        ReadOTelCurrent().GetBaggage().Should().BeEquivalentTo(new Dictionary<string, string?> { ["parent"] = "1" });

        async Task ChildUpdateViaManualProxyAsync()
        {
            await Task.Yield();
            manualProxy["child"] = "2";
            ReadOTelCurrent().GetBaggage().Should().BeEquivalentTo(new Dictionary<string, string?>
            {
                ["parent"] = "1",
                ["child"] = "2",
            });
        }

        await ChildUpdateViaManualProxyAsync();

        // Parent OTel and manual views remain unaffected by child's AmbientBaggageProxy mutation.
        ReadOTelCurrent().GetBaggage().Should().BeEquivalentTo(new Dictionary<string, string?> { ["parent"] = "1" });
        manualProxy.Should().BeEquivalentTo(new Dictionary<string, string?> { ["parent"] = "1" });
    }

    private readonly struct SafeFlowOTelBaggage
    {
        public static readonly SafeFlowOTelBaggage Empty = new([]);

        internal static readonly bool UseSafeFlow = true;

        private static readonly IReadOnlyDictionary<string, string?> EmptyDictionary = new ReadOnlyDictionary<string, string?>(new Dictionary<string, string?>());

        private readonly Dictionary<string, string?>? _items;

        private SafeFlowOTelBaggage(Dictionary<string, string?>? items)
        {
            _items = items;
        }

        public static SafeFlowOTelBaggage Create(Dictionary<string, string?>? baggageItems = null)
            => baggageItems is { Count: > 0 } ? new SafeFlowOTelBaggage(baggageItems) : Empty;

        public IReadOnlyDictionary<string, string?> GetBaggage()
            => _items is { Count: > 0 } ? new ReadOnlyDictionary<string, string?>(_items) : EmptyDictionary;
    }
}
