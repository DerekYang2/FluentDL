---
title: Queue
description: Filter queued tracks, match tracks and albums across services with side-by-side rollback, download, upload playlists, and manage backups.
---

The **Queue** collects tracks and albums from [Search](/FluentDL/search/) and [Local](/FluentDL/local-explorer/). From here you can filter rows, match tracks to another service, review and roll back matches, download everything together, or upload a playlist.

| Control | What it does |
| --- | --- |
| **List** | Toggles the compact table layout. |
| **Filter** | Filters visible rows by text, source, or conversion status. |
| **Convert** | Matches rows on another service. Use the dropdown arrow to open **Conversion summary**. |
| **Download** | Downloads rows to your download folder. |
| **Clear** | Removes rows from the queue. |
| **More actions (`...`)** | Opens **Upload playlist** and **Restore or export queue**. |

Long downloads and conversions show an estimate of the time remaining.

## Convert to another service

Press **Convert** to match each queued track or album to another service, such as converting a Spotify playlist to Qobuz or TIDAL for lossless downloads.

![Convert Sources dialog converting Deezer to TIDAL](../../assets/screenshots/queue-convert.png)

A common workflow for a Spotify playlist:

1. Convert **Spotify** to **Qobuz** or **TIDAL** to find lossless versions.
2. Convert any tracks that failed to another service such as **Deezer** or **YouTube**.
3. Press **Download** to download the queue.

### How matching works

1. **ISRC.** FluentDL looks up the track's ISRC (a recording identifier) on the target service first.
2. **Through Spotify.** If a track has no ISRC (such as a local file or YouTube video), FluentDL searches Spotify by artist and title. If Spotify's top result is within 2 seconds of the track's duration, FluentDL uses that track's ISRC.
3. **Metadata.** Otherwise, FluentDL compares titles, artists, and durations. Cyrillic names match their Latin spelling.
4. **AI fallback (optional).** If deterministic matching still finds no match and you enabled [AI fallback matching](/FluentDL/ai-fallback-matching/), FluentDL proposes alternate queries (such as cross-script artist/title names) and verifies real catalog candidates with deterministic guardrails.

## Check the results

After a conversion or download finishes, the **Conversion Summary** sorts results into tabs, and a colored dot on each row's cover art shows the same status:

| Color | Meaning |
| --- | --- |
| **Success** (green) | Exact match by ISRC or catalog ID. |
| **Warning** (yellow) | Likely match via Spotify lookup, metadata comparison, or AI fallback. Review these. |
| **Error** (red) | No match found. |

![Side-by-side Conversion Summary converting Deezer tracks to TIDAL with per-row Undo buttons](../../assets/screenshots/queue-summary.png)

### Cumulative summary, side-by-side comparison, and rollback

Conversion Summary tracks results **cumulatively across runs in a session**, showing the latest conversion or download outcome for every currently badged row in live queue order:

- Retrying or chaining a row onto another service updates its summary entry instead of wiping earlier results. Rolled-back entries clear on the next run, and rows removed from the queue drop from the summary.
- 1-to-1 track conversions and single-track downloads appear **side by side** (**Original -> After**), stacking vertically in windows narrower than 640 px, with a per-row **Undo / Redo** button so you can roll back individual mismatches without re-running the queue.
- Error rows and split album download rows (one row per track) stay in the single-row layout without per-row Undo.
- Open the dropdown arrow next to **Convert** and choose **Conversion summary** to reopen the session summary at any time until you clear the queue. Stopping a later run before any track finishes does not auto-open stale results from an earlier run.

## Filter the queue

Press **Filter** in the toolbar to narrow down a large queue:

- **Text:** matches title, artist, or album. Matching ignores case and accents, and matches Cyrillic to Latin spelling.
- **Sources:** show only selected services (none checked shows all).
- **Status:** filter by **Success**, **Warning**, **Error**, or **Not run** (none checked shows all).

A badge on **Filter** shows how many filter criteria are active, and the counter updates to show how many rows match (for example, `1 of 11 tracks`).

![Queue Filter flyout filtering by text and Success status](../../assets/screenshots/queue-filter.png)

:::note
While a filter is active, **Convert**, **Download**, **Upload playlist**, and **Clear** act **only on the shown rows**. Hidden rows stay untouched in the queue. Filters are not saved across app restarts.
:::

## Albums in the queue

An album added from Search appears as a single row in the queue.

![Queue with a track and an album row](../../assets/screenshots/queue-album.png)

- Press the expand button on the row, or choose **Expand album into tracks** from its context menu, to replace the album row with its individual tracks in album order.
- Downloading an album replaces it with its tracks. Any track that fails remains in the queue so you can retry it.
- Converting an album searches for the same album on the target service, matching by UPC when available.

![Queue after expanding an album into individual tracks](../../assets/screenshots/queue-expanded.png)

## Download

Press **Download**, or run **Convert** with **Local** as the output target. When each track finishes, its row becomes the downloaded local file so you can preview it or open its spectrogram directly from the queue.

Download quality depends on the service, your account, and **Settings > Downloads > Download Quality**. Check **Settings > Authentication > Service Access** to see what your signed-in accounts support.

## Upload a playlist

Open **More actions (`...`) > Upload playlist** to save queued tracks as a playlist on Deezer, Qobuz, Spotify, or TIDAL.

![Upload playlist dialog for TIDAL](../../assets/screenshots/queue-upload.png)

1. Choose the target service. Only tracks in the queue from that service are uploaded, so convert tracks to that service first.
2. Choose **Create a new playlist** (with name, description, and visibility) or pick an existing playlist to append to.
3. Check the summary showing how many tracks will be added. Album rows and duplicates (including tracks already in the playlist) are skipped automatically.
4. Press **Upload** or **Add to playlist**. When finished, press **Open playlist** to view it.

You must be signed in to the target service first. See [Services](/FluentDL/services/). For Spotify, the API only controls whether a playlist appears on your profile; change playlist privacy inside Spotify.

## Save and restore the queue

Open **More actions (`...`) > Restore or export queue** to recover an earlier queue or move a queue to another PC.

![Restore queue dialog](../../assets/screenshots/queue-restore.png)

- **Automatic backups:** When enabled under **Settings > General > Backups**, FluentDL saves a backup each time you clear the queue (up to 10 backups by default, configurable in Settings). Pick a backup from the dropdown to restore it.
- **Export** saves the current queue to a file.
- **Browse** loads an exported queue file.

## Compact layout

Press **List** at the top left of the Queue page for a compact table layout. FluentDL remembers your preference.

- Rows show title, artist, album (or track count for album rows), year, duration, and source. Album, year, and source columns hide automatically in narrow windows.
- Each row's action button shows progress, expands album rows, or opens the spectrogram for downloaded files.
- Right-click a row, or press **Shift+F10**, for its context menu actions.
