function New-UpdateUserStateFixture {
    $directory = Join-Path ([Environment]::GetFolderPath('LocalApplicationData')) 'UltimateAIPlayer'
    $stateFile = Join-Path $directory 'state.json'
    $convenienceFile = Join-Path $directory 'convenience.json'
    if ((Test-Path -LiteralPath $stateFile) -or (Test-Path -LiteralPath $convenienceFile) -or
        (Get-Process -Name UltimateAIPlayer -ErrorAction SilentlyContinue)) {
        throw 'Run update acceptance under a disposable Windows account with no existing launcher data.'
    }
    $first = 'e6b24ede-d6b3-4f21-8a16-d3e3ee4030c8'
    $second = '6d03b8e2-2891-4c37-8f59-4455d6fb871a'
    $state = @{
        Settings = @{ PlayerRoot = 'C:\Synthetic Player'; Mode = 3; Quality = 1080; HistoryEnabled = $true }
        RememberModes = $true
        SiteModes = @{ 'youtube.com' = 3 }
        History = @(@{
            Source = 'https://www.youtube.com/watch?v=abcdefghijk'; Title = 'Synthetic episode 2'
            PositionSeconds = 56.25; DurationSeconds = 120; PlayedAt = '2020-01-01T00:00:00+00:00'
            Episode = 'Season 1, episode 2'
        })
    }
    $convenience = @{
        AudioLanguage = 'ja'; SubtitleLanguage = 'en'; SubtitlesEnabled = $true
        Queue = @{
            Title = 'Migration fixture'; ActiveId = $second; Mode = 3; Quality = 1080
            AutoAdvance = $true; SkipWatched = $true
            Episodes = @(
                @{ Id = $first; Source = 'https://www.youtube.com/watch?v=12345678901'; Title = 'Synthetic episode 1';
                   SeasonNumber = 1; EpisodeNumber = 1; DurationSeconds = 120; PositionSeconds = 0; Watched = $true },
                @{ Id = $second; Source = 'https://www.youtube.com/watch?v=abcdefghijk'; Title = 'Synthetic episode 2';
                   SeasonNumber = 1; EpisodeNumber = 2; DurationSeconds = 120; PositionSeconds = 56.25; Watched = $false }
            )
        }
    }

    $null = [IO.Directory]::CreateDirectory($directory)
    [IO.File]::WriteAllText($stateFile, ($state | ConvertTo-Json -Depth 8))
    try { [IO.File]::WriteAllText($convenienceFile, ($convenience | ConvertTo-Json -Depth 8)) }
    catch {
        Remove-Item -LiteralPath $stateFile -Force
        throw
    }
    @{
        StateFile = $stateFile; StateHash = (Get-FileHash -LiteralPath $stateFile).Hash
        ConvenienceFile = $convenienceFile; ConvenienceHash = (Get-FileHash -LiteralPath $convenienceFile).Hash
    }
}

function Test-UpdateUserStateFixture([hashtable]$Fixture) {
    ((Get-FileHash -LiteralPath $Fixture.StateFile).Hash -ceq $Fixture.StateHash) -and
        ((Get-FileHash -LiteralPath $Fixture.ConvenienceFile).Hash -ceq $Fixture.ConvenienceHash)
}

function Remove-UpdateUserStateFixture([hashtable]$Fixture) {
    if ($Fixture) {
        Remove-Item -LiteralPath $Fixture.StateFile, $Fixture.ConvenienceFile -Force -ErrorAction SilentlyContinue
    }
}

function Get-BrowserHostRegistryPaths {
    $name = 'org.kirill_semin_ai.ultimate_ai_player'
    @(
        "HKCU:\Software\Google\Chrome\NativeMessagingHosts\$name",
        "HKCU:\Software\BraveSoftware\Brave-Browser\NativeMessagingHosts\$name",
        "HKCU:\Software\Microsoft\Edge\NativeMessagingHosts\$name",
        "HKCU:\Software\Mozilla\NativeMessagingHosts\$name"
    )
}
