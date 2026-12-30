<#
.SYNOPSIS  Builds DatadogHttpCapture.dll (Release, x64) into out\bin\<short commit>\, then builds and runs the unit tests.
.PARAMETER Probe       Define CAPTURE_PROBE (pipeline-order probe build); output folder gets a "-probe" suffix.
.PARAMETER SkipTests   Do not build or run module-tests.
#>
[CmdletBinding()]
param([switch]$Probe, [switch]$SkipTests)
$ErrorActionPreference = 'Stop'
$root = Split-Path -Parent $PSScriptRoot
$vswhere = Join-Path ${env:ProgramFiles(x86)} 'Microsoft Visual Studio\Installer\vswhere.exe'
$msbuild = & $vswhere -prerelease -products * -latest -requires Microsoft.Component.MSBuild -find 'MSBuild\**\Bin\MSBuild.exe' | Select-Object -First 1
if (-not $msbuild) { throw 'MSBuild not found (vswhere).' }
$commit = (git -C $root rev-parse --short HEAD).Trim()

if (-not $SkipTests) {
    # googletest: same NuGet package as tracer/test/Datadog.Tracer.Native.Tests (packages.config)
    $id = 'Microsoft.googletest.v140.windesktop.msvcstl.static.rt-static'; $ver = '1.8.1.8'
    $global = Join-Path $env:USERPROFILE ".nuget\packages\$($id.ToLower())\$ver\build\native\$id.targets"
    $local = Join-Path $root "out\packages\$id.$ver\build\native\$id.targets"
    if (-not (Test-Path $global) -and -not (Test-Path $local)) {
        $tools = Join-Path $root 'out\tools'
        New-Item -ItemType Directory -Force $tools | Out-Null
        $nuget = Join-Path $tools 'nuget.exe'
        if (-not (Test-Path $nuget)) { Invoke-WebRequest 'https://dist.nuget.org/win-x86-commandline/latest/nuget.exe' -OutFile $nuget }
        & $nuget install $id -Version $ver -OutputDirectory (Join-Path $root 'out\packages') -NonInteractive
        if ($LASTEXITCODE -ne 0) { throw 'googletest restore failed' }
    }
    & $msbuild (Join-Path $root 'module-tests\DatadogHttpCapture.Tests.vcxproj') /p:Configuration=Release /p:Platform=x64 /nologo /v:minimal /t:Rebuild
    if ($LASTEXITCODE -ne 0) { throw "Test build failed ($LASTEXITCODE)" }
    $exe = Join-Path $root 'out\tests\bin\DatadogHttpCapture.Tests.exe'
    & $exe
    if ($LASTEXITCODE -ne 0) { throw "Unit tests failed ($LASTEXITCODE)" }
}

$props = @('/p:Configuration=Release', '/p:Platform=x64', "/p:CaptureProbe=$($Probe.IsPresent.ToString().ToLower())")
& $msbuild (Join-Path $root 'module\DatadogHttpCapture.vcxproj') @props /nologo /v:minimal /t:Rebuild
if ($LASTEXITCODE -ne 0) { throw "MSBuild failed ($LASTEXITCODE)" }
$suffix = if ($Probe) { "$commit-probe" } else { $commit }
$dest = Join-Path $root "out\bin\$suffix"
New-Item -ItemType Directory -Force $dest | Out-Null
Copy-Item (Join-Path $root 'out\obj\bin\DatadogHttpCapture.dll') $dest -Force
Write-Host "DLL: $dest\DatadogHttpCapture.dll"
