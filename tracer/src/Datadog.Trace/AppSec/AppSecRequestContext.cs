// <copyright file="AppSecRequestContext.cs" company="Datadog">
// Unless explicitly stated otherwise all files in this repository are licensed under the Apache 2 License.
// This product includes software developed at Datadog (https://www.datadoghq.com/). Copyright 2017 Datadog, Inc.
// </copyright>

#nullable enable

using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Threading;
using Datadog.Trace.AppSec.Rasp;
using Datadog.Trace.AppSec.Waf;
using Datadog.Trace.AppSec.WafEncoding;
using Datadog.Trace.Logging;
using Datadog.Trace.SourceGenerators;
using Datadog.Trace.Tagging;
using Datadog.Trace.Telemetry;
using Datadog.Trace.Util.Json;
using Datadog.Trace.Vendors.Newtonsoft.Json;

namespace Datadog.Trace.AppSec;

internal sealed partial class AppSecRequestContext
{
    private const string StackKey = "_dd.stack";
    private const string ExploitStackKey = "exploit";
    private const string VulnerabilityStackKey = "vulnerability";
    private const string AppsecKey = "appsec";
    private static readonly IDatadogLogger Log = DatadogLogging.GetLoggerFor<AppSecRequestContext>();
    private readonly object _sync = new();
    private readonly RaspMetricsHelper? _raspMetricsHelper = Security.Instance.RaspEnabled ? new RaspMetricsHelper() : null;
    private readonly List<object> _wafSecurityEvents = new();
    private readonly ConcurrentDictionary<ulong, bool> _sampledHttpClientRequests = new();
    private int _wafTimeout;
    private int? _wafError;
    private int? _wafRaspError;
    private TruncationInfo _truncation;
    private Dictionary<string, List<Dictionary<string, object>>>? _raspStackTraces;

    internal void CloseWebSpan(Span span) => CloseWebSpan(span, TelemetryFactory.Metrics);

    [TestingAndPrivateOnly]
    internal void CloseWebSpan(Span span, IMetricsTelemetryCollector metrics)
    {
        lock (_sync)
        {
            if (_wafSecurityEvents.Count > 0)
            {
                // Older version of the Agent doesn't support meta struct
                // Fallback to the _dd.appsec.json tag
                if (Security.Instance.IsMetaStructSupported())
                {
                    span.SetMetaStruct(AppsecKey, MetaStructHelper.ObjectToByteArray(new Dictionary<string, List<object>> { { "triggers", _wafSecurityEvents } }));
                }
                else
                {
                    var triggers = JsonHelper.SerializeObject(_wafSecurityEvents);
                    span.Tags.SetTag(Tags.AppSecJson, "{\"triggers\":" + triggers + "}");
                }
            }

            if (_wafTimeout > 0)
            {
                span.Tags.SetMetric(Metrics.WafTimeouts, _wafTimeout);
            }

            if (_wafError != null)
            {
                span.Tags.SetMetric(Metrics.WafError, _wafError);
            }

            if (_wafRaspError != null)
            {
                span.Tags.SetMetric(Metrics.RaspWafError, _wafRaspError);
            }

            if (_raspStackTraces?.Count > 0)
            {
                span.SetMetaStruct(StackKey, MetaStructHelper.ObjectToByteArray(_raspStackTraces));
            }

            _raspMetricsHelper?.GenerateRaspSpanMetricTags(span.Tags);
            SetTruncationMetrics(span);
            ReportWafRequests(span, metrics);
        }
    }

    private void SetTruncationMetrics(Span span)
    {
        // CloseWebSpan already holds _sync, the lock is reentrant
        lock (_sync)
        {
            if (_truncation.StringLength > 0)
            {
                span.Tags.SetMetric(Metrics.AppSecTruncatedStringLength, _truncation.StringLength);
            }

            if (_truncation.ContainerSize > 0)
            {
                span.Tags.SetMetric(Metrics.AppSecTruncatedContainerSize, _truncation.ContainerSize);
            }

            if (_truncation.ContainerDepth > 0)
            {
                span.Tags.SetMetric(Metrics.AppSecTruncatedContainerDepth, _truncation.ContainerDepth);
            }
        }
    }

    /// <summary>
    /// Records what the encoder truncated in the input of a WAF run, reported on the root span as the largest of the request
    /// </summary>
    internal void AddTruncation(in TruncationInfo truncation)
    {
        if (!truncation.Truncated)
        {
            return;
        }

        lock (_sync)
        {
            _truncation.Add(in truncation);
        }
    }

    internal void CheckWAFError(IResult result, bool isRasp)
    {
        if (result.Timeout)
        {
            _wafTimeout++;
        }

        var code = (int)result.ReturnCode;
        int? existingValue = isRasp ? _wafRaspError : _wafError;
        if (code < 0 && (existingValue == null || existingValue < code))
        {
            if (isRasp)
            {
                _wafRaspError = code;
            }
            else
            {
                _wafError = code;
            }
        }

        AddTruncation(result.Truncation);
    }

    internal void AddRaspSpanMetrics(ulong totalDuration, ulong totalDurationWithBindings, bool timeout)
    {
        lock (_sync)
        {
            _raspMetricsHelper?.AddRaspSpanMetrics(totalDuration, totalDurationWithBindings, timeout);
        }
    }

    internal void AddWafSecurityEvents(IReadOnlyCollection<object> events)
    {
        lock (_sync)
        {
            _wafSecurityEvents.AddRange(events);
        }
    }

    internal void AddRaspStackTrace(Dictionary<string, object> stackTrace, int maxStackTraces)
    {
        AddStackTrace(ExploitStackKey, stackTrace, maxStackTraces);
    }

    internal void AddVulnerabilityStackTrace(Dictionary<string, object> stackTrace, int maxStackTraces)
    {
        AddStackTrace(VulnerabilityStackKey, stackTrace, maxStackTraces);
    }

    internal void AddStackTrace(string stackCategory, Dictionary<string, object> stackTrace, int maxStackTraces)
    {
        lock (_sync)
        {
            _raspStackTraces ??= new();

            if (!_raspStackTraces.TryGetValue(stackCategory, out var value))
            {
                _raspStackTraces.Add(stackCategory, new());
            }
            else if (maxStackTraces > 0 && value.Count >= maxStackTraces)
            {
                return;
            }

            _raspStackTraces[stackCategory].Add(stackTrace);
        }
    }

    public bool IsHttpClientRequestSampled(ulong id)
    {
        if (_sampledHttpClientRequests.TryGetValue(id, out bool value))
        {
            return value;
        }

        if (Security.Instance.SampleDownstreamRequest(this, id))
        {
            if (_sampledHttpClientRequests.Count < Security.Instance.ApiSecurityMaxDownstreamRequestBodyAnalysis)
            {
                _sampledHttpClientRequests[id] = true;
                return true;
            }
        }

        _sampledHttpClientRequests[id] = false;
        return false;
    }
}

internal partial class AppSecRequestContext
{
    // dedicated lock: _sync is held while CloseWebSpan serializes
    private readonly object _contextSync = new();

    private bool _isAdditiveContextDisposed;

    private int _requestAddressesSent;

    private int _responseScanned;

    private bool _isBlocked;

    private bool _reportedExternalWafsRequestHeaders;

    private IContext? _context;

    internal bool IsBlocked => _isBlocked;

    internal bool IsReportedExternalWafsRequestHeaders => _reportedExternalWafsRequestHeaders;

    internal static AppSecRequestContext CreateWithDisposedAdditiveContext()
        => new() { _isAdditiveContextDisposed = true };

    internal void MarkBlocked()
    {
        _isBlocked = true;
    }

    internal void MarkReportedExternalWafsRequestHeaders()
    {
        _reportedExternalWafsRequestHeaders = true;
    }

    /// <summary>
    /// The WAF keeps the addresses it was given for the whole life of the context, so the request address
    /// set only has to be supplied once: a later run of the same request re-evaluates the rules and
    /// processors that need them against the values already stored. Returns true only for the first
    /// caller, which is the one that has to supply them.
    /// </summary>
    internal bool ShouldSendRequestAddresses() => Interlocked.CompareExchange(ref _requestAddressesSent, 1, 0) == 0;

    /// <summary>
    /// Returns true only for the first caller, which is the one that has to send the response addresses.
    /// The response start hook only exists for Kestrel and IIS, so every other server relies on the
    /// end of request fallback, which is also what covers a response that never started.
    /// </summary>
    internal bool ShouldScanResponse() => Interlocked.CompareExchange(ref _responseScanned, 1, 0) == 0;

    /// <summary>
    /// Disposes the WAF's context stored in HttpContext.Items[]. If it doesn't exist, nothing happens, no crash
    /// </summary>
    internal void DisposeAdditiveContext()
    {
        lock (_contextSync)
        {
            _context?.Dispose();
            _isAdditiveContextDisposed = true;
        }
    }

    internal void CloseSubcontext(ulong subcontextId)
    {
        lock (_contextSync)
        {
            if (!_isAdditiveContextDisposed)
            {
                _context?.CloseSubcontext(subcontextId);
            }
        }
    }

    // raspAddress is set for a RASP run only, and a context that cannot be handed out is then reported
    // under it. The cause is captured while _contextSync is held because it is not observable
    // afterwards: a concurrent disposal would make an ended request and a failed creation look alike.
    internal IContext? GetOrCreateAdditiveContext(Security security, string? raspAddress = null)
    {
        IContext? context;
        var outcome = WafOutcome.Success;

        lock (_contextSync)
        {
            if (_isAdditiveContextDisposed)
            {
                outcome = WafOutcome.RequestEnded;
                context = null;
            }
            else
            {
                // an already created context keeps the Success it was handed out with
                context = _context ??= security.CreateAdditiveContext(out outcome, raspAddress is not null);
            }
        }

        if (outcome is WafOutcome.RequestEnded)
        {
            Log.Debug("Additive context was requested when already disposed");
        }

        if (raspAddress is not null)
        {
            RaspModule.RecordRaspOutcome(raspAddress, outcome);
        }

        return context;
    }
}
