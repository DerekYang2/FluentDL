---
title: Troubleshooting
description: Fixes for expired sign-ins, failed downloads, wrong matches, metadata saving, and CLI issues.
---

Streaming services change their web players and APIs occasionally, which can break sign-ins or downloads until FluentDL adapts. First check **Settings > Authentication > Service Access** in the desktop app (or `fluentdl-cli check-settings` in the CLI), then check the [Issues page](https://github.com/DerekYang2/FluentDL/issues) for known issues.

## Deezer downloads stopped working

Your ARL cookie has likely expired. ARLs last a few weeks or months. [Get a new ARL](/FluentDL/services/deezer/#get-your-arl) and save it in Settings (or with `fluentdl-cli config set deezer-arl --stdin`).

## Qobuz shows Not Logged In

Qobuz may have updated its web player's app ID and secret. [Get a new ID and token](/FluentDL/services/qobuz/#get-your-id-and-token), then press **Capture Current App ID/Secret** on the same day so future web player updates do not sign you out. See [Keep your token working](/FluentDL/services/qobuz/#keep-your-token-working).

## Spotify searches, private playlists, or uploads fail

- Without developer credentials, FluentDL reads Spotify through its web player, which can break when Spotify changes it. If you have Spotify Premium, [set up developer credentials](/FluentDL/services/spotify/#set-up-developer-credentials) to use the official API.
- For private playlists and playlist uploads, confirm you registered `http://127.0.0.1:5543/callback` as a Redirect URI, added your Spotify account under **Settings > Users Management** (required for apps in Development Mode), and signed in under **Settings > Authentication > Spotify > Sign in (optional)**.

## TIDAL sign-in or downloads fail

- If TIDAL blocks the embedded sign-in window in FluentDL Desktop, press **Open in my browser instead**, complete sign-in, copy the full **Page not found** redirect URL, and paste it into FluentDL. See [TIDAL](/FluentDL/services/tidal/).
- Free TIDAL accounts cannot download audio. You need an active TIDAL subscription or trial.
- In `fluentdl-cli auth login tidal`, always paste the redirect URL from the same invocation that printed the authorize URL (each run generates a fresh PKCE state).

## YouTube downloads fail

- Set up [yt-dlp](/FluentDL/services/youtube/#yt-dlp). It receives fixes for YouTube changes faster than the built-in library.
- If you configured a custom FFmpeg, confirm it supports AAC and Opus, or press **Reset to Built-In** in **Settings > General > FFmpeg Directory**. See [FFmpeg](/FluentDL/settings/#ffmpeg).

## A converted track matched the wrong song

When a track has no ISRC match, FluentDL falls back to Spotify lookup or title/artist/duration matching and marks those rows under **Warning** (yellow).

In the **Conversion Summary**, compare **Original -> After** side by side and press the row's **Undo** button to roll back individual mismatches without re-running the queue. See [Check the results](/FluentDL/queue/#check-the-results).

## Metadata changes do not save

Another app may have the audio file open, which locks it on Windows. Stop playing the file in other apps and save again.

## FluentDL CLI issues

- **Verify setup first:** Run `fluentdl-cli check-settings` and `fluentdl-cli auth status` to see which sources and FFmpeg are detected.
- **macOS Gatekeeper blocks `fluentdl-cli`:** Run `xattr -dr com.apple.quarantine <extracted-folder>` on browser-downloaded archives, or install via [Homebrew](/FluentDL/cli/#homebrew-macos-and-linux).
- **Moved `settings.json` from Windows to Linux or macOS:** Windows DPAPI OAuth blobs (`tidal_download_session`, `spotify_user_session`) cannot be decrypted on another OS. Run `fluentdl-cli auth login tidal` or `auth login spotify` again on the target machine.
- **YouTube skipped during download:** Under default `--quality lossless`, YouTube is skipped unless you pass `--allow-lossy`, use `--sources youtube`, or pass a direct YouTube URL.

## Report a bug

[Open an issue](https://github.com/DerekYang2/FluentDL/issues) and attach a log file. See [Logging and diagnostics](/FluentDL/logging-and-diagnostics/) for where to find logs.
