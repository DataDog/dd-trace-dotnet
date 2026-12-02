// <copyright file="OTelBaggageHelper.cs" company="Datadog">
// Unless explicitly stated otherwise all files in this repository are licensed under the Apache 2 License.
// This product includes software developed at Datadog (https://www.datadoghq.com/). Copyright 2017 Datadog, Inc.
// </copyright>

#nullable enable

using System;
using System.Collections.Generic;
using System.Reflection;
using System.Threading;
using Datadog.Trace.DuckTyping;

namespace Datadog.Trace.ClrProfiler.AutoInstrumentation.OpenTelemetry
{
    /// <summary>
    /// Per-type helper that detects OpenTelemetry.Baggage flow mode (isolated safe flow vs legacy shared flow)
    /// and coordinates synchronization between OpenTelemetry.Baggage and Datadog.Trace.Baggage.
    /// </summary>
    internal static class OTelBaggageHelper<TBaggage>
    {
        private static readonly Func<Dictionary<string, string?>?, TBaggage>? CreateBaggage = CreateFactoryDelegate(typeof(TBaggage));
        private static ILegacyApiBaggage? _legacyDefaultProxy;

        public static bool UseSafeFlow { get; } = DetectUseSafeFlow(typeof(TBaggage));

        public static bool TryCreateFromCurrentDatadogBaggage(out TBaggage result)
        {
            if (CreateBaggage is null)
            {
                result = default!;
                return false;
            }

            var current = Baggage.CurrentOrDefault;
            result = CreateBaggage(current is { Count: > 0 } ? current.AsDictionary() : null);
            return true;
        }

        public static void SyncFromOTelBaggage(IReadOnlyDictionary<string, string?>? baggage)
        {
            if (UseSafeFlow)
            {
                Baggage.Current = baggage is { Count: > 0 } ? new Baggage(baggage) : new Baggage();
                return;
            }

            // Legacy mode preserves the mutable Datadog.Trace.Baggage.Current reference in place.
            var current = Baggage.Current;
            current.Clear();
            if (baggage is { Count: > 0 })
            {
                var newBaggage = new Baggage(baggage);
                newBaggage.MergeInto(current);
            }
        }

        public static void SyncToLegacyBaggageHolder()
        {
            var legacyApi = GetLegacyDefaultProxy();
            if (legacyApi is not null)
            {
                SyncToLegacyBaggageHolder(legacyApi);
            }
        }

        public static void SyncToLegacyBaggageHolder(ILegacyApiBaggage legacyApi)
        {
            var baggageHolder = legacyApi.EnsureBaggageHolder();
            baggageHolder.Baggage = legacyApi.Create(Baggage.Current.AsDictionary());
        }

        internal static bool DetectUseSafeFlow(Type baggageType)
        {
            const BindingFlags StaticFlags = BindingFlags.Static | BindingFlags.NonPublic | BindingFlags.Public;

            // 1. Post-#8042 OpenTelemetry.Api: explicit UseSafeFlow static bool field.
            var useSafeFlowField = baggageType.GetField("UseSafeFlow", StaticFlags);
            if (useSafeFlowField is not null && useSafeFlowField.FieldType == typeof(bool))
            {
                return useSafeFlowField.GetValue(null) is true;
            }

            // 2. Pre-#8042 OpenTelemetry.Api: EnsureBaggageHolder exists without UseSafeFlow -> legacy shared flow.
            var ensureBaggageHolderMethod = baggageType.GetMethod(
                "EnsureBaggageHolder",
                StaticFlags,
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

        private static ILegacyApiBaggage? GetLegacyDefaultProxy()
        {
            var proxy = Volatile.Read(ref _legacyDefaultProxy);
            if (proxy is not null)
            {
                return proxy;
            }

            if (default(TBaggage).TryDuckCast<ILegacyApiBaggage>(out var created))
            {
                return Interlocked.CompareExchange(ref _legacyDefaultProxy, created, null) ?? created;
            }

            return null;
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
