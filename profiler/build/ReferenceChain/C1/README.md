# C1 · Walk completion and v1 export

Offline policy fixture only. No profiler target includes it. It does not
start sessions, change traversal or bound runtime GC work. Start and Build
stay at legacy settings.

From this directory in a fresh x64 VS developer PowerShell 7.5+ with an
existing private `$scratch` directory, run these shared jobs in order:

```powershell
& ../Invoke-Laptop.ps1 -Executable (Get-Command cl.exe).Source -Arguments @(
    '/nologo', '/std:c++17', '/EHsc', '/W4', '/WX', '/O2', '/DNDEBUG',
    "/Fo$scratch\WalkExportTest.obj", "/Fe$scratch\WalkExportTest.exe", "$PWD\WalkExportTest.cpp")
if ($LASTEXITCODE -eq 0) { & ../Invoke-Laptop.ps1 -Executable "$scratch\WalkExportTest.exe" }
```

The tests inject outcomes, not real access violations. Binary and JSON
payloads are opaque byte fixtures. With MSVC 14.51 x64 Release, `sizeof`
reports 168 bytes for a decision and 224 bytes for the gate **including**
its pending decision. These are fixed sizes, not allocation, serialization
or runtime overhead measurements.

## Integration contract (pending)

- One `WalkExport<ReferenceChainTraverser>` per labeled process, under the
  histogram lock. At `OnEndGCDump`, call `Capture` before traverser reset.
  Without a traverser, call `CaptureSkipped` with `FaultGuardUnavailable`
  or `TraversalDisabled`. Both advance the dump ID and replace any pending
  decision. Save the decision with the dump diagnostics even when there is
  no tree. A skipped walk has failed completion and no traversal observations.
  Supply M3's monotonic dump ID, depth, root lookup and bitmap losses plus
  independently observed partial reads, budget cuts and root eligibility.
  Set each unavailable counter to `std::nullopt`. `WalkLosses{}` means all
  unknown; set observed zeros explicitly. Missing evidence fails completion
  without erasing known cuts. An excluded weak handle is not a budget cut.
  Only the existing manager policy updates consecutive fault-disable counts.
- Always export the histogram independently. At `GetAndClearReferenceTreeContent`
  move the serialized files into `Take` with M3's tree and histogram IDs.
  `paired` requires M3's valid same-process, same-GC export pair with matching
  positive sequence, not just equal dump IDs. A split or repeated read consumes
  the pending decision. If it belongs to another tree, `Take` returns only
  its ID in `mismatchedDecisionDumpId`, never the unrelated decision.
  Only `v1` can leave through the normal channel.
  Archive `validationOnly` privately with the label, both IDs, decision and
  pair status. Count suppressed nonempty tree batches, not formats. A skipped
  walk or missing tree cannot establish parity. No artifact writer is wired yet.

**Inconclusive.** No live evidence. Before timing, follow the [laptop
contract](../README.md) and [measurement protocol](../Measurements.md).
Require notice, explicit permission, exclusive reservation, disk and safe
memory headroom, verified sample, harness, seed and workload shape. Pair B0
(`d89223ca76cb0e83f0e6f5d7dc04b1a330fd6c36`), B0m, last accepted Stop step
and candidate. Keep immutable `rc-c1-<variant>-<workload>-<scale>-<profile>-<seed>-<run>`
labels, reservation ID, validity reason and failures. Exclude interrupted
blocks and waiting time. W0/W5/W7, W12 at 100K and W15 still need live counts,
rare and persistent path quality, matched output, suppression counts and
metadata overhead (CPU ms, memory bytes, suspension ms and wall ms).
