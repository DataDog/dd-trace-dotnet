// <copyright file="ExposureApi.cs" company="Datadog">
// Unless explicitly stated otherwise all files in this repository are licensed under the Apache 2 License.
// This product includes software developed at Datadog (https://www.datadoghq.com/). Copyright 2017 Datadog, Inc.
// </copyright>
#nullable enable

using System;
using System.Collections.Generic;
using System.Diagnostics.CodeAnalysis;
using System.Threading;
using System.Threading.Tasks;
using Datadog.Trace.Configuration;
using Datadog.Trace.FeatureFlags.Evp;
using Datadog.Trace.FeatureFlags.Exposure.Model;
using Datadog.Trace.Logging;
using Datadog.Trace.SourceGenerators;
using Datadog.Trace.Vendors.Newtonsoft.Json;
using Datadog.Trace.Vendors.Newtonsoft.Json.Serialization;

namespace Datadog.Trace.FeatureFlags.Exposure;

internal sealed class ExposureApi : IDisposable
{
    private const int DefaultCapacity = 1 << 16; // 65536 elements
    private const int DefaultBatchSize = 1_000;
    private static readonly TimeSpan DefaultSendInterval = TimeSpan.FromSeconds(10);
    private static readonly TimeSpan DefaultShutdownTimeout = TimeSpan.FromSeconds(10);

    [TestingAndPrivateOnly]
    internal static readonly JsonSerializerSettings SerializerSettings = new()
    {
        NullValueHandling = NullValueHandling.Include,
        ContractResolver = new DefaultContractResolver
        {
            NamingStrategy = new SnakeCaseNamingStrategy(),
        }
    };

    private readonly TaskCompletionSource<bool> _processExit = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly object _lifecycleLock = new();
    private readonly TimeSpan _sendInterval;
    private readonly TimeSpan _shutdownTimeout;
    private readonly int _queueCapacity;
    private readonly int _batchSize;
    private readonly Queue<ExposureEvent> _exposures = new Queue<ExposureEvent>();
    private readonly ExposureCache _exposureCache = new ExposureCache(DefaultCapacity);
    private readonly FeatureFlagsEvpTransport _transport;
    private readonly IDisposable _settingsSubscription;
    private readonly IDatadogLogger _log;
    private readonly bool _datadogLoggingEnabled;
    private readonly Action? _queueAdmissionCallback;

    private Dictionary<string, string> _context;
    private Task? _sendLoopTask;
    private bool _disposed;

    internal ExposureApi(
        TracerSettings tracerSettings,
        FeatureFlagsEvpTransport transport,
        TimeSpan? sendInterval = null,
        TimeSpan? shutdownTimeout = null,
        IDatadogLogger? logger = null,
        int queueCapacity = DefaultCapacity,
        int batchSize = DefaultBatchSize)
    {
        if (queueCapacity <= 0)
        {
            throw new ArgumentOutOfRangeException(nameof(queueCapacity));
        }

        if (batchSize <= 0)
        {
            throw new ArgumentOutOfRangeException(nameof(batchSize));
        }

        _log = logger ?? DatadogLogging.GetLoggerFor(typeof(ExposureApi));
        _transport = transport;
        _sendInterval = sendInterval ?? DefaultSendInterval;
        _shutdownTimeout = shutdownTimeout ?? DefaultShutdownTimeout;
        _queueCapacity = queueCapacity;
        _batchSize = batchSize;
        _datadogLoggingEnabled = tracerSettings.FeatureFlags.ExposuresDatadogLoggingEnabled;
        UpdateContext(tracerSettings.Manager.InitialMutableSettings);

        _settingsSubscription = tracerSettings.Manager.SubscribeToChanges(changes =>
        {
            if (changes.UpdatedMutable is { } mutable)
            {
                UpdateContext(mutable);
            }
        });

        [MemberNotNull(nameof(_context))]
        void UpdateContext(MutableSettings settings)
        {
            _log.Debug("ExposureApi::UpdateContext -> Applying settings");
            var context = FeatureFlagEvaluationContext.Create(settings);
            Interlocked.Exchange(ref _context!, context);
        }
    }

    [TestingAndPrivateOnly]
    internal ExposureApi(
        TracerSettings tracerSettings,
        FeatureFlagsEvpTransport transport,
        TimeSpan? sendInterval,
        TimeSpan? shutdownTimeout,
        Action queueAdmissionCallback)
        : this(tracerSettings, transport, sendInterval, shutdownTimeout)
    {
        _queueAdmissionCallback = queueAdmissionCallback;
    }

    [TestingOnly]
    internal Queue<ExposureEvent> GetQueueForTesting() => _exposures;

    public void Dispose()
    {
        Task? sendLoopTask;
        lock (_lifecycleLock)
        {
            if (_disposed)
            {
                return;
            }

            _disposed = true;
            _processExit.TrySetResult(true);
            sendLoopTask = _sendLoopTask;
        }

        if (sendLoopTask is not null)
        {
            // A timed wait still expires when ThreadPool timers cannot run. WhenAny prevents a
            // faulted or canceled send loop from propagating an exception out of Dispose.
            if (!Task.WhenAny(sendLoopTask).Wait(_shutdownTimeout))
            {
                _log.Warning<double>("Could not finish flushing Feature Flags exposures within {TimeoutMs}ms before process end; exposures not yet delivered may be lost", _shutdownTimeout.TotalMilliseconds);
            }
        }

        _settingsSubscription.Dispose();
    }

    private async Task SendLoopAsync()
    {
        _log.Debug("ExposureApi::SendLoopAsync -> Enter");
        while (!_processExit.Task.IsCompleted)
        {
            await FlushPendingAsync().ConfigureAwait(false);

            try
            {
                await Task.WhenAny(_processExit.Task, Task.Delay(_sendInterval)).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                // We are shutting down, so don't do anything about it
            }
        }

        // Dispose signals the loop and then waits for this bounded final flush. This prevents the
        // common short-lived-process loss mode without allowing shutdown to hang indefinitely.
        var flushed = await FlushPendingAsync().ConfigureAwait(false);
        _log.Debug<int>("Feature Flags: final exposure flush handed {ExposureCount} exposure(s) to the transport; see transport outcome", flushed);
        _log.Debug("ExposureApi::SendLoopAsync -> Exit");
    }

    /// <summary>
    /// Sends what is queued, and returns how many exposures it handed to the transport. Handing them
    /// over is not delivery: the transport reports the outcome of the request.
    /// </summary>
    private async Task<int> FlushAsync()
    {
        try
        {
            var payload = TryGetPayload();
            if (payload is not null)
            {
                _log.Debug<int>("Feature Flags: sending a batch of {ExposureCount} exposure(s)", payload.Exposures.Count);
                await _transport.SendAsync(payload, FeatureFlagsEvpTransport.ExposureIntakePath, SerializerSettings).ConfigureAwait(false);
                return payload.Exposures.Count;
            }
        }
        catch (Exception ex)
        {
            _log.Error(ex, "Error while sending Feature Flags exposures");
        }

        return 0;
    }

    private async Task<int> FlushPendingAsync()
    {
        int batchCount;
        lock (_exposures)
        {
            batchCount = _exposures.Count == 0 ? 0 : ((_exposures.Count - 1) / _batchSize) + 1;
        }

        var flushed = 0;
        for (var i = 0; i < batchCount; i++)
        {
            flushed += await FlushAsync().ConfigureAwait(false);
        }

        return flushed;
    }

    private ExposuresRequest? TryGetPayload()
    {
        List<ExposureEvent> exposures;
        lock (_exposures)
        {
            if (_exposures.Count == 0)
            {
                // nothing to do, skip send
                return null;
            }

            var count = Math.Min(_batchSize, _exposures.Count);
            exposures = new List<ExposureEvent>(count);
            for (var i = 0; i < count; i++)
            {
                exposures.Add(_exposures.Dequeue());
            }
        }

        return new ExposuresRequest(Volatile.Read(ref _context), exposures);
    }

    /// <summary>
    /// Records the subject and returns whether this exposure repeats one already recorded: the same
    /// flag, allocation, variant and serial id. The exposure is queued for Datadog only when it is
    /// new and Datadog logging is enabled; an exposure rejected by the bounded queue is not recorded,
    /// so it can be retried. With Datadog logging off the cache still records exposures, so customers
    /// recording them themselves receive the same deduplication verdicts.
    /// </summary>
    public ExposureRecordResult SendExposure(in ExposureEvent exposure)
    {
        bool stopped;
        var full = false;
        var isNew = false;

        lock (_lifecycleLock)
        {
            stopped = _disposed;
            if (!stopped)
            {
                if (!_datadogLoggingEnabled)
                {
                    isNew = _exposureCache.Add(exposure);
                }
                else if (_exposureCache.Contains(exposure))
                {
                    // Preserve the cache's LRU behavior for repeats without admitting another event.
                    _exposureCache.Add(exposure);
                }
                else
                {
                    _queueAdmissionCallback?.Invoke();
                    lock (_exposures)
                    {
                        full = _exposures.Count >= _queueCapacity;
                        if (!full)
                        {
                            _exposures.Enqueue(exposure);
                            isNew = _exposureCache.Add(exposure);
                        }
                    }
                }

                if (_sendLoopTask is null && _datadogLoggingEnabled)
                {
                    _sendLoopTask = Task.Run(SendLoopAsync);
                    _ = _sendLoopTask.ContinueWith(
                        t => _log.Error(t.Exception, "FeatureFlags Exposure send loop failed"),
                        CancellationToken.None,
                        TaskContinuationOptions.OnlyOnFaulted,
                        TaskScheduler.Default);
                }
            }
        }

        // Logged after the lock is released, so writing the line never holds up another evaluation.
        // Queued is not delivered: the flush that sends it reports the outcome.
        if (stopped)
        {
            _log.Debug<string>("Feature Flags: exposure for {FlagKey} dropped: exposure reporting has stopped", exposure.Flag.Key);
        }
        else if (full)
        {
            _log.Debug<string>("Feature Flags: exposure for {FlagKey} dropped: exposure queue is full", exposure.Flag.Key);
        }
        else if (!isNew)
        {
            _log.Debug<string, string>(
                "Feature Flags: exposure for {FlagKey} not queued: subject {TargetingKey} already has an identical exposure recorded",
                exposure.Flag.Key,
                exposure.Subject.Id);
        }
        else if (!_datadogLoggingEnabled)
        {
            _log.Debug<string>("Feature Flags: exposure for {FlagKey} recorded but not queued: Datadog exposure logging is disabled", exposure.Flag.Key);
        }
        else
        {
            _log.Debug<string, string, string, string>(
                "Feature Flags: exposure for {FlagKey} queued for the next flush (allocation={AllocationKey}, variant={VariantKey}, subject={TargetingKey})",
                exposure.Flag.Key,
                exposure.Allocation.Key,
                exposure.Variant.Key,
                exposure.Subject.Id);
        }

        return stopped || full ? ExposureRecordResult.NotRecorded : isNew ? ExposureRecordResult.New : ExposureRecordResult.Repeat;
    }

    private sealed class ExposuresRequest(Dictionary<string, string> context, List<ExposureEvent> exposures)
    {
        public Dictionary<string, string> Context { get; } = context;

        public List<ExposureEvent> Exposures { get; } = exposures;
    }
}
