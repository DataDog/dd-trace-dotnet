function New-QueueId { [guid]::NewGuid().ToString('N') }

function Test-Elevated
{
    $identity = [Security.Principal.WindowsIdentity]::GetCurrent()
    try
    {
        $principal = [Security.Principal.WindowsPrincipal]::new($identity)
        return $principal.IsInRole([Security.Principal.WindowsBuiltInRole]::Administrator)
    }
    finally { $identity.Dispose() }
}

function New-GateDirectory($Path)
{
    [IO.Directory]::CreateDirectory($Path)
}

function Initialize-LaptopGate
{
    if ($null -ne $env:DD_REFERENCECHAIN_GATE_ACTIVE) { throw 'Nested laptop wrappers are not supported.' }
    if (Test-Elevated) { throw 'Run the laptop wrapper without elevation.' }
    # Validate the root before creating anything beneath it.
    foreach ($path in $Gate.Root, $Gate.Queue)
    {
        $directory = New-GateDirectory $path
        if ($directory.Attributes -band [IO.FileAttributes]::ReparsePoint)
        {
            throw 'Laptop gate directories must not be reparse points.'
        }
    }
}

# Only queue mutations run under the mutex. File handles, not timestamps,
# establish ownership even if the wrapper crashes while holding the mutex.
function Invoke-QueueLock([scriptblock] $Action)
{
    $mutex = [Threading.Mutex]::new($false, $Gate.Mutex)
    try
    {
        try { $held = $mutex.WaitOne(2000) }
        catch [Threading.AbandonedMutexException] { $held = $true }
        if (!$held) { throw 'queue-unavailable' }
        try { & $Action }
        finally { $mutex.ReleaseMutex() }
    }
    finally { $mutex.Dispose() }
}

function Test-Survivor($Id)
{
    [ReferenceChain.WindowsJob]::HasChildren($Id)
}

function Write-RecoveryTrace($Id, $Event)
{
    try { Write-Trace $Event @{} $Id }
    catch { Write-Warning 'Orphan trace unavailable. Retained the invalidation marker.' -WarningAction Continue }
}

function Get-Queue
{
    foreach ($path in [IO.Directory]::GetFiles($Gate.Queue) | Sort-Object)
    {
        if ([IO.Path]::GetFileName($path) -cnotmatch '\A([0-9]{19})-([0-9a-f]{32})\.(waiting|active|queued|local|blocked)\z')
        {
            throw 'malformed-queue'
        }

        $row = @{ Sequence = [long]$Matches[1]; Id = $Matches[2]; State = $Matches[3]; Path = $path }
        if ($row.State -eq 'blocked')
        {
            $row
            continue
        }
        try
        {
            $probe = [IO.File]::Open($path, 'Open', 'Read', 'Delete')
            $probe.Dispose()
        }
        catch [IO.IOException]
        {
            if (($_.Exception.HResult -band 65535) -ne 32) { throw }
            $row
            continue
        }

        # Only active/local leases can have launched a process. Windows can
        # remove the job name before the last descendant finishes exiting.
        if ($row.State -in 'active', 'local' -or (Test-Survivor $row.Id))
        {
            $row.State = 'blocked'
            $row.Path = [IO.Path]::ChangeExtension($path, 'blocked')
            [IO.File]::Move($path, $row.Path)
            Write-RecoveryTrace $row.Id 'orphan-invalid'
            Write-Warning "Manual process-tree verification required: $([IO.Path]::GetFileName($row.Path))" -WarningAction Continue
            $row
            continue
        }
        [IO.File]::Move($path, (Join-Path $Gate.Root "$($row.Id).abandoned"))
        if ($row.State -eq 'waiting') { Write-RecoveryTrace $row.Id 'orphan-invalid' }
    }
}

function Resolve-AbandonedLease([string] $Name, [switch] $TreeExitVerified)
{
    if (!$TreeExitVerified) { throw 'Verify process-tree exit before releasing a blocked lease.' }
    if ($Name -cnotmatch '\A[0-9]{19}-([0-9a-f]{32})\.blocked\z') { throw 'Expected the exact blocked lease filename.' }
    $id = $Matches[1]
    Invoke-QueueLock {
        $path = Join-Path $Gate.Queue $Name
        # The same sharing probe as Get-Queue rejects an owned lease. Keep
        # it open through the move and never sweep or release other rows.
        $probe = [IO.File]::Open($path, 'Open', 'Read', 'Delete')
        try
        {
            if (Test-Survivor $id) { throw 'child-still-running' }
            [IO.File]::Move($path, (Join-Path $Gate.Root "$id.abandoned"))
            Write-RecoveryTrace $id 'manual-release'
        }
        finally { $probe.Dispose() }
    }
}

function Enter-Queue($Id, [switch] $Local)
{
    Invoke-QueueLock {
        $rows = @(Get-Queue)
        $sequence = if ($rows.Count) { $rows[-1].Sequence + 1 } else { 1 }
        $state = if ($Local) { 'queued' } else { 'waiting' }
        $path = Join-Path $Gate.Queue ('{0:d19}-{1}.{2}' -f $sequence, $Id, $state)
        @{ Path = $path; Id = $Id; Stream = [IO.File]::Open($path, 'CreateNew', 'Write', 'Delete') }
    }
}

function Update-Queue($Lease, [ValidateSet('local', 'head', 'active', 'drained')] $Step)
{
    Invoke-QueueLock {
        $rows = @(Get-Queue)
        if ($Lease.Path -notin $rows.Path) { throw 'lost-lease' }
        if ('blocked' -in $rows.State) { return $false }
        if ($Step -eq 'drained')
        {
            return $Lease.Path.EndsWith('.active') -and 'local' -notin $rows.State
        }
        if ('active' -in $rows.State) { return $false }
        if ($Step -ne 'local')
        {
            $waiting = @($rows | Where-Object State -eq 'waiting')
            if ($waiting[0].Id -ne $Lease.Id) { return $false }
            if ($Step -eq 'head') { return 'queued' -notin $rows.State }
        }
        $next = [IO.Path]::ChangeExtension($Lease.Path, $Step)
        [IO.File]::Move($Lease.Path, $next)
        $Lease.Path = $next
        return $true
    }
}

function Remove-RetiredLease($Path)
{
    [IO.File]::Delete($Path)
}

function Exit-Queue($Lease)
{
    $released = $null
    try
    {
        $released = Invoke-QueueLock {
            if (Test-Survivor $Lease.Id) { throw 'child-still-running' }
            # A booking and its run have one block ID but retire distinct files.
            $path = Join-Path $Gate.Root "$($Lease.Id)-$(New-QueueId).released"
            [IO.File]::Move($Lease.Path, $path)
            return $path
        }
    }
    finally
    {
        $Lease.Stream.Dispose()
        # The move, not deletion of the retired file, releases admission.
        if ($released)
        {
            try { Remove-RetiredLease $released }
            catch [IO.IOException], [UnauthorizedAccessException]
            {
                Write-Warning 'Could not delete a retired laptop lease.' -WarningAction Continue
            }
        }
    }
}

function Invoke-LocalWork($Executable, $Arguments)
{
    $apps = @(Get-Command $Executable -CommandType Application -ErrorAction Stop)
    if ($apps.Count -ne 1 -or $apps[0].Extension -ne '.exe') { throw 'Specify one executable.' }

    $id = New-QueueId
    $lease = Enter-Queue $id -Local
    $job = $null
    try
    {
        while (!(Update-Queue $lease local)) { Start-Sleep -Seconds 1 }
        $job = [ReferenceChain.WindowsJob]::new($id)
        $job.Start($apps[0].Source, $Arguments, $PWD.ProviderPath)
        # Wait on the command handle; poll accounting only for descendants
        # that outlive it. Bounded waits let PowerShell handle cancellation.
        while (!$job.WaitForRoot(500)) { continue }
        while ($job.Read().Active) { Start-Sleep -Milliseconds 200 }
        # PowerShell exit expects Int32. Preserve all bits of the Windows DWORD.
        return [BitConverter]::ToInt32([BitConverter]::GetBytes($job.ExitCode()), 0)
    }
    finally
    {
        # A failed drain closes the job handle too. Leave the lease for verification.
        try { if ($job) { $job.Dispose() } }
        catch { $lease.Stream.Dispose(); throw }
        Exit-Queue $lease
    }
}
