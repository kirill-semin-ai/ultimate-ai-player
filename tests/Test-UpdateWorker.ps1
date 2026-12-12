#requires -Version 7.4
[CmdletBinding()]
param(
    [Parameter(Mandatory)][string]$PreviousZip,
    [Parameter(Mandatory)][string]$CurrentZip
)
$ErrorActionPreference = 'Stop'
if (!$IsWindows) { throw 'Updater acceptance requires Windows.' }
$PreviousZip = [IO.Path]::GetFullPath($PreviousZip)
$CurrentZip = [IO.Path]::GetFullPath($CurrentZip)
$repo = Split-Path -Parent $PSScriptRoot
Import-Module (Join-Path $repo 'launcher/Installer/Launcher.Install.psm1') -Force
$root = [IO.Directory]::CreateTempSubdirectory('ultimate-ai-worker-test-').FullName
$installation = Join-Path $root 'local program'
$app = Join-Path $installation 'app'
$program = Join-Path $app 'UltimateAIPlayer.exe'
$local = Join-Path ([Environment]::GetFolderPath('LocalApplicationData')) 'UltimateAIPlayer'
$updateRoot = Join-Path $local 'Updates'
$statusFile = Join-Path $updateRoot 'status.txt'
$previousStatus = if (Test-Path -LiteralPath $statusFile) { ,([IO.File]::ReadAllBytes($statusFile)) } else { $null }
$testState = Join-Path $local ('test-update-' + [Guid]::NewGuid().ToString('N'))
$oldPrivate = $env:UAI_RELEASE_SIGNING_KEY
$oldPublic = $env:UAI_RELEASE_PUBLIC_KEY
$privateKey = [Security.Cryptography.ECDsa]::Create([Security.Cryptography.ECCurve+NamedCurves]::nistP256)
$staged = [Collections.Generic.List[string]]::new()
$revision = (git rev-parse HEAD).Trim()
$version = '0.3.0'
$name = "Ultimate-AI-Player-$version-win-x64.zip"

function Check([bool]$Condition, [string]$Label) {
    if (!$Condition) { throw "FAIL $Label" }
    "PASS $Label"
}
function Close-TestLauncher {
    foreach ($process in @(Get-Process -Name 'UltimateAIPlayer' -ErrorAction SilentlyContinue)) {
        if ($process.Path -ne $program) { continue }
        if (!$process.CloseMainWindow() -or !$process.WaitForExit(7000)) {
            $process.Kill($true)
            $process.WaitForExit()
        }
    }
}
function Start-Installed {
    $process = Start-Process -FilePath $program -PassThru
    for ($n = 0; $n -lt 100; $n++) {
        $process.Refresh()
        if ($process.HasExited -or $process.MainWindowHandle -ne 0) { break }
        Start-Sleep -Milliseconds 100
    }
    if ($process.HasExited -or $process.MainWindowHandle -eq 0) { throw 'Installed WPF process did not open.' }
    $process
}
function Assert-Opened {
    $process = Get-Process -Name UltimateAIPlayer -ErrorAction SilentlyContinue |
        Where-Object { $_.Path -eq $program -and $_.MainWindowHandle -ne 0 } |
        Select-Object -First 1
    Check ($null -ne $process) 'Updater opened a real WPF window'
}
function Invoke-UpdateWorker([string]$Action, [string]$Archive, [int]$Expected, [switch]$AlreadyOpen) {
    $directory = Join-Path $updateRoot ([Guid]::NewGuid().ToString('N'))
    $staged.Add($directory)
    $null = [IO.Directory]::CreateDirectory($directory)
    $worker = Join-Path $directory 'UltimateAIPlayer.Updater.exe'
    Copy-Item -LiteralPath (Join-Path $root 'worker/UltimateAIPlayer.Updater.exe') -Destination $worker
    if ($Archive) {
        Copy-Item -LiteralPath $Archive -Destination (Join-Path $directory 'package.zip')
        Copy-Item -LiteralPath ($Archive + '.release.json') -Destination (Join-Path $directory 'release.json')
    }
    $parent = if ($AlreadyOpen) {
        Get-Process -Name UltimateAIPlayer | Where-Object Path -EQ $program | Select-Object -First 1
    } else { Start-Installed }
    if (!$parent) { throw 'Missing launcher process for worker handoff.' }
    $info = [Diagnostics.ProcessStartInfo]::new($worker)
    $info.UseShellExecute = $false
    $info.CreateNoWindow = $true
    foreach ($argument in @($Action, $installation, [string]$parent.Id)) { $info.ArgumentList.Add($argument) }
    $process = [Diagnostics.Process]::Start($info)
    try {
        if (!$parent.CloseMainWindow()) { throw 'Could not close the launcher gracefully for handoff.' }
        if (!$process.WaitForExit(120000)) { throw 'Updater timed out.' }
        if ($process.ExitCode -ne $Expected) {
            $state = Join-Path $updateRoot 'status.txt'
            if (Test-Path -LiteralPath $state) { Get-Content -LiteralPath $state }
            throw "Updater exit code $($process.ExitCode), expected $Expected."
        }
    } finally {
        if (!$process.HasExited) { $process.Kill($true); $process.WaitForExit() }
        $process.Dispose()
        $parent.Dispose()
    }
}

try {
    $env:UAI_RELEASE_PUBLIC_KEY = [Convert]::ToBase64String($privateKey.ExportSubjectPublicKeyInfo())
    $env:UAI_RELEASE_SIGNING_KEY = $privateKey.ExportPkcs8PrivateKeyPem()
    $argsForDotnet = @('publish', (Join-Path $repo 'launcher/UpdateWorker/UltimateAIPlayer.Updater.csproj'), '-c','Release',
        '-r','win-x64','--self-contained','true','-o',(Join-Path $root 'worker'),'-p:PublishSingleFile=true',
        '-p:IncludeNativeLibrariesForSelfExtract=true', "-p:ReleasePublicKey=$env:UAI_RELEASE_PUBLIC_KEY")
    & dotnet @argsForDotnet
    if ($LASTEXITCODE -ne 0) { throw 'Test-only worker publish failed.' }

    Expand-Archive -LiteralPath $PreviousZip -DestinationPath (Join-Path $root 'previous')
    $previous = Join-Path $root 'previous/Ultimate-AI-Player-0.2.1'
    & (Join-Path $previous 'Install-Launcher.ps1') -InstallRoot $installation -Apply
    $old = Get-TreeManifest $app
    $null = [IO.Directory]::CreateDirectory($local)
    [IO.File]::WriteAllText($testState, 'Local state survives update and rollback.')

    $good = Join-Path $root $name
    Copy-Item -LiteralPath $CurrentZip -Destination $good
    & (Join-Path $repo 'launcher/Installer/Sign-Release.ps1') -Archive $good -Version $version -Revision $revision
    Invoke-UpdateWorker -Action install -Archive $good -Expected 0
    Assert-Opened
    Check (([Diagnostics.FileVersionInfo]::GetVersionInfo((Join-Path $app 'UltimateAIPlayer.dll')).ProductVersion) -match '^0\.3\.0') 'Worker activated the signed upgrade'
    Invoke-UpdateWorker -Action rollback -Expected 0 -AlreadyOpen
    Assert-Opened
    Check ((Get-TreeManifest $app) -ceq $old) 'Worker rollback restored every previous app file'
    Close-TestLauncher

    $brokenParent = Join-Path $root 'broken'
    Expand-Archive -LiteralPath $CurrentZip -DestinationPath $brokenParent
    $brokenPackage = Join-Path $brokenParent 'Ultimate-AI-Player-0.3.0'
    $brokenApp = Join-Path $brokenPackage 'app'
    Copy-Item -LiteralPath (Join-Path $brokenApp 'UltimateAIPlayer.BrowserHost.exe') -Destination (Join-Path $brokenApp 'UltimateAIPlayer.exe') -Force
    [IO.File]::WriteAllText((Join-Path $brokenPackage 'package-manifest.json'), (Get-TreeManifest $brokenApp))
    $broken = Join-Path $brokenParent $name
    [IO.Compression.ZipFile]::CreateFromDirectory($brokenPackage, $broken, [IO.Compression.CompressionLevel]::Fastest, $true)
    & (Join-Path $repo 'launcher/Installer/Sign-Release.ps1') -Archive $broken -Version $version -Revision $revision
    Invoke-UpdateWorker -Action install -Archive $broken -Expected 1
    Assert-Opened
    Check ((Get-TreeManifest $app) -ceq $old) 'Failed launch automatically restored the former package'
    Check ([IO.File]::ReadAllText($testState) -ceq 'Local state survives update and rollback.') 'User data survived all worker operations'
} finally {
    Close-TestLauncher
    $privateKey.Dispose()
    $env:UAI_RELEASE_SIGNING_KEY = $oldPrivate
    $env:UAI_RELEASE_PUBLIC_KEY = $oldPublic
    Remove-Item -LiteralPath $testState -Force -ErrorAction SilentlyContinue
    if ($null -ne $previousStatus) { [IO.File]::WriteAllBytes($statusFile, $previousStatus) }
    else { Remove-Item -LiteralPath $statusFile -Force -ErrorAction SilentlyContinue }
    foreach ($directory in $staged) { Remove-Item -LiteralPath $directory -Recurse -Force -ErrorAction SilentlyContinue }
    Remove-Item -LiteralPath $root -Recurse -Force -ErrorAction SilentlyContinue
}
