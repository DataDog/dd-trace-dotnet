<#
.SYNOPSIS  HTTPS check: sends a POST over TLS to a site with the capture module and removes everything it created.
.DESCRIPTION
  Creates a self-signed certificate for localhost in LocalMachine\My, adds an HTTPS binding to the site,
  binds the certificate with `netsh http add sslcert`, sends a synthetic POST to the echo handler with
  header X-Test-Case, prints the status and both SHA-256 values, then (always, even on failure) removes the
  sslcert binding, the site binding and the certificate. The record for the request must show http.tls: true
  (find it with check-lines.ps1 or search-logs.ps1 on X-Test-Case).
.PARAMETER Site     IIS site with the module (default tester-fwi).
.PARAMETER Port     HTTPS port to add (default 19112; use 8169 for CaptureTest).
.PARAMETER Path     Echo handler path (default /echo.ashx).
.PARAMETER Case     Value of the X-Test-Case header.
Run elevated.
#>
[CmdletBinding()]
param([string]$Site = 'tester-fwi', [int]$Port = 19112, [string]$Path = '/echo.ashx', [string]$Case = 'poc-ac13-https')
$ErrorActionPreference = 'Stop'
$appcmd = Join-Path $env:windir 'System32\inetsrv\appcmd.exe'
$binding = "*:${Port}:"
$appId = '{' + [guid]::NewGuid().ToString() + '}'
$cert = $null; $sslBound = $false; $siteBound = $false
$bodyFile = Join-Path $env:TEMP "https-check-$Port.txt"

try {
    Write-Host "== setup"
    $cert = New-SelfSignedCertificate -DnsName localhost -CertStoreLocation Cert:\LocalMachine\My
    Write-Host "certificate $($cert.Thumbprint)"
    & $appcmd set site /site.name:$Site "/+bindings.[protocol='https',bindingInformation='$binding']"
    if ($LASTEXITCODE -ne 0) { throw 'adding the HTTPS binding failed' }
    $siteBound = $true
    netsh http add sslcert ipport=0.0.0.0:$Port certhash=$($cert.Thumbprint) appid=$appId | Out-Host
    if ($LASTEXITCODE -ne 0) { throw 'netsh http add sslcert failed' }
    $sslBound = $true

    Write-Host "== request"
    $text = -join (1..10240 | ForEach-Object { [char](32 + ($_ % 95)) })    # 10 KiB of printable ASCII
    [IO.File]::WriteAllText($bodyFile, $text, [Text.Encoding]::ASCII)
    $sent = (Get-FileHash $bodyFile -Algorithm SHA256).Hash.ToLower()
    $out = & curl.exe -k -s --http1.1 -i -X POST --data-binary "@$bodyFile" -H "X-Test-Case: $Case" "https://localhost:$Port$Path"
    $status = ($out | Select-Object -First 1)
    $echo = ($out | Select-String 'X-Body-Sha256: (\w+)').Matches.Groups[1].Value
    Write-Host "status line: $status"
    Write-Host "sha256 sent:     $sent"
    Write-Host "sha256 returned: $echo  (match: $($echo -eq $sent))"
}
finally {
    Write-Host "== cleanup"
    if ($sslBound) { netsh http delete sslcert ipport=0.0.0.0:$Port | Out-Host }
    if ($siteBound) { & $appcmd set site /site.name:$Site "/-bindings.[protocol='https',bindingInformation='$binding']" | Out-Host }
    if ($cert) { Remove-Item "Cert:\LocalMachine\My\$($cert.Thumbprint)" -ErrorAction SilentlyContinue }
    Remove-Item $bodyFile -ErrorAction SilentlyContinue
    $left = @(Get-ChildItem Cert:\LocalMachine\My | Where-Object { $cert -and $_.Thumbprint -eq $cert.Thumbprint }).Count
    Write-Host "certificates left: $left"
}
