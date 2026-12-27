# FluentDL CLI

Cross-platform headless CLI built on `FluentDL.Core` and `FluentDL.Sources`. It searches and matches tracks across Qobuz, TIDAL, Deezer, Spotify, and YouTube, reads playlists, and downloads audio files.

See the [CLI documentation](https://derekyang2.github.io/FluentDL/cli/) for full installation, initial setup, and command reference. The older `fluentdl-cli` command remains available as an alias in release archives and package installs, so existing scripts keep working.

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

On Windows, `fluentdl` automatically reads FluentDL Desktop's saved sign-ins read-only and overlays any CLI settings on top in memory.

For standalone setups (macOS, Linux, WSL2, or Windows without Desktop), configure a download directory and at least one source with `config set` (use `--stdin` to keep secrets out of shell history), interactive OAuth (`auth login`), or `FLUENTDL_*` environment variables:

```bash
fluentdl config set download-dir ~/Music
fluentdl auth login tidal          # add --no-browser over SSH or WSL2
fluentdl config set deezer-arl --stdin
fluentdl check-settings
fluentdl auth status
```

Until at least one setting is saved, unauthenticated searches (such as Deezer) still work and include a `"No FluentDL settings found..."` warning. Release builds include the TIDAL download client configuration; source builds require `FLUENTDL_TIDAL_DOWNLOAD_CLIENT_ID` or `FLUENTDL_TIDAL_DOWNLOAD_CONFIG_URL` at build time for `auth login tidal`.

## LLM fallback matching (optional)

LLM fallback matching is off by default. When enabled, `fluentdl` calls an OpenAI-compatible chat completions endpoint only after ISRC and standard metadata matching find no result. It applies to `match` and `download` across Qobuz, TIDAL, Deezer, Spotify, and YouTube, and never runs with `--strict-isrc`.

```bash
# Pick a provider preset or pass a full OpenAI-compatible base URL
fluentdl config set llm-match-endpoint groq

# Save the API key without putting it in shell history
fluentdl config set llm-match-api-key --stdin

# List the endpoint's available chat model IDs (JSON output)
fluentdl config models

# Set one model, or an ordered comma-separated list tried top to bottom
fluentdl config set llm-match-model "<primary-model-id>,<fallback-model-id>"

# Enable it and verify readiness
fluentdl config set llm-match-enabled true
fluentdl check-settings --json
```

Endpoint presets are `groq`, `gemini`, `openrouter`, `xai`, `openai`, and `ollama`. You can also pass a full base URL. Remote endpoints require HTTPS and an API key; plain HTTP is allowed only for localhost, so Ollama and LM Studio work without a key. `config set` accepts presets or base URLs; FluentDL adds `/chat/completions` when it calls the endpoint, and `config models` queries the matching `/models` path and filters out non-chat models.

Optional backup provider:

```bash
fluentdl config set llm-match-fallback-endpoint gemini
fluentdl config set llm-match-fallback-api-key --stdin
fluentdl config models --fallback
fluentdl config set llm-match-fallback-model "<backup-model-id>"
```

Models are tried in the order given, and the backup provider takes over when the primary provider fails or hits a rate limit. `check-settings --json` reports `"llmMatching": true` when LLM fallback matching is enabled and at least one provider has a valid endpoint, model, and key (a key is not required for localhost). On Windows, `fluentdl` also reads FluentDL Desktop's saved LLM fallback settings read-only and overlays CLI config values on top in memory.

Every setting has an environment variable override for a single run: `FLUENTDL_LLM_MATCH_ENABLED`, `FLUENTDL_LLM_MATCH_ENDPOINT`, `FLUENTDL_LLM_MATCH_MODEL`, `FLUENTDL_LLM_MATCH_API_KEY`, `FLUENTDL_LLM_MATCH_FALLBACK_ENDPOINT`, `FLUENTDL_LLM_MATCH_FALLBACK_MODEL`, and `FLUENTDL_LLM_MATCH_FALLBACK_API_KEY`.

## Usage

Run `fluentdl --help` for all options.

```bash
# Search and match tracks
fluentdl search "Dreams Fleetwood Mac" --sources qobuz,tidal,deezer,youtube
fluentdl match --title "Dreams" --artist "Fleetwood Mac" --isrc USWB11301111

# Download by track, album, or playlist URL
fluentdl download "https://open.spotify.com/track/0ofHAoxe9vBkTCp2UQIavz" --out ~/Music
fluentdl download "https://open.spotify.com/album/1bt6q2SruMsBtcerNVtpZB" --out ~/Music
fluentdl download "https://open.spotify.com/playlist/37i9dQZF1DZ06evO00KN2M" --out ~/Music

# Download by title or ISRC (with optional --artist, --album)
fluentdl download --title "Dreams" --artist "Fleetwood Mac" --out ~/Music
fluentdl download --isrc USWB11301111 --out ~/Music

# Download a saved JSON batch file
fluentdl download --input tracks.json --out ~/Music

# List owned playlists or export tracks from a playlist URL
fluentdl playlists list
fluentdl playlists tracks --url "https://open.spotify.com/playlist/37i9dQZF1DZ06evO00KN2M"
```

## Scripting and host integration

`download`, `stream`, `match`, and `playlists tracks` also accept JSON on stdin and emit JSON or JSONL on stdout for scripts, agents, and host apps (see [`SKILL.md`](./SKILL.md) for AI agent usage). On Windows, point a compatible host app at the bundled plugin manifest next to `fluentdl.exe` to register the download action, playlist source, and stream providers.
