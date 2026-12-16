#requires -Version 7.4
[CmdletBinding()]
param(
    [Parameter(Mandatory)][string]$Installer,
    [Parameter(Mandatory)][string]$UpdateArchive,
    [Parameter(Mandatory)][string]$Evidence
)
$ErrorActionPreference = 'Stop'
$fixture = [Guid]::NewGuid().ToString('N').Substring(0, 10)
$work = Join-Path $env:PUBLIC "Documents/UAI-Setup-$fixture"
$user = "UaiTest$fixture"
$password = ConvertTo-SecureString ('Uai!' + [Guid]::NewGuid().ToString('N') + 'X7@') -AsPlainText -Force
$identity = "$env:COMPUTERNAME\$user"
$null = New-LocalUser -Name $user -Password $password -AccountNeverExpires -Description 'Disposable Setup acceptance user'
try {
    $null = [IO.Directory]::CreateDirectory($work)
    & icacls.exe $work /grant "${identity}:(OI)(CI)M"
    if ($LASTEXITCODE -ne 0) { throw 'Could not share the test directory with the standard user.' }
    $build = Join-Path $work 'driver'
    dotnet build (Join-Path $PSScriptRoot 'SetupAcceptance/SetupAcceptance.csproj') -c Release -o $build
    if ($LASTEXITCODE -ne 0) { exit $LASTEXITCODE }
    $installer = (Resolve-Path -LiteralPath $Installer).Path
    $updateArchive = (Resolve-Path -LiteralPath $UpdateArchive).Path
    $copy = Join-Path $work ([IO.Path]::GetFileName($installer))
    $tampered = Join-Path $work 'setup-damaged.exe'
    Copy-Item -LiteralPath $installer -Destination $copy
    python (Join-Path $PSScriptRoot 'setup_payload.py') $installer $updateArchive $tampered
    if ($LASTEXITCODE -ne 0) { throw 'Could not prepare a corrupt copy of the embedded payload.' }
    $result = Join-Path $work 'evidence'
    $stdout = Join-Path $work 'stdout.txt'
    $stderr = Join-Path $work 'stderr.txt'
    # Start-Process can inherit the runner's profile variables even with different credentials.
    $profileRoot = Join-Path "$env:SystemDrive/Users" $user
    $localData = Join-Path $profileRoot 'AppData/Local'
    $environment = @{
        USERNAME = $user
        USERPROFILE = $profileRoot
        HOMEDRIVE = $env:SystemDrive
        HOMEPATH = "\Users\$user"
        LOCALAPPDATA = $localData
        APPDATA = (Join-Path $profileRoot 'AppData/Roaming')
        TEMP = (Join-Path $localData 'Temp')
        TMP = (Join-Path $localData 'Temp')
    }
    $process = Start-Process -FilePath (Join-Path $build 'SetupAcceptance.exe') -Credential ([pscredential]::new($identity, $password)) `
        -LoadUserProfile -Environment $environment -WorkingDirectory $work -ArgumentList ('"{0}" "{1}" "{2}"' -f $copy, $tampered, $result) `
        -RedirectStandardOutput $stdout -RedirectStandardError $stderr -PassThru
    if (!$process.WaitForExit(720000)) {
        $process.Kill($true)
        throw 'Graphical setup acceptance timed out.'
    }
    if (Test-Path -LiteralPath $stdout) { Get-Content -LiteralPath $stdout }
    if (Test-Path -LiteralPath $stderr) { Get-Content -LiteralPath $stderr }
    if ($process.ExitCode -ne 0) { throw "Graphical setup acceptance failed with exit code $($process.ExitCode)." }
}
finally {
    if ($result -and (Test-Path -LiteralPath $result)) {
        $null = [IO.Directory]::CreateDirectory($Evidence)
        Get-ChildItem -LiteralPath $result -File | Copy-Item -Destination $Evidence
    }
    Remove-LocalUser -Name $user
    Remove-Item -LiteralPath $work -Recurse -Force -ErrorAction SilentlyContinue
}
