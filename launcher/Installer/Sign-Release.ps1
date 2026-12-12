#requires -Version 7.4
[CmdletBinding()]
param(
    [Parameter(Mandatory)][string]$Archive,
    [Parameter(Mandatory)]
    [ValidatePattern('^(?:0|[1-9][0-9]{0,3})\.(?:0|[1-9][0-9]{0,3})\.(?:0|[1-9][0-9]{0,3})(?:-test\.[1-9][0-9]{0,5})?$')]
    [string]$Version,
    [Parameter(Mandatory)][ValidatePattern('^[0-9a-f]{40}$')][string]$Revision
)
$ErrorActionPreference = 'Stop'
$archiveName = "Ultimate-AI-Player-$Version-win-x64.zip"
if ([IO.Path]::GetFileName($Archive) -cne $archiveName) { throw 'Неверное имя файла релиза.' }
if (!$env:UAI_RELEASE_SIGNING_KEY -or !$env:UAI_RELEASE_PUBLIC_KEY) { throw 'Настройте оба ключа подписи релиза.' }
$key = [Security.Cryptography.ECDsa]::Create()
try {
    try { $key.ImportFromPem($env:UAI_RELEASE_SIGNING_KEY) }
    catch { throw 'Секрет подписи должен содержать закрытый ключ в формате PEM.' }
    if ($key.ExportParameters($false).Curve.Oid.Value -cne '1.2.840.10045.3.1.7' -or
        [Convert]::ToBase64String($key.ExportSubjectPublicKeyInfo()) -cne $env:UAI_RELEASE_PUBLIC_KEY) {
        throw 'Ключ подписи должен соответствовать закреплённому открытому ключу P-256.'
    }
    $proof = [ordered]@{
        schema = 'ultimate-ai-player-release-v1'
        repository = 'kirill-semin-ai/ultimate-ai-player'
        version = $Version
        architecture = 'win-x64'
        archive = $archiveName
        sha256 = (Get-FileHash -LiteralPath $Archive -Algorithm SHA256).Hash.ToLowerInvariant()
        revision = $Revision.ToLowerInvariant()
    }
    $lf = [string][char]10
    $payload = [Text.Encoding]::UTF8.GetBytes((($proof.Values | ForEach-Object { [string]$_ }) -join $lf) + $lf)
    $proof.signature = [Convert]::ToBase64String($key.SignData($payload,
        [Security.Cryptography.HashAlgorithmName]::SHA256, [Security.Cryptography.DSASignatureFormat]::Rfc3279DerSequence))
    [IO.File]::WriteAllText($Archive + '.release.json', (ConvertTo-Json -InputObject $proof -Compress))
    "Подписано описание ${archiveName}."
} finally {
    $key.Dispose()
}
