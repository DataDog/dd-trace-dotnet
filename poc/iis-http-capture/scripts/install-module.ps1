<#
.SYNOPSIS  Installs or removes the DatadogHttpCapture IIS module and its Agent log wiring.
.DESCRIPTION
  Install: copies the DLL to C:\ProgramData\Datadog\HttpCapture\bin\<build>-<time>\, registers it as a
  global module, enables it first in the module list of each site, writes pipeline-modes.txt, gives
  IIS_IUSRS write and ddagentuser/Administrators read access to the capture folder, registers the
  Application event source, installs the Agent log configuration (restarts the Agent) and an
  initial rule (off) when none exists. Recycles the sites' pools.
  Uninstall reverses each step.
.PARAMETER Dll         Path of the built DatadogHttpCapture.dll.
.PARAMETER Sites       IIS site names.
.PARAMETER SkipAgent   Do not touch the Agent configuration or restart the Agent.
.PARAMETER Uninstall   Reverse every step.
Run elevated.
#>
[CmdletBinding()]
param([Parameter(Mandatory)][string]$Dll, [Parameter(Mandatory)][string[]]$Sites, [switch]$SkipAgent, [switch]$Uninstall)
$ErrorActionPreference = 'Stop'
$appcmd = Join-Path $env:windir 'System32\inetsrv\appcmd.exe'
$name = 'DatadogHttpCapture'
$base = 'C:\ProgramData\Datadog\HttpCapture'
$out = Join-Path $base 'out'
$agentConfDir = 'C:\ProgramData\Datadog\conf.d\iis_http_capture.d'
$agentUser = "$env:COMPUTERNAME\ddagentuser"
$repo = Split-Path -Parent $PSScriptRoot

function Get-PoolOf($site) { (& $appcmd list app "/app.name:$site/" /text:applicationPool | Select-Object -First 1).Trim() }
# The Agent has dependent services (trace, process, ...): its own command restarts them with it.
function Restart-Agent { & "$env:ProgramFiles\Datadog\Datadog Agent\bin\agent.exe" restart-service; if ($LASTEXITCODE -ne 0) { throw 'agent restart-service failed' } }

if ($Uninstall) {
    foreach ($s in $Sites) {
        & $appcmd set config $s /section:system.webServer/modules "/-[name='$name']" /commit:apphost 2>&1 | Where-Object { $_ -notmatch 'Cannot find' } | Out-Host
    }
    & $appcmd uninstall module $name 2>&1 | Where-Object { $_ -notmatch 'Cannot find' } | Out-Host
    foreach ($s in $Sites) { & $appcmd recycle apppool (Get-PoolOf $s) | Out-Null }
    Remove-Item (Join-Path $base 'pipeline-modes.txt') -ErrorAction SilentlyContinue
    if (-not $SkipAgent -and (Test-Path $agentConfDir)) {
        Remove-Item $agentConfDir -Recurse -Force
        Restart-Agent
    }
    if (Test-Path $base) {
        Write-Host '== icacls before uninstall (base)'; icacls $base | Out-Host
        foreach ($who in 'IIS_IUSRS', 'Administrators', $agentUser) { icacls $base /remove:g $who 2>&1 | Out-Null }
        if (Test-Path $out) { icacls $out /remove:g 'IIS_IUSRS' 2>&1 | Out-Null }
        Write-Host '== icacls after uninstall (base)'; icacls $base | Out-Host
    }
    if ([System.Diagnostics.EventLog]::SourceExists($name)) { Remove-EventLog -Source $name }
    & $appcmd list modules | Select-String $name
    return
}

# Installing twice is allowed: remove a previous registration of the same sites first.
if (& $appcmd list config -section:system.webServer/globalModules | Select-String -SimpleMatch 'name="DatadogHttpCapture"') { & $PSCommandPath -Dll $Dll -Sites $Sites -Uninstall -SkipAgent | Out-Null }
$dllFull = (Resolve-Path $Dll).Path
$leaf = Split-Path -Leaf (Split-Path -Parent $dllFull)       # <short commit>[-probe]
$stamp = (Get-Item $dllFull).LastWriteTimeUtc.ToString('yyyyMMddHHmmss')   # a rebuilt DLL never overwrites a loaded one
$dstDir = Join-Path $base "bin\$leaf-$stamp"
New-Item -ItemType Directory -Force $dstDir, $out | Out-Null
# Permissions (design 4.2): worker identities read and execute the module folder and the rule files, and can only
# create files in out\ and append to their own (no read, no delete, no write on bin\ or the rule). Administrators and SYSTEM keep
# full control by inheritance; the Agent reads out\ with the read access it already has on C:\ProgramData\Datadog.
Write-Host '== icacls before'; icacls $base | Out-Host
icacls $base /remove:g 'IIS_IUSRS' | Out-Null          # drop any earlier, wider grant
icacls $base /grant 'IIS_IUSRS:(OI)(CI)(RX)' | Out-Null
icacls $out /inheritance:d | Out-Null                  # keep the inherited entries, but stop IIS_IUSRS read from flowing down to out\
icacls $out /remove:g 'IIS_IUSRS' | Out-Null
icacls $out /grant 'IIS_IUSRS:(CI)(S,WD,AD)' | Out-Null
icacls $base /grant 'Administrators:(OI)(CI)RX' | Out-Null
icacls $base /grant "${agentUser}:(OI)(CI)RX" | Out-Null
Write-Host '== icacls after (base)'; icacls $base | Out-Host
Write-Host '== icacls after (out)'; icacls $out | Out-Host
$image = Join-Path $dstDir 'DatadogHttpCapture.dll'
if (-not (Test-Path $image)) { Copy-Item $dllFull $dstDir -Force }   # same build and time: the folder is in place (and may still be loaded)

if (-not [System.Diagnostics.EventLog]::SourceExists($name)) { New-EventLog -LogName Application -Source $name }
if (-not (Test-Path (Join-Path $base 'rule.json'))) { Copy-Item (Join-Path $repo 'rules\off.json') (Join-Path $base 'rule.json') }

# bitness64: the DLL is 64-bit only; 32-bit worker processes (enable32BitAppOnWin64 pools) must skip the module.
& $appcmd install module "/name:$name" "/image:$image" /preCondition:bitness64 /add:false
if ($LASTEXITCODE -ne 0) { throw 'appcmd install module failed' }
# Pipeline mode per pool for capture.pipeline: the worker cannot read applicationHost.config.
$map = foreach ($s in $Sites) { $p = Get-PoolOf $s; "$p=$((& $appcmd list apppool $p /text:managedPipelineMode).Trim().ToLower())" }
Set-Content -Path (Join-Path $base 'pipeline-modes.txt') -Value $map -Encoding ascii
foreach ($s in $Sites) {
    & $appcmd set config $s /section:system.webServer/modules "/+[@start,name='$name',preCondition='bitness64']" /commit:apphost
    if ($LASTEXITCODE -ne 0) { throw "enabling the module on $s failed" }
    & $appcmd list modules "/app.name:$s/"
}
# Running workers keep the old module list until they restart.
foreach ($s in $Sites) { & $appcmd recycle apppool (Get-PoolOf $s) | Out-Null }

if (-not $SkipAgent) {
    New-Item -ItemType Directory -Force $agentConfDir | Out-Null
    Copy-Item (Join-Path $repo 'agent\iis_http_capture.d\conf.yaml') (Join-Path $agentConfDir 'conf.yaml') -Force
    Restart-Agent
}
