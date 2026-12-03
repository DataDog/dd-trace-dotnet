// <copyright file="AzureMessagingCommon.cs" company="Datadog">
// Unless explicitly stated otherwise all files in this repository are licensed under the Apache 2 License.
// This product includes software developed at Datadog (https://www.datadoghq.com/). Copyright 2017 Datadog, Inc.
// </copyright>

#nullable enable

using System;
using System.Collections.Generic;
using Datadog.Trace.Logging;
using Datadog.Trace.Propagators;
using Datadog.Trace.Tagging;

namespace Datadog.Trace.ClrProfiler.AutoInstrumentation.Azure.Shared
{
    internal static class AzureMessagingCommon
    {
        private static readonly IDatadogLogger Log = DatadogLogging.GetLoggerFor(typeof(AzureMessagingCommon));

        internal static Scope StartReceiveScope(
            Tracer tracer,
            string operationName,
            IEnumerable<SpanLink>? links,
            ITags tags,
            string serviceName,
            string? serviceNameSource,
            ISpanContext? parent = null)
        {
            var span = tracer.StartSpan(operationName, tags: tags, parent: parent, serviceName: serviceName, serviceNameSource: serviceNameSource, links: links);
            var context = span.Context;

            if (tracer.Settings.AzureMessagingSamplingInheritanceEnabled &&
                tracer.Settings.ApmTracingEnabled &&
                span.SpanLinks is { Count: > 0 } producerLinks &&
                (context.Parent is null || ReferenceEquals(context.Parent, SpanContext.None)) &&
                context.TraceContext.SamplingPriority is null)
            {
                InheritSamplingDecision(span, producerLinks);
            }

            return tracer.ActivateSpan(span);
        }

        /// <summary>
        /// Injects trace context into message properties dictionary
        /// </summary>
        public static void InjectContext(IDictionary<string, object>? properties, Scope? scope)
        {
            if (properties == null || scope?.Span?.Context == null)
            {
                return;
            }

            try
            {
                var context = new PropagationContext(scope.Span.Context, Baggage.Current);
                Tracer.Instance.TracerManager.SpanContextPropagator.Inject(
                    context,
                    properties,
                    default(DictionaryContextPropagation));
            }
            catch (Exception ex)
            {
                Log.Warning(ex, "Failed to inject trace context into message properties");
            }
        }

        /// <summary>
        /// Extracts full propagation context (span context and baggage) from message properties dictionary
        /// </summary>
        public static PropagationContext ExtractContext(IDictionary<string, object>? properties)
        {
            if (properties == null)
            {
                return default;
            }

            try
            {
                return Tracer.Instance.TracerManager.SpanContextPropagator.Extract(
                    properties,
                    default(DictionaryContextPropagation));
            }
            catch (Exception ex)
            {
                Log.Warning(ex, "Failed to extract propagation context from message properties");
                return default;
            }
        }

        internal static void AddOrUpdateProducerContext(Dictionary<SpanContext, SpanContext> contexts, SpanContext candidate)
        {
            if (!contexts.TryGetValue(candidate, out var current) ||
                Nullable.Compare(candidate.SamplingPriority, current.SamplingPriority) > 0)
            {
                contexts[candidate] = candidate;
            }
        }

        private static void InheritSamplingDecision(Span span, List<SpanLink> producerLinks)
        {
            SpanContext? decisionSource = null;
            int? samplingPriority = null;

            // The highest priority wins, so any kept producer can keep the receive trace.
            foreach (var link in producerLinks)
            {
                var producerContext = link.Context;
                if (producerContext.SamplingPriority is { } priority &&
                    (samplingPriority is null || priority > samplingPriority.Value))
                {
                    samplingPriority = priority;
                    decisionSource = producerContext;
                }
            }

            if (decisionSource is null || samplingPriority is not { } selectedPriority)
            {
                return;
            }

            var traceContext = span.Context.TraceContext;
            if (decisionSource.PropagatedTags is { } sourceTags)
            {
                CopyTag(sourceTags, traceContext.Tags, Tags.Propagated.TraceSource);

                if (SamplingPriorityValues.IsKeep(selectedPriority))
                {
                    CopyTag(sourceTags, traceContext.Tags, Tags.Propagated.DecisionMaker);
                }
            }

            traceContext.SetSamplingPriority(selectedPriority, notifyDistributedTracer: false);
            span.SetTag(Tags.SpanLinkSamplingPriorityInherited, "true");
        }

        private static void CopyTag(TraceTagCollection source, TraceTagCollection destination, string name)
        {
            if (source.GetTag(name) is { } value)
            {
                destination.TryAddTag(name, value);
            }
        }

        /// <summary>
        /// Context propagation helper for IDictionary string,object
        /// </summary>
        internal readonly struct DictionaryContextPropagation : ICarrierGetter<IDictionary<string, object>>, ICarrierSetter<IDictionary<string, object>>
        {
            public IEnumerable<string> Get(IDictionary<string, object> carrier, string key)
            {
                if (carrier.TryGetValue(key, out var value) && value is string stringValue)
                {
                    return [stringValue];
                }

                return System.Linq.Enumerable.Empty<string>();
            }

            public void Set(IDictionary<string, object> carrier, string key, string value)
            {
                carrier[key] = value;
            }
        }
    }
}
