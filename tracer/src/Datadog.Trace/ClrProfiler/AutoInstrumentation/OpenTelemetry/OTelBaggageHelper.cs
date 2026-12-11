// <copyright file="OTelBaggageHelper.cs" company="Datadog">
// Unless explicitly stated otherwise all files in this repository are licensed under the Apache 2 License.
// This product includes software developed at Datadog (https://www.datadoghq.com/). Copyright 2017 Datadog, Inc.
// </copyright>

#nullable enable

using System;
using System.Collections.Generic;
using System.Reflection;
using Datadog.Trace.DuckTyping;

namespace Datadog.Trace.ClrProfiler.AutoInstrumentation.OpenTelemetry
{
    /// <summary>
    /// Per-type helper that detects OpenTelemetry.Baggage flow mode (isolated safe flow vs legacy shared flow)
    /// and coordinates synchronization between OpenTelemetry.Baggage and Datadog.Trace.Baggage.
    /// </summary>
    internal static class OTelBaggageHelper<TBaggage>
    {
        public static Func<Dictionary<string, string?>?, TBaggage>? CreateBaggage { get; } = CreateFactoryDelegate(typeof(TBaggage));

        public static bool UseSafeFlow { get; } = DetectUseSafeFlow();

        private static ILegacyApiBaggage? LegacyApiBaggage { get; } =
            !UseSafeFlow && default(TBaggage).TryDuckCast<ILegacyApiBaggage>(out var legacyApiBaggage) ? legacyApiBaggage : null;

        /// <summary>
        /// Copies Datadog.Trace.Baggage.Current into the OpenTelemetry BaggageHolder, which is the baggage source
        /// OpenTelemetry reads when the caller does not supply an explicit baggage instance.
        /// </summary>
        /// <remarks>
        /// No-op in isolated safe flow, where OpenTelemetry routes reads through get_Current instead of a shared holder.
        /// </remarks>
        public static void SyncToOTelBaggageHolder()
        {
            if (LegacyApiBaggage is { } legacyApiBaggage)
            {
                UpdateBaggageHolder(legacyApiBaggage);
            }
        }

        /// <summary>
        /// Same as <see cref="SyncToOTelBaggageHolder()"/>, but only when <paramref name="apiBaggage"/> is the default
        /// baggage instance (its backing dictionary is null), which is when OpenTelemetry falls back to the shared holder.
        /// </summary>
        public static void SyncToOTelBaggageHolder(TBaggage apiBaggage)
        {
            if (UseSafeFlow)
            {
                return;
            }

            if (apiBaggage.TryDuckCast<ILegacyApiBaggage>(out var legacyApiBaggage) && legacyApiBaggage.Baggage is null)
            {
                UpdateBaggageHolder(legacyApiBaggage);
            }
        }

        public static void SyncFromOTelBaggage(IReadOnlyDictionary<string, string?>? baggage)
        {
            // We treat Datadog.Trace.Baggage.Current as the single source of truth for baggage API interoperability.
            // In isolated safe flow, SetBaggage and RemoveBaggage already update Current via set_Current.
            // Their integrations only sync here in legacy shared flow, where OpenTelemetry mutates the backing holder directly.
            if (UseSafeFlow)
            {
                // Replace Datadog.Trace.Baggage.Current so async child writes do not leak to parent/forked contexts.
                Baggage.Current = baggage is { Count: > 0 } ? new Baggage(baggage) : new Baggage();
                return;
            }

            // Legacy mode preserves the mutable Datadog.Trace.Baggage.Current reference in place.
            var current = Baggage.Current;
            current.Clear();
            if (baggage is { Count: > 0 })
            {
                current.AddOrReplaceRange(baggage);
            }
        }

        private static void UpdateBaggageHolder<TApiBaggage>(TApiBaggage legacyApiBaggage)
            where TApiBaggage : ILegacyApiBaggage
        {
            var baggageHolder = legacyApiBaggage.EnsureBaggageHolder();
            baggageHolder.Baggage = legacyApiBaggage.Create(Baggage.Current.AsDictionary());
        }

        private static bool DetectUseSafeFlow()
        {
            // 1. OpenTelemetry.Api 1.22.0-rc.1 and later (open-telemetry/opentelemetry-dotnet#8042):
            //    an explicit static bool tells us which flow the installed version is using.
            //    Note that EnsureBaggageHolder still exists in these versions, so this must be checked first.
            if (default(TBaggage).TryDuckCast<IBaggageSafeFlowSwitch>(out var safeFlowSwitch))
            {
                return safeFlowSwitch.UseSafeFlow;
            }

            // 2. Pre-#8042 OpenTelemetry.Api: EnsureBaggageHolder exists without UseSafeFlow -> legacy shared flow.
            var ensureBaggageHolderMethod = typeof(TBaggage).GetMethod(
                "EnsureBaggageHolder",
                BindingFlags.Static | BindingFlags.NonPublic | BindingFlags.Public,
                binder: null,
                types: Type.EmptyTypes,
                modifiers: null);

            if (ensureBaggageHolderMethod is not null)
            {
                return false;
            }

            // 3. Future OpenTelemetry.Api with legacy switch removed -> isolated safe flow.
            return true;
        }

        private static Func<Dictionary<string, string?>?, TBaggage>? CreateFactoryDelegate(Type baggageType)
        {
            var createMethod = baggageType.GetMethod(
                "Create",
                BindingFlags.Static | BindingFlags.Public,
                binder: null,
                types: [typeof(Dictionary<string, string?>)],
                modifiers: null);

            if (createMethod is null || createMethod.ReturnType != baggageType)
            {
                return null;
            }

            return (Func<Dictionary<string, string?>?, TBaggage>)createMethod.CreateDelegate(typeof(Func<Dictionary<string, string?>?, TBaggage>));
        }
    }
}
