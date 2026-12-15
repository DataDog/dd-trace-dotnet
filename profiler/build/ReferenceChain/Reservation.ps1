$LeadSeconds = 60
$PromptSeconds = 30
$ReminderSeconds = $LeadSeconds + 2 * $PromptSeconds
$SampleSeconds = 1
$QuietSeconds = 60
$MaxGapSeconds = 2
$MaxGapTicks = $MaxGapSeconds * [timespan]::TicksPerSecond
$ClockStepTolerance = [timespan]::FromMilliseconds(500).Ticks
$ClockDriftPpm = 100
$S1Duration = [timespan]::FromHours(4)

function Get-Now { [datetimeoffset]::UtcNow }
function Wait-Tick { Start-Sleep -Milliseconds 200 }

function Write-Trace($Event, $Data = @{}, $Id = $Run.Id)
{
    $row = @{ utc = (Get-Now).ToString('o'); block = $Id; event = $Event } + $Data
    [IO.File]::AppendAllText((Join-Path $Gate.Root "$Id.jsonl"), ($row | ConvertTo-Json -Compress -Depth 4) + "`n")
}

function Assert-Plan($Plan)
{
    if ($Plan -isnot [Collections.IDictionary] -or $Plan.Ticket -cnotmatch '\APROF-[1-9]\d{0,7}\z' -or
        $Plan.Workload -cnotmatch '\AW([0-9]|1[0-5])\z' -or $Plan.Scale -cnotmatch '\A[a-zA-Z0-9]{1,16}\z' -or
        $Plan.Profile -cnotmatch '\A[a-zA-Z0-9_]{1,48}\z' -or $Plan.Binaries -isnot [Collections.IDictionary] -or
        $Plan.Binaries.Count -notin 3, 4 -or 'B0' -cnotin $Plan.Binaries.Keys -or
        'P' -cnotin $Plan.Binaries.Keys -or 'C' -cnotin $Plan.Binaries.Keys -or
        ($Plan.Binaries.Count -eq 4 -and 'B0m' -cnotin $Plan.Binaries.Keys))
    {
        throw 'Invalid ticket, workload, profile, scale or comparator set.'
    }
    $stringFields = 'Ticket', 'Workload', 'Scale', 'Profile', 'Driver'
    $scheduledFields = 'StartUtc', 'EndUtc'
    foreach ($key in $stringFields)
    {
        if ($Plan[$key] -isnot [string]) { throw "Expected string: $key" }
    }
    foreach ($path in @($Plan.Driver) + @($Plan.Binaries.Values))
    {
        if ($path -isnot [string] -or ![IO.Path]::IsPathFullyQualified($path) -or ![IO.File]::Exists($path))
        {
            throw 'Expected absolute paths to prepared files.'
        }
    }
    if ([IO.Path]::GetExtension($Plan.Driver) -ne '.ps1') { throw 'Expected PowerShell driver.' }
    $bounds = @{
        Seed = @(0, 2147483647); DurationSeconds = @(1, $S1Duration.TotalSeconds); WarmupSeconds = @(1, 3600)
        OverheadSeconds = @(1, 1800); DrainSeconds = @(1, 1800); CoolingSeconds = @(($QuietSeconds + $SampleSeconds), 1800)
        FreeMiB = @(1, 1048576); MaxExternalPercent = @(1, 50); MaxPagesPerSecond = @(0, 100000)
        MinFrequencyPercent = @(1, 500)
    }
    foreach ($key in $bounds.Keys)
    {
        $value = $Plan[$key]
        if (($value -isnot [long] -and $value -isnot [int]) -or $value -lt $bounds[$key][0] -or $value -gt $bounds[$key][1])
        {
            throw "Invalid integer: $key"
        }
    }
    $scheduled = $Plan.Profile -match '^S1(_|$)'
    $allowed = $stringFields + 'Binaries' + @($bounds.Keys)
    if ($scheduled) { $allowed += $scheduledFields }
    foreach ($key in $Plan.Keys)
    {
        if ($key -cnotin $allowed) { throw 'Unexpected plan field.' }
    }
    $Plan.Scheduled = $scheduled
    $Plan.Budget = $Plan.DurationSeconds + $Plan.WarmupSeconds + $Plan.OverheadSeconds
    $Plan.Total = $Plan.DrainSeconds + $Plan.Binaries.Count * ($Plan.CoolingSeconds + $Plan.Budget)
    if ($Plan.Scheduled)
    {
        foreach ($key in $scheduledFields)
        {
            $Plan[$key] = [datetimeoffset]::ParseExact($Plan[$key], "yyyy-MM-dd'T'HH:mm:ss'Z'", $null, 'AssumeUniversal')
        }
        if ($Plan.DurationSeconds -ne $S1Duration.TotalSeconds -or $Plan.StartUtc -le (Get-Now).AddSeconds($ReminderSeconds + 2 * $PromptSeconds) -or
            ($Plan.EndUtc - $Plan.StartUtc).TotalSeconds -lt $Plan.Total)
        {
            throw "S1 needs advance approval and $($S1Duration.TotalHours) hours per variant plus overhead."
        }
    }
}

function Assert-Clock
{
    $awake = Get-AwakeTicks
    $now = Get-Now
    $step = $awake - $Run.LastTick
    $wallStep = ($now - $Run.LastClock).Ticks
    $elapsed = $awake - $Run.AwakeStart
    # UTC can slew relative to the hardware clock over a long S1 run. Allow
    # gradual drift, but never increase the tolerance for a single sleep/step.
    $drift = [math]::Abs(($now - $Run.ClockStart).Ticks - $elapsed)
    if ($step -lt 0 -or $wallStep -lt 0 -or $step -gt $MaxGapTicks -or
        [math]::Abs($wallStep - $step) -gt $ClockStepTolerance -or
        $drift -gt $ClockStepTolerance + $elapsed * $ClockDriftPpm / 1e6)
    {
        throw 'sleep-or-monitor-gap'
    }
    $Run.LastTick = $awake
    $Run.LastClock = $now
}

function Set-Decision($Choice)
{
    # DoEvents may dispatch several clicks before we read the decision.
    # A refusal overrides approval and cannot be undone by a later click.
    if ($Choice -in 'Cancel', 'dismissed', 'Defer' -or (!$Run.Accepted -and $null -eq $Run.Decision))
    {
        $Run.Decision = $Choice
    }
}

function Request-Permission($Stage)
{
    $now = Get-Now
    $Run.Accepted = $false
    $Run.LastClock = $Run.ClockStart = $now
    $Run.LastTick = $Run.AwakeStart = Get-AwakeTicks
    $action = if ($Stage -eq 'schedule') { 'Approve window' } else { "Start after $LeadSeconds seconds" }
    $earliest = if ($Plan.Scheduled) { $Plan.StartUtc } else { $now.AddSeconds($LeadSeconds) }
    $Run.End = if ($Plan.Scheduled) { $Plan.EndUtc } else { $earliest.AddSeconds($PromptSeconds + $Plan.Total) }
    $pause = if ($Plan.Scheduled) { 'when the approved window starts' } else { 'after confirmation' }
    $minutes = [math]::Ceiling($Plan.Total / 60)
    $message = @"
$Stage · $($Plan.Ticket) · $($Plan.Workload) · $($Plan.Profile) · $($Run.Order -join ', ')
Earliest: $($earliest.ToString('u')) · Finish by: $($Run.End.ToString('u'))
Up to $minutes min including drain, cooling, warm-up and one run per variant
($($Plan.DurationSeconds) seconds each), plus $LeadSeconds seconds to cancel.
Participating builds, tests, indexing and exploratory work will wait $pause.
Please leave the laptop idle. Close or Cancel to stop. No answer in $PromptSeconds seconds defers.
"@
    if ($Plan.Scheduled) { $message += "`n$($S1Duration.TotalHours) hours per variant. Reminder confirmation required before the window." }
    $expiry = $now.AddSeconds($PromptSeconds)
    try { $delivered = Show-Notice $message $action }
    catch { $delivered = $false }
    if (!$delivered)
    {
        Write-Trace "$Stage-missed"
        throw 'missed'
    }
    Write-Trace "$Stage-delivered"
    do
    {
        $decision = Read-Decision
        if (!(Test-Interactive)) { throw 'session-changed' }
        if ((Get-Now) -ge $expiry) { throw 'expired' }
        Assert-Clock
        if ($decision -ceq $action)
        {
            # Ignore a queued second approval, but keep listening for refusals.
            $Run.Accepted = $true
            $Run.Decision = $null
            Write-Trace "$Stage-accepted"
            return
        }
        if ($decision -ceq 'Cancel') { throw 'cancelled' }
        if ($null -ne $decision) { throw 'deferred' }
        Wait-Tick
    } while ($true)
}

function Assert-Available
{
    if ((Read-Decision) -or !(Test-Interactive)) { throw 'cancelled-or-session-changed' }
    Assert-Clock
    if ((Get-Now) -ge $Run.End) { throw 'deadline' }
}

function Wait-Head($Lease, $Deadline)
{
    while (!(Update-Queue $Lease head))
    {
        if ((Get-Now) -ge $Deadline) { throw 'missed-slot' }
        Wait-Tick
    }
    if ((Get-Now) -ge $Deadline) { throw 'missed-slot' }
}

function Wait-Window
{
    $booking = Enter-Queue $Run.Id
    try
    {
        Wait-Head $booking $Plan.StartUtc.AddSeconds(-$ReminderSeconds - $PromptSeconds)
        Request-Permission schedule
    }
    finally { Exit-Queue $booking }

    Set-Notice "Scheduled. Local work may continue. Reminder before $($Plan.StartUtc.ToString('u'))."
    while ((Get-Now) -lt $Plan.StartUtc.AddSeconds(-$ReminderSeconds))
    {
        Assert-Available
        Wait-Tick
    }
    Assert-Available
    Close-Notice
}

function Get-Observation
{
    $timer = [Diagnostics.Stopwatch]::StartNew()
    $current = Read-Sensors
    $current.CompletedTick = Get-AwakeTicks
    $current.Time = Get-Now
    $previous = $Run.Previous
    $Run.Previous = $current
    if (!$current.AC) { throw 'power' }
    if ($current.CpuBefore -lt 0 -or $current.CpuAfter -lt $current.CpuBefore) { throw 'sensor-lost' }
    if (!$previous) { return }
    $elapsed = ($current.Time - $previous.Time).TotalSeconds
    # Bound the gap even if either CPU call was interrupted, or the other
    # sensors finished late and masked the interval between CPU readings.
    $cpuGap = $current.CpuEndTick - $previous.CpuStartTick
    $completionGap = $current.CompletedTick - $previous.CompletedTick
    $total = $current.Total - $previous.Total
    if ($elapsed -le 0 -or $elapsed -gt $MaxGapSeconds -or $total -le 0 -or
        $cpuGap -le 0 -or $cpuGap -gt $MaxGapTicks -or $completionGap -le 0 -or $completionGap -gt $MaxGapTicks)
    {
        throw 'sleep-or-monitor-gap'
    }
    # Only subtract CPU known to fall inside the two host snapshots. Keep the
    # consecutive after-to-after delta for total tree cost, including the edges.
    $inside = $current.CpuBefore - $previous.CpuAfter
    if ($inside -lt 0) { throw 'sensor-lost' }
    $jobCpu = $current.CpuAfter - $previous.CpuAfter
    $external = [math]::Max(0.0, 100.0 * ($current.Busy - $previous.Busy - $inside) / $total)
    $row = @{
        variant = $Run.Variant; phase = $Run.Phase; externalPercent = $external
        cpuGapUpperBoundMs = $cpuGap / [timespan]::TicksPerMillisecond
        treeCpuMs = $jobCpu / 1e4; pagesPerSecond = $current.Pages; freeMiB = $current.FreeMiB
        frequencyPercent = $current.Frequency; performanceLimitPercent = $current.Limit
        activity = $current.Activity; ac = $current.AC; plan = $current.Plan
    }
    Write-Trace sample $row
    $Run.ObserverMs += $timer.Elapsed.TotalMilliseconds
    $Run.Samples++
    if ($current.Plan -ne $previous.Plan) { throw 'power-plan' }
    if ($current.Activity) { throw 'activity' }
    if (![double]::IsFinite($current.Pages) -or ![double]::IsFinite($current.Frequency) -or
        $current.Pages -lt 0 -or $current.Frequency -le 0 -or $jobCpu -lt 0) { throw 'sensor-lost' }
    if ($external -gt $Plan.MaxExternalPercent) { return 'competing-load' }
    if ($current.Pages -gt $Plan.MaxPagesPerSecond) { return 'paging' }
    if ($Run.Phase -eq 'cooling' -and
        ($current.FreeMiB -lt $Plan.FreeMiB -or $current.Frequency -lt $Plan.MinFrequencyPercent))
    {
        return 'cooling'
    }
}

function Wait-Sample
{
    do
    {
        Wait-Tick
        Assert-Available
        # LastTick was read before this nonblocking root-handle check. A late
        # poll cannot credit time after exit, even if descendants are active.
        if ($Run.Phase -eq 'running' -and $null -eq $Run.MinimumProven -and $Run.LastTick -ge $Run.MinimumTick)
        {
            $Run.MinimumProven = Test-DriverRunning
        }
        $delta = ((Get-Now) - $Run.Previous.Time).TotalSeconds
        if ($delta -lt 0) { throw 'clock-changed' }
    } while ($delta -lt $SampleSeconds)
    Get-Observation
}

function Invoke-Variant($Variant)
{
    $Run.Variant = $Variant
    $Run.Phase = 'cooling'
    $label = "rc-m0-$Variant-$($Plan.Workload)-$($Plan.Scale)-$($Plan.Profile)-$($Plan.Seed)-$($Run.Id)"
    Write-Trace cooling @{ label = $label }
    Set-Notice "Cooling before $Variant"
    $quietStart = Get-AwakeTicks
    $deadline = (Get-Now).AddSeconds($Plan.CoolingSeconds)
    do
    {
        $reason = Wait-Sample
        if ($reason)
        {
            if ($Run.Started -and $reason -ne 'cooling') { throw $reason }
            $quietStart = Get-AwakeTicks
        }
        if ((Get-Now) -gt $deadline) { throw 'cooling-timeout' }
    } while ($Run.Previous.CpuStartTick - $quietStart -lt $QuietSeconds * [timespan]::TicksPerSecond)

    $Run.Phase = 'running'
    Set-Notice "Running $Variant"
    Assert-Available
    Write-Trace launch-requested @{ label = $label }
    # Trace I/O can stall. Pump cancellation and recheck the window after it.
    Assert-Available
    $deadline = (Get-Now).AddSeconds($Plan.Budget)
    if ($deadline -gt $Run.End) { throw 'insufficient-window' }
    Start-Variant $Variant $label
    # Anchor only after process creation returns. UTC is for scheduling and
    # diagnostics, not proof of elapsed work.
    $Run.MinimumTick = (Get-AwakeTicks) + [timespan]::FromSeconds($Plan.DurationSeconds + $Plan.WarmupSeconds).Ticks
    $Run.MinimumProven = $null
    $Run.Started = $true
    Write-Trace launch @{ label = $label }
    do
    {
        $reason = Wait-Sample
        if ($reason) { throw $reason }
        if ((Get-Now) -gt $deadline) { throw 'variant-timeout' }
    } while ($Run.Previous.Active)
    if ((Get-VariantExitCode) -ne 0) { throw 'driver-failed' }
    if (!$Run.MinimumProven) { throw 'incomplete' }
    $lifetime = Get-VariantLifetime
    Write-Trace finished @{ label = $label; driverLifetimeMs = $lifetime.TotalMilliseconds }
}

function Stop-Observer
{
    if ($Run.Job) { $Run.Job.Dispose() }
    foreach ($counter in $Run.Pages, $Run.Frequency, $Run.Limit)
    {
        if ($counter) { $counter.Dispose() }
    }
}

function Invoke-Reservation($Plan)
{
    Assert-Plan $Plan
    $random = [Random]::new($Plan.Seed)
    $order = @($Plan.Binaries.Keys | Sort-Object | Sort-Object { $random.Next() })
    $Run = @{
        Id = New-QueueId; Order = $order; ObserverMs = 0.0; Samples = 0
        Decision = $null; Form = $null; Job = $null; Pages = $null; Frequency = $null; Limit = $null
        Previous = $null; Variant = $null; Phase = $null; Started = $false
    }
    $lease = $null
    $blocked = $false
    $result = 'invalid'
    Write-Trace requested @{
        order = $order; seed = $Plan.Seed; budgetSeconds = $Plan.Total
        maxExternalPercent = $Plan.MaxExternalPercent; maxPagesPerSecond = $Plan.MaxPagesPerSecond
        minFrequencyPercent = $Plan.MinFrequencyPercent; freeMiB = $Plan.FreeMiB
        coolingSeconds = $Plan.CoolingSeconds; drainSeconds = $Plan.DrainSeconds
        sampleSeconds = $SampleSeconds; maxGapSeconds = $MaxGapSeconds
    }
    try
    {
        if ($Plan.Scheduled) { Wait-Window }
        $lease = Enter-Queue $Run.Id
        $limit = if ($Plan.Scheduled) { $Plan.StartUtc.AddSeconds(-$LeadSeconds - $PromptSeconds) } else { (Get-Now).AddHours(24) }
        Wait-Head $lease $limit
        if ($Plan.Scheduled) { Request-Permission reminder } else { Request-Permission notice }
        Assert-Available
        $lead = (Get-AwakeTicks) + [timespan]::FromSeconds($LeadSeconds).Ticks
        if ($Plan.Scheduled)
        {
            if ((Get-Now).AddSeconds($LeadSeconds) -gt $Plan.StartUtc) { throw 'missed-slot' }
            Set-Notice "Local work stays open until $($Plan.StartUtc.ToString('u'))."
            while ((Get-Now) -lt $Plan.StartUtc)
            {
                Wait-Tick
                Assert-Available
            }
            if (($Run.End - (Get-Now)).TotalSeconds -lt $Plan.Total) { throw 'insufficient-window' }
        }
        if (!(Update-Queue $lease active)) { throw 'lost-lease' }
        $blocked = $true
        Write-Trace blocking
        while ((Get-AwakeTicks) -lt $lead)
        {
            Set-Notice "Local work queued. Drain in $([math]::Ceiling(($lead - (Get-AwakeTicks)) / 1e7)) seconds."
            Wait-Tick
            Assert-Available
        }
        Set-Notice 'Waiting for active local work to finish.'
        Write-Trace draining
        $deadline = (Get-Now).AddSeconds($Plan.DrainSeconds)
        while ($true)
        {
            $drained = Update-Queue $lease drained
            if ((Get-Now) -ge $deadline) { throw 'drain-timeout' }
            if ($drained) { break }
            Wait-Tick
            Assert-Available
        }
        Write-Trace exclusive
        New-Observer
        $self = [Diagnostics.Process]::GetCurrentProcess()
        $baseline = $self.TotalProcessorTime
        Get-Observation
        foreach ($variant in $order) { Invoke-Variant $variant }
        Assert-Available
        $result = 'complete'
    }
    catch
    {
        # Only controlled reason codes enter the archive, never exception text or command lines.
        $codes = @(
            'missed', 'session-changed', 'expired', 'cancelled', 'deferred', 'cancelled-or-session-changed',
            'deadline', 'missed-slot', 'power', 'sleep-or-monitor-gap', 'clock-changed', 'power-plan', 'activity',
            'sensor-lost', 'cooling-timeout', 'insufficient-window', 'competing-load', 'paging', 'variant-timeout',
            'driver-failed', 'incomplete', 'lost-lease', 'drain-timeout', 'queue-unavailable', 'malformed-queue'
        )
        $reason = if ($_.Exception.Message -cin $codes) { $_.Exception.Message } else { 'unavailable' }
        Write-Trace invalid @{ reason = $reason }
        throw "Inconclusive: $reason ($($Run.Id))"
    }
    finally
    {
        try
        {
            try { Stop-Observer }
            catch
            {
                # A failed job drain cannot authorize release by name.
                if ($lease) { $lease.Stream.Dispose() }
                throw
            }
            if ($lease) { Exit-Queue $lease }
        }
        finally
        {
            try { Close-Notice }
            catch { Write-Warning 'Could not close the reservation notice.' }
        }
        $cpu = if ($Run.Previous) { ($self.TotalProcessorTime - $baseline).TotalMilliseconds }
        if ($Run.Previous) { $self.Dispose() }
        $notification = 'not-owner'
        if ($blocked)
        {
            try { $notification = Send-Release "Block $result. This reservation ended; queued work can resume." }
            catch { $notification = 'failed' }
        }
        # The gate has no matched control series or output comparison. A valid
        # reservation is never itself a performance or equivalence decision.
        Write-Trace released @{
            result = $result; notification = $notification; samples = $Run.Samples
            observerWallMs = $Run.ObserverMs; wrapperCpuMs = $cpu
            verdict = 'inconclusive'
            verdictReason = if ($result -eq 'complete') { 'controls-overhead-and-parity-unverified' } else { 'invalid-block' }
        }
    }
    return $Run.Id
}
