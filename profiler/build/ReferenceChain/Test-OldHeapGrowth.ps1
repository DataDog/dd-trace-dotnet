#requires -Version 7.5
Set-StrictMode -Version Latest
$ErrorActionPreference = 'Stop'

# Synthetic boundaries only, not a calibration.
$policy = @{ pressureThreshold = 50; minimumRiseBytes = 30; minimumBytesPerSecond = 5; maximumGapMs = 3000 }
$replay = "$PSScriptRoot/Replay-OldHeapGrowth.ps1"

function Assert($Condition, $Message)
{
    if (!$Condition) { throw $Message }
}

function Assert-Throws([scriptblock] $Action, $Pattern)
{
    try { & $Action }
    catch
    {
        if ($_.Exception.Message -notmatch $Pattern) { throw }
        return
    }
    throw "Expected $Pattern"
}

function New-GC($Id, $Time, $Bytes, $Pressure = 20, $Reason = 0, $Generation = 2)
{
    @{ event = 'gcStart'; gcNumber = $Id; timestampMs = $Time - 3; generation = $Generation
       reason = $Reason; induced = $Reason -in 1, 7, 10 }
    @{ event = 'gcEnd'; gcNumber = $Id; timestampMs = $Time - 2 }
    @{ event = 'heapHistory'; gcNumber = $Id; timestampMs = $Time - 1; memPressure = $Pressure }
    @{ event = 'heapStats'; gcNumber = $Id; timestampMs = $Time; gen2Bytes = $Bytes; lohBytes = 0; pohBytes = 0 }
}

function New-Series($Sizes, $Pressure = 20)
{
    $clock = 0
    for ($i = 0; $i -lt $Sizes.Length; $i++)
    {
        $clock += 1000
        New-GC $i $clock $Sizes[$i] $Pressure
    }
}

# W10-like staircase: irregular cadence, size growth moves through all three heaps.
$trace = New-Series @(0, 10, 20, 30)
$trace[11].gen2Bytes = 10
$trace[11].lohBytes = 10
$trace[15].gen2Bytes = 10
$trace[15].lohBytes = 10
$trace[15].pohBytes = 10
$trace[15].timestampMs = 5000.0
$json = $trace | ConvertTo-Json | ConvertFrom-Json -AsHashtable
$rows = (& $replay $json $policy).decisions
Assert ($rows.Count -eq 4 -and $rows[0].oldHeapBytes -eq 0) 'Measured zero is valid'
Assert (($rows.reason -join ',') -eq 'insufficientHistory,insufficientHistory,insufficientHistory,growth') 'Three intervals'
Assert (!$rows[3].pressure -and $rows[3].growth -and $rows[3].riseBytes -eq 30 -and
        $rows[3].slowestBytesPerSecond -eq 5 -and $rows[3].timestampMs -eq 5000) 'Below pressure, inclusive rate and rise'
$trace[15].timestampMs = 5000.5
Assert ((& $replay $trace $policy).decisions[-1].reason -eq 'belowRate') 'Slow interval cannot hide behind the average'
Assert ((& $replay (New-Series @(0, 10, 20, 29)) $policy).decisions[-1].reason -eq 'belowRise') 'Total rise'

$boundary = $policy.Clone()
$boundary.minimumRiseBytes = 21
$boundary.minimumBytesPerSecond = 100
$trace = foreach ($i in 0..3) { New-GC $i (1000 + 70 * $i) (7 * $i) }
$last = (& $replay $trace $boundary).decisions[-1]
Assert ($last.growth -and $last.slowestBytesPerSecond -eq 100) 'Seven bytes in 70 ms meets 100 B/s'
$trace[15].timestampMs += 0.001
Assert ((& $replay $trace $boundary).decisions[-1].reason -eq 'belowRate') 'Just below 100 B/s'

# W9-like cold fill, plateau under pressure, release, recovery and repeated ring wrap.
$rows = (& $replay (New-Series @(0, 100, 200, 200, 200, 200, 100, 110, 120, 130, 140) 50) $policy).decisions
Assert (($rows.pressure -notcontains $false) -and ($rows[0..8].growth -notcontains $true)) 'Pressure is not growth'
Assert ($rows[9].growth -and $rows[10].growth -and $rows[9].riseBytes -eq 30) 'Recovery after release'
Assert ((& $replay (New-Series @(0, 30, 20, 60)) $policy).decisions[-1].reason -eq 'notRising') 'Sawtooth'
Assert ((& $replay @() $policy).decisions.Count -eq 0) 'Keep an empty window'

$trace = New-Series @(10, 20, 30)
$trace += New-GC 3 4000 0 70 1
$trace += New-GC 4 4100 0 70 7
$trace += New-GC 5 4200 0 70 10
$trace += New-GC 6 4300 0 70 0 1
$trace += New-GC 7 5000 40 20 9
$rows = (& $replay $trace $policy).decisions
Assert (($rows[3..6].reason -join ',') -eq 'induced,induced,induced,young') 'Exclude non-natural and young GCs'
Assert ($rows[7].growth -and $null -eq $rows[3].pressure) 'Reason 9 is natural; exclusions do not enter the ring'

$trace = New-Series @(0, 10, 20)
$trace += New-GC 3 6001 30
$trace += New-GC 4 7001 40
$trace += New-GC 5 8001 50
$trace += New-GC 6 9001 60
$rows = (& $replay $trace $policy).decisions
Assert ($rows[3].reason -eq 'sparse' -and !$rows[5].growth -and $rows[6].growth) 'Do not bridge sparse observations'

# An incomplete sample breaks the streak, not the monotonic clock.
$trace = (New-GC 0 5000 0) + (New-GC 1 6000 10)
$trace[7].Remove('pohBytes')
foreach ($i in 1..4) { $trace += New-GC ($i + 1) ($i * 1000) ($i * 10) }
Assert-Throws { & $replay $trace $policy } 'Non-increasing'
$trace = (New-GC 0 1000 0) + (New-GC 1 2000 10)
$trace[7].Remove('pohBytes')
Assert-Throws { & $replay ($trace + (New-GC 2 500 20)) $policy } 'Non-increasing'
Assert-Throws { & $replay ($trace + (New-GC 2 1000 20)) $policy } 'Non-increasing'

# Nested foreground collection: a late history event completes the outer sample.
$outer = New-GC 1 1000 100
$outer[2].timestampMs = 2000
$trace = $outer[0, 1, 3] + (New-GC 2 1500 900 90 0 0) + @($outer[2])
$rows = (& $replay $trace $policy).decisions
Assert ($rows[0].gcNumber -eq 2 -and $rows[1].oldHeapBytes -eq 100 -and !$rows[1].pressure) 'Join by GC, not adjacency'

foreach ($index in 4..7)
{
    $trace = New-Series @(0, 10, 20, 30, 40)
    $trace[$index].gcNumber = 99
    $rows = (& $replay $trace $policy).decisions
    Assert (($rows.growth -notcontains $true) -and ($rows.reason -contains 'incomplete')) 'Mismatched or missing event'
}
foreach ($key in 'gen2Bytes', 'lohBytes', 'pohBytes')
{
    $trace = New-Series @(0, 10, 20, 30)
    $trace[15].Remove($key)
    $last = (& $replay $trace $policy).decisions[-1]
    Assert ($last.reason -eq 'incomplete' -and $null -eq $last.oldHeapBytes -and $null -eq $last.pressure) "Missing $key"
}
foreach ($bad in -1, 0.1, '0', $false, $null)
{
    $trace = New-Series @(0, 10, 20, 30)
    $trace[15].lohBytes = $bad
    Assert ((& $replay $trace $policy).decisions[-1].reason -eq 'incomplete') 'Invalid size'
}
$trace = New-Series @(0, 10, 20, 30)
$trace[12].reason = 1
Assert ((& $replay $trace $policy).decisions[-1].reason -eq 'incomplete') 'Contradictory induced flag'
$trace[12].reason = 0
$trace[14].Remove('memPressure')
Assert ((& $replay $trace $policy).decisions[-1].reason -eq 'incomplete') 'Missing pressure'
$trace = New-Series @(0, 10, 20, 30)
Assert-Throws { & $replay ($trace + @(@{ event = 'dropped' })) $policy } 'dropped'
Assert-Throws { & $replay ($trace + @($trace[15])) $policy } 'Duplicate'
Assert-Throws { & $replay ($trace + (New-GC 4 4000 40)) $policy } 'Non-increasing'
$trace[15].lohBytes = [long]::MaxValue
Assert-Throws { & $replay $trace $policy } 'overflow'
$trace[15].timestampMs = [double]::NaN
Assert-Throws { & $replay $trace $policy } 'clock'
foreach ($key in $policy.Keys)
{
    $badPolicy = $policy.Clone()
    $badPolicy.Remove($key)
    Assert-Throws { & $replay @() $badPolicy } 'Invalid A1 policy'
}
'Old-heap growth shadow replay checks passed.'
