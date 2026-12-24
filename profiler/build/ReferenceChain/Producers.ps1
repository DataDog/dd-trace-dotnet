# Preflight runs under shared access, before asking for a reservation. The
# driver only reads its receipt. Never spend an S1 window probing an old app.
function Test-WorkloadProducer($Application, $Settings)
{
    $probe = New-CleanStartInfo $Application
    $probe.RedirectStandardOutput = $true
    $probe.Environment['REFERENCE_CHAIN_SCALE'] = '128'
    $probe.Environment['REFERENCE_CHAIN_PROFILE'] = $Settings.Profile
    $probe.Environment['REFERENCE_CHAIN_VARIANT'] = $Settings.Shape
    $probe.Environment['REFERENCE_CHAIN_SEED'] = '37'
    foreach ($arg in '--scenario', '31', '--param', $Settings.Param, '--timeout', '1')
    {
        $probe.ArgumentList.Add([string]$arg)
    }
    $child = [Diagnostics.Process]::Start($probe)
    try
    {
        $stdout = $child.StandardOutput.ReadToEndAsync()
        if (!$child.WaitForExit(15000)) { throw 'Workload producer probe timed out.' }
        if ($child.ExitCode) { throw 'Workload producer probe failed.' }
        $markers = @(
            foreach ($line in $stdout.GetAwaiter().GetResult().Split("`n"))
            {
                if ($line.StartsWith('RC_WORKLOAD ')) { $line.Substring(12) | ConvertFrom-Json -AsHashtable }
            }
        )
        $expected = @{ Param = $Settings.Param; Profile = $Settings.Profile; Shape = $Settings.Shape; Scale = 128; Seed = 37 }
        if (!(Test-WorkSequence $markers $expected) -or
            ($Settings.Param -in 33, 34 -and ($markers[1].event -cne 'episodeStart' -or $markers[-3].event -cne 'episodeInterrupted')) -or
            ($Settings.Param -notin 33, 34 -and !(Get-FixedBatch $markers $expected 15000)))
        {
            throw 'Missing or incompatible workload producer. Build the matching Computer01 sample.'
        }
    }
    finally
    {
        if (!$child.HasExited) { $child.Kill($true); $child.WaitForExit() }
        $child.Dispose()
    }
}

function Assert-Producers($Application, $Profiler, $Settings, $Hashes, $Root, [switch] $Prepare, [switch] $Reserved)
{
    if ($Settings.Param -lt 25) { return }
    if ($Settings.Param -notin 32, 33, 34, 35, 36)
    {
        # These graphs support descriptive exploration, not a reservation receipt.
        if ($Prepare -or $Reserved) { throw 'No fixed batch or stream for this workload.' }
        return
    }
    $key = @($Hashes.ProcessSha256, $Hashes.ApplicationSha256, $Hashes.RuntimeConfigSha256,
        $Hashes.ProfilerSha256, $Hashes.ProducerCheckSha256, $Hashes.WorkloadDriverSha256,
        $Settings.Param, $Settings.Profile, $Settings.Shape) -join ':'
    $digest = [Convert]::ToHexString([Security.Cryptography.SHA256]::HashData([Text.Encoding]::UTF8.GetBytes($key)))
    $path = Join-Path $Root "producer-$digest.json"
    if ($Prepare)
    {
        # A format signature is a necessary capability, not proof that the
        # snapshot manager actually ran. Verify that on every measured process.
        $image = [Text.Encoding]::ASCII.GetString([IO.File]::ReadAllBytes($Profiler))
        foreach ($signature in 'RC_DIAGNOSTIC ', 'heapHistory', 'decision', 'sessionReturn', 'dumpEnd')
        {
            if (!$image.Contains($signature)) { throw "Missing native diagnostic capability: $signature" }
        }
        Test-WorkloadProducer $Application $Settings
        $null = [IO.Directory]::CreateDirectory($Root)
        if (!(Test-Path -LiteralPath $path))
        {
            @{ Inputs = $key; VerifiedUtc = [datetime]::UtcNow.ToString('o') } |
                ConvertTo-Json | Out-File -LiteralPath $path -NoClobber
        }
    }
    if (!(Test-Path -LiteralPath $path -PathType Leaf) -or
        (Get-Content -LiteralPath $path -Raw | ConvertFrom-Json).Inputs -cne $key)
    {
        throw 'Missing producer preflight for these binaries and workload. Run -Prepare under shared access first.'
    }
    return $digest
}

function Invoke-PinnedRunner($Runner, $Label, $Root)
{
    $start = New-CleanStartInfo "$PSHOME/pwsh.exe"
    $start.WorkingDirectory = Split-Path -Parent $Runner
    foreach ($arg in '-NoProfile', '-NonInteractive', '-File', $Runner, '-Label', $Label, '-OutputRoot', $Root)
    {
        $start.ArgumentList.Add($arg)
    }
    $child = [Diagnostics.Process]::Start($start)
    try
    {
        $child.WaitForExit()
        if ($child.ExitCode) { throw "Original W0 runner exited with $($child.ExitCode)." }
    }
    finally { $child.Dispose() }
}

function Assert-PinnedConfig($RuntimeConfig)
{
    $config = Get-Content -LiteralPath $RuntimeConfig -Raw | ConvertFrom-Json -AsHashtable
    $properties = $config.runtimeOptions['configProperties']
    if ($properties -and @($properties.Keys | Where-Object { $_ -match '^System\.GC\.(HeapCount|HeapHardLimit|HeapAffinitize)' }).Count)
    {
        throw 'Pinned runtime configuration overrides heap defaults.'
    }
}

function Get-PinnedSettings($Directory, $RuntimeConfig)
{
    Assert-PinnedConfig $RuntimeConfig
    $version = $null
    foreach ($index in 1..5)
    {
        $output = Get-Content -LiteralPath (Join-Path $Directory ('run-{0:D2}/stdout.log' -f $index))
        if (!($output -match '^\s*GC Mode:\s+Server \(Interactive\)\s*$')) { throw 'Unverified pinned GC mode.' }
        $runtime = @($output -match '^\s*Runtime version:\s+\S+')
        if ($runtime.Count -ne 1 -or ($version -and $version -ne $runtime[0])) { throw 'Unverified pinned runtime.' }
        $version = $runtime[0]
        [ordered]@{
            Run = $index; Runtime = ($runtime[0] -split ':\s+')[1]; GC = 'Server'; Latency = 'Interactive'
            HeapOverrides = 'cleared'; ObservedHeapCount = $null; ObservedManagedLimitBytes = $null
        }
    }
}
