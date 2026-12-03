// <copyright file="OTelBaggage_SetBaggageItemsIntegration.cs" company="Datadog">
// Unless explicitly stated otherwise all files in this repository are licensed under the Apache 2 License.
// This product includes software developed at Datadog (https://www.datadoghq.com/). Copyright 2017 Datadog, Inc.
// </copyright>

#nullable enable

using System;
using System.Collections.Generic;
using System.ComponentModel;
using Datadog.Trace.ClrProfiler.CallTarget;
using Datadog.Trace.Configuration;
using Datadog.Trace.DuckTyping;

namespace Datadog.Trace.ClrProfiler.AutoInstrumentation.OpenTelemetry
{
    /// <summary>
    /// OpenTelemetry.Api Baggage.SetBaggage calltarget instrumentation
    /// </summary>
    [InstrumentMethod(
        AssemblyName = "OpenTelemetry.Api",
        TypeName = "OpenTelemetry.Baggage",
        MethodName = "SetBaggage",
        ReturnTypeName = "OpenTelemetry.Baggage",
        ParameterTypeNames = new[] { ClrNames.IEnumerableKeyValuePairStringString, "OpenTelemetry.Baggage" },
        MinimumVersion = "1.0.0",
        MaximumVersion = "1.0.0",
        IntegrationName = nameof(Configuration.IntegrationId.OpenTelemetry))]
    [Browsable(false)]
    [EditorBrowsable(EditorBrowsableState.Never)]
    public sealed class OTelBaggage_SetBaggageItemsIntegration
    {
        internal const IntegrationId IntegrationId = Configuration.IntegrationId.OpenTelemetry;

        internal static CallTargetState OnMethodBegin<TInstance, TBaggage>(TInstance instance, IEnumerable<KeyValuePair<string, string?>> baggageItems, TBaggage apiBaggage)
        {
            // In isolated safe flow, upstream SetBaggage already routes through get_Current / set_Current.
            // In legacy shared flow, when the default baggage instance is passed, update the underlying holder before OpenTelemetry reads it.
            if (!OTelBaggageHelper<TInstance>.UseSafeFlow
                && Tracer.Instance.CurrentTraceSettings.Settings.IsIntegrationEnabled(IntegrationId)
                && apiBaggage.TryDuckCast<ILegacyApiBaggage>(out var legacyApiBaggage)
                && legacyApiBaggage.Baggage is null)
            {
                var baggageHolder = legacyApiBaggage.EnsureBaggageHolder();
                baggageHolder.Baggage = legacyApiBaggage.Create(Baggage.Current.AsDictionary());
            }

            return CallTargetState.GetDefault();
        }

        internal static CallTargetReturn<TReturn> OnMethodEnd<TTarget, TReturn>(TTarget instance, TReturn returnValue, Exception? exception, in CallTargetState state)
            where TReturn : IApiBaggage
        {
            // In isolated safe flow, upstream SetBaggage already updates Current via set_Current (handled by OTelBaggage_SetCurrentIntegration).
            // Only sync here in legacy shared flow, where OpenTelemetry mutates the backing holder directly.
            if (!OTelBaggageHelper<TTarget>.UseSafeFlow
                && Tracer.Instance.CurrentTraceSettings.Settings.IsIntegrationEnabled(IntegrationId)
                && exception is null)
            {
                OTelBaggageHelper<TTarget>.SyncFromOTelBaggage(returnValue.GetBaggage());
            }

            return new CallTargetReturn<TReturn>(returnValue);
        }
    }
}
