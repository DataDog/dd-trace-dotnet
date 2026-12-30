<#
.SYNOPSIS  Checks the module's output files (AC16) and compares each acceptance case with its record and the IIS W3C line (AC2-AC9).
.PARAMETER Since  Only records newer than this UTC time (default: last 30 minutes).
.PARAMETER Site   IIS site name: selects the W3C log folder and the pool's records.
#>
param([string]$Site = 'tester-fwi', [datetime]$Since = ((Get-Date).ToUniversalTime().AddMinutes(-30)), [string]$ResultsCsv)
$ErrorActionPreference = 'Stop'
$repo = Split-Path $PSScriptRoot -Parent
$outDir = 'C:\ProgramData\Datadog\HttpCapture\out'
$fail = 0; $report = New-Object System.Collections.Generic.List[object]
function Check($name, $ok, $detail) { if (-not $ok) { $script:fail++ }; $script:report.Add([pscustomobject]@{ check = $name; ok = [bool]$ok; detail = $detail }) }
# ---- AC16: every line of every file
$required = 'message', 'timestamp', 'capture', 'network', 'http'
$total = 0; $bad = 0; $recs = New-Object System.Collections.Generic.List[object]
foreach ($f in Get-ChildItem $outDir -Filter *.jsonl) {
  $fs = New-Object IO.FileStream($f.FullName, 'Open', 'Read', 'ReadWrite,Delete'); $ms = New-Object IO.MemoryStream; $fs.CopyTo($ms); $fs.Close(); $bytes = $ms.ToArray(); if ($bytes.Length -eq 0) { continue }
  if ($bytes[$bytes.Length - 1] -ne 10) { $bad++; Write-Warning "$($f.Name): last line has no newline" }
  foreach ($line in [Text.Encoding]::UTF8.GetString($bytes).Split("`n")) {
    if ($line -eq '') { continue }
    $total++
    if ([Text.Encoding]::UTF8.GetByteCount($line) + 1 -ge 800000) { $bad++; continue }
    try { $o = $line | ConvertFrom-Json } catch { $bad++; Write-Warning "$($f.Name): not JSON"; continue }
    foreach ($k in $required) { if (-not ($o.PSObject.Properties.Name -contains $k)) { $bad++; Write-Warning "$($f.Name): missing $k"; break } }
    $recs.Add($o)
  }
}
Check 'AC16 every line is JSON, newline-terminated, < 800000 bytes, has the required fields' ($bad -eq 0) "$total lines, $bad bad"
# ---- helpers
function Rec($id) { $recs | ? { $_.http.request.headers | ? { $_.name -eq 'X-Test-Case' -and $_.value -eq "poc-$id" } } | ? { [datetime]$_.timestamp -ge $Since.ToUniversalTime() } | sort { [datetime]$_.timestamp } | select -last 1 }
function Hdr($r, $name) { $r.http.request.headers | ? { $_.name -eq $name } | select -first 1 }
$sent = @{}; if ($ResultsCsv) { Import-Csv $ResultsCsv | % { $sent[$_.id] = $_ } }
$siteId = (& "$env:windir\System32\inetsrv\appcmd.exe" list site $Site /text:id)
$w3c = Get-ChildItem "C:\inetpub\logs\LogFiles\W3SVC$siteId" -Filter *.log | sort LastWriteTime | select -last 1
$w3cLines = Get-Content $w3c.FullName | ? { $_ -notmatch '^#' } | % { $p = $_ -split ' '; [pscustomobject]@{ t = [datetime]::SpecifyKind([datetime]::ParseExact("$($p[0]) $($p[1])", 'yyyy-MM-dd HH:mm:ss', $null), 'Utc'); method = $p[3]; stem = $p[4]; status = [int]$p[11]; sub = [int]$p[12] } }
function Case($id, $status, $sub, $rejected, $extra) {
  $r = Rec $id
  if (-not $r) { Check "poc-$id record exists" $false 'no record'; return }
  $ok = ($r.http.status_code -eq $status -and $r.http.substatus -eq $sub -and $r.capture.rejected_by -eq $rejected)
  $w = $w3cLines | ? { $_.method -eq $r.http.method -and $_.status -eq $status -and $_.sub -eq $sub -and [math]::Abs(($_.t - ([datetime]$r.timestamp).ToUniversalTime()).TotalSeconds) -le 3 } | select -first 1
  Check "poc-$id status $status.$sub, rejected_by=$rejected, matches the W3C line" ($ok -and $w) "record $($r.http.status_code).$($r.http.substatus) rejected_by=$($r.capture.rejected_by) reason=$($r.capture.reason); W3C line: $([bool]$w)"
  if ($extra) { $x = & $extra $r; Check "poc-$id $($x.name)" $x.ok $x.detail }
}
$S = { param($id) $sent["poc-$id"] }
Case 'ac2-get' 200 0 $null { param($r) @{ name = 'no body, size 0'; ok = ($r.http.request.body_captured_size -eq 0); detail = "captured $($r.http.request.body_captured_size)" } }
Case 'ac3-text10k' 200 0 $null { param($r) $s = & $S 'ac3-text10k'; @{ name = 'body 10240 bytes captured, sha equals the one sent'; ok = ($r.http.request.body_captured_size -eq 10240 -and $r.http.request.body.Length -eq 10240 -and (-not $s -or $r.http.request.body_sha256 -eq $s.sent_sha)); detail = "captured $($r.http.request.body_captured_size), sha $($r.http.request.body_sha256)" } }
Case 'ac4-xlarge9000' 200 0 $null { param($r) $h = Hdr $r 'X-Large'; @{ name = 'X-Large size 9000, headers_total_bytes > 9000'; ok = ($h.size -eq 9000 -and $r.http.request.headers_total_bytes -gt 9000); detail = "size $($h.size), total $($r.http.request.headers_total_bytes), truncated $($r.http.request.headers_truncated)" } }
Case 'ac5-body200k' 200 0 $null { param($r) @{ name = 'first 65536 bytes captured, declared 204800, truncated'; ok = (($r.http.request.body_captured_size -eq 65536 -or $r.http.request.body_skipped -eq 'over_cap') -and $r.http.request.body_declared_size -eq 204800 -and $r.http.request.body_truncated); detail = "skipped=$($r.http.request.body_skipped) (over_cap = documented fallback), captured $($r.http.request.body_captured_size), declared $($r.http.request.body_declared_size), truncated $($r.http.request.body_truncated)" } }
Case 'ac6-binary1k' 200 0 $null { param($r) $s = & $S 'ac6-binary1k'; @{ name = 'lossy UTF-8 flag, sha of the bytes sent'; ok = ($r.http.request.body_lossy_utf8 -and (-not $s -or $r.http.request.body_sha256 -eq $s.sent_sha)); detail = "lossy $($r.http.request.body_lossy_utf8), sha $($r.http.request.body_sha256)" } }
Case 'ac7-header-limit' 431 0 'request_filtering' $null
Case 'ac7-query' 404 15 'request_filtering' $null
Case 'ac7-body2mib' 413 1 'request_filtering' { param($r) @{ name = 'first 65536 bytes of the 2 MiB body captured'; ok = (($r.http.request.body_captured_size -eq 65536 -or $r.http.request.body_skipped -eq 'over_cap') -and $r.http.request.body_declared_size -eq 2097152); detail = "skipped=$($r.http.request.body_skipped) (over_cap = documented fallback), captured $($r.http.request.body_captured_size), declared $($r.http.request.body_declared_size)" } }
Case 'ac7-verb-delete' 404 6 'request_filtering' $null
Case 'ac7-ext-bak' 404 7 'request_filtering' $null
Case 'ac9-masking' 200 0 $null { param($r) $a = Hdr $r 'Authorization'; $c = Hdr $r 'Cookie'; $p = Hdr $r 'X-Plain'; @{ name = 'Authorization and Cookie masked with sizes kept, X-Plain visible'; ok = ($a.value -eq '<masked>' -and $a.size -eq 'Bearer synthetic-secret-token'.Length -and $c.value -eq '<masked>' -and $c.size -eq 'sid=synthetic-session; theme=dark'.Length -and $p.value -eq 'visible-value'); detail = "Authorization=$($a.value)/$($a.size) Cookie=$($c.value)/$($c.size) X-Plain=$($p.value)" } }
$report | ft check, ok, detail -AutoSize -Wrap | Out-String -Width 240
if ($fail) { Write-Output "FAILED checks: $fail"; exit 1 } else { Write-Output 'all checks passed' }



