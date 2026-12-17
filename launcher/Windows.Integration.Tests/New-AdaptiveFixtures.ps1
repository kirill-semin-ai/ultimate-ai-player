#requires -Version 7.4
[CmdletBinding()]
param(
    [Parameter(Mandatory)] [string]$Ffmpeg,
    [Parameter(Mandatory)] [string]$Assets
)

$ErrorActionPreference = 'Stop'
$hls = [IO.Directory]::CreateDirectory((Join-Path $Assets 'hls-adaptive')).FullName
$dash = [IO.Directory]::CreateDirectory((Join-Path $Assets 'dash-adaptive')).FullName
$source = Join-Path $Assets 'adaptive-tracks.mkv'

function Encode([string[]]$Arguments) {
    & $Ffmpeg -y -hide_banner -loglevel error @Arguments
    if ($LASTEXITCODE -ne 0) { throw 'Could not generate the local adaptive playback fixtures.' }
}

Encode @('-f','lavfi','-i','color=c=steelblue:s=1280x720:r=24:d=8',
    '-f','lavfi','-i','color=c=orange:s=640x360:r=24:d=8',
    '-f','lavfi','-i','sine=frequency=440:sample_rate=48000:duration=8',
    '-f','lavfi','-i','sine=frequency=880:sample_rate=44100:duration=8',
    '-map','0:v','-map','1:v','-map','2:a','-map','3:a',
    '-c:v','libx264','-threads','2','-preset','veryfast','-g','24','-sc_threshold','0','-bf','0',
    '-c:a','aac','-metadata:s:a:0','language=eng','-metadata:s:a:1','language=rus',$source)

Push-Location -LiteralPath $hls
try {
    $streams = [ordered]@{ 'video-720' = '0:v:0'; 'video-360' = '0:v:1'; 'audio-en' = '0:a:0'; 'audio-ru' = '0:a:1' }
    foreach ($stream in $streams.GetEnumerator()) {
        Encode @('-i',$source,'-map',$stream.Value,'-c','copy','-hls_time','1',
            '-hls_playlist_type','vod','-hls_segment_filename',($stream.Key + '-%04d.ts'),($stream.Key + '.m3u8'))
    }
    $master = @'
#EXTM3U
#EXT-X-VERSION:3
#EXT-X-MEDIA:TYPE=AUDIO,GROUP-ID="audio",NAME="English",LANGUAGE="en",AUTOSELECT=YES,DEFAULT=YES,URI="audio-en.m3u8"
#EXT-X-MEDIA:TYPE=AUDIO,GROUP-ID="audio",NAME="Russian",LANGUAGE="ru",AUTOSELECT=YES,DEFAULT=NO,URI="audio-ru.m3u8"
#EXT-X-STREAM-INF:BANDWIDTH=900000,RESOLUTION=1280x720,AUDIO="audio"
video-720.m3u8
#EXT-X-STREAM-INF:BANDWIDTH=450000,RESOLUTION=640x360,AUDIO="audio"
video-360.m3u8
'@ + "`n"
    [IO.File]::WriteAllText((Join-Path $hls 'master.m3u8'), $master)
    $singleAudio = ($master -split '\r?\n' | Where-Object { $_ -notlike '*URI="audio-ru.m3u8"' }) -join "`n"
    [IO.File]::WriteAllText((Join-Path $hls 'master-single-audio.m3u8'), $singleAudio)
} finally {
    Pop-Location
}

Push-Location -LiteralPath $dash
try {
    Encode @('-i',$source,'-map','0:v','-map','0:a','-c','copy','-seg_duration','1',
        '-adaptation_sets','id=0,streams=v id=1,streams=2 id=2,streams=3','-f','dash','stream.mpd')
    $withSubtitles = (Get-Content -LiteralPath 'stream.mpd' -Raw).Replace('</Period>', @'
    <AdaptationSet id="9" lang="fr" contentType="text" mimeType="text/vtt">
      <Representation id="lazy-fr" bandwidth="256"><BaseURL>lazy-fr.vtt</BaseURL></Representation>
    </AdaptationSet>
  </Period>
'@)
    [IO.File]::WriteAllText((Join-Path $dash 'stream-with-subtitles.mpd'), $withSubtitles)
    [IO.File]::WriteAllText((Join-Path $dash 'lazy-fr.vtt'), "WEBVTT$([Environment]::NewLine)$([Environment]::NewLine)00:00:00.000 --> 00:00:07.500$([Environment]::NewLine)Bonjour$([Environment]::NewLine)")
} finally {
    Pop-Location
}
