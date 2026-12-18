---
title: Sign-in and configuration
description: Configure fluentdl-cli settings, sign in with OAuth or tokens, use environment variables, and understand Windows desktop settings sharing.
---

`fluentdl-cli` stores its own settings in a platform-standard configuration file and never modifies FluentDL Desktop's settings.

## Settings file locations

| Platform | Default path |
| --- | --- |
| **Windows** | `%APPDATA%\fluentdl-cli\settings.json` (OAuth sessions encrypted with Windows DPAPI) |
| **macOS** | `~/Library/Application Support/fluentdl-cli/settings.json` (folder `0700`, file `0600`) |
| **Linux / WSL2** | `$XDG_CONFIG_HOME/fluentdl-cli/settings.json` or `~/.config/fluentdl-cli/settings.json` (folder `0700`, file `0600`) |

- **Windows with FluentDL Desktop:** `fluentdl-cli` reads Desktop's saved sign-ins read-only and overlays any CLI settings on top in memory. Running `config set` or `auth login` writes only to the CLI's own `settings.json`.
- **WSL2:** WSL2 runs Linux, so `fluentdl-cli` uses `~/.config/fluentdl-cli/settings.json` and does not read Windows Desktop settings automatically.
- **First-run warning:** Until a settings file exists (or `--settings` / `FLUENTDL_*` overrides are supplied), commands include a `"No FluentDL settings found..."` warning while still allowing unauthenticated searches. Once you save your first setting or sign in, the warning disappears.

Point any command at a different settings file with `--settings <path>` or `FLUENTDL_SETTINGS_PATH`.

## Interactive OAuth sign-in (`auth`)

Use `auth login` for services that use OAuth:

```bash
# TIDAL downloads and playlists (PKCE flow)
fluentdl-cli auth login tidal

# Spotify private playlists and owned playlists (loopback OAuth)
fluentdl-cli auth login spotify

# Inspect active sign-ins (booleans only, never prints secrets)
fluentdl-cli auth status

# Remove a saved OAuth session from the CLI settings file
fluentdl-cli auth logout tidal
fluentdl-cli auth logout spotify
```

Pass `--no-browser` over SSH, in WSL2, or in headless terminals so `auth login` prints the authorization URL instead of launching a browser.

### OAuth details

- **TIDAL (`auth login tidal`):** Generates a fresh PKCE state on every invocation. After signing in, your browser lands on a `https://tidal.com/android/login/auth?code=...` redirect URL (which shows "Page not found" in the browser). Paste that full URL back into the same `auth login tidal` prompt that printed the authorize URL.
- **Spotify (`auth login spotify`):** Requires `spotify-client-id` and `spotify-client-secret` to be configured first. It listens on `http://127.0.0.1:5543/callback`, so register that exact Redirect URI in your [Spotify developer app](/FluentDL/services/spotify/#set-up-developer-credentials).
- **Cross-OS portability:** On Windows, OAuth sessions (`tidal_download_session` and `spotify_user_session`) are protected with Windows DPAPI and cannot be decrypted on Linux, WSL2, or macOS. Sign in again with `auth login` on the target OS instead of copying `settings.json`.

## Token and preference settings (`config`)

Use `config` to inspect and update `settings.json`. Pass `--stdin` when setting secrets so tokens stay out of your shell history (paste the token, press Enter, then press `Ctrl+D` on macOS/Linux or `Ctrl+Z` then Enter on Windows, or pipe it from another command):

```bash
# Save secrets via stdin
fluentdl-cli config set deezer-arl --stdin
fluentdl-cli config set qobuz-user-id <id>
fluentdl-cli config set qobuz-auth-token --stdin

# Save non-secret preferences
fluentdl-cli config set download-dir ~/Music
fluentdl-cli config set subfolders true
fluentdl-cli config set replaygain true

# Remove a setting
fluentdl-cli config unset deezer-arl

# Inspect settings (secret keys display true/false only) and file path
fluentdl-cli config show
fluentdl-cli config path
```

:::tip[Values starting with `-`]
If a value starts with a hyphen (`-`), pass `--` before the value (for example `fluentdl-cli config set file-wildcard -- "- {title}"`) or use `--stdin`.
:::

### Supported config keys and environment variables

Every environment variable below overrides the loaded settings for a single run without writing to disk:

| Config key | Environment variable | Secret | Purpose |
| --- | --- | --- | --- |
| `deezer-arl` | `FLUENTDL_DEEZER_ARL` | Yes | Deezer `arl` cookie |
| `qobuz-user-id` | `FLUENTDL_QOBUZ_USER_ID` | Yes | Qobuz user ID |
| `qobuz-auth-token` | `FLUENTDL_QOBUZ_AUTH_TOKEN` | Yes | Qobuz user auth token |
| `qobuz-app-id` | `FLUENTDL_QOBUZ_APP_ID` | Yes | Optional fixed Qobuz app ID |
| `qobuz-app-secret` | `FLUENTDL_QOBUZ_APP_SECRET` | Yes | Optional fixed Qobuz app secret |
| `spotify-client-id` | `FLUENTDL_SPOTIFY_CLIENT_ID` | Yes | Spotify developer app client ID |
| `spotify-client-secret` | `FLUENTDL_SPOTIFY_CLIENT_SECRET` | Yes | Spotify developer app client secret |
| `tidal-client-id` | `FLUENTDL_TIDAL_CLIENT_ID` | Yes | Optional TIDAL Search API client ID |
| `tidal-client-secret` | `FLUENTDL_TIDAL_CLIENT_SECRET` | Yes | Optional TIDAL Search API client secret |
| `download-dir` | `FLUENTDL_DOWNLOAD_DIR` | No | Default output directory when `--out` is omitted |
| `ffmpeg-path` | `FLUENTDL_FFMPEG_PATH` | No | Custom FFmpeg executable or directory |
| `ytdlp-path` | `FLUENTDL_YTDLP_PATH` | No | Custom `yt-dlp` executable or directory |
| `file-wildcard` | - | No | Filename wildcard template |
| `subfolders` | - | No | Create track/album subfolders (`true`/`false`) |
| `replaygain` | - | No | Write ReplayGain 2.0 tags automatically (`true`/`false`) |
| `llm-match-enabled` | `FLUENTDL_LLM_MATCH_ENABLED` | No | Enable optional AI fallback matching (`true`/`false`) |
| `llm-match-endpoint` | `FLUENTDL_LLM_MATCH_ENDPOINT` | No | Primary OpenAI-compatible base URL or preset (`groq`, `gemini`, `openrouter`, `xai`, `openai`, `ollama`) |
| `llm-match-model` | `FLUENTDL_LLM_MATCH_MODEL` | No | Primary model ID or comma-separated fallback list |
| `llm-match-api-key` | `FLUENTDL_LLM_MATCH_API_KEY` | Yes | Primary provider API key (optional for localhost) |
| `llm-match-fallback-endpoint` | `FLUENTDL_LLM_MATCH_FALLBACK_ENDPOINT` | No | Optional backup provider base URL or preset shorthand |
| `llm-match-fallback-model` | `FLUENTDL_LLM_MATCH_FALLBACK_MODEL` | No | Optional backup model ID or comma-separated fallback list |
| `llm-match-fallback-api-key` | `FLUENTDL_LLM_MATCH_FALLBACK_API_KEY` | Yes | Optional backup provider API key |

Run `fluentdl-cli config models` (or `fluentdl-cli config models --fallback` for the backup provider) to query the configured endpoint's `/models` list as JSON. See [AI fallback matching](/FluentDL/ai-fallback-matching/) for full setup and guardrails.

Additionally, `FLUENTDL_SETTINGS_PATH` selects the settings file path when `--settings` is not passed.

## Checking what is ready

Run `check-settings` to see where settings loaded from, which sources have credentials ready, whether AI fallback matching is enabled, and whether FFmpeg was found:

```bash
fluentdl-cli check-settings
```

It prints compact JSON with boolean readiness flags (`sources.qobuz`, `sources.tidal`, `sources.deezer`, `sources.spotify`, `sources.spotifyUser`, `llmMatching`, `ffmpegAvailable`) and never exposes secrets.
