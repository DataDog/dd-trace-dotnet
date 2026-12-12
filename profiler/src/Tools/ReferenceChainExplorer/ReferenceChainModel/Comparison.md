# Reference tree comparison (M4)

Use `ReferenceTreeComparator.CompareFiles(expected, actual, expectedHistogram,
actualHistogram)` from `ReferenceChainModel` (.NET 11). Each tree can independently
be v1 JSON or DDRT. Histogram paths are optional and refer to each dump's
`histogram.json` (`[type, instances, bytes]` rows). For already loaded trees use
`ReferenceTreeComparator.Compare(expected, actual)`.

- `TreeDifferences` reports a path and expected/actual `Instances` and `Bytes`.
  A null side means absent. Paths start with `[category, first field or null,
  full root type]`, followed by `/` and each JSON-quoted child type. Repeated
  labels get `#1`, `#2`, … after sorting by counts, bytes and subtree. This
  preserves multiplicity even when two classes resolve to the same name.
  Table indices and serialization order have no meaning across dumps.
- `TreeMatches` covers only the counted output. Tree bytes are reserved (usually
  zero); they are not retained bytes. `HistogramMatches` and
  `HistogramDifferences` are null without both histograms. `ObjectPathsMatch`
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
walks fixture indices independently of GCDesc and the profiler. Each graph is
also replayed with a distinct type per object to make wrong owners observable.
It checks per-root discovery, not all possible paths. Use the reported
`std::mt19937` seed (0–999) and revision to reproduce a failure. Preserve test
XML and any failing artifacts under the original label.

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
