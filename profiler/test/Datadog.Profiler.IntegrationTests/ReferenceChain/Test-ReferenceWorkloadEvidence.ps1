#requires -Version 7.4
# Offline only. Supply independent observations, not the workload's own estimates.
param([Parameter(Mandatory)][hashtable] $Evidence)

Set-StrictMode -Version Latest
$ErrorActionPreference = 'Stop'

function Read-Count([hashtable] $Row, [string] $Key, [long] $Minimum = 0)
{
    $value = $Row[$Key]
    if (($value -isnot [int] -and $value -isnot [long]) -or $value -lt $Minimum)
    {
        throw "Missing or invalid $Key"
    }
    return $value
}

function Test-Observation([hashtable] $Row)
{
    if ($Row['complete'] -isnot [bool] -or !$Row['complete'] -or
        $Row['interrupted'] -isnot [bool] -or $Row['interrupted']) { throw 'Incomplete or interrupted observation' }
    if ($Row['kind'] -cne $Evidence.kind -or
        ($Row['kind'] -ceq 'acceptance' -and ($Row['valid'] -isnot [bool] -or !$Row['valid'] -or
            $Row['reservationId'] -cne $Evidence.reservationId -or [string]::IsNullOrWhiteSpace($Row['validityReason']))))
    {
        throw 'Unmatched observation provenance'
    }
    $plan = $Row['expected']
    $actual = $Row['observed']
    if ($plan -isnot [System.Collections.IDictionary] -or $actual -isnot [System.Collections.IDictionary]) { throw 'Missing or invalid expected or observed data' }
    $live = Read-Count $actual liveObjects 1
    if ($live -lt (Read-Count $plan minLiveObjects 1) -or $live -gt (Read-Count $plan maxLiveObjects 1)) { throw 'Live count outside band' }
    if ((Read-Count $actual edges) -ne (Read-Count $plan edges)) { throw 'Edge count mismatch' }
    $bytes = Read-Count $actual liveBytes 1
    if ($bytes -lt (Read-Count $plan minLiveBytes 1) -or $bytes -gt (Read-Count $plan maxLiveBytes 1)) { throw 'Live bytes outside band' }
    if ($plan['paths'] -isnot [array] -or $actual['paths'] -isnot [array] -or !$plan.paths.Count -or !$actual.paths.Count -or
        (Compare-Object -CaseSensitive -SyncWindow 0 $plan.paths $actual.paths)) { throw 'Retainer paths differ' }
    if ((Read-Count $actual remainingHandles) -or (Read-Count $actual remainingWorkers)) { throw 'Incomplete teardown' }
}

if ($Evidence['kind'] -cnotin 'synthetic', 'acceptance') { throw 'Unknown evidence kind' }
if ($Evidence['complete'] -isnot [bool] -or !$Evidence['complete'] -or
    $Evidence['interrupted'] -isnot [bool] -or $Evidence['interrupted']) { throw 'Incomplete or interrupted block' }
if ($Evidence.kind -ceq 'acceptance')
{
    if ($Evidence['valid'] -isnot [bool] -or !$Evidence['valid'] -or
        [string]::IsNullOrWhiteSpace($Evidence['reservationId']) -or
        [string]::IsNullOrWhiteSpace($Evidence['validityReason'])) { throw 'Unverified reservation' }
}

$number = Read-Count $Evidence param 1
if ($number -eq 7)
{
    # These counters must be collected inside the unchanged app's active interval.
    # The wrapper lifetime and the five-second fixture wait are not substitutes.
    if ($Evidence['mode'] -cne 'appOnly') { throw 'Not the unchanged app-only control' }
    $cost = $Evidence['observed']
    if ($cost -isnot [System.Collections.IDictionary]) { throw 'Missing or invalid control observations' }
    foreach ($key in 'userCpuMs', 'kernelCpuMs', 'activeWallMs', 'waitingMs')
    {
        $value = $cost[$key]
        if (($value -isnot [double] -and $value -isnot [long] -and $value -isnot [int]) -or
            ![double]::IsFinite($value) -or $value -lt 0) { throw "Invalid control $key" }
    }
    if ($cost.activeWallMs -le 0) { throw 'Missing active interval' }
    $null = Read-Count $cost peakPrivateBytes 1
}
else
{
    if ($number -lt 25 -or $number -gt 39 -or [string]::IsNullOrWhiteSpace($Evidence['variant'])) { throw 'Unknown fixture' }
    $scale = Read-Count $Evidence scale 1
    Test-Observation $Evidence
    $actual = $Evidence.observed
    if ($number -eq 30)
    {
        $entries = Read-Count $Evidence.expected entries 1
        $ordinal = Read-Count $actual rareOrdinal
        if ($entries -ne [math]::Min(50000L, $scale) -or (Read-Count $actual rareHits) -ne 1 -or $ordinal -ge $entries -or
            $ordinal -ne (Read-Count $Evidence.expected rareOrdinal) -or
            (Read-Count $actual rareIndex) -ne ($entries - 1 - $ordinal)) { throw 'Rare discovery mismatch' }
        $band = [array]::IndexOf(@('early','middle','late'), $Evidence.variant)
        if ($band -ge 0 -and ($entries -lt 3 -or $ordinal -lt [math]::Floor($entries * $band / 3) -or
            $ordinal -ge [math]::Floor($entries * ($band + 1) / 3))) { throw 'Rare discovery outside requested band' }
    }
    if ($number -eq 38 -and $Evidence.variant -ceq 'match')
    {
        $buffers = $Evidence['comparison']
        if ($buffers -isnot [System.Collections.IDictionary] -or
            (Read-Count $buffers param) -ne 37 -or $buffers['variant'] -cne 'buffers-1024' -or
            (Read-Count $buffers scale 1) -ne $scale) { throw 'Not a matched buffer control' }
        Test-Observation $buffers
        $reference = $buffers.observed.liveBytes
        if ([math]::Abs($actual.liveBytes - $reference) -gt 0.05 * $reference) { throw 'Measured live bytes differ by more than 5%' }
    }
    if ($number -eq 39 -and $Evidence.variant -ceq 'fragmented')
    {
        $control = $Evidence['comparison']
        if ($control -isnot [System.Collections.IDictionary] -or
            (Read-Count $control param) -ne 39 -or $control['variant'] -cne 'packed' -or
            (Read-Count $control scale 1) -ne $scale) { throw 'Not a packed control' }
        Test-Observation $control
        $packed = $control.observed
        if ($actual.liveObjects -ne $packed.liveObjects -or $actual.liveBytes -ne $packed.liveBytes -or
            $actual.edges -ne $packed.edges -or (Compare-Object -CaseSensitive -SyncWindow 0 $actual.paths $packed.paths) -or
            (Read-Count $actual pinnedObjects 1) -ne [math]::Ceiling($scale / 8) -or
            $actual.pinnedObjects -ne (Read-Count $packed pinnedObjects 1)) { throw 'Unmatched survivors or pins' }
        foreach ($key in 'fragmentedBytes', 'occupiedBitmapPages', 'addressSpanBytes')
        {
            if ((Read-Count $actual $key) -le (Read-Count $packed $key)) { throw "No contrast in $key" }
        }
    }
}

# Preserve the source, reservation, validity reason and separate control intervals.
# A matching fixture alone is not a performance or reservation verdict.
$Evidence
