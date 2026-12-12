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

function Invoke-Synthetic($StartInfo, $Settings, $Directory)
{
    $lines = @('Runtime version: 10.0.1', 'GC Mode: Server (Interactive)')
    if ($Settings.Param -ne 7)
    {
        $lines += 'RC_WORKLOAD {"event":"workEnd","param":36,"seed":7,"scale":100000,"workUnits":10,"elapsedMs":125}'
    }
    $lines | Set-Content -LiteralPath "$Directory/stdout.log"
    $log = "$Directory/logs/DD-DotNet-Profiler-Native-Samples.Computer01-fixture.log"
    $limit = $Settings.ManagedLimitBytes
    "debug RC_DIAGNOSTIC {`"event`":`"settings`",`"heapCount`":2,`"managedLimitBytes`":$limit,`"gcNumber`":1}" |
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
    Assert ($l1.Runs[0].Dumps[0].HeapBytes -eq 1234 -and $l1.Runs[0].WallTimeMs -eq 125) 'Histogram and fixed work'
    Assert ((Import-Csv "$root/g1/results.csv").CompletedDumps -eq '0') 'Preserved zero-dump window'
    Assert ((Read-Result s1).Configuration.RunCount -eq 1) 'S1 process count'
    $g1.Configuration.HeapCount = 4
    Assert ((Get-WorkEvidence "$root/g1/run-01" $g1.Configuration).Issues -contains 'heap-count-unverified-or-collapsed') 'Collapsed GC'
    $l1.Configuration.ManagedLimitBytes = 512MB
    Assert ((Get-WorkEvidence "$root/l1/run-01" $l1.Configuration).Issues -contains 'managed-limit-unverified') 'Wrong limit'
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
