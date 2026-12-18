#requires -Version 7.5
# A2 offline only. Stream one process in delivery order; never rank in a GC callback.
param(
    [Parameter(Mandatory, ValueFromPipeline)] [System.Collections.IDictionary] $Record,
    [Parameter(Mandatory)] [ValidateRange(1, 2147483647)] [int] $MaxTypes
)

begin
{
    Set-StrictMode -Version Latest
    $ErrorActionPreference = 'Stop'
    $history = [System.Collections.Generic.Queue[object]]::new(3)
    $lastTime = $null
    $lastProbe = $attempts = $historyBytes = 0L
    $cpu = $suspension = 0.0

    function Test-Count($Value)
    {
        return ($Value -is [long] -or $Value -is [int]) -and $Value -ge 0
    }

    function Test-Time($Value)
    {
        return (Test-Count $Value) -or ($Value -is [double] -and [double]::IsFinite($Value) -and $Value -ge 0)
    }

    function Add-Cost($Total, $Cost)
    {
        if ($null -eq $Total -or !(Test-Time $Cost)) { return $null }
        $sum = $Total + $Cost
        if ([double]::IsFinite($sum)) { return $sum }
    }

    function Copy-Histogram($Probe)
    {
        if ($Probe['complete'] -isnot [bool] -or !$Probe.complete -or
            !(Test-Count $Probe['objectCount']) -or !(Test-Count $Probe['totalBytes']) -or
            $Probe['histogram'] -isnot [array] -or $Probe.histogram.Length -gt $MaxTypes) { return }

        # Own the numeric payload before the producer clears its export buffer.
        $ids = [long[]]::new($Probe.histogram.Length)
        $values = [System.ValueTuple[long,long][]]::new($ids.Length)
        $objects = $bytes = 0d
        $i = 0
        foreach ($entry in $Probe.histogram)
        {
            if ($entry -isnot [System.Collections.IDictionary] -or
                !(Test-Count $entry['typeId']) -or $entry.typeId -eq 0 -or
                !(Test-Count $entry['instanceCount']) -or $entry.instanceCount -eq 0 -or
                !(Test-Count $entry['totalSize']) -or $entry.totalSize -lt $entry.instanceCount) { return }
            $ids[$i] = $entry.typeId
            $values[$i++] = [System.ValueTuple[long,long]]::new($entry.instanceCount, $entry.totalSize)
            $objects += $entry.instanceCount
            $bytes += $entry.totalSize
        }
        if ($objects -ne $Probe.objectCount -or $bytes -ne $Probe.totalBytes) { return }
        [array]::Sort($ids, $values)
        for ($i = 1; $i -lt $ids.Length; $i++)
        {
            if ($ids[$i - 1] -eq $ids[$i]) { return }
        }
        return @{ ids = $ids; values = $values; payloadBytes = 24L * $ids.Length }
    }

    function Get-TopFive($Samples, $Metric)
    {
        $first, $middle, $last = $Samples
        $growth = for ($c = 0; $c -lt $last.ids.Length; $c++)
        {
            $id = $last.ids[$c]
            $a = [array]::BinarySearch($first.ids, $id)
            $b = [array]::BinarySearch($middle.ids, $id)
            if ($a -lt 0 -or $b -lt 0) { continue }
            $start = $first.values[$a].$Metric
            $mid = $middle.values[$b].$Metric
            $end = $last.values[$c].$Metric
            if ($start -lt $mid -and $mid -lt $end)
            {
                [pscustomobject]@{ typeId = $id; rise = $end - $start }
            }
        }
        # IDs are sorted ascending, so stable ties do not depend on map iteration.
        $growth | Sort-Object rise -Descending -Top 5
    }
}

process
{
    if (!(Test-Time $Record['timestampMs']) -or $Record.timestampMs -lt $lastTime) { throw 'Invalid replay clock.' }
    $lastTime = $Record.timestampMs
    $reason = $Record['event']
    if ($reason -isnot [string]) { throw 'Invalid replay event.' }
    $id = $byCount = $byBytes = $null
    if ($reason -ceq 'probe')
    {
        $id = $Record['probeId']
        if (!(Test-Count $id) -or $id -le $lastProbe) { throw 'Invalid probe sequence.' }
        $attempts++
        $cpu = Add-Cost $cpu $Record['cpuMs']
        $suspension = Add-Cost $suspension $Record['suspensionMs']
        $gap = $id - $lastProbe -ne 1
        $lastProbe = $id
        if ($gap)
        {
            $history.Clear()
            $historyBytes = 0L
            $cpu = $suspension = $null
        }
        if ($history.Count -eq 3) { $historyBytes -= $history.Dequeue().payloadBytes }
        $sample = Copy-Histogram $Record
        if ($null -eq $sample)
        {
            $history.Clear()
            $historyBytes = 0L
            $reason = 'incomplete'
        }
        else
        {
            $history.Enqueue($sample)
            $historyBytes += $sample.payloadBytes
            $reason = if ($gap) { 'gap' } else { 'insufficientHistory' }
            if ($history.Count -eq 3)
            {
                $byCount = @(Get-TopFive $history.ToArray() Item1)
                $byBytes = @(Get-TopFive $history.ToArray() Item2)
                $reason = 'ranked'
            }
        }
    }
    elseif ($reason -ceq 'unload')
    {
        $history.Clear()
        $sample = $null
        $historyBytes = 0L
    }
    elseif ($reason -cne 'skipped') { throw 'Unknown replay event. Discard this process.' }

    [pscustomobject]@{
        timestampMs = $lastTime; reason = $reason; probeId = $id; attempts = $attempts
        probeCpuMs = $cpu; probeSuspensionMs = $suspension; historyBytes = $historyBytes
        byCount = $byCount; byBytes = $byBytes
    }
}
