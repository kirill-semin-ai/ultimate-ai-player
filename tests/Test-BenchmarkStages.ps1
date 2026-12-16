#requires -Version 5.1
Set-StrictMode -Version Latest
$ErrorActionPreference = 'Stop'
Import-Module (Join-Path (Split-Path -Parent $PSScriptRoot) 'scripts/Benchmark.Common.psm1') -Force

function Check([bool]$Pass, [string]$Label) {
    if (!$Pass) { throw "FAIL $Label" }
    Write-Host "PASS $Label"
}

$before = "[slot_2]`r`nchain_1_rife=yes`r`n"
$after = "[slot_5]`r`nchain_1_rife=yes`r`n"
$marker = '# ULTIMATE-AI CINEMA SLOT CinemaQhdExperimental ' + ('a' * 64)
$slot = "[slot_3]`r`n$marker`r`nchain_1_rife=yes`r`nchain_1_model_2_resize_factor_before_upscale=66.66666667`r`n"
$control = New-SpanControlText ($before + $slot + $after) 3
Check ($control.StartsWith($before) -and $control.EndsWith($after) -and
    $control.Contains("chain_1_rife=no`r`nchain_1_model_2_resize_factor_before_upscale=66.66666667")) 'Stage disables only RIFE inside its generated slot and retains the resize'
$rejected = $false
try { $null = New-SpanControlText ($before + $slot + $after) 5 } catch { $rejected = $true }
Check $rejected 'Unknown or unmanaged slots cannot become a benchmark control'

$sr = '1. Applied Model: 2xLiveActionV1_SPAN_490000;    New Video Resolution: 3840x2160'
$resize = '2. Applied Resize Factor Before Upscale: 66.6667%;    New Video Resolution: 2560x1440'
$rife = '3. Padded to 2560x1472, applied RIFE v4262 Interpolation 2.000x, cropped back to 2560x1440;    New Video FPS: 48.000'
Check ((Get-CinemaRasterEvidence "$sr`n$resize`n$rife").rifeInputRaster -eq '2560x1440') 'Observed chain orders SPAN, resize and RIFE'
Check ($null -eq (Get-CinemaRasterEvidence "$resize`n$rife`n$sr").rifeInputRaster) 'RIFE before SPAN is rejected'
Check ($null -eq (Get-CinemaRasterEvidence "$sr`n$resize`n$rife`n$resize").rifeInputRaster) 'Unexpected resize after RIFE is rejected'
Check ($null -eq (Get-CinemaRasterEvidence ("$sr`n$resize`n$rife".Replace('2560x1472','2560x1088'))).rifeInputRaster) 'Wrong RIFE tensor alignment is rejected'

$alignedSr = $sr.Replace('3840x2160','3840x1600')
$alignedRife = '2. Applied RIFE v4262 Interpolation 2.000x;    New Video FPS: 48.000'
$aligned = Get-CinemaRasterEvidence "$alignedSr`n$alignedRife"
Check ($aligned.rifeInputRaster -eq '3840x1600' -and !$aligned.rifePaddedRaster) 'Aligned RIFE geometry needs no padding marker'

$trace = [IO.Path]::GetTempFileName()
try {
    $fixture = @(
        '[   4.500][d][animejanai] rife: source frame pts=3.000000',
        '[   4.550][d][animejanai] rife: interp t=0.500000 pts=3.020833',
        '[   4.550][d][animejanai] rife: source frame pts=3.041667',
        '[   4.600][d][animejanai] rife: interp t=0.500000 pts=3.062500',
        '[   4.600][d][animejanai] rife: source frame pts=3.083333',
        '[ ..][d][animejanai] rife: source frame pts=..'
    )
    [IO.File]::WriteAllLines($trace, [string[]]$fixture)
    $cadence = Measure-FilterCadence $trace 3 3.083333 24
    Check ($cadence.sourceMarkers -eq 3 -and $cadence.intermediateMarkers -eq 2 -and
        [math]::Abs($cadence.pairsPerSecond - 20) -lt 0.001) 'Matched source and midpoint PTS expose producer cadence independently of VO'
    Check ($null -eq (Measure-FilterCadence $trace 2.4 3.083333 24)) 'Incomplete filter window stays unmeasured'
    $fixture[3] = $fixture[1]
    [IO.File]::WriteAllLines($trace, [string[]]$fixture)
    Check ($null -eq (Measure-FilterCadence $trace 3 3.083333 24)) 'Duplicating midpoint PTS cannot manufacture completed pairs'
} finally { [IO.File]::Delete($trace) }

$run = @{ observedMediaSeconds=15; observedWallSeconds=10; mode='throughput'; windowComplete=$true
    sourceFps=24.0; targetFps=48.0; drop=0; decoderDrop=0; voIntervals=719 }
$ms = Get-ThroughputInputFrameMs $run
Check ([math]::Abs($ms - 27.7778) -lt 0.001) 'Matched throughput is normalized to input frames'
$run.voIntervals=360
Check ($null -eq (Get-ThroughputInputFrameMs $run)) 'Missing internal VO events suppress stage costs'
$run.voIntervals=719
$run.drop=100
Check ($null -eq (Get-ThroughputInputFrameMs $run)) 'Drops suppress stage costs'
$run.drop=0
$run.mode='clocked'
Check ($null -eq (Get-ThroughputInputFrameMs $run)) 'Clocked runs cannot yield unthrottled stage costs'

$base = @{ inputFrameWallMs=12.0; sourceWidth=1920; sourceHeight=1080; renderWidth=2560; renderHeight=1440
    hardwareDecode='nvdec'; displayHz=320.0; sourceFps=24.0; sourceTransfer='bt.1886'; reportedTargetTransfer='pq'
    targetPeakOption=700; debandOption=$false; targetTrcOption='auto'; observedMediaStartSeconds=5; observedMediaEndSeconds=20
    gpu=@{name='Test GPU';index=0;driver='1.0'} }
$heavy = $base.Clone()
$heavy.inputFrameWallMs = 37
Check ((Get-PairedStageDifference $base $heavy) -eq 25) 'Matched controls return the incremental wall cost'
foreach ($key in @('renderWidth','displayHz','hardwareDecode','targetPeakOption','observedMediaEndSeconds','gpu')) {
    $changed = $heavy.Clone()
    $changed[$key] = if ($key -eq 'hardwareDecode') { 'software' } elseif ($key -eq 'gpu') { @{name='different';index=1;driver='1.0'} } else { 999 }
    Check ($null -eq (Get-PairedStageDifference $base $changed)) "Changed $key suppresses pair attribution"
}
