---
title: YouTube
description: YouTube download quality, and how to download with yt-dlp.
---

YouTube needs no account. Downloads are 128 kbps Opus, which sounds similar to a 192 kbps MP3.

Choosing FLAC for YouTube in **Settings > Downloads > Download Quality** does not make the audio lossless. That option exists only for format compatibility. For a lossless copy, [convert the tracks](/FluentDL/queue/#convert-to-another-service) to Deezer, Qobuz, or TIDAL.

YouTube downloads need an FFmpeg build with AAC and Opus support. FluentDL bundles an audio-only FFmpeg for both x64 and ARM64 that includes both. If you use your own FFmpeg, see [FFmpeg](/FluentDL/settings/#ffmpeg).

## yt-dlp

When YouTube changes its endpoints, FluentDL's built-in library (YoutubeExplode) can take a while to update. [yt-dlp](https://github.com/yt-dlp/yt-dlp) receives fixes faster. FluentDL does not bundle yt-dlp.

1. Download `yt-dlp.exe` from [yt-dlp's release files](https://github.com/yt-dlp/yt-dlp#release-files).
2. Open **Settings > General > yt-dlp**, press **Browse**, and select `yt-dlp.exe`.
3. Turn on **Use yt-dlp**.

![Settings > General > yt-dlp](../../../assets/screenshots/settings-ytdlp.png)

- **Use yt-dlp** downloads from YouTube with yt-dlp instead of the built-in library.
- **Auto-update** runs `yt-dlp.exe -U` each time FluentDL starts.
- **Update** runs `yt-dlp.exe -U` immediately. Your installed yt-dlp version appears beside the button.
