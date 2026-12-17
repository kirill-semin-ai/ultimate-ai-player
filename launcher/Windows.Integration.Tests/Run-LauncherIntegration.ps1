#requires -Version 7.4
[CmdletBinding()]
param(
    [Parameter(Mandatory)] [string]$InstalledApp,
    [Parameter(Mandatory)] [string]$WorkDirectory
)

$ErrorActionPreference = 'Stop'
$root = [IO.Directory]::CreateDirectory($WorkDirectory).FullName
$playerDirectory = Join-Path $root 'mpv-AnimeJaNai-3.13.0'
$ffmpegDirectory = Join-Path $root 'ffmpeg-8.1'

function Get-VerifiedArchive([string]$Uri, [string]$ExpectedHash, [string]$Destination) {
    $archive = Join-Path $root ([Uri]$Uri).Segments[-1]
    if (!(Test-Path -LiteralPath $archive)) {
        & curl.exe --fail --location --silent --show-error --retry 2 --max-time 360 --output $archive $Uri
        if ($LASTEXITCODE -ne 0) { throw 'Download of a pinned test dependency failed.' }
    }
    $hash = (Get-FileHash -LiteralPath $archive -Algorithm SHA256).Hash
    if ($hash -ine $ExpectedHash) { throw 'SHA-256 of a pinned test dependency did not match.' }
    & $sevenZip x $archive "-o$Destination" -y -bso0 -bsp0
    if ($LASTEXITCODE -ne 0) { throw 'Extraction of a pinned test dependency failed.' }
}

$sevenZip = (Get-Command 7z.exe -ErrorAction SilentlyContinue).Source
if (!$sevenZip) { $sevenZip = Join-Path ([Environment]::GetEnvironmentVariable('ProgramFiles')) '7-Zip/7z.exe' }
if (!(Test-Path -LiteralPath $sevenZip)) { throw '7-Zip is unavailable on the Windows test runner.' }

$playerArchive = @{
    Uri = 'https://github.com/the-database/mpv-AnimeJaNai/releases/download/3.13.0/mpv-upscale-2x_animejanai-full-package-3.13.0.7z.001'
    ExpectedHash = '0bb6d838d6800c76972315797fb4527a8cf59985f1325ba0ee1141a0127635be'
    Destination = $playerDirectory
}
$ffmpegArchive = @{
    Uri = 'https://github.com/GyanD/codexffmpeg/releases/download/8.1/ffmpeg-8.1-essentials_build.7z'
    ExpectedHash = '9b299a21fc1ca36ac22e4911f8958404c228e4059583c4651743122a8d0a7e56'
    Destination = $ffmpegDirectory
}
Get-VerifiedArchive @playerArchive
Get-VerifiedArchive @ffmpegArchive

$players = @(Get-ChildItem -LiteralPath $playerDirectory -Recurse -File -Filter version.txt | Where-Object {
    [IO.File]::ReadAllText($_.FullName).Trim() -ceq '3.13.0' -and
    (Test-Path -LiteralPath (Join-Path $_.Directory.FullName 'mpv.exe') -PathType Leaf) -and
    (Test-Path -LiteralPath (Join-Path $_.Directory.FullName 'mpvnet.exe') -PathType Leaf)
})
if ($players.Count -ne 1) { throw 'Could not identify one exact 3.13.0 test installation containing both executables.' }

$guardProbe = Start-Process -FilePath (Join-Path $players[0].Directory.FullName 'mpv.exe') `
    -WorkingDirectory (Join-Path $PSScriptRoot '../..') -NoNewWindow -PassThru `
    -ArgumentList '--no-config', '--idle=yes', '--ao=null', '--vo=null', '--script=tests/Test-AdaptiveGuard.lua'
try {
    if (!$guardProbe.WaitForExit(20000)) {
        $guardProbe.Kill($true)
        throw 'The adaptive filter lifecycle regression timed out in the pinned mpv runtime.'
    }
    if ($guardProbe.ExitCode -ne 0) { throw 'Adaptive filter lifecycle regression failed.' }
} finally {
    $guardProbe.Dispose()
}

$ffmpeg = @(Get-ChildItem -LiteralPath $ffmpegDirectory -Recurse -File -Filter ffmpeg.exe)
if ($ffmpeg.Count -ne 1) { throw 'Could not identify one verified FFmpeg executable.' }
$assets = [IO.Directory]::CreateDirectory((Join-Path $root 'media')).FullName
$hls = [IO.Directory]::CreateDirectory((Join-Path $assets 'hls')).FullName
$dash = [IO.Directory]::CreateDirectory((Join-Path $assets 'dash')).FullName
$fixture = Join-Path $assets 'synthetic-sdr.mp4'
$arguments = @(
    '-y', '-hide_banner', '-loglevel', 'error', '-f', 'lavfi', '-i', 'color=c=steelblue:s=1280x720:r=24:d=6',
    '-c:v', 'libx264', '-threads', '2', '-crf', '25', '-preset', 'veryfast',
    '-color_primaries', 'bt709', '-colorspace', 'bt709', '-color_trc', 'bt709',
    '-movflags', '+faststart+write_colr', '-bsf:v', 'h264_metadata=colour_primaries=1:transfer_characteristics=1:matrix_coefficients=1',
    $fixture
)
& $ffmpeg[0].FullName @arguments
if ($LASTEXITCODE -ne 0) { throw 'Could not generate the synthetic SDR test video.' }

$ffmpegPath = $ffmpeg[0].FullName
& $ffmpegPath -y -hide_banner -loglevel error -i $fixture -c copy -hls_time 2 -hls_list_size 0 -f hls (Join-Path $hls 'stream.m3u8')
if ($LASTEXITCODE -ne 0) { throw 'Could not generate the HLS fixture.' }
Push-Location -LiteralPath $dash
try {
    & $ffmpegPath -y -hide_banner -loglevel error -i $fixture -c copy -seg_duration 2 -f dash 'stream.mpd'
    if ($LASTEXITCODE -ne 0) { throw 'Could not generate the DASH fixture.' }
} finally {
    Pop-Location
}
if (!(Test-Path -LiteralPath (Join-Path $dash 'stream.mpd') -PathType Leaf) -or
    !(Test-Path -LiteralPath (Join-Path $dash 'init-stream0.m4s') -PathType Leaf) -or
    !(Get-ChildItem -LiteralPath $dash -File -Filter 'chunk-stream0-*.m4s' | Select-Object -First 1)) {
    throw 'The synthetic DASH manifest and its initialization and media fragments must be in the same directory.'
}
& (Join-Path $PSScriptRoot 'New-AdaptiveFixtures.ps1') -Ffmpeg $ffmpegPath -Assets $assets
& $ffmpegPath -y -hide_banner -loglevel error -f lavfi -i 'sine=frequency=440:sample_rate=48000:duration=6' -c:a aac (Join-Path $assets 'external-audio.m4a')
if ($LASTEXITCODE -ne 0) { throw 'Could not generate the split-stream audio fixture.' }

$subtitleEnglish = Join-Path $assets 'track-en.srt'
$subtitleRussian = Join-Path $assets 'track-ru.srt'
[IO.File]::WriteAllText($subtitleEnglish, "1`n00:00:00,000 --> 00:00:02,500`nEnglish fixture`n")
[IO.File]::WriteAllText($subtitleRussian, "1`n00:00:00,000 --> 00:00:02,500`nRussian fixture`n")
$trackFixture = Join-Path $assets 'track-fixture.mkv'
& $ffmpegPath -y -hide_banner -loglevel error -i $fixture `
    -f lavfi -i 'sine=frequency=440:sample_rate=48000:duration=6' `
    -f lavfi -i 'sine=frequency=880:sample_rate=48000:duration=6' `
    -i $subtitleEnglish -i $subtitleRussian -map 0:v -map 1:a -map 2:a -map 3:0 -map 4:0 `
    -c:v copy -c:a aac -c:s srt -metadata:s:a:0 language=eng -metadata:s:a:1 language=rus `
    -metadata:s:s:0 language=eng -metadata:s:s:1 language=rus $trackFixture
if ($LASTEXITCODE -ne 0) { throw 'Could not generate the multi-track fixture.' }

$recoveryFixture = Join-Path $assets 'recovery-fixture.mp4'
& $ffmpegPath -y -hide_banner -loglevel error -f lavfi -i 'testsrc2=s=640x360:r=24:d=6' `
    -c:v libx264 -threads 2 -crf 22 -preset veryfast -movflags +faststart $recoveryFixture
if ($LASTEXITCODE -ne 0 -or (Get-Item -LiteralPath $recoveryFixture).Length -lt 65536) {
    throw 'Could not generate a sufficiently large progressive MP4 for the interruption test.'
}

# Keyframes at one-second intervals let the real demuxer seek precisely within and outside its cache.
$seekFixture = Join-Path $assets 'seek-fixture.mp4'
& $ffmpegPath -y -hide_banner -loglevel error -f lavfi -i 'testsrc2=s=640x360:r=24:d=45' `
    -c:v libx264 -preset ultrafast -threads 2 -g 24 -keyint_min 24 -sc_threshold 0 -bf 0 `
    -movflags +faststart $seekFixture
if ($LASTEXITCODE -ne 0) { throw 'Could not generate the seekable progressive HTTP fixture.' }

$publisherFixture = Join-Path $assets 'publisher-fixture.mp4'
& $ffmpegPath -y -hide_banner -loglevel error -i $seekFixture `
    -f lavfi -i 'sine=frequency=520:sample_rate=48000:duration=11' -t 11 `
    -map 0:v:0 -map 1:a:0 -c:v copy -c:a aac `
    -movflags +frag_keyframe+empty_moov+default_base_moof+skip_trailer -f mp4 $publisherFixture
if ($LASTEXITCODE -ne 0) { throw 'Could not generate the authored MediaSource checkpoint fixture.' }

$desktop = Join-Path ([Environment]::GetFolderPath('System')) 'WindowsPowerShell/v1.0/powershell.exe'
$benchmarkClip = Join-Path $assets 'тест воспроизведения [24 fps].mp4'
[IO.File]::Copy($seekFixture, $benchmarkClip, $true)
& $desktop -NoProfile -NonInteractive -File (Join-Path $PSScriptRoot 'Invoke-DesktopBenchmark.ps1') `
    -PlayerRoot $players[0].Directory.FullName -VideoPath $benchmarkClip -Evidence (Join-Path $root 'evidence')
$desktopBenchmarkExit = $LASTEXITCODE

$projectFile = Join-Path $PSScriptRoot 'UltimateAiPlayer.Playback.Tests.csproj'
# The WPF acceptance host loads the packaged assembly into the same context
# as its project references. Their assembly versions must match the package.
$testVersion = $env:UAI_CI_VERSION ?? '0.4.1'
# The visible-window test exercises WM_CLOSE and physical monitor selection on a hosted
# runner. Use the Windows software D3D device in the extracted test copy for that window.
$config = Join-Path $players[0].Directory.FullName 'portable_config/mpv.conf'
$original = [IO.File]::ReadAllBytes($config)
try {
    [IO.File]::AppendAllText($config, "`nvo=gpu`ngpu-api=d3d11`ngpu-context=d3d11`nd3d11-warp=yes`nhwdec=no`nao=null`n")
    dotnet run --project $projectFile -c Release "-p:Version=$testVersion" -- $InstalledApp $players[0].Directory.FullName $fixture (Join-Path $root 'evidence')
    if ($LASTEXITCODE -ne 0) { throw 'Windows playback and visual acceptance failed.' }
} finally {
    [IO.File]::WriteAllBytes($config, $original)
}
if ($desktopBenchmarkExit -ne 0) { throw 'Windows PowerShell 5.1 benchmark acceptance failed.' }
