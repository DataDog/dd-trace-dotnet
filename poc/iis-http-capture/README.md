# IIS HTTP capture POC

Native IIS module that captures request headers and bodies, including requests that
IIS Request Filtering rejects. Proof of concept, draft record only (never merged), synthetic data only.

## Layout

- `module/`   the native module (C++, x64): `DatadogHttpCapture.dll`
- `scripts/`  `build.ps1`, `install-module.ps1`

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
