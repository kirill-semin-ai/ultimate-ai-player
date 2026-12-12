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
    $first = 0L
    $previous = 0L
    $intervals = New-Object 'System.Collections.Generic.List[double]'
    $reader = [IO.File]::OpenText($Path)
    try {
        while ($null -ne ($line = $reader.ReadLine())) {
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
    [pscustomobject]@{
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
        [ValidateSet('clocked','throughput')][string] $Mode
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
        if (($number -isnot [double] -and $number -isnot [int] -and $number -isnot [long]) -or
            [double]::IsNaN($number) -or [double]::IsInfinity($number) -or $number -lt 0) {
            $result[$key] = $null
            $result.issue = 'Недоступны или некорректны фактические границы замера.'
        }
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
    $requestedEnd = $RequestedStart + $RequestedSeconds
    if ([math]::Abs($result.mediaStartSeconds - $RequestedStart) -gt $edgeTolerance -or
        [math]::Abs($result.mediaEndSeconds - $requestedEnd) -gt $edgeTolerance -or
        [math]::Abs($result.mediaSeconds - $RequestedSeconds) -gt $edgeTolerance) {
        $result.issue = 'Фактический участок видео не покрывает запрошенный интервал.'
    } elseif ($Mode -eq 'clocked' -and
        ([math]::Abs($result.wallSeconds - $RequestedSeconds) -gt [math]::Max($edgeTolerance,0.05 * $RequestedSeconds) -or
         [math]::Abs($result.speed - 1) -gt 0.05)) {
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
    $issue = if ($observedCoverage -lt 0.90 -or $requestedCoverage -lt 0.90 -or
        $lead -gt $edgeTolerance -or $tail -gt $edgeTolerance) {
        'Трасса VO не покрывает запрошенное окно измерения.'
    }
    [pscustomobject]@{
        leadSeconds = $lead; tailSeconds = $tail; observedRatio = $observedCoverage
        requestedRatio = $requestedCoverage; issue = $issue
    }
}

function Get-SampleGpu($Output, [long]$First, [long]$Last, [int]$Index) {
    $rows = @(foreach ($line in ($Output -split '\r?\n')) {
        $cols = @($line -split ',' | ForEach-Object { $_.Trim() })
        if ($cols.Count -ne 7 -or $cols[0] -notmatch '^\d+$') { continue }
        if ($Index -ge 0 -and $Index -ne [int]$cols[0]) { continue }
        if ($Index -lt 0 -and $cols[1] -notmatch '(?i)\bRTX 5090\b') { continue }
        $localTime = [datetime]::MinValue
        if (![datetime]::TryParseExact($cols[2],[string[]]@('yyyy/MM/dd HH:mm:ss.fff','yyyy/MM/dd HH:mm:ss'),
                $script:Invariant,[Globalization.DateTimeStyles]::AssumeLocal,[ref]$localTime)) { continue }
        $epoch = ([datetimeoffset]$localTime).ToUnixTimeSeconds()
        # os.time() in Lua has one-second resolution.
        if ($epoch -lt $First -or $epoch -gt $Last) { continue }
        $row = [ordered]@{ index = [int]$cols[0] }
        $i = 3
        foreach ($name in @('utilization','vramMiB','temperatureC','powerW')) {
            $number = 0.0
            $row[$name] = if ([double]::TryParse($cols[$i], [Globalization.NumberStyles]::Float,
                                                $script:Invariant,[ref]$number)) { $number }
            $i++
        }
        [pscustomobject]$row
    })
    if (@($rows | Select-Object -ExpandProperty index -Unique).Count -ne 1) { return }
    $result = [ordered]@{ index = $rows[0].index; samples = $rows.Count }
    foreach ($name in @('utilization','vramMiB','temperatureC','powerW')) {
        $values = @($rows | ForEach-Object { $_.$name } | Where-Object { $null -ne $_ })
        $result[$name] = if ($values.Count) {
            $stat = $values | Measure-Object -Average -Maximum
            [ordered]@{ average = [math]::Round($stat.Average,2); max = $stat.Maximum }
        }
    }
    [pscustomobject]$result
}

Export-ModuleMember -Function Start-BenchmarkChild, Complete-BenchmarkChild, Measure-OutputTrace, Get-TelemetryValue, Get-SampleGpu, Get-PlaybackWindow, Get-TraceCoverage
