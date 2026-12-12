#requires -Version 7.4
[CmdletBinding()]
param(
    [Parameter(Mandatory)] [string]$InstalledApp,
    [switch]$Remove
)

$ErrorActionPreference = 'Stop'
if (!$IsWindows) { throw 'Регистрация Native Messaging поддерживается в Windows.' }
$hostName = 'org.kirill_semin_ai.ultimate_ai_player'
$native = [IO.Path]::GetFullPath((Join-Path $InstalledApp 'UltimateAIPlayer.BrowserHost.exe'))
$chromiumId = 'lgbmppdhcminikdagbdlamffkoednpek'
$firefoxId = 'ultimate-ai-player@kirill-semin-ai'
$configuration = Join-Path ([Environment]::GetFolderPath('LocalApplicationData')) 'UltimateAIPlayer/NativeMessaging'
$targets = @(
    @{ Browser = 'chromium'; Path = "HKCU:\Software\Google\Chrome\NativeMessagingHosts\$hostName" }
    @{ Browser = 'chromium'; Path = "HKCU:\Software\BraveSoftware\Brave-Browser\NativeMessagingHosts\$hostName" }
    @{ Browser = 'chromium'; Path = "HKCU:\Software\Microsoft\Edge\NativeMessagingHosts\$hostName" }
    @{ Browser = 'firefox'; Path = "HKCU:\Software\Mozilla\NativeMessagingHosts\$hostName" }
)

function Read-Registration([string]$Path) {
    $key = Get-Item -LiteralPath $Path -ErrorAction SilentlyContinue
    if ($null -ne $key) { return $key.GetValue('') }
    return $null
}

if ($Remove) {
    foreach ($target in $targets) {
        $manifest = Join-Path $configuration ($target.Browser + '.json')
        if ((Read-Registration $target.Path) -eq $manifest -and (Test-Path -LiteralPath $manifest -PathType Leaf)) {
            if ((Get-Content -LiteralPath $manifest -Raw | ConvertFrom-Json).path -eq $native) {
                Remove-Item -LiteralPath $target.Path
            }
        }
    }
    foreach ($browser in @('chromium', 'firefox')) {
        $manifest = Join-Path $configuration "$browser.json"
        if ((Test-Path -LiteralPath $manifest -PathType Leaf) -and
            (Get-Content -LiteralPath $manifest -Raw | ConvertFrom-Json).path -eq $native -and
            !($targets | Where-Object { $_.Browser -eq $browser -and (Read-Registration $_.Path) -eq $manifest })) {
            Remove-Item -LiteralPath $manifest
        }
    }
    return
}

if (![IO.Path]::IsPathFullyQualified($InstalledApp) -or $native.StartsWith('\\') -or
    !(Test-Path -LiteralPath $native -PathType Leaf) -or
    !(Test-Path -LiteralPath (Join-Path $InstalledApp 'UltimateAIPlayer.exe') -PathType Leaf)) {
    throw 'Укажите локальную папку установленного Ultimate AI Player с Native Messaging Host.'
}
$null = [IO.Directory]::CreateDirectory($configuration)
foreach ($target in $targets) {
    $manifest = Join-Path $configuration ($target.Browser + '.json')
    $registered = Read-Registration $target.Path
    if ($registered -and $registered -ne $manifest) {
        throw 'Эта регистрация Native Messaging принадлежит другой установке.'
    }
}
foreach ($browser in @('chromium', 'firefox')) {
    $manifest = Join-Path $configuration "$browser.json"
    $next = Join-Path $configuration ([Guid]::NewGuid().ToString('N') + '.tmp')
    $data = @{ name = $hostName; description = 'Ultimate AI Player Native Messaging'; path = $native; type = 'stdio' }
    if ($browser -eq 'firefox') { $data.allowed_extensions = @($firefoxId) }
    else { $data.allowed_origins = @("chrome-extension://$chromiumId/") }
    try {
        [IO.File]::WriteAllText($next, ($data | ConvertTo-Json -Compress))
        [IO.File]::Move($next, $manifest, $true)
    } finally {
        [IO.File]::Delete($next)
    }
}
foreach ($target in $targets) {
    $key = New-Item -Path $target.Path -Force
    $key.SetValue('', (Join-Path $configuration ($target.Browser + '.json')))
}
