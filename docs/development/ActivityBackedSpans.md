# Activity-backed manual spans POC

This experiment lets Datadog manual instrumentation and Activity consumers observe
the same operation and mutate the same string-tag storage while it runs. It covers
direct `Tracer.StartActive()` calls against `Datadog.Trace.dll`.
The `Datadog.Trace.Manual.dll` forwarding path retains its existing span storage.

Enable it explicitly before starting the instrumented process:

```text
DD_TRACE_EXPERIMENTAL_FEATURES_ENABLED=activity_backed_spans
```

The `all` experimental-features value does not enable this POC. Automatic
integrations and application-created Activities continue to use their existing
storage and bridge paths.

## Runtime requirements

The application must have System.Diagnostics.DiagnosticSource 6+ available. The
tracer resolves the application's types and uses duck typing, so it does not add
a DiagnosticSource dependency to the .NET Framework tracer. Missing or older
versions use the existing span storage. Capability discovery is cached on the
first experimental span; late loading and multiple assembly load contexts are
outside this POC.

The implementation compiles in the `net461` tracer assembly and the modern tracer
assembly. The current runtime verification uses .NET 6 and .NET 8 unit tests;
Framework runtime behavior remains unverified.

## Internal span abstraction

`Datadog.Trace.Span` and its `ISpan` implementation are unchanged. Scopes,
trace buffering, sampling, processors, and serializers consume the
`TraceSpan` contract, whose Datadog metadata helpers operate on each implementation's
own storage.

The default `TraceSpan` constructor wraps an existing `Span`. A weak-key cache
preserves adapter identity when the original span finishes itself. The cache does not extend the
lifetime of abandoned spans and contains entries only for native-storage spans.

`ActivityBackedSpan` reads resource name, start time, duration, string tags, and events
from `ActivityBackingStore`. It owns operation name, type, error state, links,
and the OpenTelemetry-semantics flag directly. Service metadata remains
on its `SpanContext`; numeric metrics and structured metadata use the backing
store's inherited `TagsList` storage. No inner `Span` is allocated or retained,
and Activity-backed spans use a protected constructor that does not create or
register native Span storage.

Every pipeline consumer retains the selected implementation and reads the
Activity's live values, including changes made by stop callbacks before sampling
and serialization. There is no completion-time snapshot into a normal span.

Ordinary spans still incur an adapter allocation and weak-cache lookups.
Activity-backed spans retain their Activity, backing store, and duck proxies.
The performance and allocation costs require measurement before production adoption.

## Storage and ownership

| Data | Experimental owner |
| --- | --- |
| Trace ID | Activity inherits it from the resolved parent or generates it for a root; SpanContext caches the numeric and raw representations |
| Span ID | Activity generates it; SpanContext caches the numeric and raw representations |
| Start time and duration | Activity; ActivityBackedSpan reads and writes this storage |
| Resource name | Activity.DisplayName |
| Ordinary string tags | Activity.TagObjects, through ActivityBackingStore |
| Events | Activity.Events; Datadog AddEvent writes to the Activity immediately, and the pipeline reads a live view |
| Operation name | Datadog retains its mutable operation name; Activity.OperationName is its initial name |
| Service, span type, error, numeric metrics, meta_struct, links | Existing Datadog storage |
| Trace sampling, trace tags, buffering, processors, serialization and transport | Existing Datadog pipeline |

Special tags such as `env`, `version`, and `manual.keep` retain their existing
Datadog semantics. Typed integration tag classes are deliberately outside the
experiment; many integrations set those properties directly.

Events added through either API, including in Activity stop callbacks, are visible
to Datadog serialization without a second stored event list. Event attributes
follow Activity's semantics: its event constructor copies the supplied tags and
discards null-valued tags. Links retain their
existing Datadog implementation: DiagnosticSource 6-8 only accepts Activity links
at creation, while `Activity.AddLink` requires version 9+.

Activities use the source `Datadog.Trace.ActivityBackedSpans`. A dedicated listener
requests `AllData` to guarantee a backing object without requiring an external
listener. The existing Activity-to-span bridge excludes that source, so starting
or stopping an experimental Activity does not create another Datadog span or add
it to the bridge's weak-reference reconciliation map.

Parent resolution keeps an explicit parent, then the distributed/active Datadog
parent, ahead of `Activity.Current`. With no Datadog parent, an eligible ambient
W3C Activity supplies both the trace ID and parent span ID. This lookup reads
`Activity.Current` directly and does not require the Activity-to-span bridge to
have initialized. Ignored sources and hierarchical Activities are not inherited.
`SpanContext.None` always requests a new root, including during sampling.

The Activity is created through the `ActivityContext` overload so sampling
callbacks see the final trace ID and a real parent context (or no parent for a
root). Its IDs are never overwritten after sampling. A matching ambient parent
also preserves Activity's parent object, trace flags, and tracestate. Explicit
Datadog parents supply their W3C propagation flags, tracestate, and remote status.

Creation starts the Activity, builds the Datadog context from its final IDs, and
restores the previous Activity. Scope activation makes that same instance current.
Closing a scope with `FinishOnClose=true` finishes the span and stops its
Activity, restoring the context saved at activation. With `FinishOnClose=false`,
closing the active scope restores the previous Activity without stopping this one.
A later span finish preserves an unrelated Activity that is current at that time.

## Validation

Activity-specific unit tests cover live sharing, listener identity and mutations,
async context restoration, independent scope/span lifetimes, explicit roots, and
the opt-in boundary for internal spans. Parent/sampling coverage checks root and
child IDs, ambient inheritance, Datadog parent precedence, and remote context.
The live-sharing test also checks the serialized payload and that the span is
exported once.

Focused unit tests on modern .NET:

```sh
dotnet test tracer/test/Datadog.Trace.Tests/Datadog.Trace.Tests.csproj \
  -f net8.0 --filter FullyQualifiedName~ActivityBackedSpanTests
```

The existing `SpanTests` contracts also run in two fixtures: `SpanTests` uses the
original storage, and `ActivityBackedSpanContractTests` inherits the same tests with Activity
storage enabled. Event attributes are compared by value because Activity owns their
collection; additional cases cover special tags,
manual sampling, numeric pseudo-tags, and mutations after completion. Creation helpers
assert which storage was actually selected, so fallback cannot produce a false pass.
They also close test scopes and Activities during teardown. The native fixture
runs through the `TraceSpan` adapter; `TraceSpanTests` separately verifies direct
completion and root identity through the original `Span`. Mixed-trace tests cover
native roots with Activity-backed children and the reverse. Stop-callback tests
verify that the sampler, trace buffer, and serialized payload all observe live
Activity values.

The Activity fixture's detached-span helper creates a manual scope with
`FinishOnClose=false` and immediately closes it. Constructor-only tests supply the
backing Activity directly. This exercises storage contracts without expanding the
production POC to internal `StartSpan()` calls. The Activity fixture runs on .NET
6+; older unit-test targets retain their DiagnosticSource 4.7 dependency and the
original fixture.

Run both contract fixtures with:

```sh
dotnet test tracer/test/Datadog.Trace.Tests/Datadog.Trace.Tests.csproj \
  -f net8.0 --filter 'FullyQualifiedName~Datadog.Trace.Tests.SpanTests.|FullyQualifiedName~Datadog.Trace.Tests.ActivityBackedSpanContractTests.'
```

Both fixtures run the same contract cases. The original cases pass with native
storage; Activity storage retains the known failure in
`Finish_EndTimeInThePast_DurationIs0`: the contract expects zero, but the Activity
path returns one tick. That failure remains enabled to expose the parity gap.

### Process-level integration coverage

Run the existing HTTP and Activity workloads on .NET 6 and .NET 8 against a freshly
built monitoring home:

| Tests | Coverage |
| --- | --- |
| `HttpMessageHandlerTests.HttpClient_SubmitsTraces` | Both storage options across the existing handler, metadata-schema, query-string, and trace-ID settings; manual span counts, HTTP parenting, and propagation |
| `HttpMessageHandlerTests.TracingDisabled_DoesNotSubmitsTraces` | Both storage options with per-request HTTP tracing disabled |
| `NetActivitySdkTests.SubmitsTraces` | Both feature-flag values against the same Activity bridge, event, link, and metadata snapshot |
| `OpenTelemetrySdkTests.SubmitsTraces`, `SubmitsTracesWithActivitySource`, and `IntegrationDisabled` | Both feature-flag values with a real OpenTelemetry SDK provider, additional source registration, and the bridge disabled |

The HTTP sample already invokes the full tracer through `SampleHelpers.CreateScope`
around its synchronous and asynchronous requests. Its workload is unchanged between
the storage options. Counting manual spans alongside HTTP spans detects duplicate
bridge spans, and propagation checks account for Activity's 128-bit ID generation.
Older HTTP test targets retain only native storage because the experiment requires
DiagnosticSource 6+. Focused live-event sharing assertions remain in the existing
`Datadog.Trace.Tests.Activity.ActivityBackedSpanTests` unit fixture.

Build the test assembly and the `HttpMessageHandler`, `NetActivitySdk`, and `OpenTelemetrySdk` samples
for the selected framework before running the pairwise matrix:

```sh
USE_FULL_TEST_CONFIG=false dotnet test tracer/test/Datadog.Trace.ClrProfiler.IntegrationTests/Datadog.Trace.ClrProfiler.IntegrationTests.csproj \
  -f net8.0 --no-build --no-restore \
  --filter 'FullyQualifiedName~HttpMessageHandlerTests|FullyQualifiedName~NetActivitySdkTests.SubmitsTraces|FullyQualifiedName~OpenTelemetrySdkTests.SubmitsTraces|FullyQualifiedName~OpenTelemetrySdkTests.IntegrationDisabled'
```

Repeat with `-f net6.0`. These tests use local mock agents and an HTTP server;
they do not require external services. The older-DiagnosticSource fallback still
needs the existing `ActivityBackedSpanCompatibilityTests` on .NET Framework or
.NET Core 3.1; modern runtimes supply DiagnosticSource 6+ themselves.

## Deliberate POC limits

- Datadog owns completion. Consumers may inspect the Activity and change its
  string tags, display name, or start time while it runs. Consumer-driven stopping,
  concurrent mutation, mutation after completion, and out-of-order scope disposal
  need further lifecycle work.
- New roots use Activity's 128-bit trace ID generator, including when legacy
  Datadog ID generation is selected, and do not use Datadog's timestamp layout.
  Inherited trace IDs keep their original value. Activity also generates
  full-width span IDs. Datadog trace sampling and Activity listener sampling
  remain independent; full sampling and tracestate synchronization need a
  subsequent design pass.
- Zero or negative durations become one tick, matching Activity's
  nonzero completed-duration convention.
- Activity.Kind is Internal. Only string and `int` Activity attributes are
  exported as string tags.
- Factory reflection, duck proxies, listener callbacks, and the extra Activity
  allocation have not been benchmarked. This POC demonstrates sharing, not an
  allocation or throughput improvement.

Adopting application-created Activities should be a separate step. In particular,
making the current bridge's mapped spans strongly retain their Activities would
prevent its abandoned-Activity weak-reference cleanup from working.
