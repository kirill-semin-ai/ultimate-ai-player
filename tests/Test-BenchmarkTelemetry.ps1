#requires -Version 5.1
[CmdletBinding()]
param()
Set-StrictMode -Version Latest
$ErrorActionPreference='Stop'
$project = Split-Path -Parent $PSScriptRoot
Import-Module (Join-Path $project 'scripts/Benchmark.Common.psm1') -Force
$work = Join-Path $project ('output/qa-bench-' + [guid]::NewGuid().ToString('N'))
[void][IO.Directory]::CreateDirectory($work)
$trace = Join-Path $work 'test.trace'

function Check([bool]$Condition,[string]$Name) {
    if (!$Condition) { throw "FAIL $Name" }
    Write-Host "PASS $Name"
}
function Reject-Trace([double]$End) {
    try { $null = Measure-OutputTrace -Path $trace -Start 1 -End $End }
    catch { return $true }
    $false
}

try {
    [IO.File]::WriteAllLines($trace,@(
        '985000000 start video-draw',
        '990000000 end video-flip',
        '1000000000 end video-draw',
        '1002000000 start video-draw',
        '1005000000 end video-draw',
        '1105000000 start video-draw',
        '1109000000 end video-draw',
        '1199500000 start video-draw',
        '1210000000 end video-draw',
        '1000000000 end video-flip',
        '1040000000 end video-flip',
        '1090000000 end decoder',
        '1100000000 end video-flip',
        '1150000000 end video-flip',
        '1190000000 end video-flip',
        '1220000000 end video-flip'
    ))
    $m = Measure-OutputTrace -Path $trace -Start 1 -End 1.2
    Check ($m.intervals -eq 4 -and [math]::Abs($m.fps - 4/0.19) -lt 0.01 -and $m.p95Ms -eq 60) 'VO throughput and frame intervals'
    Check ($m.voDrawSamples -eq 2 -and $m.voDrawP95Ms -eq 4) 'Frame draw time uses only complete measured start/end pairs'
    [IO.File]::AppendAllText($trace,'1060000000 end video-flip' + [Environment]::NewLine)
    Check (Reject-Trace 1.2) 'Nonmonotonic trace'
    [IO.File]::Move($trace, "$trace.rejected")
    [IO.File]::Move("$trace.rejected", $trace)
    Check ([IO.File]::Exists($trace)) 'Rejected trace releases its Windows file handle'

    # Playback interval regressed in a local 20 s run. Preserve only the
    # reported trace duration and media speed in this fixture.
    $traceSeconds = 0.6372706
    $reportedSpeed = 0.9986578046
    $monoFirst = 100.0
    $wallSeconds = 0.65
    $start = @{ pos=5.02; mono=$monoFirst }
    $stop = @{ pos=$start.pos + $reportedSpeed * $wallSeconds; mono=$monoFirst+$wallSeconds; sourceFps=24.0 }
    $short = Get-PlaybackWindow -First $start -Last $stop -RequestedStart 5 -RequestedSeconds 20 -Mode clocked
    $traceFixture = @{ firstSeconds=$monoFirst+0.004; lastSeconds=$monoFirst+0.004+$traceSeconds; seconds=$traceSeconds }
    $shortCoverage = Get-TraceCoverage -Trace $traceFixture -Window $short -TargetFps 24
    Check ($short.issue -and $shortCoverage.requestedRatio -lt 0.04 -and $shortCoverage.issue) '0.637 s of VO in requested 20 s is rejected even at 0.999x speed'
    Check ($shortCoverage.observedRatio -gt 0.95) 'Observed slice coverage alone would accept partial-window fixture'

    $full = Get-PlaybackWindow -First $start -Last @{pos=25.01;mono=120.01;sourceFps=24} -RequestedStart 5 -RequestedSeconds 20 -Mode clocked
    $fullTrace = @{ firstSeconds=100.02;lastSeconds=119.98;seconds=19.96 }
    $fullCoverage = Get-TraceCoverage -Trace $fullTrace -Window $full -TargetFps 24
    Check (!$full.issue -and !$fullCoverage.issue) '20 s clocked window and complete VO coverage'
    $truncated = Get-TraceCoverage -Trace $traceFixture -Window $full -TargetFps 24
    Check ($null -ne $truncated.issue) 'Sparse VO trace is rejected with correct media and wall endpoints'
    $lateFirst = Get-PlaybackWindow -First @{ pos=5.7; mono=100.0 } -Last @{pos=25.7;mono=120.0;sourceFps=24} -RequestedStart 5 -RequestedSeconds 20 -Mode clocked
    Check ($null -ne $lateFirst.issue) 'Correct duration over wrong source segment is rejected'
    $badClock = Get-PlaybackWindow -First $start -Last @{pos=25.01;mono=115.01;sourceFps=24} -RequestedStart 5 -RequestedSeconds 20 -Mode clocked
    Check ($null -ne $badClock.issue) 'Correct media interval over truncated clocked duration is rejected'
    $fast = Get-PlaybackWindow -First $start -Last @{pos=25.01;mono=102.01;sourceFps=24} -RequestedStart 5 -RequestedSeconds 20 -Mode throughput
    $fastTrace = @{ firstSeconds=100.003;lastSeconds=102.004;seconds=2.001 }
    $fastCoverage = Get-TraceCoverage -Trace $fastTrace -Window $fast -TargetFps 48
    Check (!$fast.issue -and !$fastCoverage.issue -and [math]::Abs($fast.targetWallSeconds-2.01) -lt 0.01) 'Throughput compares against wall time scaled by observed speed'
    $fastShort = Get-PlaybackWindow -First $start -Last @{pos=15.01;mono=101;sourceFps=24} -RequestedStart 5 -RequestedSeconds 20 -Mode throughput
    Check ($null -ne $fastShort.issue) 'Throughput still requires requested media interval'

    $timeValues = '{"pos":5.020833,"mono":100.0,"sourceFps":24}' | ConvertFrom-Json
    $desktopTimes = @{ pos=[decimal]20.104167; mono=[single]117.0; sourceFps=24 }
    $slow = Get-PlaybackWindow $timeValues $desktopTimes 5 15 clocked -ObservedVoFps 7.13
    $slowTrace = @{ firstSeconds=100.049; lastSeconds=116.859; seconds=16.81; fps=7.13 }
    Check (!$slow.issue -and !(Get-TraceCoverage $slowTrace $slow 48).issue) 'Complete slow playback with fractional Desktop/Core JSON times and low VO cadence'
    Check ($null -ne (Get-PlaybackWindow @{pos='5.0'; mono=100.0} $desktopTimes 5 15 clocked).issue) 'String timestamps remain invalid'
    Check ($null -ne (Get-PlaybackWindow @{pos=5; mono=[double]::NaN} $desktopTimes 5 15 clocked).issue) 'Nonfinite timestamps remain invalid'
    $slowTrace.lastSeconds = 116.1
    Check ($null -ne (Get-TraceCoverage $slowTrace $slow 48).issue) 'Low cadence cannot conceal an unobserved endpoint'
    $run = @{ targetFps=48; voFps=7.13; mediaSpeedRatio=$slow.speed; drop=603; decoderDrop=0
        traceP95Ms=143.5; traceMaxMs=145.2; hasAudio=$true; avSyncMaxMs=2708.1 }
    $verdict = Get-ClockedPlaybackQuality $run
    Check ($verdict.status -eq 'below-target' -and $verdict.reason.Contains('пропуски') -and $verdict.reason.Contains('звука')) 'A completed 48 FPS target with 7 actual FPS fails clocked quality'
    $run = @{ targetFps=24; voFps=23.9986; mediaSpeedRatio=1.00066; drop=0; decoderDrop=0
        traceP95Ms=42.81; traceMaxMs=43.38; hasAudio=$true; avSyncMaxMs=0.1 }
    Check ((Get-ClockedPlaybackQuality $run).status -eq 'meets-target') 'Healthy Original meets the existing realtime tolerances'
    $run.avSyncMaxMs = 51
    Check ((Get-ClockedPlaybackQuality $run).status -eq 'below-target') 'Audio desynchronization alone fails the clocked default 50 ms limit'

    $tokens = $null
    $parseErrors = $null
    $ast = [Management.Automation.Language.Parser]::ParseFile((Join-Path $project 'Benchmark.ps1'), [ref]$tokens, [ref]$parseErrors)
    Check ($parseErrors.Count -eq 0) 'Benchmark parses'
    # Import only the pure readers. The normal entry point requires Windows.
    foreach ($name in @('Get-InstalledRenderOptions','Get-ModelBackendEvidence')) {
        $func = $ast.Find({ param($node) $node -is [Management.Automation.Language.FunctionDefinitionAst] -and $node.Name -eq $name }, $true)
        . ([scriptblock]::Create($func.Extent.Text))
    }

    $renderer = Get-InstalledRenderOptions @'
profile=animejanai
include="~~/mpv-animejanai.conf"
include="https://example.invalid/not-read.conf"
script="not-loaded.lua"
target-peak=650
target-peak='700' # last global setting wins
target-colorspace-hint-mode=target
inverse-tone-mapping=yes
no-deband
glsl-shaders=""
glsl-shader="~~/shaders/noise_static_chroma.hook"
glsl-shader="https://example.invalid/not-loaded.glsl"
target-lut="never-opened.cube"
[film]
profile-cond=unknown_condition
target-peak=900
'@
    Check ($renderer.Options['target-peak'] -ceq '700' -and $renderer.Options['inverse-tone-mapping'] -ceq 'yes' -and
        $renderer.Options['target-colorspace-hint-mode'] -ceq 'target' -and $renderer.Options['deband'] -ceq 'no') 'Installed global HDR and render scalars are preserved'
    Check ($renderer.ResetShaders -and $renderer.Shaders.Count -eq 1 -and $renderer.Shaders[0] -eq 'noise_static_chroma.hook') 'Shader reset and known local shader selection'
    Check ($renderer.Skipped.Count -eq 4 -and 'auto-profiles' -in $renderer.Skipped -and 'include' -in $renderer.Skipped -and
        !$renderer.Options.Contains('script') -and !$renderer.Options.Contains('target-lut')) 'Custom sources and named options are excluded'
    $managed = Get-InstalledRenderOptions -Managed @'
target-peak=100
[animejanai]
target-peak=400
vulkan-queue-count=3
glsl-shader="~~/shaders/noise_static_luma.hook"
glsl-shader="~~/shaders/noise_static_chroma.hook"
[unrelated]
target-peak=900
'@
    Check ($managed.Options['target-peak'] -eq '400' -and $managed.Shaders.Count -eq 2) 'Stock renderer values are scoped to animejanai'

    $source = @{ sourceWidth=1920; sourceHeight=800; sourceFps=24.0 }
    $chains = @(@{ minPixels=921600; maxPixels=2073600; minFps=23; maxFps=30.1; models=@('TemporalFix','LiveAction'); rife=426 })
    $nativeLog = @'
1. RIFE before upscale is not supported with a temporal model; interpolating after upscale
2. Applied Temporal Model: TemporalFix (7 frames, scene threshold 0.15);    New Video Resolution: 1920x800
   native kernels: TemporalFix, 7 frames
3. Applied Model: LiveAction;    New Video Resolution: 3840x1600
   native kernels: fp32 model computed in fp16
4. Applied RIFE v426 Interpolation 2.000x;    New Video FPS: 48.000
   native kernels: 5 blocks
'@
    $native = Get-ModelBackendEvidence $nativeLog $chains $source
    Check ($native.Observed -eq 'native CUDA' -and $native.NativeVerified -and $native.Steps.Count -eq 3) 'Every configured GPU model must have native evidence'
    $mixed = Get-ModelBackendEvidence ($nativeLog.Replace('native kernels: 5 blocks','TensorRT (native kernels not used: unavailable)')) $chains $source
    Check ($mixed.Observed -eq 'mixed' -and !$mixed.NativeVerified) 'Mixed native and TensorRT evidence is reported'
    $unknown = Get-ModelBackendEvidence ($nativeLog.Replace('   native kernels: 5 blocks','')) $chains $source
    Check ($null -eq $unknown.Observed -and !$unknown.NativeVerified) 'One missing backend marker blocks native proof'
    $wrongRife = Get-ModelBackendEvidence ($nativeLog.Replace('RIFE v426','RIFE v4262')) $chains $source
    Check ($null -eq $wrongRife.Observed -and !$wrongRife.NativeVerified) 'A native marker for the wrong model is insufficient'
    $baseline = Get-ModelBackendEvidence '' @() $source
    Check ($null -eq $baseline.Observed -and !$baseline.NativeVerified -and $baseline.Steps.Count -eq 0) 'Baseline has no model backend'

    $qhdSteps = @'
1. Applied Model: 2xLiveActionV1_SPAN_490000;    New Video Resolution: 3840x2160
   native kernels: fp16
2. Applied Resize Factor Before Upscale: 66.6667%;    New Video Resolution: 2560x1440
3. Padded to 2560x1472, applied RIFE v4262 Interpolation 2.000x, cropped back to 2560x1440;    New Video FPS: 47.952
   native kernels: 5 blocks
'@
    $evidence = Get-CinemaRasterEvidence $qhdSteps
    Check ($evidence.srOutputRaster -eq '3840x2160' -and $evidence.rifeInputRaster -eq '2560x1440' -and
        $evidence.rifePaddedRaster -eq '2560x1472') 'SR and RIFE rasters are inferred only from applied steps, including RIFE padding'
    $noResize = Get-CinemaRasterEvidence ($qhdSteps.Replace('New Video Resolution: 2560x1440', ''))
    Check ($null -eq $noResize.rifeInputRaster) 'Inconsistent RIFE crop and observed raster are rejected'
    $noRife = Get-CinemaRasterEvidence ($qhdSteps.Replace('v4262', 'v426'))
    Check ($null -eq $noRife.rifeInputRaster) 'Another RIFE model is not evidence for CinemaBalanced'
    $stamp = [datetime]::Now
    $epoch = ([datetimeoffset]$stamp).ToUnixTimeSeconds()
    $ts = $stamp.ToString('yyyy/MM/dd HH:mm:ss.fff',[Globalization.CultureInfo]::InvariantCulture)
    $samples = "0, NVIDIA RTX 5090, $ts, 10, 200, 45, 25.0`n0, NVIDIA RTX 5090, $ts, 20, 210, 46, N/A"
    $gpu = Get-SampleGpu $samples ($epoch-1) ($epoch+1) -1
    Check ($gpu.utilization.average -eq 15 -and $gpu.powerW.max -eq 25 -and $gpu.samples -eq 2) 'GPU sample with partial N/A'
    Check ($null -eq (Get-SampleGpu ($samples + "`n1, NVIDIA RTX 5090, $ts, 25, 480, 46, 45") ($epoch-1) ($epoch+1) -1)) 'Ambiguous GPU selection'
    $cards = "0, NVIDIA GeForce RTX 3060, $ts, 10, 200, 45, 25.0, 580.10"
    $card = Get-SampleGpu $cards ($epoch-1) ($epoch+1) -1
    Check ($card.name -eq 'NVIDIA GeForce RTX 3060' -and $card.driver -eq '580.10') 'Single NVIDIA GPU records model and driver on every target tier'
    $cards += "`n1, NVIDIA GeForce RTX 4070 Ti SUPER, $ts, 90, 8000, 76, N/A, 580.10"
    Check ($null -eq (Get-SampleGpu $cards ($epoch-1) ($epoch+1) -1)) 'A heterogeneous multi-GPU system requires an explicit sampler index'
    $card = Get-SampleGpu $cards ($epoch-1) ($epoch+1) 1
    Check ($card.vramMiB.max -eq 8000 -and $null -eq $card.powerW) 'Explicit sampler index selects the requested card and leaves missing power unknown'
    Check ($null -eq (Get-SampleGpu $samples ($epoch-4) ($epoch-3) -1)) 'GPU sample outside measured window'
} finally { [IO.Directory]::Delete($work,$true) }
