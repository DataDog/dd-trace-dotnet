#requires -Version 7.5
param([Parameter(Mandatory)] [string] $Scratch)

Set-StrictMode -Version Latest
$ErrorActionPreference = 'Stop'
. "$PSScriptRoot/Workload.ps1"
. "$PSScriptRoot/Pairing.ps1"

function Assert($Condition, $Reason)
{
    if (!$Condition) { throw $Reason }
}

function Assert-Throws([scriptblock] $Action, $Pattern)
{
    try { & $Action }
    catch
    {
        if ($_.Exception.Message -notmatch $Pattern) { throw }
        return
    }
    throw "Expected error matching $Pattern"
}

$root = (New-Item -ItemType Directory -Path (Join-Path $Scratch ([guid]::NewGuid().ToString('N')))).FullName
Write-Host "Synthetic fixtures: $root"
$runner = Join-Path $PSScriptRoot run.ps1
$compare = Join-Path $PSScriptRoot compare.ps1
foreach ($script in 'run', 'compare', 'Workload', 'Pairing', 'Test-Measurements')
{
    $errors = $null
    $null = [Management.Automation.Language.Parser]::ParseFile("$PSScriptRoot/$script.ps1", [ref]$null, [ref]$errors)
    Assert (!$errors.Count) "$script syntax: $errors"
}

# No Computer01, profiler, reservation or host telemetry. Only inspect launch
# arguments, and use inert files with a test-local replacement for the child.
$app = Join-Path $root Samples.Computer01.exe
$binary = Join-Path $root profiler.dll
foreach ($path in $app, $binary, "$root/Samples.Computer01.dll", "$root/Samples.Computer01.runtimeconfig.json")
{
    [IO.File]::WriteAllText($path, [IO.Path]::GetFileName($path))
}
$options = @{ ApplicationPath = $app; ProfilerPath = $binary; OutputRoot = $root; RunCount = 1 }
$preflight = & "$PSHOME/pwsh.exe" -NoProfile -NonInteractive -File $runner -Label missing -ProfilerPath "$root/missing.dll" -OutputRoot $root 2>&1
Assert ($LASTEXITCODE -ne 0 -and "$preflight" -match 'Profiler not found') 'CLI must reject unavailable binaries'
$settings = @{
    Profile = 'L1'; Param = 36; Scale = 100000; Seed = 7; Shape = 'small'
    Gc = 'Server'; Background = 'On'; HeapCount = 0; Mode = 'Walk'; Policy = 'Forced'
    DurationSeconds = 50; WarmupSeconds = 0; SnapshotIntervalSeconds = 10
}
foreach ($mib in 256, 512, 1024, 2048)
{
    $settings.ManagedLimitBytes = [long]$mib * 1MB
    $start = New-WorkloadStartInfo $app $settings @{} $root
    Assert ($start.Environment['DOTNET_GCHeapHardLimit'] -ceq $settings.ManagedLimitBytes.ToString('X')) "Limit $mib"
    Assert (($start.ArgumentList -join ' ') -eq '--scenario 31 --param 36 --timeout 50') 'Command line'
    Assert ($start.Environment['REFERENCE_CHAIN_VARIANT'] -eq 'small' -and $start.Environment['REFERENCE_CHAIN_SEED'] -eq '7') 'Shape/seed'
    Assert ($start.Environment['DD_INTERNAL_PROFILING_HEAPSNAPSHOT_MEMORY_PRESSURE_THRESHOLD'] -eq '0') 'Forced pressure'
}
$settings.ManagedLimitBytes = 0
$settings.Profile = 'G1'
foreach ($gc in 'Server', 'Workstation')
{
    foreach ($bg in 'On', 'Off')
    {
        $settings.Gc = $gc
        $settings.Background = $bg
        $settings.HeapCount = if ($gc -eq 'Server') { 4 } else { 0 }
        $launch = New-WorkloadStartInfo $app $settings @{} $root
        Assert ($launch.Environment['DOTNET_gcServer'] -eq [int]($gc -eq 'Server')) 'GC mode'
        Assert ($launch.Environment['DOTNET_gcConcurrent'] -eq [int]($bg -eq 'On')) 'Background GC'
        Assert ($launch.Environment.ContainsKey('DOTNET_GCHeapCount') -eq ($gc -eq 'Server')) 'Heap count'
    }
}

& {
    $names = 'COMPlus_GCHeapHardLimit', 'DOTNET_GCHeapHardLimitPercent', 'DD_INTERNAL_PROFILING_TEST_HEAPSNAPSHOT_INTERVAL',
        'DD_INTERNAL_PROFILING_HEAPSNAPSHOT_MEMORY_PRESSURE_THRESHOLD', 'REFERENCE_CHAIN_SCALE'
    $saved = @{}
    try
    {
        foreach ($name in $names)
        {
            $saved[$name] = [Environment]::GetEnvironmentVariable($name)
            [Environment]::SetEnvironmentVariable($name, '123')
        }
        $control = $settings.Clone()
        $control.Param = 7
        $control.Policy = 'Live'
        $control.Mode = 'Disabled'
        $launch = New-WorkloadStartInfo $app $control @{} $root
        foreach ($name in $names)
        {
            Assert (!$launch.Environment.ContainsKey($name)) "Inherited $name"
            Assert ([Environment]::GetEnvironmentVariable($name) -eq '123') "Parent changed $name"
        }
        Assert ($launch.Environment['DD_PROFILING_HEAPSNAPSHOT_ENABLED'] -eq '0') 'Disabled control'
    }
    finally { foreach ($name in $saved.Keys) { [Environment]::SetEnvironmentVariable($name, $saved[$name]) } }
}

function New-StreamLines($Settings, $Completed, $TailTick, $EndMs)
{
    $identity = @{
        param = $Settings.Param; scale = $Settings.Scale; seed = $Settings.Seed
        profile = $Settings.Profile; variant = $Settings.Shape
    }
    function Mark($Name, $Details)
    {
        $data = $identity + @{ event = $Name; elapsedMs = $elapsed; workUnits = $units; details = $Details }
        'RC_WORKLOAD ' + ($data | ConvertTo-Json -Compress)
    }
    $elapsed = $units = 0
    Mark ready @{ expectedRetainer = 'Root'; capacity = $Settings.Scale; pageBytes = 4096; tickMs = 250 }
    $phases = if ($Settings.Param -eq 33) { 'coldFill', 'plateau', 'eviction', 'churn', 'sawtooth', 'pressure' }
        else { 'staircase', 'fastLeak', 'burst', 'release', 'resize', 'oscillation', 'recovery' }
    for ($index = 0; $index -le $Completed; $index++)
    {
        $phase = $phases[$index % $phases.Count]
        $key = @{ cycle = [int][math]::Floor($index / $phases.Count); phase = $phase }
        Mark episodeStart ($key + @{ owner = 'Root'; leak = $Settings.Param -eq 34 -and $phase -notin 'release', 'recovery' })
        if ($index -eq $Completed)
        {
            $units += 16 * $TailTick
            $elapsed = $EndMs
            Mark episodeInterrupted ($key + @{ tick = $TailTick; count = 128; payloadBytes = 524288 })
        }
        else
        {
            if ($Settings.Profile -eq 'S1') { $elapsed += 300000; $units += 19200 }
            else { $elapsed += 4000; $units += 256 }
            Mark episodeEnd ($key + @{ scheduledMs = $elapsed; count = 128; payloadBytes = 524288 })
        }
    }
    Mark stop $null
    Mark released @{ handles = 0; workers = 0 }
}

function Invoke-Synthetic($StartInfo, $Settings, $Directory)
{
    $lines = @('Runtime version: 10.0.1', 'GC Mode: Server (Interactive)')
    if ($Settings.Param -in 33, 34)
    {
        Assert ($StartInfo.ArgumentList[-1] -eq ($Settings.DurationSeconds + $Settings.WarmupSeconds + 1)) 'Stream setup allowance'
        if ($Settings.Profile -eq 'S1') { $lines += New-StreamLines $Settings 2 1200 900000 }
        elseif ($Settings.Shape -eq 'high') { $lines += New-StreamLines $Settings 2 9 10100 }
        else { $lines += New-StreamLines $Settings 2 8 10000 }
    }
    elseif ($Settings.Param -ne 7)
    {
        $identity = @{
            param = $Settings.Param; seed = $Settings.Seed; scale = $Settings.Scale
            profile = $StartInfo.Environment['REFERENCE_CHAIN_PROFILE']; variant = $StartInfo.Environment['REFERENCE_CHAIN_VARIANT']
        }
        $units = 0
        $ready = $identity + @{ event = 'ready'; workUnits = 0; elapsedMs = 0; details = @{} }
        if ($Settings.Profile -eq 'L1') { $ready.managedLimitBytes = 268435456 }
        $lines += 'RC_WORKLOAD ' + ($ready | ConvertTo-Json -Compress)
        if ($Settings.Param -in 32, 35, 36)
        {
            $units = if ($Settings.Param -eq 35) { 8 } else { 1024 }
            $batch = $identity + @{ event = 'workEnd'; workUnits = $units; elapsedMs = 125.125; details = $null }
            $lines += 'RC_WORKLOAD ' + ($batch | ConvertTo-Json -Compress)
        }
        $stop = $identity + @{ event = 'stop'; workUnits = $units; elapsedMs = 50000; details = $null }
        $lines += 'RC_WORKLOAD ' + ($stop | ConvertTo-Json -Compress)
        $stop.event = 'released'
        $stop.details = @{ workers = 0; handles = 0 }
        $lines += 'RC_WORKLOAD ' + ($stop | ConvertTo-Json -Compress)
    }
    $lines | Set-Content -LiteralPath "$Directory/stdout.log"
    $log = "$Directory/logs/DD-DotNet-Profiler-Native-Samples.Computer01-fixture.log"
    'debug RC_DIAGNOSTIC {"event":"settings","heapCount":2,"gcNumber":1}' |
        Set-Content -LiteralPath $log
    if ($Settings.Mode -eq 'Histogram')
    {
        Assert ($StartInfo.Environment['DD_INTERNAL_PROFILING_HEAPSNAPSHOT_SKIP_TRAVERSAL'] -eq '1') 'Histogram'
        'Reference chain benchmark heap: duration_ms=14, objects=100, bytes=1234' | Add-Content -LiteralPath $log
    }
    return [ordered]@{
        ProcessElapsedMs = 900000; CpuTimeMs = 45; AverageCpuPercent = 0.005
        ExitCode = 0; Affinity = 15; Checkpoints = @()
    }
}
function Read-Result($Label)
{
    Get-Content -LiteralPath "$root/$Label/results.json" -Raw | ConvertFrom-Json -DateKind String
}

& {
    Set-Alias Invoke-Workload Invoke-Synthetic
    & $runner @options -Label w0
    $w0 = Read-Result w0
    Assert ($w0.SchemaVersion -eq 5 -and $w0.Validity -eq 'exploratory' -and !$w0.Runs[0].WallTimeMs) 'Timeout is not work'
    Assert ($w0.ApplicationSha256 -ne $w0.ProcessSha256) 'Apphost and managed assembly differ'
    Assert-Throws { & $runner @options -Label w0 } 'already exists'
    Assert-Throws { & $runner @options -Label invalid -Profile G1 -HeapCount 4 -Gc Workstation } 'Unsupported'
    Assert-Throws { & $runner @options -Label invalid -Scale -1 } 'validate'
    Assert-Throws { & $runner @options -Label invalid -ManagedLimitMiB 513 } 'validate'
    & $runner @options -Label g1 -Profile G1 -Param 36 -Scale 100000 -Seed 7 -HeapCount 2 -Policy Live
    & $runner @options -Label l1 -Profile L1 -Param 36 -Scale 100000 -Seed 7 -ManagedLimitMiB 256 -Mode Histogram -Policy Live
    & $runner @options -Label s1 -Profile S1 -Param 33 -DurationSeconds 900 -Policy Live
    & $runner @options -Label w9 -Param 33 -Scale 128 -Shape high -DurationSeconds 10 -Policy Live -Seed 7
    & $runner @options -Label w10 -Param 34 -DurationSeconds 10 -Policy Live -Seed 7
    function Invoke-Failed { return @{ ExitCode = 17 } }
    & {
        Set-Alias Invoke-Workload Invoke-Failed
        Assert-Throws { & $runner @options -Label interrupted } 'exited with 17'
        Assert ((Read-Result interrupted).Validity -eq 'interrupted') 'Archived process failure'
    }
    $g1 = Read-Result g1
    $l1 = Read-Result l1
    Assert (!$g1.Runs[0].Issues.Count -and !$l1.Runs[0].Issues.Count) 'Effective settings'
    Assert ($g1.Runs[0].CompletedDumps -eq 0 -and $g1.Runs[0].Diagnostics[0].gcNumber -eq 1) 'Zero dump'
    Assert ($l1.Runs[0].Dumps[0].HeapBytes -eq 1234 -and $l1.Runs[0].WallTimeMs -eq 125.125) 'Histogram and fixed work'
    $fixed = @(Read-Markers "$root/g1/run-01/stdout.log" 'RC_WORKLOAD ')
    $fixed[1].elapsedMs = 0.0125
    Assert ((Get-FixedBatch $fixed $g1.Configuration).elapsedMs -eq 0.0125) 'Sub-millisecond batch'
    $fixed[1].variant = 'other'
    Assert (!(Get-FixedBatch $fixed $g1.Configuration)) 'Mismatched fixed shape'
    $fixed[1].variant = 'cache'
    $fixed[1].event = 'stop'
    Assert (!(Get-FixedBatch $fixed $g1.Configuration)) 'Stop cannot stand in for a batch'
    Assert ((Import-Csv "$root/g1/results.csv").CompletedDumps -eq '0') 'Preserved zero-dump window'
    Assert ((Read-Result s1).Configuration.RunCount -eq 1) 'S1 process count'
    foreach ($name in 'w9', 'w10', 's1')
    {
        $stream = (Read-Result $name).Runs[0]
        Assert (!$stream.Issues.Count -and $stream.CompletedEpisodes -eq 2 -and $stream.InterruptedEpisodes -eq 1) "$name episodes"
        Assert ($null -eq $stream.WallTimeMs -and $null -eq $stream.CpuMsPerWorkUnit -and
            $null -eq $stream.ThroughputPerSecond -and $stream.WindowElapsedMs -gt 0) "$name is not a fixed batch"
    }
    $g1.Configuration.HeapCount = 4
    Assert ((Get-WorkEvidence "$root/g1/run-01" $g1.Configuration).Issues -contains 'heap-count-unverified-or-collapsed') 'Collapsed GC'
    $l1.Configuration.ManagedLimitBytes = 512MB
    Assert ((Get-WorkEvidence "$root/l1/run-01" $l1.Configuration).Issues -contains 'managed-limit-unverified') 'Wrong limit'
}

& {
    $s1 = (Read-Result s1).Configuration
    $s1.DurationSeconds = 14400
    $s1.WarmupSeconds = 1
    $fixture = "$root/stream.log"
    New-StreamLines $s1 48 4 14401000 | Set-Content $fixture
    $markers = @(Read-Markers $fixture 'RC_WORKLOAD ')
    $window = Get-StreamWindow $markers $s1
    Assert ($window.CompletedEpisodes -eq 48 -and $window.InterruptedEpisodes -eq 1) 'Four hours plus warm-up'
    $markers[-3].elapsedMs--
    Assert (!(Get-StreamWindow $markers $s1)) 'Setup or delayed stop cannot supply missing time'
    $markers[-3].elapsedMs++
    $markers[-3].details.tick = 1201
    Assert (!(Get-StreamWindow $markers $s1)) 'Bad interrupted tick'

    $w10 = (Read-Result w10).Configuration
    foreach ($mutate in @(
        { $m[0].param = 33 }, { $m[1].seed = 8 }, { $m[1].scale = 129 },
        { $m[2].profile = 'L1' }, { $m[-1].variant = 'Leak' }, { $m[1].details.phase = 'burst' },
        { $m[2].details.cycle++ }, { $m[2].details.scheduledMs++ }, { $m[2].event = 'episodeInterrupted' },
        { $m[3].elapsedMs-- }, { $m[4].workUnits-- }, { $m[-2].event = 'workEnd' },
        { $m[-1].details.handles++ }, { $m[-1].details.workers++ }, { $m[-1].event = 'stop' }
    ))
    {
        $m = @(Read-Markers "$root/w10/run-01/stdout.log" 'RC_WORKLOAD ')
        & $mutate
        Assert (!(Get-StreamWindow $m $w10)) "Invalid W10 markers: $mutate"
    }
    $m = @(Read-Markers "$root/w10/run-01/stdout.log" 'RC_WORKLOAD ')
    Assert (!(Get-StreamWindow $m[0..6] $w10)) 'Missing stop and cleanup'
    $w10.Profile = 'L1'
    $w10.ManagedLimitBytes = 0
    $dir = (New-Item -ItemType Directory -Path "$root/no-limit/logs").Parent.FullName
    New-StreamLines $w10 2 8 10000 | Set-Content "$dir/stdout.log"
    $evidence = Get-WorkEvidence $dir $w10
    Assert ($evidence.Issues -contains 'managed-limit-unverified' -and $evidence.CompletedEpisodes -eq 2) 'Absent L1 settings'
}
$sample = [pscustomobject]@{ TotalProcessorTime = [timespan]::FromSeconds(1); PrivateMemorySize64 = 5; WorkingSet64 = 6 }
1..4 | ForEach-Object { $null = Write-Checkpoint $root $_ ($_ * 3600000) $sample }
Assert ((Get-Content "$root/hour-4.json" -Raw | ConvertFrom-Json).CpuTimeMs -eq 1000) 'Hourly checkpoint'
Assert-Throws { Write-Checkpoint $root 4 14400000 $sample } 'exists'
'RC_WORKLOAD {bad-json}' | Set-Content -LiteralPath "$root/malformed.log"
Assert-Throws { Read-Markers "$root/malformed.log" 'RC_WORKLOAD ' } 'json'

# Independent, offline traces. These are never written to the host gate.
$id = 'a' * 32
$suffix = "W12-100000-G1_Server_On_2_0_50_Live_Walk-7-$id"
$trace = @()
foreach ($event in 'requested', 'notice-delivered', 'notice-accepted', 'blocking', 'draining', 'exclusive')
{
    $trace += @{ event = $event }
}
$trace[0] += @{ order = @('P', 'C', 'B0'); seed = 7; maxExternalPercent = 5; maxPagesPerSecond = 10 }
foreach ($variant in $trace[0].order)
{
    $label = "rc-m1-$variant-$suffix"
    $null = New-Item -ItemType Directory -Path "$root/$label"
    $row = Read-Result g1
    $row.Label = $label
    $row.GateLabel = "rc-m0-$variant-$suffix"
    $row.ReservationId = $id
    $row.Validity = 'pending-release'
    $row.Runs[0].WallTimeMs = @{ P = 110; C = 100; B0 = 125 }[$variant]
    $row.Runs[0].Markers[1].elapsedMs = $row.Runs[0].WallTimeMs
    $row | ConvertTo-Json -Depth 12 | Set-Content "$root/$label/results.json"
    foreach ($event in 'cooling', 'launch-requested', 'launch') { $trace += @{ event = $event; label = $row.GateLabel } }
    $trace += @{ event = 'sample'; phase = 'running'; variant = $variant; ac = $true; activity = $false
        externalPercent = 2; frequencyPercent = 100; pagesPerSecond = 0; plan = 'balanced'; treeCpuMs = 1; freeMiB = 4096 }
    $trace += @{ event = 'finished'; label = $row.GateLabel }
}
$trace += @{ event = 'released'; result = 'complete'; samples = 3; observerWallMs = 8; wrapperCpuMs = 9 }
$utc = [datetimeoffset]::Parse('2025-01-01T00:00:00Z')
foreach ($entry in $trace)
{
    $utc = $utc.AddSeconds($(if ($entry.event -in 'cooling', 'notice-delivered') { 600 } else { 1 }))
    $entry.utc = $utc.ToString('o')
    $entry.block = $id
}
$base = "rc-m1-B0-$suffix"
$candidate = "rc-m1-C-$suffix"
$previous = "rc-m1-P-$suffix"
function Get-SyntheticTrace { $trace }
Assert-Reservation $trace[0..7] $id "rc-m0-P-$suffix" 7 -Launching
Assert-Throws { Assert-Reservation $trace $id "rc-m0-P-$suffix" 7 -Launching } 'permission'
& {
    # Simulate only the M1 entry point with an offline trace, inert binaries
    # and a fake child. There is no host reservation or access to its files.
    function Get-LaunchTrace { $trace[0..8] }
    Set-Alias Read-Reservation Get-LaunchTrace
    Set-Alias Invoke-Workload Invoke-Synthetic
    $launchRoot = Join-Path $root 'driver'
    & $runner -OutputRoot $launchRoot -ApplicationPath $app -BinaryPath $binary -Variant P -Label "rc-m0-P-$suffix" `
        -BlockId $id -Workload W12 -Scale 100000 -Profile G1_Server_On_2_0_50_Live_Walk -Seed 7 -DurationSeconds 50 -WarmupSeconds 1
    $launched = Get-Content "$launchRoot/$previous/results.json" -Raw | ConvertFrom-Json
    Assert ($launched.Validity -eq 'pending-release' -and $launched.Configuration.Param -eq 36 -and
        $launched.Configuration.Policy -eq 'Live' -and $launched.Configuration.HeapCount -eq 2) 'Gate profile binding'
    foreach ($case in @(
        @{ Workload = 'W1'; Encoded = 'same_1'; Shape = 'same-1' },
        @{ Workload = 'W3'; Encoded = 'closed_32_2'; Shape = 'closed-32-2' },
        @{ Workload = 'W8'; Encoded = 'ordered_64'; Shape = 'ordered-64' }
    ))
    {
        $profileId = "D_S_On_0_0_50_Live_Walk_$($case.Encoded)"
        $shapeGateLabel = "rc-m0-P-$($case.Workload)-128-$profileId-7-$id"
        function Get-LaunchTrace
        {
            $trace[0..5]
            foreach ($event in 'cooling', 'launch-requested') { @{ event = $event; block = $id; utc = $utc; label = $shapeGateLabel } }
        }
        $launch = {
            & $runner -OutputRoot $launchRoot -ApplicationPath $app -BinaryPath $binary -Variant P -Label $shapeGateLabel `
                -BlockId $id -Workload $case.Workload -Scale 128 -Profile $profileId -Seed 7 -DurationSeconds 50 -WarmupSeconds 1
        }
        if ($case.Workload -eq 'W8') { & $launch }
        else { Assert-Throws $launch 'fixed-work-unverified' }
        $shapeLabel = $shapeGateLabel.Replace('rc-m0-', 'rc-m1-')
        $shapeRow = Get-Content "$launchRoot/$shapeLabel/results.json" -Raw | ConvertFrom-Json
        Assert ($shapeRow.Configuration.Shape -ceq $case.Shape -and $shapeRow.Runs[0].Markers[0].variant -ceq $case.Shape) 'Shape decoding'
    }
}
& {
    Set-Alias Read-Reservation Get-SyntheticTrace
    & $compare $base $candidate -OutputRoot $root
    & $compare $previous $candidate -OutputRoot $root
    $comparisonPath = "$root/$candidate/comparison-vs-$base.json"
    $comparison = Get-Content $comparisonPath -Raw | ConvertFrom-Json
    Assert $comparison.Evidence.Valid "Rejected valid fixture: $($comparison.Evidence.Reason)"
    $wall = $comparison.Metrics | Where-Object Name -eq WallTime
    Assert ($wall.Delta -eq -25 -and $wall.PercentChange -eq -20) 'Paired injected delta, excluding queue/cooling'
    Assert ($comparison.Evidence.ObserverWallMs -eq 8 -and $null -eq $comparison.ValidationOverheadMs) 'Observer vs unavailable validation'
    Assert ($null -eq ($comparison.Metrics | Where-Object Name -eq PrivateMemory).Baseline) 'Null is not zero'
    Assert ($null -eq ($comparison.Metrics | Where-Object Name -eq CompletedDumps).PercentChange) 'Zero denominator'
    Assert-Throws { & $compare $base $candidate -OutputRoot $root } 'new HTML'
    $b = Read-Result $base
    $c = Read-Result $candidate
    $trace[-1].result = 'invalid'
    Assert (!(Get-PairEvidence $b $c $root).Valid) 'Interrupted'
    $trace[-1].result = 'complete'
    $trace[-3].activity = $true
    Assert (!(Get-PairEvidence $b $c $root).Valid) 'Activity'
    $trace[-3].activity = $false
    $trace[2].event = 'notice-missed'
    Assert (!(Get-PairEvidence $b $c $root).Valid) 'No permission'
    $trace[2].event = 'notice-accepted'
    $b.Configuration.Profile = 'L1'
    Assert (!(Get-PairEvidence $b $c $root).Valid) 'Mismatched profile'
    $b = Read-Result $base
    $b.ApplicationSha256 = '0' * 64
    Assert (!(Get-PairEvidence $b $c $root).Valid) 'Mismatched application'
    $b = Read-Result $base
    $c.ReservationId = 'b' * 32
    Assert (!(Get-PairEvidence $b $c $root).Valid) 'Spliced reservations'
}
& {
    $streamId = 'c' * 32
    $streamSuffix = "W9-128-Default_Server_On_0_0_10_Live_Walk_high-7-$streamId"
    $streamTrace = ($trace | ConvertTo-Json -Depth 8).Replace($suffix, $streamSuffix).Replace($id, $streamId) |
        ConvertFrom-Json -AsHashtable -DateKind String
    function Get-StreamTrace { $streamTrace }
    Set-Alias Read-Reservation Get-StreamTrace
    foreach ($variant in 'B0', 'P', 'C')
    {
        $row = Read-Result w9
        $row.ReservationId = $streamId
        $row.Label = "rc-m1-$variant-$streamSuffix"
        $row.GateLabel = "rc-m0-$variant-$streamSuffix"
        $row.Validity = 'pending-release'
        if ($variant -ne 'C')
        {
            $run = $row.Runs[0]
            $run.WorkUnits = 640
            $run.WindowElapsedMs = 10000
            $run.Markers[-3].details.tick = 8
            foreach ($m in $run.Markers[-3..-1]) { $m.workUnits = 640; $m.elapsedMs = 10000 }
        }
        $folder = New-Item -ItemType Directory -Path "$root/$($row.Label)"
        $row | ConvertTo-Json -Depth 12 | Set-Content "$folder/results.json"
    }
    $b = "rc-m1-B0-$streamSuffix"
    $c = "rc-m1-C-$streamSuffix"
    & $compare $b $c -OutputRoot $root
    $pair = Get-Content "$root/$c/comparison-vs-$b.json" -Raw | ConvertFrom-Json
    Assert $pair.Evidence.Valid "Timed work may differ: $($pair.Evidence.Reason)"
    Assert (($pair.Metrics | Where-Object Name -eq WorkUnits).Delta -eq 16 -and
        $null -eq ($pair.Metrics | Where-Object Name -eq WallTime).Delta) 'Timed work is not fixed wall time'
    $control = Read-Result $b
    $control.Configuration.DurationSeconds = 9
    Assert (!(Get-PairEvidence $control (Read-Result $c) $root).Valid) 'Mismatched horizon'
    $streamTrace[-3].activity = $true
    Assert (!(Get-PairEvidence (Read-Result $b) (Read-Result $c) $root).Valid) 'Contaminated stream'
}
foreach ($label in 'oldA', 'oldB')
{
    $null = New-Item -ItemType Directory -Path "$root/$label"
    @{ Label = $label; SchemaVersion = 4; Runs = @(@{ WallTimeMs = 50000; Dumps = @() }) } |
        ConvertTo-Json -Depth 5 | Set-Content "$root/$label/results.json"
}
& "$PSHOME/pwsh.exe" -NoProfile -NonInteractive -File $compare oldA oldB -OutputRoot $root
Assert ($LASTEXITCODE -eq 0) 'CLI schema 4 comparison'
& $compare g1 l1 -OutputRoot $root
& $compare g1 interrupted -OutputRoot $root
Assert (!(Get-Content "$root/interrupted/comparison-vs-g1.json" -Raw | ConvertFrom-Json).Evidence.Valid) 'Failed process'
Assert (!(Get-Content "$root/oldB/comparison-vs-oldA.json" -Raw | ConvertFrom-Json).Evidence.Valid) 'Legacy descriptive only'
Assert (!(Get-Content "$root/l1/comparison-vs-g1.json" -Raw | ConvertFrom-Json).Evidence.Valid) 'Exploratory'
Write-Host 'Synthetic reference-chain measurement checks passed.'
