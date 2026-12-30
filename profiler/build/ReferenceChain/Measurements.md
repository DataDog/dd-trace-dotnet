# Reference-chain measurement protocol

**Status: inconclusive.** No laptop measurements or quality comparisons.
`Test-Measurements.ps1 -Scratch <private-directory>` exercises the driver and
comparison with synthetic inputs. Run it via shared access. Test output is
not a control. Do not use a direct launch, CI job or shared run as evidence.

## Before the first comparison

1. Prepare a separate clean worktree at
   [d89223ca76](https://github.com/DataDog/dd-trace-dotnet/commit/d89223ca76cb0e83f0e6f5d7dc04b1a330fd6c36).
   Build `BuildProfilerHome BuildNativeLoader BuildProfilerSamples` once under
   shared access. Retain the entire Release-x64 output, including the sample
   directory with dependencies, apphost, runtime config and managed assembly.
   Retain the original `run.ps1` (Git blob `1ae655959a9a331613fceba3f07801a3085fd714`)
   and `compare.ps1` (`f2037129431e52a7fb8a3d0386cf6e3609c20a1d`). Do not build
   another revision there. Verify source cleanliness and all input hashes
   before reuse. Never use an edited checkout as B0.
2. After the laptop gate lands, calibrate thresholds, preflight memory for
   the largest cell and obtain interactive permission for each complete
   block. Use the M1 `run.ps1` as the prepared driver. The two pending
   original W0 recordings are:
   - A: `PinnedA_Server_On_0_0_250_Forced_Walk`, seed 37 — **unverified**.
   - B: `PinnedB_Server_On_0_0_250_Forced_Walk`, seed 83 — **unverified**.

   Both use `Workload=W0`, `Scale=1`, `DurationSeconds=250`,
   `WarmupSeconds=1` (wrapper budget only), B0/P/C all pointing to the same
   frozen native DLL. Budget overhead for five startups and teardowns per
   variant. Each driver invokes the **original** runner in a separate pwsh
   with inherited GC, profiling and workload overrides removed. It rejects
   runtime configuration heap overrides, keeps the original defaults
   (five independent 50-second processes), adds `pinned.json` beside the
   schema 4 output, and checks completion and Server/Interactive GC in every
   stdout log. Effective heap count and managed limit are unavailable in
   this legacy sample. Never infer those observations from unset inputs.
   Preserve complete gate traces, raw logs and input hashes.
   Check the two A/A series for output,
   noise and host drift before using any later data. Count actual heap
   objects per dump. No fixed-work time is inferred for W0. Legacy rows
   remain descriptive, including after recording.
3. Freeze one sample and driver for all variants in each new series. Use the
   same runtime patch, affinity, power and GC settings. Rerun controls when
   any of these change. Keep B0, matched legacy B0m, prior P and one candidate
   C in the same randomized reservation. Use one seed per block.

## Producer check (before requesting a reservation)

The original Computer01 silently runs a different graph for unknown params.
For each W8–W12 workload, shape, profile and profiler binary, run the following
under **shared** access using the same output root as the driver:

```powershell
.\run.ps1 -Prepare -Label preflight -Param 36 -Scale 100000 -Profile G1 -ProfilerPath <native-dll>
```

`-Prepare` checks the native diagnostic signatures and launches only an
**unprofiled** one-second, 128-item sample probe (seed 37). For S1 use
`-DurationSeconds 900` for profile validation; the probe still uses one
second. This checks marker support, not capacity or performance. The
driver requires the matching `producer-<digest>.json` receipt, bound to
the apphost, assembly, runtime config, profiler, validation scripts, param,
shape and profile. Do not reserve unsupported cells. In particular, the
original B0 has no M3 diagnostics: retain its pinned W0 results separately;
never relabel B0m as B0 or fabricate a comparable diagnostic row.

`Test-Producer.ps1 -ApplicationPath <Computer01.exe>` exercises the managed
contracts for params 32–36 without a profiler. Run it under shared access.
The synthetic schema 4 fixtures model two five-process series, each with
three dumps per process. They are explicitly synthetic, never W0 evidence.

## Schema 5

The gate supplies its standard named driver parameters. Use **decimal**
`Scale`, `Workload=W8` through `W12` (param 32–36), and a profile ID
`<profile>_<GC>_<background>_<heaps>_<MiB>_<seconds>_<policy>_<mode>`.
For example `G1_Server_On_2_0_50_Forced_Walk`. Keep within the gate's
48-character limit. `rc-m0-` is the gate correlation prefix; raw results
use `rc-m1-` with the same suffix. Each invocation launches one child.

Append an optional `_shape` after the mode. M2 shapes contain alphanumeric
components separated by hyphens, never literal underscores. Encode **only**
those hyphens as underscores, preserving case: `same_1`, `ordered_64`,
`closed_32_2`. Empty components are invalid. For space, `D` means `Default`
and `S`/`W` mean `Server`/`Workstation` in their respective fields. Thus
`D_S_On_0_0_50_Forced_Walk_closed_32_2` passes `Default` and `closed-32-2`
to the sample. Use ordinary hyphens in exploratory `-Shape` arguments.

- `Forced` sets threshold zero and the test interval (default 10 s).
  `Live` clears both overrides and disables development configuration
  (production interval: five minutes).
  `Disabled`, `Histogram` and `Walk` select snapshot cost controls. In a
  dedicated `Controls` block point B0, P and C at **one identical binary**;
  these map to disabled, histogram and walk respectively. Compare P−B0 and
  C−P as signed cost estimates, not exclusive timers. Forced P and C must
  have the same count of at least three dumps. Histogram-only traversal
  counters remain unavailable even when the native log emits zeros.
  Use separate B0m−B0
  comparisons for instrumentation overhead.
- `Default` uses concurrent Server GC. For `G1` use W12 at 100000 or W8
  at 1000000. Use `Server` or `Workstation`, `On` or `Off`, zero for
  default heaps, or 2/4 for Server. For `L1` use W12 at 100000 or scaled
  W9/W10. Set 0 (unset), 256, 512, 1024 or 2048 MiB. The runtime receives
  **hexadecimal bytes**. Managed limits are independent of native, work
  and time budgets, which are unavailable, not zero. Avoid unsafe cells;
  preflight pressure-matched series separately.
- `S1` uses W9/10, one 14400-second process plus warm-up, with the gate's
  scheduled approval and reminder. The 900-second exploratory smoke is
  driver-only. Hourly checkpoints flush cumulative CPU, private and working
  set bytes from process start; they are not post-cleanup heap observations.
  If the child exits during the last poll after reaching hour four, the
  final checkpoint records exit CPU and leaves both memory samples null.
  Keep raw event streams for later correlation. Never combine fragments.

Exploratory flags include `-Param`, `-Scale`, `-Seed`, `-Profile`, `-Shape`,
`-Gc`, `-Background`, `-HeapCount`, `-ManagedLimitMiB`, `-Policy` and `-Mode`.
For new scenarios only, the child receives `REFERENCE_CHAIN_PROFILE`,
`REFERENCE_CHAIN_SEED`, `REFERENCE_CHAIN_SCALE` and `REFERENCE_CHAIN_VARIANT`
(shape, never B0/P/C). Omitted shapes use M2's per-scenario default; omitted
scale defaults to 128 (1 for W13) where allowed. The CLI stays
`--scenario 31 --param N --timeout seconds`.

Preserve one-line `RC_WORKLOAD ` JSON from stdout and `RC_DIAGNOSTIC `
JSON from logs, including `gcNumber` and `dumpId` when present. Check numeric
`param`, `scale`, `seed` and case-sensitive `profile`, `variant` against the
launch. The process horizon and gate times are never fixed-work wall time.

- **Fixed batches** require `ready`, one `workEnd`, `stop` and a clean
  `released`. Pair equal work only: W8/W12 run 1024 requests and W11 loads
  8 modules. Use the positive, unrounded `workEnd.elapsedMs` for that batch.
  W1–W7 and W13–W15 have no batch. Run them with `-Param` 25–31 or 37–39
  for descriptive exploration only, without `-Prepare` or a reservation.
  They have no producer receipt and report `fixed-work-unverified`.
  W0's pinned recordings remain descriptive.
- **W9/W10** (33/34) run continuously. Reserve one extra second per variant
  in the overhead for setup; the child timeout includes this allowance,
  warm-up and duration. From `ready` to the last episode boundary require at
  least warm-up plus duration, then `stop` and `released` with zero workers
  and handles. Setup, delayed shutdown and cleanup cannot fill a short window.
  Require M2's phase and cycle order, monotonic elapsed times, cumulative
  work (16 requests per 250 ms tick), scheduled boundaries and at least one
  `episodeEnd` (16 ticks, or 1200 for S1). Only the last episode may be
  `episodeInterrupted`. Even on its final tick this is not a completed phase.
  Report `CompletedEpisodes`, `InterruptedEpisodes`, `WindowElapsedMs` and
  observed cumulative `WorkUnits` including the partial tail. Pair identical
  configured horizons and settings, not equal request counts. Fixed-work wall,
  throughput and CPU per fixed unit are unavailable. S1 acceptance additionally
  requires all four checkpoints; fragments are never pooled.

Record the sample's runtime and GC mode (`Interactive`/`Batch` startup
latency is a background GC proxy, not evidence of concurrent induced GCs).
Require one consistent `heapHistory.heapCount` across all G1 observations
and peers (including default heap counts), `managedLimitBytes` for L1 (0 for
explicitly verified unset). Missing or conflicting evidence is unverified.
Verify these producer contracts on integration before any measurements.

Native metadata must confirm the child snapshot options. A verified zero
requires at least one `gcEnd`, exactly one decision per observed GC end
and no session attempts. Require `pressure` for Live and `disabled` for
disabled controls. Each completed dump needs successful cleanup and a
histogram export for the same dump and GC. Require `histogramOnly` for
Histogram. For Walk, the `pending` histogram must be followed by a `paired`
tree with the same positive `exportSequence` and matching `histogramDumpId`.
Exports may precede cleanup.
Missing or dropped diagnostics, session failures, incomplete attempts or
cleanup, invalid exports and conflicting metadata make the count unavailable.
Preserve all raw evidence.

## Reading comparisons

Run `compare.ps1 <control> <candidate>` after release for **each** control.
Archive the gate's `<block-id>.jsonl` and any abandonment marker alongside
the results. The comparison reads the original host trace and checks every
peer; it cannot promote exploratory data. Preserve unsuccessful attempts
under their original labels. Requeue a complete new block with fresh
permission if a peer is interrupted or contaminated.
The child must start no earlier than its own `launch-requested` and exit by
the last running sample. The wrapper records `launch` after starting the
driver, possibly after the child has started. Require ordered UTC phases and
variant-specific cooling and running samples, nominally one per second with
no gap over two seconds.

The JSON separates validity, phase timestamps, background telemetry,
observer wall time, wrapper CPU, validation overhead (currently unavailable)
and signed per-process differences. Zero denominators have no percentage.
Use the raw nulls for unavailable counters. Process CPU includes startup,
warm-up and teardown; CPU per work unit amortizes the entire process.
Do not infer native allocation from private bytes or induced pauses from
total managed GC pause time. Exactness, policy usefulness, per-GC suspension,
post-cleanup native growth and observer overhead remain unverified.
One pair is never a decision: retain at least five independent blocks,
repeat controls and require paired uncertainty, output parity and the other
cost families before reporting any improvement.
