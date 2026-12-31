# Reference-chain benchmark

This benchmark runs `Samples.Computer01 --scenario 31 --param 7`, records process
wall time and CPU consumption, extracts native reference-chain statistics, and
generates a self-contained HTML dashboard.

It does not build anything. Build the profiler and Computer01 before using it.

## Laptop launch contract (Windows)

The commands below this section still work directly. They are **exploratory**,
never acceptance evidence. All cooperating agents on the laptop must use the
same wrapper for heavy work, across tickets and worktrees. Use a fresh x64
PowerShell 7.5+ process in the local console session. Do not elevate, automate
the dialog, use a remote desktop or nest wrappers. CI and lightweight remote
work do not need the gate.

For local builds, tests, indexing and exploratory runs use shared access:

```powershell
.\Invoke-Laptop.ps1 -Executable "$PSHOME\pwsh.exe" -Arguments @('-NoProfile', '-File', "$PWD\run.ps1", '-Label', 'exploratory-01')
```

Pass a single `.exe` and an argument array, not a shell command string.
Use foreground commands and disable persistent build servers for that command:
shared access lasts until the whole job exits. The exit code is the root
command's. Do not use a wrapper to launch a persistent editor or service.

### One acceptance block

Build all binaries and prepare inputs first. Supply a **trusted local** JSON
plan to `.\Invoke-Laptop.ps1 -PlanPath <path>`. This executes the specified
driver; inspect it and the plan before use. The example is illustrative, not a
calibration or a runnable workload:

```json
{
  "Ticket": "PROF-17192",
  "Workload": "W12",
  "Scale": "100K",
  "Profile": "Server_default_unset_50s",
  "Seed": 37,
  "Driver": "C:\\prepared\\driver.ps1",
  "Binaries": {
    "B0": "C:\\prepared\\control.dll",
    "B0m": "C:\\prepared\\instrumented.dll",
    "P": "C:\\prepared\\previous.dll",
    "C": "C:\\prepared\\candidate.dll"
  },
  "DurationSeconds": 50,
  "WarmupSeconds": 10,
  "OverheadSeconds": 30,
  "DrainSeconds": 300,
  "CoolingSeconds": 180,
  "FreeMiB": 8192,
  "MaxExternalPercent": 5,
  "MaxPagesPerSecond": 10,
  "MinFrequencyPercent": 75
}
```

- Use B0 (clean `d89223ca76cb0e83f0e6f5d7dc04b1a330fd6c36`), P and C,
  plus B0m for the matched instrumented control. Freeze all other inputs.
  Set free memory for the largest variant. Calibrate the CPU, paging and
  frequency thresholds from idle and repeated controls before comparisons.
  Budget startup, teardown, sampling and scheduling slack in overhead.
- The same prepared `.ps1` driver runs once per variant, in seeded random order,
  with `-Variant -Label -BlockId -BinaryPath -Workload -Scale -Profile -Seed
  -DurationSeconds -WarmupSeconds` as named value pairs. It must wait for the
  workload, time only the workload boundary, preserve raw rows under the new
  label, and exit zero only for complete work. The wrapper's launch and finish
  times include setup and polling; **do not score them**. Legacy `run.ps1` is
  not this driver. Use a new seed per paired block, identical within the block.
- For S1 use profile `S1` or `S1_…`, `DurationSeconds: 14400` and add `StartUtc`
  and `EndUtc` (`yyyy-MM-ddTHH:mm:ssZ`). Allow more than three minutes' notice,
  and reserve drain plus cooling, four hours, warm-up and overhead **per
  variant** with slack. Keep the wrapper running. The user approves the window
  in advance and confirms a reminder two minutes before it. No shared work
  pauses before the window. A missed slot requires a new request.

The FIFO head asks the active user before closing admission. Defer is the
default. Dismissal, timeout (30 seconds), failed delivery or a session change
cannot grant permission. Close the status window or click Cancel to stop.
After a 60-second cancellable lead, existing work has a bounded drain. Each
variant needs at least 60 continuous quiet seconds on AC under the same power
plan. The gate never changes settings or stops unrelated work.

### Evidence and recovery

`%ProgramData%\Datadog.ReferenceChain` is the single trusted host directory;
all participating worktrees must have access. A global mutex serializes queue
changes. Live file handles retain queue positions; never clear them by age.
Windows assigns processes atomically to a kill-on-close job. Only the wrapper
that closed admission sends a release notification. Its delivery status is
separate from the block result.

On normal completion or cancellation each drained lease leaves the queue by a
non-overwriting move to a unique `<block-id>-<retirement-id>.released` file.
A surviving child or failed move prevents release. If a watcher blocks
subsequent deletion, the wrapper warns
and leaves that file outside the queue. It cannot block another retirement
under the same S1 block ID or change the command status or block result.

On cancellation or timeout with running processes, the wrapper takes a handle
to every member of the current command tree before terminating the job. It
checks job membership, waits up to ten seconds in total for those handles to
signal and checks that no process joined during shutdown. Zero active processes
alone cannot prove forced termination finished. An incomplete snapshot (even
an earlier descendant that already disappeared), failed wait or changed count
requires manual verification. Normal completion needs no manual step.

#### Manual recovery after a crash or unverified stop

The next queue scan retires abandoned `.waiting` and `.queued` requests that
never launched work. An unowned `.local` or `.active` lease becomes `.blocked`.
This stops **both** shared and exclusive admission indefinitely, including a
drain in progress. Windows can remove the [job name](https://learn.microsoft.com/windows-hardware/drivers/kernel/life-cycle-of-an-object#temporary-and-permanent-objects)
before [termination](https://learn.microsoft.com/windows/win32/api/jobapi2/nf-jobapi2-terminatejobobject)
finishes. A missing name, elapsed time or wrapper exit is not proof of tree exit.

1. Agents must report the hold and wait. **Only a person may release it.**
   In `%ProgramData%\Datadog.ReferenceChain\queue`, identify the exact
   `<sequence>-<block-id>.blocked` filename from the warning or directory.
2. Match the ID to the failed work. Verify the root and every descendant have
   exited using independent process records and exit checks. If you cannot
   account for the tree, leave the gate closed; a full Windows restart also
   establishes exit for work known to predate it. Never delete or rename leases.
3. From a fresh, non-elevated PowerShell session, replace the placeholder with
   that single filename (no path) and explicitly attest to verification:

   ```powershell
   .\Invoke-Laptop.ps1 -ReleaseAbandoned '<sequence>-<block-id>.blocked' -TreeExitVerified
   ```

The command refuses a held file or a known surviving job. It moves only that
hold to `<block-id>.abandoned`. Both markers invalidate the entire block even
if the trace is locked. Keep the evidence. Verify each additional hold separately.
Queued work resumes under the normal rules; recovery never grants permission,
retries a block or extends a scheduled window.

#### Evidence

Keep `<block-id>.jsonl` with every driver artifact, including failures. The
block ID is also the reservation ID. Notice events contain only the decision,
timestamp and correlation ID. The trace separates queue, notice, lead, drain,
cooling and driver intervals. Roughly once per second it reports job CPU,
an upper bound on external CPU, memory, paging, frequency relative to
nominal, performance limit if available, and an activity flag, never input.
Each host CPU read sits between two job CPU reads. `externalPercent` subtracts
only the job CPU from the previous **after** read to the current **before**
read. Uncertain edge work can reject a clean block but cannot mask competition.
`treeCpuMs` uses successive **after** reads to retain that work in the cost.
`cpuGapUpperBoundMs` spans the start of the previous CPU read through the end
of the current one. Both that bound and the interval between completed samples
must stay within two seconds. Cooling requires a clean CPU read starting at
least 60 monotonic seconds after quiet began; writing the trace cannot finish it.
English Windows performance counters and at most 64 active logical processors
across all host groups are required, regardless of wrapper affinity or quotas.
An unknown host count prevents launch. Missing sensors, gaps over two seconds, activity, competing
load, power changes, sleep, cancellation and errors invalidate the **whole**
block. Sampling cannot guarantee detection of sub-second interference.

`launch-requested` is intent only. The wrapper rechecks cancellation, clock
continuity and the available window before starting a process. `launch` follows
process creation. To prove a minimum lifetime, the wrapper starts counting
monotonic awake time **after** root creation returns. At the first check at or
after warm-up plus duration, the root process itself must still be running.
Polling delays and surviving descendants cannot turn an early exit into a pass.
A root exiting before that check is inconclusive even if it finished just past
the cutoff. Allow for the 200 ms polling cadence and scheduling delays in
driver teardown and the overhead budget. `driverLifetimeMs` is the difference
between Windows UTC creation and exit timestamps, for diagnostics only. Only
the driver can establish actual workload duration and completion.

Only a final `released` row with `result: complete`, verified permission and
all driver results can qualify for later analysis. `result` describes the block,
not the candidate. The gate always records `verdict: inconclusive` with
`verdictReason`: either the block is invalid or matched controls, observer
overhead and output parity remain unverified. A separate trial report must
justify keep, reject or inconclusive. Less output cannot prove an exact speedup.

No automatic retry: archive invalid, missing or
partial blocks as **inconclusive**. Requeue a complete block under new labels
and fresh permission within the trial's retry budget. Never splice fragments.
Measure observer impact separately
with matched controls: `observerWallMs` is sensor and trace time, `wrapperCpuMs`
includes orchestration, `treeCpuMs` is the driver's process tree. These costs
are not interchangeable. Compare delivery, deferral and expiry counts before
adding any optional reminder.

Test with `.\Test-Laptop.ps1 -Scratch <private-test-directory>`. It uses an
isolated synthetic queue, fake clock, decisions and sensors. `Test-Recovery.ps1`
checks verified cancellation, incomplete tree coverage and crash recovery with
test-owned Windows processes and a queued waiter. Neither script opens the live
gate or displays a dialog. **M0 decision: keep the gate for controlled validation** based
on synthetic consent, exclusion and recovery checks. Live delivery, host
calibration and performance remain unverified.

## Record an implementation

Use x64 PowerShell 7.5+. These are **exploratory** commands. Use shared
laptop access for heavy work. See [Measurement protocol](Measurements.md)
for profiles, reserved blocks, pinned W0 controls and unavailable evidence.

```powershell
.\run.ps1 -Label baseline
```

Results are written to `artifacts\reference-chain\baseline`:

- `dashboard.html` — summary cards, charts, and all heap dumps
- `results.json` — structured input for comparisons
- `results.csv` — flat data for spreadsheets
- `run-NN` — raw logs and managed process metrics

`results.json` schema version 5 retains the schema 4 dump details:

- observed and traversed roots, including duplicate/interior/weak counters
- object, reference, and tree-node traversal counts
- per-root-category objects, references, duration, and maxima
- `GetObjectSize2` and `GetClassFromObject` call breakdowns
- visited representation and memory details
- object-header checks, inline-value-type lookups, and visited page-index probes
- reference-tree child fan-out distribution

Older schema versions remain valid comparison inputs. `baseline-v3` contains the
observability baseline before the bounded P1 lookup optimizations. Record each
candidate under a new label and compare it with that baseline:

```powershell
.\run.ps1 -Label p1-candidate
.\compare.ps1 baseline-v3 p1-candidate
```

The runner uses:

- Release, x64, .NET 10 by default
- Server GC
- five independent processes, 50 seconds each
- heap snapshots every 10 seconds
- three completed heap dumps per process with the current startup/cooldown behavior
- `DD_INTERNAL_PROFILING_HEAPSNAPSHOT_REFERENCE_TREE_FORMAT=5` for binary output with benchmark diagnostics
- `DD_PROFILING_METRICS_FILEPATH` for process CPU, GC, and memory metrics

A label is immutable: `run.ps1` fails if its output directory already exists.
Use a new label for every implementation.

Only non-trial labels support the legacy removal command:

```powershell
.\run.ps1 -Label baseline --RemoveLabel
```

Useful overrides:

```powershell
.\run.ps1 -Label quick-check -RunCount 1 -DurationSeconds 30
.\run.ps1 -Label baseline -OpenDashboard
```

## Compare implementations

List recorded benchmark labels (oldest first, newest last):

```powershell
.\compare.ps1 -ListLabels
```

```powershell
.\run.ps1 -Label candidate

.\compare.ps1 baseline candidate -OpenDashboard
```

The comparison dashboard and JSON are created once per baseline in the
candidate directory. Use a new `-OutputPath` ending in `.html` to repeat a
comparison. Medians and signed changes are descriptive, not a decision to
keep a candidate. Schema 4 process durations are never fixed-work times.

## M5: offline repeat-control screen

**Inconclusive.** There are no measured noise floors, calibrated host limits
or verified speedups here. Start, Build and Stop remain legacy; keep immediate
traversal. No change to callbacks, limits or defaults.

After release, pass the M1 `P` labels of one predeclared series, including
failed attempts, in block order. Use the original results root and host
traces. The offline scripts do not launch a workload or ask for permission.
Run tests and analysis under shared access:

```powershell
.\Invoke-Laptop.ps1 -Executable "$PSHOME\pwsh.exe" -Arguments @('-NoProfile', '-File', "$PWD\Test-ControlNoise.ps1", '-Scratch', $scratch)
```

In a shared PowerShell job, with `$labels` an array of `rc-m1-P-…` labels:

```powershell
.\Measure-ControlNoise.ps1 -PreviousLabels $labels -Root $resultsRoot -OutputPath $newJsonPath
```

- Only W8, W11 and W12 schema 5 fixed batches with forced full walks.
  All slots must use **one identical diagnostic binary** for this A/A check.
  P and C are the two repeated series. B0 and optional B0m are additional
  gate slots here, **not** evidence for the pinned original or its overhead.
  The original has no M3 diagnostics. Retain its separate W0 recordings as
  described in [Measurements.md](Measurements.md).
- The report maps `rc-m5-` trial labels to raw labels and SHA-256 hashes
  without moving the inputs or overwriting a report. M1 validates all peers
  and the original reservation. Inspect `Excluded` even on success. A bad
  peer excludes its whole block. Repeated reservations, repeated usable seeds
  or mixed cells stop analysis. Keep the raw traces and failures. Verify
  hardware, toolchain, binary provenance, workload shape and idle calibration
  independently; the recorded commit identifies the driver checkout.
- Require one stable observed heap count across all slots, including Default.
  Missing or changing `heapHistory` counts cannot establish a fixed-heap
  comparison. Each cleanup must follow its dump end; exports can precede or
  follow cleanup. Diagnostic and legacy root lookup failures must agree.
- `QualityDeltas` reports C−P by dump ordinal, not GC ID. Without calibrated
  tolerances this screen conservatively excludes any difference in live objects
  or bytes, accepted roots, traversal objects or edges, tree nodes, depth loss
  or lookup failures. `Excluded` retains mismatched pairs and their costs.
  These are cross-process drift checks, not proof of same-snapshot parity.
  If too few pairs match, report inconclusive; do not select runs by speed.
- Use the signed C−P difference per block. Percent is relative to P and
  unavailable for zero P. At five or more independent pairs, `Noise` gives
  the median, MAD about that median, maximum and nearest-rank 95% percentile
  interval of the median (2,000 paired bootstrap resamples, seed 17193).
  `MedianAbsoluteDelta` estimates typical absolute repeat noise in the
  metric's units. Missing pairs suppress that metric. Repeat promising or
  uncertain cells to at least 15 blocks. Never treat this screen as acceptance.
- CPU covers the process; wall and throughput use the fixed batch only.
  Observer wall and wrapper CPU are separate. First dump and per-process
  median of later dumps stay separate. Suspension totals and maxima cover
  diagnostic dump pauses only, not independent runtime measurements. Tracked
  components are simultaneous at the tracked peak, not a complete allocation
  peak. Last-minus-first cleanup samples are signed bytes, not leak rates.
  Keep actual live counts and losses per dump. Output parity remains unknown.

Still unverified: all live workloads and profiles, off/histogram controls,
observer cost, W0/W3 order on Windows and Linux (.NET 6/8/9/10; 11 exploratory),
and same-snapshot validation. The older `TraversalAmplification` divides by
heap objects, **not** unique expanded scannable objects. Do not use it for
the W2/W3 >20× check. That requires counting addresses only inside a valid
full-dump validation walk, retaining no raw addresses after GC, and comparing
independent walks with equal metadata and ordered roots.
