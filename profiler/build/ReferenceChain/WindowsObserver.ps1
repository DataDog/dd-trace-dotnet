$NoticeTitle = 'Reference-chain benchmark'

function Assert-HostProcessorCount([uint32] $Count)
{
    # GetSystemTimes covers only the caller's group above 64; zero is a failed query.
    if ($Count -eq 0 -or $Count -gt 64) { throw 'Requires a host with 1 to 64 active logical processors.' }
}

function Test-Interactive
{
    [ReferenceChain.WindowsHostObserver]::Interactive()
}

function Get-AwakeTicks { [ReferenceChain.WindowsHostObserver]::AwakeTicks() }

function Test-NoticeDelivery($Form)
{
    # Windows can deny foreground focus even when the topmost notice is visible.
    return $Form.Visible -and (Test-Interactive)
}

function Show-Notice($Text, $Action)
{
    if (!(Test-Interactive)) { return $false }
    Add-Type -AssemblyName System.Windows.Forms
    $form = [Windows.Forms.Form]::new()
    $Run.Form = $form
    $form.Text = $NoticeTitle
    $form.StartPosition = 'CenterScreen'
    $form.TopMost = $true
    $form.MaximizeBox = $false
    $form.MinimizeBox = $false
    $form.AutoSize = $true
    $form.AutoSizeMode = 'GrowAndShrink'
    $panel = [Windows.Forms.FlowLayoutPanel]::new()
    $panel.FlowDirection = 'TopDown'
    $panel.AutoSize = $true
    $panel.WrapContents = $false
    $panel.Padding = [Windows.Forms.Padding]::new(15)
    $form.Controls.Add($panel)
    $label = [Windows.Forms.Label]::new()
    $label.AutoSize = $true
    $label.Text = $Text
    $panel.Controls.Add($label)
    $Run.Label = $label
    $Run.Buttons = @{}
    foreach ($role in 'Defer', 'Approve', 'Cancel')
    {
        $button = [Windows.Forms.Button]::new()
        $button.AutoSize = $true
        $button.Text = if ($role -eq 'Approve') { $Action } else { $role }
        $button.Add_Click({ Set-Decision $this.Text })
        $panel.Controls.Add($button)
        $Run.Buttons[$role] = $button
    }
    $form.AcceptButton = $Run.Buttons.Defer
    $form.CancelButton = $Run.Buttons.Cancel
    $form.ActiveControl = $Run.Buttons.Defer
    $form.Add_FormClosing({ Set-Decision 'dismissed' })
    $form.Show()
    $form.Activate()
    [Windows.Forms.Application]::DoEvents()
    return Test-NoticeDelivery $form
}

function Read-Decision
{
    [Windows.Forms.Application]::DoEvents()
    if (!$Run.Form.Visible) { Set-Decision 'dismissed' }
    return $Run.Decision
}

function Set-Notice($Text)
{
    $Run.Label.Text = "$Text`nClose or Cancel to stop the entire block."
    $Run.Form.AcceptButton = $null
    $Run.Buttons.Defer.Visible = $false
    $Run.Buttons.Approve.Visible = $false
}

function Close-Notice
{
    if ($Run.Form) { $Run.Form.Dispose(); $Run.Form = $null }
}

function Send-Release($Message)
{
    if (!(Test-Interactive)) { return 'unavailable' }
    # Timed, informational only. Its return value can never grant permission.
    $null = (New-Object -ComObject WScript.Shell).Popup($Message, 10, $NoticeTitle, 0x40040)
    return 'sent'
}

function New-ProcessorCounter($Name)
{
    [Diagnostics.PerformanceCounter]::new('Processor Information', $Name, '_Total')
}

function Initialize-ProcessorCounters
{
    $Run.Frequency = New-ProcessorCounter '% Processor Performance'
    # Some Windows hosts omit the optional throttling counter entirely.
    $Run.Limit = try { New-ProcessorCounter '% Performance Limit' } catch { $null }
}

function Read-PerformanceLimit
{
    if ($null -ne $Run.Limit)
    {
        try { $Run.Limit.NextValue() } catch { $null }
    }
}

function New-Observer
{
    $Run.Job = [ReferenceChain.WindowsJob]::new($Run.Id)
    $Run.Observer = [ReferenceChain.WindowsHostObserver]::new()
    $Run.Pages = [Diagnostics.PerformanceCounter]::new('Memory', 'Pages Input/sec')
    Initialize-ProcessorCounters
    $null = $Run.Observer.ActivityChanged()
}

function Read-Sensors
{
    $sensor = [ReferenceChain.WindowsHostObserver]::Sample($Run.Job)
    @{
        CpuStartTick = $sensor.CpuStartTick; CpuEndTick = $sensor.CpuEndTick
        Total = $sensor.Total; Busy = $sensor.Busy
        AC = $sensor.AC; Plan = $sensor.Plan; FreeMiB = $sensor.FreeMiB
        Activity = $Run.Observer.ActivityChanged(); Pages = $Run.Pages.NextValue()
        Frequency = $Run.Frequency.NextValue(); Limit = Read-PerformanceLimit
        CpuBefore = $sensor.CpuBefore; CpuAfter = $sensor.CpuAfter; Active = $sensor.Active
    }
}

function Start-Variant($Variant, $Label)
{
    $Run.Job.Start((Join-Path $PSHOME 'pwsh.exe'), @(
        '-NoProfile', '-NonInteractive', '-File', $Plan.Driver,
        '-Variant', $Variant, '-Label', $Label, '-BlockId', $Run.Id,
        '-BinaryPath', $Plan.Binaries[$Variant], '-Workload', $Plan.Workload,
        '-Scale', $Plan.Scale, '-Profile', $Plan.Profile, '-Seed', $Plan.Seed,
        '-DurationSeconds', $Plan.DurationSeconds, '-WarmupSeconds', $Plan.WarmupSeconds
    ), $PWD.ProviderPath)
}

function Test-DriverRunning
{
    return !$Run.Job.WaitForRoot(0)
}

function Get-VariantExitCode
{
    $Run.Job.ExitCode()
}

function Get-VariantLifetime
{
    $Run.Job.RootLifetime()
}
