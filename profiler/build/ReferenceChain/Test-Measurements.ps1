#requires -Version 7.5
param([Parameter(Mandatory)] [string] $Scratch)

Set-StrictMode -Version Latest
$ErrorActionPreference = 'Stop'
. "$PSScriptRoot/Workload.ps1"
. "$PSScriptRoot/Pairing.ps1"
. "$PSScriptRoot/Producers.ps1"
. "$PSScriptRoot/MeasurementFixtures.ps1"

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
foreach ($script in 'run', 'compare', 'Workload', 'Pairing', 'Producers', 'MeasurementFixtures', 'Test-Measurements', 'Test-Producer')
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
Assert-Throws { & $runner @options -Label unsupported -Profile S1 -DurationSeconds 900 -Param 33 } 'Missing producer preflight'
Assert-Throws { & $runner @options -Label incompatible -Param 36 -Prepare } 'Missing native diagnostic capability'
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
    $names = 'COMPlus_GCHeapHardLimit', 'DOTNET_GCHeapHardLimitPercent', 'DOTNET_GCHeapCount', 'DD_INTERNAL_PROFILING_TEST_HEAPSNAPSHOT_INTERVAL',
        'DD_INTERNAL_PROFILING_HEAPSNAPSHOT_INTERVAL',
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
        $control.Mode = 'Walk'
        $live = New-WorkloadStartInfo $app $control @{ DD_INTERNAL_USE_DEVELOPMENT_CONFIGURATION = 'true' } $root
        Assert ($live.Environment['DD_INTERNAL_USE_DEVELOPMENT_CONFIGURATION'] -eq 'false' -and
            !$live.Environment.ContainsKey('DD_INTERNAL_PROFILING_TEST_HEAPSNAPSHOT_INTERVAL') -and
            !$live.Environment.ContainsKey('DD_INTERNAL_PROFILING_HEAPSNAPSHOT_INTERVAL')) 'Production five-minute default'
        $pinned = New-CleanStartInfo "$PSHOME/pwsh.exe"
        foreach ($name in $names) { Assert (!$pinned.Environment.ContainsKey($name)) "Pinned environment inherited $name" }
        $scriptPath = Join-Path $root 'check-pinned.ps1'
        @'
param($Label, $OutputRoot)
if ($env:DOTNET_GCHeapCount -or $env:COMPlus_GCHeapHardLimit -or $env:DOTNET_GCHeapHardLimitPercent -or
    $env:DD_INTERNAL_PROFILING_TEST_HEAPSNAPSHOT_INTERVAL -or $env:REFERENCE_CHAIN_SCALE) { exit 1 }
[IO.File]::WriteAllText((Join-Path $OutputRoot $Label), [string]$PID)
'@ | Set-Content $scriptPath
        Invoke-PinnedRunner $scriptPath 'pinned-process' $root
        Assert ((Get-Content "$root/pinned-process") -ne $PID -and $env:DOTNET_GCHeapCount -eq '123') 'Separate pinned child'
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
            if ($Settings.Controls) { $batch.elapsedMs = @{ Disabled = 100; Histogram = 115; Walk = 110 }[$Settings.Mode] }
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
    $vars = @{ DD_INTERNAL_PROFILING_HEAPSNAPSHOT_SKIP_TRAVERSAL = $StartInfo.Environment['DD_INTERNAL_PROFILING_HEAPSNAPSHOT_SKIP_TRAVERSAL'] }
    if ($Settings.Policy -eq 'Forced' -and $Settings.Mode -ne 'Disabled')
    {
        $vars.DD_INTERNAL_PROFILING_HEAPSNAPSHOT_MEMORY_PRESSURE_THRESHOLD = '0'
    }
    @{ systemInfo = @{
        'Environment Variables' = $vars
        'Environment Overrides' = @{ DD_PROFILING_HEAPSNAPSHOT_ENABLED = $StartInfo.Environment['DD_PROFILING_HEAPSNAPSHOT_ENABLED'] }
    } } | ConvertTo-Json -Depth 5 | Set-Content "$Directory/pprof/metadata-test.json"
    if ($Settings.Mode -eq 'Histogram') { Assert ($vars.DD_INTERNAL_PROFILING_HEAPSNAPSHOT_SKIP_TRAVERSAL -eq '1') 'Histogram' }
    $count = if ($Settings.Mode -eq 'Disabled') { 0 } elseif ($Settings.Policy -eq 'Forced') { 3 }
        elseif ($Settings.Mode -eq 'Histogram') { 1 } else { 0 }
    New-DiagnosticLines $Settings.Mode $count | Set-Content -LiteralPath $log
    return [ordered]@{
        ProcessElapsedMs = 1000 * ($Settings.DurationSeconds + $Settings.WarmupSeconds + 1)
        StartedUtc = $null; FinishedUtc = $null; CpuTimeMs = 45; AverageCpuPercent = 0.005
        ExitCode = 0; Affinity = 15; Checkpoints = @()
    }
}
function Read-Result($Label)
{
    Get-Content -LiteralPath "$root/$Label/results.json" -Raw | ConvertFrom-Json -DateKind String
}

# Exercise real producer selection, replacing only the child.
& {
    Set-Alias Invoke-Workload Invoke-Synthetic
    foreach ($paramNumber in 25, 31, 37, 39)
    {
        $label = "descriptive-$paramNumber"
        & $runner @options -Label $label -Param $paramNumber
        $row = Read-Result $label
        Assert ($row.Validity -eq 'exploratory' -and $null -eq $row.ProducerId -and
            $row.Runs[0].Issues -contains 'fixed-work-unverified' -and $null -eq $row.Runs[0].WallTimeMs) $label
        Assert ($row.Runs[0].Markers[0].param -eq $paramNumber) 'Wrong exploratory workload'
    }
    Assert-Throws { & $runner @options -Label prepareGraph -Param 25 -Prepare } 'No fixed batch'
}

# The offline runner case uses inert files, not the external smoke fixture.
function Get-FixtureProducer { 'synthetic' }
& {
    Set-Alias Assert-Producers Get-FixtureProducer
    Set-Alias Invoke-Workload Invoke-Synthetic
    & $runner @options -Label w0
    $w0 = Read-Result w0
    Assert ($w0.SchemaVersion -eq 5 -and $w0.Validity -eq 'exploratory' -and !$w0.Runs[0].WallTimeMs) 'Timeout is not work'
    Assert ($w0.ApplicationSha256 -ne $w0.ProcessSha256) 'Apphost and managed assembly differ'
    Assert-Throws { & $runner @options -Label w0 } 'already exists'
    Assert-Throws { & $runner @options -Label invalid -Profile G1 -HeapCount 4 -Gc Workstation } 'Unsupported'
    Assert-Throws { & $runner @options -Label invalid -Scale -1 } 'validate'
    Assert-Throws { & $runner @options -Label invalid -ManagedLimitMiB 513 } 'validate'
    & $runner @options -Label g1 -Profile G1 -Param 36 -Scale 100000 -Seed 7 -Policy Live
    & $runner @options -Label l1 -Profile L1 -Param 36 -Scale 100000 -Seed 7 -ManagedLimitMiB 256 -Mode Histogram -Policy Live
    & $runner @options -Label s1 -Profile S1 -Param 33 -DurationSeconds 900 -Policy Live
    & $runner @options -Label w9 -Param 33 -Scale 128 -Shape high -DurationSeconds 10 -Policy Live -Seed 7
    & $runner @options -Label w10 -Param 34 -DurationSeconds 10 -Policy Live -Seed 7
    foreach ($mode in 'Disabled', 'Histogram', 'Walk')
    {
        & $runner @options -Label "forced-$mode" -Param 36 -Scale 100000 -Seed 7 -Mode $mode
    }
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
    Assert (!$l1.Runs[0].Dumps[0].PSObject.Properties['TraversalDurationMs']) 'Histogram has no traversal duration'
    function Invoke-WrongHistogram($StartInfo, $Settings, $Directory)
    {
        $result = Invoke-Synthetic $StartInfo $Settings $Directory
        New-DumpLines Walk 1 | Add-Content "$Directory/logs/DD-DotNet-Profiler-Native-Samples.Computer01-fixture.log"
        return $result
    }
    & {
        Set-Alias Invoke-Workload Invoke-WrongHistogram
        Assert-Throws { & $runner @options -Label wrongHistogram -Param 36 -Mode Histogram } 'nonzero traversal'
    }
    function Invoke-Unverified($StartInfo, $Settings, $Directory)
    {
        $result = Invoke-Synthetic $StartInfo $Settings $Directory
        $log = "$Directory/logs/DD-DotNet-Profiler-Native-Samples.Computer01-fixture.log"
        switch ($problem)
        {
            'inactive' { 'Profiler loaded' | Set-Content $log }
            'failed' { 'Failed to start event pipe session with hr=0x80004005 for heap snapshot.' | Add-Content $log }
            'attempt' { 'RC_DIAGNOSTIC {"event":"sessionStart","dumpId":2}' | Add-Content $log }
            'dropped' { 'RC_DIAGNOSTIC {"event":"dropped","records":1}' | Add-Content $log }
            'missingDecision' { 'RC_DIAGNOSTIC {"event":"gcEnd","gcNumber":2}' | Add-Content $log }
            'duplicateDecision' {
                'RC_DIAGNOSTIC {"event":"gcEnd","gcNumber":2}',
                'RC_DIAGNOSTIC {"event":"decision","decision":"pressure","gcNumber":1}' | Add-Content $log
            }
            'wrongMode' { New-DiagnosticLines Disabled 0 | Set-Content $log }
            'badTimer' { $result.ProcessElapsedMs = 100 }
        }
        return $result
    }
    & {
        Set-Alias Invoke-Workload Invoke-Unverified
        foreach ($problem in 'inactive', 'failed', 'attempt', 'dropped', 'missingDecision', 'duplicateDecision', 'wrongMode', 'badTimer')
        {
            & $runner @options -Label $problem -Param 36 -Policy Live
            $run = (Read-Result $problem).Runs[0]
            if ($problem -eq 'badTimer')
            {
                Assert ($null -eq $run.WallTimeMs -and $null -eq $run.ThroughputPerSecond) 'Impossible timer retained'
            }
            else
            {
                Assert ($null -eq $run.CompletedDumps -and $run.Issues -contains 'snapshot-monitoring-unverified') "False zero: $problem"
            }
        }
    }
    $fixed = @(Read-Markers "$root/g1/run-01/stdout.log" 'RC_WORKLOAD ')
    Assert (!(Get-FixedBatch $fixed $g1.Configuration 100)) 'Fixed batch longer than process'
    $fixed[1].elapsedMs = 0.0125
    Assert ((Get-FixedBatch $fixed $g1.Configuration 51000).elapsedMs -eq 0.0125) 'Sub-millisecond batch'
    $fixed[1].variant = 'other'
    Assert (!(Get-FixedBatch $fixed $g1.Configuration 51000)) 'Mismatched fixed shape'
    $fixed[1].variant = 'cache'
    $fixed[1].event = 'stop'
    Assert (!(Get-FixedBatch $fixed $g1.Configuration 51000)) 'Stop cannot stand in for a batch'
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
    Assert ((Get-WorkEvidence "$root/g1/run-01" $g1.Configuration 51000).Issues -contains 'heap-count-unverified-or-collapsed') 'Collapsed GC'
    $l1.Configuration.ManagedLimitBytes = 512MB
    Assert ((Get-WorkEvidence "$root/l1/run-01" $l1.Configuration 51000).Issues -contains 'managed-limit-unverified') 'Wrong limit'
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
& {
    $directory = (New-Item -ItemType Directory -Path "$root/final-poll").FullName
    $s1 = @{ Profile = 'S1'; WarmupSeconds = 1 }
    $start = [datetime]::UtcNow
    $child = [pscustomobject]@{
        StartTime = $start; ExitTime = $start.AddMilliseconds(14400999)
        TotalProcessorTime = [timespan]::FromSeconds(12)
    }
    Assert (!(Write-FinalCheckpoint $directory $s1 @(1,2,3) 14401200 $child)) 'Delayed poll after early exit'
    $child.ExitTime = $start.AddMilliseconds(14401100)
    Assert (!(Write-FinalCheckpoint $directory $s1 @(1,2) 14401200 $child)) 'Cannot backfill missing hours'
    Assert (!(Write-FinalCheckpoint $directory $s1 @(1,2,3) 14400999 $child)) 'Warm-up excluded from work'
    $final = Write-FinalCheckpoint $directory $s1 @(1,2,3) 14401200 $child
    Assert ($final.Hour -eq 4 -and $final.ProcessElapsedMs -eq 14401100) 'Exit during the last poll'
    $saved = Get-Content "$directory/hour-4.json" -Raw | ConvertFrom-Json
    Assert ($saved.CpuTimeMs -eq 12000 -and $null -eq $saved.PrivateBytes -and
        $null -eq $saved.WorkingSetBytes) 'No memory sample after exit'
    Assert (!(Write-FinalCheckpoint $directory $s1 @(1,2,3,4) 14401200 $child)) 'No duplicate checkpoint'
}
'RC_WORKLOAD {bad-json}' | Set-Content -LiteralPath "$root/malformed.log"
Assert-Throws { Read-Markers "$root/malformed.log" 'RC_WORKLOAD ' } 'json'

# Independent, offline traces. These are never written to the host gate.
function Assert-InvalidPeer($Baseline, $Candidate, $Labels, $Modify, $Reason)
{
    # Give each negative case its own copy. Never rewrite the valid inputs.
    $copyRoot = (New-Item -ItemType Directory -Path (Join-Path $root ([guid]::NewGuid().ToString('N')))).FullName
    foreach ($name in $Labels)
    {
        $folder = New-Item -ItemType Directory -Path "$copyRoot/$name"
        $peer = Read-Result $name
        if ($name -eq $Candidate) { & $Modify $peer }
        $peer | ConvertTo-Json -Depth 16 | Out-File -LiteralPath "$folder/results.json" -NoClobber
    }
    $before = Get-Content "$copyRoot/$Baseline/results.json" -Raw | ConvertFrom-Json -DateKind String
    $after = Get-Content "$copyRoot/$Candidate/results.json" -Raw | ConvertFrom-Json -DateKind String
    $check = Get-PairEvidence $before $after $copyRoot
    Assert (!$check.Valid -and $check.Reason -match $Reason) "Expected $Reason, got $($check.Reason)"
}

$id = 'a' * 32
$suffix = "W12-100000-G1_Server_On_0_0_50_Live_Walk-7-$id"
$trace = @(New-TestTrace $id $suffix @('P', 'C', 'B0', 'B0m') 50)
$launchEvents = @($trace | Where-Object event -ne sample)
foreach ($variant in $trace[0].order)
{
    $label = "rc-m1-$variant-$suffix"
    $null = New-Item -ItemType Directory -Path "$root/$label"
    $row = Read-Result g1
    $row.Label = $label
    $row.GateLabel = "rc-m0-$variant-$suffix"
    $row.ReservationId = $id
    $row.Validity = 'pending-release'
    $row.Runs[0].WallTimeMs = @{ P = 110; C = 100; B0 = 125; B0m = 130 }[$variant]
    $row.Runs[0].Markers[1].elapsedMs = $row.Runs[0].WallTimeMs
    Set-ChildTimes $row $trace
    $row | ConvertTo-Json -Depth 12 | Set-Content "$root/$label/results.json"
}
$base = "rc-m1-B0-$suffix"
$candidate = "rc-m1-C-$suffix"
$previous = "rc-m1-P-$suffix"
function Get-SyntheticTrace { $trace }
Assert-Reservation $launchEvents[0..7] $id "rc-m0-P-$suffix" 7 -Launching
Assert-Throws { Assert-Reservation $trace $id "rc-m0-P-$suffix" 7 -Launching } 'permission'
& {
    $reservation = "rc-m0-P-W1-128-D_S_On_0_0_50_Live_Walk-7-$id"
    function Get-GraphTrace
    {
        $trace[0..5]
        foreach ($event in 'cooling', 'launch-requested') { @{ event = $event; block = $id; utc = $trace[5].utc; label = $reservation } }
    }
    Set-Alias Read-Reservation Get-GraphTrace
    Set-Alias Invoke-Workload Invoke-Synthetic
    Assert-Throws {
        & $runner @options -Variant P -Label $reservation -BlockId $id -Workload W1 -Scale 128 `
            -Profile D_S_On_0_0_50_Live_Walk -Seed 7 -DurationSeconds 50 -WarmupSeconds 1
    } 'No fixed batch'
}
& {
    # Simulate only the M1 entry point with an offline trace, inert binaries
    # and a fake child. There is no host reservation or access to its files.
    function Get-LaunchTrace { $launchEvents[0..8] }
    Set-Alias Assert-Producers Get-FixtureProducer
    Set-Alias Read-Reservation Get-LaunchTrace
    Set-Alias Invoke-Workload Invoke-Synthetic
    $launchRoot = Join-Path $root 'driver'
    & $runner -OutputRoot $launchRoot -ApplicationPath $app -BinaryPath $binary -Variant P -Label "rc-m0-P-$suffix" `
        -BlockId $id -Workload W12 -Scale 100000 -Profile G1_Server_On_0_0_50_Live_Walk -Seed 7 -DurationSeconds 50 -WarmupSeconds 1
    $launched = Get-Content "$launchRoot/$previous/results.json" -Raw | ConvertFrom-Json
    Assert ($launched.Validity -eq 'pending-release' -and $launched.Configuration.Param -eq 36 -and
        $launched.Configuration.Policy -eq 'Live' -and $launched.Configuration.HeapCount -eq 0 -and
        $launched.Runs[0].EffectiveHeapCount -eq 2) 'Gate profile binding'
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
            foreach ($event in 'cooling', 'launch-requested') { @{ event = $event; block = $id; utc = $trace[5].utc; label = $shapeGateLabel } }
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
    $matched = "rc-m1-B0m-$suffix"
    & $compare $base $matched -OutputRoot $root
    $overhead = Get-Content "$root/$matched/comparison-vs-$base.json" -Raw | ConvertFrom-Json
    Assert ($overhead.Evidence.Valid -and ($overhead.Metrics | Where-Object Name -eq WallTime).Delta -eq 5) 'B0m overhead'
    $all = @($base, $matched, $previous, $candidate)
    Assert-InvalidPeer $base $candidate $all {
        param($r)
        $r.Runs[0].HeapObservations[0].heapCount = 4
        $r.Runs[0].Diagnostics[0].heapCount = 4
        $r.Runs[0].EffectiveHeapCount = 4
    } 'effective heap counts'
    Assert-InvalidPeer $base $candidate $all { param($r) $r.Runs[0].HeapObservations = @() } 'effective heap counts'
    Assert-InvalidPeer $base $candidate $all {
        param($r)
        $r.Runs[0].HeapObservations += @{ event = 'heapHistory'; heapCount = 4 }
    } 'effective heap counts'
    Assert-InvalidPeer $base $candidate $all {
        param($r)
        $r.Runs[0].WallTimeMs = 500000
        foreach ($marker in $r.Runs[0].Markers[1..3]) { $marker.elapsedMs = 500000 }
    } 'fixed work'
    Assert-InvalidPeer $base $candidate $all { param($r) $r.Runs[0].Diagnostics = @() } 'snapshot monitoring'
    Assert-InvalidPeer $base $candidate $all {
        param($r)
        $r.Runs[0].Diagnostics += @{ event = 'gcEnd'; gcNumber = 2 }
    } 'snapshot monitoring'
    $comparisonPath = "$root/$candidate/comparison-vs-$base.json"
    $comparison = Get-Content $comparisonPath -Raw | ConvertFrom-Json
    Assert $comparison.Evidence.Valid "Rejected valid fixture: $($comparison.Evidence.Reason)"
    $wall = $comparison.Metrics | Where-Object Name -eq WallTime
    Assert ($wall.Delta -eq -25 -and $wall.PercentChange -eq -20) 'Paired injected delta, excluding queue/cooling'
    Assert ($comparison.Evidence.ObserverWallMs -eq 8 -and $null -eq $comparison.ValidationOverheadMs) 'Observer vs unavailable validation'
    Assert ($null -eq ($comparison.Metrics | Where-Object Name -eq PrivateMemory).Baseline) 'Null is not zero'
    Assert ($null -eq ($comparison.Metrics | Where-Object Name -eq CompletedDumps).PercentChange) 'Zero denominator'
    Assert-Throws { & $compare $base $candidate -OutputRoot $root } 'new HTML'
    foreach ($path in 'report', 'report.txt', 'report.json')
    {
        Assert-Throws { & $compare $base $candidate -OutputRoot $root -OutputPath "$root/$path" } 'new HTML'
    }
    & $compare $base $candidate -OutputRoot $root -OutputPath "$root/report.HTML"
    Assert ((Test-Path "$root/report.HTML") -and (Test-Path "$root/report.json")) 'Case-insensitive HTML extension'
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
    foreach ($change in @(
        { $copy[4].utc = 'invalid' }, { $copy[5].utc = $copy[1].utc },
        { $copy[-3].variant = 'P' }, { $copy[-3].phase = 'cooling' },
        { $copy[-3].utc = $copy[-6].utc }, { $copy[0].maxGapSeconds = 10 }
    ))
    {
        $copy = $trace | ConvertTo-Json -Depth 5 | ConvertFrom-Json -AsHashtable -DateKind String
        & $change
        Assert-Throws { Assert-Reservation $copy $id $b.GateLabel 7 } 'timestamp|monitoring|sample|sampling'
    }
    $sparse = @($trace | Where-Object { $_.event -ne 'sample' -or $_.phase -eq 'cooling' -or $_.variant -ne 'P' })
    $sparse[0] = $trace[0].Clone()
    $sparse[-1] = $trace[-1].Clone()
    $sparse[-1].samples = @($sparse | Where-Object event -eq sample).Count
    Assert-Throws { Assert-Reservation $sparse $id $b.GateLabel 7 } 'coverage'
    $windows = Assert-Reservation $trace $id $b.GateLabel 7
    # The child can start between launch-requested and launch. Running
    # samples must still follow launch, and the request is a hard lower bound.
    $delayed = $trace | ConvertTo-Json -Depth 5 | ConvertFrom-Json -AsHashtable -DateKind String
    $launch = $delayed | Where-Object { $_.event -eq 'launch' -and $_.label -eq $b.GateLabel }
    $requestTime = Get-UtcInstant $launch.utc
    $launch.utc = $requestTime.AddMilliseconds(500).ToString('o')
    $window = (Assert-Reservation $delayed $id $b.GateLabel 7).B0
    $early = (Read-Result $base).Runs[0]
    $early.StartedUtc = $requestTime.AddMilliseconds(250).ToString('o')
    $early.FinishedUtc = $requestTime.AddMilliseconds(250 + $early.ProcessElapsedMs).ToString('o')
    Assert-ChildInterval $early $window
    $early.StartedUtc = $requestTime.AddMilliseconds(-1).ToString('o')
    Assert-Throws { Assert-ChildInterval $early $window } 'lifetime'
    $badTime = (Read-Result $base).Runs[0]
    $badTime.ProcessElapsedMs = 900000
    Assert-Throws { Assert-ChildInterval $badTime $windows.B0 } 'lifetime'
    $badTime.ProcessElapsedMs = 51000
    Assert-Throws { Assert-ChildInterval $badTime $windows.P } 'lifetime'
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
    $streamTrace = @(New-TestTrace $streamId $streamSuffix @('P', 'C', 'B0') 10)
    function Get-StreamTrace { $streamTrace }
    Set-Alias Read-Reservation Get-StreamTrace
    foreach ($variant in 'B0', 'P', 'C')
    {
        $row = Read-Result w9
        $row.ReservationId = $streamId
        $row.Label = "rc-m1-$variant-$streamSuffix"
        $row.GateLabel = "rc-m0-$variant-$streamSuffix"
        $row.Validity = 'pending-release'
        Set-ChildTimes $row $streamTrace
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
& {
    $controlId = 'd' * 32
    $controlSuffix = "W12-100000-Default_Server_On_0_0_50_Forced_Controls-7-$controlId"
    $controlTrace = @(New-TestTrace $controlId $controlSuffix @('C', 'B0', 'P') 50)
    function Get-ControlTrace($Id, [switch] $PhasesOnly)
    {
        if (!$PhasesOnly) { return $controlTrace }
        foreach ($entry in $controlTrace)
        {
            if ($entry.event -ne 'sample') { $entry }
            if ($entry.event -eq 'launch' -and $entry.label -eq $currentLabel) { break }
        }
    }
    function Invoke-ControlChild($StartInfo, $Settings, $Directory)
    {
        $child = Invoke-Synthetic $StartInfo $Settings $Directory
        Set-ChildTimes @{ GateLabel = $currentLabel; Runs = @($child) } $controlTrace
        return $child
    }
    Set-Alias Read-Reservation Get-ControlTrace
    Set-Alias Assert-Producers Get-FixtureProducer
    Set-Alias Invoke-Workload Invoke-ControlChild
    $labels = @{}
    foreach ($variant in $controlTrace[0].order)
    {
        $mode = @{ B0 = 'Disabled'; P = 'Histogram'; C = 'Walk' }[$variant]
        $currentLabel = "rc-m0-$variant-$controlSuffix"
        & $runner @options -Variant $variant -Label $currentLabel -BlockId $controlId -Workload W12 `
            -Scale 100000 -Profile Default_Server_On_0_0_50_Forced_Controls -Seed 7 -DurationSeconds 50 -WarmupSeconds 1
        $labels[$variant] = "rc-m1-$variant-$controlSuffix"
        Assert ((Read-Result $labels[$variant]).Configuration.Mode -ceq $mode) "Cost control $variant"
    }
    foreach ($pair in @(@($labels.B0, $labels.P, 15), @($labels.P, $labels.C, -5)))
    {
        $from, $to, $expected = $pair
        & $compare $from $to -OutputRoot $root
        $result = Get-Content "$root/$to/comparison-vs-$from.json" -Raw | ConvertFrom-Json
        Assert ($result.Evidence.Valid -and ($result.Metrics | Where-Object Name -eq WallTime).Delta -eq $expected) "Control cost: $($result.Evidence.Reason)"
    }
    Assert-InvalidPeer $labels.P $labels.C $labels.Values { param($r) $r.Configuration.Mode = 'Disabled' } 'cost controls'
    Assert-InvalidPeer $labels.P $labels.C $labels.Values { param($r) $r.ProfilerSha256 = '0' * 64 } 'ProfilerSha256'
    Assert-InvalidPeer $labels.P $labels.C $labels.Values {
        param($r)
        $r.Runs[0].Dumps += $r.Runs[0].Dumps[2]
        $r.Runs[0].CompletedDumps = 4
        $r.Runs[0].Diagnostics = @(New-DiagnosticLines Walk 4 | Where-Object { $_.StartsWith('debug RC_DIAGNOSTIC ') } |
            ForEach-Object { $_.Substring(20) | ConvertFrom-Json })
    } 'forced output counts'
    Assert-InvalidPeer $labels.P $labels.C $labels.Values {
        param($r)
        ($r.Runs[0].Diagnostics | Where-Object event -eq sessionReturn)[0].hresult = -1
    } 'snapshot monitoring'
    foreach ($missing in 'cleanup', 'histogramExport', 'treeExport')
    {
        Assert-InvalidPeer $labels.P $labels.C $labels.Values {
            param($r)
            $r.Runs[0].Diagnostics = @($r.Runs[0].Diagnostics | Where-Object { $_.event -ne $missing -or $_.dumpId -ne 2 })
        } 'snapshot monitoring'
    }
    Assert-InvalidPeer $labels.B0 $labels.P $labels.Values {
        param($r)
        ($r.Runs[0].Diagnostics | Where-Object event -eq histogramExport)[0].exportStatus = 'pending'
    } 'snapshot monitoring'
    $walkRow = Get-Content "$root/$($labels.C)/results.json" -Raw | ConvertFrom-Json -AsHashtable -DateKind String
    $walkRun = $walkRow.Runs[0]
    $walkRun.Diagnostics = @($walkRun.Diagnostics | Where-Object event -ne cleanup) +
        @($walkRun.Diagnostics | Where-Object event -eq cleanup)
    Assert (Test-SnapshotWindow $walkRun $walkRow.Configuration) 'Exports may precede cleanup'
    foreach ($failure in @(
        { param($r) ($r.Runs[0].Diagnostics | Where-Object event -eq dumpEnd)[0].exportInvalid = $true },
        { param($r) ($r.Runs[0].Diagnostics | Where-Object event -eq histogramExport)[0].exportStatus = 'invalid' },
        { param($r) ($r.Runs[0].Diagnostics | Where-Object event -eq treeExport)[0].exportStatus = 'invalid' },
        { param($r) ($r.Runs[0].Diagnostics | Where-Object event -eq histogramExport)[0].exportSequence = 0 },
        { param($r) ($r.Runs[0].Diagnostics | Where-Object event -eq treeExport)[0].exportSequence++ },
        { param($r) ($r.Runs[0].Diagnostics | Where-Object event -eq treeExport)[0].histogramDumpId++ },
        { param($r) ($r.Runs[0].Diagnostics | Where-Object event -eq treeExport)[0].dumpId++ },
        { param($r) ($r.Runs[0].Diagnostics | Where-Object event -eq cleanup)[0].gcNumber++ },
        { param($r) $r.Runs[0].Diagnostics += ($r.Runs[0].Diagnostics | Where-Object event -eq cleanup)[0] },
        { param($r) ($r.Runs[0].Diagnostics | Where-Object event -eq cleanup)[0].complete = $false }
    ))
    {
        Assert-InvalidPeer $labels.P $labels.C $labels.Values $failure 'snapshot monitoring'
    }
}
foreach ($label in 'oldA', 'oldB')
{
    $null = New-Item -ItemType Directory -Path "$root/$label"
    New-LegacyFixture "$root/$label" $label
}
'{"runtimeOptions":{"configProperties":{}}}' | Set-Content "$root/control.json"
Assert (@(Get-PinnedSettings "$root/oldA" "$root/control.json").Count -eq 5) 'Pinned GC settings'
'{"runtimeOptions":{"configProperties":{"System.GC.HeapHardLimitPercent":20}}}' | Set-Content "$root/constrained.json"
Assert-Throws { Get-PinnedSettings "$root/oldA" "$root/constrained.json" } 'overrides heap defaults'
& "$PSHOME/pwsh.exe" -NoProfile -NonInteractive -File $compare oldA oldB -OutputRoot $root
Assert ($LASTEXITCODE -eq 0) 'CLI schema 4 comparison'
& $compare g1 l1 -OutputRoot $root
& $compare g1 interrupted -OutputRoot $root
Assert (!(Get-Content "$root/interrupted/comparison-vs-g1.json" -Raw | ConvertFrom-Json).Evidence.Valid) 'Failed process'
Assert (!(Get-Content "$root/oldB/comparison-vs-oldA.json" -Raw | ConvertFrom-Json).Evidence.Valid) 'Legacy descriptive only'
Assert (!(Get-Content "$root/l1/comparison-vs-g1.json" -Raw | ConvertFrom-Json).Evidence.Valid) 'Exploratory'
Write-Host 'Synthetic reference-chain measurement checks passed.'
