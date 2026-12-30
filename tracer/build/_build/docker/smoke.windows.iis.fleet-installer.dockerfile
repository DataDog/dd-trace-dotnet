ARG DOTNETSDK_VERSION
ARG RUNTIME_IMAGE

# Build the ASP.NET Core app using the latest SDK
FROM mcr.microsoft.com/dotnet/sdk:$DOTNETSDK_VERSION-windowsservercore-ltsc2025 as builder

# Build the smoke test app
WORKDIR /src
COPY ./test/test-applications/regression/AspNetCoreSmokeTest/ .

ARG PUBLISH_FRAMEWORK
RUN dotnet publish "AspNetCoreSmokeTest.csproj" -c Release --framework %PUBLISH_FRAMEWORK% /p:PathMap=C:\src=/src -o /src/publish

FROM $RUNTIME_IMAGE AS publish
SHELL ["powershell", "-Command", "$ErrorActionPreference = 'Stop'; $ProgressPreference = 'SilentlyContinue';"]

WORKDIR /app

ARG CHANNEL
ARG TARGET_PLATFORM

# Install the hosting bundle
RUN  $url='https://builds.dotnet.microsoft.com/dotnet/aspnetcore/Runtime/' + $env:CHANNEL + '.0/dotnet-hosting-' + $env:CHANNEL + '.0-win.exe'; \
    echo "Fetching " + $url; \
    Invoke-WebRequest $url -OutFile c:/hosting.exe; \
    Start-Process -Wait -PassThru -FilePath "c:/hosting.exe" -ArgumentList @('/install', '/q', '/norestart'); \
    rm c:/hosting.exe;

# Copy the tracer home file from tracer/test/test-applications/regression/AspNetCoreSmokeTest/artifacts
COPY --from=builder /src/artifacts /install

ARG INSTALL_COMMAND
RUN mkdir /logs; \
    mkdir /monitoring-home; \
    cd /install; \
    Expand-Archive 'c:\install\windows-tracer-home.zip' -DestinationPath 'c:\monitoring-home\';  \
    c:\install\Datadog.FleetInstaller.exe install-version --home-path c:\monitoring-home; \
    cd /app;

# Set the additional env vars
ENV DD_TRACE_DEBUG=1 \
    DD_APPSEC_ENABLED=1 \
    DD_REMOTE_CONFIGURATION_ENABLED=0 \
    DD_TRACE_LOG_DIRECTORY="C:\logs"

# Set a random env var we should ignore
ENV SUPER_SECRET_CANARY=MySuperSecretCanary

# see https://github.com/DataDog/dd-trace-dotnet/pull/3579
ENV DD_INTERNAL_WORKAROUND_77973_ENABLED=1

# Copy the app across
COPY --from=builder /src/publish /app/.

# Create new website we control, but keep auto-start disabled, and stop IIS
RUN Remove-WebSite -Name 'Default Web Site'; \
    $ENABLE_32_BIT='false'; \
    if($env:TARGET_PLATFORM -eq 'x86') { $ENABLE_32_BIT='true' }; \
    Write-Host "Creating website with 32 bit enabled: $env:ENABLE_32_BIT"; \
    c:\Windows\System32\inetsrv\appcmd add apppool /startMode:"AlwaysRunning" /autoStart:"false" /name:AspNetCorePool /managedRuntimeVersion:"" /enable32bitapponwin64:$ENABLE_32_BIT; \
    New-Website -Name 'SmokeTest' -Port 5000 -PhysicalPath 'c:\app' -ApplicationPool 'AspNetCorePool'; \
    Set-ItemProperty "IIS:\Sites\SmokeTest" -Name applicationDefaults.preloadEnabled -Value True; \
    net stop /y was

# Enable ASP.NET Core Module stdout logging, so the app's console output (e.g. why it failed to start)
# is written to C:\logs, which ends up in the logs artifact
RUN $webConfigPath = 'C:\app\web.config'; \
    $webConfig = [xml](Get-Content -Path $webConfigPath -Raw); \
    $aspNetCore = $webConfig.SelectSingleNode('//aspNetCore'); \
    $aspNetCore.SetAttribute('stdoutLogEnabled', 'true'); \
    $aspNetCore.SetAttribute('stdoutLogFile', 'C:\logs\stdout'); \
    $webConfig.Save($webConfigPath)

# We override the normal service monitor entrypoint, because we want the container to shut down after the request is sent
# This is all way more convoluted than it feels like it should be, but it's the only way I could find to get things to work as required
# Service monitor copies ambient environment variables to the app pool. However, it doesn't have very much error tracking
# - if an app pool defines an environment variable that is also _globally_ defined, service monitor will crash
# - consequently we run the fleet installer command _after_ service monitor has run,
# The script waits (with a deadline) until service monitor has copied DD_TRACE_DEBUG (set by the ENV above) to the
# app pool and W3SVC is running, before running the fleet installer and starting the app pool.
# IIS applies applicationHost.config changes asynchronously, so the app pool's first worker process can start before IIS
# has picked up the fleet installer's changes, and the app then fails to start (usually a 500.30, or a 503 if the worker
# process fails to start). If the request returns any 5xx, the script restarts only the app pool's worker processes (IIS
# itself keeps running, because the fleet installer shouldn't need an IIS restart) and retries, up to $maxAttempts times
# in total. The status code decides this, not the response body, because the body isn't always readable (e.g. a custom
# error page that PowerShell decodes as binary).
# If anything goes wrong (including any final response other than the expected 404), it prints diagnostics and exits with 1,
# instead of hanging until the smoke test runner times out.
# Some non-obvious parts of the script:
# - applicationHost.config is opened with ReadWrite and Delete sharing, so polling it never blocks IIS from writing it
# - $serviceMonitor.Handle is read so that its ExitCode is still available after ServiceMonitor exits
# - $ErrorActionPreference is relaxed around the fleet installer, because it writes errors to stderr for attempts that
#   it then retries. We check its exit code instead
# - Start-WebAppPool errors are only logged, because the 404 request decides whether the app started. Stop-WebAppPool
#   errors are only logged, because before a retry we then wait for the pool to stop, and at shutdown the app has finished
# Note that double quotes must be escaped as \" and single quotes doubled inside each line
RUN $f = 'C:\app\entrypoint.ps1'; \
    ('$ErrorActionPreference = \"Stop\"') > $f; \
    ('$pool = \"AspNetCorePool\"') >> $f; \
    ('$appHostConfig = \"C:\Windows\System32\inetsrv\config\applicationHost.config\"') >> $f; \
    ('$completedFile = \"C:\logs\completed.txt\"') >> $f; \
    ('$startTime = Get-Date') >> $f; \
    ('function Get-PoolVariableNames {') >> $f; \
    ('  try { $stream = [System.IO.File]::Open($appHostConfig, \"Open\", \"Read\", \"ReadWrite, Delete\"); try { $config = New-Object System.Xml.XmlDocument; $config.Load($stream) } finally { $stream.Dispose() } } catch { return $null }') >> $f; \
    ('  $names = @{}') >> $f; \
    ('  foreach ($node in $config.SelectNodes(\"/configuration/system.applicationHost/applicationPools/add[@name=''$pool'']/environmentVariables/add\")) { $names[$node.GetAttribute(\"name\")] = $true }') >> $f; \
    ('  return $names') >> $f; \
    ('}') >> $f; \
    ('function Write-Diagnostics {') >> $f; \
    ('  Write-Host \"=== Diagnostics ===\"') >> $f; \
    ('  try { Write-Host (\"W3SVC: {0}, WAS: {1}, {2}: {3}, ServiceMonitor exited: {4}\" -f (Get-Service W3SVC).Status, (Get-Service WAS).Status, $pool, (Get-WebAppPoolState -Name $pool).Value, $serviceMonitor.HasExited) } catch { Write-Host \"Failed to read IIS state: $_\" }') >> $f; \
    ('  $names = Get-PoolVariableNames') >> $f; \
    ('  if ($null -ne $names) { Write-Host (\"$pool environment variables: \" + (($names.Keys | Sort-Object) -join \", \")) }') >> $f; \
    ('  foreach ($log in @(\"Application\", \"System\")) {') >> $f; \
    ('    Write-Host \"--- IIS, ASP.NET Core Module, and .NET Runtime events from the $log event log ---\"') >> $f; \
    ('    try { Get-WinEvent -FilterHashtable @{ LogName = $log; StartTime = $startTime.AddMinutes(-1) } -ErrorAction SilentlyContinue | Where-Object { $_.ProviderName -match \"AspNetCore|WAS|W3SVC|\.NET Runtime\" } | Sort-Object TimeCreated | ForEach-Object { Write-Host (\"[{0:O}] {1} ({2}): {3}\" -f $_.TimeCreated, $_.ProviderName, $_.Id, $_.Message) } } catch { Write-Host \"Failed to read the $log event log: $_\" }') >> $f; \
    ('  }') >> $f; \
    ('  try { Get-ChildItem -Path C:\logs -Filter \"stdout*\" -ErrorAction SilentlyContinue | ForEach-Object { Write-Host \"--- $($_.Name) ---\"; Get-Content -Path $_.FullName | ForEach-Object { Write-Host $_ } } } catch { Write-Host \"Failed to read the ASP.NET Core Module stdout logs: $_\" }') >> $f; \
    ('}') >> $f; \
    ('function Start-Pool {') >> $f; \
    ('  Write-Host \"Starting $pool app pool\"') >> $f; \
    ('  try { Start-WebAppPool -Name $pool -PassThru } catch { Write-Host \"Start-WebAppPool failed, continuing: $_\" }') >> $f; \
    ('}') >> $f; \
    ('function Send-Request {') >> $f; \
    ('  Write-Host \"Making 404 request\"') >> $f; \
    ('  $script:responseBody = \"\"') >> $f; \
    ('  try { return [int](Invoke-WebRequest -Uri http://localhost:5000 -UseBasicParsing -TimeoutSec 120 -Headers @{ \"User-Agent\" = \"FleetInstallerTester/1.0\" }).StatusCode }') >> $f; \
    ('  catch { if ($null -eq $_.Exception.Response) { throw \"Request failed without a response: $($_.Exception.Message)\" }; $script:responseBody = [string]$_.ErrorDetails.Message; return [int]$_.Exception.Response.StatusCode }') >> $f; \
    ('}') >> $f; \
    ('trap { Write-Host \"ERROR: $_\"; Write-Host $_.InvocationInfo.PositionMessage; Write-Diagnostics; exit 1 }') >> $f; \
    ('if (Test-Path $completedFile) { Remove-Item $completedFile }') >> $f; \
    ('Write-Host \"Running servicemonitor to copy variables\"') >> $f; \
    ('$serviceMonitor = Start-Process -NoNewWindow -PassThru -FilePath \"c:/ServiceMonitor.exe\" -ArgumentList @(\"w3svc\", $pool)') >> $f; \
    ('$null = $serviceMonitor.Handle') >> $f; \
    ('Write-Host \"Waiting for ServiceMonitor to configure $pool and start W3SVC\"') >> $f; \
    ('$deadline = (Get-Date).AddMinutes(2)') >> $f; \
    ('while ($true) {') >> $f; \
    ('  if ($serviceMonitor.HasExited) { throw \"ServiceMonitor exited unexpectedly with exit code $($serviceMonitor.ExitCode)\" }') >> $f; \
    ('  $names = Get-PoolVariableNames') >> $f; \
    ('  if ($null -ne $names -and $names.ContainsKey(\"DD_TRACE_DEBUG\") -and (Get-Service W3SVC).Status -eq \"Running\") { break }') >> $f; \
    ('  if ((Get-Date) -gt $deadline) { throw \"Timed out waiting for ServiceMonitor to configure $pool and start W3SVC\" }') >> $f; \
    ('  Start-Sleep -Milliseconds 500') >> $f; \
    ('}') >> $f; \
    ('Write-Host \"Enabling instrumentation\"') >> $f; \
    ('$ErrorActionPreference = \"Continue\"') >> $f; \
    ('c:\install\Datadog.FleetInstaller.exe ' + $env:INSTALL_COMMAND + ' --home-path c:\monitoring-home') >> $f; \
    ('$fleetInstallerExitCode = $LASTEXITCODE') >> $f; \
    ('$ErrorActionPreference = \"Stop\"') >> $f; \
    ('if ($fleetInstallerExitCode -ne 0) { throw \"Fleet installer failed with exit code $fleetInstallerExitCode\" }') >> $f; \
    ('Start-Pool') >> $f; \
    ('$statusCode = Send-Request') >> $f; \
    ('$maxAttempts = 3') >> $f; \
    ('$attempt = 1') >> $f; \
    ('while ($statusCode -ge 500 -and $attempt -lt $maxAttempts) {') >> $f; \
    ('  $attempt++') >> $f; \
    ('  Write-Host \"Got a $statusCode response, so the app failed to start. The worker process may have started before IIS applied the fleet installer changes, so restarting the $pool worker processes and retrying (attempt $attempt of $maxAttempts)\"') >> $f; \
    ('  try { Stop-WebAppPool -Name $pool } catch { Write-Host \"Stop-WebAppPool failed, continuing: $_\" }') >> $f; \
    ('  $deadline = (Get-Date).AddMinutes(2)') >> $f; \
    ('  while ((Get-WebAppPoolState -Name $pool).Value -ne \"Stopped\") { if ((Get-Date) -gt $deadline) { throw \"Timed out waiting for $pool to stop\" }; Start-Sleep -Milliseconds 500 }') >> $f; \
    ('  Start-Pool') >> $f; \
    ('  $statusCode = Send-Request') >> $f; \
    ('}') >> $f; \
    ('if ($statusCode -ne 404) { Write-Host $responseBody; throw \"Expected a 404 response, but got $statusCode\" }') >> $f; \
    ('Write-Host \"Waiting for app shutdown\"') >> $f; \
    ('$deadline = (Get-Date).AddMinutes(5)') >> $f; \
    ('while (-not (Test-Path $completedFile)) { if ((Get-Date) -gt $deadline) { throw \"Timed out waiting for the app to write $completedFile\" }; Start-Sleep -Seconds 1 }') >> $f; \
    ('Write-Host \"Stopping pool\"') >> $f; \
    ('try { Stop-WebAppPool -Name $pool -PassThru } catch { Write-Host \"Stop-WebAppPool failed, continuing: $_\" }') >> $f; \
    ('Write-Host \"Shutting down\"') >> $f; \
    ('exit 0') >> $f;

# Set the script as the entrypoint
ENTRYPOINT ["powershell", "-File", "C:\\app\\entrypoint.ps1"]
