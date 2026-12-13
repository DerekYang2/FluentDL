---
title: Download folders and file names
description: Sort downloads into artist and album folders, name files with wildcards, and save cover art.
sidebar:
  label: Folders and file names
---

By default, FluentDL saves every download straight into your download folder. The settings under **Settings > Downloads** sort downloads into subfolders, customize filenames with wildcards, and save album covers.

## Subfolders

Two switches in **Settings > Downloads > Download Directory** create folders inside your download directory:

- **Create Track Subfolder** puts every downloaded track (single or from an album) into a folder built from your track subfolder rule.
- **Create Album Subfolder** puts all tracks of an album download into one folder built from your album subfolder rule. When you download a whole album, this overrides the track subfolder rule so the album stays together.

![Settings > Downloads > Download Directory with the subfolder switches](../../assets/screenshots/settings-directory.png)

Set both rules under **Settings > Downloads > Download Naming Options**.

## Wildcards

Rules are text strings with wildcards that FluentDL fills in from each track's metadata. Press a wildcard button in Settings to insert it, or type it directly. Hover over a button to see what it inserts.

![Settings > Downloads > Download Naming Options with wildcard buttons](../../assets/screenshots/settings-naming.png)

| Wildcard | Becomes |
| --- | --- |
| `{title}` | The track's title |
| `{album}` | The album's title |
| `{artist}` | The main artist, or the first artist if the service does not name a main one |
| `{artists}` | All artists in the order the service lists them, separated by commas |
| `{artists_sorted}` | All artists in alphabetical order, separated by commas |
| `{position}` | The track's position on the album |
| `{date}` | The release date, as `YYYY-MM-DD` |
| `{year}` | The release year, as `YYYY` |
| `{isrc}` | The track's ISRC |
| `{id}` | The track's ID on the service |
| `/` | Starts a nested folder. Only applies in subfolder rules. |

In the album subfolder rule, `{title}` is the album's title and `{isrc}` is the album's UPC when available. FluentDL replaces `/` or `\` inside metadata values with `_`, so an artist name like `AC/DC` does not create an extra folder.

## Default names

Leaving a rule blank uses its default:

- **File Naming:** `{position}. {artist} - {title}`, or `{position}. {artist} - {title} [{isrc}]` when the track has an ISRC.
- **Track Subfolder Rules:** `{artist}/{year} - {album}`.
- **Album Subfolder Rules:** `{artist} - {title}`, or `{artist} - {title} [{isrc}]` when the album has a UPC.

## Examples

**Sort everything by artist and album.** Turn on **Create Track Subfolder**, turn off **Create Album Subfolder**, and set the track subfolder rule to `{artist}/{year} - {album}`. Single tracks and album downloads land in the same structure:

```text
Music/Daft Punk/2001 - Discovery/1. One More Time.flac
```

**Keep single tracks flat, with albums grouped.** Turn off **Create Track Subfolder**, turn on **Create Album Subfolder**, and set the album subfolder rule to `{artist} - {album}`:

```text
Downloads/1. One More Time.flac
Downloads/Daft Punk - Discovery/1. One More Time.flac
```

## Cover art

To save a `cover.jpg` with album downloads, turn on **Download Cover Art Image** in **Settings > Downloads > Download Directory**. FluentDL saves it in the album subfolder, or in the track subfolder if your track subfolder rule contains `{album}`.
