function Read-Reservation($Id, [switch] $PhasesOnly)
{
    if ($PhasesOnly -and $env:DD_REFERENCECHAIN_GATE_ACTIVE -ne '1') { throw 'Expected a laptop driver invocation.' }
    if ($Id -cnotmatch '^[a-f0-9]{32}$') { throw 'Invalid reservation ID.' }
    $root = Join-Path ([Environment]::GetFolderPath('CommonApplicationData')) 'Datadog.ReferenceChain'
    if (Test-Path -LiteralPath (Join-Path $root "$Id.abandoned")) { throw 'Abandoned reservation.' }
    # At launch the wrapper is still appending samples. Never deny it write
    # access or deserialize previous variants' hours of samples on its budget.
    $stream = [IO.File]::Open((Join-Path $root "$Id.jsonl"), 'Open', 'Read', 'ReadWrite')
    $reader = [IO.StreamReader]::new($stream)
    try
    {
        while ($null -ne ($line = $reader.ReadLine()))
        {
            if ($PhasesOnly -and $line.Contains('"event":"sample"')) { continue }
            $line | ConvertFrom-Json -AsHashtable -DateKind String
        }
    }
    finally { $reader.Dispose() }
}

function Get-UtcInstant($Value)
{
    if ($Value -isnot [string] -or $Value -cnotmatch '(Z|\+00:00)$') { throw 'Missing UTC timestamp.' }
    return [datetimeoffset]::ParseExact($Value, 'o', [Globalization.CultureInfo]::InvariantCulture)
}

function Assert-Reservation($Trace, $Id, $Label, $Seed, [switch] $Launching)
{
    if (!$Trace.Count -or @($Trace | Where-Object { $_.block -cne $Id -or !$_.utc -or $_.event -eq 'invalid' }).Count)
    {
        throw 'Missing, mixed or invalid reservation.'
    }
    $request = $Trace[0]
    $order = $request.order
    if ((($order | Sort-Object) -join ',') -cnotin 'B0,C,P', 'B0,B0m,C,P' -or $request.seed -ne $Seed)
    {
        throw 'Unexpected comparators or seed.'
    }
    if ($Label -cnotmatch "^rc-m0-(B0m?|P|C)-W([0-9]|1[0-5])-[1-9][0-9]*-[A-Za-z0-9_]+-$Seed-$Id$")
    {
        throw 'Invalid reservation label.'
    }
    $events = @($Trace | Where-Object { $_.event -ne 'sample' })
    $phases = @('requested', 'notice-delivered', 'notice-accepted', 'blocking', 'draining', 'exclusive')
    if ($Label -match '-S1_')
    {
        $phases = @('requested', 'schedule-delivered', 'schedule-accepted', 'reminder-delivered', 'reminder-accepted', 'blocking', 'draining', 'exclusive')
    }
    $labels = @()
    foreach ($variant in $order)
    {
        $expected = $Label -creplace '^rc-m0-(B0m?|P|C)-', "rc-m0-$variant-"
        $labels += $expected
        $steps = @('cooling', 'launch-requested', 'launch', 'finished')
        if ($Launching -and $expected -ceq $Label) { $steps = $steps[0..1] }
        foreach ($step in $steps)
        {
            if ($events.Count -le $phases.Count -or $events[$phases.Count].label -cne $expected)
            {
                throw 'Missing or mismatched driver.'
            }
            $phases += $step
        }
        if ($Launching -and $expected -ceq $Label)
        {
            # The job can enter the driver before the wrapper appends launch.
            if ($events.Count -gt $phases.Count -and $events[-1].event -ceq 'launch' -and $events[-1].label -ceq $Label)
            {
                $phases += 'launch'
            }
            break
        }
    }
    if (!$Launching) { $phases += 'released' }
    if ($Label -cnotin $labels -or ($events.event -join ',') -cne ($phases -join ','))
    {
        throw 'Missing permission, exclusive access or driver phases.'
    }
    if ($Launching) { return }
    $release = $Trace[-1]
    $samples = @($Trace | Where-Object event -eq sample)
    if ($release.event -cne 'released' -or $release.result -cne 'complete' -or
        !$samples.Count -or $samples.Count -ne $release.samples)
    {
        throw 'Incomplete release or monitoring.'
    }
    if ($request.sampleSeconds -ne 1 -or $request.maxGapSeconds -ne 2) { throw 'Unexpected sampling contract.' }
    $windows = @{}
    $phase = $variant = $previous = $lastSample = $null
    foreach ($sample in $Trace)
    {
        $now = Get-UtcInstant $sample.utc
        if ($previous -and $now -lt $previous) { throw 'Reversed reservation timestamps.' }
        $previous = $now
        switch ($sample.event)
        {
            'cooling' {
                $variant = $sample.label.Split('-')[2]
                $phase = 'cooling'
                $lastSample = $now
                $cooling = $now
            }
            'launch-requested' {
                if (($now - $cooling).TotalSeconds -lt 60 -or ($now - $lastSample).TotalSeconds -gt 2)
                {
                    throw 'Incomplete cooling coverage.'
                }
                # Start-Variant can run the child before the wrapper logs launch.
                $windows[$variant] = @{ Start = $now; Samples = 0 }
                $phase = $null
            }
            'launch' {
                $phase = 'running'
            }
            'finished' {
                if (!$windows[$variant].Samples -or ($now - $lastSample).TotalSeconds -gt 2)
                {
                    throw 'Incomplete running coverage.'
                }
                $windows[$variant].End = $now
                $windows[$variant].LastSample = $lastSample
                $phase = $null
            }
        }
        if ($sample.event -ne 'sample') { continue }
        if (!$phase -or $sample.phase -cne $phase -or $sample.variant -cne $variant -or
            $now -le $lastSample -or ($now - $lastSample).TotalSeconds -gt 2)
        {
            throw 'Misplaced sample or monitoring gap.'
        }
        $lastSample = $now
        if ($phase -eq 'running') { $windows[$variant].Samples++ }
        if ($sample.ac -isnot [bool] -or !$sample.ac -or $sample.activity -isnot [bool] -or $sample.activity -or
            $sample.variant -cnotin $order -or $sample.phase -cnotin 'running', 'cooling' -or
            $null -eq $sample.externalPercent -or $null -eq $sample.pagesPerSecond -or
            $sample.frequencyPercent -le 0 -or $sample.externalPercent -lt 0 -or $sample.pagesPerSecond -lt 0 -or
            !$sample.plan -or $sample.plan -ne $samples[0].plan -or $null -eq $sample.freeMiB -or $null -eq $sample.treeCpuMs -or
            ($sample.phase -eq 'running' -and ($sample.externalPercent -gt $request.maxExternalPercent -or
                $sample.pagesPerSecond -gt $request.maxPagesPerSecond)))
        {
            throw 'Contaminated block or missing sensors.'
        }
    }
    return $windows
}

function Assert-ChildInterval($Run, $Window)
{
    $start = Get-UtcInstant $Run.StartedUtc
    $end = Get-UtcInstant $Run.FinishedUtc
    $elapsed = $Run.ProcessElapsedMs
    # Child stopwatch includes CreateProcess and waiting for exit. Permit the
    # gate's UTC clock-step and 100 ppm drift allowance, never another variant.
    if ($start -lt $Window.Start -or $end -le $start -or $end -gt $Window.LastSample -or
        $elapsed -gt ($Window.End - $Window.Start).TotalMilliseconds -or
        [math]::Abs(($end - $start).TotalMilliseconds - $elapsed) -gt (500 + $elapsed * 0.0001))
    {
        throw 'Process lifetime outside monitored driver interval.'
    }
}

function Get-PairEvidence($Baseline, $Candidate, $Root)
{
    $evidence = [ordered]@{
        Valid = $false; Reason = 'descriptive-only'; ReservationId = $null
        Phases = @(); Background = @(); ObserverWallMs = $null; WrapperCpuMs = $null
    }
    if ($Baseline.SchemaVersion -ne 5 -or $Candidate.SchemaVersion -ne 5) { return $evidence }
    $id = $Baseline.ReservationId
    if (!$id -or !$Candidate.ReservationId) { $evidence.Reason = 'exploratory'; return $evidence }
    $evidence.ReservationId = $id
    if ($Candidate.ReservationId -cne $id -or $Candidate.Label -ceq $Baseline.Label)
    {
        $evidence.Reason = 'not-paired'
        return $evidence
    }
    try
    {
        $trace = @(Read-Reservation $id)
        $evidence.Phases = @($trace | Where-Object event -ne sample)
        $evidence.Background = @($trace | Where-Object event -eq sample)
        $windows = Assert-Reservation $trace $id $Baseline.GateLabel $Baseline.Configuration.Seed
        $evidence.ObserverWallMs = $trace[-1].observerWallMs
        $evidence.WrapperCpuMs = $trace[-1].wrapperCpuMs

        # A failed third process invalidates even a two-label comparison.
        $labels = @($trace | Where-Object event -eq finished | ForEach-Object { $_.label -creplace '^rc-m0-', 'rc-m1-' })
        if ($Baseline.Label -cnotin $labels -or $Candidate.Label -cnotin $labels) { throw 'Unmatched labels.' }
        $enabledDumps = $effectiveHeaps = $null
        foreach ($label in $labels)
        {
            if ($label -cnotmatch '^rc-m1-(B0m?|C|P)-[A-Za-z0-9_-]+$') { throw 'Invalid driver label.' }
            $variant = $Matches[1]
            $row = Get-Content -LiteralPath (Join-Path $Root "$label/results.json") -Raw | ConvertFrom-Json -AsHashtable -DateKind String
            if ($row.Label -cne $label -or $row.ReservationId -cne $id -or $row.SchemaVersion -ne 5 -or
                $row.GateLabel -cne ($label -creplace '^rc-m1-', 'rc-m0-') -or $row.Validity -cne 'pending-release' -or
                $row.Runs.Count -ne 1 -or $row.Runs[0].ExitCode -ne 0 -or $row.Runs[0].Issues.Count -or
                !$row.Runs[0].WorkUnits -or !$row.Runs[0].Runtime)
            {
                throw 'Incomplete or unverified process.'
            }
            foreach ($key in 'ProcessSha256', 'ApplicationSha256', 'RuntimeConfigSha256', 'ProfilerSha256', 'DriverSha256', 'WorkloadDriverSha256', 'ProducerCheckSha256')
            {
                if ($row.$key -notmatch '^[a-f0-9]{64}$') { throw "Missing $key." }
                if (($key -ne 'ProfilerSha256' -or $row.Configuration.Controls) -and $row.$key -cne $Baseline.$key)
                {
                    throw "Mismatched $key."
                }
            }
            foreach ($key in 'Configuration', 'Architecture', 'Framework', 'Gc', 'Background', 'HeapCount', 'ManagedLimitBytes',
                'Param', 'Scale', 'Seed', 'Shape', 'Profile', 'Mode', 'Policy', 'Controls', 'SnapshotIntervalSeconds',
                'WalkLimitMs', 'NativeLimitBytes', 'WorkLimit', 'RunCount', 'DurationSeconds', 'WarmupSeconds')
            {
                if ($key -eq 'Mode' -and $Baseline.Configuration.Controls)
                {
                    $expected = @{ B0 = 'Disabled'; P = 'Histogram'; C = 'Walk' }[$variant]
                    if (!$expected -or $row.Configuration.Mode -cne $expected) { throw 'Unmatched cost controls.' }
                }
                elseif ($row.Configuration.$key -cne $Baseline.Configuration.$key) { throw "Mismatched $key." }
            }
            foreach ($key in 'Runtime', 'Gc', 'Background', 'Affinity')
            {
                if ($row.Runs[0].$key -cne $Baseline.Runs[0].$key) { throw "Mismatched $key." }
            }
            $run = $row.Runs[0]
            Assert-ChildInterval $run $windows[$variant]
            if (!(Test-SnapshotWindow $run $row.Configuration)) { throw 'Unverified snapshot monitoring.' }
            if ($row.Configuration.Profile -eq 'G1')
            {
                $heaps = Get-EffectiveHeapCount $run.HeapObservations $row.Configuration
                $history = @($run.Diagnostics | Where-Object event -CEQ heapHistory)
                if (!$heaps -or $heaps -ne $run.EffectiveHeapCount -or $history.Count -ne $run.HeapObservations.Count -or
                    $heaps -ne (Get-EffectiveHeapCount $history $row.Configuration) -or ($effectiveHeaps -and $heaps -ne $effectiveHeaps))
                {
                    throw 'Missing or mismatched effective heap counts.'
                }
                $effectiveHeaps = $heaps
            }
            if (!$run.Affinity -or $run.Gc -ne $row.Configuration.Gc -or $run.Background -ne $row.Configuration.Background -or
                $run.WorkUnits -isnot [long] -or $run.WorkUnits -le 0 -or
                $run.ProcessElapsedMs -lt 1000 * ($row.Configuration.WarmupSeconds + $row.Configuration.DurationSeconds) -or
                $run.CompletedDumps -ne $run.Dumps.Count -or ($row.Configuration.Mode -eq 'Disabled' -and $run.CompletedDumps))
            {
                throw 'Invalid work, horizon or effective settings.'
            }
            if ($row.Configuration.Profile -eq 'L1' -and (!$run.LimitObservations.Count -or
                @($run.LimitObservations | Where-Object { $_.managedLimitBytes -isnot [long] -or
                    $_.managedLimitBytes -ne $row.Configuration.ManagedLimitBytes }).Count))
            {
                throw 'Unverified managed limit.'
            }
            if ($row.Configuration.Param -in 33, 34)
            {
                $window = Get-StreamWindow $run.Markers $row.Configuration
                if (!$window -or $null -ne $run.WallTimeMs -or $run.WindowElapsedMs -ne $window.WindowElapsedMs -or
                    $run.WindowElapsedMs -gt $run.ProcessElapsedMs -or $run.WorkUnits -ne $window.WorkUnits -or
                    $run.CompletedEpisodes -ne $window.CompletedEpisodes -or $run.InterruptedEpisodes -ne $window.InterruptedEpisodes)
                {
                    throw 'Unverified stream window.'
                }
                if ($row.Configuration.Profile -eq 'S1' -and ($row.Configuration.DurationSeconds -ne 14400 -or
                    ($run.Checkpoints.Hour -join ',') -ne '1,2,3,4'))
                {
                    throw 'Incomplete S1 window.'
                }
            }
            else
            {
                $batch = Get-FixedBatch $run.Markers $row.Configuration $run.ProcessElapsedMs
                if (!$batch -or $run.WorkUnits -ne $Baseline.Runs[0].WorkUnits -or $run.WallTimeMs -le 0 -or
                    $batch.workUnits -ne $run.WorkUnits -or $batch.elapsedMs -ne $run.WallTimeMs)
                {
                    throw 'Mismatched or missing fixed work.'
                }
            }
            if ($row.Configuration.Policy -eq 'Forced' -and $row.Configuration.Mode -ne 'Disabled')
            {
                if ($run.CompletedDumps -lt 3 -or ($enabledDumps -and $run.CompletedDumps -ne $enabledDumps))
                {
                    throw 'Different or insufficient forced output counts.'
                }
                $enabledDumps = $run.CompletedDumps
            }
        }
        $evidence.Valid = $true
        $evidence.Reason = 'paired; parity, repeated controls and overhead still required'
    }
    catch
    {
        $evidence.Reason = $_.Exception.Message
    }
    return $evidence
}
