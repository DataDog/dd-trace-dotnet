# Reference-chain measurement (M3)

For separate diagnostic runs, enable native debug logging and set
`DD_INTERNAL_PROFILING_HEAPSNAPSHOT_REFERENCE_TREE_FORMAT=5` (binary plus the
existing benchmark bit). Keep `DD_PROFILING_GC_ENABLED=1` for all three controls.
`DD_PROFILING_HEAPSNAPSHOT_ENABLED=0` observes GC only. With snapshots enabled,
`DD_INTERNAL_PROFILING_HEAPSNAPSHOT_SKIP_TRAVERSAL=1` selects histogram only;
`0` selects the legacy walk. Format `1` disables benchmark diagnostics and keeps
binary output. No new wire format, forced collection or changed limit.

Read one JSON object after `RC_DIAGNOSTIC ` in each native log line. Partition
by process before joining. Absent fields/events mean **unavailable**, not zero.
`timestampMs` and interval endpoints are process-local steady-clock observations
at callback delivery, not UTC or runtime emission times.

- `gcStart`/`gcEnd`: `gcNumber`, generation and raw CLR reason/type on start.
  Keep induced reasons (1, 7, 9, 10) separate from natural collections. Only a
  `dumpStart` links the selected induced GC to a `dumpId`; other induced events
  are not evidence of a snapshot.
- `suspendBegin`/`restartEnd`: join on `beginMs` returned with the paired end.
  Keep all pairs per GC, including multiple background pauses. An orphan,
  duplicate, reversed or mismatched pair invalidates the affected measurement.
  No `restartEnd` means no completed pause, even if `gcEnd` arrived.
- `heapStats`: sizes of gen2, LOH and (v2) POH, pinned objects and handles.
  `heapHistory`: `heapCount` is the observed CLR `NumHeaps` for this GC, a
  positive JSON integer (for example, `"heapCount":4`). A zero count is
  unavailable; omit the field and keep pause mode, pressure and mechanism
  flags. These events do not report `managedLimitBytes` or establish GC settings.
  Generation size is not live, committed or fragmented bytes. Require
  independent runtime data for committed bytes, per-generation fragmentation,
  effective server/background settings and hard limits. Do not infer settings
  from requested values or a single GC.
- `decision`: `requested`, `disabled`, `busy`, `cooldown`, `pressure`, `delayFirst` or
  `interval`. Keep no-dump windows. `sessionBusy` records a rejected start;
  `sessionStart`, `sessionReturn` and `sessionStop` identify each attempt and
  include HRESULTs on return. The start call can contain the entire induced GC.
- `dumpEnd`: `dumpMs` starts at the manager's induced GC start. `firstBatchMs`
  and `lastBatchMs` bound serialized handler work inside the histogram lock.
  Counts distinguish node, edge, root and static batches from callbacks (one
  per static variable). `runtimeEdges` counts bulk edge records, `slots` counts
  GCDesc slots read including nulls, `edges` counts valid discovered reference
  occurrences including revisits. `acceptedRoots` counts tree insertions including
  repeated instances. `depthLoss` counts unexpanded frames, not lost descendants.
  `stopReason` is `TraversalStopReason` (0 = none); also check `layoutTrusted`,
  `faults`, `bitmapCapHits` and `skipReason`. Compare `bitmapPages` against
  `heapPageSpanBytes` (first to last visited 1 MiB page, inclusive). This is
  not measured fragmentation. Never infer parity from fewer rows.
- `suspensionMs = nodeHandlerMs + edgeHandlerMs + rootHandlerExclusiveMs +
  walkMs + residualMs`. Walk time is nested inside root handlers and subtracted
  once. Residual includes runtime work, parser work, lock waits, gaps and
  observation costs; it is not pure GC CPU. Overlap or out-of-pause handlers
  prevent reconciliation. `callbackCpuMs` sums thread CPU deltas in the same
  handlers (Windows thread times or thread CPU clock), not process CPU.
  Neither dump nor session nor export time is additive to suspension.
- `peakTrackedBytes` records simultaneous `bitmapBytes` (pages, reserved page
  pointers and index), `vectorBytes` (stack and dimension capacities), `treeBytes`
  (nodes and maps), `histogramBytes`, diagnostic `rootIndexBytes` and
  `transientBytes` (old buffers during growth). Maps estimate value payload plus
  a pointer per bucket. This excludes allocator overhead, implementation-specific
  links, field text, serializer scratch, fixed objects and the separate inline
  cache. It is not private bytes or a hard memory bound.
- `cleanup` reports retained tracked storage after session cleanup and metadata
  resolution, with `cacheBytes` and `cacheEntries` separate. `histogramExport`
  and `treeExport` report serialization/clear time, output bytes and retained
  storage independently. Export can precede cleanup. Never add retained samples.

## Evidence status

**Inconclusive.** Synthetic fixtures in `ReferenceChainDiagnosticsTest.cpp` are
not performance data. W0 cold/warm (off, histogram, walk), W15 and S1 live cells,
independent runtime reconciliation, timer resolution, instrumentation, validation
and observer overhead, and paired cost deltas are unverified. No reservation or
acceptance labels have been consumed.

After explicit approval use immutable `rc-m3-<variant>-<workload>-<scale>-<profile>-<seed>-<run>`
labels. Keep B0 (`d89223ca76cb0e83f0e6f5d7dc04b1a330fd6c36`), the matched
diagnostic build B0m and diagnostics-off controls on identical inputs. Measure
observer-only and validation costs separately; check raw runtime suspension
events by process and GC number before scoring. Preserve hashes, raw failed
rows, reservation ID and validity reason. Exclude waiting and interrupted
blocks. Report paired histogram-minus-off and walk-minus-histogram differences,
not causal exclusive timers. Withhold claims until overhead, output and workload
shape are verified.
