# A2 · Histogram growth shadow replay

**Inconclusive.** Synthetic inputs only. No live capture, admission change,
calibration, timing or trial labels. A suspect is not a leak or a useful path.

Run from this directory in a fresh x64 PowerShell 7.5+ session:

```powershell
.\Invoke-Laptop.ps1 -Executable "$PSHOME\pwsh.exe" -Arguments @('-NoProfile', '-File', "$PWD\Test-HistogramGrowth.ps1")
```

## Replay contract

In a shared job, stream normalized dictionaries for **one process**, in order:

```powershell
$records | .\Replay-HistogramGrowth.ps1 -MaxTypes $predeclaredLimit
```

Use increasing or equal steady-clock `timestampMs` on every row. `event` is
`skipped` (retain a no-probe opportunity), `unload` (invalidate all identities)
or `probe` (one per attempt, including failed and cold). For example:

```powershell
@{ event = 'probe'; timestampMs = 1000; probeId = 1; complete = $true
   objectCount = 64; totalBytes = 64MB; cpuMs = 1.5; suspensionMs = 2
   histogram = @(@{ typeId = 13; instanceCount = 64; totalSize = 64MB }) }
```

- Start `probeId` at 1. A gap starts fresh; duplicate or reversed probes,
  invalid clocks or dropped events invalidate the process. Retain raw inputs.
  `attempts` counts observed probes. Cumulative probe CPU and suspension (ms)
  include failed probes and warm-up. A missing cost makes that total unknown;
  a missing probe invalidates both totals. These are **input** costs, not
  measured process costs or an estimate of the cost of replay.
- Use positive process-local numeric type tokens, not addresses or display
  names. IDs, counts and sizes must fit signed 64-bit integers. Each complete
  probe needs independent `objectCount` and `totalBytes` totals from node
  delivery. Mismatched totals, duplicate IDs, incomplete or oversized probes
  clear history. Never truncate to fit. A type must occur in all three probes.
- The replay copies the numbers before the next delivery. `historyBytes`
  counts three 64-bit fields per retained type per probe, at most
  `72 × MaxTypes` bytes. This excludes array headers, bookkeeping, inputs,
  sorting and output. It is not a process or native memory measurement.
- Compare the same three completed probes twice: strictly rising counts
  (`byCount`), then strictly rising bytes (`byBytes`). Sort by last minus first
  descending, then token ascending. Return at most five per metric, not their
  union. Null means not ranked; an empty list means no sustained growth.

## Synthetic checks and missing evidence

With two seeded growers and one pool that plateaus, top-five recall was 1/2
by count and 2/2 by bytes (216 B history). At fixed count, replacing buffers
twice added 128 MiB; only byte ranking found them. Seven competing growers
gave 5/7 for each metric (504 B), with different winners. A pool growing twice
can produce the same signal as a leak; use independent episode and owner
evidence and count false positives. No live workload shape has been verified.

The exported histogram lacks stable identities. M3 totals alone cannot supply
these rows. A future benchmark producer must copy bounded numeric entries
from the completed `OnBulkNodes` histogram under its lock before
`GetAndClearHeapSnapshotText` clears it. Invalidate on `OnModuleUnloaded`,
including unload during collection. Publish only after restart. Never run
this script in a callback or change legacy traversal or stopping limits.

Before live trials follow [the laptop protocol](README.md) and
[measurement contract](Measurements.md). Require explicit local permission,
exclusive access, calibrated controls, disk and memory headroom, matching
sample, harness and seed. Keep all other settings fixed. Use separate immutable
`rc-a2-<variant>-<workload>-<scale>-<profile>-<seed>-<run>` labels. Archive
failures, hashes, reservation ID and validity reason. Exclude interrupted
blocks and waiting time. Compare with last accepted P, B0m and original B0
(`d89223ca76cb0e83f0e6f5d7dc04b1a330fd6c36`) where comparable; B0 lacks M3.

Verify W9/W10 over matched horizons, W11 module churn and W12 at 100K
over equal batches. Require repeated growth for scenarios 13–16 and 19,
W13 at fixed count and W14 by count. One replacement or a static graph
cannot prove two rises. Record actual live counts, episode recall, false
starts, skipped windows, time to first useful path (censor misses), CPU ms,
peak and retained bytes, total suspension ms and wall ms. Less output is
not an exact speedup.
