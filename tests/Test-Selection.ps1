#requires -Version 7.4
$ErrorActionPreference = 'Stop'
$project = Split-Path -Parent $PSScriptRoot
$fixture = Join-Path $project ('output/selection-test-' + [guid]::NewGuid().ToString('N'))
[void][IO.Directory]::CreateDirectory($fixture)
$generated = [Collections.Generic.List[string]]::new()
function Assert-Selection([bool]$Condition, [string]$Message) {
    if (!$Condition) { throw $Message }
    Write-Host "PASS $Message"
}
$entry = Join-Path $project 'Optimize.ps1'
$results = Join-Path $fixture 'results.json'
$ratings = Join-Path $fixture 'ratings.csv'
$report = [ordered]@{
    schemaVersion = 1; clipSha256 = ('a' * 64); startSeconds = 0; measureSeconds = 20; warmupSeconds = 5
    catalogSha256 = (Get-FileHash -LiteralPath (Join-Path $project 'profiles/catalog.json')).Hash
    colorsSha256 = (Get-FileHash -LiteralPath (Join-Path $project 'profiles/colors.json')).Hash
    guardSha256 = (Get-FileHash -LiteralPath (Join-Path $project 'scripts/sdr_guard.lua')).Hash
    runs = @()
}
foreach ($repetition in 1,2) {
    $report.runs += [ordered]@{
        profile = 'Original'; colorMode = 'NaturalSDR'; round = $repetition; mode = 'clocked'
        status = 'ok'; telemetryValid = $true; chainStatus = 'bypassed'
        windowComplete = $true; controllerWindowComplete = $true; traceSeconds = 19.95
        sourceFps = 24; targetFps = 24; voFps = 24
        sourceWidth = 1920; sourceHeight = 804; outputWidth = 1920; outputHeight = 804
        drop = 0; decoderDrop = 0; mediaSpeedRatio = 1; traceP95Ms = 42; traceMaxMs = 43
        hasAudio = $true; avSyncMaxMs = 4
    }
}
function Run-Selection([switch]$Rated) {
    $report | ConvertTo-Json -Depth 8 | Set-Content -LiteralPath $results
    $directory = if ($Rated) { & $entry -Results $results -Ratings $ratings } else { & $entry -Results $results }
    $generated.Add($directory)
    Get-Content -LiteralPath (Join-Path $directory 'ranking.json') -Raw | ConvertFrom-Json
}
try {
    $summary = Run-Selection
    Assert-Selection ($null -eq $summary.recommendation -and $summary.ranking[0].technicalPass) 'Без визуальной оценки предложение отсутствует'
    $row = Import-Csv -LiteralPath (Join-Path $generated[0] 'ratings.csv')
    foreach ($metric in @('naturalness','artifactFreedom','textureStability','detail','motion','color')) { $row.$metric = 5 }
    $row.accepted = 'yes'
    $row | Export-Csv -LiteralPath $ratings
    $summary = Run-Selection -Rated
    Assert-Selection ($summary.recommendation.profile -eq 'Original') 'Проверенный профиль предлагается после визуальной оценки'
    $report.runs[1].traceSeconds = .6372706
    $summary = Run-Selection -Rated
    Assert-Selection ($null -eq $summary.recommendation) 'Короткая трасса исключается даже с выставленным ok'
    $report.runs[1].traceSeconds = 19.95
    $report.runs[1].drop = 1
    $summary = Run-Selection -Rated
    Assert-Selection ($null -eq $summary.recommendation) 'Один пропуск исключает рекомендацию'
    $report.runs[1].drop = 0
    $report.runs[1].avSyncMaxMs = $null
    $summary = Run-Selection -Rated
    Assert-Selection ($null -eq $summary.recommendation) 'Отсутствие A/V на клипе со звуком исключает рекомендацию'
    $report.runs[1].avSyncMaxMs = 3
    $report.runs[1].traceMaxMs = 155
    $summary = Run-Selection -Rated
    Assert-Selection ($null -eq $summary.recommendation) 'Нарушение интервалов VO исключает рекомендацию'
    $report.runs[1].traceMaxMs = 43
    foreach ($run in $report.runs) {
        $run.colorMode = 'EnhancedSDR'
        $run.inverseToneMapping = $true
        $run.reportedTargetTransfer = 'srgb'
    }
    $row.colorMode = 'EnhancedSDR'
    $row | Export-Csv -LiteralPath $ratings
    $summary = Run-Selection -Rated
    Assert-Selection ($null -eq $summary.recommendation) 'Расширенный SDR требует подтверждения PQ'
    foreach ($run in $report.runs) {
        $run.reportedTargetTransfer = 'pq'
        $run.sdrDecision = 'confirmed-sdr'
    }
    $summary = Run-Selection -Rated
    Assert-Selection ($summary.recommendation.colorMode -eq 'EnhancedSDR' -and $summary.recommendation.requiresSdrConfirmation) 'Рекомендация сохраняет требование подтверждения SDR'
    foreach ($run in $report.runs) { $run.profile = 'CinemaNatural' }
    $row.profile = 'CinemaNatural'
    $row | Export-Csv -LiteralPath $ratings
    $summary = Run-Selection -Rated
    Assert-Selection ($null -eq $summary.recommendation -and
        $summary.ranking[0].reasons -contains 'Ожидаемая цепочка не подтверждена.') 'Обход SR исключается даже с выставленным ok'
    $guardHash = $report.guardSha256
    $report.guardSha256 = ('b' * 64)
    $rejected = $false
    try { $null = Run-Selection -Rated } catch { $rejected = $_.Exception.Message -like '*правила SDR изменились*' }
    Assert-Selection $rejected 'Отчёт с другими правилами SDR отклоняется'
    $report.guardSha256 = $guardHash
    $modelCatalog = Get-Content -LiteralPath (Join-Path $project 'models/catalog.json') -Raw | ConvertFrom-Json
    $files = @(foreach ($model in ($modelCatalog.models | Where-Object {
        $_.file -in @('2xLiveActionV1_SPAN_490000.onnx','rife_v4.26_heavy.onnx')
    })) { @{File="$($model.directory)/$($model.file)";SHA256=$model.sha256} })
    foreach ($run in $report.runs) {
        $run.profile = 'CinemaBalanced'
        $run.colorMode = 'InstalledColor'
        $run.modelFiles = $files
        $run.chainStatus = 'active'
        $run.backendObserved = 'native CUDA'
        $run.nativeBackendVerified = $true
        $run.sourceFps = 24
        $run.targetFps = $run.voFps = 48
        $run.outputWidth = 3840
        $run.outputHeight = 1608
        $run.traceP95Ms = 20
        $run.traceMaxMs = 22
    }
    $row.profile = 'CinemaBalanced'
    $row.colorMode = 'InstalledColor'
    $row | Export-Csv -LiteralPath $ratings
    $summary = Run-Selection -Rated
    Assert-Selection ($summary.recommendation.profile -eq 'CinemaBalanced') 'CinemaBalanced при входе 24 FPS использует цель 48 FPS'
    $report.runs[1].nativeBackendVerified = $false
    $summary = Run-Selection -Rated
    Assert-Selection ($null -eq $summary.recommendation) 'Кино-рекомендация требует доказательства Native CUDA для всей цепочки'
    $report.catalogSha256 = ('b' * 64)
    $rejected = $false
    try { $null = Run-Selection -Rated } catch { $rejected = $_.Exception.Message -like '*Каталоги профилей*' }
    Assert-Selection $rejected 'Отчёт с другим каталогом отклоняется'
} finally {
    foreach ($directory in $generated) { [IO.Directory]::Delete($directory,$true) }
    [IO.Directory]::Delete($fixture,$true)
}
