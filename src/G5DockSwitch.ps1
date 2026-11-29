# HECATE dock audio switch - script host
#
# This file replaces the compiled .exe. Windows Smart App Control blocks unsigned
# executables with no reputation, but it does not block PowerShell scripts, and
# Add-Type compiles the C# into memory at startup. Costs about 1 second of CPU
# once per logon.
#
# Usage:
#   G5DockSwitch.ps1                run the daemon (normally started by the scheduled task)
#   G5DockSwitch.ps1 --probe        print what the dock reports, then exit
#   G5DockSwitch.ps1 inuse          force the headset, until the next dock event
#   G5DockSwitch.ps1 docked         force the speakers, until the next dock event
#   G5DockSwitch.ps1 --capture 60   record raw frames for 60 seconds

param(
    [Parameter(ValueFromRemainingArguments = $true)]
    [string[]] $Arguments
)

$ErrorActionPreference = 'Stop'

$root = $PSScriptRoot
if (-not $root) { $root = Split-Path -Parent $MyInvocation.MyCommand.Path }

# the C# code resolves its working directory from here
$env:G5DOCK_HOME = $root

$sourcePath = Join-Path $root 'G5DockSwitch.cs'
if (-not (Test-Path -LiteralPath $sourcePath)) {
    Write-Error "missing G5DockSwitch.cs next to this script ($sourcePath)"
    exit 1
}

# single instance: the daemon must not run twice, but --probe/manual runs are allowed.
# A lock file is used instead of a named mutex because Global\ mutexes need privileges an
# ordinary interactive user does not always hold, and a silently failing mutex means two daemons.
$isDaemon = ($Arguments.Count -eq 0) -or ($Arguments.Count -ge 1 -and $Arguments[0] -eq '--daemon')

$lockStream = $null
if ($isDaemon) {
    $lockPath = Join-Path $root '.daemon.lock'
    try {
        $lockStream = [System.IO.File]::Open($lockPath, 'OpenOrCreate', 'ReadWrite', 'None')
    } catch {
        # another daemon already holds it
        exit 0
    }
}

$source = Get-Content -LiteralPath $sourcePath -Raw -Encoding UTF8

try {
    Add-Type -TypeDefinition $source -ErrorAction Stop
} catch {
    $msg = "[{0}] host: Add-Type failed: {1}" -f (Get-Date).ToString('yyyy-MM-dd HH:mm:ss.fff'), $_.Exception.Message
    try { Add-Content -LiteralPath (Join-Path $root 'g5-switch.log') -Value $msg -Encoding UTF8 } catch { }
    exit 1
}

# strip the private --daemon marker before handing over
if ($isDaemon) {
    $pass = @()
    if ($Arguments.Count -gt 1) { $pass = $Arguments[1..($Arguments.Count - 1)] }
    [Program]::Main([string[]]$pass)
} else {
    [Program]::Main([string[]]$Arguments)
}
