# Manual override used by the desktop / Start Menu hotkeys.
# Writes override.txt; the running daemon applies it within about a second and keeps it
# until the next dock event clears it. No C# compilation here, so this is instant.

param(
    [Parameter(Position = 0)]
    [ValidateSet('inuse', 'docked')]
    [string] $State = 'inuse'
)

$root = $PSScriptRoot
if (-not $root) { $root = Split-Path -Parent $MyInvocation.MyCommand.Path }

# installed layout keeps the runtime files one level up from scripts\
$candidates = @(
    $root,
    (Split-Path -Parent $root),
    (Join-Path $env:LOCALAPPDATA 'HECATE-DockSwitch')
)

$target = $null
foreach ($c in $candidates) {
    if ($c -and (Test-Path -LiteralPath (Join-Path $c 'G5DockSwitch.ps1'))) { $target = $c; break }
}
if (-not $target) {
    $target = Join-Path $env:LOCALAPPDATA 'HECATE-DockSwitch'
}

$override = Join-Path $target 'override.txt'
Set-Content -LiteralPath $override -Value $State -Encoding ASCII -NoNewline
