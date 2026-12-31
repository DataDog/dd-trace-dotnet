# IIS HTTP capture POC

Native IIS module that captures request headers and bodies, including requests that
IIS Request Filtering rejects. Proof of concept, draft record only (never merged), synthetic data only.

## Layout

- `module/`   the native module (C++, x64): `DatadogHttpCapture.dll`
- `scripts/`  `build.ps1`, `install-module.ps1`

## How it works

```mermaid
flowchart LR
    A[HTTP.sys accepts the request] --> B["DatadogHttpCapture module<br/>OnBeginRequest (first in pipeline)"]
    B --> C["rule.json active?<br/>path prefix matches?"]
    C -- no --> D[IIS pipeline continues<br/>Request Filtering / app]
    C -- yes --> E["snapshot + body copy<br/>(before any rejection)"]
    E --> D
    D --> F["OnLogRequest:<br/>status/substatus + reason"]
    F --> G["one JSON line per request<br/>captures-&lt;pid&gt;.jsonl"]
    G --> H[Datadog Agent tails out\\*.jsonl]
    H --> I[Datadog Logs]
```

One request walks through the system like this (every step cites the file it comes from):

1. **The request arrives.** HTTP.sys accepts it and hands it to the site's worker process; the request enters the site's IIS pipeline.
2. **The capture module runs first.** `DatadogHttpCapture` registers for the `RQ_BEGIN_REQUEST` and `RQ_LOG_REQUEST` notifications and pins `RQ_BEGIN_REQUEST` at the highest priority (`module/src/module.cpp:151-159`); the install step also puts the module first in each site's module list (`scripts/install-module.ps1`). At `OnBeginRequest` (`module/src/module.cpp:28`) it runs **before Request Filtering**, which is how rejected requests still get captured. Child requests (error pages, transfers) are skipped — only the original request is captured (`module/src/module.cpp:34`).
3. **The rule decides whether to capture.** `CurrentRule()` (`module/src/rule_watch.cpp`) reads `C:\ProgramData\Datadog\HttpCapture\rule.json`, re-reading it when its modification time changed (checked at most every 2 s, `module/src/core/rule.cpp:305`). A missing or invalid file means capture off (with one event-log report, `module/src/rule_watch.cpp:52`); an expired rule (`expires_at`) is off (`module/src/rule_watch.cpp:103`); `max_records` stops the record count from growing past the cap (`module/src/rule_watch.cpp:107`). With no active rule the request passes through untouched.
4. **The request is copied while it still exists.** If the rule's `path_prefix` matches (`module/src/module.cpp:44`), `TakeSnapshot` copies the request identity — site, app pool, pipeline mode, PID, request ID, HTTP version, TLS, client IP/port and all headers, with `mask_headers` values replaced by `<masked>` (`module/src/snapshot.cpp:61-93`, masking in `module/src/core/record.cpp:133-144`) — and `ReadBody` reads up to `max_body_bytes` of the body (`module/src/module.cpp:47`, chunked bodies handled in `module/src/body.cpp:15`).
5. **Request Filtering does its thing.** After the module returns, the normal pipeline runs: Request Filtering may reject the request (431.0, 413.1, 404.x) or the app may handle it — the module sees both, because it already holds the copy.
6. **The record is assembled at the end.** `OnLogRequest` (`module/src/module.cpp:57`) takes the final status and substatus, maps Request Filtering rejections to reason codes (`module/src/core/rf_status.cpp`), applies the `status_min` filter and the record cap (`module/src/module.cpp:66`), and `BuildRecordLine` renders one JSON line — headers, body (cut at the cap if needed), sizes, SHA-256 of the captured bytes (`module/src/core/record.cpp:57-129`).
7. **The writer appends it.** `WriteLine` (`module/src/writer.cpp`) appends the line to `C:\ProgramData\Datadog\HttpCapture\out\captures-<pid>.jsonl` — one file per worker process, a 100 MiB size cap, one `WriteFile` per line under a lock, and each failure class reported to the Application event log once per process (`module/src/eventlog.cpp`).
8. **The Agent ships it.** The Datadog Agent tails `out\*.jsonl` per `agent/iis_http_capture.d/conf.yaml` (`service: iis-http-capture-poc`, `source: iis-http-capture`) and the lines appear in Datadog Logs.

## Run it end to end

Prerequisites: Windows with IIS and the Datadog Agent installed and configured with the target org's `DD_API_KEY` (without it, records still land in the local jsonl files but nothing ships to Datadog), Visual Studio (MSBuild) for the build, and an elevated PowerShell for the install steps. All data in this workflow is synthetic.

### 1. Build the module

```powershell
.\scripts\build.ps1
```

Builds `DatadogHttpCapture.dll` (Release, x64) into `out\bin\<short commit>\`, then builds and runs the unit tests (36 checks over the capture-record core). `-SkipTests` skips the tests; `-Probe` builds the pipeline-order probe instead.

### 2. Create a test site and deploy the echo app

`echo/EchoHandler.cs` is the test app: one ASP.NET handler that reads the whole request body and returns its SHA-256 in the `X-Body-Sha256` response header and the byte count in the body — so a captured record can be compared byte-for-byte with what was sent.

```powershell
Import-Module WebAdministration
New-AppPool poc-echo
New-Website -Name poc-echo -Port 19102 -PhysicalPath C:\inetpub\poc-echo -ApplicationPool poc-echo
New-Item -ItemType Directory -Force C:\inetpub\poc-echo\bin | Out-Null
& C:\Windows\Microsoft.NET\Framework64\v4.0.30319\csc.exe /nologo /target:library `
    /r:System.Web.dll /out:C:\inetpub\poc-echo\bin\CaptureEcho.dll .\echo\EchoHandler.cs
```

Then apply the test-site overlay, which sets the Request Filtering limits the rejection examples rely on (it also recompiles the handler into `bin` and adds `echo.ashx`):

```powershell
.\scripts\capturetest-overlay.ps1 -SiteName poc-echo
```

With `C:\inetpub\poc-echo\web.config` registering the handler:

```xml
<configuration>
  <system.webServer>
    <handlers>
      <add name="echo" path="echo.ashx" verb="*" type="CaptureEcho.EchoHandler" />
    </handlers>
  </system.webServer>
</configuration>
```

### 3. Install the module into IIS

```powershell
# elevated
.\scripts\install-module.ps1 -Dll .\out\bin\<short commit>\DatadogHttpCapture.dll -Sites poc-echo
```

The script registers `DatadogHttpCapture` as a global IIS module (64-bit pools only), puts it first in each site's module list, records each pool's pipeline mode, grants the worker identities read access to the module and rule files and create-only access to the output folder, registers the Application event source, installs the Agent log configuration into `C:\ProgramData\Datadog\conf.d\iis_http_capture.d\` and restarts the Agent, seeds `C:\ProgramData\Datadog\HttpCapture\rule.json` with `rules\off.json` when no rule exists, and recycles the sites' pools. `-Uninstall` reverses every step.

### 4. Turn capture on with a rule file

```powershell
Copy-Item .\rules\on.json C:\ProgramData\Datadog\HttpCapture\rule.json
```

The JSON rule file drives what is captured: `path_prefix` and `status_min` select the requests, `max_body_bytes` (64 KiB) caps the body, `max_records` caps the volume, `mask_headers` replaces listed header values with `<masked>` (sizes are kept), and `expires_at` auto-disables the rule. The module reloads the file without a pool recycle; `rules\` has templates for on, off, expiry and path/status filters.

A complete example you can paste into `rule.json` — every field the parser accepts (`module/src/core/rule.cpp:244-294`), set up to capture only rejected requests to the echo endpoint for one day, with credentials masked:

```json
{
  "rule_id": "poc-echo-rejections",
  "enabled": true,
  "expires_at": "2027-01-01T23:59:59Z",
  "path_prefix": "/echo.ashx",
  "status_min": 400,
  "max_body_bytes": 65536,
  "max_records": 10000,
  "mask_headers": ["authorization", "cookie", "set-cookie", "proxy-authorization"]
}
```

With `status_min: 400` only statuses from 400 up are recorded — the Request Filtering rejections (431.0, 413.1, 404.x) and app errors; set it to `0` to capture every request, like `rules\on.json` does. `max_body_bytes` is capped at 64 KiB by the parser regardless of a larger value.

### 5. Send requests

The rejections in these examples come from the Request Filtering limits the step-2 overlay applies to the site: an `X-Limited` header over 100 bytes returns 431.0 (`header_too_large`), and a body over `maxAllowedContentLength` (1 MiB) returns 413.1 (`content_length_too_large`); the overlay also caps query strings at 100 characters.

```powershell
# normal request: 200, empty body
curl.exe --http1.1 -D - http://localhost:19102/echo.ashx

# oversized header rejection: 431.0, reason header_too_large (headerLimits)
$big = 'h' * 1024
curl.exe --http1.1 -D - -H "X-Limited: $big" http://localhost:19102/echo.ashx

# Content-Length 413: 413.1, reason content_length_too_large; the first 64 KiB of the body is still captured
[IO.File]::WriteAllBytes("$pwd\body2mib.bin", (New-Object byte[] 2097152))
curl.exe --http1.1 -D - --data-binary @body2mib.bin http://localhost:19102/echo.ashx

# chunked 413: same oversized body, chunked (no Content-Length); the record shows "body_declared_size": null
curl.exe --http1.1 -D - -H "Transfer-Encoding: chunked" --data-binary @body2mib.bin http://localhost:19102/echo.ashx
```

For chunked requests the module has no declared length to read (`module/src/body.cpp` treats a missing length as chunked), so the record marks the body with `"body_declared_size": null`. The recorded acceptance checks covered the Content-Length 413; the status IIS returns for an over-limit chunked body was not one of the recorded checks.

### 6. Where the records land

Each request produces one JSON line in `C:\ProgramData\Datadog\HttpCapture\out\captures-<pid>.jsonl` (newline-terminated, under 800 KB per line). The Agent tails that folder via `agent/iis_http_capture.d/conf.yaml` (`service: iis-http-capture-poc`, `source: iis-http-capture`) and ships the lines to Datadog Logs; `scripts\check-lines.ps1` re-checks every line locally against the IIS W3C logs. To find the shipped records in Datadog, `scripts\search-logs.ps1` reads `DD_API_KEY`/`DD_APP_KEY` from the environment or 1Password references (`-ApiKeyRef`/`-AppKeyRef`); it keys the search on the service name, so no site argument is needed (its declared `-Site` parameter is currently unused).

A real record from the runs — a Content-Length 413 rejection, captured on the lab test site `tester-fw` rather than the workflow's `poc-echo` site (body abbreviated; it is 64 KiB of `A` characters):

```json
{"message":"http capture: POST /echo.ashx -> 413","timestamp":"2026-12-24T17:32:56.364Z","capture":{"schema":"poc.v3","source":"iis-module","rule_id":"poc-1","site_id":5,"app_pool":"tester-fw","pipeline":"classic","pid":10916,"request_id":"18374686502220202530","rejected_by":"request_filtering","reason":"content_length_too_large"},"network":{"client":{"ip":"::1","port":58035}},"http":{"method":"POST","url":"/echo.ashx","version":"1.1","tls":false,"status_code":413,"substatus":1,"request":{"headers":[{"name":"Content-Length","value":"2097152","size":7},{"name":"Content-Type","value":"application/x-www-form-urlencoded","size":33},{"name":"Accept","value":"*/*","size":3},{"name":"Expect","value":"100-continue","size":12},{"name":"Host","value":"localhost:19101","size":15},{"name":"User-Agent","value":"curl/8.22.0","size":11},{"name":"X-Test-Case","value":"poc-ac7-body2mib","size":16}],"headers_total_bytes":216,"headers_truncated":false,"body":"AAAA … (65536 chars) …","body_declared_size":2097152,"body_captured_size":65536,"body_truncated":true,"body_lossy_utf8":false,"body_sha256":"156c38442089c1323d3e3ba549a6ac24341c47e8b6367bec4740c9b8c865826e"},"response":{"headers":[{"name":"Server","value":"Microsoft-IIS/10.0","size":18}]}}}
```

## Reusable core for other server modules

`module/src/core/` is server-agnostic and has no IIS dependency: the capture record
format, masking, reason codes, rule handling and helpers (`filters`, `json`,
`pipeline_map`, `record`, `rf_status`, `rule`, `sha256`, `utf8`). A capture module for
another server (NGINX, Apache httpd, ...) can reuse it as-is and only implement its own
server-specific layer. The rest of `module/` (`module.cpp`, `body`, `snapshot`, `writer`,
`eventlog`, `pipeline_mode`, `rule_watch`, `probe`, `child_status`) is the IIS-specific
layer: it talks to the IIS pipeline and is not portable.

## Probe build (pipeline-order spike)

```powershell
.\scripts\build.ps1 -Probe                # builds out\bin\<short commit>\DatadogHttpCapture.dll
# elevated:
.\scripts\install-module.ps1 -Dll out\bin\<commit>\DatadogHttpCapture.dll -Sites tester-fw,tester-fwi,tester-core
.\scripts\install-module.ps1 -Dll out\bin\<commit>\DatadogHttpCapture.dll -Sites tester-fw,tester-fwi,tester-core -Uninstall
```

The probe writes one line per IIS notification to
`C:\ProgramData\Datadog\HttpCapture\probe.log`.
