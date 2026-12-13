#requires -Version 7.5
# Synthetic contract checks only. Never use these rows as measurement data.
Set-StrictMode -Version Latest
$ErrorActionPreference = 'Stop'
$validator = Join-Path $PSScriptRoot 'Test-ReferenceWorkloadEvidence.ps1'

function New-Row($Param, $Variant)
{
    return @{
        kind = 'synthetic'; complete = $true; interrupted = $false
        param = $Param; variant = $Variant; scale = 4
        expected = @{
            minLiveObjects = 4; maxLiveObjects = 6; edges = 4
            minLiveBytes = 900; maxLiveBytes = 1100; paths = @('Root -> array')
        }
        observed = @{
            liveObjects = 5; liveBytes = 1000; edges = 4; paths = @('Root -> array')
            remainingWorkers = 0; remainingHandles = 0
        }
    }
}

function Assert-Rejected($Row, $Message)
{
    try { $null = & $validator -Evidence $Row }
    catch {
        if ($_.Exception.Message -notlike "*$Message*") { throw }
        return
    }
    throw "Expected rejection: $Message"
}

$rare = New-Row 30 'early'
$rare.expected.entries = 4
$rare.expected.rareOrdinal = 0
$rare.observed.rareIndex = 3
$rare.observed.rareOrdinal = 0
$rare.observed.rareHits = 1
$null = & $validator -Evidence $rare
$rare.observed.rareIndex = 0
Assert-Rejected $rare 'Rare discovery'
$rare.observed.rareIndex = 3
$rare.observed.rareHits = 0
Assert-Rejected $rare 'Rare discovery'
$rare.observed.rareHits = 1
$rare.variant = 'late'
Assert-Rejected $rare 'outside requested band'

foreach ($case in @(
    @('liveObjects', 7, 'Live count'),
    @('liveBytes', 400, 'Live bytes'),
    @('edges', 3, 'Edge count'),
    @('paths', @('Other -> array'), 'Retainer paths'),
    @('remainingHandles', 1, 'Incomplete teardown'),
    @('remainingWorkers', 1, 'Incomplete teardown')
))
{
    $row = New-Row 36 'cache'
    $row.observed[$case[0]] = $case[1]
    Assert-Rejected $row $case[2]
}

$nodes = New-Row 38 'match'
$nodes.comparison = New-Row 37 'buffers-1024'
$nodes.observed.liveBytes = 1050
$null = & $validator -Evidence $nodes
$nodes.observed.liveBytes = 1051
Assert-Rejected $nodes 'more than 5%'
$nodes.observed.liveBytes = 1000
$nodes.comparison.interrupted = $true
Assert-Rejected $nodes 'interrupted observation'

$layout = New-Row 39 'fragmented'
$layout.comparison = New-Row 39 'packed'
$layout.observed.pinnedObjects = $layout.comparison.observed.pinnedObjects = 1
$keys = 'fragmentedBytes', 'occupiedBitmapPages', 'addressSpanBytes'
foreach ($key in $keys)
{
    $layout.comparison.observed[$key] = 10
    $layout.observed[$key] = 20
}
$null = & $validator -Evidence $layout
foreach ($key in $keys)
{
    $layout.observed[$key] = 10
    Assert-Rejected $layout "No contrast in $key"
    $layout.observed[$key] = 20
}
$layout.observed.pinnedObjects = 2
Assert-Rejected $layout 'Unmatched survivors or pins'
$layout.comparison.observed.pinnedObjects = 2
Assert-Rejected $layout 'Unmatched survivors or pins'

$app = New-Row 7 'control'
$app.mode = 'appOnly'
$app.observed = @{ activeWallMs = 2.5; waitingMs = 5; userCpuMs = 1; kernelCpuMs = 0; peakPrivateBytes = 1024 }
$record = & $validator -Evidence $app
if ($record.observed.activeWallMs -ne 2.5 -or $record.observed.waitingMs -ne 5) { throw 'Waiting counted as work' }
$app.interrupted = $true
Assert-Rejected $app 'interrupted'
$app.interrupted = $false
$app.kind = 'acceptance'
$app.valid = $false
Assert-Rejected $app 'Unverified reservation'
Write-Host 'Synthetic workload evidence checks passed.'
