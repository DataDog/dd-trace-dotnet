#requires -Version 7.5
[CmdletBinding(PositionalBinding = $false)]
param(
    [Parameter(Mandatory, ParameterSetName = 'Shared')]
    [string] $Executable,

    [Parameter(ParameterSetName = 'Shared')]
    [string[]] $Arguments = @(),

    [Parameter(Mandatory, ParameterSetName = 'Acceptance')]
    [string] $PlanPath
)

Set-StrictMode -Version Latest
$ErrorActionPreference = 'Stop'
if (!$IsWindows -or ![Environment]::Is64BitProcess -or [Environment]::ProcessorCount -gt 64)
{
    throw 'Requires 64-bit Windows PowerShell Core and at most 64 logical processors.'
}
Add-Type -Path "$PSScriptRoot\WindowsJob.cs"
. "$PSScriptRoot\Gate.ps1"
. "$PSScriptRoot\WindowsObserver.ps1"
. "$PSScriptRoot\Reservation.ps1"

$root = Join-Path ([Environment]::GetFolderPath('CommonApplicationData')) 'Datadog.ReferenceChain'
$Gate = @{ Root = $root; Queue = (Join-Path $root 'queue'); Mutex = 'Global\Datadog.ReferenceChain.Queue' }
$null = [IO.Directory]::CreateDirectory($Gate.Queue)
if ($PSCmdlet.ParameterSetName -eq 'Shared')
{
    $app = Get-Command $Executable -CommandType Application -ErrorAction Stop
    if ($app.Count -ne 1 -or $app.Extension -ne '.exe') { throw 'Specify one executable.' }
    exit (Invoke-LocalWork $app.Source $Arguments)
}

$plan = Get-Content -LiteralPath $PlanPath -Raw | ConvertFrom-Json -AsHashtable -DateKind String
Invoke-Reservation $plan
