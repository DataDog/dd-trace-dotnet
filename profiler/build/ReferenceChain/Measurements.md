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
   variant. Each driver invokes the **original** runner with its defaults
   (five independent 50-second processes), adds `pinned.json` beside the
   schema 4 output, and checks completion. Preserve both complete gate
   traces, raw logs and input hashes. Check the two A/A series for output,
   noise and host drift before using any later data. Count actual heap
   objects per dump. No fixed-work time is inferred for W0. Legacy rows
   remain descriptive, including after recording.
3. Freeze one sample and driver for all variants in each new series. Use the
   same runtime patch, affinity, power and GC settings. Rerun controls when
   any of these change. Keep B0, matched legacy B0m, prior P and one candidate
   C in the same randomized reservation. Use one seed per block.

## Schema 5

The gate supplies its standard named driver parameters. Use **decimal**
`Scale`, `Workload=W1` through `W15` (param 25–39), and a profile ID
`<profile>_<GC>_<background>_<heaps>_<MiB>_<seconds>_<policy>_<mode>`.
For example `G1_Server_On_2_0_50_Forced_Walk`. Keep within the gate's
48-character limit. `rc-m0-` is the gate correlation prefix; raw results
use `rc-m1-` with the same suffix. Each invocation launches one child.

- `Forced` sets threshold zero and the test interval (default 10 s).
  `Live` clears both overrides and keeps production admission and cadence.
  `Disabled`, `Histogram` and `Walk` select snapshot cost controls. In a
  dedicated `Controls` block point B0, P and C at **one identical binary**;
  these map to disabled, histogram and walk respectively. Compare P−B0 and
  C−P as signed cost estimates, not exclusive timers. Use separate B0m−B0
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
  Keep raw event streams for later correlation. Never combine fragments.

Exploratory flags include `-Param`, `-Scale`, `-Seed`, `-Profile`, `-Shape`,
`-Gc`, `-Background`, `-HeapCount`, `-ManagedLimitMiB`, `-Policy` and `-Mode`.
For new scenarios only, the child receives `REFERENCE_CHAIN_PROFILE`,
`REFERENCE_CHAIN_SEED`, optional `REFERENCE_CHAIN_SCALE` and optional
`REFERENCE_CHAIN_VARIANT` (shape, never B0/P/C). The CLI stays
`--scenario 31 --param N --timeout seconds` including warm-up.

Preserve one-line `RC_WORKLOAD ` JSON from stdout and `RC_DIAGNOSTIC `
JSON from logs, including `gcNumber` and `dumpId` when present. A single
`workEnd` marker must report matching numeric `param`, `scale`, `seed`,
positive `workUnits` and `elapsedMs` for the measured batch alone. The
process horizon and gate times are never scored as fixed-work wall time.
Record the sample's runtime and GC mode (`Interactive`/`Batch` startup
latency is a background GC proxy, not evidence of concurrent induced GCs).
Require observed `heapCount` for G1, `managedLimitBytes` for L1 (0 for
explicitly verified unset). Missing or conflicting evidence is unverified.
Verify these producer contracts on integration before any measurements.

## Reading comparisons

Run `compare.ps1 <control> <candidate>` after release for **each** control.
Archive the gate's `<block-id>.jsonl` and any abandonment marker alongside
the results. The comparison reads the original host trace and checks every
peer; it cannot promote exploratory data. Preserve unsuccessful attempts
under their original labels. Requeue a complete new block with fresh
permission if a peer is interrupted or contaminated.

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
