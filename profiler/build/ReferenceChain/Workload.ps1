function New-CleanStartInfo($Application)
{
    $start = [Diagnostics.ProcessStartInfo]::new($Application)
    $start.WorkingDirectory = Split-Path -Parent $Application
    $start.UseShellExecute = $false
    foreach ($key in @($start.Environment.Keys))
    {
        if ($key -match '^(DOTNET_|COMPlus_)(GC|Processor_Count|EnableDiagnostics|HeapVerify|STARTUP_HOOKS|.*PROFIL)|^(COR|CORECLR)_.*PROFIL|^REFERENCE_CHAIN_|^DD_((INTERNAL_)?PROFILING_|INTERNAL_USE_DEVELOPMENT_CONFIGURATION)')
        {
            $null = $start.Environment.Remove($key)
        }
    }
    return $start
}

function New-WorkloadStartInfo($Application, $Settings, $Environment, $Directory)
{
    $start = New-CleanStartInfo $Application
    $start.RedirectStandardOutput = $start.RedirectStandardError = $true
    $timeout = $Settings.DurationSeconds + $Settings.WarmupSeconds
    # Computer01 starts its timeout before the stream signals readiness. Budget
    # one second of setup in the gate overhead; never subtract setup from work.
    if ($Settings.Param -in 33, 34) { $timeout++ }
    foreach ($arg in '--scenario', '31', '--param', $Settings.Param, '--timeout', $timeout)
    {
        $start.ArgumentList.Add([string]$arg)
    }

    $envCopy = $start.Environment
    foreach ($key in $Environment.Keys) { $envCopy[$key] = $Environment[$key] }
    # Configuration::GetDefaultHeapSnapshotInterval selects 1 minute in
    # development and 5 minutes in production. Do not override the Live default.
    $envCopy['DD_INTERNAL_USE_DEVELOPMENT_CONFIGURATION'] = if ($Settings.Policy -eq 'Live') { 'false' } else { 'true' }
    $envCopy['DD_TRACE_LOG_DIRECTORY'] = Join-Path $Directory logs
    $envCopy['DD_INTERNAL_PROFILING_OUTPUT_DIR'] = Join-Path $Directory pprof
    $envCopy['DD_PROFILING_METRICS_FILEPATH'] = Join-Path $Directory metrics.json
    $envCopy['DOTNET_gcServer'] = [int]($Settings.Gc -eq 'Server')
    $envCopy['DOTNET_gcConcurrent'] = [int]($Settings.Background -eq 'On')
    if ($Settings.HeapCount) { $envCopy['DOTNET_GCHeapCount'] = $Settings.HeapCount.ToString('X') }
    if ($Settings.ManagedLimitBytes) { $envCopy['DOTNET_GCHeapHardLimit'] = $Settings.ManagedLimitBytes.ToString('X') }
    $envCopy['DD_PROFILING_HEAPSNAPSHOT_ENABLED'] = [int]($Settings.Mode -ne 'Disabled')
    $envCopy['DD_INTERNAL_PROFILING_HEAPSNAPSHOT_SKIP_TRAVERSAL'] = [int]($Settings.Mode -eq 'Histogram')
    if ($Settings.Policy -eq 'Forced' -and $Settings.Mode -ne 'Disabled')
    {
        $envCopy['DD_INTERNAL_PROFILING_HEAPSNAPSHOT_MEMORY_PRESSURE_THRESHOLD'] = '0'
        $envCopy['DD_INTERNAL_PROFILING_TEST_HEAPSNAPSHOT_INTERVAL'] = $Settings.SnapshotIntervalSeconds
    }
    if ($Settings.Param -ge 25)
    {
        $envCopy['REFERENCE_CHAIN_PROFILE'] = $Settings.Profile
        $envCopy['REFERENCE_CHAIN_SEED'] = $Settings.Seed
        if ($Settings.Scale) { $envCopy['REFERENCE_CHAIN_SCALE'] = $Settings.Scale }
        if ($Settings.Shape) { $envCopy['REFERENCE_CHAIN_VARIANT'] = $Settings.Shape }
    }
    return $start
}

function Write-Checkpoint($Directory, $Hour, $ElapsedMs, $Process, [switch] $Exited)
{
    $checkpoint = [ordered]@{
        Hour = $Hour; Utc = [datetime]::UtcNow.ToString('o'); ProcessElapsedMs = $ElapsedMs
        CpuTimeMs = $Process.TotalProcessorTime.TotalMilliseconds
        PrivateBytes = if (!$Exited) { $Process.PrivateMemorySize64 }
        WorkingSetBytes = if (!$Exited) { $Process.WorkingSet64 }
    }
    $file = [IO.File]::Open((Join-Path $Directory "hour-$Hour.json"), 'CreateNew', 'Write')
    try
    {
        $bytes = [Text.Encoding]::UTF8.GetBytes(($checkpoint | ConvertTo-Json))
        $file.Write($bytes, 0, $bytes.Length)
        $file.Flush($true)
    }
    finally { $file.Dispose() }
    return $checkpoint
}

function Write-FinalCheckpoint($Directory, $Settings, $Hours, $ElapsedMs, $Process)
{
    if ($Settings.Profile -ne 'S1' -or $Hours.Count -ne 3) { return }
    # Exit can end the last poll. Check the child's lifetime as well as the
    # stopwatch: a delayed waiter cannot supply missing time or memory samples.
    $dueMs = 1000 * ($Settings.WarmupSeconds + 14400)
    $lifetime = $Process.ExitTime.ToUniversalTime() - $Process.StartTime.ToUniversalTime()
    if ($ElapsedMs -ge $dueMs -and $lifetime.TotalMilliseconds -ge $dueMs)
    {
        Write-Checkpoint $Directory 4 $lifetime.TotalMilliseconds $Process -Exited
    }
}

function Invoke-Workload($StartInfo, $Settings, $Directory)
{
    $child = [Diagnostics.Process]::new()
    $child.StartInfo = $StartInfo
    $stdout = $stderr = $null
    $started = $false
    try
    {
        $stdout = [IO.File]::Create((Join-Path $Directory stdout.log))
        $stderr = [IO.File]::Create((Join-Path $Directory stderr.log))
        $clock = [Diagnostics.Stopwatch]::StartNew()
        $started = $child.Start()
        $outTask = $child.StandardOutput.BaseStream.CopyToAsync($stdout)
        $errTask = $child.StandardError.BaseStream.CopyToAsync($stderr)
        $affinity = $child.ProcessorAffinity.ToInt64()
        $peak = $workingSet = $null
        $hours = @()
        while (!$child.WaitForExit(1000))
        {
            $child.Refresh()
            if ($child.HasExited) { break }
            if ($clock.Elapsed.TotalSeconds -gt $Settings.DurationSeconds + $Settings.WarmupSeconds + 120)
            {
                throw 'Workload timeout.'
            }
            if ($child.PrivateMemorySize64 -gt $peak) { $peak = $child.PrivateMemorySize64 }
            $workingSet = $child.PeakWorkingSet64
            if ($Settings.Profile -eq 'S1' -and $clock.Elapsed.TotalSeconds -ge $Settings.WarmupSeconds + 3600 * ($hours.Count + 1))
            {
                $hours += Write-Checkpoint $Directory ($hours.Count + 1) $clock.Elapsed.TotalMilliseconds $child
            }
        }
        $clock.Stop()
        $final = Write-FinalCheckpoint $Directory $Settings $hours $clock.Elapsed.TotalMilliseconds $child
        if ($final) { $hours += $final }
        $outTask.GetAwaiter().GetResult() | Out-Null
        $errTask.GetAwaiter().GetResult() | Out-Null
        $user = $child.UserProcessorTime.TotalMilliseconds
        $kernel = $child.PrivilegedProcessorTime.TotalMilliseconds
        return [ordered]@{
            ProcessId = $child.Id; ExitCode = $child.ExitCode; Affinity = $affinity
            StartedUtc = $child.StartTime.ToUniversalTime().ToString('o')
            FinishedUtc = $child.ExitTime.ToUniversalTime().ToString('o')
            ProcessElapsedMs = $clock.Elapsed.TotalMilliseconds
            UserCpuMs = $user; KernelCpuMs = $kernel; CpuTimeMs = $user + $kernel
            AverageCpuPercent = 100 * ($user + $kernel) / $clock.Elapsed.TotalMilliseconds
            SampledPeakPrivateBytes = $peak; PeakWorkingSetBytes = $workingSet; Checkpoints = $hours
        }
    }
    finally
    {
        if ($started -and !$child.HasExited) { $child.Kill($true); $child.WaitForExit() }
        $child.Dispose()
        if ($stdout) { $stdout.Dispose() }
        if ($stderr) { $stderr.Dispose() }
    }
}

function Read-Markers($Paths, $Prefix)
{
    foreach ($path in $Paths)
    {
        foreach ($line in [IO.File]::ReadLines($path))
        {
            $index = $line.IndexOf($Prefix, [StringComparison]::Ordinal)
            if ($index -lt 0 -or ($Prefix -eq 'RC_WORKLOAD ' -and $index -ne 0)) { continue }
            $row = $line.Substring($index + $Prefix.Length) | ConvertFrom-Json -AsHashtable -DateKind String
            if ($row -isnot [Collections.IDictionary] -or !$row.event) { throw "Malformed $Prefix record." }
            $row
        }
    }
}

function Test-WorkMarker($Marker, $Settings)
{
    return $Marker -is [Collections.IDictionary] -and $Marker['event'] -is [string] -and
        $Marker['param'] -is [long] -and $Marker.param -eq $Settings.Param -and
        $Marker['seed'] -is [long] -and $Marker.seed -eq $Settings.Seed -and
        $Marker['scale'] -is [long] -and $Marker.scale -eq $Settings.Scale -and
        $Marker['profile'] -is [string] -and $Marker.profile -ceq $Settings.Profile -and
        $Marker['variant'] -is [string] -and $Marker.variant -ceq $Settings.Shape -and
        $Marker['workUnits'] -is [long] -and $Marker.workUnits -ge 0 -and
        ($Marker['elapsedMs'] -is [double] -or $Marker['elapsedMs'] -is [long]) -and
        [double]::IsFinite($Marker.elapsedMs) -and $Marker.elapsedMs -ge 0
}

function Test-WorkSequence($Markers, $Settings)
{
    if ($Markers.Count -lt 4) { return $false }
    $elapsed = 0
    foreach ($marker in $Markers)
    {
        if (!(Test-WorkMarker $marker $Settings) -or $marker.elapsedMs -lt $elapsed) { return $false }
        $elapsed = $marker.elapsedMs
    }
    $ready = $Markers[0]
    $stop = $Markers[-2]
    $release = $Markers[-1]
    return $ready.event -ceq 'ready' -and $ready.workUnits -eq 0 -and $ready.elapsedMs -eq 0 -and
        $stop.event -ceq 'stop' -and $stop.workUnits -eq $Markers[-3].workUnits -and
        $release.event -ceq 'released' -and $release.workUnits -eq $stop.workUnits -and
        $release['details'] -is [Collections.IDictionary] -and
        $release.details['workers'] -is [long] -and $release.details.workers -eq 0 -and
        $release.details['handles'] -is [long] -and $release.details.handles -eq 0
}

function Get-FixedBatch($Markers, $Settings, $ProcessElapsedMs)
{
    if ($Settings.Param -notin 32, 35, 36 -or $Markers.Count -ne 4 -or !(Test-WorkSequence $Markers $Settings)) { return }
    if ($ProcessElapsedMs -le 0 -or $Markers[-1].elapsedMs -gt $ProcessElapsedMs) { return }
    $expected = if ($Settings.Param -eq 35) { 8 } else { 1024 }
    $batch = $Markers[1]
    if ($batch.event -ceq 'workEnd' -and $batch.workUnits -eq $expected -and $batch.elapsedMs -gt 0) { return $batch }
}

function Get-StreamWindow($Markers, $Settings)
{
    # M2 repeats these phases indefinitely. Stop is checked after doing the
    # tick's requests, so even an interrupted final tick is not an episodeEnd.
    if ($Settings.Param -eq 33)
    {
        if ($Settings.Shape -cnotin 'low', 'high') { return }
        $phases = 'coldFill', 'plateau', 'eviction', 'churn', 'sawtooth', 'pressure'
    }
    else
    {
        if ($Settings.Shape -cne 'leak') { return }
        $phases = 'staircase', 'fastLeak', 'burst', 'release', 'resize', 'oscillation', 'recovery'
    }
    $ticks = if ($Settings.Profile -eq 'S1') { 1200 } else { 16 }
    $horizon = 1000 * ($Settings.WarmupSeconds + $Settings.DurationSeconds)
    if ($Markers.Count -lt 5 -or $Markers.Count % 2 -ne 1 -or !(Test-WorkSequence $Markers $Settings)) { return }
    $ready = $Markers[0]
    if ($ready['details'] -isnot [Collections.IDictionary] -or $ready.details['tickMs'] -isnot [long] -or
        $ready.details.tickMs -ne 250 -or $ready.details['capacity'] -isnot [long] -or
        $ready.details.capacity -ne $Settings.Scale) { return }

    $units = $complete = $interrupted = 0
    for ($i = 1; $i -lt $Markers.Count - 2; $i += 2)
    {
        $start = $Markers[$i]
        $end = $Markers[$i + 1]
        $phase = $phases[$complete % $phases.Count]
        $cycle = [math]::Floor($complete / $phases.Count)
        if ($start.event -cne 'episodeStart' -or $start.workUnits -ne $units -or
            $start['details'] -isnot [Collections.IDictionary] -or $end['details'] -isnot [Collections.IDictionary] -or
            $start.details['owner'] -cne 'Root' -or $start.details['phase'] -cne $phase -or
            $start.details['cycle'] -isnot [long] -or $start.details.cycle -ne $cycle -or
            $end.details['phase'] -cne $phase -or $end.details['cycle'] -isnot [long] -or
            $end.details.cycle -ne $cycle) { return }
        if ($end.event -ceq 'episodeEnd')
        {
            $complete++
            $scheduled = $complete * $ticks * 250
            if ($end.details['scheduledMs'] -isnot [long] -or $end.details.scheduledMs -ne $scheduled -or
                $end.elapsedMs -lt $scheduled) { return }
            $units += 16 * $ticks
        }
        elseif ($end.event -ceq 'episodeInterrupted' -and $i + 1 -eq $Markers.Count - 3)
        {
            $tick = $end.details['tick']
            if ($tick -isnot [long] -or $tick -lt 1 -or $tick -gt $ticks -or
                $end.elapsedMs -lt ($complete * $ticks + $tick - 1) * 250) { return }
            $units += 16 * $tick
            $interrupted++
        }
        else { return }
        if ($end.workUnits -ne $units) { return }
    }
    if (!$complete -or $end.elapsedMs -lt $horizon) { return }
    return @{
        WindowElapsedMs = $end.elapsedMs; WorkUnits = $units
        CompletedEpisodes = $complete; InterruptedEpisodes = $interrupted
    }
}

function Get-EffectiveHeapCount($Observations, $Settings)
{
    $count = $null
    foreach ($entry in $Observations)
    {
        if ($entry.event -cne 'heapHistory' -or $entry['heapCount'] -isnot [long] -or $entry.heapCount -lt 1 -or
            ($Settings.HeapCount -and $entry.heapCount -ne $Settings.HeapCount) -or
            ($Settings.Gc -eq 'Workstation' -and $entry.heapCount -ne 1) -or
            ($count -and $count -ne $entry.heapCount)) { return }
        $count = $entry.heapCount
    }
    return $count
}

function Get-SnapshotState($Directory, $Logs)
{
    $failure = 'Failed to start event pipe session|Exception in HeapSnapshotManager|Runtime error in HeapSnapshotManager|traversal is skipped for this heap snapshot'
    if ($Logs.Count -and (Select-String -LiteralPath $Logs -Pattern $failure -Quiet)) { return 'failed' }
    $state = $null
    $output = Join-Path $Directory pprof
    if (!(Test-Path -LiteralPath $output)) { return }
    foreach ($file in Get-ChildItem -LiteralPath $output -File -Filter '*metadata*.json')
    {
        # FileSaver writes ProfileExporter::GetMetadataJson. Read only the
        # snapshot keys observed by the native component, not the launch request.
        $info = (Get-Content -LiteralPath $file.FullName -Raw | ConvertFrom-Json -AsHashtable).systemInfo
        $vars = $info['Environment Variables']
        $enabled = $info['Environment Overrides']['DD_PROFILING_HEAPSNAPSHOT_ENABLED']
        $skip = $vars['DD_INTERNAL_PROFILING_HEAPSNAPSHOT_SKIP_TRAVERSAL']
        if ($enabled -notin '0', '1' -or $skip -notin '0', '1' -or
            $vars.Contains('DD_INTERNAL_PROFILING_HEAPSNAPSHOT_INTERVAL')) { return 'unknown' }
        $mode = if ($enabled -eq '0') { 'Disabled' } elseif ($skip -eq '1') { 'Histogram' } else { 'Walk' }
        $pressure = $vars['DD_INTERNAL_PROFILING_HEAPSNAPSHOT_MEMORY_PRESSURE_THRESHOLD']
        $policy = if ($null -eq $pressure) { 'Live' } elseif ($pressure -eq '0') { 'Forced' } else { return 'unknown' }
        $current = if ($mode -eq 'Disabled') { $mode } else { "$policy/$mode" }
        if ($state -and $state -ne $current) { return 'conflict' }
        $state = $current
    }
    return $state
}

function Test-SnapshotWindow($Run, $Settings)
{
    $disabled = $Settings.Mode -eq 'Disabled'
    $expected = if ($disabled) { 'Disabled' } else { "$($Settings.Policy)/$($Settings.Mode)" }
    if ($Run.SnapshotState -cne $expected) { return $false }
    $walk = $Settings.Mode -eq 'Walk'
    $required = 'sessionStart', 'sessionReturn', 'sessionStop', 'dumpStart', 'dumpEnd', 'cleanup', 'histogramExport'
    if ($walk) { $required += 'treeExport' }
    $histogramStatus = if ($walk) { 'pending' } else { 'histogramOnly' }
    $attempts = @{}
    $requests = $decisions = 0
    $collections = @{}
    foreach ($entry in $Run.Diagnostics)
    {
        if ($entry['event'] -isnot [string]) { return $false }
        if ($entry.event -ceq 'gcEnd')
        {
            if ($entry['gcNumber'] -isnot [long] -or $entry.gcNumber -lt 0 -or $collections.ContainsKey($entry.gcNumber)) { return $false }
            $collections[$entry.gcNumber] = $false
            continue
        }
        if ($entry.event -ceq 'decision')
        {
            if ($entry['gcNumber'] -isnot [long] -or !$collections.ContainsKey($entry.gcNumber) -or
                $collections[$entry.gcNumber] -or $entry['decision'] -isnot [string]) { return $false }
            $collections[$entry.gcNumber] = $true
            $decisions++
            if ($disabled -ne ($entry.decision -ceq 'disabled')) { return $false }
            if ($entry.decision -ceq 'requested') { $requests++ }
            elseif ($entry.decision -ceq 'pressure' -and $Settings.Policy -ne 'Live') { return $false }
            elseif ($entry.decision -ceq 'delayFirst' -and $Settings.Policy -ne 'Forced') { return $false }
            elseif ($entry.decision -cnotin 'disabled', 'pressure', 'delayFirst', 'interval', 'cooldown', 'busy') { return $false }
            if (!$Run.Dumps.Count -and $entry.decision -cnotin 'disabled', 'pressure') { return $false }
            continue
        }
        if ($entry.event -in 'dropped', 'sessionBusy', 'exportInvalid' -or
            (!$walk -and $entry.event -eq 'treeExport')) { return $false }
        if ($entry.event -notin $required) { continue }
        if ($disabled -or $entry['dumpId'] -isnot [long] -or $entry.dumpId -le 0) { return $false }
        $id = $entry.dumpId
        if ($entry.event -eq 'sessionStart')
        {
            if ($attempts.ContainsKey($id)) { return $false }
            $attempts[$id] = @{}
        }
        $events = $attempts[$id]
        if ($null -eq $events -or $events.ContainsKey($entry.event)) { return $false }
        if ($entry.event -in 'sessionReturn', 'sessionStop' -and
            ($entry['hresult'] -isnot [long] -or $entry.hresult -lt 0)) { return $false }
        if ($entry.event -eq 'dumpStart' -and ($entry['gcNumber'] -isnot [long] -or $entry.gcNumber -lt 0)) { return $false }
        if ($entry.event -in 'dumpEnd', 'cleanup', 'histogramExport', 'treeExport' -and
            (!$events.ContainsKey('dumpStart') -or $entry['gcNumber'] -isnot [long] -or
            $entry.gcNumber -ne $events.dumpStart.gcNumber)) { return $false }
        if ($entry.event -eq 'dumpEnd' -and ($entry['mode'] -isnot [string] -or $entry.mode -ne $Settings.Mode -or
            $entry['exportInvalid'] -isnot [bool] -or $entry.exportInvalid)) { return $false }
        # The exporter can race cleanup, but the histogram precedes its tree.
        if ($entry.event -eq 'cleanup' -and (!$events.ContainsKey('sessionStop') -or
            $entry['complete'] -isnot [bool] -or !$entry.complete)) { return $false }
        if ($entry.event -in 'histogramExport', 'treeExport' -and ($entry['exportStatus'] -isnot [string] -or
            $entry['exportSequence'] -isnot [long] -or $entry.exportSequence -le 0)) { return $false }
        if ($entry.event -eq 'histogramExport' -and (!$events.ContainsKey('dumpEnd') -or
            $entry.exportStatus -cne $histogramStatus)) { return $false }
        if ($entry.event -eq 'treeExport' -and (!$events.ContainsKey('histogramExport') -or
            $entry.exportStatus -cne 'paired' -or $entry['histogramDumpId'] -isnot [long] -or
            $entry.histogramDumpId -ne $id -or
            $entry.exportSequence -ne $events.histogramExport.exportSequence)) { return $false }
        $events[$entry.event] = $entry
    }
    # The induced GC of a dump has no admission decision. In a zero-dump
    # window every observed GC end must have exactly one decision.
    if (!$decisions -or $requests -ne $Run.Dumps.Count -or $attempts.Count -ne $requests) { return $false }
    if (!$Run.Dumps.Count -and $decisions -ne $collections.Count) { return $false }
    foreach ($events in $attempts.Values) { if ($events.Count -ne $required.Count) { return $false } }
    return $true
}

function Get-WorkEvidence($Directory, $Settings, $ProcessElapsedMs)
{
    $stdout = Join-Path $Directory stdout.log
    $logs = @(Get-ChildItem -LiteralPath (Join-Path $Directory logs) -Filter '*.log' -File | Sort-Object LastWriteTimeUtc | ForEach-Object FullName)
    $markers = @(Read-Markers $stdout 'RC_WORKLOAD ')
    $diagnostics = @(Read-Markers $logs 'RC_DIAGNOSTIC ')
    $runtime = $gc = $background = $null
    foreach ($line in [IO.File]::ReadLines($stdout))
    {
        if ($line -match '^\s*Runtime version:\s+(\S+)') { $runtime = $Matches[1] }
        if ($line -match '^\s*GC Mode:\s+(Server|Workstation) \((Batch|Interactive)\)')
        {
            $gc = $Matches[1]
            $background = if ($Matches[2] -eq 'Interactive') { 'On' } else { 'Off' }
        }
    }

    $issues = @()
    if (!$runtime -or $Settings.Gc -ne $gc -or $Settings.Background -ne $background) { $issues += 'runtime-or-gc-unverified' }
    $observations = @($diagnostics | Where-Object event -CEQ heapHistory)
    $heapCount = Get-EffectiveHeapCount $observations $Settings
    $limits = @($markers + $diagnostics | Where-Object { $_.Contains('managedLimitBytes') })
    if (($Settings.Profile -eq 'G1' -and !$heapCount) -or
        @($observations | Where-Object { $_.Contains('heapCount') -and ($_.heapCount -isnot [long] -or
            $_.heapCount -lt 1 -or ($gc -eq 'Workstation' -and $_.heapCount -ne 1)) }).Count)
    {
        $issues += 'heap-count-unverified-or-collapsed'
    }
    if (($Settings.Profile -eq 'L1' -and !$limits.Count) -or
        @($limits | Where-Object { $_.managedLimitBytes -isnot [long] -or $_.managedLimitBytes -ne $Settings.ManagedLimitBytes }).Count)
    {
        $issues += 'managed-limit-unverified'
    }

    # A process timeout is a horizon, never the duration of a completed batch.
    $wall = $units = $throughput = $windowMs = $complete = $interrupted = $null
    if ($Settings.Param -in 33, 34)
    {
        $window = Get-StreamWindow $markers $Settings
        if (!$window) { $issues += 'stream-window-unverified' }
        else
        {
            $windowMs = $window.WindowElapsedMs
            $units = $window.WorkUnits
            $complete = $window.CompletedEpisodes
            $interrupted = $window.InterruptedEpisodes
        }
    }
    else
    {
        $batch = Get-FixedBatch $markers $Settings $ProcessElapsedMs
        if ($batch)
        {
            $wall = $batch.elapsedMs
            $units = $batch.workUnits
            $throughput = 1000 * $units / $wall
        }
        else { $issues += 'fixed-work-unverified' }
    }
    return @{
        Runtime = $runtime; Gc = $gc; Background = $background
        HeapObservations = $observations; EffectiveHeapCount = $heapCount; LimitObservations = $limits
        WallTimeMs = $wall; WorkUnits = $units; ThroughputPerSecond = $throughput
        WindowElapsedMs = $windowMs; CompletedEpisodes = $complete; InterruptedEpisodes = $interrupted
        Markers = $markers; Diagnostics = $diagnostics; Issues = $issues
        SnapshotState = Get-SnapshotState $Directory $logs
    }
}
