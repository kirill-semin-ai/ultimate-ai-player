#requires -Version 5.1
<#
.SYNOPSIS
Автономные регрессионные проверки установки. Работают только со своим тестовым каталогом.
#>
[CmdletBinding()]
param()

$ErrorActionPreference = 'Stop'
$project = Split-Path -Parent $PSScriptRoot
$work = Join-Path $project ('output/qa-' + [Guid]::NewGuid().ToString('N'))
$player = Join-Path $work 'Плеер с пробелами'
$anime = Join-Path $player 'animejanai/animejanai.conf'
$mpv = Join-Path $player 'portable_config/mpv.conf'
$transactions = Join-Path $player '.ultimate-ai/transactions'
$utf8 = New-Object System.Text.UTF8Encoding($false)
$engine = (Get-Process -Id $PID).Path
$checks = 0

function Check([bool] $Condition, [string] $Name) {
    if (-not $Condition) { throw "FAIL $Name" }
    $script:checks++
    Write-Host "PASS $Name"
}
function Put([string] $File, [string] $Body) {
    [void][IO.Directory]::CreateDirectory([IO.Path]::GetDirectoryName($File))
    [IO.File]::WriteAllText($File, $Body, $utf8)
}
function Digest([string] $File) {
    (Get-FileHash -LiteralPath $File -Algorithm SHA256).Hash
}
function Snapshot {
    $items = foreach ($item in Get-ChildItem -LiteralPath $player -Force -Recurse | Sort-Object FullName) {
        $name = $item.FullName.Substring($player.Length)
        if ($item.PSIsContainer) { "D $name" } else { "F $name $(Digest $item.FullName)" }
    }
    $items -join "`n"
}
function Invoke-Entry([string] $File, [string[]] $Arguments, [switch] $ShouldFail) {
    $scriptFile = Join-Path $project $File
    # Отдельный процесс проверяет реальный exit code команды. stdout и stderr
    # остаются только в каталоге теста; ожидаемая ошибка в PS 5.1 не прерывает раннер.
    $stdoutFile = Join-Path $work 'stdout.txt'
    $stderrFile = Join-Path $work 'stderr.txt'
    & $engine -NoLogo -NoProfile -NonInteractive -File $scriptFile @Arguments >$stdoutFile 2>$stderrFile
    $result = $LASTEXITCODE
    if (($result -ne 0) -ne $ShouldFail.IsPresent) {
        $out = [IO.File]::ReadAllText($stdoutFile)
        $err = [IO.File]::ReadAllText($stderrFile)
        throw "$File returned $result, expected failure=$($ShouldFail.IsPresent)`n$out`n$err"
    }
}
$complete = $false
try {
    [void][IO.Directory]::CreateDirectory($player)
    $parseErrors = @(
        $sources = @(Get-ChildItem -LiteralPath $project -File)
        $sources += @(Get-ChildItem -LiteralPath (Join-Path $project 'scripts'),(Join-Path $project 'tests') -Recurse -File)
        foreach ($file in ($sources | Where-Object { $_.Extension -in '.ps1','.psm1' })) {
            $tokens = $null
            $errors = $null
            [void][Management.Automation.Language.Parser]::ParseFile($file.FullName, [ref]$tokens, [ref]$errors)
            foreach ($issue in $errors) { "$($file.Name), $($issue.Extent.StartLineNumber): $issue" }
        }
    )
    Check ($parseErrors.Count -eq 0) ("Синтаксис PowerShell. " + ($parseErrors -join "`n"))

    $version = Join-Path $player 'version.txt'
    Put $version '3.13.0'
    # Маркеры присутствия файлов. Раннер никогда не запускает этот mpv и не загружает DLL.
    foreach ($relative in @('mpv.exe','portable_config/mpv-animejanai.conf',
        'portable_config/scripts/animejanai_backend.lua','animejanai/inference/aji.dll')) {
        Put (Join-Path $player $relative) 'QA fixture'
    }
    foreach ($folder in @('animejanai/onnx','animejanai/rife')) {
        [void][IO.Directory]::CreateDirectory((Join-Path $player $folder))
    }

    # CRLF, UTF-8 BOM, непрерывная строка без EOL и настоящий пользовательский слот.
    $baseline = @('[global]','config_version=3','backend=CUDA','default_slot=1',
        '[slot_1]','profile_name=Моё аниме','chain_1_model_1_name=На месте',
        '[slot_2]','profile_name=New Profile') -join "`r`n"
    [IO.File]::WriteAllText($anime,$baseline,(New-Object System.Text.UTF8Encoding($true)))
    $mpvInput = @('include="~~/mpv-animejanai.conf"', 'profile = animejanai',
        'inverse-tone-mapping=yes','target-peak=700','# Пользовательская строка', '[myprofile]',
        'volume=42') -join "`r`n"
    Put $mpv $mpvInput
    $animeBefore = Digest $anime
    $mpvBefore = Digest $mpv
    $installArgs = @('-PlayerRoot',$player,'-Profile','Native4KHDR')
    $rollbackArgs = @('-PlayerRoot',$player)

    $before = Snapshot
    Invoke-Entry 'Install.ps1' $installArgs
    Check ((Snapshot) -ceq $before) 'Dry Run без записи в целевую установку'

    Put $version '3.12.7'
    $wrongVersion = Snapshot
    Invoke-Entry 'Install.ps1' ($installArgs + '-Apply') -ShouldFail
    Check ((Snapshot) -ceq $wrongVersion) 'Несовместимая версия не меняет конфигурацию'
    Put $version '3.13.0'

    Put $mpv ("icc-profile=screen.icc`r`n" + $mpvInput)
    $iccConflict = Snapshot
    Invoke-Entry 'Install.ps1' ($installArgs + '-Apply') -ShouldFail
    Check ((Snapshot) -ceq $iccConflict) 'Настроенный ICC блокирует конфликтующее применение HDR'
    Put $mpv $mpvInput

    Invoke-Entry 'Install.ps1' ($installArgs + '-Apply')
    $journals = @(Get-ChildItem -LiteralPath $transactions -Directory)
    Check ($journals.Count -eq 1) 'Одна транзакция после установки'
    $journal = $journals[0].FullName
    $backup = Join-Path $journal 'animejanai.conf.bak'
    Check ((Digest $backup) -ceq $animeBefore -and (Digest (Join-Path $journal 'mpv.conf.bak')) -ceq $mpvBefore) 'Резервные копии побайтно совпадают с исходными'
    $active = [IO.File]::ReadAllText($anime)
    $slot = [regex]::Match($active,'(?ms)^\[slot_1\]\r?\n(?<body>.*?)(?:^\[|\z)').Groups['body'].Value
    Check ($slot.Contains('profile_name=Моё аниме') -and $slot.Contains('chain_1_model_1_name=На месте')) 'Рабочий слот аниме сохранён'
    $activeMpv = [IO.File]::ReadAllText($mpv)
    Check ($activeMpv.StartsWith('include="~~/mpv-animejanai.conf"',[StringComparison]::Ordinal)) 'Первая опция mpv.conf без BOM сохранена'
    $managedOptions = [regex]::Match($activeMpv,'(?ms)^# ULTIMATE-AI COLOR BEGIN [^\n]+\n(?<body>.*?)^# ULTIMATE-AI COLOR END').Groups['body'].Value
    Check ($managedOptions -match '(?m)^target-colorspace-hint-mode=source\r?$' -and
        $managedOptions -match '(?m)^target-peak=auto\r?$' -and
        $managedOptions -match '(?m)^inverse-tone-mapping=no\r?$' -and
        $managedOptions -match '(?m)^vf-remove=@aji\r?$' -and
        $activeMpv -notmatch '(?m)^vf-add=') 'Native4KHDR отключает @aji и использует цвет исходника'
    $appliedAnime = Digest $anime
    $appliedMpv = Digest $mpv
    Check ($appliedAnime -cne $animeBefore -or $appliedMpv -cne $mpvBefore) 'Apply действительно изменил настройки'

    Invoke-Entry 'Install.ps1' ($installArgs + '-Apply')
    Check ((Digest $anime) -ceq $appliedAnime -and (Digest $mpv) -ceq $appliedMpv -and
        @(Get-ChildItem -LiteralPath $transactions -Directory).Count -eq 1) 'Повторный Apply идемпотентен'
    Invoke-Entry 'Rollback.ps1' $rollbackArgs
    Check ((Digest $anime) -ceq $appliedAnime -and (Digest $mpv) -ceq $appliedMpv) 'Rollback по умолчанию читает без записи'

    $validBackup = [IO.File]::ReadAllBytes($backup)
    Put $backup 'Проверка испорченной копии'
    Invoke-Entry 'Rollback.ps1' ($rollbackArgs + '-Apply') -ShouldFail
    Check ((Digest $anime) -ceq $appliedAnime -and (Digest $mpv) -ceq $appliedMpv) 'Повреждённая резервная копия блокирует обе замены'
    [IO.File]::WriteAllBytes($backup,$validBackup)

    $validMpv = [IO.File]::ReadAllBytes($mpv)
    [IO.File]::AppendAllText($mpv,"`n# Новая ручная правка",$utf8)
    $driftMpv = Digest $mpv
    Invoke-Entry 'Rollback.ps1' ($rollbackArgs + '-Apply') -ShouldFail
    Check ((Digest $anime) -ceq $appliedAnime -and (Digest $mpv) -ceq $driftMpv) 'Ручные изменения после Apply защищены'
    [IO.File]::WriteAllBytes($mpv,$validMpv)

    # Снимок после аварийного завершения между первой и второй заменой.
    [IO.File]::Delete((Join-Path $journal 'complete'))
    [IO.File]::WriteAllBytes($mpv,[IO.File]::ReadAllBytes((Join-Path $journal 'mpv.conf.bak')))
    $partial = Snapshot
    Invoke-Entry 'Install.ps1' ($installArgs + '-Apply') -ShouldFail
    Check ((Snapshot) -ceq $partial) 'Незавершённый Apply сохраняется до явного отката'
    Invoke-Entry 'Rollback.ps1' ($rollbackArgs + '-Apply')
    Check ((Digest $anime) -ceq $animeBefore -and (Digest $mpv) -ceq $mpvBefore) 'Оба восстановленных после прерывания файла побайтно совпадают с исходниками'
    $complete = $true
    Write-Host "$checks проверок пройдено."
} finally {
    if ($complete) {
        [IO.Directory]::Delete($work, $true)
    } else {
        Write-Warning "Оставлены тестовые данные: $work"
    }
}
