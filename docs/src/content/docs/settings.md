---
title: Settings
description: What each section of the Settings page does, including Service Access, downloads, FFmpeg, yt-dlp, diagnostics, and in-app updates.
---

Open **Settings** from the bottom of the navigation menu. Most options explain themselves in the app, so this page covers the sections that need extra context and links to deeper guides.

| Section | Contains |
| --- | --- |
| **General** | Auto Play, notifications, thread counts, queue backups, FFmpeg, yt-dlp, and LLM fallback matching |
| **Downloads** | Download directory, file naming, subfolders, cover art, quality, lyrics, and ReplayGain |
| **Authentication** | Service Access matrix and sign-ins for Deezer, Qobuz, Spotify, and TIDAL |
| **Personalization** | Theme and shortcut buttons on Search, Local, and Queue |
| **Import and Export** | Saving, loading, and resetting all settings |
| **Diagnostics** | Log folder and verbose logging |
| **About** | Installed version, Update Notifications, and in-app updates |

## General

- **Auto Play** plays a track as soon as you select it.
- **Notifications** shows a Windows notification when a queue task finishes.
- **Threads** sets concurrency limits separately for downloads and queue conversions, audio format conversion, and the command runner.
- **Backups** saves the queue automatically each time you clear it. See [Save and restore the queue](/FluentDL/queue/#save-and-restore-the-queue).
- **FFmpeg Directory** lets you override the bundled FFmpeg. See [FFmpeg](#ffmpeg).
- **yt-dlp** configures `yt-dlp.exe` for YouTube downloads. See [yt-dlp](/FluentDL/services/youtube/#yt-dlp).
- **LLM fallback matching** configures an optional bring-your-own-key OpenAI-compatible model (with ordered multi-model fallback and an optional backup provider) used only when standard ISRC and metadata matching fail. See [AI fallback matching](/FluentDL/ai-fallback-matching/).

### FFmpeg

FluentDL bundles a minimal audio-only FFmpeg build for both **x64** and **ARM64**, with FDK-AAC, MP3, Opus, and Vorbis encoders. You can point FluentDL at your own FFmpeg instead, though YouTube downloads may fail if it lacks AAC or Opus support.

- **Browse** selects the folder that contains `ffmpeg.exe`.
- **Reset to Built-In** restores the bundled FFmpeg.

To confirm FluentDL can run your FFmpeg, check the [log](/FluentDL/logging-and-diagnostics/) after startup or changing the folder: `FFmpeg ready` lists the detected version, and `FFmpeg unavailable` explains why it could not run.

## Downloads

- **Download Directory** sets the output folder, whether FluentDL asks on each download, whether to overwrite existing files, and toggles for track subfolders, album subfolders, and cover art.
- **Download Naming Options** customizes file and subfolder names with wildcards.
- **Download Quality** sets the target quality for Deezer, Qobuz, Spotify, TIDAL, and YouTube.
- **Download Lyrics** downloads `.lrc` or `.txt` lyrics automatically alongside tracks. See [Download lyrics](/FluentDL/local-explorer/#download-lyrics).
- **ReplayGain** writes ReplayGain 2.0 tags to downloads automatically (off by default). Its gain adjustment and clipping options also set the starting values for Local's ReplayGain dialog. See [ReplayGain](/FluentDL/replaygain/#downloads).

See [Download folders and file names](/FluentDL/download-folders/) for subfolder rules, wildcards, and cover art.

### Download quality

![Settings > Downloads > Download Quality](../../assets/screenshots/settings-quality.png)

The highest quality you receive depends on the service and your account. See [Services](/FluentDL/services/).

- Spotify tracks are resolved through another service when downloaded, so FLAC is lossless only when fulfilled from Deezer Premium, Qobuz, or TIDAL.
- FLAC for YouTube is not lossless. It exists only for format compatibility.

## Authentication

Sign in to [Deezer](/FluentDL/services/deezer/), [Qobuz](/FluentDL/services/qobuz/), [Spotify](/FluentDL/services/spotify/), and [TIDAL](/FluentDL/services/tidal/) here. YouTube requires no account.

The status indicator beside each service updates immediately after saving or signing in, without restarting FluentDL.

### Service Access

**Settings > Authentication > Service Access** summarizes what currently works across search, playlist links, downloads, and playlist uploads for every service.

![Service Access table with a tooltip on a Limited cell](../../assets/screenshots/settings-service-access.png)

| Label | Meaning |
| --- | --- |
| **Ready** (green) | Works with your current setup. |
| **Limited** (yellow) | Works with limits (for example, public playlists only until you sign in). |
| **Unavailable** (red) | Requires a sign-in or subscription you have not added. |
| **Not checked** | Could not verify yet (for example, a saved TIDAL session whose subscription status has not been checked). |
| **-** | Does not apply (for example, Spotify has no direct downloads). |

Hover over any cell to see why it has that label and what to do if you want to unlock it.

Check Service Access first when downloads or playlists stop working. Sign-ins expire on different schedules:

- Deezer ARL cookies expire after a few weeks or months.
- Qobuz tokens keep working across web player updates if you capture and save their [app ID and secret](/FluentDL/services/qobuz/#keep-your-token-working).
- Spotify developer app credentials do not expire.
- TIDAL and Spotify OAuth sessions refresh automatically while signed in.

## Personalization

- **Theme** chooses Light, Dark, or Windows Default.
- **Shortcut Buttons** toggles which quick-action buttons appear on the Search, Local, and Queue pages.

## Import and Export

- **Import or Export Settings** saves your settings to a JSON file or restores them on another install or PC.
- **Reset** restores default settings.

## Diagnostics

- **Open log folder** opens the directory containing FluentDL's daily log files.
- **Verbose logging** adds extra diagnostic detail while reproducing a bug. Turn it off again afterwards.

See [Logging and diagnostics](/FluentDL/logging-and-diagnostics/).

## About

Shows your installed FluentDL version, **Update Notifications**, and **App updates** for checking and installing new releases from inside the app. See [Updating](/FluentDL/installation/#updating).
