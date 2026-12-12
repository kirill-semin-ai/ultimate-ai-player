#requires -Version 7.4
[CmdletBinding()]
param([Parameter(Mandatory)] [string]$OutputDirectory)

$ErrorActionPreference = 'Stop'
$output = [IO.Directory]::CreateDirectory($OutputDirectory).FullName
foreach ($browser in @('chromium', 'firefox')) {
    $manifest = Join-Path $PSScriptRoot "$browser/manifest.json"
    $version = (Get-Content -LiteralPath $manifest -Raw | ConvertFrom-Json).version
    $archive = Join-Path $output "Ultimate-AI-Player-$version-$browser-extension.zip"
    $files = @($manifest, (Join-Path $PSScriptRoot 'background.js'), (Join-Path $PSScriptRoot '../LICENSE'))
    Compress-Archive -LiteralPath $files -DestinationPath $archive -Force
}
