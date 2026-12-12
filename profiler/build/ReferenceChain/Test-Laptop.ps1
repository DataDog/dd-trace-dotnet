#requires -Version 7.5
param([Parameter(Mandatory)][string] $Scratch)

Set-StrictMode -Version Latest
$ErrorActionPreference = 'Stop'
if (!$IsWindows -or ![Environment]::Is64BitProcess) { throw 'Windows x64 required' }
Add-Type -Path "$PSScriptRoot\WindowsJob.cs"
. "$PSScriptRoot\Gate.ps1"
. "$PSScriptRoot\Reservation.ps1"
# Never import the live UI or observer. No production gate path or mutex is used.
$testId = New-QueueId
$root = Join-Path $Scratch "synthetic-$testId"
$Gate = @{ Root = $root; Queue = (Join-Path $root 'queue'); Mutex = "Local\test-$testId" }
$null = [IO.Directory]::CreateDirectory($Gate.Queue)

function Assert($Condition, $Message)
{
    if (!$Condition) { throw "FAILED: $Message ($root)" }
}

function Test-Survivor($Id) { $Id -eq $script:survivor }
$script:survivor = ''
function Get-Now { $script:epoch.AddSeconds($sim.Now) }
$script:epoch = [datetimeoffset]'2030-01-01T00:00:00Z'
$sim = @{ Now = 0 }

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
$script:survivor = $a.Id
$a.Stream.Dispose()
Assert (!(Update-Queue $b head)) 'surviving child keeps gate closed'
Assert (!(Update-Queue $test local)) 'no overlap after owner crash'
$script:survivor = ''
Assert (!(Update-Queue $b head)) 'queued local work goes first'
Assert (Update-Queue $test local) 'queued test restored'
Assert (Update-Queue $b head) 'next worktree may prompt'
Assert ((Get-Content "$root\$($a.Id).jsonl" | ConvertFrom-Json).event -eq 'orphan-invalid') 'orphan trace'
Exit-Queue $test
Exit-Queue $b

# Exercise atomic job assignment with a synthetic executable, never a workload.
$jobId = New-QueueId
$job = [ReferenceChain.WindowsJob]::new($jobId)
try
{
    $job.Start((Join-Path $PSHOME 'pwsh.exe'), @('-NoProfile', '-NonInteractive', '-Command', 'exit 17'), $root)
    Assert ($job.WaitForRoot(30000)) 'synthetic process timeout'
    Assert ($job.ExitCode() -eq 17 -and $job.Read().Processes -eq 1) 'job accounting and exit status'
}
finally { $job.Dispose() }
Assert (![ReferenceChain.WindowsJob]::HasChildren($jobId)) 'job released'
$exitCode = Invoke-LocalWork (Join-Path $PSHOME 'pwsh.exe') @('-NoProfile', '-NonInteractive', '-Command', 'exit 23')
Assert ($exitCode -eq 23 -and @(Get-Queue).Count -eq 0) 'shared command exit status and release'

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

function Wait-Tick { $sim.Now++ }
function Get-AwakeTicks
{
    if ($sim.Case -eq 'lead-sleep' -and $sim.Now -gt 20) { return 200000000L }
    return $sim.Now * 10000000L
}
function Test-Interactive { !($sim.Case -eq 'session' -and $sim.Now -ge 1) }
function Show-Notice($Text, $Action)
{
    $sim.Action = $Action
    $sim.Prompts++
    $sim.Shown = $sim.Now
    $sim.Text = $Text
    $sim.Id = $Run.Id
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
            'close' { return 'dismissed' }
            'silence' { return }
            'expired' { $sim.Now += 30 }
            'malformed' { return 'yes' }
        }
        return $sim.Action
    }
    if ($sim.Case -eq 'lead' -and $sim.Now -eq 30) { return 'Cancel' }
    if ($sim.Case -in 'cancel', 'window' -and $sim.Starts -ge 1) { return 'Cancel' }
}
function Set-Notice($Text) {}
function Close-Notice {}
function Send-Release($Message) { $sim.Released++ }
function New-Observer { $sim.Observed = $sim.Now }
function Stop-Observer { $sim.Stopped++ }
function Read-Sensors
{
    $running = $Run.Phase -eq 'running'
    $sample = @{
        Total = $sim.Now * 10000000L; Busy = $sim.Tree
        AC = $true; Plan = 'fixed'; FreeMiB = 5000; Pages = 0; Frequency = 100; Limit = $null
        Activity = $false; Cpu = $sim.Tree; Active = 0
    }
    if ($sim.Case -eq 'cool' -and $sim.Now -le 70) { $sample.Frequency = 50 }
    if ($sim.Case -eq 'hot') { $sample.Frequency = 40 }
    if ($sim.Case -eq 'between' -and !$running -and $sim.Starts) { $sample.Busy += 1000000 }
    if ($running)
    {
        $sim.Tree += 9000000
        $sample.Cpu = $sample.Busy = $sim.Tree
        if ($sim.Now -lt $sim.Launch + 3) { $sample.Active = 1 }
        if ($sim.Starts -eq 2)
        {
            switch ($sim.Case)
            {
                'cpu' { $sample.Busy += 1000000 }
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
    $sim.Labels += $Label
}
function Get-VariantExitCode { if ($sim.Case -eq 'exit') { return 1 }; return 0 }

function Test-Case($Case, $Expected, $Starts = 0)
{
    $sim = @{
        Case = $Case; Now = 0; Starts = 0; Tree = 0L; Stopped = 0; Released = 0
        Prompts = 0; Labels = @(); Observed = 0
    }
    $plan = New-Plan | ConvertTo-Json | ConvertFrom-Json -AsHashtable -DateKind String
    if ($Case -in 'window', 'missed-reminder')
    {
        $plan.Profile = 'S1'
        $plan.DurationSeconds = 14400
        $plan.StartUtc = '2030-01-01T00:05:00Z'
        $plan.EndUtc = '2030-01-01T17:00:00Z'
    }
    if ($Case -eq 'drain')
    {
        $local = Enter-Queue (New-QueueId) -Local
        Assert (Update-Queue $local local) 'active local build'
    }
    $failure = ''
    try { $null = Invoke-Reservation $plan }
    catch { $failure = $_.Exception.Message }
    finally { if ($Case -eq 'drain') { Exit-Queue $local } }
    Assert ($sim.ContainsKey('Id')) "$Case did not reach notice: $failure"
    $raw = Get-Content "$root\$($sim.Id).jsonl"
    $rows = @($raw | ConvertFrom-Json)
    $events = $rows.event
    Assert ($sim.Stopped -eq 1 -and $sim.Released -eq 1 -and $events[-1] -eq 'released') "$Case release"
    Assert ($sim.Starts -eq $Starts) "$Case launched $($sim.Starts): $failure"
    Assert (@(Get-Queue).Count -eq 0) "$Case leaked lease"
    Assert (!($raw -match 'Private host details')) 'no exception text in trace'
    if ($Expected -eq 'complete')
    {
        Assert (!$failure -and $rows[-1].result -eq 'complete') "$Case $failure"
        Assert (($sim.Labels | Sort-Object -Unique).Count -eq 4) 'unique labels'
        Assert ($sim.Observed -eq 61 -and $sim.Prompts -eq 1) 'one acknowledgement and 60-second lead'
        Assert ($events.IndexOf('notice-accepted') -lt $events.IndexOf('blocking')) 'acknowledgement before blocking'
        $launches = @($rows | Where-Object event -eq launch)
        $first = if ($Case -eq 'cool') { 130 } else { 121 }
        Assert (([datetimeoffset]$launches[0].utc - $epoch).TotalSeconds -eq $first) 'continuous quiet before launch'
        Assert ($rows[-1].samples -ge 252 -and $rows[-1].observerWallMs -gt 0) 'observer costs'
        $control = ($rows | Where-Object event -eq sample | Measure-Object -Property treeCpuMs -Sum).Sum
        Assert ($control -eq 10800) 'synthetic process CPU separate from observer'
        Write-Host "Synthetic tree CPU: $control ms; observer wall: $($rows[-1].observerWallMs) ms; wrapper CPU: $($rows[-1].wrapperCpuMs) ms"
    }
    else
    {
        Assert ($failure -like "Inconclusive: $Expected *" -and $rows[-1].result -eq 'invalid') "$Case $failure"
        Assert ($rows[-2].reason -eq $Expected) "$Case invalid reason"
        if ('notice-accepted' -notin $events -and 'reminder-accepted' -notin $events)
        {
            Assert ('blocking' -notin $events) "$Case must not block"
        }
    }
    if ($Case -eq 'window')
    {
        Assert ($sim.Prompts -eq 2 -and $sim.Observed -eq 300 -and $sim.Text.Contains('Four hours')) 'S1 timing'
        Assert (([datetimeoffset]($rows | Where-Object event -eq blocking).utc - $epoch).TotalSeconds -eq 300) 'no early S1 blocking'
    }
    Write-Host "$Case : $Expected"
}

Test-Case normal complete 4
Test-Case cool complete 4
Test-Case missing missed
Test-Case close deferred
Test-Case defer deferred
Test-Case malformed deferred
Test-Case reject cancelled
Test-Case silence expired
Test-Case expired expired
Test-Case session session-changed
Test-Case lead cancelled-or-session-changed
Test-Case lead-sleep sleep-or-monitor-gap
Test-Case drain drain-timeout
Test-Case hot cooling-timeout
Test-Case cancel cancelled-or-session-changed 1
Test-Case exit driver-failed 1
Test-Case cpu competing-load 2
Test-Case between competing-load 1
Test-Case invalid-sensor sensor-lost 2
Test-Case user activity 2
Test-Case pages paging 2
Test-Case plan power-plan 2
Test-Case power power 2
Test-Case lost unavailable 2
Test-Case sleep sleep-or-monitor-gap 2
Test-Case short incomplete 2
Test-Case timeout variant-timeout 2
Test-Case window cancelled-or-session-changed 1
Test-Case missed-reminder missed

foreach ($change in @(
    @{ Seed = -1 }, @{ CoolingSeconds = 60 }, @{ Ticket = "PROF-1`n" }, @{ Workload = 'W16' },
    @{ Binaries = @{ C = 'missing' } }, @{ DurationSeconds = '2' }, @{ Driver = 'relative.ps1' },
    @{ Profile = 'S1'; DurationSeconds = 14400; StartUtc = '2030-01-01T00:05:00Z'; EndUtc = '2030-01-01T00:06:00Z' }
))
{
    $bad = New-Plan
    foreach ($key in $change.Keys) { $bad[$key] = $change[$key] }
    $rejected = $false
    try { Assert-Plan $bad } catch { $rejected = $true }
    Assert $rejected "invalid plan: $($change.Keys)"
}
Write-Host "Synthetic tests passed. Traces: $root"
