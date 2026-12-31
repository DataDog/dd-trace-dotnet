<#
.SYNOPSIS  Searches the anna-test API for capture logs or tracer spans and compares each log with its local line.
.DESCRIPTION Keys are read at run time, never stored: from DD_API_KEY / DD_APP_KEY in the environment, or from
  -ApiKeyRef / -AppKeyRef (1Password references, read with `op read`).
.EXAMPLE  .\search-logs.ps1 -Logs -TestCases poc-ac3-text10k,poc-ac7-query -Site tester-fwi
.EXAMPLE  .\search-logs.ps1 -Spans -Query 'service:tester-fwi resource_name:"POST /echo.ashx"'
#>
param([switch]$Logs, [switch]$Spans, [string]$Query, [string[]]$TestCases, [string]$Site = 'tester-fwi', [string]$From = 'now-1h', [string]$ApiKeyRef, [string]$AppKeyRef)
$ErrorActionPreference = 'Stop'
$api = if ($ApiKeyRef) { (& op read $ApiKeyRef) } else { $env:DD_API_KEY }
$app = if ($AppKeyRef) { (& op read $AppKeyRef) } else { $env:DD_APP_KEY }
if (-not $api -or -not $app) { throw 'no API/application key available (env or -ApiKeyRef/-AppKeyRef)' }
$h = @{ 'DD-API-KEY' = $api; 'DD-APPLICATION-KEY' = $app; 'Content-Type' = 'application/json' }
function Search($kind, $q, $limit = 100) {
  $uri = "https://api.datad0g.com/api/v2/$kind/events/search"
  $body = @{ filter = @{ query = $q; from = $From; to = 'now' }; page = @{ limit = $limit }; sort = '-timestamp' }
  if ($kind -eq 'spans') { $body = @{ data = @{ type = 'search_request'; attributes = $body } } }
  (Invoke-RestMethod -Method Post -Uri $uri -Headers $h -Body ($body | ConvertTo-Json -Depth 6)).data
}
if ($Spans) { Search 'spans' $Query | % { $a = $_.attributes; [pscustomobject]@{ ts = $a.start_timestamp; service = $a.service; resource = $a.resource_name; status = $a.custom.http.status_code; trace = $a.trace_id } }; return }
if ($Logs -and $TestCases) {
  $local = @{}
  foreach ($x in Get-ChildItem 'C:\ProgramData\Datadog\HttpCapture\out' -Filter *.jsonl) {
    $fs = New-Object IO.FileStream($x.FullName, 'Open', 'Read', 'ReadWrite,Delete'); $sr = New-Object IO.StreamReader($fs); $t = $sr.ReadToEnd(); $sr.Close()
    foreach ($l in $t -split "`n") { if ($l -and $l -match 'X-Test-Case') { $o = $l | ConvertFrom-Json; $c = ($o.http.request.headers | ? { $_.name -eq 'X-Test-Case' }).value; $local[$c] = $o } }
  }
  foreach ($c in $TestCases) {
    $o = $local[$c]; if (-not $o) { [pscustomobject]@{ case = $c; local = $false; in_datadog = $false; same = $null }; continue }
    $r = Search 'logs' "service:iis-http-capture-poc @capture.request_id:$($o.capture.request_id)" 5
    $m = $r | select -first 1
    $same = $null
    if ($m) { $at = $m.attributes.attributes; $same = ("$($at.http.status_code)" -eq "$($o.http.status_code)") -and ("$($at.capture.rejected_by)" -eq "$($o.capture.rejected_by)") -and ("$($at.http.request.body_sha256)" -eq "$($o.http.request.body_sha256)") }
    [pscustomobject]@{ case = $c; local = $true; in_datadog = [bool]$m; same = $same; request_id = $o.capture.request_id }
  }
  return
}
Search 'logs' $Query | % { $a = $_.attributes; [pscustomobject]@{ ts = $a.timestamp; service = $a.service; message = $a.message } }
