# FluentDL CLI

Cross-platform headless CLI built on `FluentDL.Core` and `FluentDL.Sources`. It searches and matches tracks across Qobuz, TIDAL, Deezer, Spotify, and YouTube, reads playlists, and downloads audio files.

See the [CLI documentation](https://derekyang2.github.io/FluentDL/cli/) for full installation, initial setup, and command reference.

## Install

- **Homebrew (macOS and Linux):**
  ```bash
  brew install derekyang2/tap/fluentdl-cli
  ```
  (Update later with `brew upgrade fluentdl-cli`.)
- **Direct release archives (Windows, Linux, macOS):** Download a self-contained archive for your platform from [CLI Releases](https://github.com/DerekYang2/FluentDL/releases?q=cli-v&expanded=true).
- **Build from source (.NET 10 SDK):**
  ```bash
  dotnet build FluentDL.Cli/FluentDL.Cli.csproj -c Release
  ```

Release archives bundle our minimal audio-only FFmpeg build for all six platforms (source builds copy Windows `ffmpeg.exe` when present in `FluentDL/Assets/ffmpeg/`, and fall back to `ffmpeg` on `PATH` on Linux and macOS). Install `yt-dlp` on `PATH` if you want YouTube streams.

## Initial setup

On Windows, `fluentdl-cli` automatically reads FluentDL Desktop's saved sign-ins read-only and overlays any CLI settings on top in memory.

For standalone setups (macOS, Linux, WSL2, or Windows without Desktop), configure a download directory and at least one source with `config set` (use `--stdin` to keep secrets out of shell history), interactive OAuth (`auth login`), or `FLUENTDL_*` environment variables:

```bash
fluentdl-cli config set download-dir ~/Music
fluentdl-cli auth login tidal          # add --no-browser over SSH or WSL2
fluentdl-cli config set deezer-arl --stdin
fluentdl-cli check-settings
fluentdl-cli auth status
```

Until at least one setting is saved, unauthenticated searches (such as Deezer) still work and include a `"No FluentDL settings found..."` warning. Release builds include the TIDAL download client configuration; source builds require `FLUENTDL_TIDAL_DOWNLOAD_CLIENT_ID` or `FLUENTDL_TIDAL_DOWNLOAD_CONFIG_URL` at build time for `auth login tidal`.

## Usage

Run `fluentdl-cli --help` for all options.

```bash
# Search and match tracks
fluentdl-cli search "Dreams Fleetwood Mac" --sources qobuz,tidal,deezer,youtube
fluentdl-cli match --title "Dreams" --artist "Fleetwood Mac" --isrc USWB11301111

# Download by track, album, or playlist URL
fluentdl-cli download "https://open.spotify.com/track/0ofHAoxe9vBkTCp2UQIavz" --out ~/Music
fluentdl-cli download "https://open.spotify.com/album/1bt6q2SruMsBtcerNVtpZB" --out ~/Music
fluentdl-cli download "https://open.spotify.com/playlist/37i9dQZF1DZ06evO00KN2M" --out ~/Music

# Download by title or ISRC (with optional --artist, --album)
fluentdl-cli download --title "Dreams" --artist "Fleetwood Mac" --out ~/Music
fluentdl-cli download --isrc USWB11301111 --out ~/Music

# Download a saved JSON batch file
fluentdl-cli download --input tracks.json --out ~/Music

# List owned playlists or export tracks from a playlist URL
fluentdl-cli playlists list
fluentdl-cli playlists tracks --url "https://open.spotify.com/playlist/37i9dQZF1DZ06evO00KN2M"
```

## Scripting and host integration

`download`, `stream`, `match`, and `playlists tracks` also accept JSON on stdin and emit JSON or JSONL on stdout for scripts, agents, and host apps (see [`SKILL.md`](./SKILL.md) for AI agent usage). On Windows, point a compatible host app at the bundled plugin manifest next to `fluentdl-cli.exe` to register the download action, playlist source, and stream providers.
