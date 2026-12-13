#requires -Version 7.4
[CmdletBinding()]
param(
    [Parameter(Mandatory)][string]$Version,
    [string]$OutputDir = (Join-Path $PSScriptRoot 'launcher/artifacts'),
    [string]$DotnetPath = 'dotnet'
)
$ErrorActionPreference = 'Stop'
$OutputDir = [IO.Path]::GetFullPath($OutputDir)
$name = "Ultimate-AI-Player-$Version"
$payload = Join-Path $OutputDir "$name-win-x64.zip"
$digest = (Get-FileHash -LiteralPath $payload -Algorithm SHA256).Hash.ToLowerInvariant()
$temp = [IO.Directory]::CreateTempSubdirectory('uai-setup-build-').FullName
try {
    $project = Join-Path $PSScriptRoot 'launcher/Setup/UltimateAIPlayer.Setup.csproj'
    $publish = Join-Path $temp 'publish'
    & $DotnetPath publish $project -c Release -r win-x64 --self-contained true -o $publish `
        "-p:Version=$Version" "-p:SetupPayloadSHA256=$digest" -p:PublishSingleFile=true `
        -p:IncludeNativeLibrariesForSelfExtract=true -p:ContinuousIntegrationBuild=true -p:DebugType=None -p:DebugSymbols=false
    if ($LASTEXITCODE -ne 0) { throw 'Windows GUI Setup build failed.' }
    $bundle = Join-Path $temp "$name-setup"
    $null = [IO.Directory]::CreateDirectory($bundle)
    Copy-Item -LiteralPath (Join-Path $publish 'UltimateAIPlayer.Setup.exe'), $payload, (Join-Path $PSScriptRoot 'LICENSE') -Destination $bundle
    foreach ($file in @('УСТАНОВКА.txt','INSTALL.txt','THIRD_PARTY_NOTICES.md')) {
        Copy-Item -LiteralPath (Join-Path $PSScriptRoot $file) -Destination $bundle
    }
    $package = Join-Path $temp 'setup.zip'
    [IO.Compression.ZipFile]::CreateFromDirectory($bundle, $package, [IO.Compression.CompressionLevel]::Optimal, $true)
    $archive = Join-Path $OutputDir "$name-setup-win-x64.zip"
    [IO.File]::Move($package, $archive, $true)
    $catalog = Join-Path $OutputDir 'SHA256SUMS.txt'
    $lines = @(Get-Content -LiteralPath $catalog | Where-Object { $_ -notlike "*  $name-setup-win-x64.zip" })
    $lines += "$((Get-FileHash -LiteralPath $archive).Hash.ToLowerInvariant())  $name-setup-win-x64.zip"
    [IO.File]::WriteAllLines($catalog, [string[]]$lines)
    "GUI setup ZIP: $archive"
}
finally { Remove-Item -LiteralPath $temp -Recurse -Force }
