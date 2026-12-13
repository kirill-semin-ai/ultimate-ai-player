#requires -Version 7.4
[CmdletBinding()]
param(
    [Parameter(Mandatory)][string]$PreviousZip,
    [Parameter(Mandatory)][string]$CurrentZip,
    [string]$CurrentVersion = '0.4.1'
)

$ErrorActionPreference = 'Stop'
$PSNativeCommandUseErrorActionPreference = $false
$repo = Split-Path $PSScriptRoot -Parent
Import-Module (Join-Path $repo 'launcher/Installer/Launcher.Install.psm1') -Force
. (Join-Path $PSScriptRoot 'fixtures/UpdateUserState.ps1')
$root = Join-Path ([IO.Path]::GetTempPath()) ('ultimate-ai-upgrade-' + [Guid]::NewGuid().ToString('N'))
$install = Join-Path $root 'installed'
$active = Join-Path $install 'app'
$state = $null
$null = [IO.Directory]::CreateDirectory($root)

function Assert-Check([bool]$Condition, [string]$Name) {
    if (!$Condition) { throw "FAIL $Name" }
    "PASS $Name"
}

function Assert-NoHostRegistration {
    Assert-Check (!(Get-BrowserHostRegistryPaths | Where-Object { Test-Path -LiteralPath $_ })) `
        'No Native Messaging host created without explicit selection'
}

function Assert-LaunchFromShortcut([string]$Shortcut, [string]$Executable) {
    Start-Process -FilePath $Shortcut
    $timer = [Diagnostics.Stopwatch]::StartNew()
    $process = $null
    try {
        do {
            $process = Get-Process -Name UltimateAIPlayer -ErrorAction SilentlyContinue |
                Where-Object { $_.Path -eq $Executable -and $_.MainWindowHandle -ne 0 } | Select-Object -First 1
            if (!$process) { Start-Sleep -Milliseconds 100 }
        } until ($process -or $timer.Elapsed.TotalSeconds -ge 15)
        Assert-Check ($null -ne $process) 'Existing Windows shortcut opened the upgraded WPF window'
        Assert-Check ($process.CloseMainWindow() -and $process.WaitForExit(8000)) 'Upgraded app shuts down normally'
    } finally {
        if (!$process) {
            $process = Get-Process -Name UltimateAIPlayer -ErrorAction SilentlyContinue |
                Where-Object Path -EQ $Executable | Select-Object -First 1
        }
        if ($process) {
            if (!$process.HasExited) { $process.Kill($true); $null = $process.WaitForExit(8000) }
            $process.Dispose()
        }
    }
}

try {
    $previous = Join-Path $root 'old/Ultimate-AI-Player-0.3.0'
    $current = Join-Path $root "new/Ultimate-AI-Player-$CurrentVersion"
    Expand-Archive -LiteralPath $PreviousZip -DestinationPath (Split-Path $previous)
    Expand-Archive -LiteralPath $CurrentZip -DestinationPath (Split-Path $current)
    $oldManifest = [IO.File]::ReadAllText((Join-Path $previous 'package-manifest.json'))
    $newManifest = [IO.File]::ReadAllText((Join-Path $current 'package-manifest.json'))
    Assert-Check ($oldManifest -cne $newManifest) 'Different real package manifests'
    & (Join-Path $previous 'Install-Launcher.ps1') -InstallRoot $install -Apply
    Assert-Check ((Get-TreeManifest $active) -ceq $oldManifest) 'The 0.3.0 installer created the expected app'

    if ($IsWindows) {
        Assert-NoHostRegistration
        $state = New-UpdateUserStateFixture
        $oldVersion = [Diagnostics.FileVersionInfo]::GetVersionInfo((Join-Path $active 'UltimateAIPlayer.dll')).ProductVersion
        Assert-Check ($oldVersion.Split('+', 2)[0] -ceq '0.3.0') 'Installed application identifies as 0.3.0'
        $shortcutPath = Join-Path $root 'Ultimate AI Player.lnk'
        $shell = New-Object -ComObject WScript.Shell
        $shortcut = $shell.CreateShortcut($shortcutPath)
        $shortcut.TargetPath = Join-Path $active 'UltimateAIPlayer.exe'
        $shortcut.Save()
        $shortcutHash = (Get-FileHash -LiteralPath $shortcutPath).Hash
        $policy = (Get-ExecutionPolicy -List | Out-String)
        $installScript = Join-Path $current 'Install-Launcher.ps1'
        $mark = '[ZoneTransfer]' + [Environment]::NewLine + 'ZoneId=3'
        $previousExit = Get-Variable -Name LASTEXITCODE -Scope Global -ValueOnly -ErrorAction SilentlyContinue
        try {
            Set-Content -LiteralPath $installScript -Stream Zone.Identifier -Value $mark
            Assert-Check ((Get-Content -LiteralPath $installScript -Stream Zone.Identifier -Raw) -match 'ZoneId=3') 'NTFS carries the bootstrap Mark of the Web'
            $argsForPs = @('-NoLogo', '-NoProfile', '-NonInteractive', '-ExecutionPolicy', 'RemoteSigned',
                '-File', $installScript, '-InstallRoot', $install, '-Apply')
            $bootLog = & (Join-Path $PSHOME 'pwsh.exe') @argsForPs 2>&1
            $exit = $LASTEXITCODE
            $reason = $bootLog | Out-String
            $blocked = $exit -ne 0 -and $reason -match 'PSSecurityException|UnauthorizedAccess|not digitally signed|\[UAI-INSTALL-ZONE\]'
            if (!$blocked) { Write-Host "Marked bootstrap exit=$exit"; Write-Host ($reason | Out-String) }
            Assert-Check $blocked 'A downloaded unsigned entry point is refused with RemoteSigned'
            Assert-Check ((Get-TreeManifest $active) -ceq $oldManifest) 'Blocked bootstrap left 0.3.0 intact'
        } finally {
            $global:LASTEXITCODE = $previousExit
            Remove-Item -LiteralPath $installScript -Stream Zone.Identifier -ErrorAction SilentlyContinue
        }
        foreach ($script in @('Session/Prepare-Cinema.ps1', 'Session/Baseline/scripts/Config.psm1')) {
            $payload = Join-Path $current "app/$script"
            try {
                Set-Content -LiteralPath $payload -Stream Zone.Identifier -Value $mark
                $caught = $false
                try { & $installScript -InstallRoot $install -Apply }
                catch {
                    if ($_.Exception.Message -notmatch '\[UAI-INSTALL-ZONE\]') { throw }
                    $caught = $true
                }
                $preserved = (Get-Content -LiteralPath $payload -Stream Zone.Identifier -Raw) -match 'ZoneId=3'
                Assert-Check ($caught -and $preserved) "Installer reports and preserves the mark on $script"
                Assert-Check ((Get-TreeManifest $active) -ceq $oldManifest) 'The marked update left 0.3.0 intact'
            } finally {
                Remove-Item -LiteralPath $payload -Stream Zone.Identifier -ErrorAction SilentlyContinue
            }
        }
        Assert-Check ((Get-ExecutionPolicy -List | Out-String) -ceq $policy) 'PowerShell execution policies unchanged'
    }

    & (Join-Path $current 'Install-Launcher.ps1') -InstallRoot $install
    Assert-Check ((Get-TreeManifest $active) -ceq $oldManifest) 'Dry Run left 0.3.0 intact'
    & (Join-Path $current 'Install-Launcher.ps1') -InstallRoot $install -Apply
    Assert-Check ((Get-TreeManifest $active) -ceq $newManifest) "Updated from 0.3.0 to the full $CurrentVersion payload"
    if ($IsWindows) {
        Assert-NoHostRegistration
        $newVersion = [Diagnostics.FileVersionInfo]::GetVersionInfo((Join-Path $active 'UltimateAIPlayer.dll')).ProductVersion
        Assert-Check ($newVersion.Split('+', 2)[0] -ceq $CurrentVersion) "Installed application identifies as $CurrentVersion"
        Assert-Check (((Get-FileHash -LiteralPath $shortcutPath).Hash -ceq $shortcutHash) -and
            (Test-Path -LiteralPath ($shell.CreateShortcut($shortcutPath).TargetPath))) 'Existing Windows shortcut stays valid'
        Assert-LaunchFromShortcut $shortcutPath (Join-Path $active 'UltimateAIPlayer.exe')
        Assert-Check (Test-UpdateUserStateFixture $state) 'Settings, history, queue and episode progress preserved by upgrade and launch'
    }
    & (Join-Path $current 'Rollback-Launcher.ps1') -InstallRoot $install -Apply
    Assert-Check ((Get-TreeManifest $active) -ceq $oldManifest) 'Rollback restored every 0.3.0 payload byte'
    if ($IsWindows) {
        Assert-NoHostRegistration
        Assert-Check (Test-UpdateUserStateFixture $state) 'Settings, history, queue and episode progress preserved by rollback'
    }
} finally {
    Remove-UpdateUserStateFixture $state
    Remove-Item -LiteralPath $root -Recurse -Force
}
