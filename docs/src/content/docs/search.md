---
title: Search
description: Search Deezer, Qobuz, Spotify, TIDAL and YouTube, paste links from web players, and preview tracks and albums.
---

The **Search** page finds tracks and albums across Deezer, Qobuz, Spotify, TIDAL, and YouTube. From the results, you can play a preview, download directly, or add items to the [queue](/FluentDL/queue/).

## Search a service

Pick a service from the **Source** menu, then type your query. More results load as you scroll to the bottom of the list.

![Source dropdown with Album mode](../../assets/screenshots/search-source.png)

## Paste a link

If search does not find a track, paste its link from the service's web player or app. Every service has a **Share** or **Copy link** option.

FluentDL detects the link's service automatically, so the **Source** menu does not need to match.

![A Deezer album link loaded while Source is set to Spotify](../../assets/screenshots/search-link.png)

| Link type | Supported on |
| --- | --- |
| Track | All five services |
| Album | All five services |
| Playlist | All five services (private playlists require signing in to that service) |
| Artist and label | Qobuz only, from the store or the web player |

Tracks from playlist links appear progressively as each page loads. If a page fails partway through, FluentDL keeps the tracks it already loaded and reports that the results are incomplete.

To request support for another link type, [open an issue](https://github.com/DerekYang2/FluentDL/issues).

## Advanced search

**Advanced** searches by artist, album, and track title. Fill in any combination of fields.

:::note
Filter accuracy depends on the service. Deezer and Spotify support these filters directly, Qobuz supports some of them, and YouTube gives the weakest results because FluentDL filters results client-side.
:::

## Preview sidebar

Select a result to open it in the preview sidebar, where you can listen to a preview, check metadata and available quality, download immediately, or add it to the queue.

Drag the handle on the sidebar's edge to resize it. Preview volume is shared across the Search, Queue, and Local pages.

## Albums

Turn on **Album mode** in the **Source** menu to search for whole albums instead of individual tracks.

![Album search results with an album open in the preview sidebar](../../assets/screenshots/search-album.png)

- Select an album to see its details, UPC (for Deezer, Qobuz, and Spotify), and track list in the preview sidebar. Select any track in the list to preview it.
- Pressing **Add to Queue** adds the album as a single album row. See [Albums in the queue](/FluentDL/queue/#albums-in-the-queue).
- To save the album's artwork as `cover.jpg` when downloading, see [Cover art](/FluentDL/download-folders/#cover-art).
