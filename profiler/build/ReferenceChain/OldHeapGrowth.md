# A1 · Old-heap growth shadow replay

**Inconclusive.** This is an offline comparison of two signals, not a
snapshot request or evidence of a useful path. No production changes, live
trials, reservations, labels consumed or calibrated thresholds.

From this directory, run the synthetic clock tests under shared access:

```powershell
.\Invoke-Laptop.ps1 -Executable "$PSHOME\pwsh.exe" -Arguments @('-NoProfile', '-File', "$PWD\Test-OldHeapGrowth.ps1")
```

In a shared job, pass the decoded `RC_DIAGNOSTIC` JSON records from **one
process lifetime** in delivery order (`ConvertFrom-Json -AsHashtable`):

```powershell
$policy = @{
    pressureThreshold = $configuredPressurePercent
    minimumRiseBytes = $stableRunRiseFloor
    minimumBytesPerSecond = $rateFloor
    maximumGapMs = $gapLimit
}
$result = .\Replay-OldHeapGrowth.ps1 -Events $records -Policy $policy
```

No defaults. Freeze parameters on independent stable runs before testing
held-out seeds. The fixture values exercise boundaries only. Retain the input,
policy and all decisions, including empty and no-dump windows.

- Match M3 `gcStart`, `gcEnd`, `heapHistory` and `heapStats` by GC number.
  Use the last of these callbacks as the observation time (steady-clock ms).
  Never align these timestamps directly with app-relative M2 episode times.
  Reject dropped records, duplicate events or invalid clocks. Missing fields
  are unavailable, not zero. An incomplete natural gen2 breaks the streak.
- Exclude young and induced collections (reasons 1, 7 and 10; 9 is natural).
  Pressure compares `memPressure` against the configured threshold. Growth
  uses the last four complete natural gen2 sizes (gen2 + LOH + POH, bytes).
  These sizes are **not** live bytes. Each interval must meet the positive
  rate floor and the total rise must meet the byte floor. A gap above the
  limit starts fresh. Excluded rows have null signals.
- A sustained cold fill can look identical to a leak. Count those false
  signals; reject a trigger that only finds cold fill. A signal is not a
  probe: busy, cooldown, first-delay and interval checks still apply.

## Remaining validation

Verify M3 event association and M2 workload shape independently. First log
shadow decisions at `HeapSnapshotManager::OnGarbageCollectionEnd`; only then
try benchmark-only admission in `StartAsyncSnapshotIfNeeded`. Preserve safety
checks, legacy traversal and stopping limits. Compare complete trees and count
missed or delayed diagnoses explicitly. Induced GCs change later observations.

Follow [the laptop protocol](README.md) and [measurement contract](Measurements.md).
Require local notice, explicit permission, exclusive access, safe memory and
disk headroom, matching binaries, sample, harness and seed manifest. Pair B0
(`d89223ca76cb0e83f0e6f5d7dc04b1a330fd6c36`), matched B0m, prior accepted
control and candidate under immutable `rc-a1-<variant>-<workload>-<scale>-<profile>-<seed>-<run>`
labels. Archive failures, reservation ID and validity reason. Exclude interrupted
blocks and waiting time.

Run equal work over matched horizons for W9–W11, W0 control, L1 steady
pressure versus growth at each limit, and W12 at 100K. Verify actual live
counts and retaining roots. Report episode detections, false probes/hour,
lag in ms and natural gen2 collections, time to first useful path (censor
misses), quality, CPU ms per interval and total, peak and retained memory in
bytes, total suspension and fixed-work wall ms. Less output is not a speedup.
