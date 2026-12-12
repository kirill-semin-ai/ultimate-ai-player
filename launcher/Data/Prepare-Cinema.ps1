#requires -Version 7.4
[CmdletBinding()]
param(
    [Parameter(Mandatory)][string]$PlayerRoot,
    [Parameter(Mandatory)][string]$SessionRoot
)
$ErrorActionPreference = 'Stop'
$ProgressPreference = 'SilentlyContinue'
try {
    $baseline = Import-Module (Join-Path $PSScriptRoot 'Baseline/scripts/Config.psm1') -Force -PassThru
    $plan = Get-PlayerProfilePlan -PlayerRoot $PlayerRoot -Profile CinemaBalanced -Staging
    & $baseline { param($Text) Assert-CinemaBackend $Text } $plan.AnimeText
    $destination = Join-Path $SessionRoot 'animejanai.conf'
    $file = [IO.File]::Open($destination, [IO.FileMode]::CreateNew, [IO.FileAccess]::Write)
    try { $file.Write($plan.Bytes['animejanai.conf']) }
    finally { $file.Dispose() }
    [Console]::Out.WriteLine($plan.Slot)
}
catch [System.Management.Automation.PSSecurityException] {
    [Console]::Error.WriteLine('PREPARE_CINEMA_POLICY')
    exit 1
}
catch [System.UnauthorizedAccessException] {
    [Console]::Error.WriteLine('PREPARE_CINEMA_ACCESS')
    exit 1
}
catch {
    [Console]::Error.WriteLine('PREPARE_CINEMA_VALIDATION')
    exit 1
}
