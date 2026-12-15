#requires -Version 7.0

# Pure checks on normalized inputs. No workload launch, reservation or acceptance decision.
function Test-M3Duration($Value)
{
    return ($Value -is [double] -or $Value -is [long] -or $Value -is [int]) -and
        [double]::IsFinite($Value) -and $Value -ge 0
}

function Test-M3Count($Value)
{
    return ($Value -is [long] -or $Value -is [int]) -and $Value -ge 0
}

# A dump is a single non-concurrent induced GC. Never compare clock epochs:
# each source supplies its own duration, joined by process and collection.
function Compare-M3Pause($Dump, $RuntimePauses)
{
    if (!(Test-M3Count $Dump.processId) -or !$Dump.processId -or !(Test-M3Count $Dump.gcNumber) -or
        $Dump.event -cne 'dumpEnd' -or $Dump.exportInvalid -isnot [bool] -or $Dump.exportInvalid) { throw 'Unverified dump.' }
    $pairs = @($RuntimePauses | Where-Object {
        (Test-M3Count $_.processId) -and (Test-M3Count $_.gcNumber) -and
        $_.processId -eq $Dump.processId -and $_.gcNumber -eq $Dump.gcNumber
    })
    if ($pairs.Count -ne 1) { throw 'Missing or ambiguous independent runtime pause.' }
    $pair = $pairs[0]
    if (!(Test-M3Duration $pair.suspendBeginMs) -or !(Test-M3Duration $pair.restartEndMs) -or
        $pair.restartEndMs -lt $pair.suspendBeginMs) { throw 'Invalid runtime boundaries.' }
    $sum = 0.0
    foreach ($key in 'nodeHandlerMs', 'edgeHandlerMs', 'rootHandlerExclusiveMs', 'walkMs', 'residualMs')
    {
        if (!(Test-M3Duration $Dump[$key])) { throw "Unavailable $key." }
        $sum += $Dump[$key]
    }
    # Six decimal places in the diagnostic log; allow only rounding of six operands.
    if (!(Test-M3Duration $Dump.suspensionMs) -or [math]::Abs($sum - $Dump.suspensionMs) -gt 0.0000031)
    {
        throw 'Unreconciled diagnostic pause.'
    }
    $runtimeMs = $pair.restartEndMs - $pair.suspendBeginMs
    return @{
        processId = $Dump.processId; gcNumber = $Dump.gcNumber; runtimeMs = $runtimeMs
        diagnosticMs = $Dump.suspensionMs; differenceMs = $Dump.suspensionMs - $runtimeMs
    }
}

# One fixed-work cell, one seed, one process per variant. Never use elapsed
# reservation time or combine fragments. Return signed differences, not a verdict.
function Compare-M3Controls($Block)
{
    $result = @{
        reservationId = $Block.reservationId; validityReason = $Block.validityReason
        deltasMs = $null; verdict = 'inconclusive'
    }
    if (!$Block.reservationId -or $Block.validityReason -cne 'complete' -or !$Block.run -or
        $Block.interrupted -isnot [bool] -or $Block.interrupted) { return $result }
    if ($Block.rows.Count -ne 7) { throw 'Missing or extra control.' }
    $variants = @{}
    $control = $Block.rows[0]
    if (!$control.cell -or !$control.workUnits -or !$control.workloadHash -or !$control.settingsHash -or
        !(Test-M3Count $control.seed)) { throw 'Missing workload identity.' }
    foreach ($row in $Block.rows)
    {
        if ($row.label -cne "rc-m3-$($row.variant)-$($control.cell)-$($control.seed)-$($Block.run)" -or
            $variants.ContainsKey($row.variant) -or $row.reservationId -cne $Block.reservationId -or
            !(Test-M3Count $row.workUnits) -or !(Test-M3Count $row.seed) -or
            !$row.binaryHash -or !$row.revision -or $row.settingsHash -cne $control.settingsHash -or
            $row.cell -cne $control.cell -or $row.seed -ne $control.seed -or
            $row.workloadHash -cne $control.workloadHash -or $row.workUnits -ne $control.workUnits -or
            $row.complete -isnot [bool] -or !$row.complete -or !(Test-M3Duration $row.workMs))
        {
            throw 'Incomplete, duplicate or unmatched control.'
        }
        $variants[$row.variant] = $row
    }
    $result.labels = @($Block.rows.label)
    $deltas = @{}
    foreach ($pair in @(
        @('histogram', 'off'), @('walk', 'histogram'), @('diagnostic', 'walk'),
        @('observer', 'walk'), @('validation', 'walk'), @('clock', 'walk')))
    {
        $after = $variants[$pair[0]]
        $before = $variants[$pair[1]]
        if (!$after -or !$before) { throw 'Missing control.' }
        if ($pair[1] -eq 'walk' -and (!$before.outputHash -or $after.outputHash -cne $before.outputHash))
        {
            throw 'Output parity not verified.'
        }
        $deltas[$pair[0]] = $after.workMs - $before.workMs
    }
    $result.deltasMs = $deltas
    return $result
}
