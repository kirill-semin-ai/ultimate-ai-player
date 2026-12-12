#requires -Version 7.4
[CmdletBinding()]
param(
    [string]$PlayerRoot = 'F:\mpv-AnimeJaNai',
    [ValidateSet('CinemaBalanced')][string]$Profile = 'CinemaBalanced',
    [Parameter(Mandatory)][string]$VideoPath
)
$ErrorActionPreference = 'Stop'
Import-Module (Join-Path $PSScriptRoot 'scripts/Config.psm1') -Force
Invoke-CinemaPlayback -PlayerRoot $PlayerRoot -Profile $Profile -VideoPath $VideoPath
