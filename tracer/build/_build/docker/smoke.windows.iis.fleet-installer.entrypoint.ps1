# Entrypoint for smoke.windows.iis.fleet-installer.dockerfile
#
# We override the normal ServiceMonitor entrypoint, because we want the container to shut down after the request is sent.
# The steps are:
#   1. Run ServiceMonitor. It stops W3SVC, copies the container's environment variables to the app pool, and starts W3SVC.
#   2. Run the fleet installer, which adds the profiler environment variables to the app pools.
#      This must run _after_ ServiceMonitor has updated the app pool: ServiceMonitor doesn't have much error handling,
#      and if an app pool defines an environment variable that is also globally defined, ServiceMonitor crashes.
#      Waiting for ServiceMonitor also stops the two writes to applicationHost.config from racing each other.
#   3. Start the app pool, and make a request, which should return a 404.
#   4. Wait for the app to shut itself down (it writes C:\logs\completed.txt), then stop the app pool.
#
# Each step waits for, or checks, the state it depends on instead of relying on timing. If anything goes wrong we
# print diagnostics and exit with a non-zero exit code, instead of waiting for the smoke test runner to time out.

$ErrorActionPreference = 'Stop'
$ProgressPreference = 'SilentlyContinue'
$scriptStartTime = Get-Date

$poolName = 'AspNetCorePool'
$appUrl = 'http://localhost:5000'
$applicationHostConfig = 'C:\Windows\System32\inetsrv\config\applicationHost.config'
$completedFile = 'C:\logs\completed.txt'

# The fleet installer command (e.g. enable-iis-instrumentation) is written to this file when the image is built
$installCommandFile = 'C:\app\install-command.txt'

# An environment variable set in the Dockerfile, which ServiceMonitor copies to the app pool
$serviceMonitorVariable = 'DD_TRACE_DEBUG'

# The environment variables the fleet installer must add to the app pool for the profiler to attach to the app
$fleetInstallerVariables = @('CORECLR_ENABLE_PROFILING', 'CORECLR_PROFILER', 'CORECLR_PROFILER_PATH_32', 'CORECLR_PROFILER_PATH_64', 'DD_DOTNET_TRACER_HOME')

# Returns the names of the environment variables defined on the app pool (as a case-insensitive hashtable, so it's not
# unrolled when returned), or $null if the config can't be read. We deliberately don't read the values, in case they're
# sensitive. Reads applicationHost.config directly, so we always see the latest version on disk.
function Get-AppPoolEnvironmentVariables {
    try {
        $config = [xml](Get-Content -Path $applicationHostConfig -Raw)
    }
    catch {
        # The file may be in the middle of being written
        return $null
    }

    $variables = @{}
    foreach ($node in $config.SelectNodes("/configuration/system.applicationHost/applicationPools/add[@name='$poolName']/environmentVariables/add")) {
        $variables[$node.GetAttribute('name')] = $true
    }

    return $variables
}

function Write-Diagnostics {
    Write-Host '=== Diagnostics ==='

    try {
        Write-Host ('W3SVC: {0}, WAS: {1}, {2}: {3}' -f (Get-Service -Name W3SVC).Status, (Get-Service -Name WAS).Status, $poolName, (Get-WebAppPoolState -Name $poolName).Value)
    }
    catch {
        Write-Host "Failed to read the IIS service and app pool state: $_"
    }

    $variables = Get-AppPoolEnvironmentVariables
    if ($null -eq $variables) {
        Write-Host "Failed to read $applicationHostConfig"
    }
    else {
        Write-Host ("$poolName environment variables: " + (($variables.Keys | Sort-Object) -join ', '))
    }

    # The ASP.NET Core Module logs why the app failed to start (including its stdout) to the Application event log,
    # WAS logs app pool and worker process failures to the System event log, and the runtime logs profiler load failures
    foreach ($logName in @('Application', 'System')) {
        Write-Host "--- Recent IIS, ASP.NET Core Module, and .NET Runtime events from the $logName event log ---"
        try {
            # Fetch everything since the script started (with some leeway), so that busy logs don't push out the events we care about
            Get-WinEvent -FilterHashtable @{ LogName = $logName; StartTime = $scriptStartTime.AddMinutes(-1) } -ErrorAction SilentlyContinue |
                Where-Object { $_.ProviderName -like '*AspNetCore*' -or $_.ProviderName -like '*WAS*' -or $_.ProviderName -like '*W3SVC*' -or $_.ProviderName -eq '.NET Runtime' } |
                Sort-Object -Property TimeCreated |
                ForEach-Object { Write-Host ('[{0:O}] {1} ({2}): {3}' -f $_.TimeCreated, $_.ProviderName, $_.Id, $_.Message) }
        }
        catch {
            Write-Host "Failed to read the $logName event log: $_"
        }
    }

    # ANCM stdout logging is enabled in the Dockerfile, and writes to C:\logs\stdout_*.log
    try {
        foreach ($file in Get-ChildItem -Path 'C:\logs' -Filter 'stdout*' -ErrorAction SilentlyContinue) {
            Write-Host "--- $($file.Name) ---"
            Get-Content -Path $file.FullName | ForEach-Object { Write-Host $_ }
        }
    }
    catch {
        Write-Host "Failed to read the ASP.NET Core Module stdout logs: $_"
    }
}

# Any unhandled error (including the explicit throws below) prints diagnostics and exits with a non-zero exit code
trap {
    Write-Host "ERROR: $_"
    Write-Host $_.InvocationInfo.PositionMessage
    Write-Diagnostics
    exit 1
}

if (Test-Path -Path $completedFile) {
    Remove-Item -Path $completedFile
}

$installCommand = @("$(Get-Content -Path $installCommandFile -Raw)".Trim() -split '\s+' | Where-Object { $_ })
if ($installCommand.Count -eq 0) {
    throw "No fleet installer command found in $installCommandFile"
}

Write-Host 'Running ServiceMonitor to copy variables'
$serviceMonitor = Start-Process -NoNewWindow -PassThru -FilePath 'C:\ServiceMonitor.exe' -ArgumentList @('w3svc', $poolName)
# Cache the process handle, so that we can read the exit code if it exits
$null = $serviceMonitor.Handle

# ServiceMonitor stops W3SVC _before_ it updates the config, and starts it again afterwards. So once we've seen the
# variable in the config, W3SVC running means ServiceMonitor has finished. Check the config first for that reason.
Write-Host "Waiting for ServiceMonitor to configure $poolName and start W3SVC"
$deadline = (Get-Date).AddMinutes(2)
while ($true) {
    if ($serviceMonitor.HasExited) {
        throw "ServiceMonitor exited unexpectedly with exit code $($serviceMonitor.ExitCode)"
    }

    $variables = Get-AppPoolEnvironmentVariables
    if ($null -ne $variables -and $variables.ContainsKey($serviceMonitorVariable) -and (Get-Service -Name W3SVC).Status -eq 'Running') {
        break
    }

    if ((Get-Date) -gt $deadline) {
        throw "Timed out waiting for ServiceMonitor to add $serviceMonitorVariable to $poolName and start W3SVC"
    }

    Start-Sleep -Milliseconds 500
}

Write-Host "ServiceMonitor has configured $poolName and W3SVC is running"

Write-Host 'Enabling instrumentation'
# Rely on the exit code rather than stderr: the fleet installer logs errors for attempts that it then retries
$ErrorActionPreference = 'Continue'
& 'C:\install\Datadog.FleetInstaller.exe' @installCommand --home-path 'C:\monitoring-home'
$fleetInstallerExitCode = $LASTEXITCODE
$ErrorActionPreference = 'Stop'
if ($fleetInstallerExitCode -ne 0) {
    throw "Fleet installer failed with exit code $fleetInstallerExitCode"
}

# The app exits on startup if the profiler isn't attached, so make sure the fleet installer's variables
# (and ServiceMonitor's) are on the app pool before we start it
$variables = Get-AppPoolEnvironmentVariables
if ($null -eq $variables) {
    throw "Failed to read $applicationHostConfig after running the fleet installer"
}

$missingVariables = @($fleetInstallerVariables + $serviceMonitorVariable | Where-Object { -not $variables.ContainsKey($_) })
if ($missingVariables.Count -gt 0) {
    throw ("Environment variables missing from $poolName after running the fleet installer: " + ($missingVariables -join ', '))
}

Write-Host "Fleet installer variables are present on $poolName"

Write-Host "Starting $poolName app pool"
Start-WebAppPool -Name $poolName -PassThru

# Windows PowerShell throws for any non-success status code, including the 404 we expect
Write-Host 'Making 404 request'
$statusCode = 0
$responseBody = $null
try {
    $response = Invoke-WebRequest -Uri $appUrl -UseBasicParsing -TimeoutSec 120 -Headers @{ 'User-Agent' = 'FleetInstallerTester/1.0' }
    $statusCode = [int]$response.StatusCode
}
catch {
    # A WebException with a response means the server returned a non-success status code
    if ($null -eq $_.Exception.Response) {
        throw "Request to $appUrl failed without a response: $($_.Exception.Message)"
    }

    $statusCode = [int]$_.Exception.Response.StatusCode
    $responseBody = $_.ErrorDetails.Message
}

if ($statusCode -ne 404) {
    if ($responseBody) {
        Write-Host $responseBody
    }

    throw "Expected a 404 response from $appUrl, but got $statusCode"
}

Write-Host 'Received expected 404 response. Waiting for app shutdown'
$deadline = (Get-Date).AddMinutes(5)
while (-not (Test-Path -Path $completedFile)) {
    if ((Get-Date) -gt $deadline) {
        throw "Timed out waiting for the app to shut down and write $completedFile"
    }

    Start-Sleep -Seconds 1
}

# The test has finished at this point, so don't fail if we can't stop the pool cleanly
Write-Host 'Stopping pool'
try {
    Stop-WebAppPool -Name $poolName -PassThru
}
catch {
    Write-Host "Failed to stop $poolName : $_"
}

Write-Host 'Shutting down'
exit 0
