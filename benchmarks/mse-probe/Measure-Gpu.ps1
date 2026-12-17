#requires -Version 7.4
[CmdletBinding()]
param(
    [Parameter(Mandatory)][string]$OutFile,
    [ValidateRange(1,600)][int]$Seconds = 25,
    [ValidateRange(0,15)][int]$DeviceIndex = 0
)

$ErrorActionPreference = 'Stop'
if (Test-Path -LiteralPath $OutFile) { throw 'Укажите новый файл результатов.' }
$nvidia = (Get-Command nvidia-smi.exe -CommandType Application).Source
$query = '--query-gpu=name,driver_version,utilization.gpu,memory.used,memory.total,power.draw'
$format = [Globalization.CultureInfo]::InvariantCulture
$timer = [Diagnostics.Stopwatch]::StartNew()
$samples = while ($timer.Elapsed.TotalSeconds -lt $Seconds) {
    $start = [DateTimeOffset]::UtcNow
    $line = & $nvidia --id=$DeviceIndex $query '--format=csv,noheader,nounits'
    if ($LASTEXITCODE -ne 0) { throw 'nvidia-smi не предоставил данные выбранного устройства.' }
    $finish = [DateTimeOffset]::UtcNow
    $values = $line -split ',\s*'
    if ($values.Count -ne 6) { throw 'Непредвиденный ответ nvidia-smi.' }
    $read = {
        param($Text)
        $number = 0.0
        if ([double]::TryParse($Text, [Globalization.NumberStyles]::Float, $format, [ref]$number)) { $number }
    }
    [ordered]@{
        utc = $start.AddTicks(($finish - $start).Ticks / 2).ToString('o')
        name = $values[0]; driver = $values[1]
        utilization = & $read $values[2]; usedMiB = & $read $values[3]; totalMiB = & $read $values[4]
        watts = & $read $values[5]
    }
    if ($timer.Elapsed.TotalSeconds -lt $Seconds) { Start-Sleep -Milliseconds 500 }
}
$json = ConvertTo-Json -InputObject @($samples) -Depth 3
$stream = [IO.File]::Open($OutFile, 'CreateNew', 'Write')
try {
    $bytes = [Text.Encoding]::UTF8.GetBytes($json)
    $stream.Write($bytes, 0, $bytes.Length)
} finally { $stream.Dispose() }
