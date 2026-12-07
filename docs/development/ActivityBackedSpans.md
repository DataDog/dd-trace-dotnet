# Activity-backed spans

Activity-backed spans allow Datadog spans and `System.Diagnostics.Activity`
consumers to share a single underlying `Activity` instance for start time,
duration, display/resource name, tags, and live events while preserving
Datadog's `Span` API, typed integration tags, sampling, processors, and
serialization pipeline.

## Enabling the feature flag

Enable the feature explicitly before starting the instrumented process:

```text
DD_TRACE_EXPERIMENTAL_FEATURES_ENABLED=activity_backed_spans
```

The feature name is defined in `ActivityBackingStore.FeatureName`
(`"activity_backed_spans"`). Setting `DD_TRACE_EXPERIMENTAL_FEATURES_ENABLED=all`
does **not** enable Activity-backed spans; it must be opted into explicitly.

When the flag is disabled, `Span._activityBackingStore` is `null` and all spans
use standard Datadog storage with no extra adapter allocations.

## Runtime requirements

Activity-backed spans require `System.Diagnostics.DiagnosticSource` 6.0 or
newer at runtime. `ActivityBackedFactory` resolves `System.Diagnostics.Activity`
and its companion types via reflection, IL-emitted delegates (`DynamicMethod`),
and duck typing (`IActivity6`, `IActivityStart`, `IActivitySourceStart`,
`IActivityListener`). This keeps the tracer compatible with `.NET Framework`
and `.NET Standard 2.0` without adding a compile-time dependency on
`DiagnosticSource` 6+.

Runtime capability discovery runs once and is cached in a `Lazy<ActivityRuntime?>`.
Late-loaded `DiagnosticSource` assemblies and multiple assembly load contexts
are outside the current scope.

## Architecture overview

`Span` remains `internal sealed partial class Span : ISpan` with a single
nullable `ActivityBackingStore?` field (`_activityBackingStore`). No separate
span subclass or `Datadog.Trace.Manual` API changes are introduced.

Key integration seams on `Span`:

- **`Span.Tags`** retains the concrete `ITags` instance passed by automatic
  integrations (for example, `HttpTags`, `SqlTags`, or `OpenTelemetryTags`) so
  instrumentation code can continue mutating strongly-typed tag properties
  directly. Assigning `Span.Tags` synchronizes `_activityBackingStore.IntegrationTags`.
- **`Span.TagStorage`** (`_activityBackingStore ?? Tags`) is the unified
  read/write seam consumed by `Span.GetTag`, `Span.SetTag`, `Span.GetMetric`,
  `Span.SetMetric`, `Span.SetMetaStruct`, `TraceFilter`,
  `SpanMessagePackFormatter`, and `OtlpMapper`.
- **`Span.SpanEvents`** (`IReadOnlyCollection<SpanEvent>`) returns
  `_activityBackingStore.Events` when Activity-backed and the native
  `List<SpanEvent>` otherwise.
- **`Span.StartTime`**, **`Span.Duration`**, and **`Span.ResourceName`**
  delegate directly to `_activityBackingStore` when present.

### Components

All Activity-backed span types live under `tracer/src/Datadog.Trace/Activity/`:

| Component | Responsibility |
| --- | --- |
| `ActivityBackingStore` | Inherits `OpenTelemetryTags` (`TagsList`); bridges `Span` timing, resource name, tags, metrics, `meta_struct`, and live events to either a Datadog-owned `IActivity6` or an adopted application `Activity`. |
| `ActivityBackedFactory` | Lazily initializes the `DiagnosticSource` 6+ runtime delegates, owns `ActivitySource("Datadog.Trace.ActivityBackedSpans")` and its dedicated listener, resolves parent contexts, starts owned Activities, and manages detached `Activity.Current` restore stacks. |
| `ActivityBackedReservedSpanIdStarter` | Starts owned Activities when propagation reserved an explicit `spanId` before span creation, installing the reserved 64-bit span ID before `ActivityStarted` listeners fire. |
| `ActivityEventCollection` | Live, zero-copy `IReadOnlyCollection<SpanEvent>` view over `Activity.Events`, avoiding duplicate event list storage. |

## Storage and ownership

| Data | Activity-backed owner |
| --- | --- |
| Trace ID and Span ID | Owned: generated (or preserved for reserved IDs) by `Activity` and cached in `SpanContext`. Adopted: read from the application's W3C `Activity`. |
| Start time and duration | `Activity` (`StartTimeUtc` / `Duration`); fallback tick fields cover adopted Activities if collected before read. |
| Resource name | Owned: `Activity.DisplayName`. Adopted: optional Datadog override, otherwise live `Activity.DisplayName` with initial fallback snapshot. |
| Ordinary tags | Live `Activity.TagObjects` via `ActivityBackingStore`, layered with `IntegrationTags` and `_fallbackTags`. |
| Numeric tags / metrics | Owned: `IntegrationTags` or base `TagsList` metrics. Adopted: numeric `Activity.TagObjects` values (including numeric array elements) are read live as metrics alongside `IntegrationTags` / base `TagsList`. |
| Events | Live `Activity.Events` via `ActivityEventCollection`. |
| Operation name, span type, error, links, `meta_struct` | Existing Datadog `Span` / `TagsList` storage. |
| Trace context, sampling, buffering, processors, serialization | Existing Datadog pipeline reading through `Span.TagStorage` and `Span.SpanEvents`. |

## Owned vs. adopted Activity lifecycles

### Datadog-owned Activities (`Tracer.StartSpan`)

When `activity_backed_spans` is enabled, `Tracer.StartSpan` calls
`ActivityBackedFactory.TryStart`:

1. **Dedicated source and bridge exclusion**: Owned Activities are created from
   `ActivitySource("Datadog.Trace.ActivityBackedSpans")` with an internal
   `ActivityListener` that subscribes only to that source and returns
   `ActivitySamplingResult.AllData`. `ActivityListenerHandler.OnShouldListenTo`
   explicitly excludes `ActivityBackingStore.SourceName`, so the Activity
   bridge never creates duplicate Datadog spans or registers owned Activities in
   `ActivityMappingById`.
2. **Parent resolution order**:
   1. Explicit `SpanContext.None` — forces a new root.
   2. Explicit `parent` (`ISpanContext`).
   3. Active Datadog parent (`DistributedTracer.Instance.GetSpanContext()` or
      `ScopeManager.Active?.Span?.Context`).
   4. Ambient W3C `Activity.Current` — excluding ignored sources from
      `IgnoreActivityHandler` and non-W3C/hierarchical Activities.
   5. New root span.
3. **Reserved span IDs**: When `explicitSpanId != 0` (from propagation-only ID
   reservation), `ActivityBackedReservedSpanIdStarter.TryStartReserved` creates
   an unstarted W3C `Activity` via `ActivitySource.CreateActivity` (so samplers
   observe the final trace ID), reproduces the W3C start sequence via
   `IActivityStart`, installs the reserved 16-char hex span ID, validates the
   final 32-char trace ID and 16-char span ID, and only then sets
   `Activity.Current` and invokes `ActivitySource.NotifyActivityStart`.
4. **Kind and timing**: `ActivityKind` is derived from `Tags.SpanKind`
   (`server`, `client`, `producer`, `consumer`, defaulting to `internal`).
   Because `Activity.SetEndTime` clamps zero or negative durations to 1 tick so
   `Activity.Stop()` does not substitute wall-clock elapsed time,
   `ActivityBackingStore` tracks `_durationWasClamped` so explicit zero
   durations read back as `TimeSpan.Zero`.
5. **Scope activation and `Activity.Current` restoration**:
   - Creation restores the previous `Activity.Current` immediately so creating a
     detached span does not alter ambient context.
   - `Scope.OnActivated()` makes the owned `Activity` current and records the
     previous `Activity.Current`.
   - Closing a scope with `finishOnClose: true` finishes the span, stops the
     owned `Activity`, and restores the nearest running ancestor `Activity`
     (walking stopped external parents and ancestor scopes up to
     `MaxParentWalkDepth = 64`).
   - Closing an active scope with `finishOnClose: false` restores the previous
     `Activity` without stopping the owned one, and records a per-async-flow
     restore entry (`AsyncLocal<DetachedRestoreEntry?>`) if another Activity was
     current so later `Span.Finish()` restores safely without retaining finished
     entries.

### Adopted application Activities (`ActivityHandlerCommon` / `Tracer.StartSpanFromActivity`)

When the Activity bridge observes an application-created `Activity` while
`activity_backed_spans` is enabled, `ActivityHandlerCommon` calls
`Tracer.StartSpanFromActivity`, which attempts `ActivityBackingStore.TryAdopt`:

1. **Weak-reference tracking while running**: The backing store holds a
   `WeakReference<object>` to the running application `Activity` and caches its
   `IActivity6` duck proxy in a `ConditionalWeakTable<object, IActivity6>`.
   Because the span does not strongly root a running adopted `Activity`,
   `ActivityHandlerCommon`'s periodic reconciliation sweep can still detect and
   clean up abandoned Activities that are garbage collected before `Stop()`.
2. **Retention on stop (`RetainStoppedActivity`)**: Inside Datadog's
   `ActivityStopped` callback (`OtlpHelpers.AgentConvertSpan`),
   `ActivityBackingStore.RetainStoppedActivity` promotes the weak reference to a
   strong `_retainedStoppedActivity` reference so the stopped `Activity` stays
   alive for asynchronous serialization. Because `Span.Finish` queues the span
   immediately during Datadog's Stop callback, visibility of mutations made by
   later `ActivityListener.ActivityStopped` callbacks is best-effort relative to
   export timing.
3. **Live tags, numeric metrics, and enumerable unrolling**:
   - Ordinary tags and events stay on the application's `Activity` rather than
     being copied into `OpenTelemetryTags`.
   - Numeric `Activity.TagObjects` values (`byte`, `sbyte`, `short`, `ushort`,
     `int`, `uint`, `long`, `ulong`, `float`, `double`) are exposed through
     `GetMetric` / `EnumerateMetrics` and shadow any fallback/integration string
     tag with the same key — with one exception when
     `OpenTelemetrySemanticsEnabled` is `false`: integer (`int`)
     `http.status_code` and remapped `http.response.status_code` values become
     string tags instead of metrics, matching `OtlpHelpers.SetTagObject`.
   - Non-empty enumerables unroll to indexed `.0`, `.1`, ... keys (with numeric
     elements exposed as metrics and non-numeric elements as string tags); empty
     enumerables map to `"[]"`. Single-pass or non-collection `IEnumerable`
     values are materialized once per `Activity` in a
     `ConditionalWeakTable<object, MaterializedEnumerableCache>` outside
     `TagsList` locks so repeated tag/metric reads do not re-execute iterators
     or risk deadlocks.
   - Scalar trace-level directives (`manual.keep`, `manual.drop`, `env`,
     `version`, etc., matched by `TraceContext.IsTraceContextTag`) apply in
     **both** OTel-semantics modes via `OtlpHelpers.ApplyAdoptedActivitySpecialTag`
     (routed through `Span.SetTag` so `IsFinished` is respected without mutating
     the `Activity`; numeric values and unrollable enumerables remain on the live
     metric and unrolling paths).
   - Only when `OpenTelemetrySemanticsEnabled` is `false`, adopted tag
     normalization also applies reserved Datadog metadata attributes
     (`operation.name`, `service.name`, `resource.name`, `span.type`,
     `analytics.event`) via `OtlpHelpers.ApplyAdoptedActivitySpecialTag`, remaps
     `http.response.status_code` to `http.status_code` (when `http.status_code`
     is absent, converting `int` status codes to string tags), and normalizes
     `otel.status_code` (`OK`/`ERROR`/`UNSET` to `STATUS_CODE_*`).
4. **Resource attributes and global tags (`SetResourceAttribute`)**:
   `ResourceAttributeProcessorHelper` and `Tracer.CreateSpan` (for global tags
   on adopted spans) call `ActivityBackingStore.SetResourceAttribute`, which
   writes into `_fallbackTags` rather than mutating the application's
   `Activity.TagObjects`.

### Tag precedence and `IntegrationTags` overlay

When `Span.Tags` holds a typed integration `ITags` instance (stored in
`ActivityBackingStore.IntegrationTags`):

- **Writes (`SetTag`)**: Under `_integrationTagsLock`, `IntegrationTags.SetTag`
  runs first so generated typed properties stay authoritative when integration
  code updates them directly. If the key landed in `TagsList`'s additional tags
  rather than a generated property, the value is mirrored onto the live
  `Activity`; otherwise any stale copy on the live `Activity` is cleared.
- **Reads (`GetTag` / `EnumerateTags`)**:
  1. Live `Activity.TagObjects` (highest precedence; on adopted spans, live
     numeric values also shadow lower-precedence string tags for the same key)
  2. `IntegrationTags`
  3. `_fallbackTags` (resource attributes, adopted global tags, and post-GC
     writes)

### Live events

`Span.AddEvent` forwards directly to `Activity.AddEvent` via an IL-emitted
delegate. `ActivityBackingStore.Events` returns a lazily allocated
`ActivityEventCollection` whenever `ActivityBackedFactory.HasEvents` observes a
non-empty `Activity.Events` sequence (skipping allocation against the runtime's
cached empty-events singleton).

During MessagePack serialization, `SpanMessagePackFormatter` uses two paths:
for native MessagePack span events (`NativeSpanEventsEnabled == true`), it
reserves a fixed-width `Array32` header for non-`List<SpanEvent>` collections
and backpatches the exact number of written events so concurrent
`Activity.AddEvent` calls cannot produce an inconsistent array length; for the
compatibility path (`NativeSpanEventsEnabled == false`), it serializes
`Span.SpanEvents` to a JSON string under the `events` tag in `meta`.

Event attribute handling differs at write vs. read boundaries: Datadog's
`Span.AddEvent` adapter constructs an `ActivityTagsCollection` (copying the
supplied attribute pairs into the new `ActivityEvent`, or passing `null` when
empty), while `ActivityEventCollection` reads `Activity.Events` live and skips
any tag entry with a null key or null value when projecting owned or adopted
events to `SpanEvent`.

## Fallback behavior

Activity-backed storage falls back cleanly to standard Datadog `Span` storage
whenever an invariant cannot be satisfied:

- **Flag disabled**: `DD_TRACE_EXPERIMENTAL_FEATURES_ENABLED` does not include
  `activity_backed_spans`.
- **Unsupported runtime**: `System.Diagnostics.DiagnosticSource` is absent or
  older than 6.0, or one-time reflection/IL initialization fails.
- **64-bit root trace IDs**: When `DD_TRACE_128_BIT_TRACEID_GENERATION_ENABLED`
  is `false`, root spans without an explicit trace ID or parent fall back to
  standard `Span` storage so 64-bit root trace ID generation is preserved. Child
  spans in that trace inherit the 64-bit trace ID and still use Activity-backed
  storage.
- **Reserved span IDs unavailable**: If `explicitSpanId != 0` and
  `ActivityBackedReservedSpanIdStarter` failed to bind internal `Activity`
  start members (or pre-start W3C identity validation fails), the span falls
  back to standard `Span` storage without notifying listeners.
- **Invalid parent or creation error**: A parent with `SpanId == 0` or
  `TraceId == TraceId.Zero`, or any exception during `Activity` startup, stops
  any partially started `Activity` on a best-effort basis, restores
  `Activity.Current`, and falls back to standard `Span` storage.
- **Non-adoptable application Activities**: `ActivityBackingStore.TryAdopt`
  returns `null` (falling back to standard `OpenTelemetryTags` storage) for
  non-`Activity` objects, Datadog-owned `Datadog.Trace.ActivityBackedSpans`
  Activities, non-W3C/hierarchical IDs (`TraceId.Length != 32` or
  `SpanId.Length != 16`), or trace/span ID mismatches against `SpanContext`.

## Validation

### Unit tests

Focused unit test suites under `tracer/test/Datadog.Trace.Tests/Activity/`:

- `ActivityBackedSpanTests`: Owned Activity creation, live tag/event sharing,
  listener callbacks, parent resolution, async scope restoration, detached
  lifetimes, 64-bit root fallback, and serialization.
- `ActivityBackedIntegrationSpanTests`: Reserved span ID startup and fallback,
  `IntegrationTags` overlay precedence, typed property updates, and concurrent
  mutation.
- `ActivityBackedBridgeTests`: Adopted Activity bridge behavior, weak-reference
  reconciliation, `RetainStoppedActivity`, numeric metric parity, array/enumerable
  unrolling, `SetResourceAttribute`, and OTel/Datadog tag remapping.

Run the unit suites on `.NET 8`:

```sh
dotnet test tracer/test/Datadog.Trace.Tests/Datadog.Trace.Tests.csproj \
  -f net8.0 --filter 'FullyQualifiedName~ActivityBackedSpanTests|FullyQualifiedName~ActivityBackedIntegrationSpanTests|FullyQualifiedName~ActivityBackedBridgeTests'
```

### Process-level integration tests

End-to-end integration tests under
`tracer/test/Datadog.Trace.ClrProfiler.IntegrationTests/` exercise both
`activity_backed_spans` disabled and enabled against a built monitoring home:

| Tests | Coverage |
| --- | --- |
| `HttpMessageHandlerTests.HttpClient_SubmitsTraces` | Both storage modes on `.NET 6+` across handler, schema, query-string, and 128-bit/64-bit trace-ID settings; verifies manual span counts, HTTP span parenting, unique span IDs (no duplicate bridge spans), observed `Datadog.Trace.ActivityBackedSpans` Activities matching HTTP spans when enabled, and header propagation. |
| `HttpMessageHandlerTests.TracingDisabled_DoesNotSubmitsTraces` | Both storage modes on `.NET 6+` with per-request HTTP tracing disabled. |
| `NetActivitySdkTests.SubmitsTraces` | Both feature-flag values covering adopted W3C Activities, hierarchical fallback, tags, metrics, events, links, and status mapping. Activity-backed mode verifies against `NetActivitySdkTests.ActivityBacked.verified.txt` because shared storage observes `MiscSpan.SetStartTime` to year 2000, changing chronological snapshot order. |
| `OpenTelemetrySdkTests.SubmitsTraces`, `SubmitsTracesWithActivitySource`, `ActivityBackedSpans_AdoptsOpenTelemetrySdkActivity`, and `IntegrationDisabled` | Both feature-flag values with the OpenTelemetry .NET SDK provider, additional `ActivitySource` registration, resource attributes, live post-start `Activity.SetStartTime` adoption verification on `.NET 6+`, and bridge-disabled behavior. |

Run the targeted integration tests (after building the monitoring home and sample
applications for the target framework):

```sh
USE_FULL_TEST_CONFIG=false dotnet test tracer/test/Datadog.Trace.ClrProfiler.IntegrationTests/Datadog.Trace.ClrProfiler.IntegrationTests.csproj \
  -f net8.0 --no-build --no-restore \
  --filter 'FullyQualifiedName~HttpMessageHandlerTests|FullyQualifiedName~NetActivitySdkTests.SubmitsTraces|FullyQualifiedName~OpenTelemetrySdkTests.SubmitsTraces|FullyQualifiedName~OpenTelemetrySdkTests.ActivityBackedSpans_AdoptsOpenTelemetrySdkActivity|FullyQualifiedName~OpenTelemetrySdkTests.IntegrationDisabled'
```

## Current scope and known limits

- **Links**: Span links continue to use Datadog's existing `SpanLink` storage
  (`Activity.AddLink` requires `DiagnosticSource` 9+, whereas `DiagnosticSource`
  6–8 only accepts links at creation time).
- **Sampling independence**: Datadog trace sampling and `ActivityListener`
  sampling remain independent; full bidirectional sampling and tracestate
  synchronization are not yet unified.
- **Stop-callback ordering on adopted spans**: Because `Span.Finish` enqueues
  the span during Datadog's `ActivityStopped` callback, mutations performed by
  other listeners whose `ActivityStopped` callbacks run later are only observed
  if they occur before asynchronous serialization reads the retained `Activity`.
- **Performance**: Reflection/duck-typing overhead and allocation costs relative
  to standard `Span` storage should be benchmarked before removing the
  experimental flag.
