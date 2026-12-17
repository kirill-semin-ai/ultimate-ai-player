#requires -Version 7.4
[CmdletBinding()]
param([Parameter(Mandatory)] [string]$OutputDirectory)

$ErrorActionPreference = 'Stop'
$output = [IO.Directory]::CreateDirectory($OutputDirectory).FullName
foreach ($browser in @('chromium', 'firefox')) {
    $manifest = Join-Path $PSScriptRoot "$browser/manifest.json"
    $version = (Get-Content -LiteralPath $manifest -Raw | ConvertFrom-Json).version
    $archive = Join-Path $output "Ultimate-AI-Player-$version-$browser-extension.zip"
    $files = @($manifest, (Join-Path $PSScriptRoot '../LICENSE'))
    foreach ($file in 'public-link.js','handoff.js','background.js','popup.html','popup.css','popup.js','inspect-videos.js','frame-scope.js') {
        $files += Join-Path $PSScriptRoot $file
    }
    Compress-Archive -LiteralPath $files -DestinationPath $archive -Force
}
