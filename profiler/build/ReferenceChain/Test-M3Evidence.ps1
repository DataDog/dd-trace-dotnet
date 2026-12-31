# Synthetic arithmetic fixtures only. These numbers are not benchmark results.
$ErrorActionPreference = 'Stop'
. "$PSScriptRoot\M3Evidence.ps1"

function Assert-Rejected([scriptblock]$Check, [string]$Expected)
{
    try { $null = & $Check }
    catch {
        if ($_.Exception.Message -notlike $Expected) { throw }
        return
    }
    throw "Accepted invalid input: $Expected"
}

$dump = @{
    event = 'dumpEnd'; processId = 11; gcNumber = 42; exportInvalid = $false
    nodeHandlerMs = 2; edgeHandlerMs = 1; rootHandlerExclusiveMs = 4; walkMs = 6
    residualMs = 7; suspensionMs = 20
}
$runtime = @(
    @{ processId = 12; gcNumber = 42; suspendBeginMs = 0; restartEndMs = 5 }
    @{ processId = 11; gcNumber = 41; suspendBeginMs = 0; restartEndMs = 6 }
    @{ processId = 11; gcNumber = 42; suspendBeginMs = 100; restartEndMs = 119 }
)
if ((Compare-M3Pause $dump $runtime).differenceMs -ne 1) { throw 'Wrong runtime pair or delta.' }
Assert-Rejected { Compare-M3Pause $dump $runtime[0..1] } 'Missing or ambiguous*'
Assert-Rejected { Compare-M3Pause $dump ($runtime + $runtime) } 'Missing or ambiguous*'
$runtime[2].restartEndMs = $null
Assert-Rejected { Compare-M3Pause $dump $runtime } 'Invalid runtime boundaries*'
$runtime[2].restartEndMs = 119
$dump.walkMs = 12
Assert-Rejected { Compare-M3Pause $dump $runtime } 'Unreconciled*'
$dump.walkMs = $null
Assert-Rejected { Compare-M3Pause $dump $runtime } 'Unavailable*'

foreach ($phase in 'cold', 'warm')
{
    $cell = "W0-50000-synthetic_$phase"
    $costs = [ordered]@{ off = 10; histogram = 15; walk = 22; diagnostic = 25; observer = 21; validation = 32; clock = 22.5 }
    $block = @{
        reservationId = "fixture-only-$phase"; validityReason = 'complete'; interrupted = $false; run = 1
        rows = @(foreach ($variant in $costs.Keys)
        {
            @{
                label = "rc-m3-$variant-$cell-37-1"; variant = $variant; cell = $cell; seed = 37
                reservationId = "fixture-only-$phase"; complete = $true; workUnits = 10
                revision = 'synthetic'; settingsHash = 'synthetic-settings'
                binaryHash = if ($variant -eq 'diagnostic') { 'fixture-B0m' } else { 'fixture-B0' }
                workloadHash = 'synthetic-work'; outputHash = if ($variant -in 'off','histogram') { $variant } else { 'synthetic-tree' }
                workMs = $costs[$variant]; waitMs = 1234 + $costs[$variant]
            }
        })
    }
    $result = Compare-M3Controls $block
    $delta = $result.deltasMs
    if ($result.verdict -ne 'inconclusive' -or $result.labels.Count -ne 7 -or $delta.histogram -ne 5 -or $delta.walk -ne 7 -or
        $delta.diagnostic -ne 3 -or $delta.observer -ne -1 -or $delta.validation -ne 10 -or $delta.clock -ne 0.5)
    {
        throw 'Wrong control deltas.'
    }
    $block.interrupted = $true
    if ($null -ne (Compare-M3Controls $block).deltasMs) { throw 'Scored interrupted block.' }
    $block.interrupted = $false
    $block.rows[1].label = $block.rows[0].label
    Assert-Rejected { Compare-M3Controls $block } 'Incomplete*'
    $block.rows[1].label = "rc-m3-histogram-$cell-37-1"
    $block.rows[3].outputHash = 'smaller-tree'
    Assert-Rejected { Compare-M3Controls $block } 'Output parity*'
    $block.rows[1].workUnits--
    Assert-Rejected { Compare-M3Controls $block } 'Incomplete*'
    $block.rows[1].workUnits++
    $block.rows[1].reservationId = 'another-block'
    Assert-Rejected { Compare-M3Controls $block } 'Incomplete*'
}
'PASS: synthetic M3 pause and paired-control fixtures (not acceptance evidence)'
