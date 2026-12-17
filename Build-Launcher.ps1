#requires -Version 7.4
[CmdletBinding()]
param(
    [string]$OutputDir = (Join-Path $PSScriptRoot 'launcher/artifacts'),
    [string]$DotnetPath = 'dotnet',
    [ValidatePattern('^(?:0|[1-9][0-9]{0,3})\.(?:0|[1-9][0-9]{0,3})\.(?:0|[1-9][0-9]{0,3})(?:-test\.[1-9][0-9]{0,5})?$')]
    [string]$Version = '0.5.1',
    [string]$ReleasePublicKey = $env:UAI_RELEASE_PUBLIC_KEY
)
$ErrorActionPreference = 'Stop'
Import-Module (Join-Path $PSScriptRoot 'launcher/Installer/Launcher.Install.psm1') -Force
$OutputDir = [IO.Path]::GetFullPath($OutputDir)
$null = [IO.Directory]::CreateDirectory($OutputDir)
$stage = Join-Path $OutputDir ('build-' + [Guid]::NewGuid().ToString('N'))
$packageName = "Ultimate-AI-Player-$Version"
$package = Join-Path $stage $packageName
$app = Join-Path $package 'app'
$zip = Join-Path $OutputDir "$packageName-win-x64.zip"
try {
    $null = [IO.Directory]::CreateDirectory($app)
    $project = Join-Path $PSScriptRoot 'launcher/Windows/UltimateAiPlayer.Windows.csproj'
    if ($ReleasePublicKey) {
        if ($ReleasePublicKey -cnotmatch '^[a-zA-Z0-9+/]{80,150}={0,2}$') {
            throw 'Открытый ключ релиза должен быть закодирован в Base64.'
        }
        $key = [Security.Cryptography.ECDsa]::Create()
        try {
            $spki = [Convert]::FromBase64String($ReleasePublicKey)
            $bytesRead = 0
            $key.ImportSubjectPublicKeyInfo($spki, [ref]$bytesRead)
            if ($bytesRead -ne $spki.Length -or $key.ExportParameters($false).Curve.Oid.Value -cne '1.2.840.10045.3.1.7') {
                throw 'Для подписи релизов нужен открытый ключ NIST P-256 в формате SPKI.'
            }
        } finally {
            $key.Dispose()
        }
    }
    $common = @('-c', 'Release', '-r', 'win-x64', '--self-contained', 'true',
        '-p:DebugType=None', '-p:DebugSymbols=false', '-p:ContinuousIntegrationBuild=true',
        "-p:Version=$Version", "-p:ReleasePublicKey=$ReleasePublicKey")
    $options = @('publish', $project, '-o', $app) + $common
    & $DotnetPath @options
    if ($LASTEXITCODE -ne 0 -or ![IO.File]::Exists((Join-Path $app 'UltimateAIPlayer.exe'))) {
        throw 'Сборка Windows x64 завершилась ошибкой.'
    }
    $hostProject = Join-Path $PSScriptRoot 'launcher/BrowserHost/UltimateAiPlayer.BrowserHost.csproj'
    $hostOptions = @('publish', $hostProject, '-o', $app) + $common
    & $DotnetPath @hostOptions
    if ($LASTEXITCODE -ne 0 -or ![IO.File]::Exists((Join-Path $app 'UltimateAIPlayer.BrowserHost.exe'))) {
        throw 'Сборка браузерного хоста завершилась ошибкой.'
    }
    $worker = Join-Path $stage 'updater'
    $workerProject = Join-Path $PSScriptRoot 'launcher/UpdateWorker/UltimateAIPlayer.Updater.csproj'
    $workerOptions = @('publish', $workerProject, '-o', $worker, '-p:PublishSingleFile=true',
        '-p:IncludeNativeLibrariesForSelfExtract=true') + $common
    & $DotnetPath @workerOptions
    if ($LASTEXITCODE -ne 0 -or ![IO.File]::Exists((Join-Path $worker 'UltimateAIPlayer.Updater.exe'))) {
        throw 'Сборка компонента обновления завершилась ошибкой.'
    }
    Copy-Item -LiteralPath (Join-Path $worker 'UltimateAIPlayer.Updater.exe') -Destination $app
    foreach ($file in @('Install-Launcher.ps1','Rollback-Launcher.ps1','LICENSE','README.md','CHANGELOG.md',
            'COMPATIBILITY.md','REPORT.md','REVIEW.md','PROGRESS.md','SOURCES.md','README.en.md',
            'THIRD_PARTY_NOTICES.md','SECURITY.md','PUBLIC_RELEASE_AUDIT.md','RELEASE_NOTES.md',
            'INSTALL.txt','УСТАНОВКА.txt')) {
        Copy-Item -LiteralPath (Join-Path $PSScriptRoot $file) -Destination $package
    }
    $references = Join-Path $package 'docs'
    $null = [IO.Directory]::CreateDirectory($references)
    foreach ($file in @('PROFILES.md','QUALITY.md','REVIEW.md')) {
        Copy-Item -LiteralPath (Join-Path $PSScriptRoot "docs/$file") -Destination $references
    }
    $installer = Join-Path $package 'launcher/Installer'
    $null = [IO.Directory]::CreateDirectory($installer)
    Copy-Item -LiteralPath (Join-Path $PSScriptRoot 'launcher/Installer/Launcher.Install.psm1') -Destination $installer
    $browser = Join-Path $package 'browser'
    $null = [IO.Directory]::CreateDirectory($browser)
    Copy-Item -LiteralPath (Join-Path $PSScriptRoot 'browser/Register-BrowserHost.ps1') -Destination $browser
    foreach ($file in @('BROWSER.md', 'RELEASING.md', 'SETUP.md', 'COMPATIBILITY-051-FINAL.md', 'INSTALL-CANDIDATE.md', 'PUBLISHED-MSE.md')) {
        Copy-Item -LiteralPath (Join-Path $PSScriptRoot "docs/$file") -Destination $references
    }
    $dependencies = Get-Content -LiteralPath (Join-Path $app 'UltimateAIPlayer.deps.json') -Raw | ConvertFrom-Json -AsHashtable
    $cache = if ($env:NUGET_PACKAGES) { $env:NUGET_PACKAGES }
        else { Join-Path ([Environment]::GetFolderPath('UserProfile')) '.nuget/packages' }
    foreach ($licenseDir in @('microsoft.netcore.app.runtime.win-x64','microsoft.windowsdesktop.app.runtime.win-x64')) {
        $runtimePack = @($dependencies.libraries.Keys | Where-Object { $_.StartsWith(
            "runtimepack.$licenseDir/", [StringComparison]::OrdinalIgnoreCase) })
        if ($runtimePack.Count -ne 1) { throw "Невозможно определить версию $licenseDir." }
        $component = Join-Path (Join-Path $cache $licenseDir) ($runtimePack[0].Split('/')[1])
        $notices = Join-Path $package "licenses/$licenseDir"
        $null = [IO.Directory]::CreateDirectory($notices)
        foreach ($source in Get-ChildItem -LiteralPath $component -File |
                Where-Object Name -Match '^(LICENSE|THIRD-PARTY-NOTICES|ThirdPartyNotices)(\.(txt|md))?$') {
            Copy-Item -LiteralPath $source.FullName -Destination $notices
        }
        if (!(Get-ChildItem -LiteralPath $notices -File | Select-Object -First 1)) {
            throw "У пакета $licenseDir отсутствуют файлы лицензионных условий."
        }
    }
    [IO.File]::WriteAllText((Join-Path $package 'package-manifest.json'), (Get-TreeManifest $app))
    $pending = Join-Path $stage 'release.zip'
    [IO.Compression.ZipFile]::CreateFromDirectory($package, $pending, [IO.Compression.CompressionLevel]::Optimal, $true)
    [IO.File]::Move($pending, $zip, $true)
    $lines = @(
        ((Get-FileHash -LiteralPath $zip).Hash.ToLowerInvariant() + '  ' + [IO.Path]::GetFileName($zip))
        ((Get-FileHash -LiteralPath (Join-Path $app 'UltimateAIPlayer.exe')).Hash.ToLowerInvariant() +
            "  $packageName/app/UltimateAIPlayer.exe")
    )
    Copy-Item -LiteralPath (Join-Path $package 'package-manifest.json') -Destination (Join-Path $OutputDir 'package-manifest.json') -Force
    & (Join-Path $PSScriptRoot 'browser/Build-BrowserPackages.ps1') -OutputDirectory $OutputDir
    foreach ($file in Get-ChildItem -LiteralPath $OutputDir -File | Where-Object {
        $_.Name -eq 'package-manifest.json' -or $_.Name -like '*-extension.zip'
    }) {
        $lines += (Get-FileHash -LiteralPath $file.FullName).Hash.ToLowerInvariant() + '  ' + $file.Name
    }
    [IO.File]::WriteAllLines((Join-Path $OutputDir 'SHA256SUMS.txt'), [string[]]$lines)
    "ZIP: $zip"
} finally {
    if ([IO.Directory]::Exists($stage)) { Remove-Item -LiteralPath $stage -Recurse -Force }
}
