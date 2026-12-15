#requires -Version 7.5
[CmdletBinding(PositionalBinding = $false)]
param(
    [Parameter(Mandatory = $true)]
    [string] $Label,

    [ValidateSet("Debug", "Release")]
    [string] $Configuration = "Release",

    [ValidateSet("x64", "x86")]
    [string] $Architecture = "x64",

    [string] $Framework = "net10.0",

    [ValidateRange(1, 100)]
    [int] $RunCount = 5,

    [ValidateRange(1, 86400)]
    [int] $DurationSeconds = 50,

    [ValidateRange(1, 3600)]
    [int] $SnapshotIntervalSeconds = 10,

    [ValidateRange(1, 39)] [int] $Param = 7,
    [ValidateRange(1, [int]::MaxValue)] [int] $Scale,
    [ValidateRange(0, [int]::MaxValue)] [int] $Seed = 0,
    [ValidatePattern('^[a-zA-Z0-9]+(-[a-zA-Z0-9]+)*$')] [string] $Shape,
    [ValidateSet('Forced', 'Live')] [string] $Policy = 'Forced',
    [ValidateSet('Disabled', 'Histogram', 'Walk')] [string] $Mode = 'Walk',
    [string] $Profile = 'Default',
    [ValidateSet('Workstation', 'Server')] [string] $Gc = 'Server',
    [ValidateSet('On', 'Off')] [string] $Background = 'On',
    [ValidateSet(0, 2, 4)] [int] $HeapCount = 0,
    [ValidateSet(0, 256, 512, 1024, 2048)] [int] $ManagedLimitMiB = 0,
    [ValidateRange(0, 3600)] [int] $WarmupSeconds = 0,
    [ValidateSet('B0', 'B0m', 'P', 'C')] [string] $Variant,
    [ValidatePattern('^W([0-9]|1[0-5])$')] [string] $Workload,
    [ValidatePattern('^[a-f0-9]{32}$')] [string] $BlockId,

    [string] $OutputRoot,

    [Alias('BinaryPath')]
    [string] $ProfilerPath,

    [string] $ApplicationPath,

    [switch] $OpenDashboard,

    [switch] $Prepare,

    [switch] $RemoveLabel,

    [Parameter(ValueFromRemainingArguments = $true)]
    [string[]] $RemainingArguments
)

Set-StrictMode -Version Latest
$ErrorActionPreference = "Stop"
. "$PSScriptRoot/Workload.ps1"
. "$PSScriptRoot/Producers.ps1"
. "$PSScriptRoot/Pairing.ps1"

foreach ($argument in @($RemainingArguments | Where-Object { $null -ne $_ }))
{
    if ($argument -eq "--RemoveLabel")
    {
        $RemoveLabel = $true
    }
    else
    {
        throw "Unknown argument '$argument'."
    }
}

function Get-ManagedMetrics
{
    param([string] $Path)

    $result = @{}
    if (-not (Test-Path -LiteralPath $Path -PathType Leaf))
    {
        return $result
    }

    foreach ($entry in @(Get-Content -LiteralPath $Path -Raw | ConvertFrom-Json))
    {
        foreach ($property in $entry.PSObject.Properties)
        {
            if ($null -ne $property.Value) { $result[$property.Name] = [double]$property.Value }
        }
    }

    return $result
}

function Get-NativeDumpRecords
{
    param([string] $LogDirectory, [string] $Mode)

    $heapPattern = 'Reference chain benchmark heap: duration_ms=(?<duration>\d+), objects=(?<objects>\d+), bytes=(?<bytes>\d+)'
    $traversalPattern = 'Reference chain benchmark traversal: duration_ms=(?<duration>\d+), roots=(?<roots>\d+), objects=(?<objects>\d+), stack_capacity=(?<stack>\d+), faults=(?<faults>\d+), stop_reason=(?<stop>[^,]+), visited_peak_entries=(?<peak>\d+), visited_bytes=(?<visited>\d+), visited_buckets=(?<buckets>\d+), visited_grows=(?<grows>\d+), edges=(?<edges>\d+), first_visit_refs=(?<firstVisitRefs>\d+), revisit_refs=(?<revisitRefs>\d+), get_class_first_visit=(?<getClassFirst>\d+), get_class_revisit=(?<getClassRevisit>\d+), raw_class_reads=(?<rawClassReads>\d+), tree_nodes=(?<treeNodes>\d+), visited_kind=(?<visitedKind>[^,]+), visited_pages=(?<visitedPages>\d+), visited_capacity_exceeded=(?<visitedCapacityExceeded>\d+)'
    $lookupStatsPattern = 'Reference chain benchmark lookup stats: object_header_checks=(?<objectHeaderChecks>\d+), inline_vt_lookups=(?<inlineVtLookups>\d+), inline_vt_found=(?<inlineVtFound>\d+), inline_vt_cache_hits=(?<inlineVtCacheHits>\d+), inline_vt_cache_misses=(?<inlineVtCacheMisses>\d+), terminal_stop_edge_skips=(?<terminalStopEdgeSkips>\d+), visited_last_page_hits=(?<visitedLastPageHits>\d+), visited_page_index_lookups=(?<visitedPageIndexLookups>\d+), visited_page_index_probes=(?<visitedPageIndexProbes>\d+)'
    $treeFanoutPattern = 'Reference chain benchmark tree fanout: leaves=(?<leaves>\d+), children_1_4=(?<children1To4>\d+), children_5_8=(?<children5To8>\d+), children_9_16=(?<children9To16>\d+), children_17_plus=(?<children17Plus>\d+), max_children=(?<maxChildren>\d+)'
    $sizeCallsPattern = 'Reference chain benchmark GetObjectSize2: root=(?<root>\d+), static_root=(?<staticRoot>\d+), root_scannable=(?<rootScannable>\d+), root_leaf=(?<rootLeaf>\d+), static_root_scannable=(?<staticRootScannable>\d+), static_root_leaf=(?<staticRootLeaf>\d+), first_visit_scannable=(?<firstScannable>\d+), first_visit_leaf=(?<firstLeaf>\d+), revisit=(?<revisit>\d+), failed_or_zero=(?<failed>\d+)'
    $rootsPattern = 'Reference chain benchmark roots: stack=(?<stack>\d+), static=(?<static>\d+), finalizer=(?<finalizer>\d+), handle=(?<handle>\d+), pinning=(?<pinning>\d+), conditional_weak_table=(?<cwt>\d+), com=(?<com>\d+), other=(?<other>\d+), unknown=(?<unknown>\d+)'
    $observedRootsPattern = 'Reference chain benchmark roots observed: stack=(?<stack>\d+), static=(?<static>\d+), finalizer=(?<finalizer>\d+), handle=(?<handle>\d+), pinning=(?<pinning>\d+), conditional_weak_table=(?<cwt>\d+), com=(?<com>\d+), other=(?<other>\d+), unknown=(?<unknown>\d+)'
    $rootDecisionsPattern = 'Reference chain benchmark root decisions: observed=(?<observed>\d+), traversal_calls=(?<traversalCalls>\d+), duplicate_addresses=(?<duplicates>\d+), interior_skipped=(?<interior>\d+), weak_observed=(?<weak>\d+), class_lookup_failed=(?<classFailed>\d+), size_lookup_failed=(?<sizeFailed>\d+), root_get_class_calls=(?<getClass>\d+)'
    $rootWorkPattern = 'Reference chain benchmark root work: category=(?<category>[^,]+), roots=(?<roots>\d+), objects=(?<objects>\d+), edges=(?<edges>\d+), duration_ms=(?<duration>\d+), max_objects=(?<maxObjects>\d+), max_edges=(?<maxEdges>\d+), max_duration_ms=(?<maxDuration>\d+)'

    $nativeLogs = @(Get-ChildItem -LiteralPath $LogDirectory -Filter "DD-DotNet-Profiler-Native-Samples.Computer01-*.log" | Sort-Object LastWriteTime)
    if ($nativeLogs.Count -eq 0)
    {
        throw "No native profiler log found in '$LogDirectory'."
    }

    $lines = @($nativeLogs | ForEach-Object { Get-Content -LiteralPath $_.FullName })

    $heap = @(
        foreach ($line in $lines)
        {
            if ($line -match $heapPattern)
            {
                [pscustomobject]@{
                    DurationMs = [uint64]$Matches.duration
                    Objects = [uint64]$Matches.objects
                    Bytes = [uint64]$Matches.bytes
                }
            }
        }
    )

    $traversal = @(
        foreach ($line in $lines)
        {
            if ($line -match $traversalPattern)
            {
                [pscustomobject]@{
                    DurationMs = [uint64]$Matches.duration
                    Roots = [uint64]$Matches.roots
                    Objects = [uint64]$Matches.objects
                    StackCapacity = [uint64]$Matches.stack
                    Faults = [uint64]$Matches.faults
                    StopReason = $Matches.stop
                    VisitedPeakEntries = [uint64]$Matches.peak
                    VisitedBytes = [uint64]$Matches.visited
                    VisitedBuckets = [uint64]$Matches.buckets
                    VisitedGrows = [uint64]$Matches.grows
                    Edges = [uint64]$Matches.edges
                    FirstVisitReferences = [uint64]$Matches.firstVisitRefs
                    RevisitReferences = [uint64]$Matches.revisitRefs
                    GetClassFromObjectFirstVisitCalls = [uint64]$Matches.getClassFirst
                    GetClassFromObjectRevisitCalls = [uint64]$Matches.getClassRevisit
                    RawMethodTableClassReads = [uint64]$Matches.rawClassReads
                    TreeNodes = [uint64]$Matches.treeNodes
                    VisitedKind = $Matches.visitedKind
                    VisitedPages = [uint64]$Matches.visitedPages
                    VisitedCapacityExceeded = [uint64]$Matches.visitedCapacityExceeded
                }
            }
        }
    )

    $lookupStats = @(
        foreach ($line in $lines)
        {
            if ($line -match $lookupStatsPattern)
            {
                [pscustomobject]@{
                    ObjectHeaderChecks = [uint64]$Matches.objectHeaderChecks
                    InlineVtLookups = [uint64]$Matches.inlineVtLookups
                    InlineVtFound = [uint64]$Matches.inlineVtFound
                    InlineVtCacheHits = [uint64]$Matches.inlineVtCacheHits
                    InlineVtCacheMisses = [uint64]$Matches.inlineVtCacheMisses
                    TerminalStopEdgeSkips = [uint64]$Matches.terminalStopEdgeSkips
                    VisitedLastPageHits = [uint64]$Matches.visitedLastPageHits
                    VisitedPageIndexLookups = [uint64]$Matches.visitedPageIndexLookups
                    VisitedPageIndexProbes = [uint64]$Matches.visitedPageIndexProbes
                }
            }
        }
    )

    $treeFanout = @(
        foreach ($line in $lines)
        {
            if ($line -match $treeFanoutPattern)
            {
                [pscustomobject]@{
                    Leaves = [uint64]$Matches.leaves
                    Children1To4 = [uint64]$Matches.children1To4
                    Children5To8 = [uint64]$Matches.children5To8
                    Children9To16 = [uint64]$Matches.children9To16
                    Children17Plus = [uint64]$Matches.children17Plus
                    MaxChildren = [uint64]$Matches.maxChildren
                }
            }
        }
    )

    $sizeCalls = @(
        foreach ($line in $lines)
        {
            if ($line -match $sizeCallsPattern)
            {
                [pscustomobject]@{
                    Root = [uint64]$Matches.root
                    StaticRoot = [uint64]$Matches.staticRoot
                    RootScannable = [uint64]$Matches.rootScannable
                    RootLeaf = [uint64]$Matches.rootLeaf
                    StaticRootScannable = [uint64]$Matches.staticRootScannable
                    StaticRootLeaf = [uint64]$Matches.staticRootLeaf
                    FirstVisitScannable = [uint64]$Matches.firstScannable
                    FirstVisitLeaf = [uint64]$Matches.firstLeaf
                    Revisit = [uint64]$Matches.revisit
                    FailedOrZero = [uint64]$Matches.failed
                }
            }
        }
    )

    $roots = @(
        foreach ($line in $lines)
        {
            if ($line -match $rootsPattern)
            {
                [pscustomobject]@{
                    Stack = [uint64]$Matches.stack
                    Static = [uint64]$Matches.static
                    Finalizer = [uint64]$Matches.finalizer
                    Handle = [uint64]$Matches.handle
                    Pinning = [uint64]$Matches.pinning
                    ConditionalWeakTable = [uint64]$Matches.cwt
                    Com = [uint64]$Matches.com
                    Other = [uint64]$Matches.other
                    Unknown = [uint64]$Matches.unknown
                }
            }
        }
    )

    $observedRoots = @(
        foreach ($line in $lines)
        {
            if ($line -match $observedRootsPattern)
            {
                [pscustomobject]@{
                    Stack = [uint64]$Matches.stack
                    Static = [uint64]$Matches.static
                    Finalizer = [uint64]$Matches.finalizer
                    Handle = [uint64]$Matches.handle
                    Pinning = [uint64]$Matches.pinning
                    ConditionalWeakTable = [uint64]$Matches.cwt
                    Com = [uint64]$Matches.com
                    Other = [uint64]$Matches.other
                    Unknown = [uint64]$Matches.unknown
                }
            }
        }
    )

    $rootDecisions = @(
        foreach ($line in $lines)
        {
            if ($line -match $rootDecisionsPattern)
            {
                [pscustomobject]@{
                    Observed = [uint64]$Matches.observed
                    TraversalCalls = [uint64]$Matches.traversalCalls
                    DuplicateAddresses = [uint64]$Matches.duplicates
                    InteriorSkipped = [uint64]$Matches.interior
                    WeakObserved = [uint64]$Matches.weak
                    ClassLookupFailed = [uint64]$Matches.classFailed
                    SizeLookupFailed = [uint64]$Matches.sizeFailed
                    RootGetClassFromObjectCalls = [uint64]$Matches.getClass
                }
            }
        }
    )

    $rootWork = @(
        foreach ($line in $lines)
        {
            if ($line -match $rootWorkPattern)
            {
                [pscustomobject]@{
                    Category = $Matches.category
                    Roots = [uint64]$Matches.roots
                    Objects = [uint64]$Matches.objects
                    Edges = [uint64]$Matches.edges
                    DurationMs = [uint64]$Matches.duration
                    MaxObjects = [uint64]$Matches.maxObjects
                    MaxEdges = [uint64]$Matches.maxEdges
                    MaxDurationMs = [uint64]$Matches.maxDuration
                }
            }
        }
    )

    $rootCategoryCount = 9
    $recordCounts = @($heap.Count, $traversal.Count, $lookupStats.Count, $treeFanout.Count, $sizeCalls.Count, $roots.Count, $observedRoots.Count, $rootDecisions.Count)
    if (($recordCounts | Measure-Object -Sum).Sum -eq 0 -and !$rootWork.Count)
    {
        if ($lines -match 'Reference chain benchmark ') { throw 'Malformed benchmark records.' }
        return
    }
    if ($Mode -eq 'Histogram' -and $heap.Count)
    {
        if ($traversal.Count -ne @($lines -match 'Reference chain benchmark traversal:').Count -or
            $rootDecisions.Count -ne @($lines -match 'Reference chain benchmark root decisions:').Count -or
            @($recordCounts | Where-Object { $_ -ne 0 -and $_ -ne $heap.Count }).Count -or
            ($rootWork.Count -and $rootWork.Count -ne $heap.Count * $rootCategoryCount) -or
            @($traversal | Where-Object { $_.Roots -or $_.Objects -or $_.Edges -or $_.Faults -or $_.StopReason -ne 'none' }).Count -or
            @($rootDecisions | Where-Object TraversalCalls -ne 0).Count -or
            @($rootWork | Where-Object { $_.Roots -or $_.Objects -or $_.Edges }).Count -or
            @($roots | Where-Object { $_.PSObject.Properties.Value -gt 0 }).Count)
        {
            throw 'Incomplete or nonzero traversal in histogram-only control.'
        }
        for ($index = 0; $index -lt $heap.Count; $index++)
        {
            [pscustomobject]@{
                Dump = $index + 1; Phase = $(if (!$index) { 'cold' } else { 'warm' })
                HeapDumpDurationMs = $heap[$index].DurationMs
                HeapObjects = $heap[$index].Objects; HeapBytes = $heap[$index].Bytes
            }
        }
        return
    }
    if (@($recordCounts | Select-Object -Unique).Count -ne 1 -or $heap.Count -eq 0)
    {
        throw "Incomplete benchmark records: heap=$($heap.Count), traversal=$($traversal.Count), lookupStats=$($lookupStats.Count), treeFanout=$($treeFanout.Count), sizeCalls=$($sizeCalls.Count), roots=$($roots.Count), observedRoots=$($observedRoots.Count), rootDecisions=$($rootDecisions.Count)."
    }
    if ($rootWork.Count -ne ($heap.Count * $rootCategoryCount))
    {
        throw "Incomplete root-work records: expected=$($heap.Count * $rootCategoryCount), actual=$($rootWork.Count)."
    }

    $records = @()
    for ($index = 0; $index -lt $heap.Count; $index++)
    {
        $totalSizeCalls = $sizeCalls[$index].Root +
            $sizeCalls[$index].StaticRoot +
            $sizeCalls[$index].FirstVisitScannable +
            $sizeCalls[$index].FirstVisitLeaf +
            $sizeCalls[$index].Revisit

        $workByCategory = [ordered]@{}
        $workStart = $index * $rootCategoryCount
        for ($workIndex = $workStart; $workIndex -lt ($workStart + $rootCategoryCount); $workIndex++)
        {
            $work = $rootWork[$workIndex]
            $workByCategory[$work.Category] = $work
        }

        $records += [pscustomobject][ordered]@{
            Dump = $index + 1
            Phase = $(if ($index -eq 0) { "cold" } else { "warm" })
            HeapDumpDurationMs = $heap[$index].DurationMs
            HeapObjects = $heap[$index].Objects
            HeapBytes = $heap[$index].Bytes
            TraversalDurationMs = $traversal[$index].DurationMs
            TraversalRoots = $traversal[$index].Roots
            ObservedRoots = $rootDecisions[$index].Observed
            TraversalRootCalls = $rootDecisions[$index].TraversalCalls
            TraversalObjects = $traversal[$index].Objects
            TraversalEdges = $traversal[$index].Edges
            TraversalAmplification = $(if ($heap[$index].Objects -eq 0) { 0 } else { [Math]::Round($traversal[$index].Objects / $heap[$index].Objects, 4) })
            ObjectsPerMs = $(if ($traversal[$index].DurationMs -eq 0) { 0 } else { [Math]::Round($traversal[$index].Objects / $traversal[$index].DurationMs, 2) })
            StackCapacity = $traversal[$index].StackCapacity
            Faults = $traversal[$index].Faults
            StopReason = $traversal[$index].StopReason
            TreeNodes = $traversal[$index].TreeNodes
            VisitedPeakEntries = $traversal[$index].VisitedPeakEntries
            VisitedKind = $traversal[$index].VisitedKind
            VisitedBytes = $traversal[$index].VisitedBytes
            VisitedBuckets = $traversal[$index].VisitedBuckets
            VisitedGrows = $traversal[$index].VisitedGrows
            VisitedPages = $traversal[$index].VisitedPages
            VisitedCapacityExceeded = $traversal[$index].VisitedCapacityExceeded
            FirstVisitReferences = $traversal[$index].FirstVisitReferences
            RevisitReferences = $traversal[$index].RevisitReferences
            GetClassFromObjectFirstVisitCalls = $traversal[$index].GetClassFromObjectFirstVisitCalls
            GetClassFromObjectRevisitCalls = $traversal[$index].GetClassFromObjectRevisitCalls
            RawMethodTableClassReads = $traversal[$index].RawMethodTableClassReads
            ObjectHeaderChecks = $lookupStats[$index].ObjectHeaderChecks
            InlineVtLookups = $lookupStats[$index].InlineVtLookups
            InlineVtFound = $lookupStats[$index].InlineVtFound
            InlineVtFoundPercent = $(if ($lookupStats[$index].InlineVtLookups -eq 0) { 0 } else { [Math]::Round(($lookupStats[$index].InlineVtFound * 100) / $lookupStats[$index].InlineVtLookups, 2) })
            InlineVtCacheHits = $lookupStats[$index].InlineVtCacheHits
            InlineVtCacheMisses = $lookupStats[$index].InlineVtCacheMisses
            InlineVtCacheHitPercent = $(if ($lookupStats[$index].InlineVtLookups -eq 0) { 0 } else { [Math]::Round(($lookupStats[$index].InlineVtCacheHits * 100) / $lookupStats[$index].InlineVtLookups, 2) })
            TerminalStopEdgeSkips = $lookupStats[$index].TerminalStopEdgeSkips
            VisitedLastPageHits = $lookupStats[$index].VisitedLastPageHits
            VisitedPageIndexLookups = $lookupStats[$index].VisitedPageIndexLookups
            VisitedPageIndexProbes = $lookupStats[$index].VisitedPageIndexProbes
            VisitedLastPageHitPercent = $(if (($lookupStats[$index].VisitedLastPageHits + $lookupStats[$index].VisitedPageIndexLookups) -eq 0) { 0 } else { [Math]::Round(($lookupStats[$index].VisitedLastPageHits * 100) / ($lookupStats[$index].VisitedLastPageHits + $lookupStats[$index].VisitedPageIndexLookups), 2) })
            VisitedPageIndexProbesPerLookup = $(if ($lookupStats[$index].VisitedPageIndexLookups -eq 0) { 0 } else { [Math]::Round($lookupStats[$index].VisitedPageIndexProbes / $lookupStats[$index].VisitedPageIndexLookups, 4) })
            TreeLeaves = $treeFanout[$index].Leaves
            TreeChildren1To4 = $treeFanout[$index].Children1To4
            TreeChildren5To8 = $treeFanout[$index].Children5To8
            TreeChildren9To16 = $treeFanout[$index].Children9To16
            TreeChildren17Plus = $treeFanout[$index].Children17Plus
            TreeMaxChildren = $treeFanout[$index].MaxChildren
            TotalSizeCalls = $totalSizeCalls
            RootSizeCalls = $sizeCalls[$index].Root
            StaticRootSizeCalls = $sizeCalls[$index].StaticRoot
            RootScannableSizeCalls = $sizeCalls[$index].RootScannable
            RootLeafSizeCalls = $sizeCalls[$index].RootLeaf
            StaticRootScannableSizeCalls = $sizeCalls[$index].StaticRootScannable
            StaticRootLeafSizeCalls = $sizeCalls[$index].StaticRootLeaf
            FirstVisitScannableSizeCalls = $sizeCalls[$index].FirstVisitScannable
            FirstVisitLeafSizeCalls = $sizeCalls[$index].FirstVisitLeaf
            RevisitSizeCalls = $sizeCalls[$index].Revisit
            FailedOrZeroSizeCalls = $sizeCalls[$index].FailedOrZero
            StackRoots = $roots[$index].Stack
            StaticRoots = $roots[$index].Static
            FinalizerRoots = $roots[$index].Finalizer
            HandleRoots = $roots[$index].Handle
            PinningRoots = $roots[$index].Pinning
            ConditionalWeakTableRoots = $roots[$index].ConditionalWeakTable
            ComRoots = $roots[$index].Com
            OtherRoots = $roots[$index].Other
            UnknownRoots = $roots[$index].Unknown
            ObservedStackRoots = $observedRoots[$index].Stack
            ObservedStaticRoots = $observedRoots[$index].Static
            ObservedFinalizerRoots = $observedRoots[$index].Finalizer
            ObservedHandleRoots = $observedRoots[$index].Handle
            ObservedPinningRoots = $observedRoots[$index].Pinning
            ObservedConditionalWeakTableRoots = $observedRoots[$index].ConditionalWeakTable
            ObservedComRoots = $observedRoots[$index].Com
            ObservedOtherRoots = $observedRoots[$index].Other
            ObservedUnknownRoots = $observedRoots[$index].Unknown
            DuplicateRootAddresses = $rootDecisions[$index].DuplicateAddresses
            InteriorRootsSkipped = $rootDecisions[$index].InteriorSkipped
            WeakRootsObserved = $rootDecisions[$index].WeakObserved
            RootClassLookupFailures = $rootDecisions[$index].ClassLookupFailed
            RootSizeLookupFailures = $rootDecisions[$index].SizeLookupFailed
            RootGetClassFromObjectCalls = $rootDecisions[$index].RootGetClassFromObjectCalls
            RootWork = [pscustomobject]$workByCategory
        }
    }

    return $records
}

function Write-RunDashboard
{
    param(
        [object] $Results,
        [string] $Path
    )

    $json = ($Results | ConvertTo-Json -Depth 12 -Compress).Replace("</", "<\/")
    $template = @'
<!doctype html>
<html lang="en">
<head>
<meta charset="utf-8">
<meta name="viewport" content="width=device-width,initial-scale=1">
<title>Reference-chain benchmark</title>
<style>
:root{color-scheme:dark;--bg:#10141d;--panel:#181e2a;--line:#2b3547;--text:#eef2f8;--muted:#9aa8bc;--blue:#65a7ff;--purple:#ba8cff;--green:#57d39b;--orange:#ffb454;--red:#ff6b76}
*{box-sizing:border-box}body{margin:0;background:var(--bg);color:var(--text);font:14px/1.45 Segoe UI,Arial,sans-serif}main{max-width:1500px;margin:auto;padding:28px}
h1{font-size:30px;margin:0 0 4px}.subtitle{color:var(--muted);margin-bottom:22px}.cards{display:grid;grid-template-columns:repeat(auto-fit,minmax(190px,1fr));gap:12px}.card,.panel{background:var(--panel);border:1px solid var(--line);border-radius:10px}.card{padding:15px}.card .value{font-size:25px;font-weight:650;margin-top:4px}.card .label{color:var(--muted)}
.grid{display:grid;grid-template-columns:repeat(auto-fit,minmax(480px,1fr));gap:14px;margin-top:14px}.panel{padding:17px;overflow:hidden}.panel h2{font-size:17px;margin:0 0 12px}.chart{min-height:260px}
svg{width:100%;height:auto}.legend{display:flex;gap:18px;flex-wrap:wrap;margin-top:8px;color:var(--muted)}.dot{display:inline-block;width:9px;height:9px;border-radius:50%;margin-right:6px}
table{width:100%;border-collapse:collapse;font-variant-numeric:tabular-nums}th,td{padding:8px 9px;border-bottom:1px solid var(--line);text-align:right;white-space:nowrap}th:first-child,td:first-child{text-align:left}th{color:var(--muted);font-weight:600;position:sticky;top:0;background:var(--panel)}
.table-wrap{overflow:auto;max-height:600px}.ok{color:var(--green)}.bad{color:var(--red)}code{color:#cbd8ea}.footer{color:var(--muted);margin-top:18px}
@media(max-width:700px){main{padding:16px}.grid{grid-template-columns:1fr}}
</style>
</head>
<body><main>
<h1 id="title"></h1><div class="subtitle" id="subtitle"></div>
<div class="cards" id="cards"></div>
<div class="grid">
  <section class="panel"><h2>Process wall time and CPU time</h2><div class="chart" id="processChart"></div></section>
  <section class="panel"><h2>Heap dump and traversal duration</h2><div class="chart" id="durationChart"></div></section>
  <section class="panel"><h2>Surviving and traversed objects</h2><div class="chart" id="objectsChart"></div></section>
  <section class="panel"><h2>Parsed roots</h2><div class="chart" id="rootsChart"></div></section>
</div>
<section class="panel" style="margin-top:14px"><h2>Dump details</h2><div class="table-wrap"><table id="details"></table></div></section>
<div class="footer" id="footer"></div>
</main>
<script>
const data=__DATA__;
const colors=['#65a7ff','#ba8cff','#57d39b','#ffb454','#ff6b76'];
const median=v=>{const a=[...v].filter(Number.isFinite).sort((x,y)=>x-y);if(!a.length)return NaN;const m=Math.floor(a.length/2);return a.length%2?a[m]:(a[m-1]+a[m])/2};
const integer={format:v=>fmt(v)};const decimal={format:v=>fmt(v,2)};
const runs=data.Runs.map(r=>({run:r.Run,wallTimeMs:r.WallTimeMs,cpuTimeMs:r.CpuTimeMs,averageCpuPercent:r.AverageCpuPercent,privateBytes:r.PrivateBytes,gcPauseTimeMs:r.GcPauseTimeMs,dumps:r.Dumps.map(d=>({dump:d.Dump,phase:d.Phase,heapDumpDurationMs:d.HeapDumpDurationMs,heapObjects:d.HeapObjects,heapBytes:d.HeapBytes,traversalDurationMs:d.TraversalDurationMs,traversalRoots:d.TraversalRoots,observedRoots:d.ObservedRoots,traversalObjects:d.TraversalObjects,traversalEdges:d.TraversalEdges,traversalAmplification:d.TraversalAmplification,treeNodes:d.TreeNodes,objectsPerMs:d.ObjectsPerMs,stackCapacity:d.StackCapacity,faults:d.Faults,stopReason:d.StopReason,visitedPeakEntries:d.VisitedPeakEntries,visitedBytes:d.VisitedBytes,visitedBuckets:d.VisitedBuckets,visitedGrows:d.VisitedGrows,totalSizeCalls:d.TotalSizeCalls,getClassCalls:d.GetClassFromObjectFirstVisitCalls+d.GetClassFromObjectRevisitCalls,duplicateRoots:d.DuplicateRootAddresses}))}));
const dumps=runs.flatMap(r=>r.dumps.map(d=>({...d,run:r.run,label:`R${r.run}/D${d.dump}`})));
const fmt=(v,d=0)=>Number.isFinite(v)?new Intl.NumberFormat(undefined,{maximumFractionDigits:d}).format(v):'n/a';
document.getElementById('title').textContent=`Reference-chain benchmark: ${data.Label}`;
document.getElementById('subtitle').textContent=`${data.Validity} • ${data.Configuration.Policy}/${data.Configuration.Mode} • requested ${data.Configuration.Gc} GC • ${runs.length} process run(s), ${dumps.length} heap dump(s)`;
const cards=[
 ['Fixed-work wall time',`${fmt(median(runs.map(x=>x.wallTimeMs))/1000,2)} s`],
 ['Median CPU time',`${fmt(median(runs.map(x=>x.cpuTimeMs))/1000,2)} s`],
 ['Average CPU usage',`${fmt(median(runs.map(x=>x.averageCpuPercent)),1)}%`],
 ['Private memory',`${fmt(median(runs.map(x=>x.privateBytes))/1048576,1)} MiB`],
 ['GC pause time',`${fmt(median(runs.map(x=>x.gcPauseTimeMs))/1000,2)} s`],
 ['Heap dump duration',`${fmt(median(dumps.map(x=>x.heapDumpDurationMs)),0)} ms`],
 ['Traversal duration',`${fmt(median(dumps.map(x=>x.traversalDurationMs)),0)} ms`],
 ['Surviving objects',integer.format(median(dumps.map(x=>x.heapObjects)))],
 ['Parsed roots',integer.format(median(dumps.map(x=>x.traversalRoots)))],
 ['Traversed objects',integer.format(median(dumps.map(x=>x.traversalObjects)))],
 ['Traversal amplification',`${fmt(median(dumps.map(x=>x.traversalAmplification)),2)}x`],
 ['Examined references',integer.format(median(dumps.map(x=>x.traversalEdges)))],
 ['Visited memory',`${fmt(median(dumps.map(x=>x.visitedBytes))/1048576,1)} MiB`],
 ['GetObjectSize2 calls',integer.format(median(dumps.map(x=>x.totalSizeCalls)))],
 ['GetClassFromObject calls',integer.format(median(dumps.map(x=>x.getClassCalls)))],
 ['Duplicate root addresses',integer.format(median(dumps.map(x=>x.duplicateRoots)))]
];
document.getElementById('cards').innerHTML=cards.map(x=>`<div class="card"><div class="label">${x[0]}</div><div class="value">${x[1]}</div></div>`).join('');
function chart(id,labels,series,valueFormat){
 series=series.filter(s=>s.values.length&&s.values.every(Number.isFinite));
 if(!series.length){document.getElementById(id).textContent='n/a';return;}
 const w=900,h=270,p={l:62,r:18,t:18,b:42};const values=series.flatMap(s=>s.values);const max=Math.max(...values,1)*1.08;const x=i=>p.l+(labels.length===1?(w-p.l-p.r)/2:i*(w-p.l-p.r)/(labels.length-1));const y=v=>h-p.b-v*(h-p.t-p.b)/max;
 let svg=`<svg viewBox="0 0 ${w} ${h}" role="img">`;
 for(let i=0;i<=4;i++){const yy=p.t+i*(h-p.t-p.b)/4;const value=max*(1-i/4);svg+=`<line x1="${p.l}" y1="${yy}" x2="${w-p.r}" y2="${yy}" stroke="#2b3547"/><text x="${p.l-8}" y="${yy+4}" text-anchor="end" fill="#9aa8bc" font-size="11">${valueFormat(value)}</text>`}
 series.forEach((s,si)=>{const points=s.values.map((v,i)=>`${x(i)},${y(v)}`).join(' ');svg+=`<polyline points="${points}" fill="none" stroke="${colors[si]}" stroke-width="2.5"/>`;s.values.forEach((v,i)=>svg+=`<circle cx="${x(i)}" cy="${y(v)}" r="3" fill="${colors[si]}"><title>${labels[i]}: ${valueFormat(v)}</title></circle>`)});
 const step=Math.max(1,Math.ceil(labels.length/12));labels.forEach((l,i)=>{if(i%step===0||i===labels.length-1)svg+=`<text x="${x(i)}" y="${h-15}" text-anchor="middle" fill="#9aa8bc" font-size="11">${l}</text>`});svg+='</svg>';
 svg+=`<div class="legend">${series.map((s,i)=>`<span><i class="dot" style="background:${colors[i]}"></i>${s.name}</span>`).join('')}</div>`;document.getElementById(id).innerHTML=svg;
}
chart('processChart',runs.map(x=>`Run ${x.run}`),[
 {name:'Fixed work (s)',values:runs.map(x=>x.wallTimeMs===null?null:x.wallTimeMs/1000)},
 {name:'CPU time (s)',values:runs.map(x=>x.cpuTimeMs/1000)}
],v=>fmt(v,1));
chart('durationChart',dumps.map(x=>x.label),[
 {name:'Heap dump (ms)',values:dumps.map(x=>x.heapDumpDurationMs)},
 {name:'Traversal (ms)',values:dumps.map(x=>x.traversalDurationMs)}
],v=>fmt(v,0));
chart('objectsChart',dumps.map(x=>x.label),[
 {name:'Surviving objects',values:dumps.map(x=>x.heapObjects)},
 {name:'Traversed objects',values:dumps.map(x=>x.traversalObjects)}
],v=>integer.format(Math.round(v)));
chart('rootsChart',dumps.map(x=>x.label),[
 {name:'Observed roots',values:dumps.map(x=>x.observedRoots)},
 {name:'Traversed roots',values:dumps.map(x=>x.traversalRoots)}
],v=>integer.format(Math.round(v)));
const columns=[
 ['Dump',x=>x.label],['Phase',x=>x.phase],['Heap ms',x=>integer.format(x.heapDumpDurationMs)],['Traversal ms',x=>integer.format(x.traversalDurationMs)],
 ['Survivors',x=>integer.format(x.heapObjects)],['Observed roots',x=>integer.format(x.observedRoots)],['Traversed roots',x=>integer.format(x.traversalRoots)],['Traversed',x=>integer.format(x.traversalObjects)],['Edges',x=>integer.format(x.traversalEdges)],
 ['Visited MiB',x=>fmt(x.visitedBytes/1048576,1)],['Size calls',x=>integer.format(x.totalSizeCalls)],['Class calls',x=>integer.format(x.getClassCalls)],['Faults',x=>integer.format(x.faults)],['Stop',x=>x.stopReason??'']
];
document.getElementById('details').innerHTML=`<thead><tr>${columns.map(c=>`<th>${c[0]}</th>`).join('')}</tr></thead><tbody>${dumps.map(x=>`<tr>${columns.map((c,i)=>`<td class="${i>8&&(x.faults||(x.stopReason&&x.stopReason!=='none'))?'bad':''}">${c[1](x)}</td>`).join('')}</tr>`).join('')}</tbody>`;
document.getElementById('footer').textContent=`Commit ${data.Commit} • Profiler ${data.ProfilerSha256.substring(0,12)} • Generated ${data.CreatedUtc}`;
</script></body></html>
'@

    $template.Replace("__DATA__", $json) | Set-Content -LiteralPath $Path -Encoding UTF8
}

$repoRoot = (Resolve-Path (Join-Path $PSScriptRoot "..\..\..")).Path
if ([string]::IsNullOrWhiteSpace($OutputRoot))
{
    $OutputRoot = Join-Path $repoRoot "artifacts\reference-chain"
}

$OutputRoot = [IO.Path]::GetFullPath($OutputRoot)
if ([string]::IsNullOrWhiteSpace($Label) -or
    $Label -in @(".", "..") -or
    $Label -ne [IO.Path]::GetFileName($Label))
{
    throw "Label must be a single folder name."
}

$labelDirectory = Join-Path $OutputRoot $Label
if ($Prepare -and ($BlockId -or $RemoveLabel -or $Param -lt 25)) { throw 'Prepare new workloads separately, before reservation.' }
if ($RemoveLabel)
{
    if ($BlockId -or $Label -like 'rc-m1-*') { throw 'Cannot remove trial labels.' }
    if (-not (Test-Path -LiteralPath $labelDirectory -PathType Container))
    {
        throw "Label '$Label' does not exist at '$labelDirectory'."
    }

    Remove-Item -LiteralPath $labelDirectory -Recurse -Force
    Write-Host "Removed label '$Label': $labelDirectory"
    return
}

$gateLabel = $null
$controls = $false
if ($BlockId)
{
    if (!$Variant -or !$Workload -or !$Scale -or
        $Label -cne "rc-m0-$Variant-$Workload-$Scale-$Profile-$Seed-$BlockId")
    {
        throw 'Expected a matching laptop driver invocation.'
    }
    Assert-Reservation @(Read-Reservation $BlockId -PhasesOnly) $BlockId $Label $Seed -Launching
    $gateLabel = $Label
    $Label = $Label -creplace '^rc-m0-', 'rc-m1-'
    $labelDirectory = Join-Path $OutputRoot $Label
    if ($Profile -cin 'PinnedA_Server_On_0_0_250_Forced_Walk', 'PinnedB_Server_On_0_0_250_Forced_Walk')
    {
        # The pre-migration series must use the original script, sample and
        # profiler from the same clean, separately prepared B0 worktree.
        if ($Workload -cne 'W0' -or $Scale -ne 1 -or $DurationSeconds -ne 250 -or $WarmupSeconds -ne 1)
        {
            throw 'Pinned controls require untouched W0 and five 50-second processes.'
        }
        $b0 = (& git -C (Split-Path -Parent $ProfilerPath) rev-parse --show-toplevel).Trim()
        $revision = (& git -C $b0 rev-parse HEAD).Trim()
        $pinned = Join-Path $b0 'profiler/build/ReferenceChain/run.ps1'
        $bin = Join-Path $b0 'artifacts/profiler-build/bin/Release-x64/profiler/src'
        $app = Join-Path $bin 'Demos/Samples.Computer01/net10.0/Samples.Computer01'
        if ($revision -cne 'd89223ca76cb0e83f0e6f5d7dc04b1a330fd6c36' -or
            [IO.Path]::GetFullPath($ProfilerPath) -ne [IO.Path]::GetFullPath((Join-Path $bin 'ProfilerEngine/Datadog.Profiler.Native.Windows/Datadog.Profiler.Native.dll')))
        {
            throw 'Expected the pinned B0 build.'
        }
        & git -C $b0 diff --quiet HEAD --
        if ($LASTEXITCODE) { throw 'Expected a clean B0 checkout.' }
        $manifest = @{
            GateLabel = $gateLabel; ReservationId = $BlockId; Commit = $revision
            RunnerSha256 = (Get-FileHash -LiteralPath $pinned).Hash
            ProcessSha256 = (Get-FileHash -LiteralPath "$app.exe").Hash
            ApplicationSha256 = (Get-FileHash -LiteralPath "$app.dll").Hash
            RuntimeConfigSha256 = (Get-FileHash -LiteralPath "$app.runtimeconfig.json").Hash
            ProfilerSha256 = (Get-FileHash -LiteralPath $ProfilerPath).Hash
        }
        Assert-PinnedConfig "$app.runtimeconfig.json"
        Invoke-PinnedRunner $pinned $Label $OutputRoot
        $manifest.EffectiveSettings = @(Get-PinnedSettings $labelDirectory "$app.runtimeconfig.json")
        $manifest.Validity = 'descriptive-only'
        $manifest.Reason = 'Original sample cannot attest heap count or managed limit. Check complete gate trace separately.'
        $manifest | ConvertTo-Json | Out-File -LiteralPath "$labelDirectory/pinned.json" -NoClobber
        $record = Get-Content -LiteralPath "$labelDirectory/results.json" -Raw | ConvertFrom-Json
        if ($record.SchemaVersion -ne 4 -or $record.Runs.Count -ne 5 -or $record.Commit -cne $revision -or
            $record.ProfilerSha256 -cne $manifest.ProfilerSha256 -or $record.ApplicationSha256 -cne $manifest.ProcessSha256 -or
            @($record.Runs | Where-Object { $_.WallTimeMs -lt 50000 -or $_.Dumps.Count -lt 3 }).Count)
        {
            throw 'Incomplete W0 recording.'
        }
        return
    }
    $RunCount = 1
    $Param = if ($Workload -eq 'W0') { 7 } else { 24 + [int]$Workload.Substring(1) }
    if ($Profile.Length -gt 48 -or
        $Profile -cnotmatch '^(Default|D|G1|L1|S1)_(Server|Workstation|S|W)_(On|Off)_(0|2|4)_(0|256|512|1024|2048)_(\d+)_(Forced|Live)_(Disabled|Histogram|Walk|Controls)(?:_([A-Za-z0-9]+(?:_[A-Za-z0-9]+)*))?$' -or
        [int]$Matches[6] -ne $DurationSeconds)
    {
        throw 'Invalid or mismatched reservation profile.'
    }
    $Profile = if ($Matches[1] -eq 'D') { 'Default' } else { $Matches[1] }
    $Gc = if ($Matches[2].StartsWith('S')) { 'Server' } else { 'Workstation' }
    $Background, $HeapCount, $ManagedLimitMiB, $Policy = $Matches[3,4,5,7]
    if ($Matches[9]) { $Shape = $Matches[9].Replace('_', '-') }
    $controls = $Matches[8] -eq 'Controls'
    if ($controls -and $Variant -eq 'B0m') { throw 'Cost controls need exactly B0, P and C.' }
    $Mode = if ($controls) { @{ B0 = 'Disabled'; P = 'Histogram'; C = 'Walk' }[$Variant] } else { $Matches[8] }
}
elseif ($Workload -or $Variant) { throw 'Workload and Variant are reserved for the laptop driver.' }
if ($Profile -cnotin 'Default', 'G1', 'L1', 'S1' -or ($HeapCount -and $Gc -ne 'Server') -or
    ($Profile -ne 'G1' -and $HeapCount) -or ($Profile -ne 'L1' -and $ManagedLimitMiB) -or
    ($Profile -eq 'G1' -and !(($Param -eq 36 -and $Scale -eq 100000) -or ($Param -eq 32 -and $Scale -eq 1000000))) -or
    ($Profile -eq 'L1' -and (!$Scale -or $Param -notin 33, 34, 36 -or ($Param -eq 36 -and $Scale -ne 100000))) -or
    ($Profile -eq 'S1' -and ($Param -notin 33, 34 -or $DurationSeconds -ne $(if ($BlockId) { 14400 } else { 900 }))))
{
    throw 'Unsupported GC, limit, duration or workload/profile pairing.'
}
if ($Param -lt 25 -and ($Shape -or (!$BlockId -and $Scale))) { throw 'Legacy shapes cannot be scaled.' }
if ($Param -ge 25)
{
    # Match the sample defaults explicitly so missing flags never mean
    # "accept any effective shape" in a marker or comparison.
    if (!$Shape)
    {
        $Shape = @(
            'same-1', 'equal-1', 'closed-32-2', 'first-32-2', 'owners', 'middle', 'single', 'ordered-64',
            'low', 'leak', 'disjoint', 'cache', 'buffers-1024', 'sparse', 'packed'
        )[$Param - 25]
    }
    if (!$Scale) { $Scale = if ($Param -eq 37) { 1 } else { 128 } }
}
if ($Profile -eq 'S1') { $RunCount = 1 }
$settings = [ordered]@{
    Configuration = $Configuration; Architecture = $Architecture; Framework = $Framework
    Param = $Param; Scale = $Scale; Seed = $Seed; Shape = $Shape; Profile = $Profile
    Gc = $Gc; Background = $Background; HeapCount = $HeapCount; ManagedLimitBytes = [long]$ManagedLimitMiB * 1MB
    Policy = $Policy; Mode = $Mode; Controls = $controls
    SnapshotIntervalSeconds = $(if ($Policy -eq 'Forced') { $SnapshotIntervalSeconds })
    WalkLimitMs = $null; NativeLimitBytes = $null; WorkLimit = $null
    RunCount = $RunCount; DurationSeconds = $DurationSeconds; WarmupSeconds = $WarmupSeconds
}

$configurationPlatform = "$Configuration-$Architecture"
if ([string]::IsNullOrWhiteSpace($ProfilerPath))
{
    $ProfilerPath = Join-Path $repoRoot "artifacts\profiler-build\bin\$configurationPlatform\profiler\src\ProfilerEngine\Datadog.Profiler.Native.Windows\Datadog.Profiler.Native.dll"
}
if ([string]::IsNullOrWhiteSpace($ApplicationPath))
{
    $ApplicationPath = Join-Path $repoRoot "artifacts\profiler-build\bin\$configurationPlatform\profiler\src\Demos\Samples.Computer01\$Framework\Samples.Computer01.exe"
}
if (-not (Test-Path -LiteralPath $ProfilerPath -PathType Leaf))
{
    throw "Profiler not found at '$ProfilerPath'. Build it before running the benchmark."
}
if (-not (Test-Path -LiteralPath $ApplicationPath -PathType Leaf))
{
    throw "Samples.Computer01 not found at '$ApplicationPath'. Build it before running the benchmark."
}

if (Test-Path -LiteralPath $labelDirectory)
{
    throw "Label '$Label' already exists at '$labelDirectory'. Choose a new label."
}
$ProfilerPath = (Resolve-Path -LiteralPath $ProfilerPath).ProviderPath
$ApplicationPath = (Resolve-Path -LiteralPath $ApplicationPath).ProviderPath
$managedPath = [IO.Path]::ChangeExtension($ApplicationPath, '.dll')
$runtimeConfig = [IO.Path]::ChangeExtension($ApplicationPath, '.runtimeconfig.json')
if (!$Prepare) { New-Item -ItemType Directory -Path $labelDirectory | Out-Null }

$environment = [ordered]@{
    "CORECLR_ENABLE_PROFILING" = "1"
    "CORECLR_PROFILER" = "{BD1A650D-AC5D-4896-B64F-D6FA25D6B26A}"
    "CORECLR_PROFILER_PATH" = $ProfilerPath
    "CORECLR_PROFILER_PATH_64" = $ProfilerPath
    "CORECLR_PROFILER_PATH_32" = $ProfilerPath
    "COR_ENABLE_PROFILING" = "1"
    "COR_PROFILER" = "{BD1A650D-AC5D-4896-B64F-D6FA25D6B26A}"
    "COR_PROFILER_PATH" = $ProfilerPath
    "COR_PROFILER_PATH_64" = $ProfilerPath
    "COR_PROFILER_PATH_32" = $ProfilerPath
    "COMPlus_EnableDiagnostics" = "1"
    "DD_PROFILING_ENABLED" = "1"
    "DD_PROFILING_MANAGED_ACTIVATION_ENABLED" = "0"
    "DD_INTERNAL_PROFILING_HEAPSNAPSHOT_REFERENCE_TREE_FORMAT" = "5"
    "DD_PROFILING_CPU_ENABLED" = "0"
    "DD_PROFILING_WALLTIME_ENABLED" = "0"
    "DD_PROFILING_EXCEPTION_ENABLED" = "0"
    "DD_PROFILING_ALLOCATION_ENABLED" = "0"
    "DD_PROFILING_LOCK_ENABLED" = "0"
    "DD_PROFILING_GC_ENABLED" = "1"
    "DD_PROFILING_HEAP_ENABLED" = "0"
    "DD_GC_THREADS_CPUTIME_ENABLED" = "0"
    "DD_THREAD_LIFETIME_ENABLED" = "0"
    "DD_TRACE_ENABLED" = "0"
    "DD_TRACE_DEBUG" = "1"
    "DD_PROFILING_UPLOAD_PERIOD" = "5"
    "DD_SERVICE" = "dd-dotnet-reference-chain-benchmark"
}

$commit = (& git -C $repoRoot rev-parse HEAD).Trim()
$resultsPath = Join-Path $labelDirectory "results.json"
$results = [ordered]@{
    SchemaVersion = 5; Label = $Label; CreatedUtc = [DateTime]::UtcNow.ToString("O")
    Commit = $commit; Configuration = $settings; Runs = @()
    ReservationId = $BlockId; GateLabel = $gateLabel; Validity = 'interrupted'
    Reason = 'Incomplete process'; TimerFrequencyHz = [Diagnostics.Stopwatch]::Frequency
    MemorySampling = 'Private bytes sampled at 1 s; process peak working set at last poll'
}
try
{
    $results.ProfilerSha256 = (Get-FileHash -LiteralPath $ProfilerPath).Hash
    $results.ProcessSha256 = (Get-FileHash -LiteralPath $ApplicationPath).Hash
    $results.ApplicationSha256 = (Get-FileHash -LiteralPath $managedPath).Hash
    $results.RuntimeConfigSha256 = (Get-FileHash -LiteralPath $runtimeConfig).Hash
    $results.DriverSha256 = (Get-FileHash -LiteralPath $PSCommandPath).Hash
    $results.WorkloadDriverSha256 = (Get-FileHash -LiteralPath "$PSScriptRoot/Workload.ps1").Hash
    $results.ProducerCheckSha256 = (Get-FileHash -LiteralPath "$PSScriptRoot/Producers.ps1").Hash
    $results.ProducerId = Assert-Producers $ApplicationPath $ProfilerPath $settings $results $OutputRoot -Prepare:$Prepare -Reserved:([bool]$BlockId)
    if ($Prepare) { Write-Host "Producer preflight: $($results.ProducerId)"; return }
    for ($run = 1; $run -le $RunCount; $run++)
    {
        $runDirectory = Join-Path $labelDirectory ("run-{0:D2}" -f $run)
        $logDirectory = Join-Path $runDirectory "logs"
        $profileDirectory = Join-Path $runDirectory "pprof"
        New-Item -ItemType Directory -Path $logDirectory, $profileDirectory -Force | Out-Null

        Write-Host "[$run/$RunCount] Computer01 reference-chain $Param, $Policy/$Mode..."
        $start = New-WorkloadStartInfo $ApplicationPath $settings $environment $runDirectory
        $row = Invoke-Workload $start $settings $runDirectory
        $results.Runs += $row
        $row.Run = $run
        if ($row.ExitCode) { throw "Computer01 exited with $($row.ExitCode)." }
        $metrics = Get-ManagedMetrics (Join-Path $runDirectory "Managed_metrics.json")
        $row.PrivateBytes = $metrics['metric.runtime.process.private_bytes']
        $row.GcPauseTimeMs = $metrics['metric.runtime.dotnet.gc.pause_time']
        $evidence = Get-WorkEvidence $runDirectory $settings $row.ProcessElapsedMs
        foreach ($key in $evidence.Keys) { $row[$key] = $evidence[$key] }
        $row.CpuMsPerWorkUnit = if ($row.WallTimeMs -and $row.WorkUnits) { $row.CpuTimeMs / $row.WorkUnits }
        if ($row.WindowElapsedMs -gt $row.ProcessElapsedMs) { $row.Issues += 'impossible-stream-duration' }
        $row.Dumps = @(Get-NativeDumpRecords $logDirectory $Mode)
        if ($Mode -eq 'Disabled' -and $row.Dumps.Count) { throw 'Unexpected disabled-mode dump.' }
        $row.CompletedDumps = if (Test-SnapshotWindow $row $settings) { $row.Dumps.Count }
        if ($null -eq $row.CompletedDumps) { $row.Issues += 'snapshot-monitoring-unverified' }
        if ($Policy -eq 'Forced' -and $Mode -ne 'Disabled' -and $row.CompletedDumps -lt 3) { $row.Issues += 'forced-target-missed' }
        if ($Mode -eq 'Walk' -and @($row.Dumps | Where-Object { $_.Faults -or $_.StopReason -ne 'none' }).Count)
        {
            $row.Issues += 'incomplete-walk'
        }
        if ($row.ProcessElapsedMs -lt 1000 * ($WarmupSeconds + $DurationSeconds)) { $row.Issues += 'short-window' }
        if ($Profile -eq 'S1' -and $BlockId -and $row.Checkpoints.Count -ne 4) { $row.Issues += 'missing-hour' }
        if ($BlockId -and $row.Issues.Count) { throw "Unverified workload: $($row.Issues -join ', ')." }
    }
    $results.Validity = if ($BlockId) { 'pending-release' } else { 'exploratory' }
    $results.Reason = if ($BlockId) { 'Requires final reservation trace and all peers' } else { 'No reservation' }
}
catch
{
    $results.Reason = $_.Exception.Message
    throw
}
finally
{
    if (!$Prepare) { $results | ConvertTo-Json -Depth 16 | Set-Content -LiteralPath $resultsPath -Encoding UTF8 }
}

$flatRows = foreach ($run in $results.Runs)
{
    $records = $run.Dumps
    if (!$records.Count) { $records = @(@{}) }
    foreach ($record in $records)
    {
        # The histogram-only and no-dump rows have no traversal counters.
        $dump = @{}
        if ($record -is [pscustomobject])
        {
            foreach ($field in $record.PSObject.Properties) { $dump[$field.Name] = $field.Value }
        }
        $flat = [ordered]@{
            Run = $run.Run
            ProcessElapsedMs = $run.ProcessElapsedMs
            WorkUnits = $run.WorkUnits
            WindowElapsedMs = $run.WindowElapsedMs
            CompletedEpisodes = $run.CompletedEpisodes
            InterruptedEpisodes = $run.InterruptedEpisodes
            CompletedDumps = $run.CompletedDumps
            WallTimeMs = $run.WallTimeMs
            CpuTimeMs = $run.CpuTimeMs
            AverageCpuPercent = $run.AverageCpuPercent
            PrivateBytes = $run.PrivateBytes
            GcPauseTimeMs = $run.GcPauseTimeMs
        }
        foreach ($name in @(
            'Dump', 'Phase', 'HeapDumpDurationMs', 'TraversalDurationMs', 'HeapObjects', 'HeapBytes',
            'TraversalRoots', 'ObservedRoots', 'TraversalObjects', 'TraversalEdges', 'TraversalAmplification',
            'TreeNodes', 'VisitedKind', 'VisitedBytes', 'VisitedPages', 'VisitedCapacityExceeded', 'TotalSizeCalls',
            'FirstVisitScannableSizeCalls', 'FirstVisitLeafSizeCalls', 'RevisitSizeCalls',
            'GetClassFromObjectFirstVisitCalls', 'GetClassFromObjectRevisitCalls', 'RawMethodTableClassReads',
            'ObjectHeaderChecks', 'InlineVtLookups', 'InlineVtFound', 'InlineVtFoundPercent', 'InlineVtCacheHits',
            'InlineVtCacheMisses', 'InlineVtCacheHitPercent', 'TerminalStopEdgeSkips', 'VisitedLastPageHits',
            'VisitedPageIndexLookups', 'VisitedPageIndexProbes', 'VisitedLastPageHitPercent',
            'VisitedPageIndexProbesPerLookup', 'TreeLeaves', 'TreeChildren1To4', 'TreeChildren5To8',
            'TreeChildren9To16', 'TreeChildren17Plus', 'TreeMaxChildren', 'DuplicateRootAddresses',
            'InteriorRootsSkipped', 'WeakRootsObserved', 'Faults', 'StopReason'
        )) { $flat[$name] = $dump[$name] }
        [pscustomobject]$flat
    }
}
$flatRows | Export-Csv -LiteralPath (Join-Path $labelDirectory "results.csv") -NoTypeInformation

$dashboardPath = Join-Path $labelDirectory "dashboard.html"
Write-RunDashboard -Results $results -Path $dashboardPath

Write-Host "Results:   $resultsPath"
Write-Host "Dashboard: $dashboardPath"
if ($OpenDashboard)
{
    Start-Process $dashboardPath
}
