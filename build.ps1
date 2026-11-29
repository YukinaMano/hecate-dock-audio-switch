<#
    Validates the source and builds the release package.

    There is no compiled .exe any more: the daemon runs as G5DockSwitch.ps1, which
    compiles src\G5DockSwitch.cs into memory with Add-Type at startup. That keeps
    Windows Smart App Control happy (it blocks unsigned, low-reputation .exe files
    but not PowerShell scripts).

    usage:  powershell -ExecutionPolicy Bypass -File build.ps1
#>
$ErrorActionPreference = 'Stop'

$root = $PSScriptRoot
$src  = Join-Path $root 'src'
$cs   = Join-Path $src 'G5DockSwitch.cs'

if (-not (Test-Path -LiteralPath $cs)) { throw "source not found: $cs" }

Write-Host 'compiling src\G5DockSwitch.cs in memory ...'
$sw = [Diagnostics.Stopwatch]::StartNew()
Add-Type -TypeDefinition (Get-Content -LiteralPath $cs -Raw -Encoding UTF8) -ErrorAction Stop
$sw.Stop()
Write-Host ("ok, {0:N0} ms" -f $sw.Elapsed.TotalMilliseconds)

# syntax check the script host and the helper scripts
foreach ($name in 'G5DockSwitch.ps1', 'switch.ps1', 'install.ps1', 'uninstall.ps1') {
    $path = Join-Path $src $name
    if (-not (Test-Path -LiteralPath $path)) { $path = Join-Path $root $name }
    if (-not (Test-Path -LiteralPath $path)) { throw "missing $name" }
    $errors = $null
    [void][System.Management.Automation.Language.Parser]::ParseFile($path, [ref]$null, [ref]$errors)
    if ($errors -and $errors.Count -gt 0) {
        $errors | ForEach-Object { Write-Host ("{0}:{1}: {2}" -f $name, $_.Extent.StartLineNumber, $_.Message) }
        throw "syntax error in $name"
    }
}
Write-Host 'script syntax ok'
Write-Host ''
Write-Host 'package : copy the whole folder to the target machine (see README)'
