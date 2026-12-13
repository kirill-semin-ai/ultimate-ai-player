#requires -Version 7.4
Set-StrictMode -Version Latest
$ErrorActionPreference = 'Stop'

function Assert-LocalDirectory([string]$Path) {
    if (![IO.Path]::IsPathFullyQualified($Path) -or $Path.StartsWith('\')) {
        throw 'Путь должен быть абсолютным и локальным.'
    }
    $full = [IO.Path]::GetFullPath($Path)
    $root = [IO.Path]::GetPathRoot($full)
    if ($IsWindows -and (($full.Substring($root.Length).Contains(':')) -or
        ([IO.DriveInfo]::new($root)).DriveType -eq [IO.DriveType]::Network)) {
        throw 'Сетевые диски и альтернативные потоки запрещены.'
    }
    for ($dir = [IO.DirectoryInfo]::new($full); $dir; $dir = $dir.Parent) {
        if (($dir.Exists -or $dir.LinkTarget) -and ($dir.Attributes -band [IO.FileAttributes]::ReparsePoint)) {
            throw 'Точка повторной обработки в пути установки или пакета.'
        }
    }
    $full
}

function Get-TreeEntries([string]$Path) {
    if (![IO.Directory]::Exists($Path)) { return }
    foreach ($item in Get-ChildItem -LiteralPath $Path -Force) {
        if ($item.Attributes -band [IO.FileAttributes]::ReparsePoint) {
            throw 'Ссылки внутри приложения или пакета запрещены.'
        }
        $item
        if ($item.PSIsContainer) { Get-TreeEntries $item.FullName }
    }
}

function Get-TreeManifest([string]$Path) {
    if (![IO.Directory]::Exists($Path)) { return $null }
    $names = [Collections.Generic.SortedDictionary[string,string]]::new([StringComparer]::Ordinal)
    foreach ($item in Get-TreeEntries $Path) {
        $name = [IO.Path]::GetRelativePath($Path, $item.FullName).Replace('\','/')
        if ($item.PSIsContainer) {
            $names["$name/"] = ''
        } else {
            $names[$name] = (Get-FileHash -Algorithm SHA256 -LiteralPath $item.FullName).Hash.ToLowerInvariant()
        }
    }
    ConvertTo-Json -InputObject $names -Compress
}

function Get-TextSignature([string]$Text) {
    [Convert]::ToHexString([Security.Cryptography.SHA256]::HashData([Text.Encoding]::UTF8.GetBytes($Text)))
}

function Get-TreeSignature([string]$Path) {
    if (Test-Path -LiteralPath $Path) { $null = Assert-LocalDirectory $Path }
    $manifest = Get-TreeManifest $Path
    if ($null -eq $manifest) {
        if (Test-Path -LiteralPath $Path) { throw 'Вместо папки приложения обнаружен файл.' }
        return ''
    }
    Get-TextSignature $manifest
}

function Assert-TrustedRuntimeScripts([string]$AppPath) {
    if (!$IsWindows) { return }
    $scripts = @('Session/Prepare-Cinema.ps1', 'Session/Baseline/scripts/Config.psm1')
    foreach ($relative in $scripts) {
        $path = Join-Path $AppPath $relative
        if (![IO.File]::Exists($path)) { continue }
        $zone = Get-Item -LiteralPath $path -Stream Zone.Identifier -ErrorAction SilentlyContinue
        if ($zone -and ($zone.Length -gt 4096 -or
            (Get-Content -LiteralPath $path -Stream Zone.Identifier -Raw) -match '(?m)^\s*ZoneId\s*=\s*[34]\s*$')) {
            throw "[UAI-INSTALL-ZONE] Windows пометила скрипт пакета как загруженный из интернета. Сверьте SHA-256 ZIP, снимите метку с проверенного ZIP командой Unblock-File и распакуйте его в новую папку."
        }
    }
}

function Read-Package([string]$PackageRoot) {
    $base = Assert-LocalDirectory $PackageRoot
    $app = Assert-LocalDirectory (Join-Path $base 'app')
    $manifest = Join-Path $base 'package-manifest.json'
    $file = Get-Item -LiteralPath $manifest -Force
    if ($file.Attributes -band [IO.FileAttributes]::ReparsePoint -or $file.Length -gt 4MB) {
        throw 'Манифест пакета недействителен.'
    }
    $manifestText = [IO.File]::ReadAllText($manifest)
    if (![IO.File]::Exists((Join-Path $app 'UltimateAIPlayer.exe')) -or
        (Get-TreeManifest $app) -cne $manifestText) {
        throw 'Файлы пакета не соответствуют манифесту SHA-256.'
    }
    Assert-TrustedRuntimeScripts $app
    [pscustomobject]@{ Base = $base; Path = $app; Signature = Get-TextSignature $manifestText }
}

function Get-LatestTransaction([string]$Root) {
    $txs = Assert-LocalDirectory (Join-Path $Root 'transactions')
    if (![IO.Directory]::Exists($txs)) { return }
    $items = foreach ($dir in Get-ChildItem -LiteralPath $txs -Directory -Force) {
        if ($dir.Name -cnotmatch '^\d{17}-[a-f0-9]{32}$') { continue }
        $null = Assert-LocalDirectory $dir.FullName
        $journal = Join-Path $dir.FullName 'journal.json'
        if (![IO.File]::Exists($journal) -or [IO.File]::Exists((Join-Path $dir.FullName 'restored'))) { continue }
        $item = Get-Item -LiteralPath $journal -Force
        if ($item.Length -gt 4096 -or $item.Attributes -band [IO.FileAttributes]::ReparsePoint) {
            throw 'Журнал установки недействителен.'
        }
        $data = [IO.File]::ReadAllText($journal) | ConvertFrom-Json -AsHashtable
        if ($data.Before -cnotmatch '^(|[A-F0-9]{64})$' -or $data.After -cnotmatch '^[A-F0-9]{64}$') {
            throw 'Неверные контрольные суммы в журнале установки.'
        }
        [pscustomobject]@{
            Location = $dir.FullName
            Before = [string]$data.Before
            After = [string]$data.After
            Committed = [IO.File]::Exists((Join-Path $dir.FullName 'committed'))
            UndoStarted = [IO.File]::Exists((Join-Path $dir.FullName 'undo-started'))
        }
    }
    $items | Sort-Object Location -Descending | Select-Object -First 1
}

function Write-State([string]$Path, [string]$Text = '') {
    $file = [IO.File]::Open($Path, [IO.FileMode]::CreateNew, [IO.FileAccess]::Write, [IO.FileShare]::None)
    try {
        $file.Write([Text.Encoding]::UTF8.GetBytes($Text))
        $file.Flush($true)
    } finally { $file.Dispose() }
}

function Enter-LauncherLock([string]$Root) {
    $null = [IO.Directory]::CreateDirectory($Root)
    $file = [IO.FileInfo]::new((Join-Path $Root 'install.lock'))
    if (($file.Exists -or $file.LinkTarget) -and ($file.Attributes -band [IO.FileAttributes]::ReparsePoint)) {
        throw 'Локальный файл блокировки изменён.'
    }
    [IO.File]::Open($file.FullName, [IO.FileMode]::OpenOrCreate, [IO.FileAccess]::ReadWrite, [IO.FileShare]::None)
}

function Restore-Launcher([string]$Root, $Transaction, [switch]$Apply) {
    $app = Join-Path $Root 'app'
    $backup = Join-Path $Transaction.Location 'before'
    $discard = Join-Path $Transaction.Location 'discard'
    $current = Get-TreeSignature $app
    $saved = Get-TreeSignature $backup
    $old = $Transaction.Before
    $new = $Transaction.After

    if ($current -cnotin @('', $old, $new) -or ($saved -and $saved -cne $old) -or
        ($old -and $current -cne $old -and $saved -cne $old) -or
        ($Transaction.Committed -and !$Transaction.UndoStarted -and $current -cne $new)) {
        throw 'Изменения файлов или резервной копии блокируют откат. Сохраните эти файлы отдельно.'
    }
    if (!$Apply) { return }
    if (!$Transaction.UndoStarted) { Write-State (Join-Path $Transaction.Location 'undo-started') }
    if ($current -ceq $new) { [IO.Directory]::Move($app, $discard) }
    if ($saved -and $current -cne $old) { [IO.Directory]::Move($backup, $app) }
    if ((Get-TreeSignature $app) -cne $old) { throw 'Контрольная сумма после отката отличается.' }
    Write-State (Join-Path $Transaction.Location 'restored')
}

function Invoke-LauncherInstall {
    [CmdletBinding()]
    param(
        [Parameter(Mandatory)][string]$PackageRoot,
        [Parameter(Mandatory)][string]$InstallRoot,
        [switch]$Apply,
        [switch]$RecoverInterrupted
    )
    $root = Assert-LocalDirectory $InstallRoot
    $package = Read-Package $PackageRoot
    $app = Join-Path $root 'app'
    $rootPrefix = $root.TrimEnd([IO.Path]::DirectorySeparatorChar) + [IO.Path]::DirectorySeparatorChar
    $packagePrefix = $package.Base.TrimEnd([IO.Path]::DirectorySeparatorChar) + [IO.Path]::DirectorySeparatorChar
    if ($packagePrefix.StartsWith($rootPrefix, [StringComparison]::OrdinalIgnoreCase) -or
        $rootPrefix.StartsWith($packagePrefix, [StringComparison]::OrdinalIgnoreCase)) {
        throw 'Распакуйте пакет вне папки установки.'
    }
    $lock = $null
    if ($Apply) { $lock = Enter-LauncherLock $root }
    try {
        $last = Get-LatestTransaction $root
        if ($last -and (!$last.Committed -or $last.UndoStarted)) {
            if (!$Apply -or !$RecoverInterrupted) {
                throw 'Предыдущая операция прервана. Выполните Rollback-Launcher.ps1 -Apply.'
            }
            Restore-Launcher $root $last -Apply
            $last = Get-LatestTransaction $root
            if ($last -and (!$last.Committed -or $last.UndoStarted)) {
                throw 'Обнаружено несколько прерванных операций. Проверьте резервные копии.'
            }
        }
        $before = Get-TreeSignature $app
        if (($last -and $before -cne $last.After) -or (!$last -and $before)) {
            throw 'Найдены изменения вне установщика. Сохраните их перед обновлением.'
        }
        if ($before -ceq $package.Signature) { 'Эта сборка уже установлена.'; return }
        if (!$Apply) { "Dry Run. Приложение будет установлено в $app."; return }

        $id = [DateTime]::UtcNow.ToString('yyyyMMddHHmmssfff') + '-' + [Guid]::NewGuid().ToString('N')
        $tx = Assert-LocalDirectory (Join-Path $root "transactions/$id")
        $next = Join-Path $tx 'next'
        $null = [IO.Directory]::CreateDirectory($tx)
        try {
            Copy-Item -LiteralPath $package.Path -Destination $next -Recurse -Force
            if ((Get-TreeSignature $next) -cne $package.Signature) { throw 'Копия приложения повреждена.' }
            Assert-TrustedRuntimeScripts $next
            $journal = Join-Path $tx 'journal.json'
            Write-State ($journal + '.pending') (@{ Before = $before; After = $package.Signature } | ConvertTo-Json -Compress)
            [IO.File]::Move(($journal + '.pending'), $journal)
        } catch {
            if (![IO.File]::Exists((Join-Path $tx 'journal.json'))) {
                Remove-Item -LiteralPath $tx -Recurse -Force
            }
            throw
        }
        try {
            if ((Get-TreeSignature $app) -cne $before) { throw 'Файлы приложения изменились во время подготовки.' }
            if ($before) { [IO.Directory]::Move($app, (Join-Path $tx 'before')) }
            [IO.Directory]::Move($next, $app)
            Write-State (Join-Path $tx 'committed')
        } catch {
            $pending = Get-LatestTransaction $root
            Restore-Launcher $root $pending -Apply
            throw
        }
        "Установлено. Запустите $(Join-Path $app 'UltimateAIPlayer.exe')"
    } finally { if ($lock) { $lock.Dispose() } }
}

function Invoke-LauncherRollback {
    [CmdletBinding()]
    param([Parameter(Mandatory)][string]$InstallRoot, [switch]$Apply)
    $root = Assert-LocalDirectory $InstallRoot
    if (![IO.Directory]::Exists($root)) { 'Установка отсутствует.'; return }
    $lock = $null
    if ($Apply) { $lock = Enter-LauncherLock $root }
    try {
        $last = Get-LatestTransaction $root
        if (!$last) { 'Операций для отката нет.'; return }
        Restore-Launcher $root $last -Apply:$Apply
        if ($Apply) { 'Предыдущее состояние лаунчера восстановлено.' }
        else { 'Dry Run. Предыдущее состояние лаунчера доступно для восстановления.' }
    } finally { if ($lock) { $lock.Dispose() } }
}

Export-ModuleMember -Function Invoke-LauncherInstall, Invoke-LauncherRollback, Get-TreeManifest
