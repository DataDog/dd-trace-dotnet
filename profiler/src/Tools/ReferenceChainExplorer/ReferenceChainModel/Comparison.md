# Reference tree comparison (M4)

Use `ReferenceTreeComparator.CompareFiles(expected, actual, expectedHistogram,
actualHistogram)` from `ReferenceChainModel` (.NET 11). Each tree can independently
be v1 JSON or DDRT. Supply both dumps' `histogram.json` paths or neither.
A single path throws `ArgumentException`. Each histogram must be an array of
`[type, instances, bytes]` rows. For already loaded trees use
`ReferenceTreeComparator.Compare(expected, actual)`.

- `TreeDifferences` reports a path and expected/actual `Instances` and `Bytes`.
  A null side means absent. Paths start with `[category, first field or null,
  full root type]`, followed by `/` and each JSON-quoted child type. Repeated
  labels get `#1`, `#2`, … after sorting by counts, bytes and subtree. This
  preserves multiplicity even when two classes resolve to the same name.
  Table indices and serialization order have no meaning across dumps.
- `TreeMatches` covers only the counted output. Tree bytes are reserved (usually
  zero); they are not retained bytes. `HistogramMatches` and
  `HistogramDifferences` are null when histograms are omitted. `ObjectPathsMatch`
  and `UniqueIdentitiesMatch` are always null for files: aggregation loses
  individual owners, aliases and addresses. Null means **unknown**, not success.
- Treat parse or comparison exceptions as invalid input. Keep both inputs,
  hashes, differences and failure reason. Require both matches for Q1 and
  independently verify completion, identical ordered eligible roots, snapshot
  and cache state, depth loss, exclusions, faults and failed lookups. A `?`
  name is not evidence of type identity. Different snapshots indicate drift
  only. Never replay addresses after restart.

## Reproducible synthetic inputs

`profiler/test/Datadog.Profiler.IntegrationTests/ReferenceChain/Fixtures` contains
a counted legacy example and a histogram with a planted size change.
`ReferenceTreeComparatorTest` supplies a hand-encoded, reordered DDRT equivalent
and individual corruptions. `ReferenceChainOracleTest.*` in the native tests
walks fixture indices independently of GCDesc and the profiler. For each root
it checks first visits and ordered paths against direct edges recorded only in
the native test executable. It also replays the graph with a distinct type per
object to check attribution in the emitted tree. This checks discovery paths,
not all possible paths. Use the reported
`std::mt19937` seed (0–999) and revision to reproduce a failure. Preserve test
XML and any failing artifacts under the original label.

## Opt-in validation cost

Outside the profiler run, call `ReferenceTreeComparator.MeasureFiles(label,
expected, actual)` once per labeled pair. For a synthetic self-check pass
`rc-m4-legacy-fixture-1-test-0-1` and the path to `legacy.json` twice.
Serialize the returned record to a new artifact under the label. `LoadMs`
covers loading both trees; `CompareMs` covers only `Compare` on the preloaded
trees, including canonicalization. Neither includes histogram checks or writing
the record. Retain `Result.TreeDifferences` on mismatch. `ValidForAcceptance`
is always false: `ValidityReason` distinguishes a mismatch from an unverified
reservation. Unit tests use a synthetic clock, not performance evidence.

## Decision and remaining evidence

**Inconclusive for acceptance.** No real W0 pair or authorized timing block.
Reservation ID unavailable; validity unverified. B0, B0m/P, candidate,
comparator and observer costs (CPU, memory, suspension, wall) and paired deltas
are unavailable. Less output fails exactness regardless of time saved.

For subsequent validation use immutable `rc-m4-<variant>-<workload>-<scale>-<profile>-<seed>-<run>`
labels, one per variant. Hold the workload and inputs fixed; retain B0
`d89223ca76cb0e83f0e6f5d7dc04b1a330fd6c36`. Use W0 scenario 31 parameter 7
unchanged. After interactive permission, use a verified exclusive reservation
for each complete randomized paired block. Record the reservation ID and validity
reason. Measure file loading separately from `Compare` on preloaded trees,
outside profiler timing; pair controls with and without validation and measure
observer overhead separately. Exclude waiting and interrupted blocks.
