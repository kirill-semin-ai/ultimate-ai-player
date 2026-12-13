#requires -Version 7.4
[CmdletBinding()]
param(
    [Parameter(Mandatory)]
    [ValidatePattern('^(?:0|[1-9][0-9]{0,3})\.(?:0|[1-9][0-9]{0,3})\.(?:0|[1-9][0-9]{0,3})(?:-test\.[1-9][0-9]{0,5})?$')]
    [string]$Version,
    [string]$OutputDir = (Join-Path $PSScriptRoot 'launcher/artifacts'),
    [string]$DotnetPath = 'dotnet'
)
$ErrorActionPreference = 'Stop'
$OutputDir = [IO.Path]::GetFullPath($OutputDir)
$name = "Ultimate-AI-Player-$Version"
$payload = Join-Path $OutputDir "$name-win-x64.zip"
$assetName = "$name-Setup-win-x64.exe"
$catalog = Join-Path $OutputDir 'SHA256SUMS.txt'
$temp = Join-Path $OutputDir ('setup-' + [Guid]::NewGuid().ToString('N'))
$null = [IO.Directory]::CreateDirectory($temp)
try {
    $embedded = Join-Path $temp 'payload.zip'
    [IO.File]::Copy($payload, $embedded)
    $size = (Get-Item -LiteralPath $embedded).Length
    if ($size -le 0 -or $size -gt 160MB) { throw 'The embedded launcher ZIP has an unexpected size.' }
    $digest = (Get-FileHash -LiteralPath $embedded -Algorithm SHA256).Hash.ToLowerInvariant()
    $project = Join-Path $PSScriptRoot 'launcher/Setup/UltimateAIPlayer.Setup.csproj'
    $publish = Join-Path $temp 'publish'
    & $DotnetPath publish $project -c Release -r win-x64 --self-contained true -o $publish `
        "-p:Version=$Version" "-p:SetupPayloadPath=$embedded" "-p:SetupPayloadSHA256=$digest" -p:PublishSingleFile=true `
        -p:EnableCompressionInSingleFile=false `
        -p:IncludeNativeLibrariesForSelfExtract=true -p:ContinuousIntegrationBuild=true -p:DebugType=None -p:DebugSymbols=false
    if ($LASTEXITCODE -ne 0) { throw 'Windows GUI Setup build failed.' }
    $originalDigest = (Get-FileHash -LiteralPath $payload -Algorithm SHA256).Hash
    if ($originalDigest -ine $digest) {
        throw 'The updater ZIP changed while the installer was being built. Rebuild the package.'
    }
    $installer = Join-Path $publish 'UltimateAIPlayer.Setup.exe'
    $asset = Join-Path $OutputDir $assetName
    $lines = @(Get-Content -LiteralPath $catalog | Where-Object { $_ -notlike "*  $assetName" })
    $lines += "$((Get-FileHash -LiteralPath $installer).Hash.ToLowerInvariant())  $assetName"
    $catalogTemp = Join-Path $temp 'SHA256SUMS.txt'
    [IO.File]::WriteAllLines($catalogTemp, [string[]]$lines)
    [IO.File]::Move($installer, $asset, $true)
    [IO.File]::Move($catalogTemp, $catalog, $true)
    "GUI setup EXE: $asset"
}
finally { Remove-Item -LiteralPath $temp -Recurse -Force }
