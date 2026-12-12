#requires -version 7.4
[CmdletBinding()]
param(
    [Parameter(Mandatory)][string]$Results,
    [string]$Ratings,
    [ValidateRange(2,20)][int]$MinRounds = 2,
    [ValidateRange(1,500)][double]$MaxAvSyncMs = 50
)

Set-StrictMode -Version Latest
$ErrorActionPreference = 'Stop'
$invariant = [Globalization.CultureInfo]::InvariantCulture
$categories = @('naturalness','artifactFreedom','textureStability','detail','motion','color')
$profilePath = Join-Path $PSScriptRoot 'profiles/catalog.json'
$colorsPath = Join-Path $PSScriptRoot 'profiles/colors.json'
$modelsPath = Join-Path $PSScriptRoot 'models/catalog.json'
$guardPath = Join-Path $PSScriptRoot 'scripts/sdr_guard.lua'
$profiles = Get-Content -LiteralPath $profilePath -Raw | ConvertFrom-Json -AsHashtable
$colors = Get-Content -LiteralPath $colorsPath -Raw | ConvertFrom-Json -AsHashtable
$modelPins = @{}
foreach ($model in (Get-Content -LiteralPath $modelsPath -Raw | ConvertFrom-Json).models) {
    $modelPins["$($model.directory)/$($model.file)"] = $model.sha256
}
$report = Get-Content -LiteralPath $Results -Raw | ConvertFrom-Json -AsHashtable

function Get-Number($Value) {
    $parsed = 0.0
    if ($null -ne $Value -and [double]::TryParse([string]$Value,[Globalization.NumberStyles]::Float,$invariant,[ref]$parsed) -and [double]::IsFinite($parsed)) {
        return $parsed
    }
    return $null
}
function Get-TimeKey($Value) {
    $number = Get-Number $Value
    if ($null -eq $number) { throw 'В отчёте или оценках отсутствует числовая граница участка.' }
    $number.ToString('R',$invariant)
}

if ($report.schemaVersion -ne 1 -or $report.clipSha256 -notmatch '^[0-9a-f]{64}$' -or !($report.runs -is [array])) {
    throw 'Ожидался results.json бенчмарка версии 1 с массивом runs и SHA-256 клипа.'
}
foreach ($snapshot in @{catalogSha256=$profilePath;colorsSha256=$colorsPath;guardSha256=$guardPath}.GetEnumerator()) {
    if ($report[$snapshot.Key] -ne (Get-FileHash -LiteralPath $snapshot.Value -Algorithm SHA256).Hash) {
        throw 'Каталоги профилей или правила SDR изменились, либо отчёт сформирован другой версией пакета. Повторите замеры.'
    }
}
$start = Get-TimeKey $report.startSeconds
$seconds = Get-TimeKey $report.measureSeconds
$warmup = Get-TimeKey $report.warmupSeconds
if ($report.startSeconds -lt 0 -or $report.warmupSeconds -lt 0 -or $report.measureSeconds -le 0) {
    throw 'Некорректный интервал.'
}

$scores = @{}
if ($Ratings) {
    foreach ($entry in (Import-Csv -LiteralPath $Ratings)) {
        if ($entry.clipSha256 -ine $report.clipSha256 -or (Get-TimeKey $entry.startSeconds) -ne $start -or
            (Get-TimeKey $entry.measureSeconds) -ne $seconds -or (Get-TimeKey $entry.warmupSeconds) -ne $warmup) {
            throw 'Строка оценок относится к другому клипу или другому интервалу.'
        }
        $key = "$($entry.profile)/$($entry.colorMode)"
        if ($scores.ContainsKey($key) -or !$profiles.Contains($entry.profile) -or !$colors.Contains($entry.colorMode)) {
            throw "Неизвестная или повторяющаяся строка оценок: $key"
        }
        if ($entry.accepted -notin @('yes','no')) { throw "В accepted ожидается yes или no: $key" }
        $row = [ordered]@{accepted=($entry.accepted -eq 'yes')}
        foreach ($category in $categories) {
            if ($entry.$category -notmatch '^[1-5]$') { throw "Оцените $category по шкале 1–5: $key" }
            $row[$category] = [int]$entry.$category
        }
        $scores[$key] = $row
    }
}

function Test-Playback($Run,$Def) {
    if ($Def['archived'] -eq $true) { return 'Этот экспериментальный профиль исключён из рекомендаций 0.1.2.' }
    if ($Run.status -ne 'ok' -or $Run.telemetryValid -ne $true) { return 'Измерение неполное или аварийное.' }
    if ($Run['windowComplete'] -ne $true -or $Run['controllerWindowComplete'] -ne $true -or
        (Get-Number $Run['traceSeconds']) -lt ($report.measureSeconds * .90)) {
        return 'Трасса не подтверждает полное окно измерения.'
    }
    $expected = if ($Def.expectedScale -eq 1) {'bypassed'} else {'active'}
    if ($Run.chainStatus -ne $expected) { return 'Ожидаемая цепочка не подтверждена.' }
    if ($Def['requireNativeCuda'] -eq $true -and
        ($Run['backendObserved'] -ne 'native CUDA' -or $Run['nativeBackendVerified'] -ne $true)) {
        return 'Выполнение всей цепочки на Native CUDA не подтверждено.'
    }
    if ($Run.colorMode -eq 'EnhancedSDR' -and
        ($Run['inverseToneMapping'] -ne $true -or $Run['reportedTargetTransfer'] -ne 'pq')) {
        return 'Для EnhancedSDR плеером не подтверждены PQ на выходе и inverse tone mapping.'
    }
    if ($Run.colorMode -eq 'NativeHDR' -and
        (($Run['sourceTransfer'] -notin @('pq','hlg') -and $Run['effectiveTransfer'] -notin @('pq','hlg')) -or
         $Run['reportedTargetTransfer'] -notin @('pq','hlg','scrgb') -or $Run['inverseToneMapping'] -ne $false)) {
        return 'Для NativeHDR плеером не подтверждён нативный HDR-путь.'
    }
    foreach ($model in $Def.models) {
        $verified = @($Run['modelFiles'] | Where-Object { $_.File -eq $model -and $_.SHA256 -eq $modelPins[$model] })
        if ($verified.Count -ne 1 -or !$modelPins[$model]) { return 'SHA-256 модели не подтверждён измерением.' }
    }
    foreach ($property in @('sourceFps','targetFps','voFps','drop','decoderDrop','mediaSpeedRatio',
                            'sourceWidth','sourceHeight','outputWidth','outputHeight','traceP95Ms','traceMaxMs')) {
        if ($null -eq (Get-Number $Run[$property])) { return "Отсутствует или некорректно поле $property." }
    }
    if ($Run.drop -ne 0 -or $Run.decoderDrop -ne 0) { return 'Обнаружены пропущенные кадры.' }
    if ($Run.sourceFps -le 0 -or $Run.targetFps -le 0 -or $Run.voFps -le 0 -or
        $Run.traceP95Ms -le 0 -or $Run.traceMaxMs -lt $Run.traceP95Ms -or
        $Run.sourceWidth -le 0 -or $Run.sourceHeight -le 0) { return 'Некорректные показатели каденции или размера.' }
    if ($Run.outputWidth -ne ($Run.sourceWidth * $Def.expectedScale) -or
        $Run.outputHeight -ne ($Run.sourceHeight * $Def.expectedScale)) { return 'Выходной размер отличается от ожидаемого.' }
    $target = $Run.sourceFps
    foreach ($band in @($Def.interpolation)) {
        if ($band -and $target -ge $band.minFps -and $target -le $band.maxFps) {
            $target *= [double]$band.numerator / $band.denominator
            break
        }
    }
    if ([math]::Abs($Run.targetFps / $target - 1) -gt .006) { return 'Целевая частота расходится с каталогом.' }
    if ([math]::Abs($Run.voFps / $target - 1) -gt .025 -or
        [math]::Abs($Run.mediaSpeedRatio - 1) -gt .025) { return 'Каденция или скорость воспроизведения вне допуска 2,5%.' }
    if ($Run.traceP95Ms * $target -gt 1500 -or $Run.traceMaxMs * $target -gt 3000) {
        return 'Интервалы VO превышают допуск 1,5 периода для P95 или 3 периода для максимума.'
    }
    if ($Run['hasAudio'] -eq $true -and $null -eq $Run['avSyncMaxMs']) { return 'На клипе со звуком отсутствует A/V sync.' }
    if ($null -ne $Run['avSyncMaxMs']) {
        $av = Get-Number $Run['avSyncMaxMs']
        if ($null -eq $av -or $av -lt 0 -or $av -gt $MaxAvSyncMs) { return 'Рассинхрон превышает допуск или не измерен корректно.' }
    }
}

$clocked = @($report.runs | Where-Object { $_.mode -eq 'clocked' })
$rows = @(foreach ($group in ($clocked | Group-Object -Property { "$($_.profile)/$($_.colorMode)" })) {
    $sample = $group.Group[0]
    $def = $profiles[$sample.profile]
    if (!$def -or !$colors.Contains($sample.colorMode)) { throw "Неизвестный профиль в отчёте: $($group.Name)" }
    $reasons = @()
    if ($group.Count -lt $MinRounds -or @($group.Group.round | Sort-Object -Unique).Count -ne $group.Count) {
        $reasons += "Требуется $MinRounds уникальных повтора."
    }
    $reasons += @(foreach ($run in $group.Group) { Test-Playback $run $def })
    $score = $scores[$group.Name]
    $technicalPass = $reasons.Count -eq 0
    if (!$score) { $reasons += 'Нужна визуальная оценка.' }
    elseif (!$score.accepted -or $score.naturalness -lt 4 -or $score.artifactFreedom -lt 4 -or $score.textureStability -lt 4) {
        $reasons += 'Визуальная приёмка не пройдена.'
    }
    [pscustomobject]@{
        profile=$sample.profile; colorMode=$sample.colorMode; rounds=$group.Count
        technicalPass=$technicalPass; eligible=($reasons.Count -eq 0)
        requiresSdrConfirmation=@($group.Group | Where-Object { $_['sdrDecision'] -eq 'confirmed-sdr' }).Count -gt 0
        cadenceP95Ratio=if($technicalPass){($group.Group | ForEach-Object { $_.traceP95Ms * $_.targetFps / 1000 } | Measure-Object -Maximum).Maximum}
        visual=$score; reasons=@($reasons | Sort-Object -Unique)
    }
})
$rankOrder = @(foreach ($category in $categories) {
    $property = $category
    @{ Expression = { $_.visual[$property] }.GetNewClosure(); Descending=$true }
})
$rankOrder += 'cadenceP95Ratio','profile','colorMode'
$winners = @($rows | Where-Object eligible | Sort-Object -Property $rankOrder)
$recommendation = $null
if ($winners.Count) {
    $winner = $winners[0]
    $definition = $profiles[$winner.profile]
    $recommendation = [ordered]@{
        profile=$winner.profile; colorMode=$winner.colorMode; stagingOnly=$definition.stagingOnly
        requiresSdrConfirmation=$winner.requiresSdrConfirmation
        models=$definition.models; settings=$definition.settings; globals=$definition['globals']
        mpv=$definition.mpv; mpvProfiles=$definition['mpvProfiles']; color=$colors[$winner.colorMode]
        cinemaSessionOptions=$definition['cinemaSessionOptions']
        mpvSessionProfile=$definition['cinemaMpvProfile']; nativeCudaRequired=$definition['requireNativeCuda']
    }
}
$reportsDir = Join-Path $PSScriptRoot 'reports'
$reportFolder = Get-Item -LiteralPath $reportsDir -Force -ErrorAction SilentlyContinue
if ($reportFolder -and ($reportFolder.Attributes -band [IO.FileAttributes]::ReparsePoint)) {
    throw 'Каталог отчётов не может быть ссылкой.'
}
$directory = Join-Path $reportsDir ('selection-' + [Guid]::NewGuid().ToString('N'))
[void][IO.Directory]::CreateDirectory($directory)
$summary = [ordered]@{
    schemaVersion=1; clipSha256=$report.clipSha256; startSeconds=$report.startSeconds
    measureSeconds=$report.measureSeconds; warmupSeconds=$report.warmupSeconds
    catalogSha256=$report.catalogSha256; colorsSha256=$report.colorsSha256; guardSha256=$report.guardSha256
    minRounds=$MinRounds; maxAvSyncMs=$MaxAvSyncMs; ranking=@($winners)+@($rows | Where-Object { !$_.eligible })
    recommendation=$recommendation
}
$summary | ConvertTo-Json -Depth 15 | Set-Content -LiteralPath (Join-Path $directory 'ranking.json') -Encoding utf8
if (!$Ratings -and $rows.Count) {
    $template = foreach ($row in $rows) {
        $values = [ordered]@{clipSha256=$report.clipSha256;startSeconds=$start;measureSeconds=$seconds;warmupSeconds=$warmup
                             profile=$row.profile;colorMode=$row.colorMode}
        foreach ($key in $categories + 'accepted') { $values[$key] = '' }
        [pscustomobject]$values
    }
    $template | Export-Csv -LiteralPath (Join-Path $directory 'ratings.csv') -Encoding utf8BOM
}
if ($recommendation) { Write-Host "Предложение: $($recommendation.profile) / $($recommendation.colorMode)" }
else { Write-Host 'Для предложения нужны прошедшие замеры и заполненные оценки.' }
Write-Output $directory
