# Registers the logon scheduled task that runs the daemon through wscript.exe (no console window).
# Requires administrator rights (scheduled task registration).
#
# usage: right-click -> Run with PowerShell (as administrator)
#    or: powershell -ExecutionPolicy Bypass -File install.ps1

$ErrorActionPreference = 'Stop'

$task = 'HECATEDockAudioSwitch'
$dir  = $PSScriptRoot
$vbs  = Join-Path $dir 'G5DockSwitch.vbs'
$ps1  = Join-Path $dir 'G5DockSwitch.ps1'
$cs   = Join-Path $dir 'G5DockSwitch.cs'

foreach ($f in @($vbs, $ps1, $cs)) {
    if (-not (Test-Path -LiteralPath $f)) {
        throw "missing $(Split-Path -Leaf $f) next to this script - extract the whole release zip into one folder."
    }
}

$wscript = Join-Path $env:SystemRoot 'System32\wscript.exe'
if (-not (Test-Path -LiteralPath $wscript)) { throw "wscript.exe not found" }

# stop and remove any previous instance (also the old task name used by early builds)
foreach ($t in @($task, 'HECATEDockAudioSwitch')) {
    Stop-ScheduledTask -TaskName $t -ErrorAction SilentlyContinue
    Unregister-ScheduledTask -TaskName $t -Confirm:$false -ErrorAction SilentlyContinue
}
Start-Sleep -Milliseconds 500

# stop a daemon left running from an earlier install (exe build or script build)
Get-Process -Name 'G5DockSwitch' -ErrorAction SilentlyContinue | Stop-Process -Force -ErrorAction SilentlyContinue
Get-CimInstance Win32_Process -Filter "Name = 'powershell.exe'" -ErrorAction SilentlyContinue |
    Where-Object { $_.CommandLine -and $_.CommandLine -match 'G5DockSwitch\.ps1' } |
    ForEach-Object { Stop-Process -Id $_.ProcessId -Force -ErrorAction SilentlyContinue }
Start-Sleep -Milliseconds 700

$action    = New-ScheduledTaskAction -Execute $wscript -Argument ('"' + $vbs + '"') -WorkingDirectory $dir
$trigger   = New-ScheduledTaskTrigger -AtLogOn -User "$env:USERDOMAIN\$env:USERNAME"
$settings  = New-ScheduledTaskSettingsSet -AllowStartIfOnBatteries -DontStopIfGoingOnBatteries -ExecutionTimeLimit ([TimeSpan]::Zero) -StartWhenAvailable -MultipleInstances IgnoreNew
$principal = New-ScheduledTaskPrincipal -UserId "$env:USERDOMAIN\$env:USERNAME" -LogonType Interactive -RunLevel Limited

Register-ScheduledTask -TaskName $task -Action $action -Trigger $trigger -Settings $settings -Principal $principal -Force | Out-Null
Start-Sleep -Milliseconds 500
Start-ScheduledTask -TaskName $task
Start-Sleep -Seconds 3

$info = Get-ScheduledTask -TaskName $task

# Start Menu shortcuts with global hotkeys (silent: they run a .vbs through wscript.exe)
$switchVbs = Join-Path $dir 'switch.vbs'
if (Test-Path -LiteralPath $switchVbs) {
    $menu = Join-Path $env:APPDATA 'Microsoft\Windows\Start Menu\Programs\G5 音频切换'
    if (-not (Test-Path -LiteralPath $menu)) { New-Item -ItemType Directory -Force -Path $menu | Out-Null }
    $shell = New-Object -ComObject WScript.Shell
    $pairs = @(
        @{ Name = '切到耳机'; Arg = 'inuse';  Key = 'Ctrl+Alt+1'; Desc = '把播放设备强制切到耳机（直到下一次收放底座）' },
        @{ Name = '切到外放'; Arg = 'docked'; Key = 'Ctrl+Alt+2'; Desc = '把播放设备强制切回扬声器（直到下一次收放底座）' }
    )
    foreach ($p in $pairs) {
        $lnk = $shell.CreateShortcut((Join-Path $menu ($p.Name + '.lnk')))
        $lnk.TargetPath       = $wscript
        $lnk.Arguments        = '"' + $switchVbs + '" ' + $p.Arg
        $lnk.WorkingDirectory = $dir
        $lnk.WindowStyle      = 7
        $lnk.Description      = $p.Desc
        $lnk.Hotkey           = $p.Key
        $lnk.Save()
    }
    Write-Host "shortcuts: $menu  (Ctrl+Alt+1 耳机 / Ctrl+Alt+2 外放)"
}

Write-Host ""
Write-Host "task     : $($info.TaskName)"
Write-Host "state    : $($info.State)"
Write-Host "action   : $($info.Actions[0].Execute) $($info.Actions[0].Arguments)"
Write-Host "log file : $(Join-Path $dir 'g5-switch.log')"
Write-Host ""
Write-Host "The daemon needs ~6 seconds to warm up (C# is compiled in memory at startup)."
Write-Host "Then pick the headset up and put it back once, and check the log for 'state:' lines."
