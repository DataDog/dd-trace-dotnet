// <copyright file="DiagnosticsMetricsRuntimeMetricsListener.cs" company="Datadog">
// Unless explicitly stated otherwise all files in this repository are licensed under the Apache 2 License.
// This product includes software developed at Datadog (https://www.datadoghq.com/). Copyright 2017 Datadog, Inc.
// </copyright>
#if NET6_0_OR_GREATER

#nullable enable

using System;
using System.Collections.Generic;
using System.Diagnostics.Metrics;
using System.Threading;
using Datadog.Trace.DogStatsd;
using Datadog.Trace.Logging;
using Datadog.Trace.Vendors.Serilog.Events;
using Datadog.Trace.Vendors.StatsdClient;

namespace Datadog.Trace.RuntimeMetrics;

internal sealed class DiagnosticsMetricsRuntimeMetricsListener : IRuntimeMetricsListener
{
    private static readonly IDatadogLogger Log = DatadogLogging.GetLoggerFor<DiagnosticsMetricsRuntimeMetricsListener>();

    // Note that we don't currently record Pinned Object Heap sizes
    private static readonly string[] GcGenSizeMetricNames = [MetricsNames.Gen0HeapSize, MetricsNames.Gen1HeapSize, MetricsNames.Gen2HeapSize, MetricsNames.LohSize];
    private static readonly string[] GcGenCountMetricNames = [MetricsNames.Gen0CollectionsCount, MetricsNames.Gen1CollectionsCount, MetricsNames.Gen2CollectionsCount];

    private static readonly int MaxGcSizeGenerations = Math.Min(GC.GetGCMemoryInfo().GenerationInfo.Length, GcGenSizeMetricNames.Length);
    private static readonly int MaxGcCountGeneration = Math.Min(GC.MaxGeneration, GcGenCountMetricNames.Length - 1);

    private readonly IStatsdManager _statsd;
    private readonly MeterListener _listener;
    private readonly bool _aspnetcoreMetricsAvailable;
    private readonly long[] _previousGenCounts = new long[3];
    private readonly Func<DiagnosticsMetricsRuntimeMetricsListener, double?> _getGcPauseTimeFunc;

    private double _gcPauseTimeSeconds;

    private long _activeRequests;
    private long _failedRequests;
    private long _successRequests;
    private long _queuedRequests;
    private long _activeConnections;
    private long _queuedConnections;
    private long _totalClosedConnections;

    // null if the GC pause time isn't available on this runtime
    private double? _previousGcPauseTime;

    private long _previousContentionCount;

    public DiagnosticsMetricsRuntimeMetricsListener(IStatsdManager statsd)
    {
        _statsd = statsd;
        _listener = new()
        {
            InstrumentPublished = OnInstrumentPublished,
        };

        // ASP.NET Core metrics are only available on .NET 8+
        var version = FrameworkDescription.Instance.RuntimeVersion;
        _aspnetcoreMetricsAvailable = version.Major >= 8;

        if (version.Major >= 9)
        {
            // System.Runtime metrics are only available on .NET 9+, but the only one we need it for is GC pause time
            _getGcPauseTimeFunc = GetGcPauseTime_RuntimeMetrics;
        }
        else
        {
            var del = GcPauseTimeReflection.TryCreateDelegate();
            _getGcPauseTimeFunc = del is null
                ? GetGcPauseTime_Noop
                : (_ => del().TotalMilliseconds);
        }

        // The .NET runtime instruments we listen to only produce long or double values
        // so that's all we listen for here
        _listener.SetMeasurementEventCallback<long>(OnMeasurementRecordedLong);
        _listener.SetMeasurementEventCallback<double>(OnMeasurementRecordedDouble);

        _listener.Start();

        // Capture the baselines for the differential metrics. The GC pause time on .NET 9+ comes from an
        // observable instrument, so we need to record the observable instruments to read the current value
        _previousContentionCount = Monitor.LockContentionCount;
        _listener.RecordObservableInstruments();
        _previousGcPauseTime = _getGcPauseTimeFunc(this);
        UpdateGcCollectionCounts(statsd: null);
    }

    public void Dispose()
    {
        _listener.Dispose();
    }

    public void Refresh()
    {
        // This triggers the observable metrics to go and read the values, then calls the OnMeasurement values to send them to us
        _listener.RecordObservableInstruments();

        // Now we calculate and send the values to statsd.
        using var lease = _statsd.TryGetClientLease();
        var statsd = lease.Client ?? NoOpStatsd.Instance;

        // There are many stats that we can grab directly, without needing to use the metrics APIs (which just wrap these calls anyway)
        statsd.Gauge(MetricsNames.ThreadPoolWorkersCount, ThreadPool.ThreadCount);
        statsd.Gauge(MetricsNames.ThreadPoolQueueLength, ThreadPool.PendingWorkItemCount);
        Log.Debug($"Sent the following metrics to the DD agent: {MetricsNames.ThreadPoolWorkersCount}, {MetricsNames.ThreadPoolQueueLength}");

        var contentionCount = Monitor.LockContentionCount;
        statsd.Counter(MetricsNames.ContentionCount, contentionCount - _previousContentionCount);
        Log.Debug($"Sent the following metrics to the DD agent: {MetricsNames.ContentionCount}");
        _previousContentionCount = contentionCount;

        // GC Heap Size based on "dotnet.gc.last_collection.heap.size" metric
        // from https://github.com/dotnet/runtime/blob/v10.0.1/src/libraries/System.Diagnostics.DiagnosticSource/src/System/Diagnostics/Metrics/RuntimeMetrics.cs#L185
        // If we call this API before _any_ GCs happen, we'll get 0s for the heap size, so check for that and bail skip emitting if so
        var gcInfo = GC.GetGCMemoryInfo();
        if (gcInfo.Index != 0)
        {
            // Heap sizes
            for (var i = 0; i < MaxGcSizeGenerations; ++i)
            {
                statsd.Gauge(GcGenSizeMetricNames[i], gcInfo.GenerationInfo[i].SizeAfterBytes);
            }

            // memory load
            // GCMemoryInfo.MemoryLoadBytes and GCMemoryInfo.HighMemoryLoadThresholdBytes are both scaled by the
            // GC's total_physical_mem, but TotalAvailableMemoryBytes switches to heap_hard_limit whenever a GC
            // hard limit is in play, so getting the memory load is not simple
            if (GcMemoryLoadCalculator.TryGetMemoryLoadPercentage(in gcInfo) is { } memoryLoad)
            {
                statsd.Gauge(MetricsNames.GcMemoryLoad, memoryLoad);
            }
        }
        else
        {
            Log.Debug("No GC collections yet, skipping heap size metrics");
        }

        var gcPauseTimeMilliSeconds = _getGcPauseTimeFunc(this);

        if (gcPauseTimeMilliSeconds.HasValue && _previousGcPauseTime.HasValue)
        {
            var totalPauseDeltaMs = (long)Math.Round(gcPauseTimeMilliSeconds.Value - _previousGcPauseTime.Value, MidpointRounding.ToEven);

            if (totalPauseDeltaMs > 0)
            {
                // Send total pause as a Counter. Avg per-GC pause can be computed at query time:
                // pause_time.total / (gc.count.gen0 + gc.count.gen1 + gc.count.gen2)
                statsd.Counter(MetricsNames.GcPauseTimeTotal, totalPauseDeltaMs);
            }
        }

        _previousGcPauseTime = gcPauseTimeMilliSeconds;

        UpdateGcCollectionCounts(statsd);

        // This isn't strictly true, as we skip zero increments, but it's good enough, and what we in other listeners
        Log.Debug($"Sent the following metrics to the DD agent: {MetricsNames.Gen0HeapSize}, {MetricsNames.Gen1HeapSize}, {MetricsNames.Gen2HeapSize}, {MetricsNames.LohSize}, {MetricsNames.ContentionCount}, {MetricsNames.Gen0CollectionsCount}, {MetricsNames.Gen1CollectionsCount}, {MetricsNames.Gen2CollectionsCount}, {MetricsNames.GcPauseTime}, {MetricsNames.GcMemoryLoad}");

        // aspnetcore metrics
        if (_aspnetcoreMetricsAvailable)
        {
            var activeRequests = Interlocked.Read(ref _activeRequests);
            var failedRequests = Interlocked.Read(ref _failedRequests);
            var successRequests = Interlocked.Read(ref _successRequests);
            var queuedRequests = Interlocked.Read(ref _queuedRequests);
            var currentConnections = Interlocked.Read(ref _activeConnections);
            var queuedConnections = Interlocked.Read(ref _queuedConnections);
            var totalClosedConnections = Interlocked.Read(ref _totalClosedConnections);

            statsd.Gauge(MetricsNames.AspNetCoreCurrentRequests, activeRequests);
            // Recording these as never-reset gauges seems a bit strange to me as it could easily overflow
            // but it's what the event listener already does, so I guess it's required (changing it would be problematic I think)
            statsd.Gauge(MetricsNames.AspNetCoreFailedRequests, failedRequests);
            statsd.Gauge(MetricsNames.AspNetCoreTotalRequests, failedRequests + successRequests);
            statsd.Gauge(MetricsNames.AspNetCoreRequestQueueLength, queuedRequests);

            statsd.Gauge(MetricsNames.AspNetCoreCurrentConnections, currentConnections);
            statsd.Gauge(MetricsNames.AspNetCoreConnectionQueueLength, queuedConnections);

            // Same here, seems risky to have this as a gauge, but I think that ship has sailed
            // Note also that as _totalClosedConnections doesn't include _current_ connections, we add that in
            statsd.Gauge(MetricsNames.AspNetCoreTotalConnections, totalClosedConnections + currentConnections);
            Log.Debug($"Sent the following metrics to the DD agent: {MetricsNames.AspNetCoreCurrentRequests}, {MetricsNames.AspNetCoreFailedRequests}, {MetricsNames.AspNetCoreTotalRequests}, {MetricsNames.AspNetCoreRequestQueueLength}, {MetricsNames.AspNetCoreCurrentConnections}, {MetricsNames.AspNetCoreConnectionQueueLength}, {MetricsNames.AspNetCoreTotalConnections}");
        }
    }

    private static void OnMeasurementRecordedDouble(Instrument instrument, double measurement, ReadOnlySpan<KeyValuePair<string, object?>> tags, object? state)
    {
        var handler = (DiagnosticsMetricsRuntimeMetricsListener)state!;
        switch (instrument.Name)
        {
            case "dotnet.gc.pause.time":
                Interlocked.Exchange(ref handler._gcPauseTimeSeconds, measurement);
                break;
            case "kestrel.connection.duration":
                Interlocked.Increment(ref handler._totalClosedConnections);
                break;
            case "http.server.request.duration":
                foreach (var tagPair in tags)
                {
                    if (tagPair is { Key: "http.response.status_code" })
                    {
                        if (tagPair.Value is >= 500)
                        {
                            Interlocked.Increment(ref handler._failedRequests);
                        }
                        else
                        {
                            Interlocked.Increment(ref handler._successRequests);
                        }

                        return;
                    }
                }

                break;
        }
    }

    private static void OnMeasurementRecordedLong(Instrument instrument, long measurement, ReadOnlySpan<KeyValuePair<string, object?>> tags, object? state)
    {
        var handler = (DiagnosticsMetricsRuntimeMetricsListener)state!;
        switch (instrument.Name)
        {
            // Ignore tags for these up-down counters, we only care about totals
            case "http.server.active_requests":
                Interlocked.Add(ref handler._activeRequests, measurement);
                break;

            case "kestrel.active_connections":
                Interlocked.Add(ref handler._activeConnections, measurement);
                break;

            case "kestrel.queued_connections":
                Interlocked.Add(ref handler._queuedConnections, measurement);
                break;

            case "kestrel.queued_requests":
                Interlocked.Add(ref handler._queuedRequests, measurement);
                break;
        }
    }

    private static double? GetGcPauseTime_RuntimeMetrics(DiagnosticsMetricsRuntimeMetricsListener listener)
    {
        var gcPauseTimeSeconds = Interlocked.Exchange(ref listener._gcPauseTimeSeconds, 0);
        return gcPauseTimeSeconds * 1_000;
    }

    private static double? GetGcPauseTime_Noop(DiagnosticsMetricsRuntimeMetricsListener listener) => null;

    /// <summary>
    /// Updates the GC collection count baselines, and reports the increments since the previous call if <paramref name="statsd"/> is provided.
    /// </summary>
    private void UpdateGcCollectionCounts(IDogStatsd? statsd)
    {
        // GC Collection counts based on "dotnet.gc.collections" metric
        // from https://github.com/dotnet/runtime/blob/v10.0.1/src/libraries/System.Diagnostics.DiagnosticSource/src/System/Diagnostics/Metrics/RuntimeMetrics.cs#L159
        long collectionsFromHigherGeneration = 0;

        for (var gen = MaxGcCountGeneration; gen >= 0; --gen)
        {
            long collectionsFromThisGeneration = GC.CollectionCount(gen);
            var thisCount = collectionsFromThisGeneration - collectionsFromHigherGeneration;
            collectionsFromHigherGeneration = collectionsFromThisGeneration;

            var previous = _previousGenCounts[gen];
            _previousGenCounts[gen] = thisCount;

            if (statsd is not null)
            {
                var increment = (int)Math.Min(thisCount - previous, int.MaxValue);
                // don't need to report zero increments
                if (increment != 0)
                {
                    statsd.Increment(GcGenCountMetricNames[gen], increment);
                }
            }
        }
    }

    private void OnInstrumentPublished(Instrument instrument, MeterListener listener)
    {
        // We want the following Meter/instruments:
        //
        // System.Runtime
        // - dotnet.gc.pause.time: MetricsNames.GcPauseTime (where possible)
        // - [dotnet.gc.collections (tagged by gc.heap.generation=gen0)] - we get these via built-in APIs which are functionally identical
        // - [dotnet.gc.last_collection.heap.size (gc.heap.generation=gen0/gen1/gen2/loh/poh)]  - we get these via built-in APIs which are functionally identical
        // - [dotnet.thread_pool.thread.count, dotnet.thread_pool.queue.length] - read directly via ThreadPool.ThreadCount / ThreadPool.PendingWorkItemCount (avoids MeterListener overhead and the .NET 9/10 ObservableCounter classification)
        //   ObservableCounter classification: from https://github.com/dotnet/runtime/blob/v10.0.1/src/libraries/System.Diagnostics.DiagnosticSource/src/System/Diagnostics/Metrics/RuntimeMetrics.cs#L97-L113
        //
        // Microsoft.AspNetCore.Hosting
        // - http.server.active_requests: MetricsNames.AspNetCoreCurrentRequests
        // - http.server.request.duration: MetricsNames.AspNetCoreTotalRequests, MetricsNames.AspNetCoreFailedRequests
        //
        // Microsoft.AspNetCore.Server.Kestrel
        // - kestrel.active_connections: MetricsNames.AspNetCoreCurrentConnections,
        // - kestrel.queued_connections: MetricsNames.AspNetCoreConnectionQueueLength,
        // - kestrel.connection.duration: MetricsNames.AspNetCoreTotalConnections,
        // - kestrel.queued_requests: MetricsNames.AspNetCoreRequestQueueLength
        //
        // We have no way to get these:
        // - MetricsNames.ContentionTime. Only available using EventListener
        var meterName = instrument.Meter.Name;
        var instrumentName = instrument.Name;
        if ((string.Equals(meterName, "System.Runtime", StringComparison.Ordinal) && instrumentName is "dotnet.gc.pause.time")
           || (string.Equals(meterName, "Microsoft.AspNetCore.Hosting", StringComparison.Ordinal) && instrumentName is
                  "http.server.active_requests" or
                  "http.server.request.duration")
          || (string.Equals(meterName, "Microsoft.AspNetCore.Server.Kestrel", StringComparison.Ordinal) && instrumentName is
                  "kestrel.active_connections" or
                  "kestrel.queued_connections" or
                  "kestrel.connection.duration" or
                  "kestrel.queued_requests"))
        {
            if (Log.IsEnabled(LogEventLevel.Debug))
            {
                Log.Debug("Enabled measurement events for instrument: {MeterName}/{InstrumentName} ", meterName, instrumentName);
            }

            listener.EnableMeasurementEvents(instrument, state: this);
        }
    }
}

#endif
