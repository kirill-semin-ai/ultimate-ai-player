#requires -Version 5.1
[CmdletBinding()]
param(
    [string]$PlayerRoot = 'F:\mpv-AnimeJaNai',
    [string]$Id,
    [switch]$Apply
)
$ErrorActionPreference = 'Stop'
Import-Module (Join-Path $PSScriptRoot 'scripts/Config.psm1') -Force
Invoke-ProfileRollback -PlayerRoot $PlayerRoot -Id $Id -Apply:$Apply
