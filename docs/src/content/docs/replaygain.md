---
title: ReplayGain
description: How FluentDL measures loudness and writes ReplayGain 2.0 tags.
---

ReplayGain tags let players play every track at the same loudness. FluentDL measures each track and writes the tags without modifying the audio stream.

FluentDL uses ReplayGain 2.0, which measures loudness with ITU-R BS.1770 and targets -18 LUFS. rsgain and foobar2000 use the same standard.

## Track gain and album gain

Track gain brings every track to the same loudness, which suits shuffle and mixed playlists. Album gain gives every track on an album one shared gain, keeping the relative volume differences across the album.

| Track | Loudness | Track gain | Album gain |
| --- | --- | --- | --- |
| Track 1 | -22.0 LUFS | +4.00 dB | +4.90 dB |
| Track 2 | -30.0 LUFS | +12.00 dB | +4.90 dB |
| Track 3 | -21.0 LUFS | +3.00 dB | +4.90 dB |

FluentDL can write both, and your player chooses which one to apply. In MusicBee this is under **Controls > Replay Gain**, and in foobar2000 under **Preferences > Playback**.

## Gain adjustment

The gain adjustment adds the same offset in dB to every gain. A negative value such as -5 dB makes everything quieter, leaving headroom to raise quiet tracks without clipping. The adjusted gain is written to the tags, so use one consistent value across your library.

## Clipping

A positive gain can push a track's loudest peak past 0 dBFS, which causes clipping. In the example above, if Track 2 peaks at -9 dBFS, a +12 dB gain pushes it to +3 dBFS.

Any of these prevents clipping:

- Let your player honor the peak tags that FluentDL writes (foobar2000 supports this).
- Turn on **Prevent Clipping**, which lowers positive gains until the peak hits 0 dBFS.
- Use a negative gain adjustment.

## Local

![ReplayGain dialog after Analyze](../../assets/screenshots/replaygain-dialog.png)

1. Add tracks on the **Local** page and press **ReplayGain**. The dialog runs on every track in the list.
2. Choose your options. Hover over an option to see what it does.
3. Press **Analyze**, review the results, then press **Write tags**.

**Write tags** only saves files whose values changed. Turn on **Skip tracks that already have ReplayGain tags** to skip already-tagged files during analysis too. With album gain, an album is skipped only if every track in that album already has tags.

After analysis, each row shows a badge for what **Write tags** will do:

- **New** (green): the file has no ReplayGain tags yet.
- **Update** (yellow): at least one value will change. The existing value appears below the new one as **Current**.
- **Up to date** (grey): nothing needs to be written.

Hover over a badge to see every tag value that will be added or changed. A warning icon marks tracks that would clip or could not be read. FluentDL groups tracks into albums by album and album artist tags, falling back to the folder when those tags are missing. **Treat all tracks as one album** computes one album gain for the whole list. If a track in an album cannot be read, the album's other tracks receive track gain only.

The preview sidebar displays a local file's track gain and album gain when present.

## Downloads

![Settings > Downloads > ReplayGain](../../assets/screenshots/settings-replaygain.png)

These settings live under **Settings > Downloads > ReplayGain**:

| Setting | Default | Effect |
| --- | --- | --- |
| **Tag Downloads** | Off | Writes track gain to each downloaded file. |
| **Album Gain for Album Downloads** | Off | Also writes album gain to whole albums downloaded from Search when no track is missing. Albums added to the queue receive track gain only. |
| **Gain Adjustment** | 0 dB | Also sets the default in Local's ReplayGain dialog. |
| **Prevent Clipping** | Off | Also sets the default in Local's ReplayGain dialog. |

## Tags

FluentDL writes `REPLAYGAIN_TRACK_GAIN`, `REPLAYGAIN_TRACK_PEAK`, `REPLAYGAIN_ALBUM_GAIN`, and `REPLAYGAIN_ALBUM_PEAK`. FLAC and Opus receive Vorbis comments, MP3, WAV, and AIFF receive ID3v2 tags, and M4A receives iTunes tags. Formats that do not support ReplayGain tags (such as WebM) are reported as failures. Other loudness tags (`R128_*`, `iTunNORM`) are left untouched. Apple Music ignores ReplayGain tags.

## Troubleshooting

**Everything sounds quieter.** -18 LUFS is quieter than most modern masters. Turn up your playback volume or use a positive gain adjustment.

**A few tracks do not match the rest.** They likely have tags written by another tool or with a different gain adjustment. Run ReplayGain on them again.
