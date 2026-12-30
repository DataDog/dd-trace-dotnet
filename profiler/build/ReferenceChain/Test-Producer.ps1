#requires -Version 7.5
param([Parameter(Mandatory)] [string] $ApplicationPath)

Set-StrictMode -Version Latest
$ErrorActionPreference = 'Stop'
. "$PSScriptRoot/Workload.ps1"
. "$PSScriptRoot/Producers.ps1"

# Exercise the real marker producer with tiny inputs, without attaching a
# profiler. Do not retain, print or compare any timings from these probes.
foreach ($case in @(
    @{ Param = 32; Shape = 'ordered-64'; Profile = 'G1' },
    @{ Param = 33; Shape = 'low'; Profile = 'S1' },
    @{ Param = 34; Shape = 'leak'; Profile = 'L1' },
    @{ Param = 35; Shape = 'disjoint'; Profile = 'Default' },
    @{ Param = 36; Shape = 'cache'; Profile = 'G1' }
))
{
    Test-WorkloadProducer (Resolve-Path -LiteralPath $ApplicationPath).ProviderPath $case
    Write-Host "Verified unprofiled marker contract for param $($case.Param)."
}
