#requires -Version 5.1
[CmdletBinding()]
param(
    [Parameter(Mandatory)][string]$PlayerRoot,
    [Parameter(Mandatory)][string]$VideoPath,
    [Parameter(Mandatory)][string]$Evidence
)

$ErrorActionPreference = 'Stop'
Set-StrictMode -Version Latest
if ($PSVersionTable.PSEdition -ne 'Desktop' -or
    $PSVersionTable.PSVersion.Major -ne 5 -or $PSVersionTable.PSVersion.Minor -ne 1) {
    throw 'This acceptance case requires native Windows PowerShell 5.1.'
}
$project = [IO.Path]::GetFullPath((Join-Path $PSScriptRoot '../..'))
$reports = [IO.Directory]::CreateDirectory((Join-Path $project 'reports')).FullName
$before = @(Get-ChildItem -LiteralPath $reports -Directory -Filter 'benchmark-*' | ForEach-Object Name)
$config = Join-Path $PlayerRoot 'portable_config/mpv.conf'
$slot = Join-Path $PlayerRoot 'animejanai/animejanai.conf'
$bytes = [IO.File]::ReadAllBytes($config)
try {
    # Configure the disposable extracted Windows software-rendering fixture only.
    # These settings are read through the benchmark's normal InstalledColor path.
    [IO.File]::WriteAllLines($config, [string[]]@('include=~~/mpv-animejanai.conf',
        'profile=animejanai', 'gpu-api=d3d11', 'deband=no', 'scale=bilinear',
        'dscale=bilinear', 'cscale=bilinear', 'glsl-shaders=""'))
    $configHash = (Get-FileHash -LiteralPath $config).Hash
    $slotHash = (Get-FileHash -LiteralPath $slot).Hash

    $shell = Join-Path $PSHOME 'powershell.exe'
    & $shell -NoLogo -NoProfile -NonInteractive -File (Join-Path $project 'Benchmark.ps1') `
        -PlayerRoot $PlayerRoot -VideoPath $VideoPath -Profiles Original -ColorMode InstalledColor `
        -WarmupSeconds 2 -MeasureSeconds 5 -Repeats 1
    $exitCode = $LASTEXITCODE
    $new = @(Get-ChildItem -LiteralPath $reports -Directory -Filter 'benchmark-*' | Where-Object { $_.Name -notin $before })
    if ($new.Count -ne 1) { throw "Desktop 5.1 benchmark (exit $exitCode) did not create its report directory." }
    $path = $new[0].FullName
    $result = [IO.File]::ReadAllText((Join-Path $path 'results.json')) | ConvertFrom-Json
    $runs = @($result.runs)
    if ($runs.Count -ne 1) { throw 'Expected exactly one clocked benchmark observation.' }
    $run = $runs[0]
    if ($exitCode -ne 0 -or $run.status -ne 'ok' -or !$run.telemetryValid -or !$run.windowComplete) {
        throw "Desktop 5.1 benchmark (exit $exitCode): $($run.reason); mpv: $($run.errors -join ' / ')"
    }
    if ($run.profile -cne 'Original' -or $run.mode -cne 'clocked' -or $run.chainStatus -cne 'bypassed' -or
        $run.colorMode -cne 'InstalledColor' -or $run.expectedScale -ne 1 -or $run.nativeBackendVerified -or
        [Math]::Abs($run.sourceFps - 24) -gt 0.01 -or $run.voFps -le 0 -or $run.voIntervals -le 0 -or $run.traceSeconds -lt 4 -or
        $run.clockedQuality -notin 'meets-target','below-target' -or
        $run.sourceWidth -ne 640 -or $run.outputWidth -ne 640 -or $run.outputHeight -ne 360 -or
        $result.clipSha256 -ne (Get-FileHash -LiteralPath $VideoPath).Hash) {
        throw 'Clocked Original did not report the expected local media, native dimensions and measured frame output.'
    }
    $csv = @(Import-Csv -LiteralPath (Join-Path $path 'results.csv'))
    if ($csv.Count -ne 1 -or $csv[0].status -ne 'ok' -or
        [int]$csv[0].voIntervals -ne $run.voIntervals -or $csv[0].clockedQuality -ne $run.clockedQuality -or
        [IO.File]::ReadAllText((Join-Path $path 'REPORT.md')) -notmatch 'Original') {
        throw 'Expected a readable CSV and Markdown report for this Desktop 5.1 run.'
    }
    if ((Get-FileHash -LiteralPath $config).Hash -ne $configHash -or (Get-FileHash -LiteralPath $slot).Hash -ne $slotHash) {
        throw 'Benchmark modified the installed player configuration.'
    }
    [void][IO.Directory]::CreateDirectory($Evidence)
    $summary = [ordered]@{
        powerShellEdition = $PSVersionTable.PSEdition; powerShellVersion = $PSVersionTable.PSVersion.ToString()
        player = 'mpv-AnimeJaNai 3.13.0'; media = 'synthetic 640x360 video, 24 fps'
        measurement = ($run | Select-Object profile,mode,status,sourceFps,voFps,voIntervals,clockedQuality,traceSeconds,drop,decoderDrop,hasAudio)
    }
    [IO.File]::WriteAllText((Join-Path $Evidence 'desktop-benchmark.json'), ($summary | ConvertTo-Json -Depth 4))
    Write-Host "PASS native Windows PowerShell $($PSVersionTable.PSVersion), real clocked mpv output, JSON/CSV/Markdown and intact configuration."
} finally {
    [IO.File]::WriteAllBytes($config, $bytes)
}
