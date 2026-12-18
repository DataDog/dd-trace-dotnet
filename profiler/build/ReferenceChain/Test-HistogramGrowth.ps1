#requires -Version 7.5
Set-StrictMode -Version Latest
$ErrorActionPreference = 'Stop'
$replay = "$PSScriptRoot/Replay-HistogramGrowth.ps1"

function Assert($Condition, $Message)
{
    if (!$Condition) { throw $Message }
}

function Show-Recall($Result, $Expected)
{
    $countHits = @($Expected | Where-Object { $_ -in $Result.byCount.typeId }).Count
    $byteHits = @($Expected | Where-Object { $_ -in $Result.byBytes.typeId }).Count
    "Synthetic top-five recall: count $countHits/$($Expected.Count), bytes $byteHits/$($Expected.Count); history $($Result.historyBytes) B"
}

function New-Type($Id, $Count, $Size)
{
    @{ typeId = $Id; instanceCount = $Count; totalSize = $Size }
}

function New-Probe($Id, $Types)
{
    $count = $size = 0L
    foreach ($type in $Types)
    {
        $count += $type.instanceCount
        $size += $type.totalSize
    }
    @{ event = 'probe'; timestampMs = 1000 * $Id; probeId = $Id; complete = $true
       cpuMs = 1.5; suspensionMs = 2; objectCount = $count; totalBytes = $size; histogram = $Types }
}

# Reuse and clear the source after each delivery. Constant-count buffers grow twice;
# small nodes grow by count; a pool fills once and then plateaus.
function Send-Probes
{
    $types = @((New-Type 13 64 64MB), (New-Type 14 100 3200), (New-Type 9 1 4096))
    foreach ($i in 1..3)
    {
        $types[0].totalSize = $i * 64MB
        $types[1].instanceCount = $i * 100
        $types[1].totalSize = $i * 3200
        $types[2].totalSize = if ($i -eq 1) { 4096 } else { 8192 }
        New-Probe $i $types
        foreach ($type in $types) { $type.totalSize = 0 }
    }
}

$rows = @(Send-Probes | & $replay -MaxTypes 3)
Assert (($rows.reason -join ',') -eq 'insufficientHistory,insufficientHistory,ranked') 'Three completed probes'
Assert (($rows.historyBytes -join ',') -eq '72,144,216') 'History payload bytes'
Assert ($rows[-1].probeCpuMs -eq 4.5 -and $rows[-1].probeSuspensionMs -eq 6) 'Charge cold starts'
Assert ($rows[-1].byCount.Count -eq 1 -and $rows[-1].byCount[0].typeId -eq 14 -and
        $rows[-1].byCount[0].rise -eq 200) 'Count misses fixed-count growth'
Assert (($rows[-1].byBytes.typeId -join ',') -eq '13,14' -and $rows[-1].byBytes[0].rise -eq 128MB) 'Byte-only growth'
Show-Recall $rows[-1] @(13, 14)

# Seven seeded growers compete for five places. Vary input order and tie at the cutoff.
$trace = foreach ($i in 1..3)
{
    $types = foreach ($id in 7, 5, 6, 3, 4, 2, 1)
    {
        New-Type $id ($i * [math]::Max($id, 3)) ($i * (8 - $id) * 32)
    }
    if ($i -eq 2) { [array]::Reverse($types) }
    New-Probe $i $types
}
$result = ($trace | ConvertTo-Json -Depth 5 | ConvertFrom-Json -AsHashtable | & $replay -MaxTypes 7)[-1]
Assert (($result.byCount.typeId -join ',') -eq '7,6,5,4,1') 'Deterministic count ties'
Assert (($result.byBytes.typeId -join ',') -eq '1,2,3,4,5') 'Independent byte order'
Assert ($result.historyBytes -eq 504) 'Seven types per probe'
Show-Recall $result (1..7)

# Repeated growth, skipped opportunity, release and plateau. One-time retention is not growth.
$trace = foreach ($i in 1..8)
{
    if ($i -eq 2) { @{ event = 'skipped'; timestampMs = 1500 } }
    $count = @(1, 2, 3, 4, 1, 4, 4, 4)[$i - 1]
    New-Probe $i @((New-Type 1 $count ($count * 32)))
}
$rows = @($trace | & $replay -MaxTypes 1)
Assert ($rows[1].reason -eq 'skipped' -and $rows[1].attempts -eq 1 -and $null -eq $rows[1].byCount) 'Keep skips'
Assert ($rows[3].byCount.Count -eq 1 -and $rows[4].byCount.Count -eq 1 -and
        $rows[4].historyBytes -eq 72 -and $rows[-1].attempts -eq 8) 'Rolling bound'
foreach ($row in $rows[5..8])
{
    Assert ($row.byCount.Count -eq 0 -and $row.byBytes.Count -eq 0) 'Reject a release or plateau'
}

$trace = foreach ($i in 1..3)
{
    $types = @((New-Type 1 $i (9007199254740992L + $i)))
    if ($i -ne 2) { $types += New-Type 2 $i ($i * 32) }
    New-Probe $i $types
}
$trace[0].Remove('cpuMs')
$last = ($trace | & $replay -MaxTypes 2)[-1]
Assert ($last.byCount.Count -eq 1 -and $last.byBytes.Count -eq 1 -and $last.byBytes[0].rise -eq 2) 'Missing type; exact integer rise'
Assert ($null -eq $last.probeCpuMs -and $last.probeSuspensionMs -eq 6) 'Do not zero-fill missing costs'

$trace = foreach ($i in 1..6) { New-Probe $i @((New-Type 1 $i ($i * 32))) }
$unload = @{ event = 'unload'; timestampMs = 2500 }
$rows = @(($trace[0..1] + @($unload) + $trace[2..4]) | & $replay -MaxTypes 1)
Assert ($rows[2].historyBytes -eq 0 -and $null -eq $rows[4].byCount -and
        $rows[5].byCount.Count -eq 1) 'Unload then reused type ID'
$rows = @($trace[0, 1, 3, 4, 5] | & $replay -MaxTypes 1)
Assert ($rows[2].reason -eq 'gap' -and $null -eq $rows[3].byCount -and $null -eq $rows[4].probeCpuMs) 'Missing probe'

foreach ($bad in 'failed', 'duplicate', 'truncated', 'overLimit', 'invalid')
{
    $probe = New-Probe 3 @((New-Type 1 3 96))
    switch ($bad)
    {
        failed { $probe.complete = $false }
        duplicate { $probe = New-Probe 3 @((New-Type 1 1 32), (New-Type 1 2 64)) }
        truncated { $probe.totalBytes++ }
        overLimit { $probe = New-Probe 3 @((New-Type 1 3 96), (New-Type 2 1 32), (New-Type 3 1 32)) }
        invalid { $probe.histogram[0].instanceCount = '3' }
    }
    $trace[2] = $probe
    $rows = @($trace | & $replay -MaxTypes 2)
    Assert ($rows[2].reason -eq 'incomplete' -and $rows[2].historyBytes -eq 0 -and
            $null -eq $rows[4].byCount -and $rows[5].byCount.Count -eq 1 -and
            $rows[5].probeCpuMs -eq 9 -and $rows[5].probeSuspensionMs -eq 12) "Break history and charge $bad"
}

foreach ($bad in 'clock', 'sequence', 'dropped')
{
    $probe = New-Probe 2 @((New-Type 1 2 64))
    switch ($bad)
    {
        clock { $probe.timestampMs = 999 }
        sequence { $probe.probeId = 1 }
        dropped { $probe.event = 'dropped' }
    }
    try { @($trace[0], $probe) | & $replay -MaxTypes 1 | Out-Null }
    catch
    {
        if ($_.Exception.Message -notmatch 'Invalid replay clock|Invalid probe sequence|Unknown replay event') { throw }
        continue
    }
    throw "Accepted invalid $bad"
}

'Histogram shadow checks passed.'
