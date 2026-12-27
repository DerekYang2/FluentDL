---
title: FluentDL CLI
description: Install, set up, and get started with fluentdl on Windows, macOS, and Linux.
sidebar:
  label: Overview and installation
---

`fluentdl` is the cross-platform headless command-line interface for FluentDL. It runs on Windows, macOS, and Linux (x64 and ARM64) using the same `FluentDL.Core` and `FluentDL.Sources` engine as FluentDL Desktop.

Use it to search and match tracks across Qobuz, TIDAL, Deezer, Spotify, and YouTube, inspect playlists, and download lossless FLAC or MP3 audio with structured JSON and JSONL output. It works standalone on any supported OS without installing the desktop app. The older `fluentdl-cli` command remains available as an alias in release archives and package installs, so existing scripts keep working.

## Installation

### Homebrew (macOS and Linux)

```bash
brew install derekyang2/tap/fluentdl-cli
```

To upgrade or uninstall later:

```bash
brew upgrade fluentdl-cli
brew uninstall fluentdl-cli
```

Homebrew adds `fluentdl` to `PATH` and avoids browser Gatekeeper quarantine on macOS. Homebrew does not run natively on Windows.

:::note[Ubuntu on WSL2]
Ubuntu on WSL2 does not include Homebrew by default. If you want to install via Homebrew in WSL2, install [Homebrew on Linux](https://docs.brew.sh/Homebrew-on-Linux) first, or use the Linux `.tar.gz` archive below without Homebrew.
:::

### Windows via Winget (from the release manifest)

Official `microsoft/winget-pkgs` review is still pending. Until it merges, you can install `0.1.1` on Windows from the manifest bundled with the release. Enable local manifests once in an Administrator PowerShell:

```powershell
winget settings --enable LocalManifestFiles
```

Then install from a normal PowerShell window:

```powershell
$d = "$env:TEMP\fluentdl-cli-winget"; Invoke-WebRequest "https://github.com/DerekYang2/FluentDL/releases/download/cli-v0.1.1/fluentdl-cli-0.1.1-winget-manifest.zip" -OutFile "$d.zip"; Expand-Archive "$d.zip" $d -Force; winget install --manifest $d; Remove-Item -Recurse -Force $d, "$d.zip"
```

Winget adds `fluentdl` directly to `PATH`.

### Direct release archives (Windows, macOS, and Linux)

Download the self-contained archive for your platform from [CLI Releases](https://github.com/DerekYang2/FluentDL/releases?q=cli-v&expanded=true):

| Platform | Archive |
| --- | --- |
| Windows x64 / ARM64 | `fluentdl-cli-<version>-win-x64.zip` / `win-arm64.zip` |
| macOS Apple silicon / Intel | `fluentdl-cli-<version>-osx-arm64.tar.gz` / `osx-x64.tar.gz` |
| Linux x64 / ARM64 | `fluentdl-cli-<version>-linux-x64.tar.gz` / `linux-arm64.tar.gz` |

Extract the archive and add the extracted folder to your `PATH` (or invoke `fluentdl` directly from that folder).

- **No .NET runtime required.** All release archives are self-contained.
- **Bundled FFmpeg.** Starting with `cli-v0.1.1`, all six platform archives bundle our minimal audio-only [FFmpeg](https://github.com/DerekYang2/ffmpeg-audio) build, so audio conversion and tagging work without a separate FFmpeg install.
- **Optional `yt-dlp`.** Install `yt-dlp` on `PATH` (or configure `ytdlp-path`) if you want YouTube streams via `yt-dlp`.

:::note[macOS Gatekeeper note]
macOS release archives are not notarized. If you downloaded the archive with a browser and Gatekeeper blocks `fluentdl`, clear the quarantine attribute on the extracted folder:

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

## Initial setup

On a brand-new install, unauthenticated searches (such as Deezer) already work, and commands print a `"No FluentDL settings found..."` warning until you save at least one setting.

### If you already use FluentDL Desktop on Windows

You do not need to re-enter your sign-ins. On Windows, `fluentdl` automatically reads FluentDL Desktop's saved settings read-only. Run `fluentdl check-settings` to confirm your sources and FFmpeg are detected.

### Standalone setup (macOS, Linux, WSL2, or Windows without Desktop)

1. **Set a default download folder** (used whenever `--out` is omitted):

   ```bash
   fluentdl config set download-dir ~/Music
   ```

2. **Sign in to at least one download source.** Pick whichever service you use:
   - **TIDAL (interactive OAuth):**

     ```bash
     fluentdl auth login tidal
     ```

     Pass `--no-browser` over SSH or in WSL2 if no browser opens automatically. After signing in, paste the full `https://tidal.com/android/login/auth?code=...` redirect URL back into the prompt.
   - **Deezer (ARL cookie):** get your [Deezer ARL](/FluentDL/services/deezer/#get-your-arl), then run:

     ```bash
     fluentdl config set deezer-arl --stdin
     ```

     Paste the ARL, press Enter, then press `Ctrl+D` (macOS/Linux) or `Ctrl+Z` then Enter (Windows).
   - **Qobuz (ID and token):** get your [Qobuz ID and token](/FluentDL/services/qobuz/#get-your-id-and-token), then run:

     ```bash
     fluentdl config set qobuz-user-id <id>
     fluentdl config set qobuz-auth-token --stdin
     ```
   - **Spotify (optional, for private playlists and reliable ISRC matching):** configure `spotify-client-id` and `spotify-client-secret`, then run `fluentdl auth login spotify`. See [Sign-in and configuration](/FluentDL/cli/configuration/#interactive-oauth-sign-in-auth).

3. **Verify everything is ready:**

   ```bash
   fluentdl check-settings
   fluentdl auth status
   ```

   Confirm `"loaded": true`, `"ffmpegAvailable": true`, and `true` under the sources you configured.

:::note[WSL2 uses Linux settings]
Inside WSL2, `fluentdl` runs as a Linux binary and reads `~/.config/fluentdl-cli/settings.json`. It does not read your Windows FluentDL Desktop settings automatically, and Windows DPAPI OAuth sessions cannot be copied into WSL2. Run `config set` and `auth login` inside WSL2 directly.
:::

To rescue hard matches, configure optional [LLM fallback matching](/FluentDL/ai-fallback-matching/#set-up-in-fluentdl-cli) with an OpenAI-compatible model endpoint.

## Quick start

```bash
# Search across services
fluentdl search "Dreams Fleetwood Mac" --sources qobuz,tidal,deezer,youtube

# Match a track across services
fluentdl match --title "Dreams" --artist "Fleetwood Mac" --isrc USWB11301111

# Preview a download match without writing files
fluentdl download "https://open.spotify.com/track/0ofHAoxe9vBkTCp2UQIavz" --dry-run

# Download the track
fluentdl download "https://open.spotify.com/track/0ofHAoxe9vBkTCp2UQIavz" --out ~/Music
```

Next: see every configuration key and environment variable in [Sign-in and configuration](/FluentDL/cli/configuration/), or inspect all subcommands in [Commands](/FluentDL/cli/commands/).
