// <copyright file="StatsAggregator.cs" company="Datadog">
// Unless explicitly stated otherwise all files in this repository are licensed under the Apache 2 License.
// This product includes software developed at Datadog (https://www.datadoghq.com/). Copyright 2017 Datadog, Inc.
// </copyright>

using System;
using System.Collections.Generic;
using System.Linq;
using System.Runtime.CompilerServices;
using System.Threading;
using System.Threading.Tasks;
using Datadog.Trace.Agent.DiscoveryService;
using Datadog.Trace.Agent.TraceSamplers;
using Datadog.Trace.Configuration;
using Datadog.Trace.DogStatsd;
using Datadog.Trace.Logging;
using Datadog.Trace.PlatformHelpers;
using Datadog.Trace.Processors;
using Datadog.Trace.SourceGenerators;
using Datadog.Trace.Tagging;
using Datadog.Trace.Telemetry;
using Datadog.Trace.Telemetry.Metrics;
using Datadog.Trace.Util;

namespace Datadog.Trace.Agent
{
    internal sealed class StatsAggregator : IStatsAggregator
    {
        private const int BufferCount = 2;

        private const int AdditionalTagMaxValueLength = 200;
        internal const string BlockedByTracerSentinel = "tracer_blocked_value";

        // Default matches the Go agent's MaxResourceLen; when the
        // agent advertises the "big_resource" feature flag it can store larger resource names.
        private const int DefaultMaxResourceLengthBytes = 5000;
        private const int BigResourceMaxResourceLengthBytes = 15000;
        private const string BigResourceFeatureFlag = "big_resource";

        private static readonly IDatadogLogger Log = DatadogLogging.GetLoggerFor<StatsAggregator>();
        private static readonly List<byte[]> EmptyTags = [];
        private static readonly List<byte[]> BlockedByTracerSentinelList = ["tracer_blocked_value"u8.ToArray()];

        private static readonly StatsAggregationKey OverflowKey = new(
            resource: BlockedByTracerSentinel,
            service: BlockedByTracerSentinel,
            operationName: BlockedByTracerSentinel,
            type: BlockedByTracerSentinel,
            httpStatusCode: 0,
            isSyntheticsRequest: false,
            spanKind: BlockedByTracerSentinel,
            isError: false,
            isTopLevel: false,
            isTraceRoot: null,
            httpMethod: BlockedByTracerSentinel,
            httpEndpoint: BlockedByTracerSentinel,
            grpcStatusCode: string.Empty,
            serviceSource: BlockedByTracerSentinel,
            peerTagsHash: 0,
            additionalMetricTagsHash: 0,
            truncatedFields: StatsCardinalityTruncatedFields.None)
        {
            CardinalityLimitedFields = StatsCardinalityLimitedFields.All,
        };

        private static readonly byte[] PeerTagSeparator = [0];
        private static readonly byte[] BaseServiceUtf8Prefix = EncodingHelpers.Utf8NoBom.GetBytes(Tags.BaseService + ":");

        private readonly StatsBuffer[] _buffers;

        private readonly IApi _api;
        private readonly bool _isOtlp;
        private readonly ObfuscatorTraceProcessor _obfuscatorProcessor;

        private readonly TaskCompletionSource<bool> _processExit;

        private readonly TimeSpan _bucketDuration;

        private readonly Task _flushTask;

        private readonly IDiscoveryService _discoveryService;
        private readonly IStatsdManager _statsd;

        private readonly PrioritySampler _prioritySampler;
        private readonly ErrorSampler _errorSampler;
        private readonly RareSampler _rareSampler;
        private readonly AnalyticsEventsSampler _analyticsEventSampler;
        private readonly IDisposable _settingSubscription;
        private readonly AdditionalTagKey[] _additionalTagKeys;
        private readonly int _bucketsCardinalityLimit;

        private int _currentBuffer;

        private int _tracerObfuscationVersion;
        private TraceFilter _traceFilter;
        private PeerTagLookup _peerTagLookup = PeerTagLookup.Empty;
        private int _computeStatsState;

        private int _maxResourceLengthBytes = DefaultMaxResourceLengthBytes;

        private bool _traceMetricsEnabled;

        internal StatsAggregator(IApi api, TracerSettings settings, IDiscoveryService discoveryService, IStatsdManager statsd, bool isOtlp)
        {
            _api = api;
            _isOtlp = isOtlp;
            _statsd = statsd;
            _processExit = new TaskCompletionSource<bool>();
            _bucketDuration = TimeSpan.FromSeconds(settings.StatsComputationInterval);
            _buffers = new StatsBuffer[BufferCount];
            _obfuscatorProcessor = new ObfuscatorTraceProcessor();

            _prioritySampler = new PrioritySampler();
            _errorSampler = new ErrorSampler();
            _rareSampler = new RareSampler(settings, this);
            _analyticsEventSampler = new AnalyticsEventsSampler();
            _bucketsCardinalityLimit = settings.StatsComputationBucketsCardinalityLimit;

            // StatsAdditionalTags is already deduplicated, sorted, and capped.
            // Pre-encode the UTF-8 key prefixes so BuildKey can hash without per-call string encoding.
            var additionalTagCount = settings.StatsAdditionalTags.Length;
            if (additionalTagCount == 0)
            {
                _additionalTagKeys = [];
            }
            else
            {
                _additionalTagKeys = new AdditionalTagKey[additionalTagCount];
                for (var i = 0; i < additionalTagCount; i++)
                {
                    _additionalTagKeys[i] = new AdditionalTagKey(settings.StatsAdditionalTags[i]);
                }
            }

            // Create with the initial mutable settings, but be aware that this could change later
            var header = new ClientStatsPayload(settings.Manager.InitialMutableSettings)
            {
                HostName = HostMetadata.Instance.Hostname,
            };

            _traceMetricsEnabled = settings.Manager.InitialMutableSettings.TracerMetricsEnabled;
            _statsd.SetRequired(StatsdConsumer.StatsAggregator, _traceMetricsEnabled);

            _settingSubscription = settings.Manager.SubscribeToChanges(changes =>
            {
                if (changes.UpdatedMutable is { } mutable)
                {
                    header.UpdateDetails(mutable);

                    if (mutable.TracerMetricsEnabled != changes.PreviousMutable.TracerMetricsEnabled)
                    {
                        Volatile.Write(ref _traceMetricsEnabled, mutable.TracerMetricsEnabled);
                        _statsd.SetRequired(StatsdConsumer.StatsAggregator, mutable.TracerMetricsEnabled);
                    }
                }
            });

            var initialTimestampNs = DateTimeOffset.UtcNow.ToUnixTimeNanoseconds();
            for (int i = 0; i < _buffers.Length; i++)
            {
                var cardinalityLimiter = new StatsCardinalityLimiter(settings);
                var cardinalityReporter = new StatsCardinalityReporter(TelemetryFactory.Metrics);
                _buffers[i] = _isOtlp
                                  ? new StatsBuffer.OtlpStatsBuffer(header, cardinalityLimiter, cardinalityReporter, initialTimestampNs)
                                  : new StatsBuffer.DatadogStatsBuffer(header, cardinalityLimiter, cardinalityReporter, initialTimestampNs);
            }

            _flushTask = Task.Run(Flush);
            _ = _flushTask.ContinueWith(t => Log.Error(t.Exception, "Error in StatsAggregator"), TaskContinuationOptions.OnlyOnFaulted);

            if (_isOtlp)
            {
                CanComputeStats = true;
            }
            else
            {
                _discoveryService = discoveryService;
                discoveryService.SubscribeToChanges(HandleConfigUpdate);
            }
        }

        private static ReadOnlySpan<byte> BlockedByTracerSentinelUtf8 => "tracer_blocked_value"u8;

        /// <summary>
        /// Gets the current buffer.
        /// StatsBuffer is not thread-safe, this property is not intended to be used outside of the class,
        /// except for tests.
        /// </summary>
        [TestingAndPrivateOnly]
        internal StatsBuffer CurrentBuffer => _buffers[_currentBuffer];

        public bool? CanComputeStats
        {
            // convert between -1 = false, 0 = null, 1 = true because we can't use volatile with a bool?
            get => Volatile.Read(ref _computeStatsState) switch { 1 => true, -1 => false, _ => null, };
            private set => Volatile.Write(ref _computeStatsState, value switch { true => 1, false => -1, _ => 0, });
        }

        public static IStatsAggregator Create(IApi api, TracerSettings settings, IDiscoveryService discoveryService, IStatsdManager statsd, bool isOtlp)
        {
            var enabled = isOtlp ? settings.OtelTracesSpanMetricsEnabled : settings.StatsComputationEnabled;
            return enabled ? new StatsAggregator(api, settings, discoveryService, statsd, isOtlp) : new NullStatsAggregator();
        }

        public Task DisposeAsync()
        {
            _discoveryService?.RemoveSubscription(HandleConfigUpdate);
            _statsd.SetRequired(StatsdConsumer.StatsAggregator, false);
            _processExit.TrySetResult(true);
            _settingSubscription.Dispose();
            return _flushTask;
        }

        [TestingOnly]
        public void Add(params Span[] spans)
        {
            AddRange(new(spans, spans.Length));
        }

        public void AddRange(in SpanCollection spans)
        {
            // Contention around this lock is expected to be very small:
            // AddRange is called from the serialization thread, and concurrent serialization
            // of traces is a rare corner-case (happening only during shutdown).
            // The Flush thread only acquires the lock long enough to swap the metrics buffer.
            lock (_buffers)
            {
                foreach (var span in spans)
                {
                    AddToBuffer(span);
                }
            }
        }

        /// <summary>Processes a trace whose spans have already been normalized.</summary>
        /// <param name="spans">The normalized spans to filter, obfuscate, and sample.</param>
        /// <returns>The keep state of the trace.</returns>
        public TraceKeepState ProcessTrace(ref SpanCollection spans)
        {
            // Follow the same processing steps as the Go tracer
            if (ShouldFilterTrace(in spans))
            {
                return TraceKeepState.Rejected;
            }

            spans = ObfuscateTrace(in spans);

            if (Volatile.Read(ref _tracerObfuscationVersion) == 1)
            {
                TruncateResources(in spans);
            }

            if (!ShouldKeepTrace(in spans))
            {
                return TraceKeepState.AggregateOnly;
            }

            return TraceKeepState.AggregateAndExport; // keep
        }

        private void TruncateResources(in SpanCollection spans)
        {
            var limit = Volatile.Read(ref _maxResourceLengthBytes);
            foreach (var span in spans)
            {
                var resource = span.ResourceName;
                if (TraceUtil.TruncateUTF8(ref resource, limit))
                {
                    span.ResourceName = resource;
                }
            }
        }

        [TestingAndPrivateOnly]
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        internal bool ShouldFilterTrace(in SpanCollection trace)
        {
            var filter = Volatile.Read(ref _traceFilter);
            if (filter is null)
            {
                return false;
            }

            // Find the local root span, searching from the last span, as that's where it normally is
            var traceContext = TraceContext.GetTraceContext(in trace);
            var localRoot = traceContext?.RootSpan;

            if (localRoot is not null && trace.ContainsSpanId(localRoot.SpanId, trace.Count - 1))
            {
                // localRoot is in the trace chunk, so we can apply the filter directly
                return !filter.ShouldKeepTrace(localRoot);
            }

            // local root isn't in the trace chunk (can happen with partial flushing)
            // or we don't have a local root (I don't know when that happens!)
            return false;
        }

        [TestingAndPrivateOnly]
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        internal bool ShouldKeepTrace(in SpanCollection trace)
        {
            // For OTLP, align with the OpenTelemetry SDK behavior to export a trace based
            // solely on its sampling decision.
            if (_isOtlp)
            {
                return _prioritySampler.Sample(in trace);
            }

            // Note: The RareSampler must be run before all other samplers so that
            // the first rare span in the trace chunk (if any) is marked with "_dd.rare".
            // The sampling decision is only used if no other samplers choose to keep the trace chunk.
            bool rareSpanFound = _rareSampler.Sample(in trace);

            return rareSpanFound
                || _prioritySampler.Sample(in trace)
                || _errorSampler.Sample(in trace)
                || _analyticsEventSampler.Sample(in trace);
        }

        [TestingAndPrivateOnly]
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        internal SpanCollection ObfuscateTrace(in SpanCollection trace)
        {
            // Only obfuscate resources when the tracer has negotiated obfuscation responsibility.
            // The tracer currently only supports obfuscation version 1 (SQL, Cassandra, Redis).
            if (Volatile.Read(ref _tracerObfuscationVersion) == 1)
            {
                try
                {
                    return _obfuscatorProcessor.Process(in trace);
                }
                catch (Exception e)
                {
                    Log.Error(e, "Error executing obfuscator trace processor");
                }
            }

            return trace;
        }

        public StatsAggregationKey BuildKey(Span span)
            => BuildKey(span, GetSpanKind(span), Volatile.Read(ref _peerTagLookup), out _, out _);

        /// <summary>
        /// Computes a <see cref="StatsAggregationKey"/> for the given span, including the peer tags hash
        /// and the span-derived additional-tags hash.
        /// The <paramref name="peerTagResults"/> carries context to <see cref="GetEncodedPeerTags(Span, List{PeerTagKey}, in PeerTagResults)"/>
        /// so the cold path can skip re-deriving spanKind/baseService and pre-allocate the result list.
        /// The <paramref name="additionalTagResults"/> carries context to <see cref="GetEncodedAdditionalTags"/>.
        /// </summary>
        [TestingAndPrivateOnly]
        internal StatsAggregationKey BuildKey(Span span, List<PeerTagKey> peerTagKeys, out PeerTagResults peerTagResults, out AdditionalTagResults additionalTagResults)
            => BuildKey(
                span,
                GetSpanKind(span),
                peerTagKeys is { Count: > 0 } ? new PeerTagLookup(peerTagKeys) : PeerTagLookup.Empty,
                out peerTagResults,
                out additionalTagResults);

        /// <summary>
        /// Hashes "keyPrefix + tagValue" using FNV-64.
        /// The <paramref name="keyPrefix"/> is a pre-encoded UTF-8 byte array (e.g. "tagKey:") and is
        /// hashed directly. Only the <paramref name="tagValue"/> needs UTF-8 encoding at call time.
        /// </summary>
        [SkipLocalsInit]
        private static ulong HashTag(byte[] keyPrefix, string tagValue, FnvHash64.Version version, ulong? initialHash = null)
        {
            // Hash the pre-encoded key prefix (e.g. "peer.service:") directly — no encoding needed
            var hash = initialHash is { } h
                ? FnvHash64.GenerateHash(keyPrefix, version, h)
                : FnvHash64.GenerateHash(keyPrefix, version);

            // Now encode and hash just the tag value
            var maxByteCount = EncodingHelpers.Utf8NoBom.GetMaxByteCount(tagValue.Length);
            const int maxStackLimit = 256;

            if (maxByteCount <= maxStackLimit)
            {
                Span<byte> buffer = stackalloc byte[maxStackLimit];
                int written;
#if NETCOREAPP
                written = EncodingHelpers.Utf8NoBom.GetBytes(tagValue, buffer);
#else
                unsafe
                {
                    var tagValueSpan = tagValue.AsSpan();
                    fixed (char* tagValuePointer = tagValueSpan)
                    {
                        fixed (byte* bufferPointer = buffer)
                        {
                            written = EncodingHelpers.Utf8NoBom.GetBytes(tagValuePointer, tagValueSpan.Length, bufferPointer, buffer.Length);
                        }
                    }
                }
#endif
                return FnvHash64.GenerateHash(buffer.Slice(0, written), version, hash);
            }

            var rented = ArrayPool<byte>.Shared.Rent(maxByteCount);
            try
            {
                var written = EncodingHelpers.Utf8NoBom.GetBytes(tagValue, charIndex: 0, charCount: tagValue.Length, rented, byteIndex: 0);
                return FnvHash64.GenerateHash(rented.AsSpan().Slice(0, written), version, hash);
            }
            finally
            {
                ArrayPool<byte>.Shared.Return(rented);
            }
        }

        /// <summary>
        /// Encodes the peer tags for a span into a <see cref="List{T}"/> of UTF-8 byte arrays.
        /// Called only on the cold path (new bucket creation).
        /// Uses <paramref name="results"/> from <see cref="BuildKey(Span, List{PeerTagKey}, out PeerTagResults, out AdditionalTagResults)"/>
        /// to skip re-deriving spanKind/baseService and to pre-allocate the result list.
        /// </summary>
        internal static List<byte[]> GetEncodedPeerTags(Span span, List<PeerTagKey> peerTagKeys, in PeerTagResults results)
            => GetEncodedPeerTags(span, peerTagKeys is { Count: > 0 } ? new PeerTagLookup(peerTagKeys) : PeerTagLookup.Empty, in results);

        private static List<byte[]> GetEncodedPeerTags(Span span, PeerTagLookup peerTagLookup, in PeerTagResults results)
        {
            if (results.BaseService is not null)
            {
                return [EncodeKeyValue(BaseServiceUtf8Prefix, results.BaseService)];
            }

            if (results.PeerTagCount == 0 || peerTagLookup.Count == 0)
            {
                return EmptyTags;
            }

            var otelSemantics = span.OpenTelemetrySemanticsEnabled;
            var extractor = new PeerTagOnlyProcessor(peerTagLookup);
            span.Tags.EnumerateTags(ref extractor, otelSemantics);
            peerTagLookup.AddSupplementalPeerTags(span, otelSemantics, ref extractor.PeerTags);

            var count = extractor.PeerTags.Count;
            if (count == 0)
            {
                return EmptyTags;
            }

            var keys = peerTagLookup.Keys;
            var result = new List<byte[]>(count);
            for (var i = 0; i < count; i++)
            {
                var entry = extractor.PeerTags.GetAt(i);
                var tagValue = IpAddressObfuscationUtil.QuantizePeerIpAddresses(entry.Value);
                result.Add(EncodeKeyValue(keys[entry.Index].Utf8Prefix, tagValue));
            }

            return result;
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private static string GetSpanKind(Span span)
            => span.Tags is InstrumentationTags t ? t.SpanKind : span.GetTag(Tags.SpanKind);

        /// <summary>
        /// Builds a "key:value" UTF-8 byte array by reusing the pre-encoded <paramref name="utf8KeyPrefix"/>
        /// (e.g. "tagKey:") and encoding only <paramref name="tagValue"/> directly into the destination
        /// array — avoiding both the intermediate interpolated string and re-encoding the key prefix.
        /// </summary>
        private static byte[] EncodeKeyValue(byte[] utf8KeyPrefix, string tagValue)
        {
            var valueByteCount = EncodingHelpers.Utf8NoBom.GetByteCount(tagValue);
            var encoded = new byte[utf8KeyPrefix.Length + valueByteCount];

            // Copy the already-encoded "key:" bytes, then encode the value straight after them.
            Buffer.BlockCopy(utf8KeyPrefix, 0, encoded, 0, utf8KeyPrefix.Length);
            EncodingHelpers.Utf8NoBom.GetBytes(tagValue, charIndex: 0, charCount: tagValue.Length, encoded, byteIndex: utf8KeyPrefix.Length);

            return encoded;
        }

        private StatsAggregationKey BuildKey(Span span, string spanKind, PeerTagLookup peerTagLookup, out PeerTagResults peerTagResults, out AdditionalTagResults additionalTagResults)
        {
            // Based on https://github.com/DataDog/datadog-agent/blob/ce22e11ee71e55be717b9d9a3f8f3d7721a9c6d7/pkg/trace/stats/aggregation.go
            spanKind ??= string.Empty;
            var isTraceRoot = span.Context.ParentId is null or 0;
            var otelSemantics = span.OpenTelemetrySemanticsEnabled;

            var hasTypedHttpMethod = span.Tags is IHasHttpMethod;
            var httpMethod = hasTypedHttpMethod ? ((IHasHttpMethod)span.Tags).HttpMethod : null;

            var hasTypedStatusCode = span.Tags is IHasStatusCode;
            var httpStatusCode = hasTypedStatusCode ? ((IHasStatusCode)span.Tags).HttpStatusCode ?? 0 : 0;

            var needBaseService = string.IsNullOrEmpty(spanKind) || spanKind is SpanKinds.Internal;
            var needPeerTags = !needBaseService
                               && spanKind is SpanKinds.Client or SpanKinds.Server or SpanKinds.Producer or SpanKinds.Consumer
                               && peerTagLookup.Count > 0;

            // Single pass over the span's tags extracts gRPC status code (all 4 priority keys),
            // http.route, untyped http.method / http.status_code, _dd.base_service, and all matching
            // peer tags in sorted key order — replacing ~48 sequential span.GetTag() calls.
            var extractor = new TagExtractionProcessor(
                needPeerTags ? peerTagLookup : null,
                needBaseService,
                needHttpMethod: !hasTypedHttpMethod,
                needHttpStatusCode: !hasTypedStatusCode,
                otelSemantics);
            span.Tags.EnumerateTags(ref extractor, otelSemantics);

            var grpcStatusCode = extractor.GrpcStatusCode ?? string.Empty;
            var httpEndpoint = extractor.HttpEndpoint ?? string.Empty;
            httpMethod = (hasTypedHttpMethod ? httpMethod : extractor.HttpMethod) ?? string.Empty;

            if (!hasTypedStatusCode)
            {
                if (extractor.HasHttpStatusCode)
                {
                    httpStatusCode = extractor.HttpStatusCode;
                }
                else if (extractor.HttpStatusCodeStr is { } rawHttpStatusCode
                         && int.TryParseInvariant(rawHttpStatusCode, out var parsedStatusCode))
                {
                    httpStatusCode = parsedStatusCode;
                }
            }

            // Normalize service source to match trace serialization behavior:
            // clear the source when service name equals the default, unless it's
            // a configuration-driven override (opt.*).
            var serviceSource = span.Context.ServiceNameSource;
            var serviceNameEqualsDefault = string.Equals(span.ServiceName, span.Context.TraceContext?.Tracer?.DefaultServiceName, StringComparison.OrdinalIgnoreCase);
            if (serviceNameEqualsDefault && serviceSource?.StartsWith("opt.", StringComparison.Ordinal) != true)
            {
                serviceSource = string.Empty;
            }

            // Based on https://github.com/DataDog/datadog-agent/blob/ce22e11ee71e55be717b9d9a3f8f3d7721a9c6d7/pkg/trace/stats/span_concentrator.go#L53-L99
            // Peer tags are extracted for client/server/producer/consumer spans.
            // If the span kind is missing or internal, and we have a "base service" tag `_dd.base_service`
            // then we only aggregate based on the `_dd.base_service`.
            // This computes only the hash; see GetEncodedPeerTags() for the cold-path encoding.
            ulong peerTagsHash;
            if (needBaseService && extractor.BaseService is { Length: > 0 } baseService)
            {
                peerTagsHash = HashTag(BaseServiceUtf8Prefix, baseService, FnvHash64.Version.V1A);
                peerTagResults = new PeerTagResults { BaseService = baseService };
            }
            else if (needPeerTags)
            {
                peerTagLookup.AddSupplementalPeerTags(span, otelSemantics, ref extractor.PeerTags);

                var peerTagCount = extractor.PeerTags.Count;
                if (peerTagCount == 0)
                {
                    peerTagsHash = 0;
                    peerTagResults = default;
                }
                else
                {
                    // Hash should be generated as TAGNAME:TAGVALUE, in sorted order (extractor.PeerTags is sorted by PeerTagLookup index).
                    ulong? previousHash = null;
                    var keys = peerTagLookup.Keys;
                    for (var i = 0; i < peerTagCount; i++)
                    {
                        var entry = extractor.PeerTags.GetAt(i);
                        var tagValue = IpAddressObfuscationUtil.QuantizePeerIpAddresses(entry.Value);

                        if (previousHash.HasValue)
                        {
                            // add the separator between tags
                            previousHash = FnvHash64.GenerateHash(PeerTagSeparator, FnvHash64.Version.V1A, previousHash.Value);
                        }

                        previousHash = HashTag(keys[entry.Index].Utf8Prefix, tagValue, FnvHash64.Version.V1A, previousHash);
                    }

                    peerTagResults = new PeerTagResults { PeerTagCount = peerTagCount };
                    peerTagsHash = previousHash ?? 0;
                }
            }
            else
            {
                peerTagsHash = 0;
                peerTagResults = default;
            }

            // Span-derived additional tags: hash the configured tag values present on the span.
            ulong additionalTagsHash;
            if (_additionalTagKeys.Length == 0)
            {
                additionalTagsHash = 0;
                additionalTagResults = default;
            }
            else
            {
                additionalTagsHash = ComputeSpanDerivedAdditionalTagsHash(span, out additionalTagResults);
            }

            // When submitting trace metrics over OTLP, we must create inidividual timeseries
            // timeseries for each unique set of attributes, including the Error and IsTopLevel attributes.
            // As a result, we must create distinct Aggregation keys (and consequently, unique stats) by these attributes.
            // Outside of OTLP, we make no distinction between these attributes for histograms, so we can set a constant 'false' value for each.
            return new StatsAggregationKey(
                span.ResourceName,
                span.ServiceName,
                span.OperationName,
                span.Type,
                httpStatusCode,
                span.Context.Origin?.StartsWithOrdinal("synthetics") == true,
                spanKind,
                _isOtlp ? span.Error : false,
                _isOtlp ? span.IsTopLevel : false,
                isTraceRoot,
                httpMethod,
                httpEndpoint,
                grpcStatusCode,
                serviceSource,
                peerTagsHash,
                additionalTagsHash,
                truncatedFields: additionalTagResults.FirstBlockedTagName is null ? StatsCardinalityTruncatedFields.None : StatsCardinalityTruncatedFields.AdditionalMetricTags);
        }

        /// <summary>
        /// Computes the FNV-64 hash of the span-derived additional tags present on the span, in the
        /// configured (pre-sorted) order. Values exceeding <see cref="AdditionalTagMaxValueLength"/>
        /// are substituted with <see cref="BlockedByTracerSentinel"/> so the hash matches the encoded value.
        /// Tags that are missing or empty on the span are skipped (not part of the dimension set).
        /// </summary>
        private ulong ComputeSpanDerivedAdditionalTagsHash(Span span, out AdditionalTagResults results)
        {
            // Hash should be generated as TAGNAME:TAGVALUE, in sorted order (_additionalTagKeys is pre-sorted).
            ulong? previousHash = null;
            var presentTagCount = 0;
            string firstBlockedTagName = null;
            foreach (var tagKey in _additionalTagKeys)
            {
                var tagValue = span.GetTag(tagKey.Name);
                if (string.IsNullOrEmpty(tagValue))
                {
                    continue;
                }

                if (tagValue.Length > AdditionalTagMaxValueLength)
                {
                    tagValue = BlockedByTracerSentinel;
                    firstBlockedTagName ??= tagKey.Name;
                }

                if (previousHash.HasValue)
                {
                    // add the separator between tags
                    previousHash = FnvHash64.GenerateHash(PeerTagSeparator, FnvHash64.Version.V1A, previousHash.Value);
                }

                previousHash = HashTag(tagKey.Utf8Prefix, tagValue, FnvHash64.Version.V1A, previousHash);
                presentTagCount++;
            }

            results = new AdditionalTagResults
            {
                TagCount = presentTagCount,
                FirstBlockedTagName = firstBlockedTagName,
            };
            return previousHash ?? 0;
        }

        /// <summary>
        /// Encodes the span-derived additional tags for a span into a <see cref="List{T}"/> of UTF-8
        /// "key:value" byte arrays, in configured (pre-sorted) order. Called only on the cold path
        /// (new bucket creation). Values exceeding <see cref="AdditionalTagMaxValueLength"/> are
        /// substituted with <see cref="BlockedByTracerSentinel"/>, matching the hash computation.
        /// </summary>
        private List<byte[]> GetEncodedAdditionalTags(Span span, in AdditionalTagResults results)
        {
            if (results.TagCount == 0)
            {
                return EmptyTags;
            }

            var result = new List<byte[]>(results.TagCount);
            foreach (var tagKey in _additionalTagKeys)
            {
                var tagValue = span.GetTag(tagKey.Name);
                if (string.IsNullOrEmpty(tagValue))
                {
                    continue;
                }

                if (tagValue.Length > AdditionalTagMaxValueLength)
                {
                    // Sentinel is a constant; copy its pre-encoded bytes rather than re-encoding the string.
                    result.Add([..tagKey.Utf8Prefix, ..BlockedByTracerSentinelUtf8]);
                }
                else
                {
                    result.Add(EncodeKeyValue(tagKey.Utf8Prefix, tagValue));
                }
            }

            return result;
        }

        internal async Task Flush()
        {
            var bucketDurationNs = _bucketDuration.ToNanoseconds();

            // Use a do/while loop to still flush once if _processExit is already completed (this makes testing easier)
            do
            {
                if (CanComputeStats == false)
                {
                    // TODO: When we implement the feature to continuously poll the Agent Configuration,
                    // we may want to stay in this loop instead of returning
                    return;
                }

                await Task.WhenAny(_processExit.Task, Task.Delay(_bucketDuration)).ConfigureAwait(false);

                var buffer = CurrentBuffer;
                var nextBufferIndex = (_currentBuffer + 1) % BufferCount;
                long statsDurationNs;

                lock (_buffers)
                {
                    var boundaryNs = DateTimeOffset.UtcNow.ToUnixTimeNanoseconds();
                    var nextStartNs = buffer.GetNextStart(boundaryNs);
                    statsDurationNs = buffer.GetDuration(nextStartNs, bucketDurationNs);
                    _buffers[nextBufferIndex].SetStart(nextStartNs);
                    _currentBuffer = nextBufferIndex;
                }

                TelemetryFactory.Metrics.RecordGaugeStatsBuckets(buffer.Buckets.Count);
                if (Volatile.Read(ref _traceMetricsEnabled))
                {
                    using var lease = _statsd.TryGetClientLease();
                    if (lease.Client is { } statsd)
                    {
                        buffer.CardinalityReporter.EmitCollapsedHealthCheckMetrics(statsd);
                    }
                }

                if (buffer.HasHits() && CanComputeStats == true)
                {
                    await _api.SendStatsAsync(buffer, statsDurationNs, Volatile.Read(ref _tracerObfuscationVersion)).ConfigureAwait(false);
                }

                buffer.Reset();
            }
            while (!_processExit.Task.IsCompleted);
        }

        /// <summary>
        /// Converts a nanosec timestamp into a float nanosecond timestamp truncated to a fixed precision.
        /// Span timestamps must have maximum precision, but we can reduce precision of timestamps for
        /// aggregated stats points to achieve more efficient data representation.
        /// </summary>
        /// <param name="ns">Timestamp to convert</param>
        /// <returns>Timestamp with truncated precision</returns>
        private static double ConvertTimestamp(long ns)
        {
            // 10 bits precision (any value will be +/- 1/1024)
            const long roundMask = 1 << 10;

            int shift = 0;

            while (ns > roundMask)
            {
                ns >>= 1;
                shift++;
            }

            return ns << shift;
        }

        private void AddToBuffer(Span span)
        {
            // Based on https://github.com/DataDog/datadog-agent/blob/ce22e11ee71e55be717b9d9a3f8f3d7721a9c6d7/pkg/trace/stats/span_concentrator.go#L210-L217
            var spanKind = GetSpanKind(span);
            var isSpanKindEligible = spanKind is SpanKinds.Client or SpanKinds.Server or SpanKinds.Consumer or SpanKinds.Producer;

            // SEMCON-1093 FR04: OTLP span metrics only for service-entry (top-level) or explicitly measured spans.
            // Non-OTLP: also includes span-kind-eligible spans, and excludes partial snapshots.
            // Note: !(x >= 0) is intentionally used instead of x < 0 because GetMetric returns double?,
            // and null < 0 is false while !(null >= 0) is true — we want null (unset) to pass through.
            var isEligible = _isOtlp
                ? span.IsTopLevel || span.GetMetric(Tags.Measured) == 1.0
                : (span.IsTopLevel || isSpanKindEligible || span.GetMetric(Tags.Measured) == 1.0)
                  && !(span.GetMetric(Tags.PartialSnapshot) >= 0);

            if (!isEligible)
            {
                return;
            }

            var buffer = CurrentBuffer;
            var peerTagLookup = Volatile.Read(ref _peerTagLookup);
            var key = BuildKey(span, spanKind, peerTagLookup, out var peerTagResults, out var additionalTagResults);

            // Per-field admission-stop (RFC): once a field's distinct-value cap is reached for the flush
            // window, new values are folded to the sentinel so the field stops growing cardinality, while
            // the span's other dimensions and its hits/duration are still recorded. The seen-sets live on
            // the buffer and reset each flush.
            var perFieldLimitsApplied = buffer.CardinalityLimiter.ApplyCardinalityLimits(ref key);
            var wholeKeyOverflow = false;

            if (!buffer.Buckets.TryGetValue(key, out var bucket))
            {
                // Whole-key backstop: a hard ceiling on the number of distinct buckets, guarding against
                // cardinality blow-up in the dimensions that have no per-field cap (e.g. service x name).
                // Gated on ActiveBucketCount (buckets hit this window) rather than Buckets.Count, so zero-hit
                // buckets retained across resets for sketch reuse don't consume the cap in a fresh window.
                if (buffer.ActiveBucketCount >= _bucketsCardinalityLimit)
                {
                    key = OverflowKey;
                    wholeKeyOverflow = true;
                    buffer.Buckets.TryGetValue(key, out bucket);
                }

                if (bucket is null)
                {
                    // Cold path: encode the peer tags and span-derived primary tags for storage in the new bucket.
                    // The overflow row carries no peer/additional tags; folded fields encode empty/masked.
                    var encodedPeerTags = (key.CardinalityLimitedFields & StatsCardinalityLimitedFields.PeerTags) == StatsCardinalityLimitedFields.PeerTags
                                              ? BlockedByTracerSentinelList
                                              : GetEncodedPeerTags(span, peerTagLookup, in peerTagResults);

                    var encodedAdditionalTags = (key.CardinalityLimitedFields & StatsCardinalityLimitedFields.AdditionalMetricTags) == StatsCardinalityLimitedFields.AdditionalMetricTags
                                                    ? BlockedByTracerSentinelList
                                                    : GetEncodedAdditionalTags(span, in additionalTagResults);

                    bucket = new StatsBucket(key, encodedPeerTags, encodedAdditionalTags);
                    buffer.Buckets.Add(key, bucket);
                }
            }

            if (wholeKeyOverflow || perFieldLimitsApplied || key.TruncatedFields != StatsCardinalityTruncatedFields.None)
            {
                buffer.CardinalityReporter.RecordCardinalityOverflow(key.CardinalityLimitedFields, key.TruncatedFields);
            }

            // Count buckets that become active this window (first hit) for the whole-key cap. Covers both
            // newly created buckets and retained zero-hit buckets being reactivated after a reset.
            if (bucket.Hits == 0)
            {
                buffer.IncrementActiveBucketCount();
            }

            bucket.Hits++;

            if (span.IsTopLevel)
            {
                bucket.TopLevelHits++;
            }

            var duration = span.Duration.ToNanoseconds();

            bucket.Duration += duration;

            if (duration < bucket.MinDuration)
            {
                bucket.MinDuration = duration;
            }

            if (duration > bucket.MaxDuration)
            {
                bucket.MaxDuration = duration;
            }

            // If we are using OTLP, the errors are tracked as a separate aggregation entirely (different AggregationKey)
            // As a result, if using OTLP we always add to the OkSummary sketch.
            if (span.Error && !_isOtlp)
            {
                bucket.Errors++;
                bucket.AddErrorDuration(ConvertTimestamp(duration));
            }
            else
            {
                bucket.AddOkDuration(ConvertTimestamp(duration));
            }
        }

        private void HandleConfigUpdate(AgentConfiguration config)
        {
            var shouldCompute = !string.IsNullOrWhiteSpace(config.StatsEndpoint)
                             && config.ClientDropP0s;

            if (!shouldCompute)
            {
                Log.Warning("Stats computation disabled because the detected agent does not support this feature.");
                // No point setting up the rest of the config if stats isn't enabled anyway
                CanComputeStats = false;
                return;
            }

            // Publish all config-derived state BEFORE CanComputeStats becomes true, so that any
            // observer that sees CanComputeStats == true also sees the consistent config. Each of
            // the writes below already uses release semantics (Interlocked / Volatile.Write); the
            // final Volatile.Write to _tracerObfuscationVersion acts as a release fence for the
            // plain store to CanComputeStats that follows.
            if (config.PeerTags is { Count: > 0 })
            {
                // Sort, deduplicate, and pre-compute the UTF-8 key prefixes and lookup index so that
                // BuildKey can match and hash without per-call string encoding or repeated GetTag scans.
                var precomputed = new List<PeerTagKey>(config.PeerTags.Count);
                foreach (var tag in config.PeerTags.Where(x => !string.IsNullOrEmpty(x)).Distinct().OrderBy(x => x))
                {
                    precomputed.Add(new PeerTagKey(tag));
                }

                Interlocked.Exchange(ref _peerTagLookup, precomputed.Count > 0 ? new PeerTagLookup(precomputed) : PeerTagLookup.Empty);
            }
            else
            {
                Interlocked.Exchange(ref _peerTagLookup, PeerTagLookup.Empty);
            }

            // Update trace filter from agent configuration
            Volatile.Write(
                ref _traceFilter,
                config.TraceFilterConfig.HasFilters ? new TraceFilter(config.TraceFilterConfig) : null);

            // The agent advertises "big_resource" when it can
            // store larger resource names, otherwise fall back to the default cap.
            var bigResourceEnabled = config.FeatureFlags?.Contains(BigResourceFeatureFlag) == true;
            Volatile.Write(ref _maxResourceLengthBytes, bigResourceEnabled ? BigResourceMaxResourceLengthBytes : DefaultMaxResourceLengthBytes);

            // Tracer obfuscation version is 1. If the agent's version is > 0 and <= ours, the tracer obfuscates.
            const int tracerObfuscationVersion = 1;
            var agentVersion = config.ObfuscationVersion;
            Volatile.Write(ref _tracerObfuscationVersion, agentVersion > 0 && agentVersion <= tracerObfuscationVersion ? tracerObfuscationVersion : 0);

            CanComputeStats = true;
            Log.Debug("Stats computation enabled.");
        }

        internal readonly struct PeerTagKey(string name)
        {
            public readonly string Name = name;
            public readonly byte[] Utf8Prefix = EncodingHelpers.Utf8NoBom.GetBytes(name + ":");
        }

        internal readonly struct PeerTagResults
        {
            public int PeerTagCount { get; init; }

            public string BaseService { get; init; }
        }

        internal readonly struct AdditionalTagKey(string name)
        {
            public readonly string Name = name;
            public readonly byte[] Utf8Prefix = EncodingHelpers.Utf8NoBom.GetBytes(name + ":");
        }

        internal readonly struct AdditionalTagResults
        {
            public int TagCount { get; init; }

            // First configured tag whose value was masked by the per-value length cap; null if none.
            public string FirstBlockedTagName { get; init; }
        }

        private readonly struct PeerTagEntry(int index, string value)
        {
            public readonly int Index = index;
            public readonly string Value = value;
        }

        private struct MatchedPeerTags
        {
            private const int InlineCapacity = 8;

            private PeerTagEntry _e0;
            private PeerTagEntry _e1;
            private PeerTagEntry _e2;
            private PeerTagEntry _e3;
            private PeerTagEntry _e4;
            private PeerTagEntry _e5;
            private PeerTagEntry _e6;
            private PeerTagEntry _e7;
            private int _count;
            private List<PeerTagEntry> _overflow;

            public readonly int Count => _overflow is not null ? _overflow.Count : _count;

            [MethodImpl(MethodImplOptions.AggressiveInlining)]
            public readonly PeerTagEntry GetAt(int i) => _overflow is not null ? _overflow[i] : GetInline(i);

            public void TryAdd(int index, string value)
            {
                if (_overflow is not null)
                {
                    AddToOverflow(index, value);
                    return;
                }

                var pos = 0;
                while (pos < _count)
                {
                    var existingIndex = GetInline(pos).Index;
                    if (existingIndex == index)
                    {
                        // First-wins matches GetTag() when a derived tag class shadows a base property.
                        return;
                    }

                    if (existingIndex > index)
                    {
                        break;
                    }

                    pos++;
                }

                if (_count == InlineCapacity)
                {
                    SpillToOverflow(pos, index, value);
                    return;
                }

                for (var i = _count; i > pos; i--)
                {
                    SetInline(i, GetInline(i - 1));
                }

                SetInline(pos, new PeerTagEntry(index, value));
                _count++;
            }

            [MethodImpl(MethodImplOptions.AggressiveInlining)]
            private readonly PeerTagEntry GetInline(int i) => i switch
            {
                0 => _e0,
                1 => _e1,
                2 => _e2,
                3 => _e3,
                4 => _e4,
                5 => _e5,
                6 => _e6,
                _ => _e7,
            };

            [MethodImpl(MethodImplOptions.AggressiveInlining)]
            private void SetInline(int i, PeerTagEntry entry)
            {
                switch (i)
                {
                    case 0: _e0 = entry; break;
                    case 1: _e1 = entry; break;
                    case 2: _e2 = entry; break;
                    case 3: _e3 = entry; break;
                    case 4: _e4 = entry; break;
                    case 5: _e5 = entry; break;
                    case 6: _e6 = entry; break;
                    default: _e7 = entry; break;
                }
            }

            private void SpillToOverflow(int insertPos, int index, string value)
            {
                var list = new List<PeerTagEntry>(InlineCapacity * 2);
                for (var i = 0; i < insertPos; i++)
                {
                    list.Add(GetInline(i));
                }

                list.Add(new PeerTagEntry(index, value));

                for (var i = insertPos; i < InlineCapacity; i++)
                {
                    list.Add(GetInline(i));
                }

                _overflow = list;
            }

            private readonly void AddToOverflow(int index, string value)
            {
                var list = _overflow;
                var pos = 0;
                while (pos < list.Count)
                {
                    var existingIndex = list[pos].Index;
                    if (existingIndex == index)
                    {
                        return;
                    }

                    if (existingIndex > index)
                    {
                        break;
                    }

                    pos++;
                }

                list.Insert(pos, new PeerTagEntry(index, value));
            }
        }

        private struct TagExtractionProcessor : IItemProcessor<string>, IItemProcessor<int>
        {
            private readonly PeerTagLookup _peerTagLookup;
            private readonly bool _needBaseService;
            private readonly bool _needHttpMethod;
            private readonly bool _needHttpStatusCode;
            private readonly bool _otelSemantics;
            private int _grpcPriority;

            public string GrpcStatusCode;
            public string HttpEndpoint;
            public string HttpMethod;
            public string HttpStatusCodeStr;
            public int HttpStatusCode;
            public bool HasHttpStatusCode;
            public string BaseService;
            public MatchedPeerTags PeerTags;

            public TagExtractionProcessor(
                PeerTagLookup peerTagLookup,
                bool needBaseService,
                bool needHttpMethod,
                bool needHttpStatusCode,
                bool otelSemantics)
            {
                _peerTagLookup = peerTagLookup;
                _needBaseService = needBaseService;
                _needHttpMethod = needHttpMethod;
                _needHttpStatusCode = needHttpStatusCode;
                _otelSemantics = otelSemantics;
                _grpcPriority = 4;

                GrpcStatusCode = null;
                HttpEndpoint = null;
                HttpMethod = null;
                HttpStatusCodeStr = null;
                HttpStatusCode = 0;
                HasHttpStatusCode = false;
                BaseService = null;
                PeerTags = default;
            }

            [MethodImpl(MethodImplOptions.AggressiveInlining)]
            public void Process(TagItem<string> item)
            {
                var value = item.Value;
                if (value is null)
                {
                    return;
                }

                var key = item.Key;
                switch (key)
                {
                    // Check gRPC status code tags in priority order per CSS v1.2.0 spec.
                    case "rpc.grpc.status_code":
                        if (_grpcPriority > 0)
                        {
                            GrpcStatusCode = value;
                            _grpcPriority = 0;
                        }

                        break;

                    case "grpc.code":
                        if (_grpcPriority > 1)
                        {
                            GrpcStatusCode = value;
                            _grpcPriority = 1;
                        }

                        break;

                    case "rpc.grpc.status.code":
                        if (_grpcPriority > 2)
                        {
                            GrpcStatusCode = value;
                            _grpcPriority = 2;
                        }

                        break;

                    case Tags.GrpcStatusCode:
                        if (_grpcPriority > 3)
                        {
                            GrpcStatusCode = value;
                            _grpcPriority = 3;
                        }

                        break;

                    case Tags.HttpRoute:
                        HttpEndpoint ??= value;
                        break;

                    case Tags.BaseService:
                        if (_needBaseService)
                        {
                            BaseService ??= value;
                        }

                        break;

                    case Tags.HttpMethod:
                        if (_needHttpMethod && !_otelSemantics)
                        {
                            HttpMethod ??= value;
                        }

                        break;

                    case Tags.HttpRequestMethod:
                        if (_needHttpMethod && _otelSemantics)
                        {
                            HttpMethod ??= value;
                        }

                        break;

                    case Tags.HttpStatusCode:
                        if (_needHttpStatusCode && !_otelSemantics)
                        {
                            HttpStatusCodeStr ??= value;
                        }

                        break;

                    case Tags.HttpResponseStatusCode:
                        if (_needHttpStatusCode && _otelSemantics)
                        {
                            HttpStatusCodeStr ??= value;
                        }

                        break;
                }

                if (_peerTagLookup is not null
                    && value.Length > 0
                    && _peerTagLookup.TryGetIndex(key, out var peerIndex))
                {
                    PeerTags.TryAdd(peerIndex, value);
                }
            }

            [MethodImpl(MethodImplOptions.AggressiveInlining)]
            public void Process(TagItem<int> item)
            {
                if (_peerTagLookup is not null && _peerTagLookup.TryGetIndex(item.Key, out var peerIndex))
                {
                    PeerTags.TryAdd(peerIndex, IntStringCache.ToInvariantString(item.Value));
                }

                if (_needHttpStatusCode && !HasHttpStatusCode)
                {
                    var expectedKey = _otelSemantics ? Tags.HttpResponseStatusCode : Tags.HttpStatusCode;
                    if (string.Equals(item.Key, expectedKey, StringComparison.Ordinal))
                    {
                        HttpStatusCode = item.Value;
                        HasHttpStatusCode = true;
                    }
                }
            }
        }

        private struct PeerTagOnlyProcessor : IItemProcessor<string>, IItemProcessor<int>
        {
            private readonly PeerTagLookup _peerTagLookup;

            public MatchedPeerTags PeerTags;

            public PeerTagOnlyProcessor(PeerTagLookup peerTagLookup)
            {
                _peerTagLookup = peerTagLookup;
                PeerTags = default;
            }

            [MethodImpl(MethodImplOptions.AggressiveInlining)]
            public void Process(TagItem<string> item)
            {
                if (!string.IsNullOrEmpty(item.Value) && _peerTagLookup.TryGetIndex(item.Key, out var peerIndex))
                {
                    PeerTags.TryAdd(peerIndex, item.Value);
                }
            }

            [MethodImpl(MethodImplOptions.AggressiveInlining)]
            public void Process(TagItem<int> item)
            {
                if (_peerTagLookup.TryGetIndex(item.Key, out var peerIndex))
                {
                    PeerTags.TryAdd(peerIndex, IntStringCache.ToInvariantString(item.Value));
                }
            }
        }

        private sealed class PeerTagLookup
        {
            public static readonly PeerTagLookup Empty = new([]);

            private readonly Dictionary<string, int> _indexByName;
            private readonly ulong _lengthMask;
            private readonly bool _hasLongKeys;

            // Pre-resolved indices (-1 when absent) for [Tag(..., OtelName = ...)] aliased properties
            // so EnumerateTags matches Span.GetTag() semantics for both Datadog and OTel alias names.
            private readonly bool _hasHttpTagAliases;
            private readonly bool _hasWebTagAliases;
            private readonly bool _hasAwsOrProxyAliases;
            private readonly int _outHostIndex;
            private readonly int _serverAddressIndex;
            private readonly int _httpUrlIndex;
            private readonly int _urlFullIndex;
            private readonly int _httpMethodIndex;
            private readonly int _httpRequestMethodIndex;
            private readonly int _httpStatusCodeIndex;
            private readonly int _httpResponseStatusCodeIndex;
            private readonly int _httpUserAgentIndex;
            private readonly int _userAgentOriginalIndex;
            private readonly int _networkClientIpIndex;
            private readonly int _networkPeerAddressIndex;
            private readonly int _httpClientIpIndex;
            private readonly int _clientAddressIndex;
            private readonly int _awsQueueUrlIndex;
            private readonly int _awsSqsQueueUrlIndex;

            // Indices of any configured peer tags that Span.GetTag() resolves from TraceContext
            // rather than span.Tags (null in the common case when none are configured).
            private readonly int[] _traceLevelKeyIndices;

            public PeerTagLookup(List<PeerTagKey> peerTagKeys)
            {
                var count = peerTagKeys.Count;
                Keys = count == 0 ? [] : peerTagKeys.ToArray();
                _indexByName = new Dictionary<string, int>(count, StringComparer.Ordinal);

                List<int> traceLevelIndices = null;
                for (var i = 0; i < Keys.Length; i++)
                {
                    var name = Keys[i].Name;
                    if (name is Tags.SamplingPriority or Tags.Env or Tags.Version or Tags.Origin or Tags.TraceId)
                    {
                        var alreadyAdded = false;
                        if (traceLevelIndices is not null)
                        {
                            for (var j = 0; j < traceLevelIndices.Count; j++)
                            {
                                if (string.Equals(Keys[traceLevelIndices[j]].Name, name, StringComparison.Ordinal))
                                {
                                    alreadyAdded = true;
                                    break;
                                }
                            }
                        }

                        if (!alreadyAdded)
                        {
                            traceLevelIndices ??= new List<int>(5);
                            traceLevelIndices.Add(i);
                        }

                        continue;
                    }

                    if (_indexByName.ContainsKey(name))
                    {
                        continue;
                    }

                    _indexByName.Add(name, i);

                    if ((uint)name.Length < 64)
                    {
                        _lengthMask |= 1UL << name.Length;
                    }
                    else
                    {
                        _hasLongKeys = true;
                    }
                }

                _traceLevelKeyIndices = traceLevelIndices?.ToArray();

                _outHostIndex = GetIndexOrNegativeOne(Tags.OutHost);
                _serverAddressIndex = GetIndexOrNegativeOne(Tags.ServerAddress);
                _httpUrlIndex = GetIndexOrNegativeOne(Tags.HttpUrl);
                _urlFullIndex = GetIndexOrNegativeOne(Tags.UrlFull);
                _httpMethodIndex = GetIndexOrNegativeOne(Tags.HttpMethod);
                _httpRequestMethodIndex = GetIndexOrNegativeOne(Tags.HttpRequestMethod);
                _httpStatusCodeIndex = GetIndexOrNegativeOne(Tags.HttpStatusCode);
                _httpResponseStatusCodeIndex = GetIndexOrNegativeOne(Tags.HttpResponseStatusCode);
                _httpUserAgentIndex = GetIndexOrNegativeOne(Tags.HttpUserAgent);
                _userAgentOriginalIndex = GetIndexOrNegativeOne(Tags.UserAgentOriginal);
                _networkClientIpIndex = GetIndexOrNegativeOne(Tags.NetworkClientIp);
                _networkPeerAddressIndex = GetIndexOrNegativeOne(Tags.NetworkPeerAddress);
                _httpClientIpIndex = GetIndexOrNegativeOne(Tags.HttpClientIp);
                _clientAddressIndex = GetIndexOrNegativeOne(Tags.ClientAddress);
                _awsQueueUrlIndex = GetIndexOrNegativeOne(Tags.AwsQueueUrl);
                _awsSqsQueueUrlIndex = GetIndexOrNegativeOne(Tags.AwsSqsQueueUrl);

                _hasHttpTagAliases = _outHostIndex >= 0 || _serverAddressIndex >= 0 || _httpUrlIndex >= 0 || _urlFullIndex >= 0
                                     || _httpMethodIndex >= 0 || _httpRequestMethodIndex >= 0 || _httpStatusCodeIndex >= 0 || _httpResponseStatusCodeIndex >= 0;

                _hasWebTagAliases = _httpUserAgentIndex >= 0 || _userAgentOriginalIndex >= 0 || _httpMethodIndex >= 0 || _httpRequestMethodIndex >= 0
                                    || _httpStatusCodeIndex >= 0 || _httpResponseStatusCodeIndex >= 0 || _networkClientIpIndex >= 0 || _networkPeerAddressIndex >= 0
                                    || _httpClientIpIndex >= 0 || _clientAddressIndex >= 0;

                _hasAwsOrProxyAliases = _awsQueueUrlIndex >= 0 || _awsSqsQueueUrlIndex >= 0 || _httpStatusCodeIndex >= 0 || _httpResponseStatusCodeIndex >= 0;
            }

            public PeerTagKey[] Keys { get; }

            public int Count => Keys.Length;

            [MethodImpl(MethodImplOptions.AggressiveInlining)]
            public bool TryGetIndex(string key, out int index)
            {
                if ((uint)key.Length < 64)
                {
                    if ((_lengthMask & (1UL << key.Length)) == 0)
                    {
                        index = -1;
                        return false;
                    }
                }
                else if (!_hasLongKeys)
                {
                    index = -1;
                    return false;
                }

                return _indexByName.TryGetValue(key, out index);
            }

            [MethodImpl(MethodImplOptions.AggressiveInlining)]
            public void AddSupplementalPeerTags(Span span, bool otelSemantics, ref MatchedPeerTags peerTags)
            {
                var tags = span.Tags;
                if (_hasHttpTagAliases && tags is HttpTags httpTags)
                {
                    AddHttpTagAliases(httpTags, otelSemantics, ref peerTags);
                }
                else if (_hasWebTagAliases && tags is WebTags webTags)
                {
                    AddWebTagAliases(webTags, otelSemantics, ref peerTags);
                }
                else if (_hasAwsOrProxyAliases)
                {
                    AddAwsOrProxyTagAliases(tags, otelSemantics, ref peerTags);
                }

                if (_traceLevelKeyIndices is not null)
                {
                    AddTraceLevelPeerTags(span, ref peerTags);
                }
            }

            private static void TryAddStringAlias(int index, string value, ref MatchedPeerTags peerTags)
            {
                if (index >= 0 && !string.IsNullOrEmpty(value))
                {
                    peerTags.TryAdd(index, value);
                }
            }

            private static void TryAddIntAlias(int index, int? value, ref MatchedPeerTags peerTags)
            {
                if (index >= 0 && value is { } v)
                {
                    peerTags.TryAdd(index, IntStringCache.ToInvariantString(v));
                }
            }

            private int GetIndexOrNegativeOne(string name)
                => _indexByName.TryGetValue(name, out var index) ? index : -1;

            private void AddHttpTagAliases(HttpTags httpTags, bool otelSemantics, ref MatchedPeerTags peerTags)
            {
                if (otelSemantics)
                {
                    TryAddStringAlias(_outHostIndex, httpTags.Host, ref peerTags);
                    TryAddStringAlias(_httpUrlIndex, httpTags.HttpUrl, ref peerTags);
                    TryAddStringAlias(_httpMethodIndex, httpTags.HttpMethod, ref peerTags);
                    TryAddIntAlias(_httpStatusCodeIndex, httpTags.HttpStatusCode, ref peerTags);
                }
                else
                {
                    TryAddStringAlias(_serverAddressIndex, httpTags.Host, ref peerTags);
                    TryAddStringAlias(_urlFullIndex, httpTags.HttpUrl, ref peerTags);
                    TryAddStringAlias(_httpRequestMethodIndex, httpTags.HttpMethod, ref peerTags);
                    TryAddIntAlias(_httpResponseStatusCodeIndex, httpTags.HttpStatusCode, ref peerTags);
                }
            }

            private void AddWebTagAliases(WebTags webTags, bool otelSemantics, ref MatchedPeerTags peerTags)
            {
                if (otelSemantics)
                {
                    TryAddStringAlias(_httpUserAgentIndex, webTags.HttpUserAgent, ref peerTags);
                    TryAddStringAlias(_httpMethodIndex, webTags.HttpMethod, ref peerTags);
                    TryAddIntAlias(_httpStatusCodeIndex, webTags.HttpStatusCode, ref peerTags);
                    TryAddStringAlias(_networkClientIpIndex, webTags.NetworkClientIp, ref peerTags);
                    TryAddStringAlias(_httpClientIpIndex, webTags.HttpClientIp, ref peerTags);
                }
                else
                {
                    TryAddStringAlias(_userAgentOriginalIndex, webTags.HttpUserAgent, ref peerTags);
                    TryAddStringAlias(_httpRequestMethodIndex, webTags.HttpMethod, ref peerTags);
                    TryAddIntAlias(_httpResponseStatusCodeIndex, webTags.HttpStatusCode, ref peerTags);
                    TryAddStringAlias(_networkPeerAddressIndex, webTags.NetworkClientIp, ref peerTags);
                    TryAddStringAlias(_clientAddressIndex, webTags.HttpClientIp, ref peerTags);
                }
            }

            private void AddAwsOrProxyTagAliases(ITags tags, bool otelSemantics, ref MatchedPeerTags peerTags)
            {
                if (tags is AwsSqsTags sqsTags)
                {
                    TryAddStringAlias(otelSemantics ? _awsQueueUrlIndex : _awsSqsQueueUrlIndex, sqsTags.QueueUrl, ref peerTags);
                    TryAddIntAlias(otelSemantics ? _httpStatusCodeIndex : _httpResponseStatusCodeIndex, sqsTags.HttpStatusCode, ref peerTags);
                }
                else if (tags is AwsSdkTags awsSdkTags)
                {
                    TryAddIntAlias(otelSemantics ? _httpStatusCodeIndex : _httpResponseStatusCodeIndex, awsSdkTags.HttpStatusCode, ref peerTags);
                }
                else if (tags is InferredProxyTags proxyTags)
                {
                    TryAddIntAlias(otelSemantics ? _httpStatusCodeIndex : _httpResponseStatusCodeIndex, proxyTags.HttpStatusCode, ref peerTags);
                }
            }

            private void AddTraceLevelPeerTags(Span span, ref MatchedPeerTags peerTags)
            {
                foreach (var index in _traceLevelKeyIndices)
                {
                    var value = span.GetTag(Keys[index].Name);
                    if (!string.IsNullOrEmpty(value))
                    {
                        peerTags.TryAdd(index, value);
                    }
                }
            }
        }
    }
}
