#requires -Version 7.5
param([Parameter(Mandatory)][string] $Scratch)

Set-StrictMode -Version Latest
$ErrorActionPreference = 'Stop'
if (!$IsWindows -or ![Environment]::Is64BitProcess) { throw 'Windows x64 required' }
Add-Type -Path "$PSScriptRoot\WindowsJob.cs"
. "$PSScriptRoot\Gate.ps1"
. "$PSScriptRoot\Reservation.ps1"
# No production gate path, mutex, UI or host observation is used.
$testId = New-QueueId
$root = Join-Path $Scratch "synthetic-$testId"
$Gate = @{ Root = $root; Queue = (Join-Path $root 'queue'); Mutex = "Local\test-$testId" }
$null = [IO.Directory]::CreateDirectory($Gate.Queue)
& "$PSScriptRoot\Test-Recovery.ps1" -Scratch $root

function Assert($Condition, $Message)
{
    if (!$Condition) { throw "FAILED: $Message ($root)" }
}

# Simulate the token and each directory independently. Reject the root before
# attempting to create a queue through it, and restore the caller's environment.
& {
    function Test-Elevated { $case -eq 'elevated' }
    function New-GateDirectory($Path)
    {
        $visited.Add($Path)
        $attributes = [IO.FileAttributes]::Directory
        if ($Path -eq $case) { $attributes = $attributes -bor [IO.FileAttributes]::ReparsePoint }
        @{ Attributes = $attributes }
    }

    $previous = $env:DD_REFERENCECHAIN_GATE_ACTIVE
    try
    {
        foreach ($case in 'nested', 'elevated', $Gate.Root, $Gate.Queue, 'normal')
        {
            $env:DD_REFERENCECHAIN_GATE_ACTIVE = if ($case -eq 'nested') { '1' } else { $null }
            $visited = [Collections.Generic.List[string]]::new()
            $reason = ''
            try { Initialize-LaptopGate } catch { $reason = $_.Exception.Message }
            switch ($case)
            {
                'nested' { Assert ($reason -like 'Nested*' -and !$visited.Count) 'reject nested launch before gate access' }
                'elevated' { Assert ($reason -like '*without elevation*' -and !$visited.Count) 'reject elevated launch before gate access' }
                'normal' { Assert (!$reason -and $visited.Count -eq 2) 'allow ordinary launch' }
                default { Assert ($reason -like '*reparse points*' -and $visited[-1] -eq $case) 'stop at redirected directory' }
            }
        }
    }
    finally { $env:DD_REFERENCECHAIN_GATE_ACTIVE = $previous }
}

function Test-Survivor($Id) { $Id -eq $script:survivor }
$script:survivor = ''
function Get-Now { $script:epoch.AddSeconds($sim.Now) }
$script:epoch = [datetimeoffset]'2030-01-01T00:00:00Z'
$sim = @{ Now = 0 }

function Assert-RecoveryRejected($Name, [switch] $TreeExitVerified)
{
    $failed = $false
    try { Resolve-AbandonedLease $Name -TreeExitVerified:$TreeExitVerified }
    catch { $failed = $true }
    Assert $failed "unexpected manual release: $Name"
}

# Deterministically interleave independent lease owners as two worktrees race.
$a = Enter-Queue (New-QueueId)
$b = Enter-Queue (New-QueueId)
Assert (Update-Queue $a head) 'FIFO winner'
Assert (!(Update-Queue $b head)) 'second worktree cannot prompt'
$build = Enter-Queue (New-QueueId) -Local
Assert (Update-Queue $build local) 'notice does not stop admission'
Assert (Update-Queue $a active) 'acknowledged gate closes'
Assert (!(Update-Queue $a drained)) 'build still running'
$test = Enter-Queue (New-QueueId) -Local
Assert (!(Update-Queue $test local)) 'new test waits during drain'
Exit-Queue $build
Assert (Update-Queue $a drained) 'exclusive after drain'
$blocked = [IO.Path]::ChangeExtension([IO.Path]::GetFileName($a.Path), 'blocked')
Assert-RecoveryRejected ([IO.Path]::GetFileName($a.Path)) -TreeExitVerified
Assert-RecoveryRejected $blocked -TreeExitVerified
Assert ([IO.File]::Exists($a.Path)) 'live owner keeps its lease'
$script:survivor = $a.Id
$a.Stream.Dispose()
Assert (!(Update-Queue $b head)) 'surviving child keeps gate closed'
Assert (!(Update-Queue $test local)) 'no overlap after owner crash'
Assert-RecoveryRejected $blocked -TreeExitVerified
$script:survivor = ''
Assert-RecoveryRejected $blocked
foreach ($bad in '*', "..\$blocked", "$blocked`n", $blocked.ToUpperInvariant(), "0000000000000000001-$(New-QueueId).blocked")
{
    Assert-RecoveryRejected $bad -TreeExitVerified
}
Assert (!(Update-Queue $test local)) 'missing job name is not proof of exit'
Assert (!(Update-Queue $b active)) 'manual verification required before activation'
Resolve-AbandonedLease $blocked -TreeExitVerified
Assert-RecoveryRejected $blocked -TreeExitVerified
Assert (!(Update-Queue $b head)) 'queued local work goes first'
Assert (Update-Queue $test local) 'queued test restored'
Assert (Update-Queue $b head) 'next worktree may prompt'
Assert (((Get-Content "$root\$($a.Id).jsonl" | ConvertFrom-Json).event -join ',') -eq 'orphan-invalid,manual-release') 'orphan stays invalid'
Exit-Queue $test
Exit-Queue $b

# Two shared owners crash during an exclusive drain. Neither a missing job
# nor verifying just one tree may unblock the exclusive or new shared work.
$first = Enter-Queue (New-QueueId) -Local
$second = Enter-Queue (New-QueueId) -Local
Assert ((Update-Queue $first local) -and (Update-Queue $second local)) 'shared owners admitted'
$drain = Enter-Queue (New-QueueId)
Assert (Update-Queue $drain active) 'start synthetic drain'
$first.Stream.Dispose()
$second.Stream.Dispose()
Assert (!(Update-Queue $drain drained)) 'abandoned shared leases prevent drain'
Exit-Queue $drain
$request = Enter-Queue (New-QueueId)
Assert (!(Update-Queue $request head)) 'no prompt while shared exit is unverified'
$shared = Enter-Queue (New-QueueId) -Local
$blocked = @(Get-Queue | Where-Object State -eq blocked)
Assert ($blocked.Count -eq 2) 'each abandoned tree has its own hold'
$name = [IO.Path]::GetFileName($blocked[0].Path)
$held = [IO.File]::Open($blocked[0].Path, 'Open', 'Write', 'Delete')
try { Assert-RecoveryRejected $name -TreeExitVerified }
finally { $held.Dispose() }
Resolve-AbandonedLease $name -TreeExitVerified
Assert ([IO.File]::Exists($blocked[1].Path) -and !(Update-Queue $shared local)) 'another hold still blocks shared work'
Resolve-AbandonedLease ([IO.Path]::GetFileName($blocked[1].Path)) -TreeExitVerified
Assert ((Update-Queue $shared local) -and (Update-Queue $request head)) 'normal scheduling restored'
Assert ($request.Path.EndsWith('.waiting')) 'manual release does not grant permission'
Exit-Queue $shared
Exit-Queue $request

$orphan = Enter-Queue (New-QueueId)
Assert (Update-Queue $orphan active) 'simulate owner of locked trace'
$locked = [IO.File]::Open("$root\$($orphan.Id).jsonl", 'CreateNew', 'Write', 'None')
try
{
    $orphan.Stream.Dispose()
    $waiting = Enter-Queue (New-QueueId) -Local
    Assert (!(Update-Queue $waiting local)) 'trace failure cannot bypass verification'
    Resolve-AbandonedLease ([IO.Path]::ChangeExtension([IO.Path]::GetFileName($orphan.Path), 'blocked')) -TreeExitVerified
    Assert (Update-Queue $waiting local) 'orphan trace failure cannot wedge admission'
    Assert ([IO.File]::Exists("$root\$($orphan.Id).abandoned")) 'durable invalidation despite trace failure'
    Exit-Queue $waiting
}
finally { $locked.Dispose() }

# Exercise atomic job assignment with a synthetic executable, never a workload.
$jobId = New-QueueId
$job = [ReferenceChain.WindowsJob]::new($jobId)
try
{
    $duplicateRejected = $false
    try { [ReferenceChain.WindowsJob]::new($jobId).Dispose() }
    catch { $duplicateRejected = $_.Exception.GetBaseException().NativeErrorCode -eq 183 }
    Assert $duplicateRejected 'reject duplicate job ownership'
    $job.Start((Join-Path $PSHOME 'pwsh.exe'), @('-NoProfile', '-NonInteractive', '-Command', 'exit 17'), $root)
    Assert ($job.WaitForRoot(30000)) 'synthetic process timeout'
    Assert ($job.ExitCode() -eq 17 -and $job.Read().Processes -eq 1) 'job accounting and exit status'
    Assert ($job.RootLifetime().Ticks -gt 0) 'actual process lifetime'
}
finally { $job.Dispose() }
Assert (![ReferenceChain.WindowsJob]::HasChildren($jobId)) 'job released'
# Reuse immediately, without waiting for finalization of the rejected handle.
[ReferenceChain.WindowsJob]::new($jobId).Dispose()
$exitCode = Invoke-LocalWork (Join-Path $PSHOME 'pwsh.exe') @('-NoProfile', '-NonInteractive', '-Command', 'exit 23')
Assert ($exitCode -eq 23 -and @(Get-Queue).Count -eq 0) 'shared command exit status and release'

# Load only function definitions in a child scope. Substitute the counter
# factory before exercising initialization; never start a live observer.
& {
    . "$PSScriptRoot\WindowsObserver.ps1"
    foreach ($count in 0, 1, 64, 65, 128)
    {
        $accepted = $true
        try { Assert-HostProcessorCount $count } catch { $accepted = $false }
        Assert ($accepted -eq ($count -in 1, 64)) "all-group host processor count: $count"
    }
    function Test-Interactive { $interactive }
    $interactive = $true
    $form = @{ Visible = $true; ContainsFocus = $false }
    Assert (Test-NoticeDelivery $form) 'visible notice does not require foreground focus'
    $interactive = $false
    Assert (!(Test-NoticeDelivery $form)) 'inactive session cannot deliver a notice'
    $interactive = $true
    $form.Visible = $false
    Assert (!(Test-NoticeDelivery $form)) 'hidden notice is not delivered'

    function New-ProcessorCounter($Name)
    {
        if ($Name -eq $missing) { throw 'synthetic missing counter' }
        $counter = [pscustomobject]@{}
        $counter | Add-Member ScriptMethod NextValue { if ($failRead) { throw 'synthetic read failure' }; return 85 }
        return $counter
    }

    $Run = @{}
    $missing = '% Performance Limit'
    $failRead = $false
    Initialize-ProcessorCounters
    Assert ($null -ne $Run.Frequency -and $null -eq $Run.Limit -and $null -eq (Read-PerformanceLimit)) 'optional counter absent'
    $missing = ''
    Initialize-ProcessorCounters
    Assert ((Read-PerformanceLimit) -eq 85) 'optional counter available'
    $failRead = $true
    Assert ($null -eq (Read-PerformanceLimit)) 'optional counter read failed'
    $missing = '% Processor Performance'
    $failure = ''
    try { Initialize-ProcessorCounters } catch { $failure = $_.Exception.Message }
    Assert ($failure -eq 'synthetic missing counter') 'required counter failure must propagate'
}

# Exercise the last ticks of a four-variant S1 block without a real wait.
& {
    function Get-AwakeTicks { $awake }
    function Get-Now { $wall }
    $step = [timespan]::FromMilliseconds(200).Ticks
    foreach ($ppm in -50, 50, 200)
    {
        $awake = [timespan]::FromHours(16).Ticks
        $prior = $awake - $step
        $Run = @{
            ClockStart = $epoch; AwakeStart = 0L; LastTick = $prior
            LastClock = $epoch.AddTicks($prior + [long]($prior * $ppm / 1e6))
        }
        $wall = $epoch.AddTicks($awake + [long]($awake * $ppm / 1e6))
        if ($ppm -eq 200)
        {
            $reason = ''
            try { Assert-Clock } catch { $reason = $_.Exception.Message }
            Assert ($reason -eq 'sleep-or-monitor-gap') 'reject excessive cumulative drift even with a small step'
            continue
        }
        Assert-Clock
        Assert ($Run.LastClock -eq $wall -and $Run.LastTick -eq $awake) 'accept 16h S1 clock drift'

        # The accumulated allowance must never mask a sudden wall-clock step.
        $wall = $wall.AddMilliseconds(800)
        $awake += $step
        $reason = ''
        try { Assert-Clock } catch { $reason = $_.Exception.Message }
        Assert ($reason -eq 'sleep-or-monitor-gap') 'reject a 600 ms step even late in S1'
    }
}

function New-Plan
{
    @{
        Ticket = 'PROF-1'; Workload = 'W12'; Scale = '100K'; Profile = 'G1'
        Binaries = @{ B0 = $PSCommandPath; P = $PSCommandPath; C = $PSCommandPath; B0m = $PSCommandPath }
        Driver = $PSCommandPath; Seed = 123; DurationSeconds = 2; WarmupSeconds = 1
        OverheadSeconds = 4; DrainSeconds = 10; CoolingSeconds = 75; FreeMiB = 2048
        MaxExternalPercent = 5; MaxPagesPerSecond = 10; MinFrequencyPercent = 75
    }
}

$trace = ${function:Write-Trace}
function Write-Trace($Event, $Data = @{}, $Id = $Run.Id)
{
    & $trace $Event $Data $Id
    if ($Event -eq 'requested') { $sim.Id = $Id }
    if ($Event -eq 'cooling') { $sim.CoolingStart = $sim.Now }
    if ($Event -eq 'sample' -and $sim.Case -eq 'slow-trace' -and $sim.Now -ge $sim.CoolingStart + 59 -and !$sim.Delayed)
    {
        # Trace I/O crosses the 60 s boundary without another CPU reading.
        $sim.Now += 1
        $sim.Delayed = $true
    }
    if ($Event -eq 'schedule-delivered') { $sim.BookingId = @(Get-Queue | Where-Object State -eq waiting)[0].Id }
    if ($Event -eq 'notice-accepted' -and $sim.Case -eq 'double-approve') { Set-Decision $sim.Action }
    if ($Event -eq 'draining' -and $sim.Case -like 'drain-*')
    {
        $sim.ReleaseAt = $sim.Now + $Plan.DrainSeconds
        if ($sim.Case -eq 'drain-early') { $sim.ReleaseAt-- }
    }
    if ($Event -eq 'launch-requested')
    {
        switch ($sim.Case)
        {
            'write-stall' { $sim.Now += 3 }
            'write-cancel' { Set-Decision Cancel }
            'write-session' { $sim.SessionChanged = $true }
            'write-expired' { $Run.End = Get-Now }
            'write-short' { $Run.End = (Get-Now).AddSeconds($Plan.Budget - 1) }
        }
    }
}
function Wait-Tick
{
    if ($sim.Delayed -and $sim.Case -eq 'cpu-gap') { $sim.Now += 0.6 }
    elseif ($sim.Delayed) { $sim.Now += 0.2 }
    elseif ($sim.Case -eq 'slow-trace' -and $sim.Observed -and $sim.Now -eq $sim.CoolingStart + 58) { $sim.Now += 1.2 }
    elseif ($sim.Case -eq 'cpu-edge' -and $sim.Starts -eq 4 -and $sim.Now -eq $sim.Launch + 2) { $sim.Now += 1.2 }
    else { $sim.Now++ }
    if ($sim.Now -eq $sim.ReleaseAt)
    {
        if ($sim.Case -eq 'drain-late') { $sim.Now += 0.25 }
        Exit-Queue $sim.Local
        $sim.Local = $null
    }
    if ($sim.Case -eq 'slot') { $sim.Now += 150 }
}
function Get-AwakeTicks
{
    if ($sim.Case -eq 'lead-sleep' -and $sim.Now -gt 20) { return 200000000L }
    return $sim.Now * 10000000L
}
function Test-Interactive { !$sim.SessionChanged -and !($sim.Case -eq 'session' -and $sim.Now -ge 1) }
function Show-Notice($Text, $Action)
{
    $sim.Action = $Action
    $sim.Prompts++
    $sim.Shown = $sim.Now
    $sim.Text = $Text
    $sim.Id = $Run.Id
    if ($sim.Case -eq 'delivery-error') { throw 'Private host details: do not log' }
    return $sim.Case -ne 'missing' -and !($sim.Case -eq 'missed-reminder' -and $sim.Prompts -eq 2)
}
function Read-Decision
{
    if ($sim.Now -eq $sim.Shown + 1)
    {
        $sim.Shown = -2
        switch ($sim.Case)
        {
            'defer' { return 'Defer' }
            'reject' { return 'Cancel' }
            'approve-defer' { Set-Decision $sim.Action; Set-Decision Defer; Set-Decision $sim.Action; return $Run.Decision }
            'silence' { return }
            'expired' { $sim.Now += 30 }
            'malformed' { return 'yes' }
            'approve-cancel' { Set-Decision $sim.Action; Set-Decision Cancel; Set-Decision $sim.Action; return $Run.Decision }
            'approve-close' { Set-Decision $sim.Action; Set-Decision dismissed; return $Run.Decision }
        }
        return $sim.Action
    }
    if ($sim.Case -eq 'reminder-boundary' -and $sim.Now -eq 180) { return 'Cancel' }
    if ($sim.Case -eq 'lead' -and $sim.Now -eq 30) { return 'Cancel' }
    if ($sim.Case -in 'cancel', 'window', 'popup-cancel', 'drain-early' -and $sim.Starts -ge 1) { return 'Cancel' }
    return $Run.Decision
}
function Set-Notice($Text) {}
function Close-Notice {}
function Send-Release($Message)
{
    $sim.Released++
    if ($sim.Case -in 'popup-cancel', 'popup-complete') { throw 'Private host details: do not log' }
    return 'sent'
}
function New-Observer { $sim.Observed = $sim.Now }
function Stop-Observer
{
    $sim.Stopped++
    if ($sim.Case -eq 'failed-cleanup') { throw 'synthetic drain failure' }
}
function Read-Sensors
{
    $running = $Run.Phase -eq 'running'
    $cpuTick = Get-AwakeTicks
    $sample = @{
        CpuStartTick = $cpuTick; CpuEndTick = $cpuTick
        Total = $sim.Now * 10000000L; Busy = $sim.Tree
        AC = $true; Plan = 'fixed'; FreeMiB = 5000; Pages = 0; Frequency = 100; Limit = $null
        Activity = $false; CpuBefore = $sim.Tree; CpuAfter = $sim.Tree; Active = 0
    }
    if ($sim.Case -eq 'cpu-edge') { $sample.Total *= 8 }
    if ($sim.Case -eq 'slow-trace' -and $sim.Delayed) { $sample.Activity = $true }
    if ($sim.Case -eq 'cool' -and $sim.Now -le 70) { $sample.Frequency = 50 }
    if ($sim.Case -eq 'hot') { $sample.Frequency = 40 }
    if ($sim.Case -eq 'between' -and !$running -and $sim.Starts) { $sample.Busy += 1000000 }
    if ($running)
    {
        # Less simulated output also consumes less CPU, even without an optimization.
        $sim.Tree += 3000000 * $sim.Output[$Run.Variant]
        $sample.CpuBefore = $sample.CpuAfter = $sample.Busy = $sim.Tree
        if ($sim.Now -lt $sim.Launch + 3) { $sample.Active = 1 }
        if ($sim.Case -eq 'cpu-edge' -and $sim.Starts -eq 4)
        {
            # A wide previous bracket must not inflate the next subtraction either.
            if ($sim.Now -eq $sim.Launch + 2) { $sample.CpuBefore -= 600000 }
            if (!$sample.Active)
            {
                # 500 ms external over 8 x 1.2 s. Another 60 ms of job CPU
                # after the host read would hide the interference on the final driver.
                $sample.Busy += 5000000
                $sample.CpuAfter += 600000
            }
        }
        if ($sim.Starts -eq 2)
        {
            switch ($sim.Case)
            {
                'cpu' { $sample.Busy += 1000000 }
                'cpu-reversed' { $sample.CpuAfter-- }
                'cpu-regressed' { $sample.CpuBefore = $Run.Previous.CpuAfter - 1 }
                'cpu-gap' {
                    if (!$sim.Delayed)
                    {
                        # The other sensors consume 900 ms after the CPU read.
                        $sim.Now += 0.9
                        $sim.Delayed = $true
                    }
                    else
                    {
                        $sim.CpuGap = [long]($cpuTick - $Run.Previous.CpuStartTick)
                        $sim.CompletionGap = [long]($cpuTick - $Run.Previous.CompletedTick)
                    }
                }
                'user' { $sample.Activity = $true }
                'power' { $sample.AC = $false }
                'plan' { $sample.Plan = 'changed' }
                'pages' { $sample.Pages = 100 }
                'invalid-sensor' { $sample.Pages = [double]::NaN }
                'sleep' { $sim.Now += 10 }
                'lost' { throw 'Private host details: do not log' }
                'short' { $sample.Active = 0 }
                'timeout' { $sample.Active = 1 }
            }
        }
    }
    return $sample
}
function Start-Variant($Variant, $Label)
{
    $sim.Starts++
    $sim.Launch = $sim.Now
    $sim.RootSeconds = if ($sim.Case -eq 'early' -and $sim.Starts -eq 2) { 2.1 } else { 3 }
    $sim.Labels += $Label
    $sim.Output[$Variant] = if ($sim.Case -eq 'reduced' -and $Variant -eq 'C') { 1 } else { 3 }
}
function Test-DriverRunning { ($sim.Now - $sim.Launch) -le $sim.RootSeconds }
function Get-VariantExitCode { if ($sim.Case -eq 'exit') { return 1 }; return 0 }
function Get-VariantLifetime { [timespan]::FromSeconds($sim.RootSeconds) }

# Exercise the real variant loop near the end of S1. The UTC duration is on
# the wrong side of the cutoff in both cases, while descendants outlive the root.
& {
    $Plan = New-Plan
    $Plan.Profile = 'S1'
    $Plan.DurationSeconds = 14400
    $Plan.WarmupSeconds = 10
    $Plan.Budget = 14420
    $minimum = [timespan]::FromSeconds(14410).Ticks
    function Get-AwakeTicks { $clock.Tick }
    function Get-Now { $epoch.AddTicks([long]($clock.Tick * $rate)) }
    function Test-Interactive { $true }
    function Read-Decision {}
    function Wait-Tick { $clock.Tick += [timespan]::FromMilliseconds(200).Ticks }
    function Start-Variant
    {
        $clock.Tick += [timespan]::FromMilliseconds(800).Ticks
        $clock.Created = $clock.Tick
    }
    function Write-Trace($Event)
    {
        if ($Event -eq 'launch')
        {
            # Seed the last successful observation one second before the minimum.
            $clock.Tick = $clock.Created + $minimum - [timespan]::TicksPerSecond
            $Run.LastTick = $clock.Tick
            $Run.LastClock = $Run.Previous.Time = Get-Now
        }
    }
    function Test-DriverRunning
    {
        $clock.Probe = $clock.Tick - $clock.Created
        return $clock.Probe -lt $rootTicks
    }
    function Get-Observation
    {
        $active = $Run.Phase -eq 'running' -and $clock.Tick -lt $clock.Created + $rootTicks + 2 * [timespan]::TicksPerSecond
        $Run.Previous = @{ Time = Get-Now; Active = $active; CpuStartTick = Get-AwakeTicks }
    }
    function Get-VariantExitCode { 0 }
    function Get-VariantLifetime { [timespan]::FromTicks([long]($rootTicks * $rate)) }

    foreach ($ppm in 50, -50)
    {
        $rate = 1 + $ppm / 1e6
        $early = $ppm -gt 0
        $offset = if ($early) { -600 } else { 600 }
        $rootTicks = $minimum + [timespan]::FromMilliseconds($offset).Ticks
        $clock = @{ Tick = 0L; Created = 0L; Probe = 0L }
        $Run = @{
            Id = New-QueueId; Started = $false; Previous = @{ Time = $epoch }; End = $epoch.AddDays(1)
            ClockStart = $epoch; LastClock = $epoch; AwakeStart = 0L; LastTick = 0L
        }
        Assert (((Get-VariantLifetime).Ticks -ge $minimum) -eq $early) 'UTC alone gives the wrong S1 outcome'
        $failure = ''
        try { Invoke-Variant C } catch { $failure = $_.Exception.Message }
        Assert ($clock.Probe -eq $minimum) 'probe root after creation, before waiting for descendants'
        if ($early) { Assert ($failure -eq 'incomplete') 'fast UTC cannot rescue an early exit' }
        else { Assert (!$failure) "slow UTC cannot reject a proven minimum: $failure" }
    }
}

function Assert-Order($Events, $Expected, $Starts)
{
    $last = -1
    foreach ($name in $Expected)
    {
        $index = $Events.IndexOf($name)
        Assert ($index -gt $last -and @($Events -ceq $name).Count -eq 1) "missing, repeated or out of order: $name"
        $last = $index
    }
    Assert ($Events.IndexOf('launch') -gt $last -and @($Events -eq 'launch').Count -eq $Starts) 'launch after exclusive access'
}

function Test-Case($Case, $Expected, $Starts = 0)
{
    $sim = @{
        Case = $Case; Now = 0; Starts = 0; Tree = 0L; Stopped = 0; Released = 0
        Prompts = 0; Labels = @(); Observed = 0; Output = @{}; SessionChanged = $false
        Local = $null; ReleaseAt = $null
        CoolingStart = 0; Delayed = $false
    }
    $plan = New-Plan | ConvertTo-Json | ConvertFrom-Json -AsHashtable -DateKind String
    if ($Case -in 'window', 'missed-reminder', 'reminder-boundary', 'slot')
    {
        $plan.Profile = 'S1'
        $plan.DurationSeconds = 14400
        $plan.StartUtc = '2030-01-01T00:05:00Z'
        $plan.EndUtc = '2030-01-01T17:00:00Z'
    }
    if ($Case -like 'drain*')
    {
        $sim.Local = Enter-Queue (New-QueueId) -Local
        Assert (Update-Queue $sim.Local local) 'active local build'
    }
    if ($Case -eq 'slot')
    {
        $other = Enter-Queue (New-QueueId)
        Assert (Update-Queue $other active) 'another owner closes admission'
    }
    $failure = ''
    try { $id = Invoke-Reservation $plan }
    catch { $failure = $_.Exception.Message }
    finally
    {
        if ($sim.Local) { Exit-Queue $sim.Local }
        if ($Case -eq 'slot') { Exit-Queue $other }
    }
    Assert ($sim.ContainsKey('Id')) "$Case did not reach request: $failure"
    $raw = Get-Content "$root\$($sim.Id).jsonl"
    $rows = @($raw | ConvertFrom-Json)
    $events = $rows.event
    if ($Case -eq 'failed-cleanup')
    {
        Assert ($failure -eq $Expected -and $sim.Starts -eq $Starts) 'propagate failed job drain'
        Assert (!$sim.Released -and 'released' -notin $events) 'no release on unverified exit'
        $holds = @(Get-Queue | Where-Object State -eq blocked)
        Assert ($holds.Count -eq 1 -and $holds[0].Id -eq $sim.Id) 'failed cleanup retains its hold'
        Resolve-AbandonedLease ([IO.Path]::GetFileName($holds[0].Path)) -TreeExitVerified
        Assert (@(Get-Queue).Count -eq 0) 'verified cleanup releases the hold'
        Write-Host "$Case : $Expected"
        return
    }
    Assert ($sim.Stopped -eq 1 -and $events[-1] -eq 'released') "$Case release"
    Assert ($sim.Released -eq [int]('blocking' -in $events)) "$Case only the owner notifies release"
    if ($Case -like 'popup-*') { Assert ($rows[-1].notification -eq 'failed') 'popup failure recorded' }
    if ($Case -eq 'slot') { Assert ($rows[-1].notification -eq 'not-owner' -and !$sim.Prompts) 'no false release' }
    if ($Case -eq 'delivery-error') { Assert ('notice-missed' -in $events) 'failed notice delivery' }
    if ($Case -eq 'missed-reminder') { Assert ('reminder-missed' -in $events) 'failed reminder delivery' }
    if ($Case -eq 'reminder-boundary') { Assert ($sim.Prompts -eq 1) 'no reminder after cancellation' }
    if ($Case -like 'drain-*') { Assert ($null -eq $sim.Local) "$Case build finished during last tick" }
    if ($Expected -eq 'drain-timeout')
    {
        Assert ('exclusive' -notin $events -and !$sim.Observed) "$Case cannot enter exclusive mode"
    }
    if ($Case -like 'approve-*')
    {
        Assert ('notice-accepted' -notin $events -and 'blocking' -notin $events) 'refusal must win in the same message cycle'
    }
    Assert ($rows[-1].verdict -eq 'inconclusive') 'reservation is not a performance verdict'
    Assert ($sim.Starts -eq $Starts) "$Case launched $($sim.Starts): $failure"
    if ($Case -eq 'cpu-gap')
    {
        Assert ($sim.CpuGap -eq 21000000L -and $sim.CompletionGap -eq 12000000L) '2.1 s CPU gap hidden by 1.2 s completion gap'
    }
    if ($Case -eq 'cpu-edge')
    {
        $last = @($rows | Where-Object event -eq sample)[-1]
        Assert ([math]::Round($last.externalPercent, 2) -eq 5.21 -and $last.treeCpuMs -eq 960) 'bound external CPU without losing tree cost'
    }
    if ($Case -eq 'slow-trace')
    {
        Assert ($sim.Delayed -and 'launch-requested' -notin $events) 'require a clean sample after 59.2 s plus a 1 s write'
    }
    Assert (@(Get-Queue).Count -eq 0) "$Case leaked lease"
    Assert (!($raw -match 'Private host details')) 'no exception text in trace'
    if ($Expected -eq 'complete')
    {
        Assert (!$failure -and $rows[-1].result -eq 'complete' -and $id -eq $sim.Id) "$Case $failure"
        Assert ($rows[-1].verdictReason -eq 'controls-overhead-and-parity-unverified') 'missing performance evidence'
        if ($Case -eq 'reduced')
        {
            $samples = $rows | Where-Object event -eq sample
            $baseline = ($samples | Where-Object variant -eq B0 | Measure-Object treeCpuMs -Sum).Sum
            $candidate = ($samples | Where-Object variant -eq C | Measure-Object treeCpuMs -Sum).Sum
            Assert ($candidate -lt $baseline) 'reduced output lowers recorded candidate CPU'
            Assert ($sim.Output.C -lt $sim.Output.B0 -and $rows[-1].verdict -ne 'keep') 'less output cannot prove an exact speedup'
        }
        Assert (($sim.Labels | Sort-Object -Unique).Count -eq 4) 'unique labels'
        Assert ($sim.Observed -eq 61 -and $sim.Prompts -eq 1) 'one acknowledgement and 60-second lead'
        Assert-Order $events @('notice-delivered', 'notice-accepted', 'blocking', 'exclusive') $Starts
        $launches = @($rows | Where-Object event -eq launch)
        $first = if ($Case -eq 'cool') { 130 } else { 121 }
        Assert (([datetimeoffset]$launches[0].utc - $epoch).TotalSeconds -eq $first) 'continuous quiet before launch'
        Assert ($rows[-1].samples -ge 252 -and $rows[-1].observerWallMs -gt 0) 'observer costs'
        $control = ($rows | Where-Object event -eq sample | Measure-Object -Property treeCpuMs -Sum).Sum
        $expectedCpu = if ($Case -eq 'reduced') { 9000 } else { 10800 }
        Assert ($control -eq $expectedCpu) 'synthetic process CPU separate from observer'
        Write-Host "Synthetic tree CPU: $control ms; observer wall: $($rows[-1].observerWallMs) ms; wrapper CPU: $($rows[-1].wrapperCpuMs) ms"
    }
    else
    {
        Assert ($failure -like "Inconclusive: $Expected *" -and $rows[-1].result -eq 'invalid') "$Case $failure"
        Assert ($rows[-2].reason -eq $Expected) "$Case invalid reason"
        Assert ($rows[-1].verdictReason -eq 'invalid-block') 'invalid block reason'
        if ($Case -like 'write-*') { Assert ('launch-requested' -in $events -and 'launch' -notin $events) 'recheck after trace' }
        if ('notice-accepted' -notin $events -and 'reminder-accepted' -notin $events)
        {
            Assert ('blocking' -notin $events) "$Case must not block"
        }
    }
    if ($Case -eq 'window')
    {
        Assert-Order $events @('schedule-delivered', 'schedule-accepted', 'reminder-delivered', 'reminder-accepted', 'blocking', 'exclusive') $Starts
        Assert ($sim.BookingId -eq $sim.Id) 'S1 booking lease matches the reservation trace'
        Assert ($sim.Prompts -eq 2 -and $sim.Observed -eq 300 -and $sim.Text.Contains('4 hours per variant')) 'S1 timing'
        Assert (([datetimeoffset]($rows | Where-Object event -eq blocking).utc - $epoch).TotalSeconds -eq 300) 'no early S1 blocking'
    }
    Write-Host "$Case : $Expected"
}

Test-Case normal complete 4
Test-Case failed-cleanup 'synthetic drain failure' 4
Test-Case double-approve complete 4
Test-Case reduced complete 4
Test-Case popup-complete complete 4
Test-Case cool complete 4
Test-Case missing missed
Test-Case delivery-error missed
Test-Case approve-cancel cancelled
Test-Case approve-close deferred
Test-Case approve-defer deferred
Test-Case defer deferred
Test-Case malformed deferred
Test-Case reject cancelled
Test-Case silence expired
Test-Case expired expired
Test-Case session session-changed
Test-Case lead cancelled-or-session-changed
Test-Case lead-sleep sleep-or-monitor-gap
Test-Case drain drain-timeout
Test-Case drain-early cancelled-or-session-changed 1
Test-Case drain-deadline drain-timeout
Test-Case drain-late drain-timeout
Test-Case hot cooling-timeout
Test-Case cancel cancelled-or-session-changed 1
Test-Case popup-cancel cancelled-or-session-changed 1
Test-Case write-stall sleep-or-monitor-gap
Test-Case write-cancel cancelled-or-session-changed
Test-Case write-session cancelled-or-session-changed
Test-Case write-expired deadline
Test-Case write-short insufficient-window
Test-Case exit driver-failed 1
Test-Case cpu competing-load 2
Test-Case cpu-edge competing-load 4
Test-Case cpu-reversed sensor-lost 2
Test-Case cpu-regressed sensor-lost 2
Test-Case cpu-gap sleep-or-monitor-gap 2
Test-Case slow-trace activity
Test-Case between competing-load 1
Test-Case invalid-sensor sensor-lost 2
Test-Case user activity 2
Test-Case pages paging 2
Test-Case plan power-plan 2
Test-Case power power 2
Test-Case lost unavailable 2
Test-Case sleep sleep-or-monitor-gap 2
Test-Case short incomplete 2
Test-Case early incomplete 2
Test-Case timeout variant-timeout 2
Test-Case window cancelled-or-session-changed 1
Test-Case missed-reminder missed
Test-Case reminder-boundary cancelled-or-session-changed
Test-Case slot missed-slot

foreach ($change in @(
    @{ Binaries = @{ 'B0,C,P' = $PSCommandPath } },
    @{ Binaries = @{ 'B0,B0m' = $PSCommandPath; P = $PSCommandPath; C = $PSCommandPath } },
    @{ Binaries = @{ B0 = $PSCommandPath; P = $PSCommandPath; c = $PSCommandPath } },
    @{ Binaries = @{ B0 = $PSCommandPath; P = $PSCommandPath; C = (Join-Path $root 'missing.dll') } },
    @{ Seed = -1 }, @{ CoolingSeconds = 60 }, @{ Ticket = "PROF-1`n" }, @{ Workload = 'W16' },
    @{ Binaries = @{ C = 'missing' } }, @{ DurationSeconds = '2' }, @{ Driver = 'relative.ps1' },
    @{ Profile = 'S1'; DurationSeconds = 14400; StartUtc = '2030-01-01T00:05:00Z'; EndUtc = '2030-01-01T00:06:00Z' }
))
{
    $bad = New-Plan
    foreach ($key in $change.Keys) { $bad[$key] = $change[$key] }
    $rejected = $false
    try { Assert-Plan $bad }
    catch
    {
        $rejected = $true
        # A lone C is a malformed comparison, even when its path is also bad.
        # Only a valid comparator set should reach the file checks.
        if ($bad.Binaries['C'] -eq 'missing')
        {
            Assert ($_.Exception.Message -like '*comparator set*') 'reject lone candidate before inspecting its path'
        }
        if ($bad.Binaries['C'] -eq (Join-Path $root 'missing.dll'))
        {
            Assert ($_.Exception.Message -like '*prepared files*') 'missing file in a valid comparator set'
        }
    }
    Assert $rejected "invalid plan: $($change.Keys)"
}
Assert ([IO.Directory]::GetFiles($root, '*.released', 'AllDirectories').Length -eq 0) 'released leases do not accumulate'
Assert ([IO.File]::Exists("$root\$($a.Id).abandoned")) 'released-lease cleanup preserves abandoned evidence'

# Only this separate fixture intentionally retains files. Run with warnings
# promoted to errors to verify that failed deletion cannot replace a result.
& {
    $root = Join-Path $root 'retirement'
    $Gate = @{ Root = $root; Queue = (Join-Path $root 'queue'); Mutex = "Local\retirement-$testId" }
    $null = [IO.Directory]::CreateDirectory($Gate.Queue)
    $WarningPreference = 'Stop'
    $delete = ${function:Remove-RetiredLease}
    $paths = [Collections.Generic.List[string]]::new()
    function Remove-RetiredLease($Path)
    {
        $paths.Add($Path)
        if ($mode -eq 'denied') { throw [UnauthorizedAccessException]::new('synthetic denial') }
        if ($mode -eq 'booking' -and $paths.Count -gt 1) { & $delete $Path; return }
        $watcher = [IO.File]::Open($Path, 'Open', 'Read', 'Read')
        try { & $delete $Path }
        finally { $watcher.Dispose() }
    }
    $mode = 'locked'
    $status = Invoke-LocalWork (Join-Path $PSHOME 'pwsh.exe') @('-NoProfile', '-NonInteractive', '-Command', 'exit 29')
    Assert ($status -eq 29 -and [IO.File]::Exists($paths[0])) 'locked retired lease preserves shared exit status'
    $mode = 'denied'
    $paths.Clear()
    Test-Case normal complete 4
    Assert ([IO.File]::Exists($paths[0])) 'access denial preserves completed reservation and released record'
    $mode = 'booking'
    $paths.Clear()
    Test-Case window cancelled-or-session-changed 1
    $booking = [IO.Path]::GetFileName($paths[0]).Split('-')[0]
    Assert ($paths.Count -eq 2 -and [IO.Path]::GetFileName($paths[1]).StartsWith("$booking-")) 'S1 reuses its booking ID'
    Assert ([IO.File]::Exists($paths[0]) -and ![IO.File]::Exists($paths[1])) 'later retirement leaves held booking file intact'

    $lease = Enter-Queue (New-QueueId)
    $script:survivor = $lease.Id
    $reason = ''
    try { Exit-Queue $lease } catch { $reason = $_.Exception.Message }
    finally { $script:survivor = '' }
    Assert ($reason -eq 'child-still-running' -and [IO.File]::Exists($lease.Path)) 'failed retirement remains fatal'
    Assert (@(Get-Queue).Count -eq 0) 'abandoned test lease recovered after child exit'

    $lease = Enter-Queue (New-QueueId)
    $suffix = New-QueueId
    $existing = Join-Path $root "$($lease.Id)-$suffix.released"
    [IO.File]::WriteAllText($existing, 'synthetic collision')
    function New-QueueId { $suffix }
    $failed = $false
    try { Exit-Queue $lease } catch [IO.IOException] { $failed = $true }
    Assert ($failed -and [IO.File]::Exists($lease.Path)) 'move failure remains fatal'
    Assert ([IO.File]::ReadAllText($existing) -eq 'synthetic collision') 'never overwrite or delete an unrelated file'
    Assert (@(Get-Queue).Count -eq 0) 'failed move recovered on next scan'
}
Write-Host "Synthetic tests passed. Traces: $root"
