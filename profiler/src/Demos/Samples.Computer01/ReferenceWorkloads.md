# Reference-chain fixture manifest

`Samples.Computer01 --scenario 31 --param N --timeout seconds` runs one graph
per process on .NET 6+ (comparison target: Release x64 .NET 10). The existing
controls, including W0 (`7`) and `12`–`24`, do not read these settings or emit
new markers. Use the same frozen sample for every profiler version.

Set these four optional variables **on the child only**:

- `REFERENCE_CHAIN_SCALE`: positive decimal count, default 128 (W13: 1).
- `REFERENCE_CHAIN_SEED`: decimal 0–2147483647, default 37.
- `REFERENCE_CHAIN_PROFILE`: GC/limit/schedule ID, default `default`. The driver
  configures GC and limits. Only `S1` and `S1_…` change the episode schedule.
- `REFERENCE_CHAIN_VARIANT`: case-sensitive graph shape, **not** a profiler build.
  The first shape below is the default. An invalid shape, count or seed fails the
  run. Do not interpret a missing marker, error or short timeout as success.

Record one immutable label `rc-m2-<shape>-W<n>-<scale>-<profile>-<seed>-<run>`
per trial. Start at `RC_WORKLOAD ` followed by a single JSON line with `event`
`ready`; setup precedes this boundary. Every line has `param`, `scale`, `seed`,
`profile`, `variant`, cumulative `workUnits`, monotonic `elapsedMs` since
readiness and event-specific `details`. On .NET 7+ `ready` also includes
top-level `managedLimitBytes` when the GC reports a numeric `GCHeapHardLimit`
without competing percentage or per-heap limits. Zero means the runtime
reported unset. Missing means unknown, never a value inferred from the
requested profile, environment or available memory.

Only W8 and W12 (1024 requests) and W11 (8 collectible module loads) emit
one `workEnd`. Its `elapsedMs` is the unrounded duration of that batch after
`ready` output and before marker serialization or waiting. A nonpositive
duration cannot support throughput. W1–W7 and W13–W15 have no fixed batch:
setup, growth and holding a graph are not throughput work. W9/W10 emit
timed episode markers, never `workEnd`. Absence of fixed-work evidence in
these cases is intentional; never substitute process lifetime.
If the service has stopped before or immediately after a batch, `workInterrupted`
(`phase`: `setup` or `batch`) replaces completion. Exclude the entire block.

`stop` precedes cleanup, `released` confirms worker joins,
handle release and root cleanup. Use a timeout that includes setup and the entire
observation window. These are app markers, not profiler diagnostics or proof
that the profiler saw the intended roots.

## Shapes and scale units

- W1 (`25`) `same-1`; W2 (`26`) `equal-1`, `varied-1`. Scale counts shared
  payloads. Suffix = parked workers (1, 8, 64); same hub, distinct one-hop
  sessions or 1–4 hops. Check eligible stack addresses independently.
- W3 (`27`) `closed-32-2`; W4 (`28`) `first-32-2`, `last-32-2`. Suffixes =
  strong handles and optional workers (omit workers for 64). Use `closed-3200`,
  `first-3200`, `last-3200` with scale 20000 and 32 generic static slots.
  Check batch boundaries, generic static eligibility, parent cycles, catalog
  and sibling order in the dump. Increase handles only if needed (max 32000).
- W5 (`29`) `owners`: scale = payloads (100000). Two same-name static caches,
  one indirect; same-type decoy, strong and weak handles, one worker.
- W6 (`30`) `middle`, `early`, `late` require at least three entries. The
  specified third is the zero-based discovery order (`rareOrdinal`), not the
  dictionary key (`rareIndex`): sessions drain in reverse entry order.
  `grouped-N` / `alternating-N` use 1, 4, 5 or 16 types.
  `string` / `object` optionally take `-null`, `-alias` or `-null-alias`.
  Scale counts list items (up to 10M); string, sparse, null and struct slots
  cap at 2M each, dictionary entries at 50K. Compare one axis at a time.
- W7 (`31`) `single`, `double`, `cycle`, `rediscover`: scale counts links.
  Include 127, 128, 129 and 100000. `rediscover` requires at least 128 links.
  The strong handle roots the array at depth 1. Its second slot drains first;
  link 128 is marked at depth 129 but cannot expand. A wrapper in slot zero
  then reaches the same link at depth 3.
- W8 (`32`) `ordered-64`, `shuffled-64`: suffix = bytes per pooled buffer.
  Scale counts cache targets (minimum 4; 1M, 5M, 10M, 25M), excluding one index.
  Shuffle whole four-target groups, leaving a partial final group in place.
  A single group checks construction only, not a change in locality.
  W12 (`36`) `cache`: 10K, 50K, 100K, 500K stable keyed targets. Both run
  1024 requests per batch. Report app survivors separately from runtime objects.
- W9 (`33`) `low`, `high`; W10 (`34`) `leak`. Scale counts 4096-byte slots at
  peak, not total heap bytes. Each tick runs 16 requests. Compare low/high at
  equal capacity. Observe measured pressure separately, especially for L1.
  `episodeStart`, `episodeEnd` and `episodeInterrupted` identify cycle and phase.
  Repeats in one process without forcing collections. Phases last 16 ticks
  (4 seconds), S1 1200 ticks (5 minutes), `S1_test` only 4 ticks for synthetic
  checks. Compare actual and scheduled elapsed times. Do not count incomplete
  phases as full episodes or infer 12 eligible collections from a duration.
- W11 (`35`) `disjoint`, `shared`: scale counts typed sessions across two
  groups. Eight collectible modules per batch; hold out an independent seed
  and scale. Verify actual unloads separately.
- W13 (`37`) `buffers-1024`: scale counts buffers, suffix = KiB per buffer.
  Scale 64 and 256 for 1 MiB buffers. `grow` replaces touched 1 MiB buffers
  with 2 MiB buffers at fixed count after 5 seconds (`growth` marker).
- W14 (`38`) `sparse`, `dense`: scale counts nodes (1M, 5M, 10M). The index
  reaches every node. `match` takes a MiB target instead (64 or 256) and uses
  a starting x64 estimate including index slots. Recalibrate with explicit node
  counts if measured application bytes differ from W13 by more than 5%.
- W15 (`39`) `packed`, `fragmented`, `poh`: scale counts surviving 4 KiB buffers,
  one pinned handle per eight in every layout. The setup GC reports whole-heap
  fragmentation and pins only. Validate bitmap pages, address span, path parity
  and actual contrast separately; compaction may erase the intended difference.

## Validate independent observations

Use the offline [evidence fixture](../../../test/Datadog.Profiler.IntegrationTests/ReferenceChain/Test-ReferenceWorkloadEvidence.ps1)
on one normalized record per observation or pair. From the repository root:

```powershell
$fixture = './profiler/test/Datadog.Profiler.IntegrationTests/ReferenceChain/Test-ReferenceWorkloadEvidence.ps1'
$row = Get-Content -Raw -LiteralPath $observationPath | ConvertFrom-Json -AsHashtable
& $fixture -Evidence $row | ConvertTo-Json -Depth 12
```

Keep the raw record even on failure. The fixture throws on mismatches and
returns the input, including provenance, on success. Run the adjacent
`Test-ReferenceWorkloadEvidence.Tests.ps1` manually with PowerShell 7.4 or later.
These synthetic checks are not part of the xUnit or CI suites and produce no measurements.

- Supply `kind` (`synthetic` or `acceptance`), `param`, `variant`, `scale`,
  `complete` and `interrupted`. For acceptance, attach the verified gate
  `reservationId`, `valid` and `validityReason`. This offline check cannot
  establish permission, validate a lease or qualify an interrupted block.
- Freeze `expected` before the run: `minLiveObjects`, `maxLiveObjects`,
  `minLiveBytes`, `maxLiveBytes`, `edges` and ordered retainer `paths` with
  multiplicities. Populate `observed` independently from identity-aware
  snapshots: `liveObjects`, `liveBytes` including indexes, `edges`, `paths`,
  then `remainingHandles` and `remainingWorkers` after teardown. Use the same
  application scope on both sides. A marker, allocation count, type histogram
  or sum of repeated object sizes is not a substitute.
- W6 needs planned `entries` and `rareOrdinal`, observed `rareHits`,
  `rareIndex` and `rareOrdinal`. W14 `match` needs a W13 `buffers-1024`
  `comparison` with the same MiB target (5% tolerance). W15 `fragmented`
  needs a `packed` comparison at matching scale. Record `pinnedObjects`,
  `fragmentedBytes`, `occupiedBitmapPages` and `addressSpanBytes` in both.
  The comparison is another graph observation inside the same paired block.
- For W0 supply `mode: appOnly` and independently observed `userCpuMs`,
  `kernelCpuMs`, `activeWallMs`, `peakPrivateBytes` for the active app
  interval and separate `waitingMs`. Never use process lifetime or infer
  work by subtracting a nominal sleep. Without active boundaries, mark
  this cost unavailable. Record observer cost in its own control series.

## Evidence status

**Inconclusive.** Small synthetic checks establish fixture behavior only. Live
counts, edges, root identities, rare hits, byte matching, layout contrast,
long-running behavior, W0 app cost, paired deltas and observer cost are
unavailable. No acceptance reservation or timing result. Never use a smoke
run as performance evidence. Keep failed rows and mark mismatches unverified.
Large tiers (especially W8 2–8 GiB and W13 2/4 GiB) are manual only. Preflight
physical and managed headroom including the worker, baseline and profiler;
stop before paging or allocation failure. The managed budget check is not a
host preflight. Use the project gate and obtain interactive permission for
each acceptance block.
