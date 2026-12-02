// <copyright file="DataStreamsWriter.cs" company="Datadog">
// Unless explicitly stated otherwise all files in this repository are licensed under the Apache 2 License.
// This product includes software developed at Datadog (https://www.datadoghq.com/). Copyright 2017 Datadog, Inc.
// </copyright>

#nullable enable
using System;
using System.Collections.Generic;
using System.Diagnostics.CodeAnalysis;
using System.IO;
using System.IO.Compression;
using System.Threading;
using System.Threading.Tasks;
using Datadog.Trace.Agent.DiscoveryService;
using Datadog.Trace.Configuration;
using Datadog.Trace.ContinuousProfiler;
using Datadog.Trace.DataStreamsMonitoring.Aggregation;
using Datadog.Trace.DataStreamsMonitoring.TransactionTracking;
using Datadog.Trace.DataStreamsMonitoring.Transport;
using Datadog.Trace.Logging;
using Datadog.Trace.Util;

namespace Datadog.Trace.DataStreamsMonitoring;

internal sealed class DataStreamsWriter : IDataStreamsWriter
{
    private const TaskCreationOptions TaskOptions = TaskCreationOptions.RunContinuationsAsynchronously;

    // Drain the queues when this many items accumulate OR after DrainTimeoutMs — whichever comes first.
    private const int DrainThreshold = 1_000;
    private const int DrainTimeoutMs = 500;

    private static readonly IDatadogLogger Log = DatadogLogging.GetLoggerFor<DataStreamsWriter>();

    private readonly object _initLock = new();
    private readonly long _bucketDurationMs;

    private readonly BoundedConcurrentQueue<StatsPoint> _buffer = new(queueLimit: 10_000);
    private readonly BoundedConcurrentQueue<BacklogPoint> _backlogBuffer = new(queueLimit: 10_000);
    private readonly BoundedConcurrentQueue<DataStreamsTransactionInfo> _transactionBuffer = new(queueLimit: 10_000);
    private readonly ManualResetEventSlim _drainSignal = new(false);
    private readonly TimeSpan _flushSemaphoreWaitTime = TimeSpan.FromSeconds(1);
    private readonly DataStreamsAggregator _aggregator;

    // Checkpoints reported under another service, one aggregator (and payload) per service.
    // Only touched under _flushSemaphore, like _aggregator.
    private readonly Dictionary<string, DataStreamsAggregator> _serviceAggregators = new();
    private readonly IDiscoveryService _discoveryService;
    private readonly IDataStreamsApi _api;
    private readonly bool _isInDefaultState;

    private readonly TaskCompletionSource<bool> _processExit = new(TaskOptions);
    private readonly SemaphoreSlim _flushSemaphore = new(1, 1);
    private MemoryStream? _serializationBuffer;
    private long _pointsDropped;
    private Task? _processTask;
    private Task? _flushTask;
    private Timer? _flushTimer;
    private TaskCompletionSource<bool> _forceFlush = new(TaskOptions);

    private int _isSupported = SupportState.Unknown;
    private bool _isInitialized;

    public DataStreamsWriter(
        TracerSettings settings,
        DataStreamsAggregator aggregator,
        IDataStreamsApi api,
        long bucketDurationMs,
        IDiscoveryService discoveryService)
    {
        _isInDefaultState = settings.IsDataStreamsMonitoringInDefaultState;
        _aggregator = aggregator;
        _api = api;
        _discoveryService = discoveryService;
        _discoveryService.SubscribeToChanges(HandleConfigUpdate);
        _bucketDurationMs = bucketDurationMs;
    }

    /// <summary>
    /// Public for testing only
    /// </summary>
    public event EventHandler<EventArgs>? FlushComplete;

    /// <summary>
    /// Raised when a flush is requested, before the asynchronous flush runs. For testing only:
    /// lets tests observe that the transaction byte-threshold requested an early flush on the
    /// dedicated processing thread, independently of the thread pool that performs the send.
    /// </summary>
    internal event Action? FlushRequested;

    /// <summary>
    /// Gets the number of per-service aggregators currently held. Internal for testing.
    /// </summary>
    internal int ServiceAggregatorCount => _serviceAggregators.Count;

    /// <summary>
    /// Gets the number of points dropped due to a full buffer or disabled DSM.
    /// Public for testing only
    /// </summary>
    public long PointsDropped => Interlocked.Read(ref _pointsDropped);

    public static DataStreamsWriter Create(
        TracerSettings settings,
        ProfilerSettings profilerSettings,
        IDiscoveryService discoveryService)
        => new(
            settings,
            new DataStreamsAggregator(
                new DataStreamsMessagePackFormatter(settings, profilerSettings),
                bucketDurationMs: DataStreamsConstants.DefaultBucketDurationMs),
            new DataStreamsApi(settings.Manager, DataStreamsTransportStrategy.GetAgentIntakeFactory),
            bucketDurationMs: DataStreamsConstants.DefaultBucketDurationMs,
            discoveryService);

    private void Initialize()
    {
        lock (_initLock)
        {
            if (_processTask != null)
            {
                return;
            }

            _processTask = Task.Factory.StartNew(ProcessQueueLoop, CancellationToken.None, TaskCreationOptions.LongRunning, TaskScheduler.Default);
            _ = _processTask.ContinueWith(t => Log.Error(t.Exception, "Error in processing task"), TaskContinuationOptions.OnlyOnFaulted);

            _flushTask = Task.Run(FlushTaskLoopAsync);
            _ = _flushTask.ContinueWith(t => Log.Error(t.Exception, "Error in data streams flush task"), TaskContinuationOptions.OnlyOnFaulted);

            _flushTimer = new Timer(
                x => ((DataStreamsWriter)x!).RequestFlush(),
                this,
                dueTime: _bucketDurationMs,
                period: _bucketDurationMs);

            Volatile.Write(ref _isInitialized, true);
        }
    }

    public void Add(in StatsPoint point)
    {
        if (Volatile.Read(ref _isSupported) != SupportState.Unsupported)
        {
            if (!Volatile.Read(ref _isInitialized))
            {
                Initialize();
            }

            if (_buffer.TryEnqueue(point))
            {
                if (!_drainSignal.IsSet && _buffer.Count >= DrainThreshold)
                {
                    _drainSignal.Set();
                }

                return;
            }
        }

        Interlocked.Increment(ref _pointsDropped);
    }

    public void AddTransaction(in DataStreamsTransactionInfo transaction)
    {
        if (!Volatile.Read(ref _isInitialized))
        {
            Initialize();
        }

        if (Volatile.Read(ref _isSupported) != SupportState.Unsupported)
        {
            if (_transactionBuffer.TryEnqueue(transaction))
            {
                if (!_drainSignal.IsSet && _transactionBuffer.Count >= DrainThreshold)
                {
                    _drainSignal.Set();
                }

                return;
            }
        }

        Interlocked.Increment(ref _pointsDropped);
    }

    public void AddBacklog(in BacklogPoint point)
    {
        if (!Volatile.Read(ref _isInitialized))
        {
            Initialize();
        }

        if (Volatile.Read(ref _isSupported) != SupportState.Unsupported)
        {
            if (_backlogBuffer.TryEnqueue(point))
            {
                return;
            }
        }

        Interlocked.Increment(ref _pointsDropped);
    }

    public async Task DisposeAsync()
    {
        _discoveryService.RemoveSubscription(HandleConfigUpdate);
#if NETCOREAPP3_1_OR_GREATER
        if (_flushTimer != null)
        {
            await _flushTimer.DisposeAsync().ConfigureAwait(false);
        }
#else
        _flushTimer?.Dispose();
#endif
        await FlushAndCloseAsync().ConfigureAwait(false);

        // We deliberately do NOT dispose _flushSemaphore or _drainSignal here.
        // FlushAndCloseAsync waits for the process/flush tasks to complete, but has a 1s
        // fallback so process exit can never hang. On an overloaded host that fallback can
        // fire while the flush task is still inside FlushAggregatorAsync (e.g. blocked in
        // _api.SendAsync). Disposing the primitives would then cause the task's
        // _flushSemaphore.Release()/_drainSignal.Wait() to throw ObjectDisposedException,
        // faulting the task and logging a spurious error during shutdown.
        // Neither primitive's wait handle is ever materialized (we only use
        // WaitAsync/Wait/Release/Set/Reset/IsSet, never AvailableWaitHandle/WaitHandle), so
        // they hold no unmanaged resources and Dispose() is unnecessary here.
    }

    private async Task FlushAndCloseAsync()
    {
        if (!_processExit.TrySetResult(true))
        {
            return;
        }

        // Wake ProcessQueueLoop immediately so it can observe _processExit and return.
        _drainSignal.Set();

        // nothing else to do, since the writer was not fully initialized
        if (!Volatile.Read(ref _isInitialized) || _processTask == null || _flushTask == null)
        {
            return;
        }

        var allTasks = Task.WhenAll(_processTask, _flushTask);
        var completedTask = await Task.WhenAny(
                                           allTasks,
                                           Task.Delay(TimeSpan.FromSeconds(1)))
                                      .ConfigureAwait(false);

        if (completedTask != allTasks)
        {
            Log.Warning("Could not flush all data streams stats before process exit");
        }

        await FlushAsync().ConfigureAwait(false);
    }

    private void RequestFlush()
    {
        _forceFlush.TrySetResult(true);
        FlushRequested?.Invoke();
    }

    private async Task FlushTaskLoopAsync()
    {
        Task[] tasks = new Task[2];
        tasks[0] = _processTask!;
        tasks[1] = _forceFlush.Task;

        while (true)
        {
            await Task.WhenAny(tasks).ConfigureAwait(false);

            if (_forceFlush.Task.IsCompleted)
            {
                _forceFlush = new TaskCompletionSource<bool>(TaskOptions);
                tasks[1] = _forceFlush.Task;
            }

            await FlushAggregatorAsync().ConfigureAwait(false);

            if (_processTask!.IsCompleted)
            {
                return;
            }
        }
    }

    public async Task FlushAsync()
    {
        if (!Volatile.Read(ref _isInitialized) || _processTask == null)
        {
            return;
        }

        if (await _flushSemaphore.WaitAsync(_flushSemaphoreWaitTime).ConfigureAwait(false))
        {
            try
            {
                while (_buffer.TryDequeue(out var statsPoint))
                {
                    AggregatorFor(statsPoint.ServiceOverride).Add(in statsPoint);
                }

                while (_backlogBuffer.TryDequeue(out var backlogPoint))
                {
                    _aggregator.AddBacklog(in backlogPoint);
                }

                while (_transactionBuffer.TryDequeue(out var transactionPoint))
                {
                    if (!_aggregator.AddTransaction(in transactionPoint))
                    {
                        Interlocked.Increment(ref _pointsDropped);
                    }
                }
            }
            catch (Exception ex)
            {
                Log.Error(ex, "An error occured while processing data streams buffers");
            }
            finally
            {
                _flushSemaphore.Release();
            }
        }

        await FlushAggregatorAsync().ConfigureAwait(false);
    }

    private async Task FlushAggregatorAsync()
    {
        if (!await _flushSemaphore.WaitAsync(_flushSemaphoreWaitTime).ConfigureAwait(false))
        {
            Log.Warning("Data streams flush timeout");
            return;
        }

        List<ArraySegment<byte>>? servicePayloads;
        try
        {
            servicePayloads = await WriteToApiAsync().ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            Log.Error(ex, "An error occured while writing data streams");
            return;
        }
        finally
        {
            _flushSemaphore.Release();
        }

        // Payloads for override services are sent after releasing the semaphore, so the queue keeps draining
        // into the aggregators while they upload.
        if (servicePayloads is not null)
        {
            foreach (var payload in servicePayloads)
            {
                try
                {
                    await SendAsync(payload).ConfigureAwait(false);
                }
                catch (Exception ex)
                {
                    Log.Error(ex, "An error occured while writing data streams");
                }
            }
        }

        FlushComplete?.Invoke(this, EventArgs.Empty);
    }

    /// <summary>
    /// Sends the application's payload, and returns the payloads for override services, serialized into their own
    /// buffers, for the caller to send once the flush semaphore is released.
    /// </summary>
    private async Task<List<ArraySegment<byte>>?> WriteToApiAsync()
    {
        // This method blocks ingestion of new stats points into the aggregator,
        // but they will continue to be added to the queue, and will be processed later
        // Default buffer capacity matches Java implementation:
        // https://cs.github.com/DataDog/dd-trace-java/blob/3386bd137e58ed7450d1704e269d3567aeadf4c0/dd-trace-core/src/main/java/datadog/trace/core/datastreams/MsgPackDatastreamsPayloadWriter.java?q=MsgPackDatastreamsPayloadWriter#L28
        _serializationBuffer ??= new MemoryStream(capacity: 512 * 1024);

        var flushTimeNs = _processExit.Task.IsCompleted
                              ? long.MaxValue // flush all buckets
                              : DateTimeOffset.UtcNow.ToUnixTimeNanoseconds(); // don't flush current bucket

        if (TrySerialize(_aggregator, flushTimeNs))
        {
            // This flushes on the same thread as the processing loop
            await SendAsync(new ArraySegment<byte>(_serializationBuffer.GetBuffer(), offset: 0, (int)_serializationBuffer.Length)).ConfigureAwait(false);
        }

        // A payload carries a single service, so each override service is sent as its own payload.
        if (_serviceAggregators.Count == 0)
        {
            return null;
        }

        List<ArraySegment<byte>>? servicePayloads = null;
        List<string>? drained = null;
        foreach (var serviceAggregator in _serviceAggregators)
        {
            if (TrySerialize(serviceAggregator.Value, flushTimeNs))
            {
                (servicePayloads ??= []).Add(new ArraySegment<byte>(_serializationBuffer.ToArray()));
            }

            if (!serviceAggregator.Value.HasPendingStats)
            {
                (drained ??= []).Add(serviceAggregator.Key);
            }
        }

        // Release aggregators with nothing left to send, so services that stop reporting don't keep memory.
        // A service that reports again gets a new aggregator.
        if (drained is not null)
        {
            foreach (var service in drained)
            {
                _serviceAggregators.Remove(service);
            }
        }

        return servicePayloads;
    }

    private DataStreamsAggregator AggregatorFor(string? serviceOverride)
    {
        if (serviceOverride is null)
        {
            return _aggregator;
        }

        if (!_serviceAggregators.TryGetValue(serviceOverride, out var aggregator))
        {
            aggregator = _aggregator.ForService(serviceOverride);
            _serviceAggregators[serviceOverride] = aggregator;
        }

        return aggregator;
    }

    // Serializes the aggregator's ready buckets into _serializationBuffer. Returns whether there's a payload to send.
    [MemberNotNull(nameof(_serializationBuffer))]
    private bool TrySerialize(DataStreamsAggregator aggregator, long flushTimeNs)
    {
        _serializationBuffer ??= new MemoryStream(capacity: 512 * 1024);
        bool wasDataWritten;
        _serializationBuffer.SetLength(0); // reset the stream
        using (var gzip = new GZipStream(_serializationBuffer, CompressionLevel.Fastest, leaveOpen: true))
        {
            wasDataWritten = aggregator.Serialize(gzip, flushTimeNs);
        }

        return wasDataWritten && (Volatile.Read(ref _isSupported) == SupportState.Supported);
    }

    private async Task SendAsync(ArraySegment<byte> data)
    {
        var success = await _api.SendAsync(data).ConfigureAwait(false);

        var dropCount = Interlocked.Exchange(ref _pointsDropped, 0);
        if (success)
        {
            Log.Debug("Flushed {Count}bytes to data streams intake. {Dropped} points were dropped since last flush", data.Count, dropCount);
        }
        else
        {
            Log.Warning("Error flushing {Count}bytes to data streams intake. {Dropped} points were dropped since last flush", data.Count, dropCount);
        }
    }

    private void ProcessQueueLoop()
    {
        while (true)
        {
            _drainSignal.Wait(DrainTimeoutMs);
            _drainSignal.Reset();

            if (!_flushSemaphore.Wait(_flushSemaphoreWaitTime))
            {
                if (_processExit.Task.IsCompleted)
                {
                    return;
                }

                continue;
            }

            try
            {
                while (_buffer.TryDequeue(out var statsPoint))
                {
                    AggregatorFor(statsPoint.ServiceOverride).Add(in statsPoint);
                }

                while (_backlogBuffer.TryDequeue(out var backlogPoint))
                {
                    _aggregator.AddBacklog(in backlogPoint);
                }

                while (_transactionBuffer.TryDequeue(out var transactionPoint))
                {
                    if (!_aggregator.AddTransaction(in transactionPoint))
                    {
                        Interlocked.Increment(ref _pointsDropped);
                    }
                }

                if (_aggregator.ShouldFlushTransactions)
                {
                    RequestFlush();
                }
            }
            catch (Exception ex)
            {
                Log.Error(ex, "An error occured in the data streams processing thread");
            }
            finally
            {
                _flushSemaphore.Release();
            }

            if (_processExit.Task.IsCompleted)
            {
                return;
            }
        }
    }

    private void HandleConfigUpdate(AgentConfiguration config)
    {
        var isSupported = string.IsNullOrEmpty(config.DataStreamsMonitoringEndpoint)
                              ? SupportState.Unsupported
                              : SupportState.Supported;
        var wasSupported = Volatile.Read(ref _isSupported);

        if (isSupported != wasSupported)
        {
            _isSupported = isSupported;
            if (isSupported == SupportState.Supported)
            {
                Log.Information("Data streams monitoring supported, enabling flush");
            }
            else
            {
                const string msg = "Data streams monitoring was enabled but is not supported by the Agent. Disabling Data streams. " +
                          "Consider upgrading your Datadog Agent to at least version 7.34.0+";
                if (_isInDefaultState)
                {
                    Log.Information(msg);
                }
                else
                {
                    Log.Warning(msg);
                }
            }
        }
    }

    private static class SupportState
    {
        public const int Unknown = 0;
        public const int Supported = 1;
        public const int Unsupported = 2;
    }
}
