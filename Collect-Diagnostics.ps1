#requires -version 7.4
[CmdletBinding()]
param([string]$PlayerRoot = 'F:\mpv-AnimeJaNai')

$ErrorActionPreference = 'Stop'
Set-StrictMode -Version Latest
if ($PlayerRoot -match '^(?:[\\/]{2}|[a-z][a-z0-9+.-]*://)' -or
    ($IsWindows -and $PlayerRoot -match '^[a-z]:(?:[^\\/]|$)')) {
    throw 'Укажите локальную папку плеера.'
}
$rootPath = [IO.Path]::GetFullPath($PlayerRoot,(Get-Location).ProviderPath)
if ($rootPath.StartsWith('\\') -or ($IsWindows -and
    [IO.DriveInfo]::new([IO.Path]::GetPathRoot($rootPath)).DriveType -eq [IO.DriveType]::Network)) {
    throw 'Укажите локальную папку плеера.'
}
$ancestors = [Collections.Generic.Stack[string]]::new()
for ($path = $rootPath; $path; $path = [IO.Path]::GetDirectoryName($path)) { $ancestors.Push($path) }
foreach ($path in $ancestors) {
    $partInfo = Get-Item -LiteralPath $path -Force -ErrorAction SilentlyContinue
    if ($partInfo -and ($partInfo.Attributes -band [IO.FileAttributes]::ReparsePoint)) {
        throw 'В пути установки обнаружена ссылка или точка повторного анализа.'
    }
}
$catalog = Get-Content -LiteralPath (Join-Path $PSScriptRoot 'models/catalog.json') -Raw | ConvertFrom-Json
$rootItem = Get-Item -LiteralPath $rootPath -Force
if (!$rootItem.PSIsContainer -or $rootItem.PSProvider.Name -ne 'FileSystem' -or $rootItem.FullName.StartsWith('\\')) {
    throw 'Укажите локальную папку плеера.'
}

function Get-SafeFile([string]$Relative) {
    $item = $rootItem
    if ($item.Attributes -band [IO.FileAttributes]::ReparsePoint) { return }
    foreach ($part in $Relative.Split('/')) {
        $item = Get-Item -LiteralPath (Join-Path $item.FullName $part) -Force -ErrorAction SilentlyContinue
        if (!$item -or ($item.Attributes -band [IO.FileAttributes]::ReparsePoint)) { return }
    }
    if (!$item.PSIsContainer) { $item }
}

$versionFile = Get-SafeFile 'version.txt'
$version = $null
if ($versionFile -and $versionFile.Length -le 64) {
    $rawVersion = ([IO.File]::ReadAllText($versionFile.FullName)).Trim()
    if ($rawVersion -match '^\d{1,4}\.\d{1,4}\.\d{1,4}$') { $version = $rawVersion }
}
$components = [ordered]@{}
foreach ($part in @('mpv.exe','mpvnet.exe','animejanai/inference/aji.dll','animejanai/inference/aji-runtime.json',
                    'animejanai/inference/trtexec.exe','animejanai/inference/nvinfer_11.dll',
                    'animejanai/benchmarks/AnimeJaNaiBenchmark.exe','animejanai/animejanai.conf','portable_config/mpv.conf')) {
    $components[$part] = $null -ne (Get-SafeFile $part)
}
$models = @(foreach ($row in $catalog.models) {
    $file = Get-SafeFile ("animejanai/{0}/{1}" -f $row.directory,$row.file)
    $digest = if ($file -and $file.Length -le 256MB) {
        (Get-FileHash -LiteralPath $file.FullName -Algorithm SHA256).Hash.ToLowerInvariant()
    }
    [ordered]@{file=$row.file; present=[bool]$file; bytes=if($file){$file.Length}; sha256=$digest
        matchesCatalog=if($digest){$digest -ceq $row.sha256}}
})
$gpus = @()
if ($IsWindows) {
    $smi = @(
        (Join-Path ([Environment]::GetFolderPath('System')) 'nvidia-smi.exe')
        (Join-Path ([Environment]::GetFolderPath('ProgramFiles')) 'NVIDIA Corporation/NVSMI/nvidia-smi.exe')
    ) | Where-Object { [IO.File]::Exists($_) } | Select-Object -First 1
} else { $smi = $null }
if ($smi) {
    $proc = [Diagnostics.Process]::new()
    try {
        $proc.StartInfo.FileName = $smi
        $proc.StartInfo.UseShellExecute = $false
        $proc.StartInfo.CreateNoWindow = $true
        $proc.StartInfo.RedirectStandardOutput = $true
        $proc.StartInfo.RedirectStandardError = $true
        foreach ($arg in @('--query-gpu=name,driver_version,memory.total','--format=csv,noheader,nounits')) {
            $proc.StartInfo.ArgumentList.Add($arg)
        }
        [void]$proc.Start()
        $outTask = $proc.StandardOutput.ReadToEndAsync()
        $errTask = $proc.StandardError.ReadToEndAsync()
        if ($proc.WaitForExit(5000) -and $proc.ExitCode -eq 0) {
            $gpus = @(foreach ($line in ($outTask.GetAwaiter().GetResult() -split '\r?\n')) {
                if ($line -match '^(NVIDIA (?:GeForce|RTX) [A-Za-z0-9 .-]{1,40}),\s*(\d+(?:\.\d+){1,4}),\s*(\d{1,8})$') {
                    [ordered]@{name=$Matches[1];driver=$Matches[2];vramMiB=[int]$Matches[3]}
                }
            })
        } elseif (!$proc.HasExited) {
            $proc.Kill()
            [void]$proc.WaitForExit(1000)
        }
    } catch {
        Write-Warning 'Показатели NVIDIA недоступны.'
    } finally { $proc.Dispose() }
}
$report = [ordered]@{
    schemaVersion=1; playerVersion=$version; supportedVersion=($version -eq '3.13.0')
    windows=$IsWindows; osVersion=[Environment]::OSVersion.Version.ToString()
    powerShell=$PSVersionTable.PSVersion.ToString()
    components=$components; models=$models; gpu=$gpus
}
$folder = Join-Path $PSScriptRoot 'reports'
$reportFolder = Get-Item -LiteralPath $folder -Force -ErrorAction SilentlyContinue
if ($reportFolder -and ($reportFolder.Attributes -band [IO.FileAttributes]::ReparsePoint)) {
    throw 'Каталог отчётов не может быть ссылкой.'
}
[void][IO.Directory]::CreateDirectory($folder)
$zip = Join-Path $folder ('diagnostics-' + [Guid]::NewGuid().ToString('N') + '.zip')
$stream = [IO.File]::Open($zip,[IO.FileMode]::CreateNew)
try {
    $archive = [IO.Compression.ZipArchive]::new($stream,[IO.Compression.ZipArchiveMode]::Create,$true)
    try {
        $writer = [IO.StreamWriter]::new($archive.CreateEntry('diagnostics.json').Open())
        try { $writer.WriteLine(($report | ConvertTo-Json -Depth 8)) }
        finally { $writer.Dispose() }
    } finally { $archive.Dispose() }
} finally { $stream.Dispose() }
Write-Output $zip
