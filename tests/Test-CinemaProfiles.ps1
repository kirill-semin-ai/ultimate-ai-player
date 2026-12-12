#requires -Version 7.4
[CmdletBinding()]
param([string]$InstallModelRoot)

$ErrorActionPreference = 'Stop'
$project = Split-Path -Parent $PSScriptRoot
$module = Import-Module (Join-Path $project 'scripts/Config.psm1') -Force -PassThru
$catalog = Get-Content -LiteralPath (Join-Path $project 'profiles/catalog.json') -Raw | ConvertFrom-Json -AsHashtable
function Check-Cinema([bool]$Condition,[string]$Case) {
    if (!$Condition) { throw "FAIL $Case" }
    Write-Host "PASS $Case"
}
function Get-TargetFps($Definition,[double]$Fps) {
    for ($i = 1; $i -le 3; $i++) {
        $prefix = "chain_${i}_"
        if (!$Definition.settings.Contains($prefix+'min_fps')) { break }
        if ($Fps -lt [double]$Definition.settings[$prefix+'min_fps'] -or $Fps -gt [double]$Definition.settings[$prefix+'max_fps']) { continue }
        if ($Definition.settings[$prefix+'rife'] -ne 'yes') { return $Fps }
        return $Fps * [double]$Definition.settings[$prefix+'rife_factor_numerator'] / [double]$Definition.settings[$prefix+'rife_factor_denominator']
    }
}
$def = $catalog.CinemaBalanced
$basis = $catalog.CinemaHeavyAfter48
Check-Cinema (!$def.stagingOnly -and $def.requireNativeCuda -and $def.defaultColorMode -eq 'InstalledColor' -and
    ($def.models -join ',') -ceq ($basis.models -join ',')) 'CinemaBalanced сохраняет модели и использует Native CUDA'
foreach ($key in $basis.settings.Keys) {
    if ($key -notmatch '^chain_1_' -or $key -in @('chain_1_min_fps','chain_1_max_fps')) { continue }
    Check-Cinema ($def.settings[$key] -ceq $basis.settings[$key]) "CinemaBalanced сохраняет $key"
}
Check-Cinema (!($def.settings.Keys -match 'temporal|sharp|deband')) 'В цепочке CinemaBalanced нет Temporal Fix и резкости'
Check-Cinema ($catalog.CinemaUltra.archived) 'CinemaUltra хранится в истории'
$sources = @(23.975,23.976,(24000/1001),24,24.001,25,29.97,30)
$targets = @(23.975,47.952,(48000/1001),48,24.001,25,29.97,30)
for ($i=0; $i -lt $sources.Count; $i++) {
    $target = Get-TargetFps $def $sources[$i]
    Check-Cinema ([math]::Abs($target - $targets[$i]) -lt 0.000001) "CinemaBalanced $($sources[$i]) → $target FPS"
}

$originalMpv = @'
include="~~/mpv-animejanai.conf"
profile=animejanai
target-peak=700
deband=yes
target-trc=auto
target-colorspace-hint-mode=source
icc-profile-auto=yes
glsl-shader="~~/colors.hook"
[myhdr]
profile-cond=p['video-params/gamma'] == 'pq'
target-peak=700
'@
$originalAji = @'
[global]
config_version=3
backend=CUDA
default_slot=1
[slot_1]
profile_name=My anime
chain_1_rife_factor_numerator=3
chain_1_rife_factor_denominator=2
[slot_2]
profile_name=My film
[slot_9]
profile_name=New Profile
'@
function Plan-Balanced($Mpv,$Aji) {
    & $module {
        param($Mpv,$Aji)
        $d = (Read-PackageJson 'profiles/catalog.json').CinemaBalanced
        $a = New-SlotPlan $Aji $d 'CinemaBalanced'
        $m = New-CinemaMpvPlan $Mpv $d 'CinemaBalanced' $a.Slot $null
        [pscustomobject]@{ Aji=$a.Text; Mpv=$m.Text; Slot=$a.Slot }
    } $Mpv $Aji
}
$old = & $module {
    param($Mpv,$Aji)
    $catalog = Read-PackageJson 'profiles/catalog.json'
    $ultra = New-SlotPlan $Aji $catalog.CinemaUltra 'CinemaUltra'
    $ultraMpv = New-CinemaMpvPlan $Mpv $catalog.CinemaUltra 'CinemaUltra' $ultra.Slot $null
    $legacy = $catalog.CinemaBalanced
    $legacy.settings.chain_1_min_fps = '23'
    $legacy.settings.chain_1_max_fps = '30'
    $legacy.PSObject.Properties.Remove('cinemaSessionOptions')
    $balanced = New-SlotPlan $ultra.Text $legacy 'CinemaBalanced'
    $balancedMpv = New-CinemaMpvPlan $ultraMpv.Text $legacy 'CinemaBalanced' $balanced.Slot $null
    [pscustomobject]@{ Aji=$balanced.Text; Mpv=$balancedMpv.Text; Slot=$balanced.Slot }
} $originalMpv $originalAji
$first = Plan-Balanced $originalMpv $originalAji
$updated = Plan-Balanced $old.Mpv $old.Aji
Check-Cinema ($first.Slot -eq 9 -and $updated.Slot -eq $old.Slot) 'Чистая установка занимает один слот, обновление переиспользует старый'
$oldPrefix = $old.Aji.Substring(0,$old.Aji.IndexOf("[slot_$($old.Slot)]"))
Check-Cinema ($updated.Aji.StartsWith($oldPrefix,[StringComparison]::Ordinal)) 'Сохранены default_slot, аниме 3:2, пользовательский кино-слот и установленный Ultra'
$oldMpvPrefix = $old.Mpv.Substring(0,$old.Mpv.IndexOf('# ULTIMATE-AI CINEMA CinemaBalanced BEGIN'))
Check-Cinema ($updated.Mpv.StartsWith($oldMpvPrefix,[StringComparison]::Ordinal)) 'Сохранены исходные HDR, deband, ICC и shader вне CinemaBalanced'
Check-Cinema ($updated.Mpv -match '(?m)^hwdec=nvdec\ndeband=no\ntarget-peak=700\n\[ultimate-ai-cinema-balanced-active\]' -and
    $updated.Mpv -match 'lib=~~/../animejanai/inference/aji_cuda.dll') 'Параметры рендера применяются в секции кино и используется CUDA-only shim'
$third = Plan-Balanced $updated.Mpv $updated.Aji
Check-Cinema ($third.Aji -ceq $updated.Aji -and $third.Mpv -ceq $updated.Mpv) 'Повторная установка CinemaBalanced идемпотентна'

if ($InstallModelRoot) {
    # ModelRoot points to an existing installation's animejanai folder. The
    # test copies two verified weights locally and never loads placeholder DLLs.
    $folder = Join-Path $project ('output/cinema-test-' + [Guid]::NewGuid().ToString('N'))
    function Put-Fixture([string]$Relative,[string]$Data) {
        $full = Join-Path $folder $Relative
        [void][IO.Directory]::CreateDirectory([IO.Path]::GetDirectoryName($full))
        [IO.File]::WriteAllText($full,$Data,[Text.UTF8Encoding]::new($false))
    }
    try {
        Put-Fixture 'version.txt' '3.13.0'
        Put-Fixture 'mpvnet.exe' 'fixture'
        Put-Fixture 'Фильм с пробелами.mkv' 'fixture'
        Put-Fixture 'portable_config/mpv-animejanai.conf' 'fixture'
        Put-Fixture 'portable_config/scripts/animejanai_backend.lua' 'fixture'
        Put-Fixture 'animejanai/inference/aji.dll' 'fixture'
        Put-Fixture 'animejanai/inference/aji_cuda.dll' 'fixture'
        Put-Fixture 'portable_config/mpv.conf' $originalMpv
        Put-Fixture 'animejanai/animejanai.conf' $originalAji
        foreach ($dir in 'onnx','rife') {
            [void][IO.Directory]::CreateDirectory((Join-Path $folder "animejanai/$dir"))
        }
        $models = $catalog.CinemaBalanced.models
        foreach ($model in $models) {
            [IO.File]::Copy((Join-Path $InstallModelRoot $model),(Join-Path $folder "animejanai/$model"))
        }
        $argsForPlayer = @{PlayerRoot=$folder}
        $fileA = Join-Path $folder 'animejanai/animejanai.conf'
        $fileM = Join-Path $folder 'portable_config/mpv.conf'
        $shaA = (Get-FileHash -LiteralPath $fileA).Hash
        $shaM = (Get-FileHash -LiteralPath $fileM).Hash
        & (Join-Path $project 'Install.ps1') @argsForPlayer
        Check-Cinema (!(Test-Path -LiteralPath (Join-Path $folder '.ultimate-ai')) -and
            (Get-FileHash -LiteralPath $fileA).Hash -eq $shaA -and (Get-FileHash -LiteralPath $fileM).Hash -eq $shaM) 'Dry Run полного кино-установщика сохраняет байты'
        & (Join-Path $project 'Install.ps1') @argsForPlayer -Apply
        Check-Cinema ([IO.File]::ReadAllText($fileM).Contains('[ultimate-ai-cinema-balanced]') -and
            ![IO.File]::ReadAllText($fileM).Contains('[ultimate-ai-cinema-ultra]')) 'Apply по умолчанию устанавливает только CinemaBalanced'
        $launch = & $module {
            param($Root)
            Get-CinemaLaunchPlan $Root 'CinemaBalanced' (Join-Path $Root 'Фильм с пробелами.mkv')
        } $folder
        Check-Cinema ($launch.Arguments -contains '--process-instance=multi' -and
            $launch.Arguments -contains '--script-opts-append=ultimate-ai-cinema=CinemaBalanced' -and
            $launch.Arguments -contains "--config-dir=$($launch.Config)" -and
            $launch.Arguments -contains '--deband=no' -and $launch.Arguments -contains '--target-peak=700' -and
            !($launch.Arguments -like '--glsl-shader*') -and
            $launch.Arguments[-1].EndsWith('Фильм с пробелами.mkv')) 'Play выбирает проверенный слот, конфигурацию и локальный файл'
        $appliedAji = [IO.File]::ReadAllBytes($fileA)
        $damaged = [IO.File]::ReadAllText($fileA).Replace('chain_1_rife_factor_numerator=2','chain_1_rife_factor_numerator=6')
        [IO.File]::WriteAllText($fileA,$damaged,[Text.UTF8Encoding]::new($false))
        $refused = $false
        try {
            $null = & $module {
                param($Root)
                Get-CinemaLaunchPlan $Root 'CinemaBalanced' (Join-Path $Root 'Фильм с пробелами.mkv')
            } $folder
        } catch { $refused = $_.Exception.Message -like '*кино-слот*' }
        Check-Cinema $refused 'Play отклоняет вручную подменённый кино-слот'
        [IO.File]::WriteAllBytes($fileA,$appliedAji)
        & (Join-Path $project 'Rollback.ps1') @argsForPlayer -Apply
        Check-Cinema ((Get-FileHash -LiteralPath $fileA).Hash -eq $shaA -and
            (Get-FileHash -LiteralPath $fileM).Hash -eq $shaM) 'Откат чистой установки восстанавливает оба исходных файла'

        Put-Fixture 'portable_config/mpv.conf' $old.Mpv
        Put-Fixture 'animejanai/animejanai.conf' $old.Aji
        & (Join-Path $project 'Install.ps1') @argsForPlayer -Apply
        Check-Cinema ([IO.File]::ReadAllText($fileA) -ceq $updated.Aji -and
            [IO.File]::ReadAllText($fileM) -ceq $updated.Mpv) 'Обновление реального пути установки переиспользует слот версии 0.1.2'
        & (Join-Path $project 'Rollback.ps1') @argsForPlayer -Apply
        Check-Cinema ([IO.File]::ReadAllText($fileA) -ceq $old.Aji -and
            [IO.File]::ReadAllText($fileM) -ceq $old.Mpv) 'Откат обновления побайтно восстанавливает 0.1.2'
    } finally {
        if ([IO.Directory]::Exists($folder)) { [IO.Directory]::Delete($folder,$true) }
    }
}
