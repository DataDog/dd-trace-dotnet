#requires -Version 7.5
# Synthetic processes only. No production queue, Windows observer or dialog.
param(
    [Parameter(Mandatory)][string] $Scratch,
    [ValidateSet('parent', 'owner', 'child', 'descendant', 'shared', 'incomplete-owner', 'incomplete-child')][string] $Role = 'parent',
    [ValidatePattern('\A[0-9a-f]{32}\z')][string] $Token
)

Set-StrictMode -Version Latest
$ErrorActionPreference = 'Stop'
$Scratch = [IO.Path]::GetFullPath($Scratch, $PWD.ProviderPath)
$pwsh = Join-Path $PSHOME 'pwsh.exe'
function Get-WorkerArguments($Kind)
{
    '-NoProfile', '-NonInteractive', '-File', $PSCommandPath, '-Scratch', $Scratch, '-Role', $Kind, '-Token', $Token
}

function Start-Worker($Kind)
{
    $info = [Diagnostics.ProcessStartInfo]::new($pwsh)
    foreach ($arg in Get-WorkerArguments $Kind) { $info.ArgumentList.Add($arg) }
    [Diagnostics.Process]::Start($info)
}

if ($Role -eq 'descendant')
{
    $ready = [Threading.EventWaitHandle]::OpenExisting("Local\$Token-ready")
    [IO.File]::WriteAllText((Join-Path $Scratch "$Token.pid"), "$PID")
    $null = $ready.Set()
    # A safety deadline, not a test synchronization mechanism.
    $null = [Threading.ManualResetEvent]::new($false).WaitOne(90000)
    exit 1
}
if ($Role -in 'child', 'incomplete-child')
{
    [IO.File]::WriteAllText((Join-Path $Scratch "$Token.root.pid"), "$PID")
    if ($Role -eq 'incomplete-child')
    {
        # The wrapper cannot acquire a handle for this earlier member at cancellation.
        & $pwsh -NoProfile -NonInteractive -Command 'exit 0'
        if ($LASTEXITCODE) { throw 'Synthetic short-lived member failed' }
    }
    $descendant = Start-Worker descendant
    $null = $descendant.WaitForExit(90000)
    exit 1
}

Add-Type -Path "$PSScriptRoot\WindowsJob.cs"
. "$PSScriptRoot\Gate.ps1"
. "$PSScriptRoot\Reservation.ps1"

function New-TestGate
{
    $root = Join-Path $Scratch "job-$Token"
    $queue = Join-Path $root 'queue'
    $null = [IO.Directory]::CreateDirectory($queue)
    @{ Root = $root; Queue = $queue; Mutex = "Local\$Token-queue" }
}

if ($Role -eq 'shared')
{
    $Gate = New-TestGate
    # Use the same strict-mode exit boundary as Invoke-Laptop. No actual crash.
    exit (Invoke-LocalWork $pwsh @('-NoProfile', '-NonInteractive', '-Command', 'exit -1073741819'))
}

if ($Role -in 'owner', 'incomplete-owner')
{
    $Gate = New-TestGate
    $cancel = [Threading.EventWaitHandle]::OpenExisting("Local\$Token-cancel")
    $script:seconds = 0
    function Get-Now { ([datetimeoffset]'2030-01-01Z').AddSeconds($script:seconds) }
    function Get-AwakeTicks { $script:seconds * [timespan]::TicksPerSecond }
    function Wait-Tick { $script:seconds++ }
    function Test-Interactive { $true }
    function Show-Notice($Text, $Action) { Set-Decision $Action; return $true }
    function Set-Notice {}
    function Close-Notice {}
    function Send-Release { 'synthetic' }
    function Read-Decision
    {
        if ($Run.Started)
        {
            if (!$cancel.WaitOne(60000)) { throw 'Test cancellation timed out' }
            Set-Decision Cancel
        }
        $Run.Decision
    }
    function New-Observer { $Run.Job = [ReferenceChain.WindowsJob]::new($Run.Id) }
    function Get-Observation { $Run.Previous = @{ Time = Get-Now; CpuStartTick = Get-AwakeTicks } }
    function Start-Variant
    {
        $kind = if ($Role -eq 'incomplete-owner') { 'incomplete-child' } else { 'child' }
        $Run.Job.Start($pwsh, (Get-WorkerArguments $kind), $Scratch)
    }

    try
    {
        $null = Invoke-Reservation @{
            Ticket = 'PROF-1'; Workload = 'W0'; Scale = '1'; Profile = 'test'
            Binaries = @{ B0 = $PSCommandPath; C = $PSCommandPath; P = $PSCommandPath }
            Driver = $PSCommandPath; Seed = 1; DurationSeconds = 2; WarmupSeconds = 1
            OverheadSeconds = 10; DrainSeconds = 10; CoolingSeconds = 75; FreeMiB = 1
            MaxExternalPercent = 5; MaxPagesPerSecond = 1; MinFrequencyPercent = 1
        }
    }
    catch
    {
        if ($Role -eq 'incomplete-owner' -and $_.Exception.GetBaseException().Message -like 'Incomplete process tree.*') { exit 0 }
        if ($_.Exception.Message -like 'Inconclusive: cancelled-or-session-changed *') { exit 0 }
        throw
    }
    throw 'Expected cancellation'
}

$Token = New-QueueId
$Gate = New-TestGate
$shared = Start-Worker shared
try
{
    if (!$shared.WaitForExit(30000)) { throw 'Shared wrapper timeout' }
    if ($shared.ExitCode -ne -1073741819 -or @(Get-Queue).Count -ne 0)
    {
        throw 'Shared wrapper failed to preserve synthetic 0xC0000005 or release its lease'
    }
}
finally
{
    if (!$shared.HasExited) { $shared.Kill($true); $null = $shared.WaitForExit(30000) }
    $shared.Dispose()
}

foreach ($mode in 'cancel', 'crash', 'incomplete')
{
    $Token = New-QueueId
    $Gate = New-TestGate
    $ready = [Threading.EventWaitHandle]::new($false, 'ManualReset', "Local\$Token-ready")
    $cancel = [Threading.EventWaitHandle]::new($false, 'ManualReset', "Local\$Token-cancel")
    $owner = $waiter = $child = $descendant = $null
    try
    {
        $owner = if ($mode -eq 'incomplete') { Start-Worker incomplete-owner } else { Start-Worker owner }
        if (!$ready.WaitOne(30000)) { throw "$mode descendant startup timeout" }
        $child = [Diagnostics.Process]::GetProcessById([int][IO.File]::ReadAllText((Join-Path $Scratch "$Token.root.pid")))
        $descendant = [Diagnostics.Process]::GetProcessById([int][IO.File]::ReadAllText((Join-Path $Scratch "$Token.pid")))
        # Retain both process handles before killing the wrapper.
        $null = $child.Handle
        $null = $descendant.Handle
        $waiter = Enter-Queue (New-QueueId) -Local
        $active = @(Get-Queue | Where-Object State -eq active)
        if ($active.Count -ne 1 -or !(Test-Survivor $active[0].Id) -or $descendant.HasExited -or (Update-Queue $waiter local))
        {
            throw "$mode expected a live job and a blocked waiter"
        }

        if ($mode -eq 'crash') { $owner.Kill() } else { $null = $cancel.Set() }
        if ($mode -ne 'cancel')
        {
            if (!$owner.WaitForExit(30000) -or (Update-Queue $waiter local)) { throw "$mode reopened admission" }
            if (!$child.WaitForExit(30000) -or !$descendant.WaitForExit(30000)) { throw 'Tree exit unverified' }
            if (Update-Queue $waiter local) { throw 'Tree exit alone reopened admission' }
            $blocked = [IO.Path]::ChangeExtension([IO.Path]::GetFileName($active[0].Path), 'blocked')
            Resolve-AbandonedLease $blocked -TreeExitVerified
        }
        if (![Threading.SpinWait]::SpinUntil([Func[bool]] { Update-Queue $waiter local }, 30000)) { throw "$mode waiter stuck" }
        if (!$descendant.HasExited) { throw "$mode waiter admitted before descendant exited" }
        $command = [ReferenceChain.WindowsJob]::new($waiter.Id)
        try
        {
            $command.Start($pwsh, @('-NoProfile', '-NonInteractive', '-Command', 'exit 0'), $Scratch)
            if (!$command.WaitForRoot(30000) -or $command.ExitCode()) { throw "$mode waiter failed" }
        }
        finally { $command.Dispose() }
        if (!$owner.WaitForExit(30000) -or ($mode -ne 'crash' -and $owner.ExitCode)) { throw "$mode owner failed" }
        $events = (Get-Content (Join-Path $Gate.Root "$($active[0].Id).jsonl") | ConvertFrom-Json).event
        if ($mode -ne 'cancel' -and ($events[-2] -ne 'orphan-invalid' -or 'released' -in $events)) { throw "Missing $mode invalidation" }
        $expected = if ($mode -eq 'cancel') { 'released' } else { 'manual-release' }
        if ($events[-1] -ne $expected) { throw "$mode missing $expected" }
        Write-Host "$mode : descendant exited before queued command resumed"
    }
    finally
    {
        if ($owner)
        {
            if (!$owner.HasExited) { $owner.Kill(); $null = $owner.WaitForExit(30000) }
            $owner.Dispose()
        }
        if ($child) { $child.Dispose() }
        if ($descendant) { $descendant.Dispose() }
        $ready.Dispose()
        $cancel.Dispose()
        if ($waiter) { Exit-Queue $waiter }
    }
}
