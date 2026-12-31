<#
.SYNOPSIS  Sends the POC's acceptance requests with curl and records status, sha and local port.
.PARAMETER Set   core (accept/reject/masking), ops (rule switches, expiry, recycle, fail-open), stretch (HTTP.sys 400).
.PARAMETER Site  IIS site name (used by ops for the app pool and recycle).
Each request carries X-Test-Case: poc-<id>. Results go to out\results-<Set>-<Site>.csv. Synthetic bodies are written to out\bodies\ (not committed).
#>
param([ValidateSet('core','ops','stretch')][string]$Set = 'core', [string]$BaseUrl = 'http://localhost:19102', [string]$Site = 'tester-fwi', [string]$Path = '/echo.ashx')
$ErrorActionPreference = 'Stop'
$repo = Split-Path $PSScriptRoot -Parent
$out = Join-Path $repo 'out'; $bodies = Join-Path $out 'bodies'; New-Item -ItemType Directory -Force $bodies | Out-Null
$hc = 'C:\ProgramData\Datadog\HttpCapture'; $ruleFile = Join-Path $hc 'rule.json'
$res = New-Object System.Collections.Generic.List[object]
function Sha($f) { (Get-FileHash $f -Algorithm SHA256).Hash.ToLower() }
function Send($id, [string[]]$curlArgs, [string]$bodyFile, [string]$urlPath = $Path) {
  $hdr = Join-Path $bodies "hdr-$id.txt"
  $a = @('--http1.1', '-s', '-m', '30', '-o', 'NUL', '-D', $hdr, '-w', '%{http_code} %{local_port}', '-H', "X-Test-Case: poc-$id") + $curlArgs
  if ($bodyFile) { $a += @('--data-binary', "@$bodyFile") }
  $o = (& curl.exe @a ($BaseUrl + $urlPath)) -split ' '
  $ret = ''; if (Test-Path $hdr) { $m = Select-String -Path $hdr -Pattern '^X-Body-Sha256:\s*(\S+)' | select -first 1; if ($m) { $ret = $m.Matches[0].Groups[1].Value } }
  $sent = ''; if ($bodyFile) { $sent = Sha $bodyFile }
  $r = [pscustomobject]@{ utc = (Get-Date).ToUniversalTime().ToString('HH:mm:ss.fff'); id = "poc-$id"; status = $o[0]; local_port = $o[1]; sent_sha = $sent; returned_sha = $ret; match = if ($sent) { $sent -eq $ret } else { $null } }
  $res.Add($r); $r
}
function Body($name, [int]$n, [string]$kind) {
  $f = Join-Path $bodies $name
  if ($kind -eq 'text') { $t = ('The quick brown fox jumps over the lazy dog. 0123456789' * 400); [IO.File]::WriteAllText($f, $t.Substring(0, $n)) }
  elseif ($kind -eq 'random') { $by = New-Object byte[] $n; (New-Object Random 42).NextBytes($by); for ($i = 0; $i -lt $n; $i += 7) { $by[$i] = 0xFF }; [IO.File]::WriteAllBytes($f, $by) }
  else { [IO.File]::WriteAllBytes($f, [Text.Encoding]::ASCII.GetBytes('A' * $n)) }
  $f
}
function Wait-Rule { Start-Sleep -Seconds 7 }
switch ($Set) {
  'core' {
    Send 'ac2-get' @()
    Send 'ac3-text10k' @() (Body 'text10k.txt' 10240 'text')
    Send 'ac4-xlarge9000' @('-H', ('X-Large: ' + ('x' * 9000)))
    Send 'ac5-body200k' @() (Body 'body200k.bin' 204800 'fill')
    Send 'ac6-binary1k' @() (Body 'bin1k.bin' 1024 'random')
    Send 'ac7-header-limit' @('-H', ('X-Limited: ' + ('h' * 1024)))
    Send 'ac7-query' @() $null ($Path + '?q=' + ('q' * 150))
    Send 'ac7-body2mib' @() (Body 'body2m.bin' 2097152 'fill')
    Send 'ac7-verb-delete' @('-X', 'DELETE')
    Send 'ac7-ext-bak' @() $null '/file.bak'
    Send 'ac9-masking' @('-H', 'Authorization: Bearer synthetic-secret-token', '-H', 'Cookie: sid=synthetic-session; theme=dark', '-H', 'X-Plain: visible-value')
  }
  'ops' {
    $orig = if (Test-Path $ruleFile) { Get-Content $ruleFile -Raw } else { $null }
    try {
      Copy-Item (Join-Path $repo 'rules\off.json') $ruleFile -Force; Wait-Rule
      1..20 | % { [void](Send "ac10-off-$_" @()) }
      Copy-Item (Join-Path $repo 'rules\on.json') $ruleFile -Force; Wait-Rule
      Send 'ac10-on-again' @()
      $exp = (Get-Content (Join-Path $repo 'rules\expiring.template.json') -Raw).Replace('<UTC time, e.g. 2026-12-31T23:59:59Z>', (Get-Date).ToUniversalTime().AddSeconds(12).ToString('yyyy-MM-ddTHH:mm:ssZ'))
      Set-Content $ruleFile $exp -Encoding ascii; Wait-Rule
      Send 'ac10-expiry-before' @(); Start-Sleep 10; Send 'ac10-expiry-after' @()
      Copy-Item (Join-Path $repo 'rules\on.json') $ruleFile -Force; Wait-Rule
      & "$env:windir\System32\inetsrv\appcmd.exe" recycle apppool $Site | Out-Null; Start-Sleep 3
      Send 'ac12-after-recycle' @()
      Set-Content $ruleFile '{ this is not json' -Encoding ascii; Wait-Rule
      Send 'ac15-invalid-rule' @()
      Copy-Item (Join-Path $repo 'rules\on.json') $ruleFile -Force; Wait-Rule
      $o = Join-Path $hc 'out'
      icacls $o /deny 'IIS_IUSRS:(OI)(CI)W' | Out-Null
      try { & "$env:windir\System32\inetsrv\appcmd.exe" recycle apppool $Site | Out-Null; Start-Sleep 3; Send 'ac15-readonly-out' @() } finally { icacls $o /remove:d 'IIS_IUSRS' | Out-Null }
      Send 'ac15-after-restore' @()
      $svc = Get-Service datadogagent
      Stop-Service datadogagent -Force
      try { Send 'ac15-agent-stopped' @() } finally { Start-Service datadogagent }
    } finally { if ($orig) { Set-Content $ruleFile $orig -Encoding ascii } }
  }
  'stretch' {
    Send 'ac8-header17000' @('-H', ('X-Big: ' + ('b' * 17000)))
  }
}
$csv = Join-Path $out "results-$Set-$Site.csv"; $res | Export-Csv $csv -NoTypeInformation
$res | ft utc, id, status, local_port, match -AutoSize | Out-String -Width 200


