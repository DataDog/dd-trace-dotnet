# IIS HTTP capture POC

Native IIS module that captures request headers and bodies, including requests that
IIS Request Filtering rejects. Proof of concept, local branch only, synthetic data only.

## Layout

- `module/`   the native module (C++, x64): `DatadogHttpCapture.dll`
- `scripts/`  `build.ps1`, `install-module.ps1`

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
