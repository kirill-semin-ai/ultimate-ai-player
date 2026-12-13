#requires -Version 7.4
[CmdletBinding()]
param(
    [string]$PackageRoot = $PSScriptRoot,
    [string]$InstallRoot = (Join-Path ([Environment]::GetFolderPath('LocalApplicationData')) 'Programs/UltimateAIPlayer'),
    [switch]$Apply,
    [switch]$RegisterBrowser,
    [switch]$RecoverInterrupted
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
Invoke-LauncherInstall -PackageRoot $PackageRoot -InstallRoot $InstallRoot -Apply:$Apply -RecoverInterrupted:$RecoverInterrupted
if ($RegisterBrowser) {
    if ($Apply) {
        & (Join-Path $PSScriptRoot 'browser/Register-BrowserHost.ps1') -InstalledApp (Join-Path $InstallRoot 'app')
    } else { 'Dry Run. Будет зарегистрирован Native Messaging Host пользователя.' }
}
