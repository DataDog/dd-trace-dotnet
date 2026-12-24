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

# Copy the entrypoint script, which runs ServiceMonitor, then the fleet installer, then sends a request to the app.
# See the script for details. The fleet installer command to run is read from install-command.txt
COPY ./build/_build/docker/smoke.windows.iis.fleet-installer.entrypoint.ps1 /app/entrypoint.ps1
RUN Set-Content -Path C:\app\install-command.txt -Value $env:INSTALL_COMMAND

# Set the script as the entrypoint
ENTRYPOINT ["powershell", "-File", "C:\\app\\entrypoint.ps1"]
