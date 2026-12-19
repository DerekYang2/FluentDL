---
title: Local
description: Edit tags, inspect Spek.NET spectrograms, convert audio formats, download lyrics, and write ReplayGain tags for files on your PC.
sidebar:
  label: Local
---

The **Local** page works with audio files already on your PC. Press **Add folder** to scan a folder and its subfolders, or **Add files** to choose individual files. Select a file to inspect it in the preview sidebar, or press **Add to queue** to send files to the [queue](/FluentDL/queue/).

Press **List** to switch to a compact layout. FluentDL remembers your choice.

![Local page with a track open in the preview sidebar](../../assets/screenshots/local.png)

## Edit metadata

Select a file and press **Edit** in the preview sidebar toolbar to change its tags.

- Press **Add cover art** to choose an image file.
- Separate multiple artists or genres with a semicolon (`;`).
- Press **Save** to write the changes to the file.

:::tip
Stop playing the file in other apps before editing it. An app that has the file open can lock it and stop FluentDL from saving.
:::

![The Edit Metadata dialog](../../assets/screenshots/local-edit.png)

## Check quality with a spectrogram

Press **Analyze** in the preview sidebar toolbar. If you do not see the button, press the three dots or widen the window.

FluentDL renders an interactive spectrogram powered by [spek-z](https://github.com/DerekYang2/spek-z) that draws live while analyzing. A file's bitrate alone does not prove it is lossless, because a lossy file can be re-encoded as FLAC. The spectrogram shows whether high frequencies are actually present. For background on reading spectrograms, see [this guide](https://erikstechcorner.com/2020/09/how-to-check-if-your-flac-files-are-really-lossless/).

![Spectrogram of a FLAC file with the spectrum profile turned on](../../assets/screenshots/spectrogram.png)

| Action | How |
| --- | --- |
| Zoom around the pointer | **Ctrl+scroll**, touchpad pinch, or `+` and `-` |
| Reset zoom | **Reset zoom**, or `R` |
| Read a point's time, frequency, and level | Hover over the plot, or move with arrow keys |
| Select a passage | Drag across the plot, or **Shift+Left** / **Shift+Right** |
| Clear selection | **Clear selection**, or `Esc` |
| Change palette, window function, FFT size, channel, or stream | Toolbar buttons, or `P`, `F`, `W`, `C`, and `S` (add **Shift** to cycle backwards) |
| Set dB range | **dB limits** |
| Save as PNG | **Save image** |

Two built-in overlays help verify quality:

- **Spectrum profile** draws the average level at each frequency across the whole track or the selected passage.
- **Cutoff marker** highlights the frequency where audio content drops off. **Reference lines** adds common MP3 encoder cutoffs for comparison.

For example, the same track encoded as 128 kbps AAC drops off near 15.8 kHz, whereas the lossless FLAC extends to 22 kHz:

![Spectrogram of a 128 kbps AAC file with the cutoff marker at 15.8 kHz](../../assets/screenshots/spectrogram-cutoff.png)

## Convert formats

Press **Convert**, choose an output folder and format, and start the conversion. FluentDL writes new files and keeps the originals intact.

| Formats | Options |
| --- | --- |
| FLAC, ALAC | Lossless |
| MP3, AAC, Vorbis, Opus | Fixed bitrate or VBR where supported. AAC (encoded with FDK-AAC) supports up to 320 kbps. |

![The Convert Audio Format dialog](../../assets/screenshots/local-convert.png)

:::note
Tracker modules (`.xm`, `.it`, `.mod`, `.s3m`) and game music formats (`.spc`, `.vgm`, and similar) cannot be converted.
:::

## Download lyrics

Press **Lyrics** to fetch lyrics for every file loaded in Local. Press the eye icon to preview the downloaded lyrics, or the folder icon to open the saved file in File Explorer.

![The Download Lyrics dialog](../../assets/screenshots/local-lyrics.png)

Configure synced vs. unsynced lyrics, file extension, and output folder under **Settings > Downloads > Download Lyrics**. Turn on **Enable Lyrics Download** there to download lyrics automatically with every track download. Players such as foobar2000 and MusicBee read `.lrc` files directly.

## ReplayGain

Press **ReplayGain** to measure the loudness of every file in Local and write ReplayGain 2.0 tags so players play tracks at a consistent volume. Press **Analyze**, review the badges and values, then press **Write tags**. See [ReplayGain](/FluentDL/replaygain/) for details.
