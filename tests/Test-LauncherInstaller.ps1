#requires -Version 7.4
$ErrorActionPreference = 'Stop'
$repo = Split-Path $PSScriptRoot -Parent
Import-Module (Join-Path $repo 'launcher/Installer/Launcher.Install.psm1') -Force
$root = Join-Path ([IO.Path]::GetTempPath()) ('ultimate-ai-install-test-' + [Guid]::NewGuid().ToString('N'))
$install = Join-Path $root 'launcher'
$app = Join-Path $install 'app/UltimateAIPlayer.exe'
$baseline = Join-Path $root 'mpv/portable_config/mpv.conf'
$checkCount = 0
function Check([bool]$Condition, [string]$Case) {
    if (!$Condition) { throw "FAIL $Case" }
    $script:checkCount++
    "PASS $Case"
}
function New-Package([string]$Name, [byte[]]$Contents) {
    $package = Join-Path $root $Name
    $payload = Join-Path $package 'app'
    $null = [IO.Directory]::CreateDirectory($payload)
    [IO.File]::WriteAllBytes((Join-Path $payload 'UltimateAIPlayer.exe'), $Contents)
    [IO.File]::WriteAllText((Join-Path $package 'package-manifest.json'), (Get-TreeManifest $payload))
    $package
}
function Run-Install($Package, [switch]$Apply, [switch]$RecoverInterrupted) {
    & (Join-Path $repo 'Install-Launcher.ps1') -InstallRoot $install -PackageRoot $Package `
        -Apply:$Apply -RecoverInterrupted:$RecoverInterrupted | Out-Null
}
function Run-Rollback([switch]$Apply) {
    & (Join-Path $repo 'Rollback-Launcher.ps1') -InstallRoot $install -Apply:$Apply | Out-Null
}
try {
    $null = [IO.Directory]::CreateDirectory((Split-Path $baseline))
    [IO.File]::WriteAllBytes($baseline, [byte[]]@(239,187,191,13,10,255,0))
    $origin = (Get-FileHash -LiteralPath $baseline).Hash
    $one = New-Package 'first' ([byte[]]@(5,1,0,255))
    $two = New-Package 'update' ([byte[]]@(9,7,24,0,31))
    Run-Install $one
    Check (!(Test-Path -LiteralPath $install)) 'Dry Run не пишет файлы'
    $caught = $false
    $withinPackage = Join-Path $one 'app/nested'
    try { Invoke-LauncherInstall -PackageRoot $one -InstallRoot $withinPackage -Apply } catch { $caught = $true }
    Check ($caught -and !(Test-Path -LiteralPath $withinPackage)) 'Установка внутри пакета отклонена без записи'
    Run-Install $one -Apply
    $first = (Get-FileHash -LiteralPath $app).Hash
    Check ($first -ceq (Get-FileHash -LiteralPath (Join-Path $one 'app/UltimateAIPlayer.exe')).Hash) 'Чистая установка'
    Run-Install $one -Apply
    Check (@(Get-ChildItem -LiteralPath (Join-Path $install 'transactions')).Count -eq 1) 'Повтор идемпотентен'
    Run-Install $two -Apply
    $new = (Get-FileHash -LiteralPath $app).Hash
    Check ($new -cne $first) 'Установка новой сборки'
    Run-Install $two -Apply -RecoverInterrupted
    Check (((Get-FileHash -LiteralPath $app).Hash -ceq $new) -and
        @(Get-ChildItem -LiteralPath (Join-Path $install 'transactions') -Directory).Count -eq 2) `
        'Повтор с восстановлением оставляет завершённую установку без отката'
    Run-Rollback
    Check ((Get-FileHash -LiteralPath $app).Hash -ceq $new) 'Dry Run отката не пишет файлы'
    [IO.File]::WriteAllText($app, 'manual change')
    $caught = $false
    try { Run-Rollback -Apply } catch { $caught = $true }
    Check ($caught -and [IO.File]::ReadAllText($app) -ceq 'manual change') 'Откат защищает стороннюю правку'
    [IO.File]::Copy((Join-Path $two 'app/UltimateAIPlayer.exe'), $app, $true)
    Run-Rollback -Apply
    Check ((Get-FileHash -LiteralPath $app).Hash -ceq $first) 'Побайтовый откат обновления'
    Run-Install $two -Apply
    $transaction = Get-ChildItem -LiteralPath (Join-Path $install 'transactions') -Directory |
        Sort-Object Name -Descending | Select-Object -First 1
    Remove-Item -LiteralPath (Join-Path $transaction.FullName 'committed')
    [IO.Directory]::Move((Join-Path $install 'app'), (Join-Path $transaction.FullName 'discard'))
    [IO.File]::WriteAllText((Join-Path $transaction.FullName 'undo-started'), '')
    Run-Rollback -Apply
    Check ((Get-FileHash -LiteralPath $app).Hash -ceq $first) 'Восстановление после прерванного обмена каталогов'

    Run-Install $two -Apply
    $interrupted = Get-ChildItem -LiteralPath (Join-Path $install 'transactions') -Directory |
        Sort-Object Name -Descending | Select-Object -First 1
    Remove-Item -LiteralPath (Join-Path $interrupted.FullName 'committed')
    $restored = Join-Path $interrupted.FullName 'restored'
    $caught = $false
    try { Run-Install $two -Apply } catch { $caught = $_.Exception.Message -like '*Предыдущая операция прервана*' }
    Check ($caught -and !(Test-Path -LiteralPath $restored)) 'Обновление по умолчанию не восстанавливает прерванную транзакцию'
    $caught = $false
    try { Run-Install $two -RecoverInterrupted } catch { $caught = $_.Exception.Message -like '*Предыдущая операция прервана*' }
    Check ($caught -and !(Test-Path -LiteralPath $restored)) 'Dry Run с восстановлением оставляет прерванную транзакцию нетронутой'

    $heldLock = [IO.File]::Open((Join-Path $install 'install.lock'), [IO.FileMode]::Open, [IO.FileAccess]::ReadWrite, [IO.FileShare]::None)
    try {
        $caught = $false
        try { Run-Install $two -Apply -RecoverInterrupted } catch { $caught = $true }
        Check ($caught -and !(Test-Path -LiteralPath $restored) -and
            ((Get-FileHash -LiteralPath $app).Hash -ceq $new)) 'Блокировка установки защищает прерванную транзакцию'
    } finally { $heldLock.Dispose() }

    Run-Install $two -Apply -RecoverInterrupted
    Check ((Test-Path -LiteralPath $restored) -and ((Get-FileHash -LiteralPath $app).Hash -ceq $new)) `
        'Графический повтор восстанавливает журнал и снова устанавливает проверенный пакет'
    Run-Rollback -Apply
    Check ((Get-FileHash -LiteralPath $app).Hash -ceq $first) 'После восстановления доступен побайтовый откат к прежней версии'
    Run-Rollback -Apply
    Check (!(Test-Path -LiteralPath $app)) 'Откат чистой установки'
    Check ((Get-FileHash -LiteralPath $baseline).Hash -ceq $origin) 'Конфигурация 0.1.3 сохранена побайтно'
    [IO.File]::WriteAllText((Join-Path $one 'app/UltimateAIPlayer.exe'), 'tampered')
    $caught = $false
    try { Run-Install $one -Apply } catch { $caught = $true }
    Check ($caught -and !(Test-Path -LiteralPath $app)) 'Повреждённый пакет отклонён до установки'
} finally {
    Remove-Item -LiteralPath $root -Recurse -Force -ErrorAction SilentlyContinue
}
"$checkCount проверок пройдено."
