#requires -Version 7.4
[CmdletBinding()]
param([string]$DotnetPath = 'dotnet')
$ErrorActionPreference = 'Stop'
if (!$IsWindows) { throw 'Updater acceptance requires Windows.' }
$repo = Split-Path -Parent $PSScriptRoot
Import-Module (Join-Path $repo 'launcher/Installer/Launcher.Install.psm1') -Force
. (Join-Path $PSScriptRoot 'fixtures/UpdateUserState.ps1')
$root = [IO.Directory]::CreateTempSubdirectory('ultimate-ai-worker-test-').FullName
$installation = Join-Path $root 'local program'
$app = Join-Path $installation 'app'
$program = Join-Path $app 'UltimateAIPlayer.exe'
$local = Join-Path ([Environment]::GetFolderPath('LocalApplicationData')) 'UltimateAIPlayer'
$updateRoot = Join-Path $local 'Updates'
$statusFile = Join-Path $updateRoot 'status.txt'
$previousStatus = if (Test-Path -LiteralPath $statusFile) { ,([IO.File]::ReadAllBytes($statusFile)) } else { $null }
$state = $null
$testKey = [Security.Cryptography.ECDsa]::Create([Security.Cryptography.ECCurve+NamedCurves]::nistP256)
$wrongKey = [Security.Cryptography.ECDsa]::Create([Security.Cryptography.ECCurve+NamedCurves]::nistP256)
$publicKey = [Convert]::ToBase64String($testKey.ExportSubjectPublicKeyInfo())
$staged = [Collections.Generic.List[string]]::new()
$revision = (git -C $repo rev-parse HEAD).Trim()
$installedVersion = '0.3.1'
$previewVersion = '0.3.2-test.1'
$name = "Ultimate-AI-Player-$previewVersion-win-x64.zip"
$acceptance = Join-Path $root 'client/UpdateClientAcceptance.dll'
$updateAssembly = Join-Path $app 'UltimateAiPlayer.Updates.dll'

function Sign-TestPackage([string]$Archive, [Security.Cryptography.ECDsa]$Signer) {
    $env:UAI_RELEASE_SIGNING_KEY = $Signer.ExportPkcs8PrivateKeyPem()
    $env:UAI_RELEASE_PUBLIC_KEY = [Convert]::ToBase64String($Signer.ExportSubjectPublicKeyInfo())
    try {
        & (Join-Path $repo 'launcher/Installer/Sign-Release.ps1') -Archive $Archive -Version $previewVersion -Revision $revision
    } finally {
        Remove-Item Env:UAI_RELEASE_SIGNING_KEY -ErrorAction SilentlyContinue
        Remove-Item Env:UAI_RELEASE_PUBLIC_KEY -ErrorAction SilentlyContinue
    }
}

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
function Assert-InstalledVersion([string]$Expected) {
    $version = [Diagnostics.FileVersionInfo]::GetVersionInfo((Join-Path $app 'UltimateAIPlayer.dll')).ProductVersion
    Check ($version.Split('+', 2)[0] -ceq $Expected) "Installed WPF application version is $Expected"
}
function Invoke-ClientVerification([string]$Archive, [string]$Expected) {
    $result = & $DotnetPath $acceptance $updateAssembly $Archive $Expected
    if ($LASTEXITCODE -ne 0) { throw 'Installed update client test failed.' }
    $result
}
function Invoke-UpdateWorker([string]$Action, [string]$Archive, [int]$Expected, [switch]$AlreadyOpen, [string]$StagingId) {
    $workerId = if ($StagingId) { [Guid]::ParseExact($StagingId, 'N') } else { [Guid]::NewGuid() }
    $directory = Join-Path $updateRoot ($workerId.ToString('N'))
    $staged.Add($directory)
    $null = [IO.Directory]::CreateDirectory($directory)
    $worker = Join-Path $directory 'UltimateAIPlayer.Updater.exe'
    Copy-Item -LiteralPath (Join-Path $app 'UltimateAIPlayer.Updater.exe') -Destination $worker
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

$oldPrivate = $env:UAI_RELEASE_SIGNING_KEY
$oldPublic = $env:UAI_RELEASE_PUBLIC_KEY
try {
    Remove-Item Env:UAI_RELEASE_SIGNING_KEY -ErrorAction SilentlyContinue
    Remove-Item Env:UAI_RELEASE_PUBLIC_KEY -ErrorAction SilentlyContinue
    $state = New-UpdateUserStateFixture
    $registryPaths = Get-BrowserHostRegistryPaths
    Check (!($registryPaths | Where-Object { Test-Path -LiteralPath $_ })) 'Clean disposable test account has no registered browser host'

    $output = Join-Path $root 'fixture-packages'
    $build = Join-Path $repo 'Build-Launcher.ps1'
    $baselineSource = Join-Path $root 'baseline-source'
    # Use the published 0.3.1 source, rebuilding it only to substitute the isolated test pin.
    git -C $repo worktree add --detach $baselineSource 82a4722d6ce7535b318f448622c281d9884ce949
    if ($LASTEXITCODE -ne 0) { throw 'The published 0.3.1 checkout could not be prepared.' }
    try {
        & (Join-Path $baselineSource 'Build-Launcher.ps1') -OutputDir $output -Version $installedVersion `
            -ReleasePublicKey $publicKey -DotnetPath $DotnetPath
    } finally {
        git -C $repo worktree remove $baselineSource
    }
    & $build -OutputDir $output -Version $previewVersion -ReleasePublicKey $publicKey -DotnetPath $DotnetPath
    & $DotnetPath build (Join-Path $PSScriptRoot 'UpdateClientAcceptance/UpdateClientAcceptance.csproj') `
        -c Release -o (Split-Path -Parent $acceptance)
    if ($LASTEXITCODE -ne 0) { throw 'Update client acceptance build failed.' }

    $baseline = Join-Path $root 'baseline'
    Expand-Archive -LiteralPath (Join-Path $output "Ultimate-AI-Player-$installedVersion-win-x64.zip") -DestinationPath $baseline
    & (Join-Path $baseline "Ultimate-AI-Player-$installedVersion/Install-Launcher.ps1") -InstallRoot $installation -Apply
    Assert-InstalledVersion $installedVersion
    $old = Get-TreeManifest $app

    $good = Join-Path $output $name
    Sign-TestPackage $good $wrongKey
    Check ((Invoke-ClientVerification $good reject) -ceq 'rejected') 'Installed client refused the correctly formed foreign ECDSA signature'
    Sign-TestPackage $good $testKey

    $corruptParent = Join-Path $root 'corrupt'
    $null = [IO.Directory]::CreateDirectory($corruptParent)
    $corrupt = Join-Path $corruptParent $name
    Copy-Item -LiteralPath $good, ($good + '.release.json') -Destination $corruptParent
    [IO.File]::AppendAllText($corrupt, 'Corruption fixture')
    Check ((Invoke-ClientVerification $corrupt reject) -ceq 'rejected') 'Installed client refused a corrupted ZIP with a trusted sidecar'
    Invoke-UpdateWorker -Action install -Archive $corrupt -Expected 1
    Assert-Opened
    Check ((Get-TreeManifest $app) -ceq $old) 'Worker independently refused a corrupted ZIP and kept 0.3.1'

    $stagingId = Invoke-ClientVerification $good $previewVersion
    Check ($stagingId -cmatch '\A[a-f0-9]{32}\z') 'Installed 0.3.1 client verified and staged the signed test preview'
    Invoke-UpdateWorker -Action install -Expected 0 -AlreadyOpen -StagingId $stagingId
    Assert-Opened
    Assert-InstalledVersion $previewVersion
    Check (Test-UpdateUserStateFixture $state) 'Settings, history, queue and episode progress survived the test preview installation'
    Invoke-UpdateWorker -Action rollback -Expected 0 -AlreadyOpen
    Assert-Opened
    Assert-InstalledVersion $installedVersion
    Check ((Get-TreeManifest $app) -ceq $old) 'Worker rollback restored every 0.3.1 app file'
    Close-TestLauncher

    $brokenParent = Join-Path $root 'broken'
    Expand-Archive -LiteralPath $good -DestinationPath $brokenParent
    $brokenPackage = Join-Path $brokenParent "Ultimate-AI-Player-$previewVersion"
    $brokenApp = Join-Path $brokenPackage 'app'
    Copy-Item -LiteralPath (Join-Path $brokenApp 'UltimateAIPlayer.BrowserHost.exe') -Destination (Join-Path $brokenApp 'UltimateAIPlayer.exe') -Force
    [IO.File]::WriteAllText((Join-Path $brokenPackage 'package-manifest.json'), (Get-TreeManifest $brokenApp))
    $broken = Join-Path $brokenParent $name
    [IO.Compression.ZipFile]::CreateFromDirectory($brokenPackage, $broken, [IO.Compression.CompressionLevel]::Fastest, $true)
    Sign-TestPackage $broken $testKey
    Invoke-UpdateWorker -Action install -Archive $broken -Expected 1
    Assert-Opened
    Check ((Get-TreeManifest $app) -ceq $old) 'Failed launch automatically restored the former package'
    Check (Test-UpdateUserStateFixture $state) 'Settings, history, queue and episode progress survived all worker operations'
    Check (!($registryPaths | Where-Object { Test-Path -LiteralPath $_ })) 'Preview, rollback and recovery did not register a browser host'
} finally {
    Close-TestLauncher
    $wrongKey.Dispose()
    $testKey.Dispose()
    $env:UAI_RELEASE_SIGNING_KEY = $oldPrivate
    $env:UAI_RELEASE_PUBLIC_KEY = $oldPublic
    Remove-UpdateUserStateFixture $state
    if ($null -ne $previousStatus) { [IO.File]::WriteAllBytes($statusFile, $previousStatus) }
    else { Remove-Item -LiteralPath $statusFile -Force -ErrorAction SilentlyContinue }
    foreach ($directory in $staged) { Remove-Item -LiteralPath $directory -Recurse -Force -ErrorAction SilentlyContinue }
    Remove-Item -LiteralPath $root -Recurse -Force -ErrorAction SilentlyContinue
}
