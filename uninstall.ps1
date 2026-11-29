# Removes the scheduled task and makes the headset audio endpoint visible again.
# Requires administrator rights.
#
# usage: right-click -> Run with PowerShell (as administrator)
#    or: powershell -ExecutionPolicy Bypass -File uninstall.ps1

$ErrorActionPreference = 'Continue'

$dir    = $PSScriptRoot
$hostPs = Join-Path $dir 'G5DockSwitch.ps1'
$legacy = Join-Path $dir 'G5DockSwitch.exe'

foreach ($t in @('HECATEDockAudioSwitch', 'G5DockAudioSwitch')) {
    Stop-ScheduledTask -TaskName $t -ErrorAction SilentlyContinue
    Unregister-ScheduledTask -TaskName $t -Confirm:$false -ErrorAction SilentlyContinue
}

Get-Process -Name G5DockSwitch -ErrorAction SilentlyContinue | Stop-Process -Force -ErrorAction SilentlyContinue
Get-CimInstance Win32_Process -Filter "Name = 'powershell.exe'" -ErrorAction SilentlyContinue |
    Where-Object { $_.CommandLine -and $_.CommandLine -match 'G5DockSwitch\.ps1' } |
    ForEach-Object { Stop-Process -Id $_.ProcessId -Force -ErrorAction SilentlyContinue }
Start-Sleep -Milliseconds 700

# let the tool itself make the endpoint visible again (it knows how to find it)
if (Test-Path -LiteralPath $hostPs) {
    & powershell -NoProfile -ExecutionPolicy Bypass -File $hostPs headset 2>&1 | Out-Null
    Start-Sleep -Seconds 2
    Remove-Item (Join-Path $dir 'override.txt') -ErrorAction SilentlyContinue
} elseif (Test-Path -LiteralPath $legacy) {
    & $legacy headset 2>&1 | Out-Null
    Start-Sleep -Seconds 1
    Remove-Item (Join-Path $dir 'override.txt') -ErrorAction SilentlyContinue
}

Write-Host ""
Write-Host "task removed : $(-not (Get-ScheduledTask -TaskName 'HECATEDockAudioSwitch' -ErrorAction SilentlyContinue))"
Write-Host "headset audio: set visible again"
Write-Host ""
Write-Host "You can delete this folder now if you also want the logs gone."
