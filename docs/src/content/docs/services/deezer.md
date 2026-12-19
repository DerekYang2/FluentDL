---
title: Deezer
description: Sign in to Deezer with your ARL, and what each Deezer account can download.
---

<!-- The Settings page in FluentDL links to #get-your-arl. Renaming that heading breaks the link. -->

You can search Deezer and match tracks to it without an account. Sign in with your ARL cookie for downloads, private playlists, and playlist uploads.

| Account | Downloads |
| --- | --- |
| Free | 128 kbps MP3 |
| Premium | 320 kbps MP3 and 16-bit/44.1 kHz FLAC |

## Get your ARL

The screenshot shows Microsoft Edge. Other Chromium-based browsers work the same way.

1. Log in at [deezer.com](https://www.deezer.com/).
2. Open the developer tools (**F12**) and go to the **Application** tab.
3. In the sidebar, expand **Cookies** with its arrow. Selecting the word **Cookies** does not show the list.
4. Select `https://www.deezer.com/`.
5. Find the `arl` cookie and copy its value. It is 192 characters long.

![The arl cookie in Edge's developer tools](https://github.com/user-attachments/assets/4eaa787a-3275-42be-8b8e-57979f57280b)

In FluentDL, open **Settings > Authentication > Deezer**, paste the ARL into **Deezer ARL**, and press **Save**.

## When the ARL expires

An ARL expires after a few weeks or months. When Deezer downloads stop working, copy a new ARL the same way.
