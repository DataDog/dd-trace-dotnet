# B1 · adjacent eligible roots

**Inconclusive.** `rc-b1-adjacent` is a native test trial only. There is no
runtime switch, production cache, live measurement or wider cache. Only the
test executable compiles the hooks (`DD_TEST_REFERENCE_EDGES`); `DD_TEST`
alone would also affect the profiler's static library.

## Synthetic check

Run `AdjacentRootReplay*.*:ReferenceChainOracleTest.*:ReferenceChainTraverserFaultTest.*`
with the native test executable under [shared access](README.md#laptop-launch-contract-windows).
Feed every eligible occurrence to one trial for the lifetime of a suspended
synthetic dump. Never carry the trial or its address key across dumps.

- `SeedRoot` counts every occurrence in order, including the category and
  first nonempty field. A completed walk records **increments**, not totals
  from the merged tree. Only descendant types, parent indices and counts are
  replayed. Node pointers are temporary and cleared between calls.
- The key includes the preceding eligible address, class, layout size and
  the single reference series (offset and encoded size). Recheck the root
  descriptor under the seed guard before replay. Only direct layouts with
  an explicit successful fixture verdict for every scanned type qualify.
  A cached null result alone cannot distinguish a negative from a fault.
  Pending self-tests, unresolved metadata, module unload, inline attribution,
  failed lookups, faults, depth loss, stops or more than 256 scratch entries
  (including the root) prevent reuse. The original walk is never deferred
  or repeated to fill the cache.
- The oracle compares every ordered prefix on 1,000 seeded graphs. Compare
  the tree and expansion count to an independent legacy walk of the same
  synthetic heap with matching layout checks and warmed metadata. The
  eight-occurrence same-hub fixture expects seven distance-one hits and
  no expansions on hits. The two distinct wrappers in `A,B,A` share a hub
  but expect zero hits (the repeat is distance two). These are fixed test
  inputs, not evidence of live W1/W2 eligibility or timing.

## Before a decision

Integrate only after the workload, diagnostics and controls are available.
Follow the [measurement protocol](Measurements.md) and [laptop gate](README.md).
Force walks with legacy guards and experimental Start and Stop off. For
W0–W5, W11 and W12 at 100K (including G1), verify shape and ordered eligible
roots by category and mode. Require independent same-snapshot Q1 including
histogram and first fields. Reject any complete mismatch or filtered-root
win; report partial cases separately. Outside timing, record distance among
eligible occurrences, expansions per distinct expanded object, peak entries
and bytes, and W2 as the negative control. Only consider a separately labelled
wider cache if nonadjacent repeats justify it.

Use immutable `rc-b1-<variant>-<workload>-<scale>-<profile>-<seed>-<run>`
labels. Verify B0 (`d89223ca76cb0e83f0e6f5d7dc04b1a330fd6c36`), B0m, the
last accepted builder and candidate hashes, sample, harness, seed and headroom.
Require local notice, permission and one exclusive reservation per paired
block. Charge setup, walk and replay; record actual counts, quality, process
CPU (primary, ms), peak and retained memory (bytes), suspension and fixed-work
wall time (ms). Archive failures, reservation ID and validity reason. Exclude
interrupted blocks and waiting time. No costs or live quality are available yet.
