# Ultimate AI Player 0.4.0

**[Download the latest Windows release](https://github.com/kirill-semin-ai/ultimate-ai-player/releases/latest)** · [Русский](README.md)

## Install in three steps

1. Download the `-setup-win-x64.zip` asset from the release page and extract the entire archive.
2. Open **UltimateAIPlayer.Setup.exe**, choose your language and folder, then select **Install**. Keep the enclosed ZIP alongside the EXE.
3. Select **Open player** and choose a video file or paste a supported link.

Setup requires Windows 11 x64 and internet access for missing components. A clean installation downloads about 464 MiB for standard tools plus up to 443 MiB for the optional AI models. Allow up to 5 GiB free. Standard setup needs no administrator, terminal, account or browser extension. Site availability varies and DRM video is unsupported. [Full instructions](docs/SETUP.md)

A Windows 11 x64 launcher for an existing mpv-AnimeJaNai 3.13.0 installation. Open a file or paste a URL, choose Automatic, Cinema AI, Anime AI or Original, and select **Смотреть** (Watch). Automatic analyzes the decoded video and enables CinemaBalanced for eligible SDR sources. Choose Anime AI yourself when you want the configured anime profile. Original preserves the established playback path for native 4K and HDR.

## Install or upgrade manually from 0.3.0

For testing, use the ZIP from a successful [Windows CI run](https://github.com/kirill-semin-ai/ultimate-ai-player/actions/workflows/launcher-windows.yml). Extract the GitHub Actions archive to get the installer ZIP and `SHA256SUMS.txt`. The [Releases page](https://github.com/kirill-semin-ai/ultimate-ai-player/releases) will carry the official signed package once published. The application and installer run as the current user. PowerShell 7.4+ is required for setup, updates and rollback, and the ZIP includes the .NET runtime.

Version 0.3.0 points to the previous update repository, so this migration uses the installer once. Close the application. Compare the ZIP’s SHA-256 with the entry for its filename in `SHA256SUMS.txt`. Extract it and run `Install-Launcher.ps1` in PowerShell 7.4+ to preview the operation, then `Install-Launcher.ps1 -Apply` to install. Use the same installation folder as before. The existing shortcut and local settings, history, queues and playback positions are retained. Administrator privileges are unnecessary for the default location. Standard setup works without extensions and leaves Native Messaging registration untouched. To register the optional browser host, use `-Apply -RegisterBrowser`. For the full command sequence, see the [Russian installation instructions](README.md#ручное-обновление-с-030-и-чистая-установка).

Set the location of your existing mpv-AnimeJaNai in **Настройки** (Settings). For internet pages, configure yt-dlp through settings. YouTube also requires its applicable JavaScript runtime and EJS components as described in [yt-dlp documentation](https://github.com/yt-dlp/yt-dlp/wiki/EJS). The package includes neither mpv nor models, CUDA, FFmpeg, yt-dlp or third-party media. RTX 5090 is the reference target. See [compatibility](COMPATIBILITY.md) for verified scenarios and manual GPU/display checks.

## Playback and updates

- **Очередь и эпизоды** (Queue and episodes) accepts a supported playlist URL or a manually ordered list of files and links. Open a particular episode, resume the latest unfinished one, or configure automatic advancement and skipping. Each episode is resolved when it is played. For a site without playlist metadata, assemble a queue manually or open the original page in your browser.
- **Продолжить просмотр** (Continue watching) shows recent items and saved progress. History can be disabled or entries deleted. Local playback, settings, queue and progress stay on this device. Expiring URLs and credentials are excluded from persistent history and exports.
- While mpv is playing, use the track controls to select available audio or subtitles. Saved preferences apply when a matching track exists. Temporary network interruptions can trigger bounded recovery from the last position. Live playback resumes at the live edge when earlier playback cannot be restored.
- **Обновления** (Updates) checks GitHub Releases and asks before installing. Select the stable channel to upgrade from the preview. Starting with `0.3.2-test.1`, the launcher checks the GitHub Releases website if the API is rate-limited and shows when it can retry. If `0.3.1` hits the API limit, open the official ZIP using **Выбрать локальный ZIP…** (Choose local ZIP) with its matching `<archive>.release.json` in the same folder. Signed updates require a build with the owner’s pinned public key. The launcher is restarted following installation. For rollback, use **Вернуть предыдущую версию** or run `Rollback-Launcher.ps1 -Apply` while the application is closed. Local user state is stored separately in `%LOCALAPPDATA%\UltimateAIPlayer`.

The browser extension is optional. Consult [browser setup](docs/BROWSER.md) for Chrome/Brave and Firefox, including signing and temporary testing. Read the [release process](docs/RELEASING.md), [third-party notices](THIRD_PARTY_NOTICES.md), and [security policy](SECURITY.md).

Windows CI verifies playback without browser extensions, manual migration from 0.3.0, and signed upgrades to 0.4.0 from 0.3.1, 0.3.2, and 0.3.2-test.1. The isolated signature and rollback tests use a disposable key. [Windows CI](https://github.com/kirill-semin-ai/ultimate-ai-player/actions/workflows/launcher-windows.yml)

## License

The original project code for which the project owner holds the rights is available under MIT. Third-party components retain their own licenses and notices. [MIT License](LICENSE) · [Third-party notices](THIRD_PARTY_NOTICES.md)
