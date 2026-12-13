---
title: FluentDL CLI
description: Install and get started with fluentdl-cli on Windows, macOS, and Linux.
sidebar:
  label: Overview and installation
---

`fluentdl-cli` is the cross-platform headless command-line interface for FluentDL. It runs on Windows, macOS, and Linux (x64 and ARM64) using the same `FluentDL.Core` and `FluentDL.Sources` engine as FluentDL Desktop.

Use it to search and match tracks across Qobuz, TIDAL, Deezer, Spotify, and YouTube, inspect playlists, and download lossless FLAC or MP3 audio with structured JSON and JSONL output. It works standalone on any supported OS, with no desktop app required.

## Installation

### Homebrew (macOS and Linux)

```bash
brew install DerekYang2/tap/fluentdl-cli
```

To upgrade later:

```bash
brew upgrade fluentdl-cli
```

### Direct release archives (Windows, macOS, and Linux)

Download the self-contained archive for your platform from the [CLI releases](https://github.com/DerekYang2/FluentDL/releases?q=cli-v&expanded=true) page:

| Platform | Archive |
| --- | --- |
| Windows x64 / ARM64 | `fluentdl-cli-<version>-win-x64.zip` / `win-arm64.zip` |
| macOS Apple silicon / Intel | `fluentdl-cli-<version>-osx-arm64.tar.gz` / `osx-x64.tar.gz` |
| Linux x64 / ARM64 | `fluentdl-cli-<version>-linux-x64.tar.gz` / `linux-arm64.tar.gz` |

Extract the archive and add the extracted folder to your `PATH` (or invoke `fluentdl-cli` directly from that folder).

- **No .NET runtime required.** All release archives are self-contained.
- **Bundled FFmpeg.** Starting with `cli-v0.1.1`, all six platform archives bundle our minimal audio-only [FFmpeg](https://github.com/DerekYang2/ffmpeg-audio) build, so audio conversion and tagging work without a separate FFmpeg install.
- **Optional `yt-dlp`.** Install `yt-dlp` on `PATH` (or configure `ytdlp-path`) if you want YouTube streams via `yt-dlp`.

:::note[macOS Gatekeeper note]
macOS release archives are not notarized. If you downloaded the archive with a browser and Gatekeeper blocks `fluentdl-cli`, clear the quarantine attribute on the extracted folder:

```bash
xattr -dr com.apple.quarantine ./fluentdl-cli-<version>-osx-arm64
```
:::

### Build from source

With the .NET 10 SDK installed:

```bash
dotnet build FluentDL.Cli/FluentDL.Cli.csproj -c Release
```

Source builds copy Windows `ffmpeg.exe` when present in `FluentDL/Assets/ffmpeg/`, and fall back to `ffmpeg` on `PATH` on Linux and macOS. Release builds include the TIDAL download client configuration; source builds require `FLUENTDL_TIDAL_DOWNLOAD_CLIENT_ID` or `FLUENTDL_TIDAL_DOWNLOAD_CONFIG_URL` at build time for `auth login tidal`.

## Quick start

```bash
# 1. Check what is configured (booleans only, no secrets printed)
fluentdl-cli check-settings

# 2. Configure a download directory and sign in to a source
fluentdl-cli config set download-dir ~/Music
fluentdl-cli auth login tidal

# 3. Search across services
fluentdl-cli search "Dreams Fleetwood Mac" --sources qobuz,tidal,deezer,youtube

# 4. Preview a download match without writing files
fluentdl-cli download "https://open.spotify.com/track/0ofHAoxe9vBkTCp2UQIavz" --dry-run

# 5. Download the track
fluentdl-cli download "https://open.spotify.com/track/0ofHAoxe9vBkTCp2UQIavz" --out ~/Music
```

Next: set up credentials in [Sign-in and configuration](/FluentDL/cli/configuration/), or see all subcommands in [Commands](/FluentDL/cli/commands/).
