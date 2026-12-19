---
name: fluentdl-cli
description: Search, match, inspect playlists, and download lossless or MP3 audio across Qobuz, TIDAL, Deezer, Spotify, and YouTube using fluentdl-cli.
---

# fluentdl-cli

Use `fluentdl-cli` to search catalogs, match tracks across music services, export playlist tracklists, and download audio files (lossless FLAC or MP3).

## Output format (pass `--json` for machine parsing)

By default (`auto`), `fluentdl-cli` prints formatted tables and progress lines when stdout is an interactive terminal (TTY) and emits strict JSON / JSONL when stdout is piped or redirected.

- **Always pass `--json`** (or set `FLUENTDL_OUTPUT=json`) whenever you parse stdout programmatically, especially inside PTY-backed agent shells where stdout can appear interactive.
- Pass `--pretty` only when a user explicitly asks for human-readable terminal tables or progress output.
- `stream` and `playlists tracks --jsonl` always emit JSON / JSONL.

## First check

Before running searches or downloads, inspect configured sources and FFmpeg availability without exposing secrets:

```bash
fluentdl-cli check-settings --json
fluentdl-cli auth status --json
```

- `sources.qobuz`, `sources.tidal`, `sources.deezer`, `sources.spotify`, `sources.spotifyUser`, `ffmpegAvailable`, and `llmMatching` report what is ready.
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
fluentdl-cli config show --json
fluentdl-cli config path --json
```

Supported environment overrides (applied read-only for one run):
`FLUENTDL_SETTINGS_PATH`, `FLUENTDL_DEEZER_ARL`, `FLUENTDL_QOBUZ_USER_ID`, `FLUENTDL_QOBUZ_AUTH_TOKEN`, `FLUENTDL_QOBUZ_APP_ID`, `FLUENTDL_QOBUZ_APP_SECRET`, `FLUENTDL_SPOTIFY_CLIENT_ID`, `FLUENTDL_SPOTIFY_CLIENT_SECRET`, `FLUENTDL_TIDAL_CLIENT_ID`, `FLUENTDL_TIDAL_CLIENT_SECRET`, `FLUENTDL_FFMPEG_PATH`, `FLUENTDL_YTDLP_PATH`, `FLUENTDL_DOWNLOAD_DIR`, `FLUENTDL_OUTPUT`, `FLUENTDL_LLM_MATCH_ENABLED`, `FLUENTDL_LLM_MATCH_ENDPOINT`, `FLUENTDL_LLM_MATCH_MODEL`, `FLUENTDL_LLM_MATCH_API_KEY`, `FLUENTDL_LLM_MATCH_FALLBACK_ENDPOINT`, `FLUENTDL_LLM_MATCH_FALLBACK_MODEL`, `FLUENTDL_LLM_MATCH_FALLBACK_API_KEY`.

## LLM fallback matching (optional)

LLM fallback matching is off by default and runs only when ISRC and standard metadata matching find no result. It never runs with `--strict-isrc`. Configure it with `config set` or `FLUENTDL_LLM_MATCH_*` environment variables:

```bash
fluentdl-cli config set llm-match-endpoint groq
fluentdl-cli config set llm-match-api-key --stdin
fluentdl-cli config models
fluentdl-cli config set llm-match-model "<primary-model-id>,<fallback-model-id>"
fluentdl-cli config set llm-match-enabled true
fluentdl-cli check-settings --json
```

- Endpoint presets: `groq`, `gemini`, `openrouter`, `xai`, `openai`, `ollama`, or a full OpenAI-compatible base URL.
- Remote endpoints require HTTPS and an API key. Plain HTTP is allowed only for localhost, so Ollama and LM Studio work without a key.
- `config models` prints the endpoint's chat model IDs as JSON. Add `--fallback` to query the optional backup provider.
- `llm-match-model` accepts one model or an ordered comma-separated list tried top to bottom. `llm-match-fallback-endpoint`, `llm-match-fallback-api-key`, and `llm-match-fallback-model` configure the backup provider.
- `check-settings --json` reports `llmMatching: true` when LLM fallback matching is enabled and at least one provider is configured.
- Never ask for or print API keys. Save them with `--stdin` or pass them through `FLUENTDL_LLM_MATCH_API_KEY`.

## Search and match

```bash
# Free-text or structured search (JSON output)
fluentdl-cli search "Dreams Fleetwood Mac" --sources qobuz,tidal,deezer,youtube --limit 5 --json
fluentdl-cli search --title "Dreams" --artist "Fleetwood Mac" --sources qobuz,tidal,deezer --json

# Match one track across sources (returns per-source match quality, IDs, URLs, duration delta)
fluentdl-cli match --title "Dreams" --artist "Fleetwood Mac" --isrc USWB11301111 --sources qobuz,tidal,deezer,youtube --json
```

## Playlists

```bash
# List owned playlists across signed-in accounts
fluentdl-cli playlists list --sources spotify,tidal,qobuz,deezer --json

# Fetch all tracks from a public or owned playlist URL (JSON, or add --jsonl to stream)
fluentdl-cli playlists tracks --url "https://open.spotify.com/playlist/37i9dQZF1DZ06evO00KN2M" --json
```

## Downloading tracks, albums, and playlists

With `--json` (or when stdout is piped), `download` emits one JSONL event per line on stdout (`status`, `progress`, `done`, `error`) and diagnostics on stderr. Always test uncertain matches with `--dry-run` first when unsure.

```bash
# Direct URLs (Spotify, TIDAL, Qobuz, Deezer, or YouTube tracks, albums, or playlists)
fluentdl-cli download "https://open.spotify.com/track/0ofHAoxe9vBkTCp2UQIavz" --out ~/Music --json
fluentdl-cli download "https://open.spotify.com/album/1bt6q2SruMsBtcerNVtpZB" --out ~/Music --json
fluentdl-cli download "https://open.spotify.com/playlist/37i9dQZF1DZ06evO00KN2M" --out ~/Music --json

# By track metadata or ISRC (include --artist with --title for TIDAL/Deezer matching)
fluentdl-cli download --title "Dreams" --artist "Fleetwood Mac" --out ~/Music --json
fluentdl-cli download --isrc USWB11301111 --out ~/Music --json

# Batch download from a JSON file or stdin
fluentdl-cli download --input tracks.json --out ~/Music --json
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

## Recommended workflows for agents

### 1. Playlist conversion and rescuing missing or uncertain tracks

Do not blindly run `download <playlist-url>` when accuracy matters or when tracks may be missing on lossless services. Export, match, triage, and rescue in stages:

1. **Check which download sources are signed in first:**
   Run `fluentdl-cli check-settings` and only pass configured sources (`sources.qobuz`, `sources.tidal`, `sources.deezer` = `true`) to `download --sources`. Searching and matching still work on public catalogs even when a source is not signed in.
2. **Export the playlist and inspect `incomplete`:**
   ```bash
   fluentdl-cli playlists tracks --url "https://open.spotify.com/playlist/37i9dQZF1DZ06evO00KN2M" > playlist.json
   ```
   Check `incomplete`: if `true`, a page failed partway through, so inform the user that the track list is partial.
3. **Run `match` across lossless sources directly from the exported JSON** (`match` accepts `{ "tracks": [...] }` on stdin):
   ```bash
   fluentdl-cli match --sources qobuz,tidal,deezer < playlist.json > matches.json
   ```
4. **Triage each item by `matchKind` and `durationDeltaMs`:**
   - **Green (`matchKind == "exact"`):** exact ISRC or native ID match. Safe to download from that source.
   - **Yellow (`matchKind == "close"` or `"unverified"`):** metadata-only match. Compare `track.title`, `track.artist`, `track.album`, and `durationDeltaMs` against the input track before accepting:
     - Treat `|durationDeltaMs| > 5000` (more than 5 seconds off), wrong artist, or mismatched version words (`Live`, `Remix`, `Acoustic`, `Instrumental`, `Karaoke`, `Sped Up`, `Cover`, `Radio Edit`) as suspicious and re-search manually.
   - **Red (`matchKind == "notFound"` or `"error"` on all lossless sources):** rescue with step 5.
5. **Rescue red and bad-yellow tracks:**
   - **First, broaden lossless search with cleaned metadata.** Strip noisy title suffixes like `(2004 Remaster)`, `(Deluxe)`, or `(feat. ...)` and run free-text or structured `search`:
     ```bash
     fluentdl-cli search --title "Dreams" --artist "Fleetwood Mac" --sources qobuz,tidal,deezer --limit 10
     fluentdl-cli search "Dreams Fleetwood Mac" --sources qobuz,tidal,deezer --limit 10
     ```
     If a valid lossless track appears, pin it by its returned `url` (direct `download "<url>"`) or put its `qobuzId` / `tidalId` / `deezerId` into a batch JSON file so `download` uses that exact track without fuzzy re-matching.
   - **Second, fall back to YouTube cleanly when no lossless copy exists** (unreleased tracks, live sessions, remixes, region-locked tracks):
     ```bash
     fluentdl-cli search "Dreams Fleetwood Mac" --sources youtube --limit 10
     ```
     Pick a candidate whose `durationMs` is close to the original and whose title is not a cover, lyric video, nightcore/sped-up edit, or short. Put **both** `youtubeId` and the original `metadataUrl` (Spotify/TIDAL/Qobuz/Deezer track URL) into a batch JSON file and run:
     ```bash
     fluentdl-cli download --input fallback.json --sources youtube --allow-lossy --out ~/Music
     ```
     Pinning `youtubeId` guarantees the exact video is used; `metadataUrl` writes clean catalog tags and square cover art instead of YouTube video titles/thumbnails, and keeps the YouTube URL in tags so a later lossless download can automatically upgrade the file.
6. **Verify before writing, then parse every JSONL line:**
   - Run uncertain batches with `--dry-run` first to verify matched sources and filenames.
   - Remember that `download` exits `0` even if individual tracks failed. Parse every stdout JSONL line and report counts of `done` (downloaded), `done` with `"Already on disk"` (skipped), and `error` (failed) items correlated by `id`.

### 2. Single-track lookup and download

- If you already have a track URL or ISRC, pass it directly (`download "<url>"` or `download --isrc <isrc>`) instead of searching by title.
- If you only have a title and artist, run `match --title "..." --artist "..." --sources qobuz,tidal,deezer` first (or `download --dry-run`) so you can verify the match before writing files.
- Always pass `--artist` with `--title` when `--isrc` is unknown.

### 3. Upgrading earlier YouTube fallbacks to lossless

If a user's folder has older YouTube fallback files (tagged with their YouTube URL by `fluentdl-cli`), running `download` later with `--sources qobuz,tidal,deezer` automatically replaces those YouTube files once a lossless match succeeds, while leaving existing lossless files untouched.

## Caveats and notes

- **stdout vs. stderr:** With `--json` (or when stdout is piped), stdout emits only structured JSON or JSONL so pipelines can parse it cleanly. On an interactive terminal, stdout shows formatted tables and progress unless `--json` is passed. Prompts, token-rotation warnings, and diagnostics always write to stderr.
- **Existing files are not overwritten:** `fluentdl-cli` forces `overwrite = false` in memory even if FluentDL Desktop has overwrite enabled. Existing tracks report `"Already on disk"` and are skipped. The only automatic replacement is upgrading a previous YouTube fallback file (identified by its embedded YouTube URL tag) when a lossless Qobuz, TIDAL, or Deezer download succeeds.
- **Spotify is metadata-only:** Spotify is not a download backend. Passing a Spotify track, album, or playlist URL resolves track metadata and ISRCs from Spotify, then downloads from `--sources` (default `qobuz,tidal,deezer`).
- **Include `--artist` with `--title`:** TIDAL and Deezer require an artist match and reject title-only queries when `--isrc` is absent. Pass `--artist` alongside `--title`, or use `--isrc` or a direct URL.
- **YouTube lossless gate and encoding:** Under default `--quality lossless`, YouTube is skipped unless you pass `--allow-lossy`, set `--sources youtube` alone, or pass a direct YouTube URL without excluding `youtube` in `--sources`. YouTube FLAC output is encoded as 16-bit / 48 kHz (`-sample_fmt s16`) with the YouTube URL preserved in tags for later lossless upgrades.
- **Desktop settings stay read-only:** `config set` and `auth login` only ever write to the CLI's own `settings.json` (`%APPDATA%\fluentdl-cli\settings.json`, `~/.config/fluentdl-cli/settings.json`, or `~/Library/Application Support/fluentdl-cli/settings.json`), never to FluentDL Desktop's `LocalSettings.json` or MSIX `settings.dat` hives. On Windows, CLI settings overlay Desktop settings in memory.
- **OAuth flow specifics:**
  - `auth login tidal` generates a fresh PKCE state each run, so the pasted `https://tidal.com/android/login/auth?code=...` URL must come from the authorize URL printed by that same invocation. Use `--no-browser` over SSH.
  - `auth login spotify` requires `spotify-client-id` and `spotify-client-secret` configured first and binds `http://127.0.0.1:5543/callback` (register that exact Redirect URI in your Spotify developer app).
  - Windows DPAPI session blobs (`tidal_download_session`, `spotify_user_session`) cannot be decrypted on Linux or macOS. Sign in again on the target OS with `auth login`.
- **Output directory fallback:** If `--out` is omitted, `download` uses `musicFolders[0]` from the JSON payload, then `download-dir` from settings (overridable per run via `FLUENTDL_DOWNLOAD_DIR`).
- **Values starting with `-`:** Pass `--option=value` for option values starting with `-`, or `--` before the value in `config set <key> -- <value>` (or `--stdin` for secrets).
