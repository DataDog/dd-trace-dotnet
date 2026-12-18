#requires -Version 7.5
# Offline A1 shadow signals. One process lifetime, M3 records in delivery order.
param(
    [Parameter(Mandatory)] [AllowEmptyCollection()] [object[]] $Events,
    [Parameter(Mandatory)] [System.Collections.IDictionary] $Policy
)

Set-StrictMode -Version Latest
$ErrorActionPreference = 'Stop'

function Test-Count($Value)
{
    return ($Value -is [long] -or $Value -is [int]) -and $Value -ge 0
}

function Test-Time($Value)
{
    return (Test-Count $Value) -or ($Value -is [double] -and [double]::IsFinite($Value) -and $Value -ge 0)
}

if (!(Test-Count $Policy['pressureThreshold']) -or $Policy.pressureThreshold -gt 100 -or
    !(Test-Count $Policy['minimumRiseBytes']) -or $Policy.minimumRiseBytes -eq 0 -or
    !(Test-Time $Policy['minimumBytesPerSecond']) -or $Policy.minimumBytesPerSecond -eq 0 -or
    !(Test-Time $Policy['maximumGapMs']) -or $Policy.maximumGapMs -eq 0)
{
    throw 'Invalid A1 policy. Supply explicit pressure, rise, rate and gap thresholds.'
}

function Get-GrowthReason($Ring, $Next, $Decision)
{
    # Next is the oldest of four samples. Subtract integer sizes before dividing.
    $previous = $Ring[$Next]
    $Decision.riseBytes = $Decision.oldHeapBytes - $previous.oldHeapBytes
    $minimum = [double]::PositiveInfinity
    for ($i = 1; $i -le 3; $i++)
    {
        $current = $Ring[($Next + $i) % 4]
        $seconds = ($current.timestampMs - $previous.timestampMs) / 1000.0
        $rate = ($current.oldHeapBytes - $previous.oldHeapBytes) / $seconds
        $minimum = [math]::Min($minimum, [double]$rate)
        $previous = $current
    }
    $Decision.slowestBytesPerSecond = $minimum
    if ($minimum -le 0) { return 'notRising' }
    if ($minimum -lt $Policy.minimumBytesPerSecond) { return 'belowRate' }
    if ($Decision.riseBytes -lt $Policy.minimumRiseBytes) { return 'belowRise' }
    return 'growth'
}

# A raw gcEnd can precede the heap events. Foreground GCs can nest inside
# background GCs. Never use "most recent GC" or forward-fill a missing size.
$collections = @{}
$order = 0
foreach ($row in $Events)
{
    if ($row -isnot [System.Collections.IDictionary] -or $row['event'] -isnot [string]) { throw 'Invalid M3 event.' }
    $name = $row.event
    if ($name -eq 'dropped') { throw 'M3 dropped records; discard this process.' }
    if ($name -cnotin 'gcStart', 'gcEnd', 'heapStats', 'heapHistory') { continue }
    if (!(Test-Count $row['gcNumber']) -or !(Test-Time $row['timestampMs'])) { throw "Invalid $name identity or clock." }
    $id = [long]$row.gcNumber
    if (!$collections.ContainsKey($id)) { $collections[$id] = @{} }
    $gc = $collections[$id]
    if ($gc.ContainsKey($name)) { throw "Duplicate $name for GC $id." }
    if ($gc.Count -gt 0 -and ($name -eq 'gcStart' -or $row.timestampMs -lt $gc.timestampMs))
    {
        throw "Out-of-order $name for GC $id."
    }
    $gc[$name] = $row
    $gc.gcNumber = $id
    $gc.timestampMs = $row.timestampMs
    $gc.order = $order++
}

$ring = [object[]]::new(4)
$next = $count = 0
$decisions = @(foreach ($gc in ($collections.Values | Sort-Object { $_.order }))
{
    $start = $gc['gcStart']
    $stats = $gc['heapStats']
    $history = $gc['heapHistory']
    $decision = [ordered]@{
        gcNumber = $gc.gcNumber; timestampMs = $gc.timestampMs; reason = 'incomplete'
        oldHeapBytes = $null; riseBytes = $null; slowestBytesPerSecond = $null
        pressure = $null; growth = $null
    }
    if ($null -eq $start -or !(Test-Count $start['generation']) -or $start.generation -gt 2 -or
        !(Test-Count $start['reason']) -or $start.reason -gt 13 -or $start['induced'] -isnot [bool] -or
        $start.induced -ne ($start.reason -in 1, 7, 10))
    {
        $count = 0
    }
    elseif ($start.generation -ne 2) { $decision.reason = 'young' }
    elseif ($start.induced) { $decision.reason = 'induced' }
    elseif (!$gc.ContainsKey('gcEnd') -or $null -eq $stats -or $null -eq $history -or
            !(Test-Count $stats['gen2Bytes']) -or !(Test-Count $stats['lohBytes']) -or
            !(Test-Count $stats['pohBytes']) -or !(Test-Count $history['memPressure']) -or $history.memPressure -gt 100)
    {
        $count = 0
    }
    else
    {
        $bytes = [decimal]$stats.gen2Bytes + $stats.lohBytes + $stats.pohBytes
        if ($bytes -gt [long]::MaxValue) { throw "Old heap size overflow for GC $($gc.gcNumber)." }
        $decision.oldHeapBytes = [long]$bytes
        $decision.pressure = $history.memPressure -ge $Policy.pressureThreshold
        $decision.reason = 'insufficientHistory'
        if ($count -gt 0)
        {
            $gap = $gc.timestampMs - $ring[($next + 3) % 4].timestampMs
            if ($gap -le 0) { throw 'Non-increasing sample clock.' }
            if ($gap -gt $Policy.maximumGapMs)
            {
                $count = 0
                $decision.reason = 'sparse'
            }
        }
        $ring[$next] = $decision
        $next = ($next + 1) % 4
        $count = [math]::Min(4, $count + 1)
        if ($count -eq 4) { $decision.reason = Get-GrowthReason $ring $next $decision }
        $decision.growth = $decision.reason -eq 'growth'
    }
    $decision
})

[ordered]@{ policy = $Policy; decisions = $decisions }
