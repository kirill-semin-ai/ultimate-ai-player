Set-StrictMode -Version Latest
$script:Invariant = [Globalization.CultureInfo]::InvariantCulture

function Join-WindowsArguments([string[]] $Values) {
    $quoted = foreach ($value in $Values) {
        # The .NET Framework ProcessStartInfo on Windows PowerShell does not
        # offer ArgumentList. Apply the Microsoft C runtime argv grammar.
        '"' + [regex]::Replace($value, '(\\*)("|$)', {
            param($m)
            $slashes = $m.Groups[1].Value
            if ($m.Groups[2].Value -eq '"') { return $slashes + $slashes + '\"' }
            $slashes + $slashes
        }) + '"'
    }
    $quoted -join ' '
}

function Start-BenchmarkChild([string] $Exe, [string[]] $Arguments, [string] $Directory, [hashtable] $Environment = @{}) {
    $info = New-Object Diagnostics.ProcessStartInfo
    $info.FileName = $Exe
    $info.WorkingDirectory = $Directory
    $info.Arguments = Join-WindowsArguments $Arguments
    $info.UseShellExecute = $false
    $info.CreateNoWindow = $true
    $info.RedirectStandardOutput = $true
    $info.RedirectStandardError = $true
    $info.StandardOutputEncoding = [Text.Encoding]::UTF8
    $info.StandardErrorEncoding = [Text.Encoding]::UTF8
    foreach ($key in $Environment.Keys) { $info.EnvironmentVariables[$key] = $Environment[$key] }
    $process = [Diagnostics.Process]::Start($info)
    [pscustomobject]@{
        Process = $process
        Output = $process.StandardOutput.ReadToEndAsync()
        Errors = $process.StandardError.ReadToEndAsync()
    }
}

function Complete-BenchmarkChild($Child, [double] $TimeoutSeconds, [switch] $Stop) {
    $process = $Child.Process
    $deadline = [Diagnostics.Stopwatch]::StartNew()
    try {
        if ($Stop -and !$process.HasExited) { $process.Kill() }
        while (!$process.WaitForExit(250)) {
            if ($deadline.Elapsed.TotalSeconds -gt $TimeoutSeconds) { throw "Превышен лимит времени процесса ($TimeoutSeconds с)." }
        }
        $code = $process.ExitCode
        # A child process can hold inherited handles open even after mpv exits.
        $output = if ($Child.Output.Wait(2000)) { $Child.Output.Result } else { '' }
        $errors = if ($Child.Errors.Wait(2000)) { $Child.Errors.Result } else { '' }
        [pscustomobject]@{ ExitCode = $code; Output = $output; Errors = $errors }
    } finally {
        if (!$process.HasExited) {
            try {
                if ($PSVersionTable.PSEdition -eq 'Core') { $process.Kill($true) }
                else { $process.Kill() }
            } catch [InvalidOperationException] {}
            [void]$process.WaitForExit(2000)
        }
        $process.Dispose()
    }
}

function Measure-OutputTrace {
    [CmdletBinding()]
    param([string] $Path,[double] $Start,[double] $End)
    $drawStart = $null
    $drawTimes = New-Object 'System.Collections.Generic.List[double]'
    $first = 0L
    $previous = 0L
    $intervals = New-Object 'System.Collections.Generic.List[double]'
    $reader = [IO.File]::OpenText($Path)
    try {
        while ($null -ne ($line = $reader.ReadLine())) {
            # video-draw measures mpv's timed VO draw call. GPU inference is upstream.
            if ($line.EndsWith(' video-draw',[StringComparison]::Ordinal)) {
                if ($line -match '^(?<ns>[0-9]+) (?<edge>start|end) video-draw$') {
                    $t = [long]$Matches.ns
                    if ($Matches.edge -eq 'start') {
                        $drawStart = if ($t / 1e9 -ge $Start) { $t }
                    } else {
                        if ($null -ne $drawStart -and $t -ge $drawStart -and $t / 1e9 -le $End) {
                            $drawTimes.Add(($t - $drawStart) / 1e6)
                        }
                        $drawStart = $null
                    }
                }
                continue
            }
            $suffix = ' end video-flip'
            if (!$line.EndsWith($suffix,[StringComparison]::Ordinal)) { continue }
            $ns = 0L
            if (![long]::TryParse($line.Substring(0,$line.Length - $suffix.Length),
                                  [Globalization.NumberStyles]::Integer,$script:Invariant,[ref]$ns)) { continue }
            $time = $ns / 1e9
            if ($time -lt $Start -or $time -gt $End) { continue }
            if ($previous -eq 0) { $first = $ns }
            else {
                if ($ns -le $previous) { throw 'Немонотонная трасса VO.' }
                $intervals.Add(($ns - $previous) / 1e6)
            }
            $previous = $ns
        }
    } finally { $reader.Dispose() }
    if ($intervals.Count -eq 0) { throw 'В окне измерения меньше двух событий VO.' }
    $seconds = ($previous - $first) / 1e9
    $intervals.Sort()
    $drawTimes.Sort()
    [pscustomobject]@{
        voDrawSamples = $drawTimes.Count
        voDrawP95Ms = $(if ($drawTimes.Count) { $drawTimes[[int][Math]::Ceiling($drawTimes.Count * 0.95) - 1] })
        intervals = $intervals.Count
        seconds = $seconds
        firstSeconds = $first / 1e9
        lastSeconds = $previous / 1e9
        fps = $intervals.Count / $seconds
        p95Ms = $intervals[[int][Math]::Ceiling($intervals.Count * 0.95) - 1]
        maxMs = $intervals[$intervals.Count - 1]
    }
}

function Get-TelemetryValue($Object, [string]$Key) {
    if ($Object -is [Collections.IDictionary]) { return $Object[$Key] }
    if ($null -ne $Object -and $Object.PSObject.Properties[$Key]) { $Object.$Key }
}

function Get-PlaybackWindow {
    [CmdletBinding()]
    param(
        $First,
        $Last,
        [double] $RequestedStart,
        [double] $RequestedSeconds,
        [ValidateSet('clocked','throughput')][string] $Mode,
        [double] $ObservedVoFps = 0
    )
    $result = [ordered]@{
        mediaStartSeconds = Get-TelemetryValue $First 'pos'
        mediaEndSeconds = Get-TelemetryValue $Last 'pos'
        monoStartSeconds = Get-TelemetryValue $First 'mono'
        monoEndSeconds = Get-TelemetryValue $Last 'mono'
        mediaSeconds = $null; wallSeconds = $null; speed = $null; targetWallSeconds = $null
        issue = $null
    }
    foreach ($key in @('mediaStartSeconds','mediaEndSeconds','monoStartSeconds','monoEndSeconds')) {
        $number = $result[$key]
        # Desktop and Core may expose fractional JSON numbers as Decimal or Double.
        # Reject numeric-looking strings and booleans in a controller report.
        if (($number -isnot [decimal] -and $number -isnot [double] -and $number -isnot [single] -and
             $number -isnot [int] -and $number -isnot [long]) -or
            [double]::IsNaN($number) -or [double]::IsInfinity($number) -or $number -lt 0) {
            $result[$key] = $null
            $result.issue = 'Недоступны или некорректны фактические границы замера.'
        } else { $result[$key] = [double]$number }
    }
    if ($result.issue) { return [pscustomobject]$result }
    $result.mediaSeconds = $result.mediaEndSeconds - $result.mediaStartSeconds
    $result.wallSeconds = $result.monoEndSeconds - $result.monoStartSeconds
    if ($result.mediaSeconds -le 0 -or $result.wallSeconds -le 0) {
        $result.issue = 'Фактическая длительность замера должна быть положительной.'
        return [pscustomobject]$result
    }

    $result.speed = $result.mediaSeconds / $result.wallSeconds
    $rate = if ($Mode -eq 'clocked') { 1.0 } else { $result.speed }
    $result.targetWallSeconds = $RequestedSeconds / $rate
    $sourceFps = Get-TelemetryValue $Last 'sourceFps'
    $twoFrames = if ($sourceFps -gt 0) { 2 / $sourceFps } else { 0.1 }
    # A timer poll and frame granularity move boundaries by a small amount.
    # Uncapped playback can advance farther on the timeline during one poll.
    $edgeTolerance = [math]::Min(0.75,[math]::Max($twoFrames,[math]::Max(0.10,0.04 * $rate)))
    if ($Mode -eq 'clocked' -and $ObservedVoFps -gt 0) {
        # The controller polls time-pos; an overloaded renderer can advance by several source frames in one poll.
        $edgeTolerance = [math]::Max($edgeTolerance, [math]::Min(0.25, 1.5 / $ObservedVoFps))
    }
    $requestedEnd = $RequestedStart + $RequestedSeconds
    if ([math]::Abs($result.mediaStartSeconds - $RequestedStart) -gt $edgeTolerance -or
        [math]::Abs($result.mediaEndSeconds - $requestedEnd) -gt $edgeTolerance -or
        [math]::Abs($result.mediaSeconds - $RequestedSeconds) -gt $edgeTolerance) {
        $result.issue = 'Фактический участок видео не покрывает запрошенный интервал.'
    } elseif ($Mode -eq 'clocked' -and
        ($result.wallSeconds -lt $RequestedSeconds - [math]::Max($edgeTolerance,0.05 * $RequestedSeconds) -or
         $result.speed -gt 1.05)) {
        $result.issue = 'Длительность или скорость clocked-воспроизведения не соответствует запросу.'
    }
    [pscustomobject]$result
}

function Get-TraceCoverage {
    [CmdletBinding()]
    param($Trace, $Window, [double]$TargetFps)
    $lead = [math]::Max(0, $Trace.firstSeconds - $Window.monoStartSeconds)
    $tail = [math]::Max(0, $Window.monoEndSeconds - $Trace.lastSeconds)
    $observedCoverage = $Trace.seconds / $Window.wallSeconds
    $requestedCoverage = $Trace.seconds / $Window.targetWallSeconds
    $frameRate = $TargetFps * $Window.speed
    $edgeTolerance = [math]::Max(0.015, [math]::Min(0.25, 3 / $frameRate))
    $actualFps = Get-TelemetryValue $Trace 'fps'
    if ($actualFps -gt 0) {
        $edgeTolerance = [math]::Max($edgeTolerance, [math]::Min(0.25, 1.5 / $actualFps))
    }
    $issue = if ($observedCoverage -lt 0.90 -or $requestedCoverage -lt 0.90 -or
        $lead -gt $edgeTolerance -or $tail -gt $edgeTolerance) {
        'Трасса VO не покрывает запрошенное окно измерения.'
    }
    [pscustomobject]@{
        leadSeconds = $lead; tailSeconds = $tail; observedRatio = $observedCoverage
        requestedRatio = $requestedCoverage; issue = $issue
    }
}

# Use the clocked tolerances applied by Optimize.ps1 (default A/V limit 50 ms).
# Measurement completeness is independent: a valid slow run is useful evidence.
function Get-ClockedPlaybackQuality($Run) {
    $failures = @(if ([math]::Abs($Run.voFps / $Run.targetFps - 1) -gt 0.025) { 'частота вывода' }
        if ([math]::Abs($Run.mediaSpeedRatio - 1) -gt 0.025) { 'скорость воспроизведения' }
        if ($Run.drop -gt 0 -or $Run.decoderDrop -gt 0) { 'пропуски кадров' }
        if ($Run.traceP95Ms * $Run.targetFps -gt 1500 -or $Run.traceMaxMs * $Run.targetFps -gt 3000) { 'интервалы вывода' }
        if ($Run.hasAudio -and $Run.avSyncMaxMs -gt 50) { 'синхронизация звука' })
    [pscustomobject]@{
        status = $(if ($failures.Count) { 'below-target' } else { 'meets-target' })
        reason = $failures -join ', '
    }
}

function Get-SampleGpu($Output, [long]$First, [long]$Last, [int]$Index) {
    $rows = @(foreach ($line in ($Output -split '\r?\n')) {
        $cols = @($line -split ',' | ForEach-Object { $_.Trim() })
        if (($cols.Count -notin @(7,8)) -or $cols[0] -notmatch '^\d+$') { continue }
        if ($Index -ge 0 -and $Index -ne [int]$cols[0]) { continue }
        $localTime = [datetime]::MinValue
        if (![datetime]::TryParseExact($cols[2],[string[]]@('yyyy/MM/dd HH:mm:ss.fff','yyyy/MM/dd HH:mm:ss'),
                $script:Invariant,[Globalization.DateTimeStyles]::AssumeLocal,[ref]$localTime)) { continue }
        $epoch = ([datetimeoffset]$localTime).ToUnixTimeSeconds()
        # os.time() in Lua has one-second resolution.
        if ($epoch -lt $First -or $epoch -gt $Last) { continue }
        $row = [ordered]@{ index = [int]$cols[0]; name = $cols[1]
            driver = $(if ($cols.Count -eq 8 -and $cols[7] -match '^\d+(?:\.\d+)+$') { $cols[7] })
        }
        $i = 3
        foreach ($name in @('utilization','vramMiB','temperatureC','powerW')) {
            $number = 0.0
            $row[$name] = if ([double]::TryParse($cols[$i], [Globalization.NumberStyles]::Float,
                                                $script:Invariant,[ref]$number) -and ![double]::IsNaN($number) -and ![double]::IsInfinity($number) -and $number -ge 0) { $number }
            $i++
        }
        [pscustomobject]$row
    })
    if (@($rows | Select-Object -ExpandProperty index -Unique).Count -ne 1) { return }
    $result = [ordered]@{ index = $rows[0].index; name = $rows[0].name; driver = $rows[0].driver; samples = $rows.Count }
    foreach ($name in @('utilization','vramMiB','temperatureC','powerW')) {
        $values = @($rows | ForEach-Object { $_.$name } | Where-Object { $null -ne $_ })
        $result[$name] = if ($values.Count) {
            $stat = $values | Measure-Object -Average -Maximum
            [ordered]@{ average = [math]::Round($stat.Average,2); max = $stat.Maximum }
        }
    }
    [pscustomobject]$result
}

# Parse the numbered steps emitted by libaji in execution order. The RIFE
# tensor can include alignment padding in addition to its active-video area.
function Get-CinemaRasterEvidence([string]$ModelLog) {
    $sr = $null
    $active = $null
    $rife = $null
    $padded = $null
    $valid = $true
    foreach ($line in ($ModelLog -split '\r?\n')) {
        if ($line -notmatch '^\s*\d+\.\s+(?<step>.+)$') { continue }
        $step = $Matches.step
        if (!$sr -and $step -cmatch '^Applied Model: 2xLiveActionV1_SPAN_490000;\s+New Video Resolution: (?<size>[0-9]+x[0-9]+)\s*$') {
            $sr = $Matches.size
            $active = $sr
        } elseif ($sr -and !$rife -and $active -eq $sr -and $step -cmatch '^Applied Resize Factor Before Upscale: [0-9.]+%;\s+New Video Resolution: (?<size>[0-9]+x[0-9]+)\s*$') {
            $active = $Matches.size
        } elseif ($sr -and !$rife -and $step -match '^(?:Padded to (?<tensor>[0-9]+x[0-9]+), )?applied RIFE v4262 Interpolation 2\.000x(?:, cropped back to (?<crop>[0-9]+x[0-9]+))?;\s+New Video FPS: [0-9.]+\s*$') {
            $padded = $Matches['tensor']
            $crop = $Matches['crop']
            $size = $active.Split('x')
            $aligned = '{0}x{1}' -f (64 * [math]::Ceiling([double]$size[0]/64)), (64 * [math]::Ceiling([double]$size[1]/64))
            if (($active -ne $aligned -and ($padded -ne $aligned -or $crop -ne $active)) -or
                ($active -eq $aligned -and ($padded -or $crop))) { $valid = $false; break }
            $rife = $active
        } else {
            $valid = $false
            break
        }
    }
    if (!$valid) { $sr = $null; $rife = $null; $padded = $null }
    [pscustomobject]@{ srOutputRaster=$sr; rifeInputRaster=$rife; rifePaddedRaster=$padded }
}

# Operate on the private, already-generated benchmark slot only.
function New-SpanControlText([string]$Text, [ValidateRange(1,9)][int]$Slot) {
    $section = [regex]::Matches($Text, "(?ms)^\[slot_${Slot}\]\r?\n.*?(?=^\[|\z)")
    if ($section.Count -ne 1) { throw 'Не найден единственный слот изолированного бенчмарка.' }
    $original = $section[0].Value
    $enabled = [regex]'(?m)^chain_1_rife=yes(?=\r?$)'
    if ($enabled.Matches($original).Count -ne 1 -or $original -notmatch '(?m)^# ULTIMATE-AI CINEMA SLOT ') {
        throw 'Эксперимент требует созданный для этого прогона кино-слот с RIFE.'
    }
    $replacement = $enabled.Replace($original,'chain_1_rife=no')
    $replacement = [regex]::Replace($replacement, '(?m)^# ULTIMATE-AI CINEMA SLOT [^\r\n]+',
        '# Benchmark-only SPAN control (RIFE disabled)')
    return $Text.Remove($section[0].Index, $original.Length).Insert($section[0].Index, $replacement)
}

function Measure-FilterCadence([string]$Path, [double]$MediaStart, [double]$MediaEnd, [double]$SourceFps) {
    if ($SourceFps -le 0 -or $MediaEnd -le $MediaStart -or ![IO.File]::Exists($Path)) { return }
    $sourceCount = 0
    $midCount = 0
    $first = $null
    $last = $null
    $firstPts = $null
    $lastPts = $null
    $midpoint = $null
    # Match the numeric PTS interval. mpv log and dump-stats can have different clock origins.
    $reader = [IO.File]::OpenText($Path)
    try {
        while ($null -ne ($line = $reader.ReadLine())) {
            if ($line -notmatch '^\[\s*(?<time>[0-9]+(?:\.[0-9]+)?)\]\[d\]\[animejanai\] rife: (?<kind>source frame|interp t=0\.50*) pts=(?<pts>[0-9]+(?:\.[0-9]+)?)\s*$') { continue }
            $pts = [double]::Parse($Matches.pts, $script:Invariant)
            if ($pts -lt $MediaStart -or $pts -gt $MediaEnd) { continue }
            if ($Matches.kind -ne 'source frame') {
                if ($null -ne $midpoint -or ($null -ne $lastPts -and $pts -le $lastPts)) { return }
                $midpoint = $pts
                $midCount++
                continue
            }
            $now = [double]::Parse($Matches.time, $script:Invariant)
            if ($null -eq $first) {
                if ($null -ne $midpoint -and $midpoint -ge $pts) { return }
                $first = $now
                $firstPts = $pts
            } else {
                if ($now -lt $last -or $pts -le $lastPts -or $null -eq $midpoint -or
                    [math]::Abs($midpoint - ($lastPts + $pts) / 2) -gt 0.00001) { return }
            }
            $midpoint = $null
            $last = $now
            $lastPts = $pts
            $sourceCount++
        }
    } finally { $reader.Dispose() }
    $expected = ($MediaEnd - $MediaStart) * $SourceFps
    if ($sourceCount -lt 2 -or $last -le $first -or [math]::Abs($sourceCount - $expected) -gt 2 -or
        $firstPts - $MediaStart -gt 1.1/$SourceFps -or $MediaEnd - $lastPts -gt 1.1/$SourceFps) { return }
    [pscustomobject]@{
        sourceMarkers = $sourceCount; intermediateMarkers = $midCount
        pairsPerSecond = ($sourceCount - 1) / ($last - $first)
    }
}

# Normalize elapsed time only when all expected output frames are accounted for.
function Get-ThroughputInputFrameMs($Run) {
    if ($Run.mode -ne 'throughput' -or !$Run.windowComplete -or $Run.drop -ne 0 -or $Run.decoderDrop -ne 0 -or
        $Run.observedMediaSeconds -le 0 -or $Run.observedWallSeconds -le 0 -or $Run.sourceFps -le 0 -or $Run.targetFps -le 0) { return }
    $expected = $Run.targetFps * $Run.observedMediaSeconds
    # Position is quantized to source frames and the first flip lacks an in-window predecessor.
    $edgeTolerance = [math]::Ceiling($Run.targetFps / $Run.sourceFps) + 1
    if ($null -eq $Run.voIntervals -or [math]::Abs($Run.voIntervals - $expected) -gt $edgeTolerance) { return }
    1000 * $Run.observedWallSeconds / ($Run.observedMediaSeconds * $Run.sourceFps)
}

# Compare adjacent controls only when both completed on the same display and decoder.
function Get-PairedStageDifference($Before, $After) {
    if (!$Before -or !$After -or $null -eq $Before.inputFrameWallMs -or $null -eq $After.inputFrameWallMs) { return }
    foreach ($key in @('sourceWidth','sourceHeight','renderWidth','renderHeight','hardwareDecode')) {
        if (!$Before.$key -or $Before.$key -cne $After.$key) { return }
    }
    foreach ($key in @('displayHz','sourceFps')) {
        if ($Before.$key -le 0 -or $After.$key -le 0 -or [math]::Abs($Before.$key - $After.$key) -gt 0.02) { return }
    }
    foreach ($key in @('observedMediaStartSeconds','observedMediaEndSeconds')) {
        if ($null -eq $Before.$key -or $null -eq $After.$key -or [math]::Abs($Before.$key - $After.$key) -gt 0.25) { return }
    }
    foreach ($key in @('index','name','driver')) {
        if ((Get-TelemetryValue $Before.gpu $key) -cne (Get-TelemetryValue $After.gpu $key)) { return }
    }
    foreach ($key in @('sourceTransfer','reportedTargetTransfer','targetPeakOption','debandOption','targetTrcOption')) {
        if ($Before.$key -cne $After.$key) { return }
    }
    $After.inputFrameWallMs - $Before.inputFrameWallMs
}

Export-ModuleMember -Function Start-BenchmarkChild, Complete-BenchmarkChild, Measure-OutputTrace, Get-TelemetryValue, Get-SampleGpu, Get-PlaybackWindow, Get-TraceCoverage, Get-ClockedPlaybackQuality, Get-CinemaRasterEvidence, New-SpanControlText, Measure-FilterCadence, Get-PairedStageDifference, Get-ThroughputInputFrameMs
