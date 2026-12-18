#requires -Version 7.5
param([Parameter(Mandatory)] [string] $Scratch)

Set-StrictMode -Version Latest
$ErrorActionPreference = 'Stop'
. "$PSScriptRoot/MeasurementFixtures.ps1"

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

$root = (New-Item -ItemType Directory -Path (Join-Path $Scratch ([guid]::NewGuid().ToString('N')))).FullName
$scriptPath = "$PSScriptRoot/Measure-ControlNoise.ps1"
$traces = @{}
function Get-FixtureTrace($Id) { $traces[$Id] }
Set-Alias Read-Reservation Get-FixtureTrace

function New-Block($Seed, $Delta, $Problem = '', $ParamNumber = 32)
{
    $id = [guid]::NewGuid().ToString('N')
    $suffix = "W8-1000000-G1_Server_On_0_0_50_Forced_Walk_ordered_64-$Seed-$id"
    $shape, $profile, $scale, $units = 'ordered-64', 'G1', 1000000, 1024
    if ($ParamNumber -eq 35)
    {
        $suffix = "W11-128-D_S_On_0_0_50_Forced_Walk-$Seed-$id"
        $shape, $profile, $scale, $units = 'disjoint', 'Default', 128, 8
    }
    if ($ParamNumber -eq 36)
    {
        $suffix = "W12-100000-G1_Server_On_0_0_50_Forced_Walk-$Seed-$id"
        $shape, $scale = 'cache', 100000
    }
    if ($Problem -eq 'label') { $shape = 'shuffled-64' }
    $order = if ($Seed % 2) { 'B0', 'P', 'C' } else { 'C', 'P', 'B0' }
    $trace = @(New-TestTrace $id $suffix $order 50)
    $trace[0].seed = $Seed
    $trace[0].minFrequencyPercent = 75
    $trace[0].freeMiB = 2048
    $trace[0].coolingSeconds = 180
    $trace[0].drainSeconds = 300
    if ($Problem -eq 'power') { $trace[10].plan = 'changed' }
    if ($Problem -eq 'interrupted') { $trace[-1].result = 'invalid' }
    $traces[$id] = $trace | ConvertTo-Json -Depth 6 | ConvertFrom-Json -AsHashtable -DateKind String
    foreach ($variant in $order)
    {
        $wall = if ($variant -eq 'C') { 100 + $Delta } else { 100 }
        $settings = [ordered]@{
            Configuration = 'Release'; Architecture = 'x64'; Framework = 'net10.0'; Gc = 'Server'; Background = 'On'
            HeapCount = 0; ManagedLimitBytes = 0; Param = $ParamNumber; Scale = $scale; Seed = $Seed; Shape = $shape
            Profile = $profile; Mode = 'Walk'; Policy = 'Forced'; Controls = $false; SnapshotIntervalSeconds = 10
            WalkLimitMs = $null; NativeLimitBytes = $null; WorkLimit = $null; RunCount = 1; DurationSeconds = 50; WarmupSeconds = 1
        }
        $identity = @{ param = $ParamNumber; seed = $Seed; scale = $scale; profile = $profile; variant = $shape }
        $markers = @(
            $identity + @{ event = 'ready'; elapsedMs = 0; workUnits = 0 }
            $identity + @{ event = 'workEnd'; elapsedMs = $wall; workUnits = $units }
            $identity + @{ event = 'stop'; elapsedMs = 51000; workUnits = $units }
            $identity + @{ event = 'released'; elapsedMs = 51000; workUnits = $units; details = @{ handles = 0; workers = 0 } }
        )
        $events = foreach ($line in New-DiagnosticLines Walk 3)
        {
            if (!$line.StartsWith('debug RC_DIAGNOSTIC ')) { continue }
            $event = $line.Substring('debug RC_DIAGNOSTIC '.Length) | ConvertFrom-Json -AsHashtable
            if ($event.event -eq 'dumpEnd')
            {
                $event += @{
                    layoutTrusted = $true; stopReason = 0; faults = 0; bitmapCapHits = 0; objects = 100; liveBytes = 1234
                    acceptedRoots = 1; depthLoss = 0; classLookupFailed = 0; sizeLookupFailed = 0
                    walkMs = 2 * $event.dumpId; suspensionMs = 10 + $event.dumpId; peakTrackedBytes = 512
                    nodeHandlerMs = 1; edgeHandlerMs = 1; rootHandlerExclusiveMs = 1; residualMs = 7 - $event.dumpId
                }
                if ($event.dumpId -eq 1) { $event.callbackCpuMs = 1 }
                if ($Problem -eq 'partial' -and $variant -eq 'B0') { $event.stopReason = 1 }
                if ($Problem -eq 'malformed') { $event.walkMs = '3' }
                if ($Problem -eq 'counts') { $event.objects = 1 }
                if ($Problem -eq 'pause') { $event.suspensionMs = 100 }
            }
            if ($event.event -eq 'cleanup') { $event += @{ retainedTrackedBytes = 100 - $event.dumpId; cacheBytes = 42 } }
            $event
        }
        $run = @{
            Runtime = '10.0.1'; Gc = 'Server'; Background = 'On'; Affinity = 15; EffectiveHeapCount = 2
            HeapObservations = @($events[0]); WorkUnits = $units; WallTimeMs = $wall; ProcessElapsedMs = 51000
            UserCpuMs = 45; KernelCpuMs = 0; CpuTimeMs = 45; SampledPeakPrivateBytes = 8192; PeakWorkingSetBytes = 16384
            ExitCode = 0; Issues = @(); CompletedDumps = 3; Diagnostics = $events; SnapshotState = 'Forced/Walk'; Markers = $markers
            Dumps = @(1..3 | ForEach-Object { @{ StopReason = 'none'; Faults = 0; HeapObjects = 100; HeapBytes = 1234 } })
        }
        $row = @{
            SchemaVersion = 5; Label = "rc-m1-$variant-$suffix"; GateLabel = "rc-m0-$variant-$suffix"
            ReservationId = $id; Configuration = $settings; Validity = 'pending-release'; Runs = @($run)
            Commit = 'a' * 40; ProducerId = 'b' * 64; TimerFrequencyHz = 10000000; MemorySampling = 'synthetic'
        }
        foreach ($key in 'ProcessSha256', 'ApplicationSha256', 'RuntimeConfigSha256', 'ProfilerSha256',
            'DriverSha256', 'WorkloadDriverSha256', 'ProducerCheckSha256') { $row[$key] = 'c' * 64 }
        if ($Problem -eq 'binary' -and $variant -eq 'C') { $row.ProfilerSha256 = 'd' * 64 }
        if ($Problem -eq 'drift') { $row.DriverSha256 = 'e' * 64 }
        Set-ChildTimes $row $trace
        $folder = New-Item -ItemType Directory -Path "$root/$($row.Label)"
        $row | ConvertTo-Json -Depth 12 | Out-File -LiteralPath "$folder/results.json" -NoClobber
    }
    return "rc-m1-P-$suffix"
}

$labels = @(New-Block 1 -5; New-Block 2 -3; New-Block 3 1; New-Block 4 2; New-Block 5 35)
$invalid = foreach ($problem in 'power', 'interrupted', 'partial', 'malformed', 'counts', 'binary', 'label', 'pause') { New-Block 6 0 $problem }
$output = "$root/synthetic.json"
& $scriptPath -Root $root -PreviousLabels ($labels + $invalid) -OutputPath $output
$result = Get-Content -LiteralPath $output -Raw | ConvertFrom-Json -AsHashtable
Assert ($result.Verdict -eq 'inconclusive' -and $result.Blocks.Count -eq 5 -and $result.Excluded.Count -eq 8) `
    "Unexpected selection: $($result.Excluded.Reason -join '; ')"
Assert (($result.Excluded.Reason -join ';') -match 'Contaminated.*Incomplete release.*stopReason.*walkMs.*live counts.*ProfilerSha256.*Label.*pause') `
    'Each excluded block must explain the actual failure'
$wall = $result.Noise.WallTimeMs
Assert ($wall.Pairs -eq 5 -and $wall.Median -eq 1 -and $wall.MAD -eq 4 -and $wall.MedianAbsoluteDelta -eq 3 -and
    $wall.Max -eq 35 -and ($wall.Median95 -join ',') -eq '-5,35') 'Paired process statistics must retain slow controls'
$first = $result.Blocks[0]
Assert ($first.Labels.P.Trial -ceq $labels[0].Replace('rc-m1-', 'rc-m5-') -and
    $first.Labels.P.Sha256 -ceq (Get-FileHash "$root/$($labels[0])/results.json").Hash) 'Raw label and hash'
Assert ($first.ObserverWallMs -eq 8 -and $first.WrapperCpuMs -eq 9 -and $first.Costs.WallTimeMs.Delta -eq -5 -and
    [math]::Abs($first.Costs.WallTimeMs.Percent + 5) -lt 1e-8) 'Observer and queue delays cannot enter work'
Assert ($first.Costs.'First.walkMs'.P -eq 2 -and $first.Costs.'Warm.walkMs'.P -eq 5 -and
    $first.Costs.TotalSuspensionMs.P -eq 36 -and $first.Costs.WorstSuspensionMs.P -eq 13) 'First and warmed dumps, inclusive pauses'
Assert ($first.Costs.'LastMinusFirst.retainedTrackedBytes'.C -eq -2 -and $null -eq $first.Costs.KernelCpuMs.Percent -and
    $null -eq $result.Noise.'Warm.callbackCpuMs' -and $null -eq $result.Noise.'First.treeBytes') 'Signed drift and unavailable metrics'
Assert-Throws { & $scriptPath $labels[0] $root $output } 'already exists'
Assert-Throws { & $scriptPath '../invalid' $root "$root/bad.json" } 'Expected an M1'
Assert-Throws { & $scriptPath ($labels[0], $labels[0]) $root "$root/duplicate.json" } 'Repeated reservation'
Assert-Throws { & $scriptPath ($labels[0], (New-Block 1 0)) $root "$root/seed.json" } 'Repeated seed'
Assert-Throws { & $scriptPath ($labels[0], (New-Block 7 0 drift)) $root "$root/drift.json" } 'Mixed control cells'
foreach ($number in 35, 36)
{
    & $scriptPath (New-Block 8 0 -ParamNumber $number) $root "$root/short-$number.json"
    $short = Get-Content "$root/short-$number.json" -Raw | ConvertFrom-Json -AsHashtable
    Assert (!$short.Noise.Count -and $short.Blocks.Count -eq 1) 'Three dumps cannot stand in for independent processes'
}
Write-Host "Synthetic A/A checks passed: $root"
