// <copyright file="OTelBaggage_GetCurrentIntegration.cs" company="Datadog">
// Unless explicitly stated otherwise all files in this repository are licensed under the Apache 2 License.
// This product includes software developed at Datadog (https://www.datadoghq.com/). Copyright 2017 Datadog, Inc.
// </copyright>

#nullable enable

using System;
using System.ComponentModel;
using Datadog.Trace.ClrProfiler.CallTarget;
using Datadog.Trace.Configuration;

namespace Datadog.Trace.ClrProfiler.AutoInstrumentation.OpenTelemetry
{
    /// <summary>
    /// OpenTelemetry.Api Baggage.get_Current calltarget instrumentation
    /// </summary>
    [InstrumentMethod(
        AssemblyName = "OpenTelemetry.Api",
        TypeName = "OpenTelemetry.Baggage",
        MethodName = "get_Current",
        ReturnTypeName = "OpenTelemetry.Baggage",
        ParameterTypeNames = new string[0],
        MinimumVersion = "1.0.0",
        MaximumVersion = "1.0.0",
        IntegrationName = nameof(Configuration.IntegrationId.OpenTelemetry))]
    [Browsable(false)]
    [EditorBrowsable(EditorBrowsableState.Never)]
    public sealed class OTelBaggage_GetCurrentIntegration
    {
        internal const IntegrationId IntegrationId = Configuration.IntegrationId.OpenTelemetry;

        internal static CallTargetState OnMethodBegin<TTarget>(TTarget instance)
        {
            if (!OTelBaggageHelper<TTarget>.UseSafeFlow
                && Tracer.Instance.CurrentTraceSettings.Settings.IsIntegrationEnabled(IntegrationId)
                && OTelBaggageHelper<TTarget>.LegacyApiBaggage is { } legacyApiBaggage)
            {
                // In legacy shared flow, update the underlying OpenTelemetry.Baggage holder before get_Current reads it.
                var baggageHolder = legacyApiBaggage.EnsureBaggageHolder();
                baggageHolder.Baggage = legacyApiBaggage.Create(Baggage.Current.AsDictionary());
            }

            return CallTargetState.GetDefault();
        }

        internal static CallTargetReturn<TReturn> OnMethodEnd<TTarget, TReturn>(TTarget instance, TReturn returnValue, Exception? exception, in CallTargetState state)
        {
            if (OTelBaggageHelper<TTarget>.UseSafeFlow
                && exception is null
                && Tracer.Instance.CurrentTraceSettings.Settings.IsIntegrationEnabled(IntegrationId)
                && OTelBaggageHelper<TReturn>.CreateBaggage is { } createBaggage)
            {
                // In isolated safe flow, return a fresh OpenTelemetry.Baggage created from Datadog.Trace.Baggage.CurrentOrDefault
                // without mutating any shared BaggageHolder.
                var current = Baggage.CurrentOrDefault;
                return new CallTargetReturn<TReturn>(createBaggage(current is { Count: > 0 } ? current.AsDictionary() : null));
            }

            return new CallTargetReturn<TReturn>(returnValue);
        }
    }
}
