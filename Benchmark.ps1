#requires -Version 5.1
[CmdletBinding()]
param(
    [string]$PlayerRoot = 'F:\mpv-AnimeJaNai',
    [string]$VideoPath,
    [string[]]$Profiles = @('CinemaBalanced'),
    [string[]]$ColorMode,
    [ValidateRange(0,86400)][double]$StartSeconds = 0,
    [ValidateRange(2,60)][double]$WarmupSeconds = 5,
    [ValidateRange(3,300)][double]$MeasureSeconds = 20,
    [ValidateRange(1,12)][int]$Repeats = 3,
    [ValidateRange(30,3600)][int]$PrepareTimeoutSeconds = 900,
    [ValidateRange(-1,32)][int]$GpuIndex = -1,
    [switch]$IncludeThroughput,
    [switch]$CompareCinemaQhd,
    [switch]$CompareCinemaStages,
    [ValidateSet('FullHd','Qhd','Uhd')][string]$StageTarget = 'Qhd',
    [switch]$ConfirmSdr
)
Set-StrictMode -Version Latest
$ErrorActionPreference = 'Stop'
if ([Environment]::OSVersion.Platform -ne [PlatformID]::Win32NT) { throw 'Для воспроизведения нужен Windows и установленный mpv-AnimeJaNai 3.13.0.' }
Import-Module (Join-Path $PSScriptRoot 'scripts/Config.psm1') -Force
Import-Module (Join-Path $PSScriptRoot 'scripts/Benchmark.Common.psm1') -Force
$utf8 = New-Object Text.UTF8Encoding($false)
$invariant = [Globalization.CultureInfo]::InvariantCulture
$controlScript = Join-Path $PSScriptRoot 'scripts/bench_measure.lua'
$guardScript = Join-Path $PSScriptRoot 'scripts/sdr_guard.lua'
# Stock shader bytes from mpv-AnimeJaNai 3.13.0 (65e5d6ae), LF and CRLF.
$stockShaderHashes = @{
    'noise_static_luma.hook' = @(
        '9544d7e0ce1b31648531ee616ff028a18a6c8ca3eeef690dfdd6ea98c0a2ba31',
        'c52301ea67054e41e39619aada6025a48f7e9ccdff1dcb6527f301fa27dc0cc0')
    'noise_static_chroma.hook' = @(
        'cfc9c22d38b0195de5596ad681d501cf5fe2e62e24b2ce26f75ad870d198d748',
        'cb51dfc314e104fc21e0762c25247a5c5c301fac274d7ab8216389c7ffb8212b')
}
$formats = @{'.mkv'='matroska'; '.webm'='matroska'; '.mp4'='mov'; '.mov'='mov'; '.m4v'='mov';
    '.avi'='avi'; '.mpeg'='mpeg'; '.mpg'='mpeg'; '.ts'='mpegts'; '.m2ts'='mpegts'; '.mts'='mpegts';
    '.wmv'='asf'; '.flv'='flv'}

function Assert-LocalPath {
    param([string]$Path,[switch]$AllowMissing)
    $drive = [IO.Path]::GetPathRoot($Path)
    if ($drive -notmatch '^[A-Za-z]:[\\/]$' -or $Path.Substring(2).Contains(':') -or
        [IO.DriveInfo]::new($drive).DriveType -in @([IO.DriveType]::Network, [IO.DriveType]::NoRootDirectory, [IO.DriveType]::Unknown)) {
        throw 'Используйте обычный путь на локальном диске.'
    }
    $parents = New-Object 'System.Collections.Generic.Stack[string]'
    $check = $Path
    while ($check) {
        $parents.Push($check)
        $check = [IO.Path]::GetDirectoryName($check)
    }
    foreach ($parent in $parents) {
        try { $item = Get-Item -LiteralPath $parent -Force -ErrorAction Stop }
        catch [Management.Automation.ItemNotFoundException] {
            if ($AllowMissing) { break }
            throw
        }
        if (($item.Attributes -band [IO.FileAttributes]::ReparsePoint) -ne 0) {
            throw 'Ссылки и точки повторного анализа в путях бенчмарка не поддерживаются.'
        }
    }
}

function Resolve-BenchmarkLocal([string]$Path) {
    if (!$Path -or $Path -match '^[\\/]{2}|^[A-Za-z][A-Za-z0-9+.-]+:|^[A-Za-z]:(?![\\/])|::') {
        throw 'Укажите локальный путь Windows без ссылок на провайдеры и сетевые адреса.'
    }
    if (![IO.Path]::IsPathRooted($Path)) {
        if ($PWD.Provider.Name -ne 'FileSystem') { throw 'В текущем провайдере требуется абсолютный путь Windows.' }
        $Path = [IO.Path]::Combine($PWD.ProviderPath,$Path)
    } elseif ($Path -notmatch '^[A-Za-z]:[\\/]') { throw 'Используйте абсолютный путь с буквой диска.' }
    $full = [IO.Path]::GetFullPath($Path)
    Assert-LocalPath $full
    $full
}

function Put-Json([string]$Path, $Data) {
    [IO.File]::WriteAllText($Path, (ConvertTo-Json -Depth 14 -InputObject $Data), $utf8)
}

function Get-Area([string]$Resolution, [int]$Default) {
    if (!$Resolution) { return $Default }
    if ($Resolution -notmatch '^(\d+)x(\d+)$') { throw 'Неподдерживаемое разрешение цепочки.' }
    [int]$Matches[1] * [int]$Matches[2]
}

function Get-Chains($Definition) {
    $data = $Definition.settings
    $ids = @($data.PSObject.Properties | ForEach-Object {
        if ($_.Name -match '^chain_(\d+)_') { [int]$Matches[1] }
    } | Sort-Object -Unique)
    foreach ($id in $ids) {
        $prefix = "chain_${id}_"
        $models = @($data.PSObject.Properties | Where-Object { $_.Name -match "^${prefix}(?:model_\d+_name|temporal_fix_model)$" } | ForEach-Object Value)
        $rife = 0
        $factor = 1.0
        if ((Get-TelemetryValue $data ($prefix+'rife')) -eq 'yes') {
            $rife = [int]$data.($prefix+'rife_model')
            $factor = [double]$data.($prefix+'rife_factor_numerator') / [double]$data.($prefix+'rife_factor_denominator')
        }
        [ordered]@{
            minPixels = Get-Area (Get-TelemetryValue $data ($prefix+'min_resolution')) 0
            maxPixels = Get-Area (Get-TelemetryValue $data ($prefix+'max_resolution')) ([int]::MaxValue)
            minFps = [double]$data.($prefix+'min_fps'); maxFps = [double]$data.($prefix+'max_fps')
            models = $models; rife = $rife; factor = $factor
        }
    }
}

function Quote-Mpv([string]$Text) { '%' + $utf8.GetByteCount($Text) + '%' + $Text }

function Get-InstalledRenderOptions([string]$Text, [switch]$Managed) {
    # Read known scalar options. Includes, profile expressions, scripts, and
    # custom shader/LUT paths do not enter the isolated benchmark.
    $allowed = '^(?:target-(?:colorspace-hint(?:-mode|-strict)?|prim|trc|peak|contrast|gamut)|' +
        'inverse-tone-mapping|tone-mapping(?:-[a-z0-9-]+)?|gamut-mapping-mode|' +
        'hdr-(?:reference-white|compute-peak|peak-percentile|peak-decay-rate|scene-threshold-(?:low|high)|' +
        'contrast-recovery|contrast-smoothness|mastering-clip|film-strength)|' +
        'sdr-adjust-gamma|gamma(?:-factor|-auto)?|saturation|brightness|contrast|hue|video-output-levels|' +
        'deband(?:-iterations|-threshold|-range|-grain)?|dither(?:-depth|-size-fruit)?|' +
        '[cd]?scale(?:-(?:param[12]|blur|clamp|taper|wtaper|radius|antiring|window|wparam))?|' +
        'correct-downscaling|linear-downscaling|sigmoid-upscaling|gpu-api|vulkan-queue-count)$'
    $options = [ordered]@{}
    $skipped = New-Object 'System.Collections.Generic.List[string]'
    $shaders = New-Object 'System.Collections.Generic.List[string]'
    $resetShaders = $false
    $inScope = !$Managed
    foreach ($line in ($Text -split '\r?\n')) {
        if ($line -match '^\s*\[(?<section>[^\]]+)\]') {
            $inScope = $Managed -and $Matches.section -eq 'animejanai'
            if (!$Managed) { break }
            continue
        }
        if (!$inScope -or $line -notmatch '^\s*(?<key>[A-Za-z0-9_-]+)\s*(?:=\s*(?<value>.*))?$') { continue }
        $key = $Matches.key.ToLowerInvariant()
        $raw = if ($Matches.ContainsKey('value')) { $Matches.value.Trim() } else { '' }
        if ($key -in @('glsl-shaders','glsl-shader','glsl-shaders-append','glsl-shaders-add','glsl-shaders-clr')) {
            if (($key -eq 'glsl-shaders' -and $raw -match '^(?:""|''''|)(?:[ \t]*#.*)?$') -or $key -eq 'glsl-shaders-clr') {
                $shaders.Clear()
                $resetShaders = $true
                continue
            }
            if ($raw -match '^(?:"|''|)~~/shaders/(?<name>noise_static_(?:luma|chroma)\.hook)(?:"|''|)(?:[ \t]*#.*)?$') {
                $name = $Matches.name
                if ($key -eq 'glsl-shaders') { $shaders.Clear(); $resetShaders = $true }
                if (!$shaders.Contains($name)) { $shaders.Add($name) }
            } else { $skipped.Add($key) }
            continue
        }
        if ($key -in @('icc-profile','icc-profile-auto','target-lut','lut','image-lut') -or
            ($key -eq 'include' -and $raw -notmatch '^(?:"|''|)~~/mpv-animejanai\.conf(?:"|''|)(?:[ \t]*#.*)?$') -or
            ($key -eq 'profile' -and !$Managed -and $raw -notmatch '^(?:"|''|)animejanai(?:"|''|)(?:[ \t]*#.*)?$')) {
            $skipped.Add($key)
            continue
        }
        $negated = $key.StartsWith('no-')
        if ($negated) { $key = $key.Substring(3) }
        if ($key -notmatch $allowed) { continue }
        if ($raw -match '^(?:"(?<scalar>[A-Za-z0-9_.,+-]+)"|''(?<scalar>[A-Za-z0-9_.,+-]+)''|(?<scalar>[A-Za-z0-9_.,+-]+))(?:[ \t]*#.*)?$') {
            if (!$negated) { $options[$key] = $Matches.scalar } else { $skipped.Add($key) }
        } elseif ($raw -match '^(?:#.*)?$') {
            $options[$key] = if ($negated) { 'no' } else { 'yes' }
        } else { $skipped.Add($key) }
    }
    if (!$Managed -and $Text -match '(?m)^\s*profile-cond\s*=') { $skipped.Add('auto-profiles') }
    [pscustomobject]@{ Options=$options; Shaders=$shaders.ToArray(); ResetShaders=$resetShaders; Skipped=@($skipped | Sort-Object -Unique) }
}

function Get-ModelBackendEvidence([string]$Evidence, $Chains, $Sample) {
    $area = (Get-TelemetryValue $Sample 'sourceWidth') * (Get-TelemetryValue $Sample 'sourceHeight')
    $fps = Get-TelemetryValue $Sample 'sourceFps'
    $chain = $Chains | Where-Object {
        $area -ge $_.minPixels -and $area -le $_.maxPixels -and $fps -ge $_.minFps -and $fps -le $_.maxFps
    } | Select-Object -First 1
    $steps = @(foreach ($entry in [regex]::Matches($Evidence, '(?m)^[ \t]*\d+\.[ \t]+(?<step>[^\r\n]+)(?:\r?\n[ \t]+(?<detail>[^\r\n]+))?')) {
        $step = $entry.Groups['step'].Value
        $detail = $entry.Groups['detail'].Value
        $id = if ($step -match '^Applied (?:Temporal )?Model:\s*(?<name>[A-Za-z0-9_.-]+)[ ;(]') { 'model:' + $Matches.name }
            elseif ($step -match '\bapplied RIFE v(?<id>[0-9]+) Interpolation\b') { 'rife:' + $Matches.id }
        if (!$id) { continue }
        $backend = if ($detail -match '^native kernels:\s+\S') { 'native CUDA' }
            elseif ($detail -match '^TensorRT(?:-RTX)?(?:[ \t(]|$)') { 'TensorRT' }
            else { 'unknown' }
        [pscustomobject]@{ id=$id; backend=$backend }
    })
    $expected = @()
    if ($chain) {
        $expected = @(foreach ($name in $chain.models) { "model:$name" })
        if ($chain.rife -gt 0) { $expected += "rife:$($chain.rife)" }
    }
    $ids = @($steps | ForEach-Object { $_.id } | Sort-Object)
    $complete = $expected.Count -gt 0 -and (($expected | Sort-Object) -join "|") -ceq ($ids -join "|")
    $types = @($steps | Select-Object -ExpandProperty backend -Unique)
    $observed = if ('native CUDA' -in $types -and 'TensorRT' -in $types) { 'mixed' }
        elseif ($complete -and $types.Count -eq 1 -and $types[0] -ne 'unknown') { $types[0] }
    [pscustomobject]@{ Steps=$steps; Observed=$observed; NativeVerified=($observed -eq 'native CUDA') }
}

function Read-Stage([string]$Profile, [string]$Mode, [string]$Stage) {
    $noAi = $CompareCinemaStages -and $Profile -eq 'CinemaNoAiControl'
    $spanOnly = $CompareCinemaStages -and $Profile -eq 'CinemaSpanControl'
    $catalogId = if ($noAi -or $spanOnly) { $stageBase } else { $Profile }
    $plan = Get-PlayerProfilePlan -PlayerRoot $PlayerRoot -Profile $catalogId -ColorMode $Mode -Staging
    $def = $plan.Definition
    $color = $plan.Color
    $preserve = $plan.ColorMode -eq 'InstalledColor' -or (Get-TelemetryValue $def 'preserveUserColor') -eq $true
    $requireNative = (Get-TelemetryValue $def 'requireNativeCuda') -eq $true
    [void][IO.Directory]::CreateDirectory($Stage)
    $confDir = Join-Path $Stage 'config'
    [void][IO.Directory]::CreateDirectory($confDir)
    $modelDir = Join-Path $Stage 'onnx'
    $rifeDir = Join-Path $Stage 'rife'
    [void][IO.Directory]::CreateDirectory($modelDir)
    [void][IO.Directory]::CreateDirectory($rifeDir)
    foreach ($model in $plan.Models) {
        $to = Join-Path $Stage $model.File
        [IO.File]::Copy((Join-Path $plan.PlayerRoot ('animejanai/' + $model.File)), $to)
        if ((Get-FileHash -LiteralPath $to -Algorithm SHA256).Hash -ne $model.SHA256) { throw 'Модель изменилась между аудитом и копированием.' }
    }
    $animePath = Join-Path $Stage 'animejanai.conf'
    if ($spanOnly) {
        $text = New-SpanControlText $plan.AnimeText $plan.Slot
        [IO.File]::WriteAllText($animePath, $text, $utf8)
        $def.settings.chain_1_rife = 'no'
    } else {
        [IO.File]::WriteAllBytes($animePath, $plan.Bytes['animejanai.conf'])
    }
    $player = Join-Path $plan.PlayerRoot 'mpvnet.exe'
    if (![IO.File]::Exists($player)) { $player = Join-Path $plan.PlayerRoot 'mpv.exe' }
    $lib = if ($requireNative) { $plan.NativeLibrary } else { Join-Path $plan.PlayerRoot 'animejanai/inference/aji.dll' }
    Assert-LocalPath $player
    Assert-LocalPath $lib
    $global = [regex]::Match($plan.AnimeText, '(?ms)^\[global\][^\n]*\n(?<body>.*?)(?=^\[|\z)').Groups['body'].Value
    $backend = [regex]::Match($global,'(?m)^backend=(\S+)').Groups[1].Value
    if (!$requireNative -and $def.expectedScale -gt 1 -and $backend -and $backend -notin @('CUDA','CUDA-Native','TensorRT','TensorRT-RTX','TensorRT_RTX','TRT-RTX','TRTRTX')) {
        throw "Ожидается NVIDIA CUDA backend. Обнаружен $backend."
    }
    $filter = '@benchaji:animejanai:lib=' + (Quote-Mpv $lib) + ':conf=' + (Quote-Mpv $animePath) +
        ':model-dir=' + (Quote-Mpv $modelDir) + ':rife-model-dir=' + (Quote-Mpv $rifeDir) +
        ":slot=$($plan.Slot):passthrough=no"
    $trt = Join-Path $plan.PlayerRoot 'animejanai/inference/trtexec.exe'
    if (!$requireNative -and [IO.File]::Exists($trt)) { Assert-LocalPath $trt; $filter += ':trtexec=' + (Quote-Mpv $trt) }
    $options = [ordered]@{
        'profile'='high-quality'; 'vo'='gpu-next'; 'gpu-api'='vulkan,auto'; 'vulkan-queue-count'='3'; 'dither-depth'='auto'
        'deband'='yes'; 'deband-iterations'='2'; 'deband-threshold'='48'; 'deband-range'='16'; 'deband-grain'='48'
    }
    $installedOptions = [ordered]@{}
    $previousUserPeak = $null
    $skippedSettings = @()
    $shaders = @()
    if ($preserve) {
        $managed = Join-Path $plan.PlayerRoot 'portable_config/mpv-animejanai.conf'
        $stock = Get-InstalledRenderOptions ([IO.File]::ReadAllText($managed,$utf8)) -Managed
        $user = Get-InstalledRenderOptions $plan.OriginalMpvText
        $priorText = [regex]::Replace($plan.OriginalMpvText, '(?ms)^# ULTIMATE-AI COLOR BEGIN [0-9a-f]{64}\r?\n.*?^# ULTIMATE-AI COLOR END(?:\r?\n|\z)', '')
        if ($priorText -cne $plan.OriginalMpvText) {
            $prior = Get-InstalledRenderOptions $priorText
            if ($prior.Options.Contains('target-peak') -and $user.Options.Contains('target-peak') -and
                $prior.Options['target-peak'] -ne $user.Options['target-peak']) {
                $previousUserPeak = $prior.Options['target-peak']
                if (!$plan.CinemaOptions.Contains('target-peak')) {
                    Write-Warning ("Действующий блок HDR пакета задаёт target-peak=" + $user.Options['target-peak'] +
                        ", пользовательская строка вне блока задаёт " + $previousUserPeak + ". Замер использует действующее значение.")
                }
            }
        }
        foreach ($settings in @($stock, $user)) {
            foreach ($key in $settings.Options.Keys) { $installedOptions[$key] = $settings.Options[$key] }
        }
        $shaders = if ($user.ResetShaders) { @($user.Shaders) } else { @($stock.Shaders + $user.Shaders | Select-Object -Unique) }
        $skippedSettings = @($stock.Skipped + $user.Skipped | Sort-Object -Unique)
    } else {
        foreach ($entry in @($def.mpv.PSObject.Properties) + @($color.mpv.PSObject.Properties)) {
            if ($entry.Name -ne 'vf-remove') { $options[$entry.Name] = $entry.Value }
        }
        if ($def.mpv.PSObject.Properties['glsl-shaders'] -eq $null) { $shaders = @('noise_static_luma.hook') }
    }
    foreach ($key in $installedOptions.Keys) { $options[$key] = $installedOptions[$key] }
    foreach ($key in $plan.CinemaOptions.Keys) { $options[$key] = $plan.CinemaOptions[$key] }
    $lines = @(foreach ($key in $options.Keys) { "$key=$($options[$key])" })
    $loadedShaders = @(foreach ($name in $shaders) {
        $shader = Join-Path $plan.PlayerRoot ('portable_config/shaders/' + $name)
        Assert-LocalPath $shader -AllowMissing
        if (![IO.File]::Exists($shader)) {
            if ($preserve) { $skippedSettings += "shader:$name" }
            continue
        }
        $stagedShader = Join-Path $confDir $name
        [IO.File]::Copy($shader, $stagedShader)
        if ($preserve -and (Get-FileHash -LiteralPath $stagedShader -Algorithm SHA256).Hash -notin $stockShaderHashes[$name]) {
            $skippedSettings += "shader-hash:$name"
            continue
        }
        $lines += "glsl-shader=~~/$name"
        $name
    })
    if ($skippedSettings.Count) {
        Write-Warning ("Изолированный бенчмарк не перенёс параметры mpv: " + ($skippedSettings -join ', '))
    }
    [IO.File]::WriteAllLines((Join-Path $confDir 'mpv.conf'),[string[]]$lines,$utf8)
    [IO.File]::WriteAllText((Join-Path $confDir 'input.conf'),"ESC quit`nCLOSE_WIN quit`n",$utf8)
    [pscustomobject]@{
        Player = $player; Root = $Stage; ConfigDir = $confDir; Profile = $(if ($noAi -or $spanOnly) { $Profile } else { $plan.Profile }); ColorMode = $plan.ColorMode
        Models = $plan.Models; Filter = $filter; Eligibility = $def.eligibility; Scale = $(if ($noAi) { 1 } else { $def.expectedScale })
        ExperimentalOutput = $(if (!$noAi) { Get-TelemetryValue $def 'experimentalOutput' })
        Enhanced = Get-TelemetryValue $color 'enhancedOptions'; Chains = @(Get-Chains $def)
        BackendConfigured = $(if ($requireNative) { 'CUDA native-only' } elseif ($backend) { $backend } else { 'CUDA' })
        RequireNative = $requireNative -and !$noAi; NativeConfigured = $(if ($requireNative) { 'required' } else {
            [regex]::Match($global,'(?m)^native=(\S+)').Groups[1].Value
        })
        BackendLibrary = [IO.Path]::GetFileName($lib)
        PreserveInstalledColor = $preserve; InstalledOptions=$installedOptions; InstalledShaders=$loadedShaders
        CinemaOptions=$plan.CinemaOptions
        OmittedInstalledSettings=$skippedSettings; PriorUserTargetPeak=$previousUserPeak
    }
}

function Invoke-Player($Stage,[string]$Tag,[string]$Mode,[string]$Clip,[string]$Format,[string]$Smi) {
    $runDir = Join-Path $Stage.Root $Tag
    [void][IO.Directory]::CreateDirectory($runDir)
    $settings = Join-Path $runDir 'control.json'
    $report = Join-Path $runDir 'player.json'
    $trace = Join-Path $runDir 'vo.trace'
    $stats = Join-Path $runDir 'models.log'
    $log = Join-Path $runDir 'mpv.log'
    $hostedDesktopWarp = $env:GITHUB_ACTIONS -ceq 'true' -and $env:RUNNER_ENVIRONMENT -ceq 'github-hosted' -and
        $env:UAI_DESKTOP_BENCHMARK_WARP -ceq '1' -and $Stage.Profile -ceq 'Original' -and
        $Stage.ColorMode -ceq 'InstalledColor' -and $Mode -ceq 'clocked'
    $hardwareDecode = if ($hostedDesktopWarp) { 'no' } else { 'nvdec' }
    Put-Json $settings ([ordered]@{
        start = $StartSeconds; warmup = $WarmupSeconds; seconds = $MeasureSeconds; mode = $Mode
        report = $report; modelLog = $stats; filter = ($Stage.Filter + ':stats=' + (Quote-Mpv $stats))
        eligibility = $Stage.Eligibility; scale = $Stage.Scale; chains = $Stage.Chains
        enhancedOptions = $Stage.Enhanced; hardwareDecode = $hardwareDecode
        experimentalOutput = $Stage.ExperimentalOutput; compareCinemaQhd = $CompareCinemaQhd.IsPresent -or $CompareCinemaStages.IsPresent
        guard = $guardScript; confirmedSdr = $ConfirmSdr.IsPresent
    })
    $args = @("--config-dir=$($Stage.ConfigDir)", '--load-scripts=no', '--load-auto-profiles=no', '--ytdl=no',
        '--load-unsafe-playlists=no','--use-filedir-conf=no','--autoload-files=no','--ordered-chapters=no',
        '--demuxer=lavf',"--demuxer-lavf-format=$Format",'--demuxer-lavf-o=protocol_whitelist=file',
        '--process-instance=multi','--auto-load-folder=no','--window-minimized=no','--idle=no','--keep-open=no',
        '--resume-playback=no','--save-position-on-quit=no','--cache=no','--cache-pause=no','--input-default-bindings=no',
        '--pause=no','--sid=no','--osd-level=0','--osd-bar=no',"--hwdec=$hardwareDecode",'--video-sync=audio',
        '--audio-buffer=0.6','--hr-seek=yes',"--start=$($StartSeconds.ToString($invariant))",
        "--gpu-shader-cache-dir=$($Stage.Root)","--script=$controlScript","--log-file=$log",'--terminal=no')
    if ([IO.Path]::GetFileName($Stage.Player) -ne 'mpvnet.exe') {
        $args = @($args | Where-Object { $_ -notmatch '^--(?:process-instance|auto-load-folder)=' })
    }
    if ($hostedDesktopWarp) {
        # Force the hosted Desktop fixture's software adapter while still recording real gpu-next flips.
        $args += @('--gpu-api=d3d11', '--gpu-context=d3d11', '--d3d11-warp=yes')
    }
    if ($Mode -eq 'prepare') {
        $args += @('--vo=null','--vo-null-accept-hwframes=yes','--force-window=no','--no-audio','--loop-file=inf')
        $timeout = $PrepareTimeoutSeconds
    } else {
        $args += @('--fullscreen=yes','--force-render=yes',"--dump-stats=$trace")
        $timeout = [math]::Max(90, ($WarmupSeconds + $MeasureSeconds) * 3)
        if ($Mode -eq 'throughput') {
            $args += @('--untimed=yes','--no-audio','--framedrop=no','--vulkan-swap-mode=immediate','--opengl-swapinterval=0','--d3d11-sync-interval=0')
        } else { $args += '--framedrop=vo' }
    }
    $args += @('--',$Clip)
    $sampler = $null
    $sampleText = ''
    if ($Smi -and $Mode -ne 'prepare') {
        try {
            $sampler = Start-BenchmarkChild -Exe $Smi -Arguments @(
                '--query-gpu=index,name,timestamp,utilization.gpu,memory.used,temperature.gpu,power.draw,driver_version',
                '--format=csv,noheader,nounits','-lms','500') -Directory $runDir
        } catch { Write-Warning 'Не удалось запустить nvidia-smi. Показатели GPU останутся неизвестны.' }
    }
    try {
        $envOverrides = @{AJ_BENCH_CONFIG=$settings; MPV_HOME=$Stage.ConfigDir; MPVNET_HOME=$Stage.ConfigDir}
        $child = Start-BenchmarkChild -Exe $Stage.Player -Arguments $args -Directory $runDir -Environment $envOverrides
        $result = Complete-BenchmarkChild $child $timeout
        if ($result.Errors) { [IO.File]::WriteAllText((Join-Path $runDir 'stderr.txt'),$result.Errors,$utf8) }
        if ($result.Output) { [IO.File]::WriteAllText((Join-Path $runDir 'stdout.txt'),$result.Output,$utf8) }
    } finally {
        if ($sampler) {
            try { $sampleText = (Complete-BenchmarkChild $sampler 5 -Stop).Output }
            catch { Write-Warning 'Завершение nvidia-smi не вернуло измерения.' }
        }
    }
    $data = if ([IO.File]::Exists($report)) { [IO.File]::ReadAllText($report) | ConvertFrom-Json }
    [pscustomobject]@{
        Data = $data; ExitCode = $result.ExitCode; Trace = $trace; Gpu = $sampleText; Log = $log
        ModelEvidence = $(if ([IO.File]::Exists($stats)) { [IO.File]::ReadAllText($stats) })
    }
}

function Copy-PlayerDiagnostics($Row, $Data) {
    $first = Get-TelemetryValue $Data 'first'
    $last = Get-TelemetryValue $Data 'last'
    foreach ($key in @('sourceFps','estimatedVfFps','outputWidth','outputHeight','sourceWidth','sourceHeight',
        'renderWidth','renderHeight','displayHz','hardwareDecode','hasAudio','sourceTransfer','sourcePrimaries',
        'sourceMatrix','sourceFormat','sourceHwFormat','effectiveTransfer','effectivePrimaries','effectiveMatrix','dolbyVision','reportedTargetTransfer',
        'inverseToneMapping','targetPeakOption','targetTrcOption','debandOption')) {
        $value = Get-TelemetryValue $last $key
        if ($null -eq $value) { $value = Get-TelemetryValue $first $key }
        $Row[$key] = $value
    }
    foreach ($key in @('targetFps','avSyncMaxMs','avSyncP95Ms','modelReadySeconds','expectedRife',
        'bypassCode','bypassReason','sdrDecision')) {
        $Row[$key] = Get-TelemetryValue $Data $key
    }
    $status = Get-TelemetryValue $Data 'chainStatus'
    if ($status) { $Row.chainStatus = $status }
}

if ($CompareCinemaStages -and $CompareCinemaQhd) { throw 'Выберите один режим сравнения.' }
if ($PSBoundParameters.ContainsKey('StageTarget') -and !$CompareCinemaStages) { throw '-StageTarget используется с -CompareCinemaStages.' }
if ($CompareCinemaStages -or $CompareCinemaQhd) {
    if ($PSBoundParameters.ContainsKey('Profiles') -or $PSBoundParameters.ContainsKey('ColorMode')) {
        throw 'Режим сравнения сам выбирает профили и цвет.'
    }
    if ($CompareCinemaStages) {
        $stageBase = @{ FullHd='CinemaFullHdExperimental'; Qhd='CinemaQhdExperimental'; Uhd='CinemaBalanced' }[$StageTarget]
        $Profiles = @('Original','CinemaNoAiControl','CinemaSpanControl',$stageBase)
    } else { $Profiles = @('CinemaBalanced','CinemaQhdExperimental') }
    $ColorMode = @('InstalledColor')
    $IncludeThroughput = $true
}
if (!$VideoPath) { $VideoPath = (Read-Host 'Введите путь к локальному MKV, MP4 или другому видеофайлу').Trim('"') }
$source = Get-Item -LiteralPath (Resolve-BenchmarkLocal $VideoPath) -Force
$PlayerRoot = Resolve-BenchmarkLocal $PlayerRoot
if ($source -isnot [IO.FileInfo] -or !$formats.ContainsKey($source.Extension)) { throw 'Укажите существующий файл в поддерживаемом контейнере.' }
Assert-LocalPath $PSScriptRoot
Assert-LocalPath $guardScript
if (@($Profiles | Select-Object -Unique).Count -ne $Profiles.Count -or $Profiles.Count -eq 0) { throw 'Укажите уникальные профили.' }
if ($ColorMode -and @($ColorMode | Select-Object -Unique).Count -ne $ColorMode.Count) { throw 'Укажите уникальные цветовые режимы.' }
foreach ($id in $Profiles + @($ColorMode | Where-Object { $_ })) { if ($id -notmatch '^[A-Za-z][A-Za-z0-9]{0,32}$') { throw 'Недопустимое имя профиля или режима.' } }
$smi = Join-Path ([Environment]::GetFolderPath('System')) 'nvidia-smi.exe'
if (![IO.File]::Exists($smi)) { $smi = Join-Path ([Environment]::GetFolderPath('ProgramFiles')) 'NVIDIA Corporation/NVSMI/nvidia-smi.exe' }
if (![IO.File]::Exists($smi)) { $smi = $null }
$catalogPath = Join-Path $PSScriptRoot 'profiles/catalog.json'
$colorPath = Join-Path $PSScriptRoot 'profiles/colors.json'
$catalogHash = (Get-FileHash -LiteralPath $catalogPath -Algorithm SHA256).Hash.ToLowerInvariant()
$colorHash = (Get-FileHash -LiteralPath $colorPath -Algorithm SHA256).Hash.ToLowerInvariant()
$guardHash = (Get-FileHash -LiteralPath $guardScript -Algorithm SHA256).Hash.ToLowerInvariant()
$catalog = [IO.File]::ReadAllText($catalogPath) | ConvertFrom-Json
$installedColorComparison = !$ColorMode -and @($Profiles | Where-Object {
    (Get-TelemetryValue (Get-TelemetryValue $catalog $_) 'preserveUserColor') -eq $true
}).Count -gt 0
$reports = Join-Path $PSScriptRoot 'reports'
Assert-LocalPath $reports -AllowMissing
[void][IO.Directory]::CreateDirectory($reports)
$target = Join-Path $reports ('benchmark-' + [guid]::NewGuid().ToString('N'))
[void][IO.Directory]::CreateDirectory($target)
Assert-LocalPath $target
$all = New-Object 'System.Collections.Generic.List[object]'
$stages = New-Object 'System.Collections.Generic.List[object]'
$modes = @('clocked')
if ($IncludeThroughput) { $modes += 'throughput' }
$hold = [IO.File]::Open($source.FullName,[IO.FileMode]::Open,[IO.FileAccess]::Read,[IO.FileShare]::Read)
try {
    $algorithm = [Security.Cryptography.SHA256]::Create()
    try { $clipHash = ([BitConverter]::ToString($algorithm.ComputeHash($hold))).Replace('-','').ToLowerInvariant() }
    finally { $algorithm.Dispose() }
    foreach ($id in $Profiles) {
        $colors = $ColorMode
        if (!$colors) {
            $entry = Get-TelemetryValue $catalog $id
            $colors = @(if ($id -eq 'Original' -and $installedColorComparison) { 'InstalledColor' }
                elseif ($entry) { $entry.defaultColorMode } else { 'Unknown' })
        }
        foreach ($color in $colors) {
            $directory = Join-Path $target ($id + '-' + $color)
            $stage = $null
            $prep = $null
            $prepBackend = $null
            try {
                $stage = Read-Stage $id $color $directory
                $prepareSeconds = $null
                $compileSeconds = $null
                if ($stage.Scale -gt 1) {
                    Write-Host "Подготовка $id / $color"
                    $prep = Invoke-Player $stage 'prepare' 'prepare' $source.FullName $formats[$source.Extension] $null
                    if ($prep.ExitCode -ne 0 -or (Get-TelemetryValue $prep.Data 'chainStatus') -ne 'active') {
                        $detail = Get-TelemetryValue $prep.Data 'bypassReason'
                        if (!$detail) { $detail = Get-TelemetryValue $prep.Data 'reason' }
                        if (!$detail) { $detail = 'Нейросетевая цепочка не подтверждена.' }
                        throw "Подготовка завершилась с кодом $($prep.ExitCode). $detail"
                    }
                    $prepBackend = Get-ModelBackendEvidence $prep.ModelEvidence $stage.Chains (Get-TelemetryValue $prep.Data 'last')
                    if ($stage.RequireNative -and !$prepBackend.NativeVerified) {
                        throw 'Подготовка не подтвердила Native CUDA для каждого активного шага.'
                    }
                    $prepareSeconds = Get-TelemetryValue $prep.Data 'modelReadySeconds'
                    $compile = @(Get-ChildItem -LiteralPath $stage.Root -Recurse -File -Filter '*.build.log' | ForEach-Object {
                        $message = [IO.File]::ReadAllText($_.FullName)
                        foreach ($m in [regex]::Matches($message,'(?i)Engine built in\s+([0-9.]+)\s+sec')) {
                            [double]::Parse($m.Groups[1].Value,$invariant)
                        }
                    })
                    if ($compile.Count) { $compileSeconds = ($compile | Measure-Object -Sum).Sum }
                }
                $stages.Add([pscustomobject]@{ Profile=$id; Color=$color; Stage=$stage; Error=$null; PrepRun=$prep; PrepBackend=$prepBackend; Prepare=$prepareSeconds; Compile=$compileSeconds })
            } catch {
                $stages.Add([pscustomobject]@{ Profile=$id; Color=$color; Stage=$stage; Error=$_.Exception.Message; PrepRun=$prep; PrepBackend=$prepBackend; Prepare=$null; Compile=$null })
            }
        }
    }
    for ($round = 1; $round -le $Repeats; $round++) {
        $order = $stages.ToArray()
        if ($round % 2 -eq 0) { [array]::Reverse($order) }
        foreach ($stage in $order) {
            foreach ($mode in $modes) {
                $row = [ordered]@{
                    profile=$stage.Profile; colorMode=$stage.Color; round=$round; mode=$mode; status='error';
                    clockedQuality = $(if ($mode -eq 'clocked') { 'unknown' } else { 'not-applicable' })
                    clockedQualityReason=$null; voIntervals=$null;
                    reason=$null; telemetryValid=$false; chainStatus='unverified'; bypassCode=$null; bypassReason=$null;
                    sdrDecision=$null; confirmedSdr=$ConfirmSdr.IsPresent;
                    controllerWindowComplete=$null; windowComplete=$false;
                    requestedMediaStartSeconds=$StartSeconds + $WarmupSeconds;
                    requestedMediaEndSeconds=$StartSeconds + $WarmupSeconds + $MeasureSeconds;
                    observedMediaStartSeconds=$null; observedMediaEndSeconds=$null; observedMediaSeconds=$null;
                    observedWallSeconds=$null; expectedWallSeconds=$null;
                    traceCoverageRatio=$null; traceRequestedCoverageRatio=$null; traceLeadSeconds=$null; traceTailSeconds=$null;
                    producedPairsPerSecond=$null; sourceMarkers=$null; intermediateMarkers=$null; inputFrameWallMs=$null;
                    sourceFps=$null; targetFps=$null; estimatedVfFps=$null; voFps=$null; drop=$null; decoderDrop=$null;
                    avSyncMaxMs=$null; avSyncP95Ms=$null; mediaSpeedRatio=$null; outputWidth=$null; outputHeight=$null;
                    sourceWidth=$null; sourceHeight=$null; traceP95Ms=$null; traceMaxMs=$null; traceSeconds=$null;
                    srOutputRaster=$null; rifeInputRaster=$null; rifePaddedRaster=$null;
                    voDrawP95Ms=$null; voDrawSamples=$null; throughputMsPerOutputFrame=$null;
                    renderWidth=$null; renderHeight=$null; displayHz=$null; hardwareDecode=$null; hasAudio=$null;
                    sourceTransfer=$null; sourcePrimaries=$null; sourceMatrix=$null; effectiveTransfer=$null;
                    effectivePrimaries=$null; effectiveMatrix=$null; dolbyVision=$null;
                    sourceFormat=$null; sourceHwFormat=$null;
                    reportedTargetTransfer=$null; inverseToneMapping=$null; targetPeakOption=$null; targetTrcOption=$null;
                    debandOption=$null; cinemaSessionOptions=$null;
                    backendConfigured=$null;
                    backendObserved=$null; backendSteps=$null; nativeBackendVerified=$false; nativeConfigured=$null; backendLibrary=$null;
                    preserveInstalledColor=$false; installedRenderOptions=$null; installedShaders=$null; omittedInstalledSettings=$null;
                    priorUserTargetPeak=$null;
                    expectedScale=$null; expectedRife=$null; modelEvidence=$null; modelFiles=$null;
                    modelReadySeconds=$null; prepareSeconds=$stage.Prepare; tensorRTBuildSeconds=$stage.Compile;
                    gpu=$null; exitCode=$null; prepareExitCode=$null; errors=$null; warningCount=$null
                }
                try {
                    if ($stage.Stage) {
                        $row.backendConfigured = $stage.Stage.BackendConfigured
                        $row.nativeConfigured = $stage.Stage.NativeConfigured
                        $row.backendLibrary = $stage.Stage.BackendLibrary
                        $row.preserveInstalledColor = $stage.Stage.PreserveInstalledColor
                        $row.installedRenderOptions = $stage.Stage.InstalledOptions
                        $row.cinemaSessionOptions = $stage.Stage.CinemaOptions
                        $row.installedShaders = $stage.Stage.InstalledShaders
                        $row.omittedInstalledSettings = $stage.Stage.OmittedInstalledSettings
                        $row.priorUserTargetPeak = $stage.Stage.PriorUserTargetPeak
                        $row.modelFiles = $stage.Stage.Models
                        $row.expectedScale = $stage.Stage.Scale
                    }
                    if ($stage.PrepRun) { $row.prepareExitCode = $stage.PrepRun.ExitCode }
                    if ($stage.Error) {
                        if ($stage.PrepRun) {
                            Copy-PlayerDiagnostics $row $stage.PrepRun.Data
                            $row.modelEvidence = $stage.PrepRun.ModelEvidence
                        }
                        if ($stage.PrepBackend) {
                            $row.backendObserved = $stage.PrepBackend.Observed
                            $row.backendSteps = $stage.PrepBackend.Steps
                        }
                        throw $stage.Error
                    }
                    Write-Host "Прогон $round/$Repeats $($stage.Profile) / $($stage.Color) / $mode"
                    $run = Invoke-Player $stage.Stage ("$round-$mode") $mode $source.FullName $formats[$source.Extension] $smi
                    $row.exitCode = $run.ExitCode
                    $row.modelEvidence = $run.ModelEvidence
                    $rasters = Get-CinemaRasterEvidence $run.ModelEvidence
                    $row.srOutputRaster = $rasters.srOutputRaster
                    $row.rifeInputRaster = $rasters.rifeInputRaster
                    $row.rifePaddedRaster = $rasters.rifePaddedRaster
                    if ([IO.File]::Exists($run.Log)) {
                        $messages = @([IO.File]::ReadLines($run.Log) | Where-Object { $_ -match '^\[.*?\]\[([ew])\]' })
                        $row.warningCount = @($messages | Where-Object { $_ -match '^\[.*?\]\[w\]' }).Count
                        $row.errors = @($messages | Where-Object { $_ -match '^\[.*?\]\[e\]' } | ForEach-Object { $_.Replace($source.FullName,'<video>') } | Select-Object -First 10)
                    }
                    $data = $run.Data
                    $sample = Get-TelemetryValue $data 'last'
                    $from = Get-TelemetryValue $data 'first'
                    Copy-PlayerDiagnostics $row $data
                    $startPos = Get-TelemetryValue $from 'pos'
                    $endPos = Get-TelemetryValue $sample 'pos'
                    if ($row.expectedRife -eq 4262 -and $null -ne $startPos -and $endPos -gt $startPos) {
                        $produced = Measure-FilterCadence $run.Log $startPos $endPos $row.sourceFps
                        if ($produced) {
                            $row.producedPairsPerSecond = $produced.pairsPerSecond
                            $row.sourceMarkers = $produced.sourceMarkers
                            $row.intermediateMarkers = $produced.intermediateMarkers
                        }
                    }
                    $backendProof = Get-ModelBackendEvidence $run.ModelEvidence $stage.Stage.Chains $sample
                    $row.backendObserved = $backendProof.Observed
                    $row.backendSteps = $backendProof.Steps
                    $row.nativeBackendVerified = $backendProof.NativeVerified
                    $row.controllerWindowComplete = Get-TelemetryValue $data 'windowComplete'
                    $flip = $null
                    $traceIssue = 'Нет данных для расчёта покрытия трассы VO.'
                    $firstMono = Get-TelemetryValue $from 'mono'
                    $lastMono = Get-TelemetryValue $sample 'mono'
                    if ($null -ne $firstMono -and $lastMono -gt $firstMono) {
                        try { $flip = Measure-OutputTrace -Path $run.Trace -Start $firstMono -End $lastMono }
                        catch { $traceIssue = $_.Exception.Message }
                    }
                    $window = Get-PlaybackWindow -First $from -Last $sample -RequestedStart $row.requestedMediaStartSeconds -RequestedSeconds $MeasureSeconds -Mode $mode -ObservedVoFps (Get-TelemetryValue $flip 'fps')
                    $row.observedMediaStartSeconds = $window.mediaStartSeconds
                    $row.observedMediaEndSeconds = $window.mediaEndSeconds
                    $row.observedMediaSeconds = $window.mediaSeconds
                    $row.observedWallSeconds = $window.wallSeconds
                    $row.expectedWallSeconds = $window.targetWallSeconds
                    $row.mediaSpeedRatio = $window.speed
                    if ($window.speed -gt 0 -and $row.targetFps -gt 0) {
                        if ($null -ne $flip) {
                            $row.voIntervals = $flip.intervals
                            $row.voFps = $flip.fps
                            $row.traceP95Ms = $flip.p95Ms
                            $row.voDrawP95Ms = $flip.voDrawP95Ms
                            $row.voDrawSamples = $flip.voDrawSamples
                            if ($mode -eq 'throughput') { $row.throughputMsPerOutputFrame = 1000 / $flip.fps }
                            $row.traceMaxMs = $flip.maxMs
                            $row.traceSeconds = $flip.seconds
                            $coverage = Get-TraceCoverage -Trace $flip -Window $window -TargetFps $row.targetFps
                            $row.traceCoverageRatio = $coverage.observedRatio
                            $row.traceRequestedCoverageRatio = $coverage.requestedRatio
                            $row.traceLeadSeconds = $coverage.leadSeconds
                            $row.traceTailSeconds = $coverage.tailSeconds
                            $traceIssue = $coverage.issue
                        }
                        if ($run.Gpu) {
                            $firstEpoch = Get-TelemetryValue $from 'epoch'
                            $lastEpoch = Get-TelemetryValue $sample 'epoch'
                            if ($firstEpoch -and $lastEpoch) { $row.gpu = Get-SampleGpu $run.Gpu $firstEpoch $lastEpoch $GpuIndex }
                        }
                    }
                    if ($row.expectedScale -gt 1 -and $row.chainStatus -eq 'bypassed') {
                        if ($row.bypassReason) { throw $row.bypassReason }
                        throw 'Нейросетевая цепочка пропущена.'
                    }
                    $detail = Get-TelemetryValue $data 'reason'
                    if ($run.ExitCode -ne 0 -or $detail -or !$data -or !$sample -or !$from) {
                        throw "Не завершено окно измерений (код $($run.ExitCode)). $detail"
                    }
                    if ($window.issue) { throw $window.issue }
                    if ($stage.Stage.RequireNative -and !$row.nativeBackendVerified) {
                        if ($row.backendObserved) { throw ("Требуется Native CUDA для каждого шага. Фактически: " + $row.backendObserved + '.') }
                        throw 'Native CUDA не подтверждён для каждого активного шага.'
                    }
                    if ($row.controllerWindowComplete -ne $true) { throw 'Контроллер не подтвердил завершение окна измерений.' }
                    foreach ($counter in @('drop','decoderDrop')) {
                        $initial = Get-TelemetryValue $from $counter
                        $final = Get-TelemetryValue $sample $counter
                        if ($null -eq $initial -or $null -eq $final -or $final -lt $initial) { throw "Счётчик $counter недоступен или сброшен." }
                        $row[$counter] = $final - $initial
                    }
                    $requiredChain = if ($row.expectedScale -gt 1) { 'active' } else { 'bypassed' }
                    if ($row.sourceFps -le 0 -or $row.targetFps -le 0 -or $row.chainStatus -ne $requiredChain) {
                        throw 'Недоступны обязательные данные о цепочке или каденции.'
                    }
                    if ($mode -eq 'clocked' -and $row.hasAudio -and $null -eq $row.avSyncMaxMs) { throw 'Звуковая дорожка есть, но измерение A/V sync недоступно.' }
                    if ($CompareCinemaStages -and $stage.Profile -in @('CinemaSpanControl', $stageBase)) {
                        $targetSize = @{ FullHd='1920x1080'; Qhd='2560x1440'; Uhd='3840x2160' }[$StageTarget]
                        $rifeExpected = $stage.Profile -eq $stageBase
                        if ($row.srOutputRaster -ne '3840x2160' -or
                            "$($row.outputWidth)x$($row.outputHeight)" -ne $targetSize -or
                            ($rifeExpected -and ($row.rifeInputRaster -ne $targetSize -or $row.expectedRife -ne 4262)) -or
                            (!$rifeExpected -and ($row.rifeInputRaster -or $row.expectedRife -ne 0))) {
                            throw 'Применённый состав этапов или растр отличается от контрольного варианта.'
                        }
                    }
                    if ($CompareCinemaQhd) {
                        $expectedRifeRaster = if ($stage.Profile -eq 'CinemaBalanced') { '3840x2160' } else { '2560x1440' }
                        if ($row.srOutputRaster -ne '3840x2160' -or $row.rifeInputRaster -ne $expectedRifeRaster -or
                            "$($row.outputWidth)x$($row.outputHeight)" -ne $expectedRifeRaster -or
                            [math]::Abs($row.sourceFps * 2 - $row.targetFps) -gt 0.001) {
                            throw 'Журнал модели и параметры плеера не подтвердили растр SPAN, вход RIFE и каденцию 2:1.'
                        }
                    }
                    if ($traceIssue) { throw $traceIssue }
                    $row.windowComplete = $true
                    $row.status = 'ok'
                    $row.telemetryValid = $true
                    $row.inputFrameWallMs = Get-ThroughputInputFrameMs $row
                    if ($mode -eq 'clocked') {
                        $quality = Get-ClockedPlaybackQuality $row
                        $row.clockedQuality = $quality.status
                        $row.clockedQualityReason = $quality.reason
                    }
                } catch { $row.reason = $_.Exception.Message.Replace($source.FullName,'<video>') }
                $all.Add([pscustomobject]$row)
            }
        }
    }
} finally { $hold.Dispose() }

if ((Get-FileHash -LiteralPath $catalogPath -Algorithm SHA256).Hash -ne $catalogHash -or
    (Get-FileHash -LiteralPath $colorPath -Algorithm SHA256).Hash -ne $colorHash -or
    (Get-FileHash -LiteralPath $guardScript -Algorithm SHA256).Hash -ne $guardHash) {
    throw 'Каталог или правила SDR изменились во время измерения. Повторите запуск с сохранённой версией.'
}
$data = [ordered]@{
    schemaVersion = 1; catalogSha256 = $catalogHash; colorsSha256 = $colorHash; guardSha256 = $guardHash
    clipSha256 = $clipHash; startSeconds = $StartSeconds; measureSeconds = $MeasureSeconds
    warmupSeconds = $WarmupSeconds; rounds = $Repeats; confirmedSdr = $ConfirmSdr.IsPresent; runs = $all.ToArray()
}
Put-Json (Join-Path $target 'results.json') $data
$csvParameters = @{ LiteralPath = (Join-Path $target 'results.csv'); Encoding = 'UTF8' }
if ($PSVersionTable.PSVersion.Major -lt 6) { $csvParameters.NoTypeInformation = $true }
$all | Select-Object profile,colorMode,round,mode,status,reason,chainStatus,bypassCode,bypassReason,sdrDecision,confirmedSdr,
    telemetryValid,clockedQuality,clockedQualityReason,voIntervals,controllerWindowComplete,windowComplete,requestedMediaStartSeconds,requestedMediaEndSeconds,
    observedMediaStartSeconds,observedMediaEndSeconds,observedMediaSeconds,observedWallSeconds,expectedWallSeconds,
    traceCoverageRatio,traceRequestedCoverageRatio,traceLeadSeconds,traceTailSeconds,sourceFps,targetFps,
    sourceTransfer,sourcePrimaries,sourceMatrix,sourceFormat,sourceHwFormat,effectiveTransfer,effectivePrimaries,effectiveMatrix,dolbyVision,
    reportedTargetTransfer,inverseToneMapping,targetPeakOption,targetTrcOption,debandOption,priorUserTargetPeak,
    estimatedVfFps,voFps,drop,decoderDrop,avSyncMaxMs,mediaSpeedRatio,sourceWidth,sourceHeight,outputWidth,outputHeight,
    producedPairsPerSecond,sourceMarkers,intermediateMarkers,inputFrameWallMs,srOutputRaster,rifeInputRaster,rifePaddedRaster,renderWidth,renderHeight,displayHz,voDrawP95Ms,voDrawSamples,throughputMsPerOutputFrame,traceP95Ms,traceMaxMs,traceSeconds,modelReadySeconds,prepareSeconds,tensorRTBuildSeconds,
    backendConfigured,backendObserved,nativeBackendVerified,nativeConfigured,backendLibrary,preserveInstalledColor,@{n='models';e={ ($_.modelFiles | Where-Object { $null -ne $_ } | ForEach-Object { "$($_.File)=$($_.SHA256)" }) -join ' ' }},
    @{n='gpuName';e={ Get-TelemetryValue $_.gpu 'name' }},@{n='driver';e={ Get-TelemetryValue $_.gpu 'driver' }},
    @{n='gpuUtilizationAverage';e={ Get-TelemetryValue (Get-TelemetryValue $_.gpu 'utilization') 'average' }},
    @{n='vramMiBMax';e={ Get-TelemetryValue (Get-TelemetryValue $_.gpu 'vramMiB') 'max' }},@{n='gpuTemperatureMaxC';e={ Get-TelemetryValue (Get-TelemetryValue $_.gpu 'temperatureC') 'max' }},
    @{n='gpuPowerAverageW';e={ Get-TelemetryValue (Get-TelemetryValue $_.gpu 'powerW') 'average' }} | Export-Csv @csvParameters
$md = @('# Бенчмарк локального видео','',"Участок от $StartSeconds с, прогрев $WarmupSeconds с, замер $MeasureSeconds с. Повторов $Repeats.",'',
    '| Профиль | Цвет | Раунд | Режим | Цепочка | Цель FPS | VO FPS | Пропуски VO / декодер | Видео / VO, с | P95, мс | A/V макс., мс | Backend | Замер | Реальное время |',
    '|---|---|---:|---|---|---:|---:|---:|---:|---:|---:|---|---|---|')
foreach ($row in $all) {
    $fps = if ($null -ne $row.voFps) { $row.voFps.ToString('0.00',$invariant) } else { '—' }
    $interval = if ($null -ne $row.traceP95Ms) { $row.traceP95Ms.ToString('0.00',$invariant) } else { '—' }
    $media = if ($null -ne $row.observedMediaSeconds) { $row.observedMediaSeconds.ToString('0.000',$invariant) } else { '—' }
    $traceSpan = if ($null -ne $row.traceSeconds) { $row.traceSeconds.ToString('0.000',$invariant) } else { '—' }
    $quality = switch ($row.clockedQuality) {
        'below-target' { 'Ниже цели: ' + $row.clockedQualityReason }
        'meets-target' { 'Соответствует цели' }
        'not-applicable' { 'Без ограничения' }
        default { 'Не проверено' }
    }
    $avMax = if ($null -ne $row.avSyncMaxMs) { $row.avSyncMaxMs.ToString('0.00',$invariant) } else { '—' }
    $reason = ([string]$row.reason -replace '[\r\n|]+',' ' -replace '[<>&]','')
    $md += "| $($row.profile) | $($row.colorMode) | $($row.round) | $($row.mode) | $($row.chainStatus) | $($row.targetFps) | $fps | $($row.drop) / $($row.decoderDrop) | $media / $traceSpan | $interval | $avMax | $($row.backendObserved) | $($row.status) $reason | $quality |"
}
$md += @('','VO FPS измеряет завершения вызова вывода mpv. Частота развёртки и вывод отдельного кадра на панели определяются отдельно.',
    'Перед передачей файлов ознакомьтесь с локальными логами. Сырые логи могут содержать пути и метаданные клипа.')
if ($CompareCinemaQhd) {
    $md += @('', '## CinemaBalanced и эксперимент QHD', '',
        '| Раунд | Режим | Профиль | Выход SPAN | Вход RIFE | VO FPS | Пропуски VO / декодер | GPU, % | Пик VRAM, МиБ | Мощность, Вт | Интервал VO P95, мс | Вызов отрисовки P95, мс | Время на выходной кадр без ограничения, мс |',
        '|---:|---|---|---|---|---:|---|---:|---:|---:|---:|---:|---:|')
    foreach ($row in $all | Sort-Object round,mode,profile) {
        if (!$row.telemetryValid) {
            $md += "| $($row.round) | $($row.mode) | $($row.profile) | NOT VERIFIED |"
            continue
        }
        $values = @($row.round, $row.mode, $row.profile, $row.srOutputRaster, $row.rifeInputRaster,
            $row.voFps, "$($row.drop) / $($row.decoderDrop)",
            (Get-TelemetryValue (Get-TelemetryValue $row.gpu 'utilization') 'average'),
            (Get-TelemetryValue (Get-TelemetryValue $row.gpu 'vramMiB') 'max'),
            (Get-TelemetryValue (Get-TelemetryValue $row.gpu 'powerW') 'average'),
            $row.traceP95Ms, $row.voDrawP95Ms, $row.throughputMsPerOutputFrame)
        $cells = foreach ($value in $values) {
            if ($null -eq $value) { '—' }
            elseif ($value -is [double]) { $value.ToString('0.00',$invariant) }
            else { $value.ToString() }
        }
        $md += '| ' + ($cells -join ' | ') + ' |'
    }
    $md += @('', 'Пустой показатель означает отсутствие измерения. Подробные границы интервалов и сведения о GPU приведены в results.json.')
}
if ($CompareCinemaStages) {
    $md += @('', "## Этапы CinemaBalanced · $StageTarget", '',
        'Среднее время на исходный кадр рассчитано по завершённым прогонам без ограничения скорости и без пропусков. Разности включают побочные затраты на подготовку и вывод дополнительных кадров.',
        '', '| Раунд | Без AI, мс | SPAN и масштабирование, мс | С добавленным RIFE, мс | Разность SPAN − без AI, мс | Разность с RIFE − без RIFE, мс |',
        '|---:|---:|---:|---:|---:|---:|')
    foreach ($n in 1..$Repeats) {
        $rows = @($all | Where-Object { $_.round -eq $n -and $_.mode -eq 'throughput' -and $null -ne $_.inputFrameWallMs })
        $costs = @{}
        foreach ($entry in $rows) { $costs[$entry.profile] = $entry }
        $base = $costs['CinemaNoAiControl']
        $sr = $costs['CinemaSpanControl']
        $combo = $costs[$stageBase]
        $values = @((Get-TelemetryValue $base 'inputFrameWallMs'), (Get-TelemetryValue $sr 'inputFrameWallMs'),
            (Get-TelemetryValue $combo 'inputFrameWallMs'), (Get-PairedStageDifference $base $sr),
            (Get-PairedStageDifference $sr $combo))
        $cells = foreach ($val in $values) { if ($null -eq $val) { '—' } else { $val.ToString('0.00',$invariant) } }
        $md += "| $n | " + ($cells -join ' | ') + ' |'
    }
}
[IO.File]::WriteAllLines((Join-Path $target 'REPORT.md'),[string[]]$md,$utf8)
Write-Host "Результаты сохранены в $target"
if (@($all | Where-Object { $_.status -eq 'error' }).Count) { exit 2 }
