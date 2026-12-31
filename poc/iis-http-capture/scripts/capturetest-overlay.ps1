<#
.SYNOPSIS  Test-site overlay for the IIS capture POC: echo handler plus the design's Request Filtering values.
.DESCRIPTION Backs up web.config once (web.config.pre-overlay), then sets maxQueryString 100,
  maxAllowedContentLength 1048576, headerLimits X-Limited 100, DELETE and .bak denied, httpRuntime
  maxRequestLength 4096 (when present). For ASP.NET Framework sites it compiles EchoHandler.cs into bin\CaptureEcho.dll
  and adds an empty-class echo.ashx. -Uninstall restores the backup and removes the echo files.
  Default site is CaptureTest; the lab sites tester-fw / tester-fwi / tester-core work the same (Core has no echo.ashx: its app echoes itself).
#>
param([string]$SiteName = 'CaptureTest', [switch]$Uninstall)
$ErrorActionPreference = 'Stop'
$appcmd = "$env:windir\System32\inetsrv\appcmd.exe"
$repo = Split-Path $PSScriptRoot -Parent
$root = (& $appcmd list vdir "$SiteName/" /text:physicalPath) -replace '%SystemDrive%', $env:SystemDrive
$root = [Environment]::ExpandEnvironmentVariables($root)
$cfg = Join-Path $root 'web.config'; $bak = "$cfg.pre-overlay"
if ($Uninstall) {
  if (Test-Path $bak) { Copy-Item $bak $cfg -Force; Remove-Item $bak -Force }
  Remove-Item (Join-Path $root 'echo.ashx'), (Join-Path $root 'bin\CaptureEcho.dll') -Force -ErrorAction SilentlyContinue
  Write-Output "overlay removed from $SiteName"; return
}
if (-not (Test-Path $bak)) { Copy-Item $cfg $bak }
[xml]$x = Get-Content $cfg -Raw
function Node($parent, $name) { $n = $parent.SelectSingleNode($name); if (-not $n) { $n = $x.CreateElement($name); [void]$parent.AppendChild($n) }; $n }
$conf = $x.configuration
$sw = $conf.SelectSingleNode('location/system.webServer'); if (-not $sw) { $sw = Node $conf 'system.webServer' }; $sec = Node $sw 'security'; $rf = Node $sec 'requestFiltering'
$lim = Node $rf 'requestLimits'; $lim.SetAttribute('maxQueryString', '100'); $lim.SetAttribute('maxAllowedContentLength', '1048576')
$hl = Node $lim 'headerLimits'
foreach ($e in @($hl.SelectNodes("add[@header='X-Limited']"))) { [void]$hl.RemoveChild($e) }
$a = $x.CreateElement('add'); $a.SetAttribute('header', 'X-Limited'); $a.SetAttribute('sizeLimit', '100'); [void]$hl.AppendChild($a)
$verbs = Node $rf 'verbs'; if (-not $verbs.HasAttribute('allowUnlisted')) { $verbs.SetAttribute('allowUnlisted', 'true') }
if (-not $verbs.SelectSingleNode("add[@verb='DELETE']")) { $v = $x.CreateElement('add'); $v.SetAttribute('verb', 'DELETE'); $v.SetAttribute('allowed', 'false'); [void]$verbs.AppendChild($v) }
$fe = Node $rf 'fileExtensions'
if (-not $fe.SelectSingleNode("add[@fileExtension='.bak']")) { $f = $x.CreateElement('add'); $f.SetAttribute('fileExtension', '.bak'); $f.SetAttribute('allowed', 'false'); [void]$fe.AppendChild($f) }
$hr = $conf.SelectSingleNode('system.web/httpRuntime'); if ($hr) { $hr.SetAttribute('maxRequestLength', '4096') }
$x.Save($cfg)
if (Test-Path (Join-Path $root 'bin')) {
  & "$env:windir\Microsoft.NET\Framework64\v4.0.30319\csc.exe" /nologo /t:library /r:System.Web.dll "/out:$root\bin\CaptureEcho.dll" (Join-Path $repo 'echo\EchoHandler.cs')
  if ($LASTEXITCODE -ne 0) { throw 'csc failed' }
  Set-Content (Join-Path $root 'echo.ashx') '<%@ WebHandler Class="CaptureEcho.EchoHandler" %>' -Encoding ascii
}
Write-Output "overlay applied to $SiteName ($root)"

