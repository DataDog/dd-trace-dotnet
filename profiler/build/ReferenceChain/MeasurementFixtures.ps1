# Synthetic native rows in HeapSnapshotManager / ReferenceChainTraverser log
# format. These are parser inputs only, never recordings or cost observations.
function New-DumpLines($Mode, $Index)
{
    $walk = [int]($Mode -eq 'Walk')
    $category = "stack=$walk, static=0, finalizer=0, handle=0, pinning=0, conditional_weak_table=0, com=0, other=0, unknown=0"
    $phase = if ($Index -eq 1) { 14 } else { 11 }
    "Reference chain benchmark heap: duration_ms=$phase, objects=100, bytes=1234"
    "Reference chain benchmark roots observed: $category"
    "Reference chain benchmark root decisions: observed=$walk, traversal_calls=$walk, duplicate_addresses=0, interior_skipped=0, weak_observed=0, class_lookup_failed=0, size_lookup_failed=0, root_get_class_calls=$walk"
    "Reference chain benchmark traversal: duration_ms=$walk, roots=$walk, objects=$walk, stack_capacity=0, faults=0, stop_reason=none, visited_peak_entries=$walk, visited_bytes=0, visited_buckets=0, visited_grows=0, edges=0, first_visit_refs=0, revisit_refs=0, get_class_first_visit=0, get_class_revisit=0, raw_class_reads=0, tree_nodes=$walk, visited_kind=bitmap, visited_pages=$walk, visited_capacity_exceeded=0"
    'Reference chain benchmark lookup stats: object_header_checks=0, inline_vt_lookups=0, inline_vt_found=0, inline_vt_cache_hits=0, inline_vt_cache_misses=0, terminal_stop_edge_skips=0, visited_last_page_hits=0, visited_page_index_lookups=0, visited_page_index_probes=0'
    "Reference chain benchmark tree fanout: leaves=$walk, children_1_4=0, children_5_8=0, children_9_16=0, children_17_plus=0, max_children=0"
    "Reference chain benchmark GetObjectSize2: root=$walk, static_root=0, root_scannable=0, root_leaf=$walk, static_root_scannable=0, static_root_leaf=0, first_visit_scannable=0, first_visit_leaf=0, revisit=0, failed_or_zero=0"
    "Reference chain benchmark roots: $category"
    foreach ($name in 'Stack', 'StaticVariable', 'Finalizer', 'Handle', 'Pinning', 'ConditionalWeakTable', 'COM', 'Other', 'Unknown')
    {
        $n = if ($name -eq 'Stack') { $walk } else { 0 }
        "Reference chain benchmark root work: category=$name, roots=$n, objects=$n, edges=0, duration_ms=$n, max_objects=$n, max_edges=0, max_duration_ms=$n"
    }
}

function New-DiagnosticLines($Mode, $Count)
{
    'debug RC_DIAGNOSTIC {"event":"heapHistory","heapCount":2,"gcNumber":1}'
    'debug RC_DIAGNOSTIC {"event":"gcEnd","gcNumber":1}'
    if (!$Count)
    {
        $reason = if ($Mode -eq 'Disabled') { 'disabled' } else { 'pressure' }
        "debug RC_DIAGNOSTIC {`"event`":`"decision`",`"decision`":`"$reason`",`"gcNumber`":1}"
        return
    }
    for ($number = 1; $number -le $Count; $number++)
    {
        $gc = 2 * $number
        $events = @(
            @{ event = 'gcEnd'; gcNumber = $gc }
            @{ event = 'decision'; gcNumber = $gc; decision = 'requested' }
            @{ event = 'sessionStart'; dumpId = $number }
            @{ event = 'dumpStart'; dumpId = $number; gcNumber = $gc + 1 }
            @{ event = 'dumpEnd'; dumpId = $number; gcNumber = $gc + 1; mode = $Mode.ToLowerInvariant(); exportInvalid = $false }
            @{ event = 'sessionReturn'; dumpId = $number; hresult = 0 }
            @{ event = 'sessionStop'; dumpId = $number; hresult = 0 }
            @{ event = 'cleanup'; dumpId = $number; gcNumber = $gc + 1; complete = $true }
            @{ event = 'histogramExport'; dumpId = $number; gcNumber = $gc + 1; exportSequence = 1; exportStatus = if ($Mode -eq 'Walk') { 'pending' } else { 'histogramOnly' } }
            if ($Mode -eq 'Walk')
            {
                @{ event = 'treeExport'; dumpId = $number; gcNumber = $gc + 1; histogramDumpId = $number; exportSequence = 1; exportStatus = 'paired' }
            }
        )
        foreach ($entry in $events) { 'debug RC_DIAGNOSTIC ' + ($entry | ConvertTo-Json -Compress) }
        New-DumpLines $Mode $number
    }
}

function New-TestTrace($Id, $Suffix, $Order, $Seconds)
{
    $clock = @{ Utc = [datetimeoffset]::Parse('2025-01-01T00:00:00Z'); Count = 0 }
    function Event($Name, $Data = @{}, $Delay = 1)
    {
        $clock.Utc = $clock.Utc.AddSeconds($Delay)
        @{ event = $Name; utc = $clock.Utc.ToString('o'); block = $Id } + $Data
    }
    Event requested @{ order = $Order; seed = 7; maxExternalPercent = 5; maxPagesPerSecond = 10; sampleSeconds = 1; maxGapSeconds = 2 }
    Event notice-delivered @{} 600
    Event notice-accepted
    Event blocking
    Event draining @{} 60
    Event exclusive
    foreach ($variant in $Order)
    {
        $driver = @{ label = "rc-m0-$variant-$Suffix" }
        $sensors = @{ variant = $variant; ac = $true; activity = $false; externalPercent = 2; frequencyPercent = 100
            pagesPerSecond = 0; plan = 'balanced'; treeCpuMs = 1; freeMiB = 4096 }
        Event cooling $driver
        foreach ($phase in 'cooling', 'running')
        {
            $length = 60
            if ($phase -eq 'running')
            {
                Event launch-requested $driver 0
                Event launch $driver 0
                $length = $Seconds + 3
            }
            for ($i = 0; $i -lt $length; $i++)
            {
                Event sample ($sensors + @{ phase = $phase })
                $clock.Count++
            }
        }
        Event finished $driver
    }
    Event released @{ result = 'complete'; samples = $clock.Count; observerWallMs = 8; wrapperCpuMs = 9 }
}

function Set-ChildTimes($Row, $Trace)
{
    $launch = $Trace | Where-Object { $_.event -eq 'launch' -and $_.label -eq $Row.GateLabel }
    $start = ([datetimeoffset]$launch.utc).AddSeconds(1)
    $Row.Runs[0].StartedUtc = $start.UtcDateTime.ToString('o')
    $Row.Runs[0].FinishedUtc = $start.AddMilliseconds($Row.Runs[0].ProcessElapsedMs).UtcDateTime.ToString('o')
}

function New-LegacyFixture($Directory, $Label)
{
    $rows = foreach ($index in 1..5)
    {
        $dir = New-Item -ItemType Directory -Path (Join-Path $Directory ('run-{0:D2}' -f $index))
        'Runtime version: 10.0.1', 'GC Mode: Server (Interactive)' | Set-Content "$dir/stdout.log"
        $dumps = foreach ($dump in 1..3)
        {
            @{
                Dump = $dump; Phase = $(if ($dump -eq 1) { 'cold' } else { 'warm' })
                HeapDumpDurationMs = 20 + $dump; TraversalDurationMs = 10 + $dump
                HeapObjects = 100; HeapBytes = 1234; ObservedRoots = 10; TraversalObjects = 80
                Faults = 0; StopReason = 'none'
            }
        }
        @{ Run = $index; WallTimeMs = 50000 + $index; CpuTimeMs = 200 + $index; Dumps = $dumps }
    }
    @{
        SchemaVersion = 4; Label = $Label; Synthetic = $true; Commit = 'd89223ca76cb0e83f0e6f5d7dc04b1a330fd6c36'
        Configuration = @{ Gc = 'Server'; RunCount = 5; DurationSeconds = 50; SnapshotIntervalSeconds = 10 }
        ApplicationSha256 = 'A' * 64; ProfilerSha256 = 'B' * 64; Runs = $rows
    } | ConvertTo-Json -Depth 6 | Out-File -LiteralPath "$Directory/results.json" -NoClobber
}
