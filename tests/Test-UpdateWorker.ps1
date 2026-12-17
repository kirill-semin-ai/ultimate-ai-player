#requires -Version 7.4
[CmdletBinding()]
param(
    [string]$DotnetPath = 'dotnet',
    [string]$TargetVersion = '0.4.1',
    [switch]$IncludePR6Baseline
)
$ErrorActionPreference = 'Stop'
if (!$IsWindows) { throw 'Updater acceptance requires Windows.' }
$repo = Split-Path -Parent $PSScriptRoot
Import-Module (Join-Path $repo 'launcher/Installer/Launcher.Install.psm1') -Force
. (Join-Path $PSScriptRoot 'fixtures/UpdateUserState.ps1')
$root = [IO.Directory]::CreateTempSubdirectory('ultimate-ai-worker-test-').FullName
$installation = $app = $program = $null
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
$baselines = [ordered]@{
    '0.3.1' = '82a4722d6ce7535b318f448622c281d9884ce949'
    '0.3.2' = '692b58a7fbd9fcd8f778894fb5e61e222e7ce6c1'
    '0.3.2-test.1' = 'dc402f325d6091c17dd133a108ae6bf1d6471acf'
    '0.4.0' = '1d839e5fbda6394602cc58e7a8d2c5d1dcef4a4b'
}
if ($IncludePR6Baseline) {
    if ([version]$TargetVersion -le [version]'0.4.1') { throw 'The PR #6 upgrade requires a newer target.' }
    $baselines['0.4.1'] = '153c052fa04769a7ed4c6c49e44d12116c337de8'
}
if ([version]$TargetVersion -gt [version]'0.5.0') {
    $baselines['0.5.0'] = 'a2654f949071523ab0265a1210a5e77a6aa9adb7'
}
$name = "Ultimate-AI-Player-$TargetVersion-win-x64.zip"
$acceptance = Join-Path $root 'client/UpdateClientAcceptance.dll'

function Sign-TestPackage([string]$Archive, [Security.Cryptography.ECDsa]$Signer) {
    $env:UAI_RELEASE_SIGNING_KEY = $Signer.ExportPkcs8PrivateKeyPem()
    $env:UAI_RELEASE_PUBLIC_KEY = [Convert]::ToBase64String($Signer.ExportSubjectPublicKeyInfo())
    try {
        & (Join-Path $repo 'launcher/Installer/Sign-Release.ps1') -Archive $Archive -Version $TargetVersion -Revision $revision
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
function Invoke-ClientVerification([string]$Archive, [string]$Expected, [string]$Limit) {
    $arguments = @($acceptance, (Join-Path $app 'UltimateAiPlayer.Updates.dll'), $installedVersion, $Archive, $Expected)
    if ($Limit) { $arguments += $Limit }
    $result = & $DotnetPath @arguments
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
    & (Join-Path $repo 'Build-Launcher.ps1') -OutputDir $output -Version $TargetVersion `
        -ReleasePublicKey $publicKey -DotnetPath $DotnetPath
    & $DotnetPath build (Join-Path $PSScriptRoot 'UpdateClientAcceptance/UpdateClientAcceptance.csproj') `
        -c Release -o (Split-Path -Parent $acceptance)
    if ($LASTEXITCODE -ne 0) { throw 'Update client acceptance build failed.' }

    $good = Join-Path $output $name
    foreach ($installedVersion in $baselines.Keys) {
        $baselineSource = Join-Path $root 'baseline-source'
        $baselineOutput = Join-Path $root "packages-$installedVersion"
        # Rebuild the baseline sources with the disposable test pin.
        git -C $repo worktree add --detach $baselineSource $baselines[$installedVersion]
        if ($LASTEXITCODE -ne 0) { throw "Could not check out the $installedVersion baseline source." }
        try {
            & (Join-Path $baselineSource 'Build-Launcher.ps1') -OutputDir $baselineOutput -Version $installedVersion `
                -ReleasePublicKey $publicKey -DotnetPath $DotnetPath
        } finally {
            git -C $repo worktree remove $baselineSource
        }

        $baseline = Join-Path $root "baseline-$installedVersion"
        $installation = Join-Path $root "local program $installedVersion"
        $app = Join-Path $installation 'app'
        $program = Join-Path $app 'UltimateAIPlayer.exe'
        Expand-Archive -LiteralPath (Join-Path $baselineOutput "Ultimate-AI-Player-$installedVersion-win-x64.zip") -DestinationPath $baseline
        & (Join-Path $baseline "Ultimate-AI-Player-$installedVersion/Install-Launcher.ps1") -InstallRoot $installation -Apply
        Assert-InstalledVersion $installedVersion
        $old = Get-TreeManifest $app
        $limits = @('403', '429')
        if ($installedVersion -eq '0.3.1') {
            # The published 0.3.1 only supports discovery through REST. Use its signed local ZIP path.
            $limits = @('')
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
            Close-TestLauncher
        }
        foreach ($limit in $limits) {
            $path = if ($limit) { "HTTP $limit fallback" } else { 'local signed ZIP' }
            $stagingId = Invoke-ClientVerification $good $TargetVersion $limit
            Check ($stagingId -cmatch '\A[a-f0-9]{32}\z') "$installedVersion verified and staged signed $TargetVersion via $path"
            Invoke-UpdateWorker -Action install -Expected 0 -StagingId $stagingId
            Assert-Opened
            Assert-InstalledVersion $TargetVersion
            $welcomeMarkers = 'welcome.pending', 'welcome.seen' | ForEach-Object { Join-Path $installation $_ }
            Check (!($welcomeMarkers | Where-Object { Test-Path -LiteralPath $_ })) 'The signed upgrade did not create or consume a first-run marker on an existing installation'
            Check (Test-UpdateUserStateFixture $state) "User settings, history, queue and progress survived upgrade via $path"
            Invoke-UpdateWorker -Action rollback -Expected 0 -AlreadyOpen
            Assert-Opened
            Assert-InstalledVersion $installedVersion
            Check ((Get-TreeManifest $app) -ceq $old) "Rollback restored every $installedVersion app file after $path"
            Check (Test-UpdateUserStateFixture $state) "User settings, history, queue and progress survived rollback after $path"
            Close-TestLauncher
        }
    }

    $brokenParent = Join-Path $root 'broken'
    Expand-Archive -LiteralPath $good -DestinationPath $brokenParent
    $brokenPackage = Join-Path $brokenParent "Ultimate-AI-Player-$TargetVersion"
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
    Check (!($registryPaths | Where-Object { Test-Path -LiteralPath $_ })) 'Upgrade, rollback and recovery did not register a browser host'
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
