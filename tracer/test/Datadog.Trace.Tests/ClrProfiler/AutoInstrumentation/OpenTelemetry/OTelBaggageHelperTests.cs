// <copyright file="OTelBaggageHelperTests.cs" company="Datadog">
// Unless explicitly stated otherwise all files in this repository are licensed under the Apache 2 License.
// This product includes software developed at Datadog (https://www.datadoghq.com/). Copyright 2017 Datadog, Inc.
// </copyright>

#nullable enable

#pragma warning disable SA1402 // File may only contain a single type
using System.Collections.Generic;
using Datadog.Trace.ClrProfiler.AutoInstrumentation.OpenTelemetry;
using Datadog.Trace.TestHelpers;
using FluentAssertions;
using Xunit;

namespace Datadog.Trace.Tests.ClrProfiler.AutoInstrumentation.OpenTelemetry
{
    // These stubs mimic the shapes of OpenTelemetry.Baggage that OTelBaggageHelper has to tell apart.
    // They are structs because OpenTelemetry.Baggage is a struct, and the detection duck-casts default(TBaggage).

    /// <summary>
    /// OpenTelemetry.Api 1.22.0-rc.1 and later, running in isolated safe flow.
    /// EnsureBaggageHolder still exists in those versions, so this also covers UseSafeFlow taking precedence.
    /// </summary>
    public struct SafeFlowBaggageStub
    {
        public static readonly bool UseSafeFlow = true;

        public static object EnsureBaggageHolder() => new();
    }

    /// <summary>
    /// OpenTelemetry.Api 1.22.0-rc.1 and later with the AllowUnsafeLegacyFlow AppContext switch enabled.
    /// </summary>
    public struct LegacyFlowBaggageStub
    {
        public static readonly bool UseSafeFlow = false;

        public static object EnsureBaggageHolder() => new();
    }

    /// <summary>
    /// Mirrors OpenTelemetry.Baggage as it was before 1.22.0-rc.1: no safe flow switch, so always legacy
    /// shared flow, with the member shapes OTelBaggageHelper duck-types against — a private "baggage"
    /// dictionary field, a public static Create factory, a private static EnsureBaggageHolder, and a
    /// holder whose public Baggage field is the shared source of truth.
    /// The real type keeps its holder in a RuntimeContext slot; a static field is enough here.
    /// https://github.com/open-telemetry/opentelemetry-dotnet/blob/db429bf642c1a2c2f71b49f88d63e0a661018298/src/OpenTelemetry.Api/Baggage.cs#L16
    /// </summary>
    public readonly struct PreSafeFlowBaggageStub
    {
        private static readonly Dictionary<string, string> EmptyBaggage = new();

        private static BaggageHolder? holder;

        private readonly Dictionary<string, string>? baggage;

        private PreSafeFlowBaggageStub(Dictionary<string, string>? baggage)
        {
            this.baggage = baggage;
        }

        /// <summary>
        /// Gets the baggage currently in the shared holder, which is what the tracer writes through.
        /// </summary>
        internal static IReadOnlyDictionary<string, string> HolderBaggage => holder is null ? EmptyBaggage : holder.Baggage.GetBaggage();

        public static PreSafeFlowBaggageStub Create(Dictionary<string, string>? baggageItems = null)
            => new(baggageItems is { Count: > 0 } ? new Dictionary<string, string>(baggageItems) : null);

        public IReadOnlyDictionary<string, string> GetBaggage() => this.baggage ?? EmptyBaggage;

        internal static void ResetHolder() => holder = null;

        private static BaggageHolder EnsureBaggageHolder() => holder ??= new BaggageHolder();

        private class BaggageHolder
        {
            // Only ever assigned through duck typing, which the compiler cannot see.
#pragma warning disable CS0649
            public PreSafeFlowBaggageStub Baggage;
#pragma warning restore CS0649
        }
    }

    /// <summary>
    /// A future OpenTelemetry.Api that has dropped the legacy shared flow entirely.
    /// </summary>
    public struct FutureBaggageStub
    {
    }

    [Collection(nameof(BaggageTestCollection))]
    [BaggageRestorer]
    public class OTelBaggageHelperTests
    {
        public OTelBaggageHelperTests()
        {
            Datadog.Trace.Baggage.Current = new Datadog.Trace.Baggage();
            PreSafeFlowBaggageStub.ResetHolder();
        }

        [Fact]
        public void UseSafeFlow_WhenSwitchIsTrue_IsSafeFlow()
        {
            OTelBaggageHelper<SafeFlowBaggageStub>.UseSafeFlow.Should().BeTrue();
        }

        [Fact]
        public void UseSafeFlow_WhenSwitchIsFalse_IsLegacyFlow()
        {
            OTelBaggageHelper<LegacyFlowBaggageStub>.UseSafeFlow.Should().BeFalse();
        }

        [Fact]
        public void UseSafeFlow_WhenOnlyEnsureBaggageHolderExists_IsLegacyFlow()
        {
            OTelBaggageHelper<PreSafeFlowBaggageStub>.UseSafeFlow.Should().BeFalse();
        }

        [Fact]
        public void UseSafeFlow_WhenNeitherMemberExists_IsSafeFlow()
        {
            OTelBaggageHelper<FutureBaggageStub>.UseSafeFlow.Should().BeTrue();
        }

        [Fact]
        public void CreateBaggage_WhenThereIsNoCreateFactory_IsNull()
        {
            OTelBaggageHelper<FutureBaggageStub>.CreateBaggage.Should().BeNull();
        }

        [Fact]
        public void SyncToOTelBaggageHolder_InSafeFlow_DoesNothing()
        {
            // There is no holder to update in safe flow, so this must be a quiet no-op rather than a throw.
            OTelBaggageHelper<SafeFlowBaggageStub>.SyncToOTelBaggageHolder();
            OTelBaggageHelper<SafeFlowBaggageStub>.SyncToOTelBaggageHolder(default(SafeFlowBaggageStub));
        }

        [Fact]
        public void SyncToOTelBaggageHolder_InLegacyFlow_WritesDatadogBaggageIntoTheHolder()
        {
            Datadog.Trace.Baggage.Current.AddOrReplace("key1", "value1");
            Datadog.Trace.Baggage.Current.AddOrReplace("key2", "value2");

            OTelBaggageHelper<PreSafeFlowBaggageStub>.SyncToOTelBaggageHolder();

            PreSafeFlowBaggageStub.HolderBaggage.Should().BeEquivalentTo(
                new Dictionary<string, string> { ["key1"] = "value1", ["key2"] = "value2" });
        }

        [Fact]
        public void SyncToOTelBaggageHolder_InLegacyFlowWithTheDefaultInstance_WritesDatadogBaggageIntoTheHolder()
        {
            // A default instance has a null backing dictionary, which is when OpenTelemetry reads the shared holder.
            Datadog.Trace.Baggage.Current.AddOrReplace("key1", "value1");

            OTelBaggageHelper<PreSafeFlowBaggageStub>.SyncToOTelBaggageHolder(default(PreSafeFlowBaggageStub));

            PreSafeFlowBaggageStub.HolderBaggage.Should().BeEquivalentTo(
                new Dictionary<string, string> { ["key1"] = "value1" });
        }

        [Fact]
        public void SyncToOTelBaggageHolder_InLegacyFlowWithAnExplicitInstance_LeavesTheHolderAlone()
        {
            // The caller supplied its own baggage, so OpenTelemetry will not consult the holder.
            Datadog.Trace.Baggage.Current.AddOrReplace("key1", "value1");

            OTelBaggageHelper<PreSafeFlowBaggageStub>.SyncToOTelBaggageHolder(
                PreSafeFlowBaggageStub.Create(new Dictionary<string, string> { ["explicit"] = "1" }));

            PreSafeFlowBaggageStub.HolderBaggage.Should().BeEmpty();
        }

        [Fact]
        public void SyncFromOTelBaggage_InSafeFlow_ReplacesCurrent()
        {
            var original = Datadog.Trace.Baggage.Current;
            original.AddOrReplace("replaced", "1");

            OTelBaggageHelper<SafeFlowBaggageStub>.SyncFromOTelBaggage(new Dictionary<string, string?> { ["from-otel"] = "2" });

            Datadog.Trace.Baggage.Current.Should().NotBeSameAs(original);
            Datadog.Trace.Baggage.Current.Should().BeEquivalentTo(new Dictionary<string, string?> { ["from-otel"] = "2" });

            // the replaced instance is untouched, which is what keeps child-context writes from leaking to the parent
            original.Should().BeEquivalentTo(new Dictionary<string, string?> { ["replaced"] = "1" });
        }

        [Fact]
        public void SyncFromOTelBaggage_InSafeFlowWithNoItems_ReplacesCurrentWithEmpty()
        {
            var original = Datadog.Trace.Baggage.Current;
            original.AddOrReplace("replaced", "1");

            OTelBaggageHelper<SafeFlowBaggageStub>.SyncFromOTelBaggage(null);

            Datadog.Trace.Baggage.Current.Should().NotBeSameAs(original);
            Datadog.Trace.Baggage.Current.Count.Should().Be(0);
        }

        [Fact]
        public void SyncFromOTelBaggage_InLegacyFlow_MutatesCurrentInPlace()
        {
            var original = Datadog.Trace.Baggage.Current;
            original.AddOrReplace("removed", "1");

            OTelBaggageHelper<LegacyFlowBaggageStub>.SyncFromOTelBaggage(new Dictionary<string, string?> { ["from-otel"] = "2" });

            Datadog.Trace.Baggage.Current.Should().BeSameAs(original);
            original.Should().BeEquivalentTo(new Dictionary<string, string?> { ["from-otel"] = "2" });
        }

        [Fact]
        public void SyncFromOTelBaggage_InLegacyFlowWithNoItems_ClearsCurrentInPlace()
        {
            var original = Datadog.Trace.Baggage.Current;
            original.AddOrReplace("removed", "1");

            OTelBaggageHelper<LegacyFlowBaggageStub>.SyncFromOTelBaggage(null);

            Datadog.Trace.Baggage.Current.Should().BeSameAs(original);
            original.Count.Should().Be(0);
        }
    }
}
