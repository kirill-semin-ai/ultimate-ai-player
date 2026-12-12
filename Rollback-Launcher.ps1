#requires -Version 7.4
[CmdletBinding()]
param(
    [string]$InstallRoot = (Join-Path ([Environment]::GetFolderPath('LocalApplicationData')) 'Programs/UltimateAIPlayer'),
    [switch]$Apply,
    [switch]$RemoveBrowser
)
$ErrorActionPreference = 'Stop'
$module = Join-Path $PSScriptRoot 'launcher/Installer/Launcher.Install.psm1'
if ($IsWindows) {
    foreach ($script in @($PSCommandPath, $module)) {
        $zone = Get-Item -LiteralPath $script -Stream Zone.Identifier -ErrorAction SilentlyContinue
        if ($zone -and ($zone.Length -gt 4096 -or
            (Get-Content -LiteralPath $script -Stream Zone.Identifier -Raw) -match '(?m)^\s*ZoneId\s*=\s*[34]\s*$')) {
            throw '[UAI-INSTALL-ZONE] Сверьте SHA-256 ZIP, снимите метку с проверенного ZIP и распакуйте его в новую папку.'
        }
    }
}
Import-Module $module -Force
Invoke-LauncherRollback -InstallRoot $InstallRoot -Apply:$Apply
$browser = Join-Path $PSScriptRoot 'browser/Register-BrowserHost.ps1'
$app = Join-Path $InstallRoot 'app'
if ($IsWindows -and $Apply -and (Test-Path -LiteralPath $browser) -and
    ($RemoveBrowser -or !(Test-Path -LiteralPath (Join-Path $app 'UltimateAIPlayer.BrowserHost.exe')))) {
    & $browser -InstalledApp $app -Remove
}
