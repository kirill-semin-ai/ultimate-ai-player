# Ultimate AI Player 0.5.0 · Universal Mode

**[Download 0.4.1 Pre-release for Windows](https://github.com/kirill-semin-ai/ultimate-ai-player/releases/tag/v0.4.1)** · [Stable 0.4.0](https://github.com/kirill-semin-ai/ultimate-ai-player/releases/tag/v0.4.0) · [Русский](README.md)

## 0.5.0 candidate

On **Home**, paste a public video or page URL and select **Watch**. Automatic mode uses CinemaBalanced for eligible SDR video. Select the Anime AI profile for 3:2 anime playback. Episode and source choices appear when the player can discover them. **Quality and audio** opens the stream picker for supported HLS and DASH sources. You can change available tracks during playback.

For a page that chooses its video in the browser, start the video in Brave and select it in the Ultimate AI Player extension. A cooperating MediaSource page can offer an anonymously accessible HTTPS manifest with clear fragments. If the page offers no usable source, continue playback in the original tab. [Candidate installation and verification](docs/INSTALL-CANDIDATE.md) · [MediaSource publishing contract](docs/PUBLISHED-MSE.md)

The sections below describe the published versions and their hardware results.

Ultimate AI Player is a Windows player for real-time AI upscaling and frame interpolation, built on mpv-AnimeJaNai. Version 0.4.1 is a high-end NVIDIA GPU preview. Install it manually; it is not distributed through the stable update channel.

## GPU recommendations

| GPU | Evidence and suggested starting point |
|---|---|
| NVIDIA RTX 5090 | Tested on physical hardware: about 48 FPS in maximum-quality and adaptive cinema sessions, with some dropped frames. Not a guarantee of flawless playback. |
| NVIDIA RTX 4090 | Target flagship GPU for maximum quality; not independently hardware-tested. |
| NVIDIA RTX 5070 Ti | Full HD AI: about 48 FPS with no drops in three short silent-video runs. QHD AI was inconsistent. Start with Full HD or adaptive mode. |
| RTX 5060 and other GPUs | Not tested with this pipeline. Start with Original; maximum AI quality is not guaranteed. |

Original playback does not require a flagship GPU. Performance depends on the source, models, driver and workload. Long-duration stability, real A/V synchronization and adaptive switching in the RTX 5070 Ti UI remain unverified. [Release results](https://github.com/kirill-semin-ai/ultimate-ai-player/releases/tag/v0.4.1) · [Technical report (Russian)](REPORT.md#повторные-короткие-замеры-rtx-5070-ti)

## Install in three steps

1. Download `Ultimate-AI-Player-0.4.1-Setup-win-x64.exe` from the Assets section of the [0.4.1 release](https://github.com/kirill-semin-ai/ultimate-ai-player/releases/tag/v0.4.1). Compare its SHA-256 against `SHA256SUMS.txt` from the same release.
2. Open the EXE, choose your language and destination, then select **Install**. Setup contains the launcher files and shows which components need downloading.
3. Select **Open player**. On **Главная** (Home), choose a file or paste a supported link, then select **Смотреть** (Watch).

Setup needs Windows 11 x64. The default location works under a standard account. Setup can download portable PowerShell and other required tools. Standard installation needs no terminal, separate .NET runtime, GitHub account or browser extension. Internet access is required for missing components. Allow up to 5 GiB for the app, downloads and temporary files. Standard component downloads total about 464 MiB, plus up to 443 MiB for optional AI models. [Full instructions](docs/SETUP.md)

## First playback and Help

A brief welcome appears after a clean first installation. Open **Инструкция** (Help) or press **F1** for the offline guide. Switch between Russian and English, expand technical details or reopen the welcome.

Automatic enables CinemaBalanced for suitable SDR sources. Select Anime AI for your configured anime profile. Original preserves the existing path for native 4K and HDR. Site availability varies and DRM video is unsupported.

## Source quality and AI target

Source quality selects a format offered by the site. Auto prefers the highest available resolution. The resolver can also read public HTML video sources and embedded players. The optional browser extension lets you choose a video on the active page or send the page itself. DRM, access restrictions and browser-only media URLs limit which sources can be opened. [Browser integration](docs/BROWSER.md)

AI target resolution is independent of source quality and playback mode. Maximum quality uses the full chain. Auto follows the physical display containing the playback window. For eligible cinema interpolation, Full HD and QHD can reduce the raster between SPAN 2× and RIFE Heavy. SPAN still produces a 4K frame from 1080p video. The experimental path preserves the aspect ratio. Enable «Измерять фактические FPS» before playback to sample completed video output flips. Hardware performance and visual quality require local measurements. [Hardware comparison](benchmarks/README.md)

For Cinema playback, you can select **Performance adaptive**. The player watches for sustained frame drops and sync drift, reduces the frame size before RIFE, and shows what changed. If the available AI stages still struggle, playback continues in Original. [RTX 5070 Ti diagnostic findings](REPORT.md#диагностика-rtx-5070-ti)

## If a video fails to open

After a temporary network failure, the player attempts to reconnect and resume at the saved position. If the server denies access, removes the video or asks you to wait, the player explains what happened. For a long rate limit, try again after the displayed time.

Leave the link in the source field and open **Diagnostics and repair**. The player checks that video server, local settings and installed components, downloads verified replacements when needed and shows the result. You can cancel from the same screen or open the player’s proxy settings. If a local AI performance check suggests another viewing mode, you decide whether to apply it.

## Playback and updates

- **Очередь и эпизоды** (Queue and episodes) accepts a supported playlist URL or a manually ordered list of files and links. Open a particular episode, resume the latest unfinished one, or configure automatic advancement and skipping. Each episode is resolved when it is played. For a site without playlist metadata, assemble a queue manually or open the original page in your browser.
- **Продолжить просмотр** (Continue watching) shows recent items and saved progress. History can be disabled or entries deleted. Local playback, settings, queue and progress stay on this device. Expiring URLs and credentials are excluded from persistent history and exports.
- While mpv is playing, use the track controls to select available audio or subtitles. Saved preferences apply when a matching track exists. Temporary network interruptions can trigger bounded recovery from the last position. Live playback resumes at the live edge when earlier playback cannot be restored.
- **Обновления** (Updates) installs signed updates from the stable channel. To upgrade from 0.4.0 to this preview, close the player, download the official setup EXE and choose the existing installation folder. The stable channel remains on 0.4.0 and will not automatically install this preview. To use a local package, open its official ZIP with the matching `<archive>.release.json` beside it. Use **Вернуть предыдущую версию…** (Restore previous version) for rollback when available. User state stays under `%LOCALAPPDATA%\UltimateAIPlayer`.

Version 0.3.0 points to the previous update repository. To migrate, open the new setup EXE and select the existing installation folder. The browser extension is optional. [Browser setup](docs/BROWSER.md) · [Release process](docs/RELEASING.md) · [Third-party notices](THIRD_PARTY_NOTICES.md) · [Security policy](SECURITY.md)

## Build from source

Run `.\Build-Launcher.ps1` and then `.\Build-GuiSetup.ps1 -Version 0.4.1` using PowerShell 7.4+ and .NET SDK 10.0.405. The installer EXE, in-app update package, manifest and SHA-256 checksums are saved under `launcher/artifacts`. [Windows CI](https://github.com/kirill-semin-ai/ultimate-ai-player/actions/workflows/launcher-windows.yml) · [Changelog](CHANGELOG.md)

## License

The original project code for which the project owner holds the rights is available under MIT. Third-party components retain their own licenses and notices. [MIT License](LICENSE) · [Third-party notices](THIRD_PARTY_NOTICES.md)
