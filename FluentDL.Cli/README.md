# FluentDL CLI

Cross-platform headless CLI built on `FluentDL.Core` and `FluentDL.Sources`. It searches and matches tracks across Qobuz, TIDAL, Deezer, Spotify, and YouTube, reads playlists, and downloads audio files.

## Setup

Download a release archive for Windows, Linux, or macOS, or build from source with the .NET 10 SDK:

```bash
dotnet build FluentDL.Cli/FluentDL.Cli.csproj -c Release
```

Windows release archives bundle `ffmpeg.exe` (source builds copy it when present in `FluentDL/Assets/ffmpeg/`). On Linux and macOS, install `ffmpeg` (and `yt-dlp` for YouTube streams) on `PATH`.

Configure sign-ins with `config set` (use `--stdin` to keep secrets out of shell history), interactive OAuth (`auth login`), or `FLUENTDL_*` environment variables:

```bash
fluentdl-cli config set deezer-arl --stdin
fluentdl-cli config set download-dir ~/Music
fluentdl-cli auth login tidal
fluentdl-cli auth status
```

Release builds include the TIDAL download client configuration; source builds require `FLUENTDL_TIDAL_DOWNLOAD_CLIENT_ID` or `FLUENTDL_TIDAL_DOWNLOAD_CONFIG_URL` at build time for `auth login tidal`. On Windows, `fluentdl-cli` also reads FluentDL Desktop's saved sign-ins read-only and overlays any CLI settings on top in memory.

## Usage

Run `fluentdl-cli --help` for all options.

```bash
# Search and match tracks
fluentdl-cli search "Rush Over Me" --sources qobuz,tidal,deezer,youtube
fluentdl-cli match --title "Rush Over Me" --artist "Seven Lions" --isrc TCACS1613932

# Download by track, album, or playlist URL
fluentdl-cli download "https://open.spotify.com/track/4cOdK2wGLETKBW3PvgPWqT" --out ~/Music
fluentdl-cli download "https://open.spotify.com/playlist/37i9dQZF1DXcBWIGoYBM5M" --out ~/Music

# Download by title or ISRC (with optional --artist, --album)
fluentdl-cli download --title "Rush Over Me" --artist "Seven Lions" --out ~/Music
fluentdl-cli download --isrc TCACS1613932 --out ~/Music

# Download a saved JSON batch file
fluentdl-cli download --input tracks.json --out ~/Music

# List owned playlists or export tracks from a playlist URL
fluentdl-cli playlists list
fluentdl-cli playlists tracks --url "https://open.spotify.com/playlist/37i9dQZF1DXcBWIGoYBM5M"
```

## Scripting and host integration

`download`, `stream`, `match`, and `playlists tracks` also accept JSON on stdin and emit JSON or JSONL on stdout for scripts, agents, and host apps. On Windows, point a compatible host app at the bundled plugin manifest next to `fluentdl-cli.exe` to register the download action, playlist source, and stream providers.
