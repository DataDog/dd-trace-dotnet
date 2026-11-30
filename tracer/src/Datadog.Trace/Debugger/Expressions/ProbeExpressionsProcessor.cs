// <copyright file="ProbeExpressionsProcessor.cs" company="Datadog">
// Unless explicitly stated otherwise all files in this repository are licensed under the Apache 2 License.
// This product includes software developed at Datadog (https://www.datadoghq.com/). Copyright 2017 Datadog, Inc.
// </copyright>

using System;
using System.Collections.Concurrent;
using System.Threading;
using Datadog.Trace.Debugger.Configurations.Models;
using Datadog.Trace.ExtensionMethods;
using Datadog.Trace.Logging;
using Datadog.Trace.Util.Json;
using Datadog.Trace.Vendors.Serilog.Events;

namespace Datadog.Trace.Debugger.Expressions
{
    internal sealed class ProbeExpressionsProcessor
    {
        private static readonly IDatadogLogger Log = DatadogLogging.GetLoggerFor(typeof(ProbeExpressionsProcessor));

        private static object _globalInstanceLock = new();

        private static bool _globalInstanceInitialized;

        private static ProbeExpressionsProcessor _instance;

        private readonly ConcurrentDictionary<string, IProbeProcessor> _processors = new();

        internal static ProbeExpressionsProcessor Instance
        {
            get
            {
                return LazyInitializer.EnsureInitialized(
                    ref _instance,
                    ref _globalInstanceInitialized,
                    ref _globalInstanceLock);
            }
        }

        internal void AddProbeProcessor(ProbeDefinition probe, int maxEvaluationTimeInMilliseconds, WeakReference<DynamicInstrumentation> owner)
        {
            if (DebuggerManager.Instance.DynamicInstrumentation?.IsInitialized == false)
            {
                Log.Error("Failed to create probe processor for probe: {Id} because Dynamic Instrumentation has not initialized yet or has been disabled, probably dynamically through Remote Config", probe.Id);
            }

            try
            {
                _processors.AddOrUpdate(
                    probe.Id,
                    static (_, args) => new ProbeProcessor(args.Probe, args.MaxEvaluationTimeInMilliseconds, args.Owner),
                    static (_, processor, args) => processor is ProbeProcessor current && !current.IsOwnedBy(args.Owner)
                        ? new ProbeProcessor(args.Probe, args.MaxEvaluationTimeInMilliseconds, args.Owner)
                        : processor.UpdateProbeProcessor(args.Probe, args.MaxEvaluationTimeInMilliseconds),
                    new ProbeProcessorArgs(probe, maxEvaluationTimeInMilliseconds, owner));
            }
            catch (Exception e)
            {
                Log.Error(e, "Failed to create probe processor for probe: {Id}", probe.Id);
                return;
            }

            if (Log.IsEnabled(LogEventLevel.Debug))
            {
                Log.Debug("Successfully created probe processor for probe: {Id}", probe.Id);
                Log.Debug("Probe definition is {Probe}", JsonHelper.SerializeObject(probe));
            }
        }

        internal bool TryAddProbeProcessor(string probeId, IProbeProcessor probeProcessor)
        {
            try
            {
                return _processors.TryAdd(probeId, probeProcessor);
            }
            catch (Exception e)
            {
                Log.Error(e, "Failed to create probe processor for probe: {Id}", probeId);
                return false;
            }
        }

        internal void Remove(string probeId)
        {
            _processors.TryRemove(probeId, out _);
        }

        internal IProbeProcessor Get(string probeId)
        {
            _processors.TryGetValue(probeId, out var probeProcessor);
            return probeProcessor;
        }

        private readonly record struct ProbeProcessorArgs(ProbeDefinition Probe, int MaxEvaluationTimeInMilliseconds, WeakReference<DynamicInstrumentation> Owner);
    }
}
