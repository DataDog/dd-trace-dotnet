// <copyright file="EventBridgeCarrier.cs" company="Datadog">
// Unless explicitly stated otherwise all files in this repository are licensed under the Apache 2 License.
// This product includes software developed at Datadog (https://www.datadoghq.com/). Copyright 2017 Datadog, Inc.
// </copyright>

#nullable enable

using System;
using System.Collections.Generic;
using System.Globalization;
using Datadog.Trace.Propagators;
using Datadog.Trace.Util;
using Datadog.Trace.Util.Json;

namespace Datadog.Trace.ClrProfiler.AutoInstrumentation.AWS.Shared
{
    /// <summary>
    /// Builds the trace context carrier that EventBridge integrations write under the datadog key
    /// </summary>
    internal static class EventBridgeCarrier
    {
        internal const string StartTimeKey = "x-datadog-start-time";
        internal const string EventBusArnKey = "x-datadog-eventbus-arn";

        internal static Dictionary<string, string> Create(Tracer tracer, PropagationContext context, string? eventBusArn)
        {
            var carrier = new Dictionary<string, string>();
            tracer.TracerManager.SpanContextPropagator.Inject(context, carrier, default(DictionaryCarrierSetter));
            carrier[StartTimeKey] = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds().ToString(CultureInfo.InvariantCulture);
            if (!StringUtil.IsNullOrEmpty(eventBusArn))
            {
                carrier[EventBusArnKey] = eventBusArn;
            }

            return carrier;
        }

        internal static string Serialize(Dictionary<string, string> carrier) => JsonHelper.SerializeObject(carrier);

        private readonly struct DictionaryCarrierSetter : ICarrierSetter<Dictionary<string, string>>
        {
            public void Set(Dictionary<string, string> carrier, string key, string value) => carrier[key] = value;
        }
    }
}
