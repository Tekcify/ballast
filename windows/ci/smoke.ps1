param([Parameter(Mandatory)][string]$Exe)

$ErrorActionPreference = 'Stop'
Add-Type -AssemblyName UIAutomationClient, UIAutomationTypes, System.Windows.Forms, System.Drawing

$downloads = Join-Path $env:RUNNER_TEMP 'Downloads'
$shots = Join-Path (Get-Location) 'shots'
New-Item -ItemType Directory -Force $downloads, $shots | Out-Null
$downloaded = Join-Path $downloads 'Ballast-windows-x64.exe'
Copy-Item $Exe $downloaded -Force

$folder = Join-Path $env:LOCALAPPDATA 'Programs\Ballast'
$installed = Join-Path $folder 'Ballast.exe'
$crash = Join-Path $env:LOCALAPPDATA 'Ballast\crash.log'
$uninstallKey = 'HKCU:\Software\Microsoft\Windows\CurrentVersion\Uninstall\Ballast'
$startMenu = Join-Path ([Environment]::GetFolderPath('Programs')) 'Ballast.lnk'
$desktop = Join-Path ([Environment]::GetFolderPath('DesktopDirectory')) 'Ballast.lnk'

function Check($name, $ok) {
    if (-not $ok) {
        if (Test-Path $crash) { Get-Content $crash }
        throw "FAILED: $name"
    }
    Write-Host "ok: $name"
}

function Wait-Until($seconds, [scriptblock]$test) {
    $end = (Get-Date).AddSeconds($seconds)
    while ((Get-Date) -lt $end) {
        $value = & $test
        if ($value) { return $value }
        Start-Sleep -Milliseconds 500
    }
    return $null
}

function Shot($name) {
    $bounds = [System.Windows.Forms.Screen]::PrimaryScreen.Bounds
    $bitmap = New-Object System.Drawing.Bitmap $bounds.Width, $bounds.Height
    $graphics = [System.Drawing.Graphics]::FromImage($bitmap)
    try { $graphics.CopyFromScreen($bounds.Location, [System.Drawing.Point]::Empty, $bounds.Size) } catch { Write-Host "no screen capture: $_" }
    $bitmap.Save((Join-Path $shots "$name.png"))
    $graphics.Dispose(); $bitmap.Dispose()
}

function Installed-Process {
    Get-Process Ballast -ErrorAction SilentlyContinue | Where-Object { $_.Path -eq $installed }
}

Remove-Item $crash -ErrorAction SilentlyContinue

$setup = Start-Process $downloaded -PassThru
$root = [System.Windows.Automation.AutomationElement]::RootElement
$window = Wait-Until 60 {
    $byName = New-Object System.Windows.Automation.PropertyCondition ([System.Windows.Automation.AutomationElement]::NameProperty), 'Ballast setup'
    $root.FindFirst([System.Windows.Automation.TreeScope]::Children, $byName)
}
Check 'double-clicking the download shows the setup window' $window
Start-Sleep 2
Shot 'setup'
$byButton = New-Object System.Windows.Automation.PropertyCondition ([System.Windows.Automation.AutomationElement]::NameProperty), 'Install'
$button = $window.FindFirst([System.Windows.Automation.TreeScope]::Descendants, $byButton)
Check 'setup has an Install button' $button
$button.GetCurrentPattern([System.Windows.Automation.InvokePattern]::Pattern).Invoke()

Check 'installed copy starts' (Wait-Until 60 { Installed-Process })
Check 'setup copy exits' (Wait-Until 30 { $setup.HasExited })
Check 'exe is in the user programs folder' (Test-Path $installed)
Check 'Start menu shortcut' (Test-Path $startMenu)
Check 'desktop shortcut' (Test-Path $desktop)
Check 'listed in installed apps' (Test-Path $uninstallKey)
Start-Sleep 25
Shot 'running'
Check 'still running after 25 seconds' (Installed-Process)
Check 'starts at sign in' ((Get-ItemProperty 'HKCU:\Software\Microsoft\Windows\CurrentVersion\Run').Ballast -like "*$installed*")
Check 'no crash log' (-not (Test-Path $crash))

$again = Start-Process $downloaded -PassThru
Check 'running the download again hands over and exits' (Wait-Until 30 { $again.HasExited })
# The copy that handed over can linger a moment after it reports exiting.
Check 'only one copy runs' (Wait-Until 10 { @(Get-Process Ballast* -ErrorAction SilentlyContinue).Count -eq 1 })
Start-Sleep 3
Shot 'reopened'

$remove = Start-Process $installed -ArgumentList '--uninstall', '--quiet' -PassThru
Check 'uninstaller finishes' (Wait-Until 60 { $remove.HasExited })
Check 'files removed' (Wait-Until 30 { -not (Test-Path $folder) })
Check 'no shortcuts left' (-not (Test-Path $startMenu) -and -not (Test-Path $desktop))
Check 'removed from installed apps' (-not (Test-Path $uninstallKey))
Check 'no crash log after uninstall' (-not (Test-Path $crash))

$portable = Start-Process $downloaded -ArgumentList '--portable' -PassThru
Start-Sleep 20
Shot 'portable'
Check 'portable run stays up' (-not $portable.HasExited)
Check 'no crash log from portable run' (-not (Test-Path $crash))
Stop-Process -Id $portable.Id -Force
