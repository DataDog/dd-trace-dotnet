param (
    [Parameter(Mandatory=$true)][string]$Version,
    [Parameter(Mandatory=$true)][string]$Sha256,
    [Parameter(Mandatory=$true)][string]$Url
)

$ErrorActionPreference = 'Stop'
[Net.ServicePointManager]::SecurityProtocol = [Net.SecurityProtocolType]::Tls12

$out = "$PSScriptRoot\iisexpress.msi"
$executable = "${env:ProgramFiles}\IIS Express\iisexpress.exe"

Write-Host -ForegroundColor Green "Downloading IIS Express $Version from $Url"
(New-Object System.Net.WebClient).DownloadFile($Url, $out)

$actualSha256 = (Get-FileHash -Algorithm SHA256 $out).Hash
if ($actualSha256 -ne $Sha256) {
    throw "Wrong checksum for ${out}: got '$actualSha256', expected '$Sha256'."
}

Write-Host -ForegroundColor Green "Installing IIS Express $Version"
$installer = Start-Process msiexec.exe -ArgumentList @('/i', $out, '/quiet', '/norestart') -Wait -PassThru
if ($installer.ExitCode -notin @(0, 3010)) {
    throw "IIS Express installer exited with code $($installer.ExitCode)."
}

if (-not (Test-Path -LiteralPath $executable -PathType Leaf)) {
    throw "IIS Express executable was not installed at '$executable'."
}

Remove-Item -LiteralPath $out

# IIS Express needs ANCM separately from the shared ASP.NET Core runtimes.
# Pinned ANCM V1/V2 IIS Express payloads from the VS 18.13.1 catalog.
# Each x64 MSI also installs the x86 module used by the x86 test matrix.
$modules = @(
    @{
        Url = 'https://download.visualstudio.microsoft.com/download/pr/c82d23f7-07d7-4f49-93ea-378c03e726ac/f72348265e7d56a91dae0daabc2010bb/ancm_iis_express_x64_en.msi'
        Sha256 = '2224199B2B044EA758C8DB4DF95704AAEDCA3BB315DF840309B3D6BA9C7170F6'
        Dll = 'aspnetcore.dll'
    },
    @{
        Url = 'https://download.visualstudio.microsoft.com/download/pr/e484aced-5031-4ff4-be0b-e11dcb76bf0f/b4e8e7459f885e1982406b83f7162b6afae05abb3237cb085203e0cc8c0c60c5/ancm_iis_express_x64_en_v2_11.0.1.msi'
        Sha256 = 'B4E8E7459F885E1982406B83F7162B6AFAE05ABB3237CB085203E0CC8C0C60C5'
        Dll = 'Asp.Net Core Module\V2\aspnetcorev2.dll'
    }
)

foreach ($module in $modules) {
    $moduleMsi = Join-Path $PSScriptRoot 'ancm.msi'
    Write-Host -ForegroundColor Green "Installing IIS Express module '$($module.Dll)' from $($module.Url)"
    Invoke-WebRequest -UseBasicParsing -TimeoutSec 120 -Uri $module.Url -OutFile $moduleMsi
    $actualSha256 = (Get-FileHash -Algorithm SHA256 $moduleMsi).Hash
    if ($actualSha256 -ne $module.Sha256) {
        throw "Wrong checksum for ${moduleMsi}: got '$actualSha256', expected '$($module.Sha256)'."
    }

    $installer = Start-Process msiexec.exe -ArgumentList @('/i', $moduleMsi, '/quiet', '/norestart') -Wait -PassThru
    if ($installer.ExitCode -notin @(0, 3010)) {
        throw "ANCM installer exited with code $($installer.ExitCode)."
    }

    foreach ($programFiles in @($env:ProgramFiles, ${env:ProgramFiles(x86)})) {
        $dll = Join-Path $programFiles (Join-Path 'IIS Express' $module.Dll)
        if (-not (Test-Path -LiteralPath $dll -PathType Leaf)) {
            throw "ANCM module was not installed at '$dll'."
        }
    }

    Remove-Item -LiteralPath $moduleMsi
}

Write-Host -ForegroundColor Green "Done installing IIS Express $Version"
