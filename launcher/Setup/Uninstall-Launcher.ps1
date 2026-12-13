#requires -Version 7.4
param([Parameter(Mandatory)][string]$InstallRoot, [switch]$Apply)

$ErrorActionPreference = 'Stop'
if (!$Apply) { throw 'An explicit uninstall is required.' }
Import-Module (Join-Path $PSScriptRoot 'launcher/Installer/Launcher.Install.psm1') -Force
$app = Join-Path $InstallRoot 'app'
while (Test-Path -LiteralPath $app) {
    $previous = @(Get-ChildItem -LiteralPath (Join-Path $InstallRoot 'transactions') -Directory |
        Where-Object { (Test-Path -LiteralPath (Join-Path $_.FullName 'journal.json')) -and
            !(Test-Path -LiteralPath (Join-Path $_.FullName 'restored')) }).Count
    if ($previous -eq 0) { throw 'No verified installation transaction remains.' }
    Invoke-LauncherRollback -InstallRoot $InstallRoot -Apply
    $remaining = @(Get-ChildItem -LiteralPath (Join-Path $InstallRoot 'transactions') -Directory |
        Where-Object { (Test-Path -LiteralPath (Join-Path $_.FullName 'journal.json')) -and
            !(Test-Path -LiteralPath (Join-Path $_.FullName 'restored')) }).Count
    if ($remaining -ge $previous) { throw 'The installation transaction did not complete.' }
}
