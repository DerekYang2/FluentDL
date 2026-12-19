---
title: Commands
description: Complete command reference for fluentdl-cli, including search, match, download, playlists, stream, and exit codes.
---

Run `fluentdl-cli --help` at any time for the built-in usage summary. All commands emit structured JSON or JSONL on stdout and diagnostics on stderr. Examples below use Fleetwood Mac's *Dreams* (`USWB11301111`), *Rumours*, and Spotify's official *This Is Fleetwood Mac* playlist.

## `search`

Search tracks across one or more services and print JSON candidates.

```bash
# Free-text search
fluentdl-cli search "Dreams Fleetwood Mac" --sources qobuz,tidal,deezer,youtube --limit 5

# Structured search
fluentdl-cli search --title "Dreams" --artist "Fleetwood Mac" --sources qobuz,tidal,deezer
```

| Option | Description |
| --- | --- |
| `<query>` / `--query <q>` | Free-text search query. |
| `--title <t>`, `--artist <a>`, `--album <al>` | Structured search filters. |
| `--sources <list>` | Comma-separated sources (`spotify`, `tidal`, `qobuz`, `deezer`, `youtube`). Default: `qobuz,tidal,deezer,youtube`. |
| `--limit <n>` | Maximum results per source (`1`-`50`, default `10`). |
| `--settings <path>` | Override the settings file path. |

## `match`

Match one track (via flags) or a batch (JSON on stdin) across every requested source, returning per-source match quality, IDs, URLs, and duration deltas.

```bash
fluentdl-cli match --title "Dreams" --artist "Fleetwood Mac" --isrc USWB11301111 --sources qobuz,tidal,deezer,youtube
```

| Option | Description |
| --- | --- |
| `--title <t>`, `--artist <a>`, `--album <al>` | Track metadata (comma-separated artists supported). |
| `--isrc <isrc>` | Recording ISRC for exact matching. |
| `--duration-ms <ms>` | Track duration in milliseconds. |
| `--sources <list>` | Comma-separated sources (`spotify`, `tidal`, `qobuz`, `deezer`, `youtube`). Default: `qobuz,tidal,deezer,youtube`. |
| `--strict-isrc` | Require exact ISRC matches on supporting sources. |
| `--settings <path>` | Override the settings file path. |

## `download`

Download tracks, albums, or playlists by URL, metadata flags, `--input <file>`, or a JSON batch piped on stdin. Emits one JSONL event per line on stdout (`status`, `progress`, `done`, `error`).

```bash
# Direct track, album, or playlist URLs (Spotify, TIDAL, Qobuz, Deezer, or YouTube)
fluentdl-cli download "https://open.spotify.com/track/0ofHAoxe9vBkTCp2UQIavz" --out ~/Music
fluentdl-cli download "https://open.spotify.com/album/1bt6q2SruMsBtcerNVtpZB" --out ~/Music
fluentdl-cli download "https://open.spotify.com/playlist/37i9dQZF1DZ06evO00KN2M" --out ~/Music

# Preview matches without writing files
fluentdl-cli download "https://open.spotify.com/track/0ofHAoxe9vBkTCp2UQIavz" --dry-run

# By metadata or ISRC (include --artist with --title for TIDAL and Deezer)
fluentdl-cli download --title "Dreams" --artist "Fleetwood Mac" --out ~/Music
fluentdl-cli download --isrc USWB11301111 --out ~/Music

# From a saved JSON batch file
fluentdl-cli download --input tracks.json --out ~/Music
```

| Option | Description |
| --- | --- |
| `<url>...` / `--url` | One or more Spotify, TIDAL, Qobuz, Deezer, or YouTube track, album, or playlist URLs. |
| `--title <t>`, `--artist <a>`, `--album <al>`, `--isrc <isrc>`, `--duration-ms <ms>` | Single-track lookup flags. |
| `--input <file>` | Read a JSON batch file instead of stdin. |
| `--sources <list>` | Download source priority order (`qobuz`, `tidal`, `deezer`, `youtube`). Default: `qobuz,tidal,deezer`. |
| `--quality <mode>` | `lossless` (default) or `mp3`. |
| `--allow-lossy` | Permit lossy fallback (including YouTube) when `--quality lossless` is requested. |
| `--out <dir>` | Output directory. Overrides stdin `musicFolders` and `download-dir`. |
| `--strict-isrc` | Require exact ISRC matches across sources. |
| `--dry-run` | Resolve matches without writing files. |
| `--tag-from-input` | Override filenames and embedded tags from `metadataUrl`, catalog IDs, or input fields (enabled automatically on YouTube fallbacks). |
| `--include-owned` | Download items even when marked `"owned": true` in a batch JSON payload. |
| `--remove-done` | Include `"remove": true` on `done` events (always `false` under `--dry-run`). |
| `--settings <path>` | Override the settings file path. |

### Important download behaviors

- **Spotify is metadata-only:** Passing a Spotify track, album, or playlist URL resolves metadata and ISRCs from Spotify, then downloads from `--sources` (default `qobuz,tidal,deezer`).
- **Include `--artist` with `--title`:** TIDAL and Deezer require an artist check and reject title-only queries when `--isrc` is omitted.
- **YouTube lossless gate:** Under default `--quality lossless`, YouTube is skipped unless you pass `--allow-lossy`, set `--sources youtube` alone, or pass a direct YouTube URL without excluding `youtube` from `--sources`. YouTube FLAC output is encoded as 16-bit / 48 kHz (`-sample_fmt s16`) with the YouTube URL saved in tags so a later lossless download can upgrade it.
- **Existing files are never overwritten:** `fluentdl-cli` enforces `overwrite = false` in memory even if FluentDL Desktop has overwrite enabled. Existing tracks report `"Already on disk"` and are skipped, except when a lossless Qobuz, TIDAL, or Deezer download upgrades an earlier YouTube fallback file.
- **Output directory fallback:** When `--out` is omitted, `download` uses `musicFolders[0]` from the JSON payload, then `download-dir` from settings (or `FLUENTDL_DOWNLOAD_DIR`).

## `playlists`

### `playlists list`

List owned playlists across signed-in accounts as JSON:

```bash
fluentdl-cli playlists list --sources spotify,tidal,qobuz,deezer
```

### `playlists tracks`

Fetch all tracks from a public or owned playlist by URL, by `--source` + `--id`, or from a JSON request on stdin:

```bash
# Single JSON response
fluentdl-cli playlists tracks --url "https://open.spotify.com/playlist/37i9dQZF1DZ06evO00KN2M"

# Stream JSONL status, playlist, track chunk, and done events
fluentdl-cli playlists tracks --url "https://open.spotify.com/playlist/37i9dQZF1DZ06evO00KN2M" --jsonl
```

Supports Spotify (including `spotify:playlist:<id>` URIs), TIDAL, Qobuz, Deezer, and YouTube playlists.

## Other commands

- **`stream`:** Resolves a stream URL or staged audio file from a JSON request on stdin and emits one compact JSON response line on stdout. Options: `--sources` (default `tidal,deezer,qobuz`, or `youtube` when `--prefer-ytdlp` is passed without `--sources`), `--quality`, `--allow-lossy`, `--prefer-ytdlp`, `--ytdlp <path>`, `--strict-isrc`, `--settings <path>`.
- **`check-settings`:** Prints a JSON readiness summary (settings source, boolean source credentials, `llmMatching` status, FFmpeg availability).
- **`config models [--fallback]`:** Queries the configured primary or backup LLM fallback endpoint's `/models` list as JSON. See [AI fallback matching](/FluentDL/ai-fallback-matching/).
- **`update-ytdlp`:** Locates `yt-dlp` (or uses `--ytdlp <path>`), runs `yt-dlp -U`, and emits a JSON report.
- **`config` / `auth`:** See [Sign-in and configuration](/FluentDL/cli/configuration/).

## Exit codes

| Code | Meaning |
| --- | --- |
| `0` | Command completed. For `download`, inspect individual JSONL `done` and `error` events for per-track results. |
| `1` | Runtime, configuration, or source connection failure. |
| `2` | Invalid arguments, unsupported URL, missing input file, or malformed JSON input. |
| `130` | Cancelled (`Ctrl+C`). |
