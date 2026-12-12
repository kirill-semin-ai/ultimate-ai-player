#requires -Version 5.1
[CmdletBinding()]
param(
    [string]$PlayerRoot = 'F:\mpv-AnimeJaNai',
    [string]$Profile = 'CinemaBalanced',
    [string]$ColorMode,
    [string]$ConfirmSdrPath,
    [switch]$Apply
)
$ErrorActionPreference = 'Stop'
Import-Module (Join-Path $PSScriptRoot 'scripts/Config.psm1') -Force
Invoke-ProfileInstall -PlayerRoot $PlayerRoot -Profile $Profile -ColorMode $ColorMode -ConfirmSdrPath $ConfirmSdrPath -Apply:$Apply
