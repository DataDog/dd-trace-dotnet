#requires -Version 7.5
# Offline A/A screen only. Never launch a workload or request a reservation.
param(
    [Parameter(Mandatory)] [string[]] $PreviousLabels,
    [Parameter(Mandatory)] [string] $Root,
    [Parameter(Mandatory)] [string] $OutputPath
)

Set-StrictMode -Version Latest
$ErrorActionPreference = 'Stop'
. "$PSScriptRoot/Workload.ps1"
. "$PSScriptRoot/Pairing.ps1"

function Get-Median([double[]] $Values)
{
    [array]::Sort($Values)
    $mid = $Values.Length -shr 1
    if ($Values.Length % 2) { return $Values[$mid] }
    return ($Values[$mid - 1] + $Values[$mid]) / 2
}

function Get-Noise([double[]] $Deltas)
{
    # One draw per independent process pair, never per dump. Use the same
    # resampling indices for all metrics. Keep the original block ordering.
    $median = Get-Median $Deltas.Clone()
    $absolute = foreach ($d in $Deltas) { [math]::Abs($d) }
    $deviations = foreach ($d in $Deltas) { [math]::Abs($d - $median) }
    $rng = [Random]::new(17193)
    $sample = [double[]]::new($Deltas.Length)
    $bootstrap = [double[]]::new(2000)
    for ($i = 0; $i -lt $bootstrap.Length; $i++)
    {
        for ($j = 0; $j -lt $sample.Length; $j++) { $sample[$j] = $Deltas[$rng.Next($Deltas.Length)] }
        $bootstrap[$i] = Get-Median $sample
    }
    [array]::Sort($bootstrap)
    return [ordered]@{
        Pairs = $Deltas.Length; Median = $median; MAD = Get-Median $deviations
        MedianAbsoluteDelta = Get-Median $absolute; MaxAbsoluteDelta = ($absolute | Measure-Object -Maximum).Maximum
        Max = ($Deltas | Measure-Object -Maximum).Maximum
        Median95 = @($bootstrap[49], $bootstrap[1949])
    }
}

function Assert-Measurement($Value, $Name)
{
    if (($Value -isnot [long] -and $Value -isnot [double]) -or ![double]::IsFinite($Value) -or $Value -lt 0 -or
        ($Name.EndsWith('Bytes') -and $Value -isnot [long]))
    {
        throw "Invalid or missing $Name."
    }
}

function Get-ProcessCosts($Run)
{
    $metrics = [ordered]@{}
    foreach ($key in 'UserCpuMs', 'KernelCpuMs', 'CpuTimeMs', 'WallTimeMs', 'SampledPeakPrivateBytes', 'PeakWorkingSetBytes')
    {
        Assert-Measurement $Run[$key] $key
        $metrics[$key] = $Run[$key]
    }
    if ([math]::Abs($Run.UserCpuMs + $Run.KernelCpuMs - $Run.CpuTimeMs) -gt 0.000001) { throw 'Inconsistent process CPU.' }
    $metrics.CpuMsPerWorkUnit = $Run.CpuTimeMs / $Run.WorkUnits
    $metrics.ThroughputPerSecond = 1000.0 * $Run.WorkUnits / $Run.WallTimeMs
    $ends = @()
    $cleanup = @()
    foreach ($entry in $Run.Diagnostics)
    {
        if ($entry.event -ceq 'dumpEnd') { $ends += $entry }
        if ($entry.event -ceq 'cleanup')
        {
            # Exports can race cleanup, but the matching walk must have ended.
            if ($cleanup.Count -ge $ends.Count -or $ends[$cleanup.Count].dumpId -ne $entry.dumpId)
            {
                throw 'Cleanup before matching dump end or out of order.'
            }
            $cleanup += $entry
        }
    }
    if ($ends.Count -lt 3 -or $ends.Count -ne $Run.CompletedDumps -or $cleanup.Count -ne $ends.Count)
    {
        throw 'Missing dump or cleanup evidence.'
    }
    $seen = [Collections.Generic.HashSet[long]]::new()
    $observations = @()
    for ($i = 0; $i -lt $ends.Count; $i++)
    {
        $dump = $ends[$i]
        $legacy = $Run.Dumps[$i]
        # M1 verifies unique paired exports, GC/dump IDs and complete sessions.
        # Also require ordered cleanup and a full legacy walk for every dump.
        if (!$seen.Add($dump.gcNumber) -or
            ($i -and $dump.dumpId -le $ends[$i - 1].dumpId) -or $dump.mode -cne 'walk' -or
            $dump.layoutTrusted -isnot [bool] -or !$dump.layoutTrusted -or $dump.Contains('skipReason') -or
            $legacy.StopReason -cne 'none' -or $legacy.Faults -ne 0)
        {
            throw 'Unordered, incomplete or untrusted walk.'
        }
        foreach ($key in 'stopReason', 'faults', 'bitmapCapHits')
        {
            if ($dump[$key] -isnot [long] -or $dump[$key] -ne 0) { throw "Incomplete walk: $key." }
        }
        foreach ($key in 'objects', 'liveBytes', 'acceptedRoots', 'depthLoss', 'classLookupFailed', 'sizeLookupFailed')
        {
            if ($dump[$key] -isnot [long] -or $dump[$key] -lt 0) { throw "Invalid or missing $key." }
        }
        foreach ($key in 'HeapObjects', 'HeapBytes', 'RootClassLookupFailures', 'RootSizeLookupFailures',
            'TraversalObjects', 'TraversalEdges', 'TreeNodes')
        {
            if ($legacy[$key] -isnot [long] -or $legacy[$key] -lt 0) { throw "Invalid or missing $key." }
        }
        if (!$dump.objects -or !$dump.liveBytes -or !$dump.acceptedRoots -or
            $dump.objects -ne $legacy.HeapObjects -or $dump.liveBytes -ne $legacy.HeapBytes)
        {
            throw 'Missing or conflicting live counts.'
        }
        if ($dump.classLookupFailed -ne $legacy.RootClassLookupFailures -or
            $dump.sizeLookupFailed -ne $legacy.RootSizeLookupFailures)
        {
            throw 'Conflicting root lookup failures.'
        }
        if ($null -ne $dump['suspensionMs'])
        {
            Assert-Measurement $dump.suspensionMs 'suspensionMs'
            $sum = 0.0
            foreach ($key in 'nodeHandlerMs', 'edgeHandlerMs', 'rootHandlerExclusiveMs', 'walkMs', 'residualMs')
            {
                Assert-Measurement $dump[$key] $key
                $sum += $dump[$key]
            }
            # Six rounded fields at six decimal places in the diagnostic log.
            if ([math]::Abs($sum - $dump.suspensionMs) -gt 0.0000031) { throw 'Inconsistent diagnostic pause.' }
        }
        $observations += [ordered]@{
            DumpId = $dump.dumpId; GcNumber = $dump.gcNumber; Objects = $dump.objects; LiveBytes = $dump.liveBytes
            AcceptedRoots = $dump.acceptedRoots; DepthLoss = $dump.depthLoss
            ClassLookupFailed = $dump.classLookupFailed; SizeLookupFailed = $dump.sizeLookupFailed
            TraversalObjects = $legacy.TraversalObjects; TraversalEdges = $legacy.TraversalEdges; TreeNodes = $legacy.TreeNodes
            SuspensionMs = $dump['suspensionMs']; RetainedTrackedBytes = $cleanup[$i].retainedTrackedBytes
            CacheBytes = $cleanup[$i].cacheBytes
        }
    }

    # Keep unsupported counters null, including when only one dump lacks a
    # reading. A process median of the remaining (faster) dumps is not a pair.
    foreach ($key in 'dumpMs', 'walkMs', 'callbackCpuMs', 'suspensionMs', 'nodeHandlerMs', 'edgeHandlerMs',
        'rootHandlerExclusiveMs', 'residualMs', 'peakTrackedBytes', 'bitmapBytes', 'vectorBytes', 'treeBytes',
        'histogramBytes', 'rootIndexBytes', 'transientBytes')
    {
        $values = foreach ($dump in $ends)
        {
            if ($null -eq $dump[$key]) { continue }
            Assert-Measurement $dump[$key] $key
            $dump[$key]
        }
        $metrics["First.$key"] = $ends[0][$key]
        $metrics["Warm.$key"] = if (@($values).Count -eq $ends.Count) { Get-Median $values[1..($ends.Count - 1)] }
        if ($key -eq 'suspensionMs')
        {
            $metrics.TotalSuspensionMs = $metrics.WorstSuspensionMs = $null
            if (@($values).Count -eq $ends.Count)
            {
                $pauses = $values | Measure-Object -Sum -Maximum
                $metrics.TotalSuspensionMs = $pauses.Sum
                $metrics.WorstSuspensionMs = $pauses.Maximum
            }
        }
    }
    foreach ($key in 'retainedTrackedBytes', 'cacheBytes')
    {
        foreach ($row in $cleanup) { Assert-Measurement $row[$key] $key }
        $metrics["LastMinusFirst.$key"] = $cleanup[-1][$key] - $cleanup[0][$key]
    }
    return @{ Metrics = $metrics; Observations = $observations }
}

function Read-ControlBlock($Label, $Suffix, $Id, $Seed)
{
    $previous = Get-Content -LiteralPath "$Root/$Label/results.json" -Raw | ConvertFrom-Json -AsHashtable -DateKind String
    $candidate = Get-Content -LiteralPath "$Root/rc-m1-C-$Suffix/results.json" -Raw | ConvertFrom-Json -AsHashtable -DateKind String
    if ($previous.Label -cne $Label -or $candidate.Label -cne "rc-m1-C-$Suffix" -or $previous.ReservationId -cne $Id -or
        $previous.Configuration.Seed -isnot [long] -or $previous.Configuration.Seed -ne $Seed -or
        $previous.Configuration.Controls -isnot [bool] -or $previous.Configuration.Controls -or
        $previous.Configuration.Mode -cne 'Walk' -or $previous.Configuration.Policy -cne 'Forced' -or
        $previous.Configuration.Param -notin 32, 35, 36)
    {
        throw 'Expected matched M1 fixed-work forced walks.'
    }
    $settings = $previous.Configuration
    $defaultShape = switch ($settings.Param) { 32 { 'ordered-64' } 35 { 'disjoint' } 36 { 'cache' } }
    $profile = $Suffix.Split('-')[2] -creplace '^D_', 'Default_' -creplace '_S_', '_Server_' -creplace '_W_', '_Workstation_'
    $expected = @($settings.Profile, $settings.Gc, $settings.Background, $settings.HeapCount,
        ($settings.ManagedLimitBytes / 1MB), $settings.DurationSeconds, 'Forced', 'Walk') -join '_'
    if (!$Suffix.StartsWith("W$($settings.Param - 24)-$($settings.Scale)-") -or
        ($profile -cne "${expected}_$($settings.Shape.Replace('-', '_'))" -and
            ($profile -cne $expected -or $settings.Shape -cne $defaultShape)))
    {
        throw 'Label does not match recorded workload or profile.'
    }
    $pair = Get-PairEvidence $previous $candidate $Root
    if (!$pair.Valid) { throw $pair.Reason }
    if ($previous.Commit -cnotmatch '\A[a-f0-9]{40}\z' -or $previous.ProducerId -notmatch '\A[a-f0-9]{64}\z' -or
        $previous.TimerFrequencyHz -isnot [long] -or $previous.TimerFrequencyHz -le 0)
    {
        throw 'Malformed driver revision, producer ID or timer frequency.'
    }
    Assert-Measurement $pair.ObserverWallMs 'observerWallMs'
    Assert-Measurement $pair.WrapperCpuMs 'wrapperCpuMs'
    $request = $pair.Phases[0]
    $identity = [ordered]@{
        PowerPlan = $pair.Background[0].plan; Configuration = $previous.Configuration
        Runtime = $previous.Runs[0].Runtime; Affinity = $previous.Runs[0].Affinity
        EffectiveHeapCount = $previous.Runs[0].EffectiveHeapCount
        WorkUnits = $previous.Runs[0].WorkUnits; Dumps = $previous.Runs[0].CompletedDumps
        Slots = @($request.order | Sort-Object)
    }
    foreach ($key in 'maxExternalPercent', 'maxPagesPerSecond', 'minFrequencyPercent', 'freeMiB',
        'sampleSeconds', 'maxGapSeconds', 'coolingSeconds', 'drainSeconds')
    {
        Assert-Measurement $request[$key] $key
        $identity[$key] = $request[$key]
    }
    $labels = [ordered]@{}
    foreach ($slot in $request.order)
    {
        $name = "rc-m1-$slot-$Suffix"
        $row = switch ($slot)
        {
            'P' { $previous }
            'C' { $candidate }
            default { Get-Content -LiteralPath "$Root/$name/results.json" -Raw | ConvertFrom-Json -AsHashtable -DateKind String }
        }
        foreach ($key in 'Commit', 'ProfilerSha256', 'ProcessSha256', 'ApplicationSha256', 'RuntimeConfigSha256',
            'DriverSha256', 'WorkloadDriverSha256', 'ProducerCheckSha256', 'ProducerId', 'TimerFrequencyHz', 'MemorySampling')
        {
            if (!$row[$key] -or $row[$key] -cne $previous[$key]) { throw "A/A control mismatch: $key." }
            $identity[$key] = $row[$key]
        }
        $run = $row.Runs[0]
        $history = @($run.Diagnostics | Where-Object event -CEQ heapHistory)
        $heaps = Get-EffectiveHeapCount $history $row.Configuration
        if (!$heaps -or $run.EffectiveHeapCount -isnot [long] -or $heaps -ne $run.EffectiveHeapCount -or
            $heaps -ne $identity.EffectiveHeapCount -or $history.Count -ne $run.HeapObservations.Count -or
            $heaps -ne (Get-EffectiveHeapCount $run.HeapObservations $row.Configuration))
        {
            throw "Missing, changing or inconsistent heap count in $slot."
        }
        $costs = Get-ProcessCosts $run
        $labels[$slot] = [ordered]@{
            Trial = "rc-m5-$slot-$Suffix"; Source = $name
            Sha256 = (Get-FileHash -LiteralPath "$Root/$name/results.json").Hash
            Dumps = $costs.Observations
        }
        if ($slot -ceq 'P') { $p = $costs.Metrics }
        if ($slot -ceq 'C') { $c = $costs.Metrics }
    }
    $identity.Configuration.Remove('Seed')
    # Different processes have different GC identities. Compare dump ordinals,
    # not IDs or addresses, and never cancel out losses between dumps.
    $mismatch = $false
    $quality = for ($i = 0; $i -lt $identity.Dumps; $i++)
    {
        $delta = [ordered]@{ Dump = $i + 1 }
        foreach ($key in 'Objects', 'LiveBytes', 'AcceptedRoots', 'DepthLoss', 'ClassLookupFailed',
            'SizeLookupFailed', 'TraversalObjects', 'TraversalEdges', 'TreeNodes')
        {
            $delta[$key] = $labels.C.Dumps[$i][$key] - $labels.P.Dumps[$i][$key]
            if ($delta[$key] -ne 0) { $mismatch = $true }
        }
        $delta
    }
    $differences = [ordered]@{}
    foreach ($key in $p.Keys)
    {
        $delta = $percent = $null
        if ($null -ne $p[$key] -and $null -ne $c[$key])
        {
            $delta = $c[$key] - $p[$key]
            if ($p[$key] -ne 0) { $percent = 100 * ($c[$key] / $p[$key] - 1) }
        }
        $differences[$key] = [ordered]@{ P = $p[$key]; C = $c[$key]; Delta = $delta; Percent = $percent }
    }
    return [ordered]@{
        ReservationId = $Id; Seed = $Seed; Labels = $labels; Reason = $pair.Reason; Identity = $identity
        QualityMismatch = $mismatch; QualityDeltas = $quality
        ObserverWallMs = $pair.ObserverWallMs; WrapperCpuMs = $pair.WrapperCpuMs; Costs = $differences
    }
}

$blocks = @()
$excluded = @()
$reservations = [Collections.Generic.HashSet[string]]::new()
$seeds = [Collections.Generic.HashSet[int]]::new()
foreach ($label in $PreviousLabels)
{
    if ($label -cnotmatch '\Arc-m1-P-((W8|W11|W12)-[1-9][0-9]*-[A-Za-z0-9_]+-([0-9]+)-([a-f0-9]{32}))\z')
    {
        throw 'Expected an M1 P label for W8, W11 or W12.'
    }
    $suffix, $seed, $id = $Matches[1], [int]$Matches[3], $Matches[4]
    if (!$reservations.Add($id)) { throw 'Repeated reservation.' }
    try { $block = Read-ControlBlock $label $suffix $id $seed }
    catch
    {
        $excluded += [ordered]@{ Source = $label; ReservationId = $id; Reason = $_.Exception.Message }
        continue
    }
    if ($block.QualityMismatch)
    {
        $block.Source = $label
        $block.Reason = 'P/C quality counts differ; see QualityDeltas.'
        $excluded += $block
        continue
    }
    if (!$seeds.Add($seed)) { throw 'Repeated seed.' }
    $fingerprint = $block.Identity | ConvertTo-Json -Depth 6 -Compress
    if (!$blocks.Count) { $cell = $fingerprint }
    elseif ($cell -cne $fingerprint) { throw 'Mixed control cells. Split the series.' }
    $blocks += $block
}
$noise = [ordered]@{}
if ($blocks.Count -ge 5)
{
    foreach ($key in $blocks[0].Costs.Keys)
    {
        $deltas = @($blocks | ForEach-Object { $_.Costs[$key].Delta } | Where-Object { $null -ne $_ })
        $noise[$key] = if ($deltas.Count -eq $blocks.Count) { Get-Noise $deltas }
    }
}
[ordered]@{
    Verdict = 'inconclusive'
    Reason = if ($blocks.Count -lt 5) { 'Fewer than five complete independent control pairs.' }
        else { 'A/A screen only. Original control, overhead, runtime pauses, host provenance and quality unverified.' }
    Blocks = $blocks; Excluded = $excluded; Noise = $noise
} | ConvertTo-Json -Depth 12 | Out-File -LiteralPath $OutputPath -NoClobber
