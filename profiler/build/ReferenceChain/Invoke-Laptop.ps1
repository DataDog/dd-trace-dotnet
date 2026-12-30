#requires -Version 7.5
[CmdletBinding(PositionalBinding = $false)]
param(
    [Parameter(Mandatory, ParameterSetName = 'Shared')]
    [string] $Executable,

    [Parameter(ParameterSetName = 'Shared')]
    [string[]] $Arguments = @(),

    [Parameter(Mandatory, ParameterSetName = 'Acceptance')]
    [string] $PlanPath,

    [Parameter(Mandatory, ParameterSetName = 'Recovery')]
    [string] $ReleaseAbandoned,

    [Parameter(ParameterSetName = 'Recovery')]
    [switch] $TreeExitVerified
)

Set-StrictMode -Version Latest
$ErrorActionPreference = 'Stop'
if (!$IsWindows -or ![Environment]::Is64BitProcess)
{
    throw 'Requires 64-bit Windows PowerShell Core.'
}
Add-Type -Path "$PSScriptRoot\WindowsJob.cs"
. "$PSScriptRoot\Gate.ps1"
. "$PSScriptRoot\WindowsObserver.ps1"
. "$PSScriptRoot\Reservation.ps1"

if ($PSCmdlet.ParameterSetName -ne 'Recovery')
{
    Assert-HostProcessorCount ([ReferenceChain.WindowsHostObserver]::HostProcessorCount())
}

$root = Join-Path ([Environment]::GetFolderPath('CommonApplicationData')) 'Datadog.ReferenceChain'
$Gate = @{ Root = $root; Queue = (Join-Path $root 'queue'); Mutex = 'Global\Datadog.ReferenceChain.Queue' }
Initialize-LaptopGate
if ($PSCmdlet.ParameterSetName -eq 'Recovery')
{
    Resolve-AbandonedLease $ReleaseAbandoned -TreeExitVerified:$TreeExitVerified
    return
}

try
{
    # Inherited by both shared commands and exclusive drivers.
    $env:DD_REFERENCECHAIN_GATE_ACTIVE = '1'
    if ($PSCmdlet.ParameterSetName -eq 'Shared')
    {
        exit (Invoke-LocalWork $Executable $Arguments)
    }

    $plan = Get-Content -LiteralPath $PlanPath -Raw | ConvertFrom-Json -AsHashtable -DateKind String
    Invoke-Reservation $plan
}
finally { $env:DD_REFERENCECHAIN_GATE_ACTIVE = $null }
