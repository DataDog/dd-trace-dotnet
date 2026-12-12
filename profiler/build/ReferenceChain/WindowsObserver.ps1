function Test-Interactive
{
    [ReferenceChain.WindowsHostObserver]::Interactive()
}

function Get-AwakeTicks { [ReferenceChain.WindowsHostObserver]::AwakeTicks() }

function Show-Notice($Text, $Action)
{
    if (!(Test-Interactive)) { return $false }
    Add-Type -AssemblyName System.Windows.Forms
    $form = [Windows.Forms.Form]::new()
    $Run.Form = $form
    $form.Text = 'Reference-chain benchmark'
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
        $button.Add_Click({ if (!$Run.Decision) { $Run.Decision = $this.Text } })
        $panel.Controls.Add($button)
        $Run.Buttons[$role] = $button
    }
    $form.AcceptButton = $Run.Buttons.Defer
    $form.CancelButton = $Run.Buttons.Cancel
    $form.ActiveControl = $Run.Buttons.Defer
    $form.Show()
    $form.Activate()
    [Windows.Forms.Application]::DoEvents()
    return $form.Visible -and $form.ContainsFocus -and (Test-Interactive)
}

function Read-Decision
{
    [Windows.Forms.Application]::DoEvents()
    if (!$Run.Form.Visible) { return 'dismissed' }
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
    if (Test-Interactive)
    {
        # Timed, informational only. Its return value can never grant permission.
        $null = (New-Object -ComObject WScript.Shell).Popup($Message, 10, 'Reference-chain benchmark', 0x40040)
    }
}

function New-Observer
{
    $Run.Job = [ReferenceChain.WindowsJob]::new($Run.Id)
    $Run.Observer = [ReferenceChain.WindowsHostObserver]::new()
    $Run.Pages = [Diagnostics.PerformanceCounter]::new('Memory', 'Pages Input/sec')
    $Run.Frequency = [Diagnostics.PerformanceCounter]::new('Processor Information', '% Processor Performance', '_Total')
    $Run.Limit = [Diagnostics.PerformanceCounter]::new('Processor Information', '% Performance Limit', '_Total')
    $null = $Run.Observer.ActivityChanged()
}

function Read-Sensors
{
    $sensor = [ReferenceChain.WindowsHostObserver]::Sample()
    $job = $Run.Job.Read()
    $limit = try { $Run.Limit.NextValue() } catch { $null }
    @{
        Total = $sensor.Total; Busy = $sensor.Busy
        AC = $sensor.AC; Plan = $sensor.Plan; FreeMiB = $sensor.FreeMiB
        Activity = $Run.Observer.ActivityChanged(); Pages = $Run.Pages.NextValue()
        Frequency = $Run.Frequency.NextValue(); Limit = $limit
        Cpu = $job.Cpu; Active = $job.Active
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

function Get-VariantExitCode
{
    $Run.Job.ExitCode()
}

function Stop-Observer
{
    if ($Run.Job) { $Run.Job.Dispose() }
    foreach ($counter in $Run.Pages, $Run.Frequency, $Run.Limit)
    {
        if ($counter) { $counter.Dispose() }
    }
}
