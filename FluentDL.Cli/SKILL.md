---
name: fluentdl-cli
description: Search, match, inspect playlists, and download lossless or MP3 audio across Qobuz, TIDAL, Deezer, Spotify, and YouTube using fluentdl-cli.
---

# fluentdl-cli

Use `fluentdl-cli` to search catalogs, match tracks across music services, export playlist tracklists, and download audio files (lossless FLAC or MP3) with structured JSON / JSONL output.

## First check

Before running searches or downloads, inspect configured sources and FFmpeg availability without exposing secrets:

```bash
fluentdl-cli check-settings
fluentdl-cli auth status
```

- `sources.qobuz`, `sources.tidal`, `sources.deezer`, `sources.spotify`, `sources.spotifyUser`, and `ffmpegAvailable` report what is ready.
- Never print raw credentials or read `settings.json` directly into conversation output.

## Sign-in and configuration

On Windows, `fluentdl-cli` reads FluentDL Desktop's saved sign-ins read-only and overlays any CLI settings in memory. Standalone setups use `config set`, `auth login`, or `FLUENTDL_*` environment variables:

```bash
# Save API keys or tokens (use --stdin so secrets stay out of shell history)
fluentdl-cli config set deezer-arl --stdin
fluentdl-cli config set qobuz-user-id <id>
fluentdl-cli config set qobuz-auth-token --stdin
fluentdl-cli config set download-dir ~/Music

# Interactive OAuth sign-in for TIDAL downloads or Spotify private playlists
fluentdl-cli auth login tidal --no-browser
fluentdl-cli auth login spotify --no-browser

# Inspect non-secret settings and boolean secret flags
fluentdl-cli config show
fluentdl-cli config path
```

Supported environment overrides (applied read-only for one run):
`FLUENTDL_SETTINGS_PATH`, `FLUENTDL_DEEZER_ARL`, `FLUENTDL_QOBUZ_USER_ID`, `FLUENTDL_QOBUZ_AUTH_TOKEN`, `FLUENTDL_QOBUZ_APP_ID`, `FLUENTDL_QOBUZ_APP_SECRET`, `FLUENTDL_SPOTIFY_CLIENT_ID`, `FLUENTDL_SPOTIFY_CLIENT_SECRET`, `FLUENTDL_TIDAL_CLIENT_ID`, `FLUENTDL_TIDAL_CLIENT_SECRET`, `FLUENTDL_FFMPEG_PATH`, `FLUENTDL_YTDLP_PATH`, `FLUENTDL_DOWNLOAD_DIR`.

## Search and match

```bash
# Free-text or structured search (JSON output)
fluentdl-cli search "Dreams Fleetwood Mac" --sources qobuz,tidal,deezer,youtube --limit 5
fluentdl-cli search --title "Dreams" --artist "Fleetwood Mac" --sources qobuz,tidal,deezer

# Match one track across sources (returns per-source match quality, IDs, URLs, duration delta)
fluentdl-cli match --title "Dreams" --artist "Fleetwood Mac" --isrc USWB11301111 --sources qobuz,tidal,deezer,youtube
```

## Playlists

```bash
# List owned playlists across signed-in accounts
fluentdl-cli playlists list --sources spotify,tidal,qobuz,deezer

# Fetch all tracks from a public or owned playlist URL (JSON, or add --jsonl to stream)
fluentdl-cli playlists tracks --url "https://open.spotify.com/playlist/37i9dQZF1DXcBWIGoYBM5M"
```

## Downloading tracks, albums, and playlists

`download` emits one JSONL event per line on stdout (`status`, `progress`, `done`, `error`) and diagnostics on stderr. Always test uncertain matches with `--dry-run` first when unsure.

```bash
# Direct URLs (Spotify, TIDAL, Qobuz, Deezer, or YouTube tracks, albums, or playlists)
fluentdl-cli download "https://open.spotify.com/track/0ofHAoxe9vBkTCp2UQIavz" --out ~/Music
fluentdl-cli download "https://open.spotify.com/album/1bt6q2SruMsBtcerNVtpZB" --out ~/Music
fluentdl-cli download "https://open.spotify.com/playlist/37i9dQZF1DXcBWIGoYBM5M" --out ~/Music

# By track metadata or ISRC (include --artist with --title for TIDAL/Deezer matching)
fluentdl-cli download --title "Dreams" --artist "Fleetwood Mac" --out ~/Music
fluentdl-cli download --isrc USWB11301111 --out ~/Music

# Batch download from a JSON file or stdin
fluentdl-cli download --input tracks.json --out ~/Music
```

### Quality and fallback flags

- `--sources qobuz,tidal,deezer`: source priority order (default: `qobuz,tidal,deezer`; add `youtube` for fallback).
- `--quality lossless|mp3`: default `lossless` rejects lossy downloads (including YouTube) unless `--allow-lossy` is set or `youtube` is the sole source / direct YouTube URL.
- `--strict-isrc`: require exact ISRC matches on supporting sources.
- `--dry-run`: resolve matches without writing audio files.
- `--tag-from-input`: override embedded tags and filenames from `metadataUrl`, catalog IDs, or input fields (enabled automatically on YouTube fallbacks).
- `--include-owned`: download items even if `"owned": true` in a batch JSON payload.

### Batch JSON shape (for `--input` or stdin piping)

```json
{
  "protocolVersion": 1,
  "items": [
    {
      "id": 1,
      "title": "Dreams",
      "artists": ["Fleetwood Mac"],
      "album": "Rumours",
      "isrc": "USWB11301111",
      "metadataUrl": "https://open.spotify.com/track/0ofHAoxe9vBkTCp2UQIavz",
      "youtubeId": "optional11ch"
    }
  ]
}
```

- `id` is any caller-chosen integer used to correlate stdout JSONL `progress`/`done`/`error` events back to that input item (not a streaming-service track ID).
- Setting `youtubeId` pins a specific YouTube video when falling back to YouTube.
- Setting `metadataUrl` (a Spotify, TIDAL, Qobuz, or Deezer track URL) tags the downloaded audio with clean catalog metadata and square cover art.

## Exit codes

- `0`: command succeeded (for `download`, inspect individual JSONL `done` / `error` events for per-track outcomes).
- `1`: runtime, configuration, or source connection failure.
- `2`: invalid CLI arguments, unsupported URL, missing input file, or malformed JSON input.
- `130`: cancelled (`Ctrl+C`).
